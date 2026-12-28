using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// <c>x + C</c> against <c>x</c> (#1008): when the range of <c>x</c> keeps the sum from wrapping, the
/// order is the sign of <c>C</c>. Intervals cannot decide it - both sides overlap - and the order
/// relations come from branch facts only, so the pb36 edge-safe FOR guard <c>limit + step &lt; limit</c>
/// over a limit such as <c>LEN</c> stood, and with it a second copy of every such loop.
/// </summary>
[TestFixture]
public sealed class OffsetRelationTests {

  /// <summary><c>x = arg AND mask</c>, so <c>x</c> lies in [0, mask], and a comparison of <c>x op k</c> with <c>x</c>.</summary>
  private static bool? Decide(IrType type, long mask, IrBinaryOp op, long k, IrCmpPred pred, bool sumOnTheLeft = true, bool constantFirst = false) {
    var argument = new IrArgument(type, 0, "a");
    var function = new IrFunction("f", IrType.I1, [argument]);
    var block = function.CreateBlock("entry");
    var b = new IrBuilder(block);
    var x = b.And(argument, new IrConstantInt(type, mask));
    var constant = new IrConstantInt(type, k);
    var sum = constantFirst ? b.Binary(op, constant, x) : b.Binary(op, x, constant);
    var compare = sumOnTheLeft ? b.Cmp(pred, sum, x) : b.Cmp(pred, x, sum);
    b.Ret(compare);
    return new IrAnalysisManager(function).Get(IrAnalyses.Facts).Decide(compare, block);
  }

  [TestCase(IrCmpPred.Slt, false)]
  [TestCase(IrCmpPred.Sle, false)]
  [TestCase(IrCmpPred.Sgt, true)]
  [TestCase(IrCmpPred.Sge, true)]
  [TestCase(IrCmpPred.Eq, false)]
  [TestCase(IrCmpPred.Ne, true)]
  public void Decide_GivenASumThatCannotWrap_ThenItsOrderAgainstTheValueIsTheConstantsSign(IrCmpPred pred, bool expected)
    => Assert.That(Decide(IrType.I16, 0x0FFF, IrBinaryOp.Add, 2, pred), Is.EqualTo(expected));

  [TestCase(IrCmpPred.Slt, true)]
  [TestCase(IrCmpPred.Sge, false)]
  public void Decide_GivenTheValueOnTheLeft_ThenTheOrderIsReversed(IrCmpPred pred, bool expected)
    => Assert.That(Decide(IrType.I16, 0x0FFF, IrBinaryOp.Add, 2, pred, sumOnTheLeft: false), Is.EqualTo(expected));

  [Test]
  public void Decide_GivenTheConstantFirst_ThenTheSumIsStillRecognized()
    => Assert.That(Decide(IrType.I16, 0x0FFF, IrBinaryOp.Add, 2, IrCmpPred.Slt, constantFirst: true), Is.False);

  [TestCase(3, IrCmpPred.Slt, true)]
  [TestCase(0, IrCmpPred.Eq, true)]
  public void Decide_GivenADifference_ThenItIsTheNegatedConstant(long k, IrCmpPred pred, bool expected)
    => Assert.That(Decide(IrType.I16, 0x0FFF, IrBinaryOp.Sub, k, pred), Is.EqualTo(expected));

  [Test]
  public void Decide_GivenADifferenceOfAValueOfTheWholeRange_ThenItIsUndecided()
    => Assert.That(Decide(IrType.I8, -1, IrBinaryOp.Sub, 1, IrCmpPred.Slt), Is.Null, "-128 - 1 wraps to 127");

  [Test]
  public void Decide_GivenADifferenceDownToTheLowerEdge_ThenItIsDecided()
    => Assert.That(Decide(IrType.I8, 0x7F, IrBinaryOp.Sub, 1, IrCmpPred.Slt), Is.True, "[0, 127] - 1 is [-1, 126]");

  [TestCase(0x7D, 2, true, TestName = "Decide_GivenASumReachingTheEdgeExactly_ThenItIsDecided")]
  [TestCase(0x7E, 1, true, TestName = "Decide_GivenTheLargestValueOneBelowTheEdge_ThenItIsDecided")]
  [TestCase(0x7E, 2, false, TestName = "Decide_GivenASumOnePastTheEdge_ThenItIsUndecided")]
  [TestCase(0x7F, 1, false, TestName = "Decide_GivenTheEdgeItself_ThenItIsUndecided")]
  public void Decide_AtTheRangeEdgeOfAByte(long mask, long k, bool decided)
    => Assert.That(Decide(IrType.I8, mask, IrBinaryOp.Add, k, IrCmpPred.Slt), decided ? Is.False : Is.Null);

  [TestCase(IrCmpPred.Ult, false)]
  [TestCase(IrCmpPred.Uge, true)]
  public void Decide_GivenAnUnsignedSum_ThenTheUnsignedOrderIsDecided(IrCmpPred pred, bool expected)
    => Assert.That(Decide(IrType.U16, 0x0FFF, IrBinaryOp.Add, 2, pred), Is.EqualTo(expected));

  [Test]
  public void Decide_GivenAnUnsignedSumPastItsEdge_ThenItIsUndecided()
    => Assert.That(Decide(IrType.U16, 0xFFFF, IrBinaryOp.Add, 2, IrCmpPred.Ult), Is.Null);

  [Test]
  public void Decide_GivenAProductOfTheValue_ThenTheRuleDoesNotApply()
    => Assert.That(Decide(IrType.I16, 0x0FFF, IrBinaryOp.Mul, 2, IrCmpPred.Slt), Is.Null);

  private static IrFunction Main(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var compiled = IrBackendModule.TryCompile(model, new IrBackendOptions { Target = IrBackendTarget.C, Optimize = true, RecoverIntegerArithmetic = true }, out var declined);
    Assert.That(compiled, Is.Not.Null, declined);
    return compiled!.Module.FindFunction("main")!;
  }

  private static bool HasEdgeCopy(IrFunction function)
    => function.Blocks.Any(block => block.Label.StartsWith("edge.", StringComparison.Ordinal) || block.Label.Contains(".edge.", StringComparison.Ordinal));

  [Test]
  public void Pb36_GivenALoopToALength_ThenItHasNoEdgeSafeCopy() {
    var main = Main("INPUT s$\nFOR k& = 1 TO LEN(s$) STEP 2\n  x& = x& + k&\nNEXT k&\nPRINT x&\n");

    Assert.That(HasEdgeCopy(main), Is.False, "LEN is at most 32767, two below it cannot reach LONG's edge");
  }

  [Test]
  public void Pb36_GivenALoopToALimitOfAnyValue_ThenItKeepsItsEdgeSafeCopy() {
    var main = Main("INPUT n&\nFOR k& = 1 TO n& STEP 2\n  x& = x& + k&\nNEXT k&\nPRINT x&\n");

    Assert.That(HasEdgeCopy(main), Is.True, "n may be 2147483647, where the counter wraps");
  }

  private static string Run(string source, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image).Output;
  }

  [TestCase("")]
  [TestCase("ABCDEFG")]
  public void Pb36_GivenALoopToALength_ThenItPrintsWhatPb35Prints(string text) {
    var source = $$"""
      s$ = "{{text}}"
      FOR k& = 1 TO LEN(s$) STEP 2
        x& = x& + k& * ASC(MID$(s$, k&, 1))
      NEXT k&
      PRINT x&; k&
      """;
    Assert.That(Run(source, Dialect.Pb36), Is.EqualTo(Run(source, Dialect.Pb35)));
  }
}
