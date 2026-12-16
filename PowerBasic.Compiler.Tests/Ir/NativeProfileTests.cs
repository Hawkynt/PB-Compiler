using System.Diagnostics;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class NativeProfileTests {

  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Generate_GivenNativeProgram_ThenProfileRecordsExecutionAndOutputIsUnchanged(string platform) {
    Assume.That(OperatingSystem.IsLinux(), "native ELF executables need Linux");
    var directory = Directory.CreateTempSubdirectory("pbc-native-profile-");
    try {
      var source = Path.Combine(directory.FullName, "T.BAS");
      var profile = Path.Combine(directory.FullName, "profile.raw");
      var plain = Path.Combine(directory.FullName, "plain");
      var instrumented = Path.Combine(directory.FullName, "instrumented");
      File.WriteAllText(source, "FOR i% = 1 TO 3\nPRINT i%\nNEXT i%\nEND\n");
      using var errors = new StringWriter();
      Assert.That(Driver.Run(["--platform", platform, "--no-optimize", "-o", plain, source],
        TextWriter.Null, errors), Is.Zero, errors.ToString());
      Assert.That(Driver.Run(["--platform", platform, "--profile-generate", profile, "-o", instrumented, source],
        TextWriter.Null, errors), Is.Zero, errors.ToString());

      Assert.That(Execute(instrumented), Is.EqualTo(Execute(plain)));
      using var stream = File.OpenRead(profile);
      var counts = IrNativeProfile.Load(stream);
      Assert.Multiple(() => {
        Assert.That(counts.BlockCounts[new("main", 0)], Is.EqualTo(1UL));
        Assert.That(counts.EdgeCounts.Values, Has.Some.GreaterThan(0UL));
        Assert.That(counts.CallCounts.Values, Has.Some.GreaterThan(0UL));
      });
      Assert.That(Driver.Run(["--platform", platform, "--profile-use", profile, "-o", plain, source],
        TextWriter.Null, errors), Is.Zero, errors.ToString());
    } finally {
      directory.Delete(recursive: true);
    }
  }

  private static (int Exit, string Output) Execute(string path) {
    using var process = Process.Start(new ProcessStartInfo(path) {
      RedirectStandardOutput = true, UseShellExecute = false,
    })!;
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, output);
  }

  [Test]
  public void Load_GivenTruncatedSnapshot_ThenRejectsIt() {
    using var stream = new MemoryStream("PBPROF01"u8.ToArray());
    Assert.That(() => IrNativeProfile.Load(stream), Throws.TypeOf<InvalidDataException>());
  }
}
