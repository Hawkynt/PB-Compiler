using System.Diagnostics;
using PowerBasic.Compiler.Cli;

namespace PowerBasic.Compiler.Tests.Cli;

[TestFixture]
public sealed class FreeBsdPlatformTests {
  [TestCase("freebsd-x86-32", (byte)1, (ushort)3, (byte)9)]
  [TestCase("freebsd-x64", (byte)2, (ushort)62, (byte)9)]
  [TestCase("netbsd-x86-32", (byte)1, (ushort)3, (byte)2)]
  [TestCase("netbsd-x64", (byte)2, (ushort)62, (byte)2)]
  public void Build_GivenBsdPlatform_WhenPrinting_ThenNativeElfUsesBsdAbi(
      string platform, byte elfClass, ushort machine, byte osAbi) {
    var work = Directory.CreateTempSubdirectory("pbc-freebsd-");
    try {
      var source = Path.Combine(work.FullName, "PROG.BAS");
      var output = Path.Combine(work.FullName, "prog");
      File.WriteAllText(source, "PRINT \"native\"\nEND 7\n");
      var stderr = new StringWriter();
      var status = Driver.Run(["--dialect", "pb36", "--platform", platform, "-o", output, source],
        TextWriter.Null, stderr);
      Assert.That(status, Is.Zero, stderr.ToString());
      var bytes = File.ReadAllBytes(output);
      Assert.Multiple(() => {
        Assert.That(bytes[..4], Is.EqualTo("\u007fELF"u8.ToArray()));
        Assert.That(bytes[4], Is.EqualTo(elfClass));
        Assert.That(bytes[7], Is.EqualTo(osAbi), "ELF OS ABI");
        Assert.That(BitConverter.ToUInt16(bytes, 18), Is.EqualTo(machine));
        Assert.That(BitConverter.ToUInt16(bytes, 16), Is.EqualTo(2));
        Assert.That(bytes.AsSpan().IndexOf(elfClass == 2
          ? new byte[] { 0xB8, 4, 0, 0, 0, 0x0F, 0x05 }
          : new byte[] { 0xB8, 4, 0, 0, 0, 0xCD, 0x80 }), Is.GreaterThanOrEqualTo(0), "SYS_write");
        Assert.That(bytes.AsSpan().IndexOf(elfClass == 2
          ? new byte[] { 0xB8, 1, 0, 0, 0, 0x0F, 0x05 }
          : new byte[] { 0xB8, 1, 0, 0, 0, 0xCD, 0x80 }), Is.GreaterThanOrEqualTo(0), "SYS_exit");
      });
      AssertSegments(bytes, elfClass == 2, osAbi == 2);
      if (elfClass == 1) {
        Assert.That(bytes.AsSpan().IndexOf(new byte[] { 0x52, 0x51, 0x53, 0x50, 0xB8, 4, 0, 0, 0, 0xCD, 0x80 }),
          Is.GreaterThanOrEqualTo(0), "i386 write pushes len, buf, fd and a dummy return slot");
      }
      Assert.That(bytes.AsSpan().IndexOf(elfClass == 2
        ? new byte[] { 0x0F, 0x05, 0x0F, 0x83 }
        : new byte[] { 0xCD, 0x80, 0x0F, 0x83 }), Is.GreaterThanOrEqualTo(0), "carry tested after syscall");
      if (osAbi != 9 || !OperatingSystem.IsFreeBSD())
        return;
      using var process = Process.Start(new ProcessStartInfo(output) {
        RedirectStandardOutput = true, UseShellExecute = false,
      })!;
      Assert.That(process.StandardOutput.ReadToEnd().TrimEnd('\n'), Is.EqualTo("native"));
      process.WaitForExit();
      Assert.That(process.ExitCode, Is.EqualTo(7));
    } finally {
      work.Delete(recursive: true);
    }
  }

