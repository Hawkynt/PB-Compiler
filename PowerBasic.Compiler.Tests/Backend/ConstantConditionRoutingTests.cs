using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #967, both halves. Without the optimizer a 32-bit compare of two constants reaches the
/// x86-16 selector unfolded - <c>NOT 0 AND NOT -1</c> is one - and the value path declined it because
/// CMP wants a register on the left. And when a body declines in a program with a shared dynamic
/// array, the routing is decided again with the array left to the other side, every user of the array
/// then declines for that split, and the body's own reason appeared in no error at all.
/// </summary>
[TestFixture]
public sealed class ConstantConditionRoutingTests {

  // the issue's program; genuine PBC 3.50 builds it and prints " 7" under DOSBox
  private const string _ISSUE = """
    DECLARE FUNCTION F&(BYVAL t AS LONG)
    FUNCTION F&(BYVAL t AS LONG)
      IF NOT 0 AND NOT -1 THEN
        F& = 1
      ELSE
        F& = t
      END IF
    END FUNCTION
    PRINT F&(7)
    """;

  // the same shape with a true condition and with a compare of two LONG constants
  private const string _VARIANTS = """
    DECLARE FUNCTION G&(BYVAL t AS LONG)
    FUNCTION G&(BYVAL t AS LONG)
      IF NOT 0 AND NOT 0 THEN G& = t + 1 ELSE G& = t
      IF 70000 = 70000 THEN G& = G& * 2
      IF 70000 < 69999 THEN G& = 0
    END FUNCTION
    PRINT G&(7)
    """;

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Build_GivenAConditionOfConstantsUnderAnd_ThenItRoutesAndPrintsWhatPbc350Prints(Dialect dialect, bool optimize)
    => AssertRuns(_ISSUE, dialect, optimize, " 7");

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Build_GivenLongConstantCompares_ThenEachTakesTheRightBranch(Dialect dialect, bool optimize)
    => AssertRuns(_VARIANTS, dialect, optimize, " 16");

  // X declines for its inline assembler; without the optimizer Y and the module body then split S
  private const string _SPLIT = """
    DECLARE SUB X()
    DECLARE SUB Y()
    DIM S() AS SHARED LONG
    SUB X()
      S(0) = 1
      ! mov bp, bp
    END SUB
    SUB Y()
      S(1) = 2
    END SUB
    REDIM S(0 TO 1)
    CALL Y
    CALL X
    PRINT S(0); S(1)
    """;

  private const string _ROOT_CAUSE = "inline asm: the block writes BP or SP";

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Build_GivenABodyThatDeclinesBesideASharedArray_ThenItsReasonComesFirst(Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_SPLIT, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    generator.EmitExecutable();
    var errors = generator.Errors.Select(error => error.ToString()).ToList();
    var all = string.Join("\n", errors);
    Assert.That(errors, Is.Not.Empty, "routing is mandatory beside the shared array");
    Assert.That(errors[0], Does.Contain("'X'").And.Contain(_ROOT_CAUSE), all);
    // without the optimizer the array splits, and the errors that only follow from X are counted
    if (errors.Any(error => error.Contains("is the direct emitter's")))
      Assert.That(errors[0], Does.Contain("follow"), all);
    Assert.That(errors.Count(error => error.Contains(_ROOT_CAUSE)), Is.EqualTo(1), all);
  }

  private static void AssertRuns(string source, Dialect dialect, bool optimize, string expected) {
    var image = IssueProgram.Build(source, dialect, optimize);
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(DosBoxRunner.Normalize(cpu.Output).Trim('\n'), Is.EqualTo(expected));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)).Trim('\n'), Is.EqualTo(expected));
  }
}
