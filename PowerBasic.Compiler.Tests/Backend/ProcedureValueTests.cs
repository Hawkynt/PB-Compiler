using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Procedure values on every target (#1012): a flat machine's code addresses do not fit a PB code pointer,
/// so there a value is an ordinal and a call goes through a dispatcher (<c>Ir.Passes.ProcedureOrdinals</c>).
/// </summary>
[TestFixture]
public sealed class ProcedureValueTests {

  /// <summary>Closures that escape, that share a local with their procedure, and that a recursion makes anew.</summary>
  private const string _closures = """
    TYPE Fold AS FUNCTION(BYVAL a AS LONG) AS LONG
    DECLARE FUNCTION MakeAdder(BYVAL n AS LONG) AS Fold
    DECLARE FUNCTION Apply(BYVAL f AS Fold, BYVAL x AS LONG) AS LONG
    DIM a AS Fold, b AS Fold
    a = MakeAdder(10)
    b = MakeAdder(200)
    PRINT a(1); b(1); a(2)
    a = b
    PRINT a(3); Apply(b, 4); Apply(FUNCTION(BYVAL v AS LONG) AS LONG = v * v, 5)
    Share
    PRINT Down(4)
    FUNCTION MakeAdder(BYVAL n AS LONG) AS Fold
      MakeAdder = FUNCTION(BYVAL x AS LONG) AS LONG = x + n
    END FUNCTION
    FUNCTION Apply(BYVAL f AS Fold, BYVAL x AS LONG) AS LONG
      Apply = f(x)
    END FUNCTION
    SUB Share
      DIM total AS LONG, k AS INTEGER, s AS STRING
      DIM f AS FUNCTION(LONG) AS LONG
      s = "ab"
      f = FUNCTION(BYVAL x AS LONG) AS LONG = IF(x > 2, total + x + LEN(s), LEN(s) - x)
      FOR k = 1 TO 4
        total = total + 100
        PRINT f(k);
      NEXT
      s = "abcdef"
      PRINT total; f(5)
    END SUB
    FUNCTION Down(BYVAL n AS LONG) AS LONG
      DIM f AS FUNCTION(LONG) AS LONG
      f = FUNCTION(BYVAL x AS LONG) AS LONG = x * n
      IF n = 0 THEN
        Down = 0
      ELSE
        Down = f(1) + Down(n - 1) + f(10)
      END IF
    END FUNCTION
    """;

  /// <summary>CODEPTR32 values in an array, compared, and called with BYREF and BYVAL arguments.</summary>
  private const string _codePointers = """
    DIM p(2) AS DWORD, i AS INTEGER, v AS LONG, q AS DWORD
    p(0) = CODEPTR32(One): p(1) = CODEPTR32(Two): p(2) = CODEPTR32(One)
    v = 5
    FOR i = 0 TO 2
      CALL DWORD p(i) BDECL (v)
      PRINT v;
    NEXT
    PRINT p(0) = p(2); p(0) = p(1); p(1) = 0
    q = CODEPTR32(Three)
    CALL DWORD q BDECL (BYVAL 7&, v)
    PRINT v
    SUB One(a AS LONG)
      a = a + 1
    END SUB
    SUB Two(a AS LONG)
      a = a * 10
    END SUB
    SUB Three(BYVAL k AS LONG, a AS LONG)
      a = a + k
    END SUB
    """;

  [Test]
  public void Run_GivenClosures_ThenEachKeepsItsOwnCaptures([ValueSource(typeof(FlatTargets), nameof(FlatTargets.Platforms))] string platform)
    => Assert.That(Numbers(FlatTargets.Run(platform, _closures)),
      Is.EqualTo("11 201 12 203 204 25 1 0 305 406 400 411 110"));

  [Test]
  public void Run_GivenCodePointers_ThenEachCallReachesItsProcedure([ValueSource(typeof(FlatTargets), nameof(FlatTargets.Platforms))] string platform)
    => Assert.That(Numbers(FlatTargets.Run(platform, _codePointers)), Is.EqualTo("6 60 61 -1 0 0 68"));

  /// <summary>The two programs on DOS without an external emulator.</summary>
  [Test]
  public void Run_GivenProcedureValuesOnDos_ThenTheAnswersAreTheSame([Values] bool optimize) {
    Assert.That(Numbers(RunInProcess(_closures, optimize)), Is.EqualTo("11 201 12 203 204 25 1 0 305 406 400 411 110"));
    Assert.That(Numbers(RunInProcess(_codePointers, optimize)), Is.EqualTo("6 60 61 -1 0 0 68"));
  }

  /// <summary>
  /// The examples of docs/decompilation/features that take a procedure's address (#1012), return a tuple or
  /// call an OPERATOR (#1013), or do scaled pointer arithmetic (#1014).
  /// </summary>
  [Test, Combinatorial]
  public void Run_GivenADocumentedFeature_ThenItPrintsWhatTheLanguageReferenceSays(
      [Values("21-inline-lambda=81", "22-typed-proc-pointer=24", "23-named-delegate=5", "29-capturing-lambda=15",
        "93-events=42 42 7", "94-first-class-functions=1 2 3 30 40", "105-partial-application=15 41",
        "27-tuple-return=3 2", "52-type-operator=7", "09-scaled-pointer-arith=30 20")] string example,
      [ValueSource(typeof(FlatTargets), nameof(FlatTargets.Platforms))] string platform) {
    var parts = example.Split('=');
    var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "decompilation", "features", parts[0] + ".bas"));
    Assert.That(Numbers(FlatTargets.Run(platform, source)), Is.EqualTo(parts[1]));
  }

  /// <summary>#1023: through the emitted C and LLVM, whose code addresses do not fit a DWORD either.</summary>
  [Test, Combinatorial]
  public void Run_GivenProcedureValuesOnAHost_ThenTheAnswersAreTheSame(
      [ValueSource(typeof(HostedTargets), nameof(HostedTargets.Emitters))] string emitter, [Values] bool optimize) {
    Assert.That(Numbers(HostedTargets.Run(emitter, _closures, optimize)), Is.EqualTo("11 201 12 203 204 25 1 0 305 406 400 411 110"));
    Assert.That(Numbers(HostedTargets.Run(emitter, _codePointers, optimize)), Is.EqualTo("6 60 61 -1 0 0 68"));
  }

  /// <summary>A label's address is an ordinal there as well, so <c>GOTO DWORD</c> and <c>GOSUB DWORD</c> reach it in C too.</summary>
  [Test, Combinatorial]
  public void Run_GivenLabelPointersOnAHost_ThenEachJumpReachesItsLabel(
      [ValueSource(typeof(HostedTargets), nameof(HostedTargets.Emitters))] string emitter, [Values] bool optimize)
    => Assert.That(Numbers(HostedTargets.Run(emitter, """
      DIM p AS DWORD, i AS INTEGER
      FOR i = 1 TO 3
       IF i = 2 THEN p = CODEPTR32(B) ELSE p = CODEPTR32(A)
       GOSUB DWORD p
      NEXT
      p = CODEPTR32(Fin)
      GOTO DWORD p
      PRINT "no"
      A:
      PRINT "A"; i
      RETURN
      B:
      PRINT "B"; i
      RETURN
      Fin:
      PRINT "end"
      """, optimize)), Is.EqualTo("A 1 B 2 A 3 end"));

  [Test, Combinatorial]
  public void Run_GivenADocumentedProcedureValueOnAHost_ThenItPrintsWhatTheLanguageReferenceSays(
      [Values("21-inline-lambda=81", "22-typed-proc-pointer=24", "23-named-delegate=5", "29-capturing-lambda=15",
        "93-events=42 42 7", "94-first-class-functions=1 2 3 30 40", "105-partial-application=15 41")] string example,
      [ValueSource(typeof(HostedTargets), nameof(HostedTargets.Emitters))] string emitter) {
    var parts = example.Split('=');
    var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "decompilation", "features", parts[0] + ".bas"));
    Assert.That(Numbers(HostedTargets.Run(emitter, source, optimize: true)), Is.EqualTo(parts[1]));
  }

  /// <summary>#1015: a LONG written by its DIM computes like one written by an assignment.</summary>
  [Test]
  public void Run_GivenALongWithAnInitializer_ThenItsArithmeticIsDouble([ValueSource(typeof(FlatTargets), nameof(FlatTargets.Platforms))] string platform)
    => Assert.That(Numbers(FlatTargets.Run(platform, "DIM N& = 9\nPRINT N& * 2 / 7\nDIM L&\nL& = 9\nPRINT L& * 2 / 7\nDIM M = N& * 2\nPRINT M / 7\n")),
      Is.EqualTo("2.57142857142857 2.57142857142857 2.57142857142857"));

  internal static string RunInProcess(string source, bool optimize) {
    var cpu = Cpu8086.Run(IssueProgram.Build(source, Dialect.Pb36, optimize), new Dictionary<string, byte[]>(), out var fault, maxSteps: 50_000_000);
    Assert.That(fault, Is.Null);
    return cpu.Output;
  }

  private static string RepositoryRoot() {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (!Directory.Exists(Path.Combine(directory!.FullName, "docs", "decompilation")))
      directory = directory.Parent;
    return directory.FullName;
  }

  private static string Numbers(string output)
    => string.Join(' ', output.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
}
