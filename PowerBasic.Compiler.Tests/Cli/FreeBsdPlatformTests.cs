using System.Diagnostics;
using PowerBasic.Compiler.Cli;

namespace PowerBasic.Compiler.Tests.Cli;

[TestFixture]
public sealed class FreeBsdPlatformTests {
  [TestCase("freebsd-x86-32", 1, 3)]
  [TestCase("freebsd-x64", 2, 62)]
  public void Build_GivenFreeBsdPlatform_WhenPrinting_ThenNativeElfUsesFreeBsdAbi(
      string platform, byte elfClass, ushort machine) {
    var work = Directory.CreateTempSubdirectory("pbc-freebsd-");
    try {
      var source = Path.Combine(work.FullName, "PROG.BAS");
      var output = Path.Combine(work.FullName, "prog");
      File.WriteAllText(source, "PRINT \"native\"\nEND\n");
      var stderr = new StringWriter();
      var status = Driver.Run(["--dialect", "pb36", "--platform", platform, "-o", output, source],
        TextWriter.Null, stderr);
      Assert.That(status, Is.Zero, stderr.ToString());
      var bytes = File.ReadAllBytes(output);
      Assert.Multiple(() => {
        Assert.That(bytes[..4], Is.EqualTo("\u007fELF"u8.ToArray()));
        Assert.That(bytes[4], Is.EqualTo(elfClass));
        Assert.That(bytes[7], Is.EqualTo(9), "ELFOSABI_FREEBSD");
        Assert.That(BitConverter.ToUInt16(bytes, 18), Is.EqualTo(machine));
        Assert.That(BitConverter.ToUInt16(bytes, 16), Is.EqualTo(2));
        Assert.That(bytes.AsSpan().IndexOf(elfClass == 2
          ? new byte[] { 0xB8, 4, 0, 0, 0, 0x0F, 0x05 }
          : new byte[] { 0xB8, 4, 0, 0, 0, 0xCD, 0x80 }), Is.GreaterThanOrEqualTo(0), "SYS_write");
        Assert.That(bytes.AsSpan().IndexOf(elfClass == 2
          ? new byte[] { 0xB8, 1, 0, 0, 0, 0x0F, 0x05 }
          : new byte[] { 0xB8, 1, 0, 0, 0, 0xCD, 0x80 }), Is.GreaterThanOrEqualTo(0), "SYS_exit");
      });
      if (!OperatingSystem.IsFreeBSD())
        return;
      using var process = Process.Start(new ProcessStartInfo(output) {
        RedirectStandardOutput = true, UseShellExecute = false,
      })!;
      Assert.That(process.StandardOutput.ReadToEnd().TrimEnd('\n'), Is.EqualTo("native"));
      process.WaitForExit();
      Assert.That(process.ExitCode, Is.Zero);
    } finally {
      work.Delete(recursive: true);
    }
  }

  [TestCase("freebsd-x86-32")]
  [TestCase("freebsd-x64")]
  public void Build_GivenFreeBsdPlatform_WhenUnportedClockIsNeeded_ThenDecline(string platform) {
    var work = Directory.CreateTempSubdirectory("pbc-freebsd-");
    try {
      var source = Path.Combine(work.FullName, "CLOCK.BAS");
      var output = Path.Combine(work.FullName, "clock");
      File.WriteAllText(source, "PRINT TIMER\nEND\n");
      var stderr = new StringWriter();
      var status = Driver.Run(["--dialect", "pb36", "--platform", platform, "-o", output, source],
        TextWriter.Null, stderr);
      Assert.That(status, Is.Not.Zero);
      Assert.That(stderr.ToString(), Does.Contain("sys_clock"));
      Assert.That(File.Exists(output), Is.False);
    } finally {
      work.Delete(recursive: true);
    }
  }
}
