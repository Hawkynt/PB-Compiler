using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #924: a <c>SELECT CASE</c> with two or more arms after a label nothing reaches. The subject is
/// computed in the label's block and read again by the second arm's test; with no path into the
/// label, the dominator tree calls both blocks dominated by nothing, and the MIR verifier rejected the
/// program. Dead code has no execution on which a value could be stale, so it is not constrained.
/// </summary>
[TestFixture]
public sealed class DeadLabelSelectTests {

  private const string _MAIN = """
    DIM c AS LONG
    PRINT "start"
    END
    Again:
    SELECT CASE c
      CASE 1
        PRINT "one"
      CASE 2
        PRINT "two"
    END SELECT
    """;

  private const string _PROCEDURE = """
    DECLARE SUB S(BYVAL c AS LONG)
    SUB S(BYVAL c AS LONG)
      PRINT "in"; c
      EXIT SUB
    Again:
      SELECT CASE c
        CASE 1
          PRINT "one"
        CASE 2, 3
          PRINT "two"
        CASE ELSE
          PRINT "else"
      END SELECT
    END SUB
    CALL S(2)
    """;

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Compile_GivenASelectAfterAnUnreachedLabel_ThenCompilesAndSkipsIt(Dialect dialect, bool optimize) {
    AssertRuns(_MAIN, dialect, optimize, "start\n");
    AssertRuns(_PROCEDURE, dialect, optimize, "in 2 \n");
  }

  private static void AssertRuns(string source, Dialect dialect, bool optimize, string expected) {
    var image = IssueProgram.Build(source, dialect, optimize);
    Assert.That(Cpu8086.Run(image).Output.Replace("\r", ""), Is.EqualTo(expected));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)), Is.EqualTo(DosBoxRunner.Normalize(expected)));
  }

  [Test]
  public void Verify_GivenAUseInDeadCodeThatNoDominatorReaches_ThenItIsNotAnError() {
    var argument = new IrArgument(IrType.I16, 0, "a");
    var fn = new IrFunction("f", IrType.Void, [argument]);
    var entry = fn.CreateBlock("entry");
    var label = fn.CreateBlock("lbl.dead");
    var test = fn.CreateBlock("dead.test");
    var exit = fn.CreateBlock("dead.exit");
    entry.Append(new IrRet());
    var value = label.Append(new IrBinary(IrBinaryOp.Add, argument, new IrConstantInt(IrType.I16, 1)));
    label.Append(new IrBr(test));
    var compare = test.Append(new IrCmp(IrCmpPred.Eq, value, new IrConstantInt(IrType.I16, 2)));
    test.Append(new IrCondBr(compare, exit, exit));
    exit.Append(new IrRet());

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Verify_GivenAnAddressTakenBlockReadingAValueItDoesNotDominate_ThenItIsStillAnError() {
    var argument = new IrArgument(IrType.I16, 0, "a");
    var fn = new IrFunction("f", IrType.Ptr, [argument]);
    var entry = fn.CreateBlock("entry");
    var dead = fn.CreateBlock("dead");
    var handler = fn.CreateBlock("lbl.handler");
    entry.Append(new IrRet(new IrBlockAddress(handler)));
    var value = dead.Append(new IrBinary(IrBinaryOp.Add, argument, new IrConstantInt(IrType.I16, 1)));
    dead.Append(new IrBr(handler));
    handler.Append(new IrBinary(IrBinaryOp.Add, value, new IrConstantInt(IrType.I16, 1)));
    handler.Append(new IrRet(new IrNullPtr()));

    Assert.That(IrVerifier.Verify(fn), Has.Some.Contains("does not dominate use in 'lbl.handler'"));
  }
}
