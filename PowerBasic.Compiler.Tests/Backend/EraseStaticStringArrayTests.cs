using System.Diagnostics;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #959: ERASE of a static string array must leave every element empty, as it leaves every
/// element of a static numeric array zero. The IR cleared the array with a memset over the array's DOS
/// size - two bytes an element - while a flat target's string element is a pointer of four or eight
/// bytes, so x64 kept every element past the first few and x86-32 kept half a pointer and crashed.
/// The program covers an array short enough to clear element by element and one long enough to clear
/// in a loop, and assigns again after the ERASE.
/// </summary>
[TestFixture]
public sealed class EraseStaticStringArrayTests {

  private const string _SOURCE = """
    DIM a(5) AS INTEGER, s$(2), t$(1 TO 3, 0 TO 4)
    a(5) = 25 : s$(1) = "one" : s$(2) = "two"
    t$(1, 0) = "first" : t$(3, 4) = "last"
    ERASE a : PRINT a(5)
    ERASE s$ : PRINT "["; s$(1); s$(2); "]"
    ERASE t$ : PRINT "["; t$(1, 0); t$(3, 4); "]"
    s$(1) = "again" : PRINT s$(1)
    """;

  private const string _EXPECTED = " 0\n[]\n[]\nagain";

  private static string Lines(string text)
    => string.Join("\n", Vice.Normalize(text).ReplaceLineEndings("\n").Split('\n').Select(line => line.TrimEnd()))
      .Trim('\n');

  [TestCase("x86-32", "pb35", false)]
  [TestCase("x86-32", "pb35", true)]
  [TestCase("x86-32", "pb36", false)]
  [TestCase("x86-32", "pb36", true)]
  [TestCase("x64", "pb35", false)]
  [TestCase("x64", "pb35", true)]
  [TestCase("x64", "pb36", false)]
  [TestCase("x64", "pb36", true)]
  [TestCase("6502", "pb35", false)]
  [TestCase("6502", "pb36", true)]
  public void Erase_GivenAStaticStringArrayOnAFlatTarget_ThenEveryElementIsEmpty(string platform, string dialect, bool optimize)
    => Assert.That(Lines(RunOn(platform, dialect, optimize)), Is.EqualTo(_EXPECTED));

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Erase_GivenAStaticStringArrayOnDos_ThenEveryElementIsEmpty(Dialect dialect, bool optimize) {
    var image = IssueProgram.Build(_SOURCE, dialect, optimize);
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(Lines(cpu.Output), Is.EqualTo(_EXPECTED));
    Assert.That(Lines(DosBoxRunner.Run(image)), Is.EqualTo(_EXPECTED));
  }

  private static string RunOn(string platform, string dialect, bool optimize) {
    var work = Directory.CreateTempSubdirectory("pbc-erase-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, _SOURCE);
      var stderr = new StringWriter();
      var code = Driver.Run(
        ["--dialect", dialect, optimize ? "--optimize" : "--no-optimize", "--platform", platform, path],
        TextWriter.Null, stderr);
      Assert.That(code, Is.Zero, stderr.ToString());
      if (platform == "6502") {
        var result = Cpu6502.RunC64Program(File.ReadAllBytes(Path.ChangeExtension(path, ".PRG")));
        Assert.That(result.Returned, Is.True, "the program returns to BASIC");
        return result.Output;
      }
      Assume.That(OperatingSystem.IsLinux(), "the executables are Linux programs");
      using var process = Process.Start(new ProcessStartInfo(Path.ChangeExtension(path, null)) {
        RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = work.FullName,
      })!;
      var output = process.StandardOutput.ReadToEnd();
      process.WaitForExit();
      Assert.That(process.ExitCode, Is.Zero, "the program exits normally");
      return output;
    } finally {
      work.Delete(recursive: true);
    }
  }
}
