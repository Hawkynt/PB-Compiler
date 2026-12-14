using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ExtensionEliminationTests {

  [TestCase(IrCastOp.ZExt, IrBinaryOp.And, 255L, true)]
  [TestCase(IrCastOp.SExt, IrBinaryOp.And, 127L, true)]
  [TestCase(IrCastOp.SExt, IrBinaryOp.Or, -128L, true)]
  [TestCase(IrCastOp.SExt, IrBinaryOp.And, 255L, false)]
  [TestCase(IrCastOp.ZExt, IrBinaryOp.Or, -128L, false)]
  [TestCase(IrCastOp.ZExt, IrBinaryOp.And, 256L, false)]
  public void Run_GivenKnownOrUnknownHighBits_ThenOnlyLosslessRoundTripsDisappear(
      IrCastOp extension, IrBinaryOp operation, long mask, bool expected) {
    var x = new IrArgument(IrType.I32, 0);
    var fn = new IrFunction("f", IrType.I32, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var value = b.Binary(operation, x, new IrConstantInt(IrType.I32, mask));
    var roundTrip = b.Cast(extension, b.Trunc(value, IrType.I8), IrType.I32);
    var ret = b.Ret(roundTrip);

    KnownBitsSimplify.Run(fn);

    Assert.That(ret.Value, Is.SameAs(expected ? (IrValue)value : roundTrip));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false, true)]
  [TestCase(true, true)]
  [TestCase(false, false)]
  [TestCase(true, false)]
  public void Run_GivenSelectOrPhi_ThenRoundTripDisappearsOnlyWithCommonHighBits(bool phi, bool common) {
    var x = new IrArgument(IrType.I32, 0);
    var cond = new IrArgument(IrType.I1, 1);
    var fn = new IrFunction("f", IrType.I32, [x, cond]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var left = b.And(x, new IrConstantInt(IrType.I32, 127));
    var right = b.And(x, new IrConstantInt(IrType.I32, common ? 63 : 255));
    IrValue value;
    if (phi) {
      var yes = fn.CreateBlock("yes");
      var no = fn.CreateBlock("no");
      var join = fn.CreateBlock("join");
      b.CondBr(cond, yes, no);
      new IrBuilder(yes).Br(join);
      new IrBuilder(no).Br(join);
      b = new IrBuilder(join);
      var merged = b.Phi(IrType.I32);
      merged.AddIncoming(left, yes);
      merged.AddIncoming(right, no);
      value = merged;
    } else {
      value = b.Select(cond, left, right);
    }
    var extension = b.SExt(b.Trunc(value, IrType.I8), IrType.I32);
    var ret = b.Ret(extension);

    KnownBitsSimplify.Run(fn);

    Assert.That(ret.Value, Is.SameAs(common ? value : extension));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_GivenForwardedMemoryAndFloatConsumer_ThenOnlyEquivalentRoundTripDisappears() {
    var x = new IrArgument(IrType.I32, 0);
    var fn = new IrFunction("f", IrType.F64, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var cell = b.Alloca(IrType.I32);
    var value = b.And(x, new IrConstantInt(IrType.I32, 255));
    b.Store(value, cell);
    var load = b.Load(IrType.I32, cell);
    var roundTrip = b.ZExt(b.Trunc(load, IrType.I8), IrType.I32);
    var real = b.Cast(IrCastOp.SIToFP, roundTrip, IrType.F64);
    b.Ret(real);

    Mem2Reg.Run(fn);
    KnownBitsSimplify.Run(fn);

    Assert.That(real.Value, Is.SameAs(value));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(IrCastOp.ZExt, IrBinaryOp.And, 4294967295L)]
  [TestCase(IrCastOp.SExt, IrBinaryOp.And, 2147483647L)]
  [TestCase(IrCastOp.SExt, IrBinaryOp.Or, -2147483648L)]
  public void Run_GivenQwordHighBits_ThenTheProofIncludesBit63(
      IrCastOp extension, IrBinaryOp op, long mask) {
    var x = new IrArgument(IrType.I64, 0);
    var fn = new IrFunction("f", IrType.I64, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var value = b.Binary(op, x, new IrConstantInt(IrType.I64, mask));
    var ret = b.Ret(b.Cast(extension, b.Trunc(value, IrType.I32), IrType.I64));

    KnownBitsSimplify.Run(fn);

    Assert.That(ret.Value, Is.SameAs(value));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_GivenUnknownWideValueAndFloatConsumer_ThenExtensionRemains() {
    var x = new IrArgument(IrType.I32, 0);
    var fn = new IrFunction("f", IrType.F64, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var extension = b.SExt(b.Trunc(x, IrType.I8), IrType.I32);
    var real = b.Cast(IrCastOp.SIToFP, extension, IrType.F64);
    b.Ret(real);

    KnownBitsSimplify.Run(fn);

    Assert.That(real.Value, Is.SameAs(extension));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
