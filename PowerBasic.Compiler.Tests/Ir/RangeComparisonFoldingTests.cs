using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class RangeComparisonFoldingTests {

  [TestCase(IrCmpPred.Eq, 24, false, 0)]
  [TestCase(IrCmpPred.Ne, 24, true, 1)]
  [TestCase(IrCmpPred.Eq, 20, false, -1)]
  [TestCase(IrCmpPred.Slt, 71, false, 1)]
  [TestCase(IrCmpPred.Slt, 70, false, -1)]
  public void Fold_GivenBoundedMultiples_WhenCompared_ThenOnlyInvariantValuesFold(
      IrCmpPred predicate, int candidate, bool reverse, int expected) {
    var argument = new IrArgument(IrType.I16, 0, "n");
    var function = new IrFunction("f", IrType.I1, [argument]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var bounded = builder.And(argument, new IrConstantInt(IrType.I16, 7));
    var product = builder.Mul(bounded, new IrConstantInt(IrType.I16, 10));
    var constant = new IrConstantInt(IrType.I16, candidate);
    var comparison = builder.Cmp(predicate, reverse ? constant : product, reverse ? product : constant);
    var ret = builder.Ret(comparison);

    RangeCheckElim.Run(function);

    AssertResult(ret, comparison, expected);
  }

  [TestCase(4, -1)] // 6554 * 10 wraps to 4, although 4 is not divisible by ten.
  [TestCase(25, 0)] // Wraparound cannot change parity.
  [TestCase(-6, -1)]
  public void Fold_GivenPotentialWrap_WhenCompared_ThenOnlyWidthCompatibleFactsSurvive(
      int candidate, int expected) {
    var argument = new IrArgument(IrType.I16, 0, "n");
    var function = new IrFunction("f", IrType.I1, [argument]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var product = builder.Mul(argument, new IrConstantInt(IrType.I16, 10));
    var comparison = builder.Cmp(IrCmpPred.Eq, product, new IrConstantInt(IrType.I16, candidate));
    var ret = builder.Ret(comparison);

    RangeCheckElim.Run(function);

    AssertResult(ret, comparison, expected);
  }

  [TestCase(-23, 0)]
  [TestCase(-21, -1)]
  public void Fold_GivenAnOffsetNegativeCongruence_WhenCompared_ThenResiduesAreRespected(
      int candidate, int expected) {
    var argument = new IrArgument(IrType.I16, 0, "n");
    var function = new IrFunction("f", IrType.I1, [argument]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var bounded = builder.And(argument, new IrConstantInt(IrType.I16, 7));
    var product = builder.Mul(bounded, new IrConstantInt(IrType.I16, -10));
    var shifted = builder.Sub(product, new IrConstantInt(IrType.I16, 1));
    var extended = builder.SExt(shifted, IrType.I32);
    var comparison = builder.Cmp(IrCmpPred.Eq, extended, new IrConstantInt(IrType.I32, candidate));
    var ret = builder.Ret(comparison);

    RangeCheckElim.Run(function);

    AssertResult(ret, comparison, expected);
  }

  [TestCase(14, 0)]
  [TestCase(10, -1)]
  public void Fold_GivenASelectOfMultiples_WhenCompared_ThenTheCommonCongruenceSurvives(
      int candidate, int expected) {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var function = new IrFunction("f", IrType.I1, [condition]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var selected = builder.Select(condition, new IrConstantInt(IrType.I16, 10),
      new IrConstantInt(IrType.I16, 30));
    var comparison = builder.Cmp(IrCmpPred.Eq, selected, new IrConstantInt(IrType.I16, candidate));
    var ret = builder.Ret(comparison);

    RangeCheckElim.Run(function);

    AssertResult(ret, comparison, expected);
  }

  [TestCase(4, -1)]
  [TestCase(5, 0)]
  public void Fold_GivenANarrowingCast_WhenCompared_ThenTheWrapModulusIsRespected(
      int candidate, int expected) {
    var argument = new IrArgument(IrType.I16, 0, "n");
    var function = new IrFunction("f", IrType.I1, [argument]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var bounded = builder.And(argument, new IrConstantInt(IrType.I16, 63));
    var product = builder.Mul(bounded, new IrConstantInt(IrType.I16, 10));
    var truncated = builder.Trunc(product, IrType.I8); // 26 * 10 wraps to 4.
    var comparison = builder.Cmp(IrCmpPred.Eq, truncated, new IrConstantInt(IrType.I8, candidate));
    var ret = builder.Ret(comparison);

    RangeCheckElim.Run(function);

    AssertResult(ret, comparison, expected);
  }

  [TestCase(14, 0)]
  [TestCase(10, -1)]
  public void Fold_GivenPhiInputsWithACommonCongruence_WhenCompared_ThenTheCommonFactSurvives(
      int candidate, int expected) {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var function = new IrFunction("f", IrType.I1, [condition]);
    var entry = function.CreateBlock("entry");
    var left = function.CreateBlock("left");
    var right = function.CreateBlock("right");
    var join = function.CreateBlock("join");
    new IrBuilder(entry).CondBr(condition, left, right);
    new IrBuilder(left).Br(join);
    new IrBuilder(right).Br(join);
    var builder = new IrBuilder(join);
    var phi = builder.Phi(IrType.I16);
    phi.AddIncoming(new IrConstantInt(IrType.I16, 10), left);
    phi.AddIncoming(new IrConstantInt(IrType.I16, 30), right);
    var comparison = builder.Cmp(IrCmpPred.Eq, phi, new IrConstantInt(IrType.I16, candidate));
    var ret = builder.Ret(comparison);

    RangeCheckElim.Run(function);

    AssertResult(ret, comparison, expected);
  }

  [Test]
  public void Decide_GivenAnUnsigned64BitWrapAndTruncation_ThenExactResiduesUseTheStoredBits() {
    var function = new IrFunction("f", IrType.Void);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var high = builder.Add(new IrConstantInt(IrType.U64, -1), new IrConstantInt(IrType.U64, 0));
    var wrapped = builder.Add(high, new IrConstantInt(IrType.U64, 1));
    var truncated = builder.Trunc(high, IrType.I8);
    var zero = builder.Cmp(IrCmpPred.Eq, wrapped, new IrConstantInt(IrType.U64, 0));
    var one = builder.Cmp(IrCmpPred.Eq, wrapped, new IrConstantInt(IrType.U64, 1));
    var minusOne = builder.Cmp(IrCmpPred.Eq, truncated, new IrConstantInt(IrType.I8, -1));
    var minusTwo = builder.Cmp(IrCmpPred.Eq, truncated, new IrConstantInt(IrType.I8, -2));
    builder.Ret();

    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Facts);
    var block = function.Entry!;
    Assert.Multiple(() => {
      // The stored values are 0 and -1: an equality with them may be proven, never refuted.
      Assert.That(facts.DecideInteger(zero, block), Is.Null.Or.True);
      Assert.That(facts.DecideInteger(one, block), Is.False);
      Assert.That(facts.DecideInteger(minusOne, block), Is.Null.Or.True);
      Assert.That(facts.DecideInteger(minusTwo, block), Is.False);
    });
  }

  private static void AssertResult(IrRet ret, IrCmp comparison, int expected) {
    if (expected < 0) {
      Assert.That(ret.Value, Is.SameAs(comparison));
      return;
    }
    Assert.That(ret.Value, Is.TypeOf<IrConstantInt>());
    Assert.That(((IrConstantInt)ret.Value!).ZeroExtended, Is.EqualTo((ulong)expected));
  }
}
