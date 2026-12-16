using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// O0012 — float demotion. PowerBASIC types a bare variable name SINGLE, so DOS-era counters are
/// floating point by accident; when one is provably integral and bounded, the x87 round trip goes.
///
/// The declines matter more than the acceptance here. Integer arithmetic WRAPS where float arithmetic
/// saturates, so a counter whose range is not pinned down would trade one wrong answer for another -
/// which is why the init, the step and the limit must all be integral constants, and the step must
/// move toward the limit.
/// </summary>
[TestFixture]
public sealed class FloatDemotionTests {

  private static IrFunction Lowered(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    var fn = module!.Functions.First(f => f.Name.Equals("main", StringComparison.OrdinalIgnoreCase));
    Mem2Reg.Run(fn);
    return fn;
  }

  private static int FloatPhis(IrFunction fn) => fn.AllInstructions.OfType<IrPhi>().Count(p => p.Type.IsIeeeFloat);

  [TestCase(false)]
  [TestCase(true)]
  public void Counter_GivenNegation_ThenDemotesOnlyWhenTheSignCannotEscape(bool escapes) {
    var expression = escapes ? "-i" : "CINT(-i)";
    var fn = Lowered($"DIM i AS SINGLE\nFOR i = 0 TO 10\nPRINT {expression}\nNEXT i");
    Assert.That(fn.AllInstructions.OfType<IrFNeg>(), Is.Not.Empty);
    Assert.That(FloatDemotion.Run(fn), Is.EqualTo(escapes ? 0 : 1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(FloatPhis(fn), escapes ? Is.GreaterThan(0) : Is.Zero);
  }

  [Test]
  public void Counter_GivenASingleCountingUpToAConstant_ThenItBecomesAnInteger() {
    var fn = Lowered("""
      DIM i AS SINGLE
      DIM t AS INTEGER
      FOR i = 1 TO 10
        t = t + 1
      NEXT i
      PRINT t
      """);
    Assume.That(FloatPhis(fn), Is.GreaterThan(0), "the counter should start out as a float phi");

    Assert.That(FloatDemotion.Run(fn), Is.EqualTo(1));
    Assert.That(FloatPhis(fn), Is.Zero, "the x87 round trip is gone");
  }

  /// <summary>A fractional step is not integral, so the counter is not an integer at all.</summary>
  [Test]
  public void Counter_GivenAFractionalStep_ThenItStaysAFloat() {
    var fn = Lowered("""
      DIM i AS SINGLE
      DIM t AS INTEGER
      FOR i = 1 TO 10 STEP 0.5
        t = t + 1
      NEXT i
      PRINT t
      """);

    Assert.That(FloatDemotion.Run(fn), Is.Zero);
    Assert.That(FloatPhis(fn), Is.GreaterThan(0));
  }

  /// <summary>
  /// A step moving AWAY from the limit never terminates. Both forms hang, but only the integer one
  /// wraps on the way - so it is refused rather than reasoned about.
  /// </summary>
  [Test]
  public void Counter_GivenAStepMovingAwayFromTheLimit_ThenItIsRefused() {
    var fn = new IrFunction("f", IrType.Void);
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var head = fn.AddBlock(new IrBasicBlock("head"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));
    entry.Append(new IrBr(head));

    var i = head.AppendPhi(new IrPhi(IrType.F32) { Name = "i" });
    head.Append(new IrCondBr(head.Append(new IrCmp(IrCmpPred.Folt, i, new IrConstantFloat(IrType.F32, 10))), body, exit));
    var next = body.Append(new IrBinary(IrBinaryOp.FSub, i, new IrConstantFloat(IrType.F32, 1)));   // counts DOWN
    body.Append(new IrBr(head));
    exit.Append(new IrRet());
    i.AddIncoming(new IrConstantFloat(IrType.F32, 1), entry);
    i.AddIncoming(next, body);

    Assert.That(FloatDemotion.Run(fn), Is.Zero, "a step away from the limit is not bounded");
  }

  /// <summary>A counter handed to something that wants a float would escape as an integer.</summary>
  [Test]
  public void Counter_GivenItIsPrintedAsAFloat_ThenItStaysAFloat() {
    var fn = Lowered("""
      DIM i AS SINGLE
      FOR i = 1 TO 10
        PRINT i
      NEXT i
      """);

    Assert.That(FloatDemotion.Run(fn), Is.Zero, "the print entry takes a float");
  }

  [Test]
  public void Function_GivenAnArmedErrorHandler_ThenItIsSkipped() {
    var fn = Lowered("""
      DIM i AS SINGLE
      DIM t AS INTEGER
      FOR i = 1 TO 10
        t = t + 1
      NEXT i
      PRINT t
      """);
    fn.HasErrorHandler = true;

    Assert.That(FloatDemotion.Run(fn), Is.Zero);
  }

  [TestCase("SINGLE", "SINGLE")]
  [TestCase("DOUBLE", "DOUBLE")]
  [TestCase("INTEGER", "SINGLE")]
  public void Accumulator_GivenABoundedIntegralCounter_ThenBothRecurrencesAreInteger(
      string counterType, string totalType) {
    var fn = Lowered($"""
      DIM i AS {counterType}
      DIM total AS {totalType}
      total = 0
      FOR i = 1 TO 10
        total = total + i
      NEXT i
      PRINT total
      """);
    Assert.That(FloatPhis(fn), Is.GreaterThan(0));

    Assert.That(FloatDemotion.Run(fn), Is.GreaterThanOrEqualTo(counterType == "INTEGER" ? 1 : 2));
    Assert.That(FloatPhis(fn), Is.Zero);
    Assert.That(fn.AllInstructions.OfType<IrBinary>().Count(b => b.Op == IrBinaryOp.FAdd), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(1.0, true)]
  [TestCase(0.5, false)]
  [TestCase(16777216.0, false)]
  public void Accumulator_GivenAConstantIncrement_ThenOnlyExactPartialSumsDemote(double delta, bool demotes) {
    var fn = Lowered($"""
      DIM i AS INTEGER
      DIM total AS SINGLE
      total = 0
      FOR i = 1 TO 3
        total = total + {delta.ToString(System.Globalization.CultureInfo.InvariantCulture)}
      NEXT i
      PRINT total
      """);

    Assert.That(FloatDemotion.Run(fn), Is.EqualTo(demotes ? 1 : 0));
    Assert.That(FloatPhis(fn), demotes ? Is.Zero : Is.GreaterThan(0));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(2.0, true)]
  [TestCase(2.5, false)]
  [TestCase(-0.0, false)]
  [TestCase(double.NaN, false)]
  [TestCase(double.PositiveInfinity, false)]
  [TestCase(16777216.0, true)]
  [TestCase(16777218.0, false)]
  public void Reset_GivenABranchWithConstantAssignments_ThenOnlyIntegralPhisDemote(double other, bool demotes) {
    var fn = new IrFunction("f", IrType.Void);
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var left = fn.AddBlock(new IrBasicBlock("left"));
    var right = fn.AddBlock(new IrBasicBlock("right"));
    var merge = fn.AddBlock(new IrBasicBlock("merge"));
    entry.Append(new IrCondBr(new IrConstantInt(IrType.I1, 1), left, right));
    left.Append(new IrBr(merge));
    right.Append(new IrBr(merge));
    var flag = merge.AppendPhi(new IrPhi(IrType.F32));
    flag.AddIncoming(new IrConstantFloat(IrType.F32, 0), left);
    flag.AddIncoming(new IrConstantFloat(IrType.F32, other), right);
    merge.Append(new IrCast(IrCastOp.FPToSIRound, flag, IrType.I16));
    merge.Append(new IrRet());

    Assert.That(FloatDemotion.Run(fn), Is.EqualTo(demotes ? 1 : 0));
    Assert.That(FloatPhis(fn), demotes ? Is.Zero : Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Counter_GivenAnUnusedComparison_ThenItDoesNotProveABound() {
    var fn = new IrFunction("f", IrType.Void);
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var head = fn.AddBlock(new IrBasicBlock("head"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    entry.Append(new IrBr(head));
    var i = head.AppendPhi(new IrPhi(IrType.F32));
    head.Append(new IrCmp(IrCmpPred.Folt, i, new IrConstantFloat(IrType.F32, 10)));
    head.Append(new IrBr(body));
    var next = body.Append(new IrBinary(IrBinaryOp.FAdd, i, new IrConstantFloat(IrType.F32, 1)));
    body.Append(new IrBr(head));
    i.AddIncoming(new IrConstantFloat(IrType.F32, 1), entry);
    i.AddIncoming(next, body);

    Assert.That(FloatDemotion.Run(fn), Is.Zero);
    Assert.That(FloatPhis(fn), Is.EqualTo(1));
  }

  [Test]
  public void Counter_GivenReversedOperands_ThenComparisonAndSubtractionKeepTheirOrder() {
    var fn = Lowered("""
      DIM i AS SINGLE
      FOR i = 1 TO 10
        PRINT CINT(20 - i)
        IF 4 < i THEN PRINT "greater"
      NEXT i
      """);

    Assert.That(FloatDemotion.Run(fn), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrBinary>().Any(b => b.Op == IrBinaryOp.Sub
      && b.Lhs is IrConstantInt { Value: 20 }), Is.True);
    Assert.That(fn.AllInstructions.OfType<IrCmp>().Any(c => c.Pred == IrCmpPred.Slt
      && c.Lhs is IrConstantInt { Value: 4 } || c.Pred == IrCmpPred.Sgt
      && c.Rhs is IrConstantInt { Value: 4 }), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Counter_GivenAnOutOfRangeIntegerConversion_ThenTheFloatConversionRemains() {
    var fn = Lowered("""
      DIM i AS SINGLE
      FOR i = 32766 TO 32767
        PRINT CINT(i)
      NEXT i
      PRINT CINT(i)
      """);

    Assert.That(FloatDemotion.Run(fn), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrCast>().Any(c => c.Op == IrCastOp.FPToSIRound
      && c.Type == IrType.I16), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
