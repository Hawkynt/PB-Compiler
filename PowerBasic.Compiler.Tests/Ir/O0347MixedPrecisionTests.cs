using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class O0347MixedPrecisionTests {

  [TestCase(IrBinaryOp.FAdd)]
  [TestCase(IrBinaryOp.FSub)]
  [TestCase(IrBinaryOp.FMul)]
  public void Narrow_GivenFiniteBinary32OperandsComputedInBinary64_ThenBasicOperationNarrowsExactly(IrBinaryOp op) {
    var a = new IrArgument(IrType.I16, 0, "a");
    var b = new IrArgument(IrType.I16, 1, "b");
    var function = Function(IrType.F32, a, b);
    var block = function.Entry!;
    var af = block.Append(new IrCast(IrCastOp.SIToFP, a, IrType.F32));
    var bf = block.Append(new IrCast(IrCastOp.SIToFP, b, IrType.F32));
    var aw = block.Append(new IrCast(IrCastOp.FPExt, af, IrType.F64));
    var bw = block.Append(new IrCast(IrCastOp.FPExt, bf, IrType.F64));
    var wide = block.Append(new IrBinary(op, aw, bw));
    var trunc = block.Append(new IrCast(IrCastOp.FPTrunc, wide, IrType.F32));
    var ret = block.Append(new IrRet(trunc));

    Assert.That(FpSimplify.Run(function), Is.EqualTo(1));

    Assert.That(ret.Value, Is.TypeOf<IrBinary>());
    var narrowed = (IrBinary)ret.Value!;
    Assert.Multiple(() => {
      Assert.That(narrowed.Op, Is.EqualTo(op));
      Assert.That(narrowed.Type, Is.EqualTo(IrType.F32));
      Assert.That(narrowed.Lhs, Is.SameAs(af));
      Assert.That(narrowed.Rhs, Is.SameAs(bf));
      Assert.That(wide.Parent, Is.Null);
      Assert.That(trunc.Parent, Is.Null);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void Narrow_GivenFiniteNonZeroBinary32Divisor_ThenDivisionNarrowsExactly() {
    var a = new IrArgument(IrType.I16, 0, "a");
    var function = Function(IrType.F32, a);
    var block = function.Entry!;
    var af = block.Append(new IrCast(IrCastOp.SIToFP, a, IrType.F32));
    var divisor = new IrConstantFloat(IrType.F32, 3.0);
    var aw = block.Append(new IrCast(IrCastOp.FPExt, af, IrType.F64));
    var bw = block.Append(new IrCast(IrCastOp.FPExt, divisor, IrType.F64));
    var wide = block.Append(new IrBinary(IrBinaryOp.FDiv, aw, bw));
    var trunc = block.Append(new IrCast(IrCastOp.FPTrunc, wide, IrType.F32));
    var ret = block.Append(new IrRet(trunc));

    Assert.That(FpSimplify.Run(function), Is.EqualTo(1));

    var narrowed = ret.Value as IrBinary;
    Assert.Multiple(() => {
      Assert.That(narrowed, Is.Not.Null);
      Assert.That(narrowed!.Op, Is.EqualTo(IrBinaryOp.FDiv));
      Assert.That(narrowed.Type, Is.EqualTo(IrType.F32));
      Assert.That(narrowed.Lhs, Is.SameAs(af));
      Assert.That(narrowed.Rhs, Is.SameAs(divisor));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void Narrow_GivenDivisorMayBeZero_ThenStrictDivisionRemainsWide() {
    var a = new IrArgument(IrType.I16, 0, "a");
    var b = new IrArgument(IrType.I16, 1, "b");
    var function = Function(IrType.F32, a, b);
    var block = function.Entry!;
    var af = block.Append(new IrCast(IrCastOp.SIToFP, a, IrType.F32));
    var bf = block.Append(new IrCast(IrCastOp.SIToFP, b, IrType.F32));
    var aw = block.Append(new IrCast(IrCastOp.FPExt, af, IrType.F64));
    var bw = block.Append(new IrCast(IrCastOp.FPExt, bf, IrType.F64));
    var wide = block.Append(new IrBinary(IrBinaryOp.FDiv, aw, bw));
    var trunc = block.Append(new IrCast(IrCastOp.FPTrunc, wide, IrType.F32));
    block.Append(new IrRet(trunc));

    Assert.Multiple(() => {
      Assert.That(FpSimplify.Run(function), Is.Zero);
      Assert.That(wide.Parent, Is.SameAs(block));
      Assert.That(trunc.Parent, Is.SameAs(block));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void Narrow_GivenBinary64InputNotOriginatingInBinary32_ThenDoesNotChangePrecision() {
    var a = new IrArgument(IrType.F64, 0, "a");
    var b = new IrArgument(IrType.F64, 1, "b");
    var function = Function(IrType.F32, a, b);
    var block = function.Entry!;
    var wide = block.Append(new IrBinary(IrBinaryOp.FAdd, a, b));
    var trunc = block.Append(new IrCast(IrCastOp.FPTrunc, wide, IrType.F32));
    block.Append(new IrRet(trunc));

    Assert.Multiple(() => {
      Assert.That(FpSimplify.Run(function), Is.Zero);
      Assert.That(wide.Parent, Is.SameAs(block));
      Assert.That(trunc.Parent, Is.SameAs(block));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(64, 32)]
  [TestCase(80, 64)]
  public void Narrow_GivenExactDyadicTree_ThenEachOperationUsesNarrowPrecision(int wideBits, int narrowBits) {
    var wide = IrType.Floating(wideBits);
    var narrow = IrType.Floating(narrowBits);
    var integer = narrowBits == 32 ? IrType.I16 : IrType.I32;
    var a = new IrArgument(integer, 0, "a");
    var b = new IrArgument(integer, 1, "b");
    var function = Function(wide, a, b);
    var block = function.Entry!;
    var af = block.Append(new IrCast(IrCastOp.SIToFP, a, wide));
    var bf = block.Append(new IrCast(IrCastOp.SIToFP, b, wide));
    var sum = block.Append(new IrBinary(IrBinaryOp.FAdd, af, bf));
    var product = block.Append(new IrBinary(IrBinaryOp.FMul, sum, new IrConstantFloat(wide, 0.5)));
    var quotient = block.Append(new IrBinary(IrBinaryOp.FDiv, product, new IrConstantFloat(wide, -4)));
    var ret = block.Append(new IrRet(quotient));

    Assert.That(FpSimplify.Run(function), Is.EqualTo(3));
    Assert.Multiple(() => {
      Assert.That(function.AllInstructions.OfType<IrBinary>().Select(i => i.Type), Is.All.EqualTo(narrow));
      Assert.That(ret.Value, Is.TypeOf<IrCast>());
      Assert.That(ret.Value!.Type, Is.EqualTo(wide));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
      Assert.That(FpSimplify.Run(function), Is.Zero);
    });
  }

  [TestCase(64, 32, 16777216.0)]
  [TestCase(80, 64, 9007199254740992.0)]
  public void Narrow_GivenSumBeyondSignificandBudget_ThenKeepsWideRounding(int wideBits, int narrowBits,
      double boundary) {
    var wide = IrType.Floating(wideBits);
    var a = new IrArgument(IrType.I16, 0, "a");
    var function = Function(wide, a);
    var block = function.Entry!;
    var af = block.Append(new IrCast(IrCastOp.SIToFP, a, wide));
    var sum = block.Append(new IrBinary(IrBinaryOp.FAdd, af, new IrConstantFloat(wide, boundary)));
    block.Append(new IrRet(sum));

    Assert.That(FpSimplify.Run(function), Is.Zero);
    Assert.That(sum.Type, Is.Not.EqualTo(IrType.Floating(narrowBits)));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(64, 3.0)]
  [TestCase(80, 3.0)]
  [TestCase(64, 0.0)]
  [TestCase(80, -0.0)]
  public void Narrow_GivenUnprovenDivision_ThenRetainsPrecision(int bits, double divisor) {
    var wide = IrType.Floating(bits);
    var a = new IrArgument(IrType.I16, 0, "a");
    var function = Function(wide, a);
    var block = function.Entry!;
    var af = block.Append(new IrCast(IrCastOp.SIToFP, a, wide));
    var div = block.Append(new IrBinary(IrBinaryOp.FDiv, af, new IrConstantFloat(wide, divisor)));
    block.Append(new IrRet(div));

    Assert.That(FpSimplify.Run(function), Is.Zero);
    Assert.That(div.Parent, Is.SameAs(block));
  }

  [TestCase(64, 32, 16777216.0)]
  [TestCase(80, 64, 9007199254740992.0)]
  public void Narrow_GivenExactSignificandBoundary_ThenNarrows(int wideBits, int narrowBits, double boundary) {
    var wide = IrType.Floating(wideBits);
    var function = Function(wide);
    var block = function.Entry!;
    var sum = block.Append(new IrBinary(IrBinaryOp.FAdd, new IrConstantFloat(wide, boundary),
      new IrConstantFloat(wide, 0.0)));
    block.Append(new IrRet(sum));

    Assert.That(FpSimplify.Run(function), Is.EqualTo(1));
    Assert.That(function.AllInstructions.OfType<IrBinary>().Single().Type, Is.EqualTo(IrType.Floating(narrowBits)));
  }

  [TestCase(64, 32, -149)]
  [TestCase(80, 64, -1074)]
  public void Narrow_GivenSmallestSubnormalQuantum_ThenRejectsFurtherHalving(int wideBits, int narrowBits,
      int minExponent) {
    var wide = IrType.Floating(wideBits);
    var function = Function(wide);
    var block = function.Entry!;
    var value = new IrConstantFloat(wide, Math.ScaleB(1.0, minExponent));
    var half = new IrConstantFloat(wide, 0.5);
    var product = block.Append(new IrBinary(IrBinaryOp.FMul, value, half));
    block.Append(new IrRet(product));

    Assert.That(FpSimplify.Run(function), Is.Zero);
    Assert.That(product.Type, Is.Not.EqualTo(IrType.Floating(narrowBits)));
  }

  [TestCase(64, 127)]
  [TestCase(80, 1023)]
  public void Narrow_GivenOverflowInNarrowFormat_ThenKeepsWideResult(int bits, int maxExponent) {
    var wide = IrType.Floating(bits);
    var function = Function(wide);
    var block = function.Entry!;
    var value = new IrConstantFloat(wide, Math.ScaleB(1.0, maxExponent));
    var sum = block.Append(new IrBinary(IrBinaryOp.FAdd, value, value));
    block.Append(new IrRet(sum));

    Assert.That(FpSimplify.Run(function), Is.Zero);
    Assert.That(sum.Parent, Is.SameAs(block));
  }

  [TestCase(64, 32)]
  [TestCase(80, 64)]
  public void Narrow_GivenNegativeZeroOperand_ThenPreservesItsBitPattern(int wideBits, int narrowBits) {
    var wide = IrType.Floating(wideBits);
    var narrow = IrType.Floating(narrowBits);
    var function = Function(wide);
    var block = function.Entry!;
    var product = block.Append(new IrBinary(IrBinaryOp.FMul, new IrConstantFloat(wide, -0.0),
      new IrConstantFloat(wide, 2.0)));
    block.Append(new IrRet(product));

    Assert.That(FpSimplify.Run(function), Is.EqualTo(1));
    var operand = (IrConstantFloat)function.AllInstructions.OfType<IrBinary>().Single().Lhs;
    Assert.That(operand.SameBits(new IrConstantFloat(narrow, -0.0)), Is.True);
  }

  private static IrFunction Function(IrType result, params IrArgument[] arguments) {
    var function = new IrFunction("o0347", result, arguments);
    function.CreateBlock("entry");
    return function;
  }
}
