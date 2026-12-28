using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #979: a procedure's own dynamic arrays live as long as its call. Genuine PBC 3.50 gives their
/// blocks back when the procedure returns, so a loop of calls runs at flat memory; only ERASE freed
/// one here, and 400 calls of a SUB with a 1 KiB array ended in OUT OF ARRAY SPACE. The program covers
/// a SUB, a FUNCTION with two arrays, a return from inside a loop, an array ERASEd before the return and
/// one that is never written.
/// </summary>
[TestFixture]
public sealed class LocalArrayReleaseTests {

  private const string _SOURCE = """
    DECLARE SUB Fill(BYVAL n AS LONG)
    DECLARE FUNCTION Twice&(BYVAL n AS LONG)
    DECLARE SUB Early(BYVAL n AS LONG)
    DECLARE SUB Erased(BYVAL n AS LONG)
    DECLARE SUB Never(BYVAL n AS LONG)
    DIM k AS LONG, s AS LONG
    ON ERROR GOTO Trap
    FOR k = 1 TO 400
      CALL Fill(k)
      s = s + Twice&(k)
      CALL Early(k)
      CALL Erased(k)
      CALL Never(k)
    NEXT k
    PRINT "done"; s
    END
    Trap:
    PRINT "error"; ERR; "at"; k
    END

    SUB Fill(BYVAL n AS LONG)
      DIM DYNAMIC a(0 TO 255) AS DWORD
      a(255) = n
    END SUB

    FUNCTION Twice&(BYVAL n AS LONG)
      DIM DYNAMIC a(0 TO 99) AS LONG
      DIM DYNAMIC b(1 TO 200) AS INTEGER
      a(99) = n: b(200) = 2
      Twice& = a(99) * b(200)
    END FUNCTION

    SUB Early(BYVAL n AS LONG)
      DIM DYNAMIC a(0 TO 255) AS DWORD
      DIM i AS LONG
      FOR i = 0 TO 255
        a(i) = i
        IF i = n MOD 7 THEN EXIT SUB
      NEXT i
    END SUB

    SUB Erased(BYVAL n AS LONG)
      DIM DYNAMIC a(0 TO 255) AS DWORD
      a(0) = n
      ERASE a
    END SUB

    SUB Never(BYVAL n AS LONG)
      DIM DYNAMIC a(0 TO 255) AS DWORD
      IF n < 0 THEN a(0) = 1
    END SUB
    """;

  // genuine PBC 3.50 under DOSBox-X: "done 160400" (the sum of 2n for n = 1 to 400)
  private const string _EXPECTED = "done 160400 \n";

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Return_GivenProceduresWithDynamicArrays_ThenTheirBlocksAreReleased(Dialect dialect, bool optimize) {
    var image = IssueProgram.Build(_SOURCE, dialect, optimize);
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, maxSteps: 400_000_000);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(cpu.Output.Replace("\r", ""), Is.EqualTo(_EXPECTED));
  }
  private const string _NOT_TOP = """
    DECLARE SUB Grow(BYVAL n AS LONG)
    DIM DYNAMIC g(0 TO 0) AS LONG
    SHARED g()
    DIM k AS LONG, s AS LONG
    ON ERROR GOTO Bad
    FOR k = 1 TO {0}
      CALL Grow(k)
    NEXT k
    FOR k = 1 TO {0}
      s = s + g(k)
    NEXT k
    PRINT "sum"; s; "ub"; UBOUND(g)
    END
    Bad:
    PRINT "ERR"; ERR; "at"; k
    END

    SUB Grow(BYVAL n AS LONG)
      DIM DYNAMIC tmpa(0 TO 255) AS DWORD
      tmpa(255) = n
      REDIM PRESERVE g(0 TO n) AS LONG
      g(n) = tmpa(255) * 3
    END SUB
    """;

  /// <summary>
  /// A local array the procedure has buried under a newer block - here the REDIM PRESERVE of a shared
  /// array - is not on top of the heap when the call returns, and the bump allocator cannot give it back.
  /// A short run still computes the right sum (genuine PBC 3.50: "sum 630 ub 20").
  /// </summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Return_GivenALocalArrayBelowTheTop_ThenTheProgramStillComputes(Dialect dialect) {
    Assert.That(Run(string.Format(_NOT_TOP, 20), dialect), Is.EqualTo("sum 630 ub 20 \n"));
  }

  /// <summary>
  /// Pins today's limit (#954): 400 calls leave 400 buried blocks behind. Genuine PBC 3.50 releases them
  /// and prints "sum 240600 ub 400"; this test changes once the heap can release a block below the top.
  /// </summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Return_GivenManyBuriedLocalArrays_ThenTheHeapRunsOut_Issue954(Dialect dialect) {
    Assert.That(Run(string.Format(_NOT_TOP, 400), dialect), Is.EqualTo("OUT OF ARRAY SPACE\n"));
  }

  private const string _UNWIND = """
    DECLARE SUB Boom(BYVAL n AS LONG)
    DIM k AS LONG, hits AS LONG
    ON ERROR GOTO Handler
    FOR k = 1 TO 400
      CALL Boom(k)
    NEXT k
    PRINT "done"; hits
    END
    Handler:
    hits = hits + 1
    RESUME NEXT

    SUB Boom(BYVAL n AS LONG)
      DIM DYNAMIC tmpa(0 TO 255) AS DWORD
      tmpa(0) = n
      ERROR 5
    END SUB
    """;

  /// <summary>
  /// Pins today's limit (#984): an error that unwinds a procedure skips its return path, so its arrays
  /// stay allocated. Genuine PBC 3.50 prints "done 400"; this test changes once the unwind releases them.
  /// </summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Unwind_GivenAnErrorLeavingAProcedureWithAnArray_ThenTheBlockStays_Issue984(Dialect dialect) {
    Assert.That(Run(_UNWIND, dialect), Is.EqualTo("OUT OF ARRAY SPACE\n"));
  }

  private static string Run(string source, Dialect dialect) {
    var image = IssueProgram.Build(source, dialect, true);
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, maxSteps: 400_000_000);
    Assert.That(fault, Is.Null, fault?.Message);
    return cpu.Output.Replace("\r", "");
  }
}
