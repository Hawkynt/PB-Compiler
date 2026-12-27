using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #957: a LOCAL dynamic array nothing has dimensioned yet, passed to a SUB that REDIMs it. The
/// descriptor the call passes carries the array's data pointer, which is still the null constant, and
/// the x86-16 selector declined the <c>ptrtoint</c> of it as "the address is not in a register". With a
/// shared dynamic array in the program routing is mandatory, so the build failed.
/// </summary>
[TestFixture]
public sealed class UndimensionedArrayArgumentTests {

  // the issue's program: a FUNCTION caller, the array as the last parameter
  private const string _ISSUE = """
    DECLARE SUB Fill(BYVAL h AS LONG, a() AS LONG)
    DECLARE FUNCTION F&()
    DIM S() AS SHARED LONG
    SUB Fill(BYVAL h AS LONG, a() AS LONG)
      REDIM a(0 TO h)
      a(0) = 7 + S(0)
    END SUB
    FUNCTION F&()
      LOCAL c() AS LONG
      CALL Fill(1, c())
      F& = c(0)
    END FUNCTION
    REDIM S(0 TO 1)
    PRINT F&
    """;

  // a SUB caller; BYTE elements as the first parameter, STRING elements as the last, and a LONG
  // array the caller dimensions itself
  private const string _VARIANTS = """
    DECLARE SUB Fill(a() AS BYTE, BYVAL h AS LONG)
    DECLARE SUB Words(BYVAL h AS LONG, w() AS STRING)
    DECLARE SUB Grow(d() AS LONG)
    DECLARE SUB Caller()
    DIM S() AS SHARED LONG
    SUB Fill(a() AS BYTE, BYVAL h AS LONG)
      REDIM a(0 TO h)
      a(h) = 40 + S(0)
    END SUB
    SUB Words(BYVAL h AS LONG, w() AS STRING)
      REDIM w(1 TO h)
      w(h) = "w" + STR$(h + S(1))
    END SUB
    SUB Grow(d() AS LONG)
      REDIM PRESERVE d(0 TO 1)
      d(1) = d(0) + 1
    END SUB
    SUB Caller()
      LOCAL b() AS BYTE, t() AS STRING, d() AS LONG
      CALL Fill(b(), 2)
      CALL Words(3, t())
      REDIM d(0 TO 0)
      d(0) = 5
      CALL Grow(d())
      PRINT b(2); t(3); UBOUND(b); UBOUND(t); d(1)
    END SUB
    REDIM S(0 TO 1)
    S(1) = 1
    CALL Caller
    """;

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Build_GivenAnUndimensionedLocalArrayPassedToASub_ThenTheSubDimensionsIt(Dialect dialect, bool optimize)
    => AssertRuns(_ISSUE, dialect, optimize, " 7");

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Build_GivenOtherElementTypesAndParameterPositions_ThenEachArrayIsDimensioned(Dialect dialect, bool optimize)
    => AssertRuns(_VARIANTS, dialect, optimize, " 40 w 4 2  3  6");

  private static void AssertRuns(string source, Dialect dialect, bool optimize, string expected) {
    var image = IssueProgram.Build(source, dialect, optimize);
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(DosBoxRunner.Normalize(cpu.Output).Trim('\n'), Is.EqualTo(expected));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)).Trim('\n'), Is.EqualTo(expected));
  }
}
