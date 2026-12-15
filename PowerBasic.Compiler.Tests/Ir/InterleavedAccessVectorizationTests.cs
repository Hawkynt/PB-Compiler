using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class InterleavedAccessVectorizationTests {

  [TestCase(2, 0, 33, 8)]
  [TestCase(3, 0, 35, 8)]
  [TestCase(3, 2, 64, 16)]
  [TestCase(4, 1, 67, 16)]
  public void GivenLongInPlaceChannelInversion_WhenPacked_ThenCallAndFinalCounterArePreserved(
      int stride, int channel, int trip, int width) {
    var (function, entry, exit) = Build(stride, channel, trip, stride * trip);

    Assert.That(PackedLoopVectorization.Run(function, width), Is.EqualTo(1));
    var call = entry.Instructions.OfType<IrCall>().Single();
    Assert.That(((IrFunction)call.Callee).Name, Is.EqualTo($"rt_interleaved8_invert{stride}"));
    Assert.That(((IrConstantInt)call.Args.ElementAt(1)).Value, Is.EqualTo(trip));
    Assert.That(((IrConstantInt)((IrGep)call.Args.First()).ByteOffset).Value, Is.EqualTo(channel));
    Assert.That(exit.Instructions.OfType<IrRet>().Single().Operands[0],
      Is.TypeOf<IrConstantInt>().With.Property("Value").EqualTo((long)trip));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(3, 0, 31, 8, 93)]
  [TestCase(3, 0, 63, 16, 189)]
  [TestCase(3, 0, 32, 0, 96)]
  [TestCase(3, 2, 32, 8, 95)]
  [TestCase(5, 0, 40, 8, 200)]
  public void GivenUnprofitableOrUnprovenAccess_WhenPacked_ThenKeepScalar(
      int stride, int channel, int trip, int width, int bytes) {
    var (function, entry, _) = Build(stride, channel, trip, bytes);
    Assert.That(PackedLoopVectorization.Run(function, width), Is.Zero);
    Assert.That(entry.Instructions.OfType<IrCall>(), Is.Empty);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(0, IrBinaryOp.Add, "add")]
  [TestCase(1, IrBinaryOp.Sub, "sub")]
  [TestCase(0, IrBinaryOp.Xor, "xor")]
  public void GivenTwoAdjacentChannels_WhenPacked_ThenSelectTheCorrectPairKernel(
      int channel, IrBinaryOp op, string suffix) {
    var (function, entry, _) = Build(2, channel, 35, 70, op);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.EqualTo(1));
    var call = entry.Instructions.OfType<IrCall>().Single();
    Assert.That(((IrFunction)call.Callee).Name, Is.EqualTo($"rt_interleaved8_pair{channel}_{suffix}"));
    Assert.That(((IrConstantInt)((IrGep)call.Args.First()).ByteOffset).Value, Is.Zero);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(null, "invert3")]
  [TestCase(IrBinaryOp.Add, "pair0_add")]
  [TestCase(IrBinaryOp.Sub, "pair0_sub")]
  public void GivenExactUnsignedByteArithmeticLoweredThroughFloat_WhenPacked_ThenUseKernel(
      IrBinaryOp? op, string suffix) {
    var stride = op is null ? 3 : 2;
    var (function, entry, _) = Build(stride, 0, 35, stride * 35, op, throughFloat: true);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.EqualTo(1), IrPrinter.Print(function));
    Assert.That(((IrFunction)entry.Instructions.OfType<IrCall>().Single().Callee).Name,
      Is.EqualTo($"rt_interleaved8_{suffix}"));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  private static (IrFunction Function, IrBasicBlock Entry, IrBasicBlock Exit) Build(
      int stride, int channel, int trip, int bytes, IrBinaryOp? pairOp = null, bool throughFloat = false) {
    var module = new IrModule("test");
    var data = module.AddGlobal(new IrGlobalVariable("data", IrType.U8) { Count = bytes });
    var fn = module.AddFunction(new IrFunction("f", IrType.I16, []));
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    new IrBuilder(entry).Br(header);
    var h = new IrBuilder(header);
    var i = h.Phi(IrType.I16);
    h.CondBr(h.Cmp(IrCmpPred.Slt, i, new IrConstantInt(IrType.I16, trip)), body, exit);
    var b = new IrBuilder(body);
    var scaled = b.Mul(b.Cast(IrCastOp.SExt, i, IrType.I32), IrBuilder.ConstI32(stride));
    IrGep Address(int field) => b.Gep(data, b.Add(scaled, IrBuilder.ConstI32(field)));
    var address = Address(channel);
    var value = b.Load(IrType.U8, address);
    IrValue result;
    if (throughFloat) {
      var wide = b.Cast(IrCastOp.UIToFP, value, IrType.F80);
      var arithmetic = pairOp is { } floatingOp
        ? b.Binary(floatingOp == IrBinaryOp.Add ? IrBinaryOp.FAdd : IrBinaryOp.FSub, wide,
          b.Cast(IrCastOp.UIToFP, b.Load(IrType.U8, Address(1 - channel)), IrType.F80))
        : b.Binary(IrBinaryOp.FSub, new IrConstantFloat(IrType.F80, 255), wide);
      result = b.Cast(IrCastOp.FPToUIRound, arithmetic, IrType.U8);
    } else if (pairOp is { } op)
      result = b.Binary(op, value, b.Load(IrType.U8, Address(1 - channel)));
    else {
      var wide = b.Cast(IrCastOp.ZExt, value, IrType.I16);
      result = b.Cast(IrCastOp.Trunc, b.Sub(new IrConstantInt(IrType.I16, 255), wide), IrType.U8);
    }
    b.Store(result, address);
    var next = b.Add(i, new IrConstantInt(IrType.I16, 1));
    b.Br(header);
    i.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    i.AddIncoming(next, body);
    new IrBuilder(exit).Ret(i);
    return (fn, entry, exit);
  }
}
