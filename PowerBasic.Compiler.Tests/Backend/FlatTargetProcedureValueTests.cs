using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Procedure values on the flat x86 targets (#1012): typed procedure pointers, delegates, lambdas,
/// closures and events. On DOS a closure is a far code pointer and a far environment pointer; a flat
/// target has no segments, so it holds the procedure's address and the environment's address, and a
/// call through it is an indirect near call. Each program prints what its section of
/// docs/PB36-DECOMPILATION.md specifies, which is also what the DOS build prints.
/// </summary>
[TestFixture]
public sealed class FlatTargetProcedureValueTests {

  private static string Features => Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory,
    "../../../../docs/decompilation/features"));

  private static string Lines(string text)
    => string.Join("\n", text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n').Select(line => line.TrimEnd())).TrimEnd('\n');

  /// <summary>What the DOS build prints on <see cref="Cpu8086"/>: the oracle, held to genuine PBC 3.50.</summary>
  private static string OnDos(string source) {
    var work = Directory.CreateTempSubdirectory("pbc-procvalue-dos-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, source);
      var stderr = new StringWriter();
      Assert.That(Driver.Run(["--dialect", "pb36", path], TextWriter.Null, stderr), Is.Zero, stderr.ToString());
      var exe = Directory.GetFiles(work.FullName).Single(f => f.EndsWith(".EXE", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".COM", StringComparison.OrdinalIgnoreCase));
      var cpu = Cpu8086.Run(File.ReadAllBytes(exe), new Dictionary<string, byte[]>(), out var fault, maxSteps: 50_000_000);
      Assert.That(fault, Is.Null, fault?.Message);
      return cpu.Output;
    } finally {
      work.Delete(recursive: true);
    }
  }

  private static string Run(string platform, string source)
    => Lines(platform == "dos" ? OnDos(source) : FlatTargets.Run(platform, source));

  private static IEnumerable<TestCaseData> FeaturePrograms() {
    (string File, string Output)[] programs = [
      ("21-inline-lambda.bas", " 81"),
      ("22-typed-proc-pointer.bas", " 24"),
      ("23-named-delegate.bas", " 5"),
      ("29-capturing-lambda.bas", " 15"),
      ("93-events.bas", " 42\n 42\n 7"),
      ("94-first-class-functions.bas", " 1\n 2\n 3\n 30\n 40"),
      ("105-partial-application.bas", " 15  41"),
    ];
    foreach (var platform in (string[])["dos", "x86-32", "x64"])
      foreach (var (file, output) in programs)
        yield return new TestCaseData(platform, file, output)
          .SetName($"Run_GivenAFeatureProgram_ThenItPrintsItsSection({platform}, {file})");
  }

  [TestCaseSource(nameof(FeaturePrograms))]
  public void Run_GivenAFeatureProgram_ThenItPrintsItsSection(string platform, string file, string output)
    => Assert.That(Run(platform, File.ReadAllText(Path.Combine(Features, file))), Is.EqualTo(output));

  [TestCase("dos")]
  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Run_GivenACapturedLocalWrittenThroughTheClosure_ThenTheEnclosingProcedureSeesIt(string platform) {
    const string source = """
      SUB Demo
        DIM total AS LONG
        total = 1
        DIM bump AS SUB(LONG)
        bump = SUB(BYVAL k AS LONG) total = total + k
        bump(10)
        bump(100)
        PRINT total
        total = 5
        bump(1)
        PRINT total
      END SUB
      Demo
      """;
    Assert.That(Run(platform, source), Is.EqualTo(" 111\n 6"));
  }

  [TestCase("dos")]
  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Run_GivenAClosureReturnedFromItsProcedure_ThenItKeepsItsSnapshot(string platform) {
    const string source = """
      TYPE IntFn AS FUNCTION(BYVAL x AS LONG) AS LONG
      FUNCTION MakeAdder(BYVAL n AS LONG) AS IntFn
        MakeAdder = FUNCTION(BYVAL x AS LONG) AS LONG = x + n
      END FUNCTION
      DIM a AS IntFn, b AS IntFn
      a = MakeAdder(3)
      b = MakeAdder(40)
      PRINT a(1); b(2); a(10)
      """;
    Assert.That(Run(platform, source), Is.EqualTo(" 4  42  13"));
  }

  [TestCase("dos")]
  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Run_GivenADelegateCopiedAndPassedByValue_ThenEachCopyCallsItsTarget(string platform) {
    const string source = """
      TYPE IntFn AS FUNCTION(BYVAL x AS LONG) AS LONG
      DECLARE FUNCTION Twice(BYVAL x AS LONG) AS LONG
      DECLARE FUNCTION Apply(BYVAL f AS IntFn, BYVAL v AS LONG) AS LONG
      DIM f AS IntFn, g AS IntFn
      f = CODEPTR32(Twice)
      g = f
      f = FUNCTION(BYVAL x AS LONG) AS LONG = x - 1
      PRINT Apply(f, 10); Apply(g, 10)
      FUNCTION Twice(BYVAL x AS LONG) AS LONG
        Twice = x * 2
      END FUNCTION
      FUNCTION Apply(BYVAL f AS IntFn, BYVAL v AS LONG) AS LONG
        Apply = f(v)
      END FUNCTION
      """;
    Assert.That(Run(platform, source), Is.EqualTo(" 9  20"));
  }

  [TestCase("dos")]
  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Run_GivenCallDwordWithByrefAndByvalArguments_ThenTheTargetSeesBoth(string platform) {
    const string source = """
      DECLARE SUB Store(r AS LONG, BYVAL v AS LONG)
      DIM p AS DWORD, cell AS LONG
      p = CODEPTR32(Store)
      CALL DWORD (p)(cell, BYVAL 77&)
      PRINT cell; p <> 0
      SUB Store(r AS LONG, BYVAL v AS LONG)
        r = v + 1
      END SUB
      """;
    Assert.That(Run(platform, source), Is.EqualTo(" 78 -1"));
  }
  /// <summary>
  /// Hosted C has no address it may rely on fitting a DWORD, so a procedure value there still declines by
  /// name rather than taking the flat layout and truncating a pointer.
  /// </summary>
  [Test]
  public void EmitC_GivenAProcedureValue_ThenItDeclinesByName() {
    var work = Directory.CreateTempSubdirectory("pbc-procvalue-c-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.Copy(Path.Combine(Features, "22-typed-proc-pointer.bas"), path);
      var stderr = new StringWriter();
      Assert.That(Driver.Run(["--dialect", "pb36", "--emit-c", "-o", Path.Combine(work.FullName, "PROG.C"), path],
        TextWriter.Null, stderr), Is.Not.Zero);
      Assert.That(stderr.ToString(), Does.Contain("far entry thunk of 'Triple'"));
    } finally {
      work.Delete(recursive: true);
    }
  }
}