  [TestCase("x86-32", 0)]
  [TestCase("x64", 0)]
  [TestCase("freebsd-x86-32", 9)]
  [TestCase("freebsd-x64", 9)]
  [TestCase("netbsd-x86-32", 2)]
  [TestCase("netbsd-x64", 2)]
  public void Build_GivenNativePlatform_WhenObjectAndArchive_ThenCorrectElfAbi(string platform, byte osAbi) {
    var work = Directory.CreateTempSubdirectory("pbc-bsd-objects-");
    try {
      var source = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(source, "PRINT \"native\"\nEND\n");
      var stderr = new StringWriter();
      var status = Driver.Run(["--dialect", "pb36", "--platform", platform, "--emit-obj", source],
        TextWriter.Null, stderr);
      Assert.That(status, Is.Zero, stderr.ToString());
      var bytes = File.ReadAllBytes(Path.ChangeExtension(source, ".o"));
      Assert.That(bytes[7], Is.EqualTo(osAbi));
      Assert.That(BitConverter.ToUInt16(bytes, 16), Is.EqualTo(1));
      if (osAbi == 2)
        Assert.That(bytes.AsSpan().IndexOf(".note.netbsd.ident\0"u8), Is.GreaterThanOrEqualTo(0));
      status = Driver.Run(["--dialect", "pb36", "--platform", platform, "--emit-lib", source],
        TextWriter.Null, stderr);
      Assert.That(status, Is.Zero, stderr.ToString());
      var archive = File.ReadAllBytes(Path.ChangeExtension(source, ".a"));
      Assert.That(archive[..8], Is.EqualTo("!<arch>\n"u8.ToArray()));
      var objectOffset = archive.AsSpan().IndexOf("\u007fELF"u8);
      Assert.That(objectOffset, Is.GreaterThanOrEqualTo(0));
      Assert.That(archive[objectOffset + 7], Is.EqualTo(osAbi));
    } finally {
      work.Delete(recursive: true);
    }
  }

  private static void AssertSegments(byte[] bytes, bool is64, bool netBsd) {
    var header = is64 ? 64 : 52;
    var size = is64 ? 56 : 32;
    var count = BitConverter.ToUInt16(bytes, is64 ? 56 : 44);
    Assert.That(count, Is.EqualTo(netBsd ? 3 : 2));
    var loads = new List<uint>();
    for (var i = 0; i < count; ++i) {
      var at = header + size * i;
      var type = BitConverter.ToUInt32(bytes, at);
      var flags = BitConverter.ToUInt32(bytes, at + (is64 ? 4 : 24));
      if (type == 1) {
        loads.Add(flags);
        var offset = is64 ? BitConverter.ToUInt64(bytes, at + 8) : BitConverter.ToUInt32(bytes, at + 4);
        Assert.That(offset % 4096, Is.Zero, "PT_LOAD page alignment");
      } else {
        Assert.That(type, Is.EqualTo(4), "PT_NOTE");
        var offset = checked((int)(is64 ? BitConverter.ToUInt64(bytes, at + 8) : BitConverter.ToUInt32(bytes, at + 4)));
        Assert.Multiple(() => {
          Assert.That(BitConverter.ToUInt32(bytes, offset), Is.EqualTo(7));
          Assert.That(BitConverter.ToUInt32(bytes, offset + 4), Is.EqualTo(4));
          Assert.That(BitConverter.ToUInt32(bytes, offset + 8), Is.EqualTo(1));
          Assert.That(bytes.AsSpan(offset + 12, 8).ToArray(), Is.EqualTo("NetBSD\0\0"u8.ToArray()));
          Assert.That(BitConverter.ToUInt32(bytes, offset + 20), Is.EqualTo(1000000000));
        });
      }
    }
    Assert.That(loads, Is.EqualTo(new uint[] { 5, 6 }), "RX text and RW data");
  }

  [TestCase("freebsd-x86-32")]
  [TestCase("freebsd-x64")]
  [TestCase("netbsd-x86-32")]
  [TestCase("netbsd-x64")]
  public void Build_GivenBsdPlatform_WhenUnportedClockIsNeeded_ThenDecline(string platform) {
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
