using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Cli;

[TestFixture]
public sealed class SampleProfileTests {

  [TestCase("--optimize")]
  [TestCase("--no-optimize")]
  public void Compile_GivenEmptyMatchingCapture_ThenExecutableIsUnchanged(string optimizer) {
    var dir = Path.Combine(Path.GetTempPath(), "pbc-samples-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try {
      var source = Path.Combine(dir, "HELLO.BAS");
      var map = Path.Combine(dir, "HELLO.SMP");
      var baseline = Path.Combine(dir, "BASE.EXE");
      var output = Path.Combine(dir, "FINAL.EXE");
      File.WriteAllText(source, "$COMPILE EXE\nEND 6\n");
      var stdout = new StringWriter();
      var stderr = new StringWriter();

      Assert.That(Driver.Run(["--dialect", "pb36", optimizer, "--sample-map", map, "-o", baseline, source],
        stdout, stderr), Is.Zero, stderr.ToString());
      File.AppendAllText(map, "BASE 1234\n");
      Assert.That(Driver.Run(["--dialect", "pb36", optimizer, "--sample-use", map, "-o", output, source],
        stdout, stderr), Is.Zero, stderr.ToString());

      var bytes = File.ReadAllBytes(output);
      Assert.That(bytes, Is.EqualTo(File.ReadAllBytes(baseline)));
      Assert.That(Cpu8086.Run(bytes).ExitCode, Is.EqualTo(6));
    } finally {
      Directory.Delete(dir, recursive: true);
    }
  }

  [TestCase("--sample-use")]
  [TestCase("--sample-map")]
  public void Compile_GivenMissingSamplePath_ThenFails(string option) {
    var stderr = new StringWriter();
    Assert.That(Driver.Run([option], new StringWriter(), stderr), Is.EqualTo(1));
    Assert.That(stderr.ToString(), Does.Contain(option));
  }
}
