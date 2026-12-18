using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class FactProvenRemainderTests {

  [TestCase(true, 10, 5, 0, 0)]
  [TestCase(false, 10, 5, 0, 0)]
  [TestCase(true, 10, -5, 0, 0)]
  [TestCase(true, 10, 5, 2, 2)]
  [TestCase(true, 10, 3, 0, null)]
  public void Fold_GivenBoundedArithmetic_WhenResidueIsKnown_ThenReturnsLiteral(
      bool signed, int factor, int divisor, int offset, int? expected) {
    var type = IrType.Integer(16, signed);
    var x = new IrArgument(type, 0, "x");
    var function = new IrFunction("f", type, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var bounded = builder.And(x, new IrConstantInt(type, 255));
    var product = builder.Binary(IrBinaryOp.Mul, bounded, new IrConstantInt(type, factor));
    IrValue dividend = offset == 0 ? product
      : builder.Binary(IrBinaryOp.Add, product, new IrConstantInt(type, offset));
    var remainder = builder.Binary(signed ? IrBinaryOp.SRem : IrBinaryOp.URem,
      dividend, new IrConstantInt(type, divisor));
    var ret = builder.Ret(remainder);

    KnownBitsSimplify.Run(function);

    Assert.That(IrVerifier.Verify(function), Is.Empty);
    if (expected is { } result)
      Assert.That(ret.Value, Is.TypeOf<IrConstantInt>().With.Property("Value").EqualTo((long)result));
    else
      Assert.That(ret.Value, Is.SameAs(remainder));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Fold_GivenPotentiallyWrappingMultiply_ThenOddDivisorRemains(bool signed) {
    var type = IrType.Integer(16, signed);
    var x = new IrArgument(type, 0, "x");
    var function = new IrFunction("f", type, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var product = builder.Binary(IrBinaryOp.Mul, x, new IrConstantInt(type, 10));
    var remainder = builder.Binary(signed ? IrBinaryOp.SRem : IrBinaryOp.URem,
      product, new IrConstantInt(type, 5));
    var ret = builder.Ret(remainder);

    KnownBitsSimplify.Run(function);

    Assert.That(ret.Value, Is.SameAs(remainder));
  }

  [TestCase(0)]
  [TestCase(-1)]
  public void Fold_GivenPotentiallyTrappingDivisor_ThenRemainderRemains(int divisor) {
    var x = new IrArgument(IrType.I16, 0, "x");
    var function = new IrFunction("f", IrType.I16, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var ret = builder.Ret(builder.Binary(IrBinaryOp.SRem, x, new IrConstantInt(IrType.I16, divisor)));
    var remainder = ret.Value;

    KnownBitsSimplify.Run(function);

    Assert.That(ret.Value, Is.SameAs(remainder));
  }

  [Test]
  public void Fold_GivenCheckedMultiply_ThenResultIsZeroAndOverflowPathSurvives() {
    var x = new IrArgument(IrType.I16, 0, "x");
    var function = new IrFunction("f", IrType.I16, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var trap = function.CreateBlock("overflow");
    var ok = function.CreateBlock("ok");
    var product = builder.Binary(IrBinaryOp.Mul, builder.SExt(x, IrType.I32),
      new IrConstantInt(IrType.I32, 10));
    var outside = builder.Or(
      builder.Cmp(IrCmpPred.Slt, product, new IrConstantInt(IrType.I32, short.MinValue)),
      builder.Cmp(IrCmpPred.Sgt, product, new IrConstantInt(IrType.I32, short.MaxValue)));
    var guard = builder.CondBr(outside, trap, ok);
    builder.Position(trap);
    builder.Unreachable();
    builder.Position(ok);
    var narrow = builder.Trunc(product, IrType.I16);
    var ret = builder.Ret(builder.Binary(IrBinaryOp.SRem, narrow, new IrConstantInt(IrType.I16, 5)));

    KnownBitsSimplify.Run(function);

    Assert.Multiple(() => {
      Assert.That(ret.Value, Is.TypeOf<IrConstantInt>().With.Property("Value").EqualTo(0L));
      Assert.That(guard.Condition, Is.SameAs(outside));
      Assert.That(product.Parent, Is.Not.Null);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(true, -2)]
  [TestCase(false, null)]
  public void Fold_GivenNonzeroResidue_WhenDividendSignIsKnownOrUnknown_ThenRespectsSignedRemainder(
      bool negative, int? expected) {
    var type = IrType.I16;
    var x = new IrArgument(IrType.I8, 0, "x");
    var function = new IrFunction("f", type, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var extended = builder.SExt(x, type);
    IrValue factor = negative
      ? builder.Binary(IrBinaryOp.Sub, new IrConstantInt(type, -256), extended)
      : extended;
    var product = builder.Binary(IrBinaryOp.Mul, factor, new IrConstantInt(type, 10));
    var dividend = builder.Binary(IrBinaryOp.Sub, product, new IrConstantInt(type, 2));
    var remainder = builder.Binary(IrBinaryOp.SRem, dividend, new IrConstantInt(type, 5));
    var ret = builder.Ret(remainder);

    KnownBitsSimplify.Run(function);

    if (expected is { } result)
      Assert.That(ret.Value, Is.TypeOf<IrConstantInt>().With.Property("Value").EqualTo((long)result));
    else
      Assert.That(ret.Value, Is.SameAs(remainder));
  }

  [Test]
  public void Fold_GivenWrappingMultipleOfPowerOfTwo_ThenRemainderIsZero() {
    var type = IrType.I16;
    var x = new IrArgument(type, 0, "x");
    var function = new IrFunction("f", type, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var product = builder.Binary(IrBinaryOp.Mul, x, new IrConstantInt(type, 12));
    var ret = builder.Ret(builder.Binary(IrBinaryOp.SRem, product, new IrConstantInt(type, 4)));

    KnownBitsSimplify.Run(function);

    Assert.That(ret.Value, Is.TypeOf<IrConstantInt>().With.Property("Value").EqualTo(0L));
  }

  [Test]
  public void Fold_GivenSignExtendedTruthValue_ThenAmbiguousSignedResidueRemains() {
    var type = IrType.I16;
    var x = new IrArgument(IrType.I1, 0, "x");
    var function = new IrFunction("f", type, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var product = builder.Binary(IrBinaryOp.Mul, builder.SExt(x, type),
      new IrConstantInt(type, 10));
    var dividend = builder.Binary(IrBinaryOp.Add, product, new IrConstantInt(type, 2));
    var remainder = builder.Binary(IrBinaryOp.SRem, dividend, new IrConstantInt(type, 5));
    var ret = builder.Ret(remainder);

    KnownBitsSimplify.Run(function);

    // BASIC true is -1 after sign extension, so the two possible remainders are -3 and 2.
    Assert.That(ret.Value, Is.SameAs(remainder));
  }

  [Test]
  public void Fold_GivenAnObservableCallOperand_ThenDeadCodeEliminationKeepsTheCall() {
    var type = IrType.I16;
    var function = new IrFunction("f", type, []);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var observe = new IrFunction("observe", type, []);
    var call = builder.Call(type, observe);
    var bounded = builder.And(call, new IrConstantInt(type, 255));
    var product = builder.Binary(IrBinaryOp.Mul, bounded, new IrConstantInt(type, 10));
    var ret = builder.Ret(builder.Binary(IrBinaryOp.SRem, product, new IrConstantInt(type, 5)));

    KnownBitsSimplify.Run(function);
    Dce.Run(function);

    Assert.Multiple(() => {
      Assert.That(ret.Value, Is.TypeOf<IrConstantInt>().With.Property("Value").EqualTo(0L));
      Assert.That(call.Parent, Is.Not.Null);
    });
  }
}
