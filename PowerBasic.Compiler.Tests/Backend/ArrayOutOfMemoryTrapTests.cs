using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #980: an array allocation the far array heap cannot satisfy is run-time error 7 (out of
/// memory) under ON ERROR, and one past 64 KiB is error 9, as in genuine PBC 3.50. The runtime ended
/// the program with OUT OF ARRAY SPACE even when a handler was armed; without one it still does.
/// </summary>
[TestFixture]
public sealed class ArrayOutOfMemoryTrapTests {

  private static string Run(string source, Dialect dialect, bool optimize) {
    var image = IssueProgram.Build(source, dialect, optimize);
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, maxSteps: 50_000_000);
    Assert.That(fault, Is.Null, fault?.Message);
    return cpu.Output.Replace("\r", "");
  }

  private const string _HANDLER = """
    END
    Handler:
    PRINT "T"; ERR; c
    END
    """;

  /// <summary>Ten arrays of 15001 DWORDs, more than conventional memory holds, each followed by its number.</summary>
  private static string TenArrays(string after)
    => string.Concat(Enumerable.Range(1, 10).Select(i => $"c = {i}\nDIM DYNAMIC a{i}(0 TO 15000) AS DWORD\n{after}\n"));

  /// <summary>
  /// PBC 3.50 under DOSBox-X: "1 2 3 4 5 6 7 8 9 T 7 10" for ten arrays of 15001 DWORDs. How many fit is
  /// a matter of what the program itself takes; far more than the one a single segment held must (#954).
  /// </summary>
  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Dim_GivenMoreArraysThanMemoryHolds_ThenTheHandlerSeesError7(Dialect dialect, bool optimize) {
    var output = Run("DIM c AS LONG\nON ERROR GOTO Handler\n" + TenArrays("PRINT c;") + _HANDLER, dialect, optimize);
    var fitted = output.Split('T')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    Assert.Multiple(() => {
      Assert.That(fitted, Is.InRange(7, 9));
      Assert.That(output, Is.EqualTo(string.Concat(Enumerable.Range(1, fitted).Select(i => $" {i} ")) + $"T 7  {fitted + 1} \n"));
    });
  }

  /// <summary>
  /// Doubling an array with REDIM PRESERVE stops at the first block of a whole 64 KiB, 16384 DWORDs, with
  /// error 9. PBC 3.50 still grows that one ("... 16384  32768 T 9  32768") because its heap is not one
  /// segment (#954), but refuses a 64 KiB REDIM with constant bounds with the same error 9.
  /// </summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void RedimPreserve_GivenAGrowingArray_ThenTheHandlerSeesError9AtASegment(Dialect dialect) {
    var source = """
      DIM DYNAMIC a(0 TO 10) AS DWORD
      DIM c AS LONG
      ON ERROR GOTO Handler
      c = 16
      DO
        c = c * 2
        REDIM PRESERVE a(0 TO c - 1)
      LOOP UNTIL c > 40000
      PRINT "grew"; c

      """ + _HANDLER;
    Assert.That(Run(source, dialect, true), Is.EqualTo("T 9  16384 \n"));
  }

  /// <summary>
  /// An array past 64 KiB is error 9 (PBC 3.50: REDIM PRESERVE to 32768 DWORDs gives "T 9  32768"),
  /// whether the heap has room or not.
  /// </summary>
  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Redim_GivenAnArrayPastOneSegment_ThenTheHandlerSeesError9(Dialect dialect, bool optimize) {
    var source = """
      DIM c AS LONG
      ON ERROR GOTO Handler
      c = 3
      REDIM a(1 TO 20000) AS LONG
      PRINT "fits"

      """ + _HANDLER;
    Assert.That(Run(source, dialect, optimize), Is.EqualTo("T 9  3 \n"));
  }

  /// <summary>The largest array: 65535 bytes fit one segment, one byte more is error 9 (PBC 3.50, probe of #954).</summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Redim_GivenASegmentsExactCapacity_ThenItFitsAndOneByteMoreIsError9(Dialect dialect) {
    var source = """
      DIM c AS LONG, n AS LONG
      ON ERROR GOTO Handler
      n = 65535
      c = 1
      REDIM a(1 TO n) AS BYTE
      a(n) = 5
      PRINT a(n);
      ERASE a
      c = 2
      REDIM a(1 TO n + 1) AS BYTE
      PRINT "over"

      """ + _HANDLER;
    Assert.That(Run(source, dialect, true), Is.EqualTo(" 5 T 9  2 \n"));
  }

  /// <summary>A string array is an array of handles in the same memory, and runs out the same way.</summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Redim_GivenStringArraysMemoryCannotHold_ThenTheHandlerSeesError7(Dialect dialect) {
    var source = "DIM c AS LONG\nON ERROR GOTO Handler\n"
      + string.Concat(Enumerable.Range(1, 12).Select(i => $"c = {i}\nREDIM s{i}$(1 TO 30000)\n"))
      + "PRINT \"fits\"\n" + _HANDLER;
    Assert.That(Run(source, dialect, true), Does.Match("^T 7  ([789]) \n$"));
  }

  /// <summary>A virtual array the expanded memory cannot hold (the emulator's EMM has 4 MiB) is error 7 as well.</summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void DimVirtual_GivenMoreThanTheExpandedMemory_ThenTheHandlerSeesError7(Dialect dialect) {
    var source = """
      DIM c AS LONG
      ON ERROR GOTO Handler
      c = 5
      DIM VIRTUAL v(1 TO 1300000) AS LONG
      PRINT "fits"

      """ + _HANDLER;
    Assert.That(Run(source, dialect, true), Is.EqualTo("T 7  5 \n"));
  }

  /// <summary>RESUME NEXT after error 7 goes on with the statement after the failed allocation, and a smaller one still succeeds.</summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void ResumeNext_GivenError7_ThenTheProgramGoesOn(Dialect dialect) {
    var source = "DIM c AS LONG, traps AS LONG\nON ERROR GOTO Handler\n" + TenArrays("") + """
      PRINT "after"; SGN(traps);
      DIM DYNAMIC small(1 TO 10) AS DWORD
      small(10) = 4
      PRINT small(10)
      END
      Handler:
      IF ERR <> 7 THEN PRINT "T"; ERR; c
      traps = traps + 1
      RESUME NEXT
      """;
    Assert.That(Run(source, dialect, true), Is.EqualTo("after 1  4 \n"));
  }

  /// <summary>
  /// Without a handler the program still ends, with the runtime's message and nothing after it. PBC
  /// 3.50 prints "Error 7 at pgm-ctr: 755" there; pbc's fatal messages are its own for every error.
  /// </summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Dim_GivenNoHandler_ThenTheProgramEnds(Dialect dialect) {
    var source = "DIM c AS LONG\n" + TenArrays("") + "PRINT \"all\"";
    var output = Run(source, dialect, true);
    Assert.That(output, Does.Contain("OUT OF ARRAY SPACE"));
    Assert.That(output, Does.Not.Contain("all"));
  }
}
