using System.Numerics;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class IrCongruenceAnalysisTests {

  [Test]
  public void GivenABoundedProduct_WhenComparedToAnIncompatibleResidue_ThenTheComparisonFolds() {
    var x = new IrArgument(IrType.U8, 0, "x");
    var function = new IrFunction("f", IrType.I1, [x]);
    var entry = function.CreateBlock("entry");
    var wide = entry.Append(new IrCast(IrCastOp.ZExt, x, IrType.I16));
    var product = entry.Append(new IrBinary(IrBinaryOp.Mul, wide, new IrConstantInt(IrType.I16, 3)));
    var comparison = entry.Append(new IrCmp(IrCmpPred.Eq, product, new IrConstantInt(IrType.I16, 2)));
    var ret = entry.Append(new IrRet(comparison));
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Facts);

    Assert.Multiple(() => {
      Assert.That(facts.CongruenceAt(product, entry).Modulus, Is.EqualTo(new BigInteger(3)));
      Assert.That(facts.CongruenceAt(product, entry).Residue, Is.EqualTo(BigInteger.Zero));
      Assert.That(facts.Decide(comparison, entry), Is.False);
      Assert.That(RangeCheckElim.Run(function), Is.EqualTo(1));
      Assert.That(ret.Value, Is.TypeOf<IrConstantInt>());
      Assert.That(((IrConstantInt)ret.Value!).IsZero, Is.True);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void GivenWrappingMultiplication_WhenTheModulusDoesNotDivideTheWord_ThenTheFactIsForgotten() {
    var x = new IrArgument(IrType.U16, 0, "x");
    var function = new IrFunction("f", IrType.I1, [x]);
    var entry = function.CreateBlock("entry");
    var product = entry.Append(new IrBinary(IrBinaryOp.Mul, x, new IrConstantInt(IrType.U16, 3)));
    var comparison = entry.Append(new IrCmp(IrCmpPred.Eq, product, new IrConstantInt(IrType.U16, 2)));
    entry.Append(new IrRet(comparison));
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Facts);

    Assert.Multiple(() => {
      Assert.That(facts.CongruenceAt(product, entry).Modulus, Is.EqualTo(BigInteger.One));
      Assert.That(facts.Decide(comparison, entry), Is.Null,
        "43691 * 3 wraps to 65537 mod 65536 = 1; 21846 * 3 wraps to 2");
    });
  }

  [Test]
  public void GivenAnEvenProductOfAnUnknownQuotient_WhenComparedToOne_ThenEqualityIsImpossible() {
    var x = new IrArgument(IrType.I16, 0, "x");
    var function = new IrFunction("f", IrType.I1, [x]);
    var entry = function.CreateBlock("entry");
    var two = new IrConstantInt(IrType.I16, 2);
    var quotient = entry.Append(new IrBinary(IrBinaryOp.SDiv, x, two));
    var product = entry.Append(new IrBinary(IrBinaryOp.Mul, quotient, two));
    var comparison = entry.Append(new IrCmp(IrCmpPred.Ne, product, new IrConstantInt(IrType.I16, 1)));
    entry.Append(new IrRet(comparison));
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Facts);

    Assert.Multiple(() => {
      Assert.That(facts.CongruenceAt(product, entry).Modulus, Is.EqualTo(new BigInteger(2)));
      Assert.That(facts.KnownBits(product).AreZero(1), Is.True);
      Assert.That(facts.Decide(comparison, entry), Is.True);
    });
  }

  [Test]
  public void GivenASelectAndADominatingGuard_WhenOnlyOneResidueFits_ThenAllDomainsBecomeExact() {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var function = new IrFunction("f", IrType.I16, [condition]);
    var entry = function.CreateBlock("entry");
    var small = function.CreateBlock("small");
    var large = function.CreateBlock("large");
    var join = function.CreateBlock("join");
    var choice = entry.Append(new IrSelect(condition, new IrConstantInt(IrType.I16, 1),
      new IrConstantInt(IrType.I16, 7)));
    var guard = entry.Append(new IrCmp(IrCmpPred.Sle, choice, new IrConstantInt(IrType.I16, 4)));
    entry.Append(new IrCondBr(guard, small, large));
    small.Append(new IrBr(join));
    large.Append(new IrBr(join));
    join.Append(new IrRet(choice));
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Facts);

    Assert.Multiple(() => {
      Assert.That(facts.RangeAt(choice, entry), Is.EqualTo(new ValueRange(1, 7)));
      Assert.That(facts.CongruenceAt(choice, entry).Modulus, Is.EqualTo(new BigInteger(6)));
      Assert.That(facts.KnownBits(choice).AreOne(1), Is.True);
      Assert.That(facts.RangeAt(choice, small), Is.EqualTo(ValueRange.Of(1)));
      Assert.That(facts.CongruenceAt(choice, small).Modulus, Is.EqualTo(BigInteger.Zero));
      Assert.That(facts.KnownBitsAt(choice, small).AreZero(0xfffe), Is.True);
      Assert.That(facts.RangeAt(choice, large), Is.EqualTo(ValueRange.Of(7)));
      Assert.That(facts.RangeAt(choice, join), Is.EqualTo(new ValueRange(1, 7)));
    });
  }

  [Test]
  public void GivenALoopPhiWithAnOddSeedAndEvenStride_WhenSolved_ThenTheLowBitRemainsOne() {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var function = new IrFunction("f", IrType.I16, [condition]);
    var entry = function.CreateBlock("entry");
    var loop = function.CreateBlock("loop");
    var exit = function.CreateBlock("exit");
    entry.Append(new IrBr(loop));
    var phi = loop.AppendPhi(new IrPhi(IrType.I16));
    phi.AddIncoming(new IrConstantInt(IrType.I16, 1), entry);
    var next = loop.Append(new IrBinary(IrBinaryOp.Add, phi, new IrConstantInt(IrType.I16, 2)));
    phi.AddIncoming(next, loop);
    loop.Append(new IrCondBr(condition, loop, exit));
    exit.Append(new IrRet(phi));
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Facts);

    Assert.Multiple(() => {
      Assert.That(facts.CongruenceAt(phi, loop).Modulus, Is.EqualTo(new BigInteger(2)));
      Assert.That(facts.KnownBits(phi).AreOne(1), Is.True);
    });
  }

  [TestCase(0)]
  [TestCase(1)]
  [TestCase(127)]
  [TestCase(128)]
  [TestCase(255)]
  public void GivenAByteConstant_WhenExtendedOrTruncated_ThenTheCanonicalPatternIsPreserved(int pattern) {
    var function = new IrFunction("f", IrType.I16);
    var entry = function.CreateBlock("entry");
    var value = new IrConstantInt(IrType.U8, pattern);
    var signed = entry.Append(new IrCast(IrCastOp.SExt, value, IrType.I16));
    var zero = entry.Append(new IrCast(IrCastOp.ZExt, value, IrType.I16));
    var truncated = entry.Append(new IrCast(IrCastOp.Trunc, signed, IrType.U8));
    entry.Append(new IrRet(signed));
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Facts);
    var signedValue = unchecked((sbyte)pattern);

    Assert.Multiple(() => {
      Assert.That(facts.RangeAt(signed, entry), Is.EqualTo(ValueRange.Of(signedValue)));
      Assert.That(facts.RangeAt(zero, entry), Is.EqualTo(ValueRange.Of(pattern)));
      Assert.That(facts.CongruenceAt(truncated, entry).Residue, Is.EqualTo(new BigInteger(pattern)));
      Assert.That(facts.CongruenceAt(truncated, entry).Modulus, Is.EqualTo(BigInteger.Zero));
    });
  }

  [Test]
  public void GivenAnUnknownLoadOrWideValue_WhenQueried_ThenNoCongruenceIsInvented() {
    var pointer = new IrArgument(IrType.Ptr, 0, "p");
    var wide = new IrArgument(IrType.I128, 1, "wide");
    var function = new IrFunction("f", IrType.U64, [pointer, wide]);
    var entry = function.CreateBlock("entry");
    var load = entry.Append(new IrLoad(IrType.U64, pointer));
    entry.Append(new IrRet(load));
    var analyses = new IrAnalysisManager(function);
    var facts = analyses.Get(IrAnalyses.Facts);

    Assert.Multiple(() => {
      Assert.That(facts.CongruenceAt(load, entry).Modulus, Is.EqualTo(BigInteger.One));
      Assert.That(facts.CongruenceAt(wide, entry).Modulus, Is.EqualTo(BigInteger.One));
      Assert.That(facts.RangeAt(load, entry), Is.EqualTo(ValueRange.Top));
      Assert.That(analyses.IsCached(IrAnalyses.Congruences), Is.True);
    });
    analyses.Invalidate(IrPreservedAnalyses.Preserve(IrAnalyses.Facts, IrAnalyses.Congruences));
    Assert.That(analyses.IsCached(IrAnalyses.Facts), Is.False);
    Assert.That(analyses.IsCached(IrAnalyses.Congruences), Is.False);
  }

  [Test]
  public void GivenABoundedMultiply_WhenAnAndKeepsEveryPossibleBit_ThenTheIdentityIsRemoved() {
    var x = new IrArgument(IrType.U8, 0, "x");
    var function = new IrFunction("f", IrType.I16, [x]);
    var entry = function.CreateBlock("entry");
    var wide = entry.Append(new IrCast(IrCastOp.ZExt, x, IrType.I16));
    var product = entry.Append(new IrBinary(IrBinaryOp.Mul, wide, new IrConstantInt(IrType.I16, 3)));
    var masked = entry.Append(new IrBinary(IrBinaryOp.And, product, new IrConstantInt(IrType.I16, 1023)));
    var ret = entry.Append(new IrRet(masked));

    Assert.That(KnownBitsSimplify.Run(function), Is.EqualTo(1));
    Assert.That(ret.Value, Is.SameAs(product));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void GivenEveryBytePattern_WhenArithmeticAndCastsAreComposed_ThenEveryConcreteResultFitsTheFacts() {
    var x = new IrArgument(IrType.U8, 0, "x");
    var function = new IrFunction("f", IrType.I16, [x]);
    var entry = function.CreateBlock("entry");
    var bounded = entry.Append(new IrBinary(IrBinaryOp.And, x, new IrConstantInt(IrType.U8, 63)));
    var triple = entry.Append(new IrBinary(IrBinaryOp.Mul, bounded, new IrConstantInt(IrType.U8, 3)));
    var offset = entry.Append(new IrBinary(IrBinaryOp.Add, triple, new IrConstantInt(IrType.U8, 1)));
    var wrapped = entry.Append(new IrBinary(IrBinaryOp.Mul, offset, new IrConstantInt(IrType.U8, 5)));
    var signed = entry.Append(new IrCast(IrCastOp.SExt, wrapped, IrType.I16));
    var truncated = entry.Append(new IrCast(IrCastOp.Trunc, signed, IrType.U8));
    var zero = entry.Append(new IrCast(IrCastOp.ZExt, truncated, IrType.I16));
    entry.Append(new IrRet(zero));
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Facts);

    (IrValue Value, Func<int, int> Evaluate)[] cases = [
      (bounded, n => n & 63),
      (triple, n => (n & 63) * 3),
      (offset, n => (n & 63) * 3 + 1),
      (wrapped, n => ((n & 63) * 3 + 1) * 5 & 255),
      (signed, n => unchecked((sbyte)(((n & 63) * 3 + 1) * 5))),
      (truncated, n => ((n & 63) * 3 + 1) * 5 & 255),
      (zero, n => ((n & 63) * 3 + 1) * 5 & 255),
    ];

    foreach (var (value, evaluate) in cases) {
      var congruence = facts.CongruenceAt(value, entry);
      var range = facts.RangeAt(value, entry);
      var bits = facts.KnownBitsAt(value, entry);
      for (var n = 0; n <= byte.MaxValue; ++n) {
        var actual = evaluate(n);
        var pattern = (ulong)(actual & ((1 << value.Type.Bits) - 1));
        Assert.That(congruence.Contains(pattern), Is.True, $"congruence for {value} at input {n}");
        Assert.That(range.Contains(actual), Is.True, $"range for {value} at input {n}");
        Assert.That(pattern & bits.Zero, Is.Zero, $"known zero at input {n}");
        Assert.That(pattern & bits.One, Is.EqualTo(bits.One), $"known one at input {n}");
      }
    }
  }

  [Test]
  public void GivenEqualPatternsWithDifferentSignedness_WhenComparedForEquality_ThenTheyAreEqual() {
    var function = new IrFunction("f", IrType.I1);
    var entry = function.CreateBlock("entry");
    var equality = entry.Append(new IrCmp(IrCmpPred.Eq, new IrConstantInt(IrType.I8, -1),
      new IrConstantInt(IrType.U8, 255)));
    entry.Append(new IrRet(equality));
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Facts);

    Assert.That(facts.Decide(equality, entry), Is.True);
  }

  [Test]
  public void GivenTwoIndependentResidues_WhenReduced_ThenTheirIntersectionUsesBothModuli() {
    var oddModulus = new ValueCongruence(3, 1);
    var lowBits = new ValueCongruence(4, 3);
    var intersection = oddModulus.Meet(lowBits);
    Assert.Multiple(() => {
      Assert.That(intersection, Is.EqualTo(new ValueCongruence(12, 7)));
      Assert.That(oddModulus.Meet(new ValueCongruence(6, 2)), Is.Null);
      Assert.That(ValueCongruence.Exact(1).Subtract(ValueCongruence.Exact(2)).Wrap(8),
        Is.EqualTo(ValueCongruence.Exact(255)));
      Assert.That(new ValueCongruence(6, 5).Wrap(8), Is.EqualTo(new ValueCongruence(2, 1)));
    });
  }
}
