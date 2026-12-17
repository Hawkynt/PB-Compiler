using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PackedLoopVectorizationTests {
  private static (IrFunction Function, IrBasicBlock Entry, IrBasicBlock Header, IrBasicBlock Exit) Loop(
      IrType lane, string shape, bool runtime = false, int shift = 0, int extent = 128, bool mayTrap = false) {
    var module = new IrModule("packed");
    var fn = module.AddFunction(new IrFunction("f", IrType.I16, [new IrArgument(IrType.I16, 0, "n")]));
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var a = entry.Append(new IrAlloca(lane) { Count = extent });
    var b = entry.Append(new IrAlloca(lane) { Count = extent });
    var c = shift == 0 ? entry.Append(new IrAlloca(lane) { Count = extent }) : a;
    var ir = new IrBuilder(entry);
    ir.Br(header);
    ir.Position(header);
    var counter = ir.Phi(IrType.I16);
    var accumulator = shape == "reduce" ? ir.Phi(lane) : null;
    var limit = runtime ? (IrValue)fn.Parameters[0] : new IrConstantInt(IrType.I16, 63);
    ir.CondBr(ir.Cmp(IrCmpPred.Sle, counter, limit), body, exit);
    ir.Position(body);
    var index = ir.Cast(IrCastOp.SExt, counter, IrType.I32);
    var offset = ir.Binary(IrBinaryOp.Mul, index, new IrConstantInt(IrType.I32, lane.Bits / 8));
    var left = ir.Load(lane, ir.Gep(a, offset));
    if (accumulator is not null) {
      var sum = ir.Binary(IrBinaryOp.Add, accumulator, left);
      accumulator.AddIncoming(new IrConstantInt(lane, 123), entry);
      accumulator.AddIncoming(sum, body);
    } else {
      IrValue right = shape == "scalar" ? fn.Parameters[0] : ir.Load(lane, ir.Gep(b, offset));
      IrValue value = shape is "byte-fadd" or "byte-fsub"
        ? ir.Cast(IrCastOp.FPToUIRound, ir.Binary(shape == "byte-fadd" ? IrBinaryOp.FAdd : IrBinaryOp.FSub,
            ir.Cast(IrCastOp.UIToFP, left, IrType.F80), ir.Cast(IrCastOp.UIToFP, right, IrType.F80)), lane)
        : shape == "max"
        ? (IrValue)ir.Select(ir.Cmp(IrCmpPred.Sgt, left, right), left, right)
        : ir.Binary(IrBinaryOp.Add, left, right);
      var destination = shift == 0 ? (IrValue)offset
        : ir.Binary(IrBinaryOp.Add, offset, new IrConstantInt(IrType.I32, shift));
      ir.Store(value, ir.Gep(c, destination));
    }
    if (mayTrap)
      ir.SDiv(counter, fn.Parameters[0]); // even an unused division can fault
    var next = ir.Binary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1));
    ir.Br(header);
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, body);
    ir.Position(exit);
    ir.Ret(accumulator ?? counter);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return (fn, entry, header, exit);
  }

  [TestCase(8, "binary", "rt_packed8_add")]
  [TestCase(16, "binary", "rt_packed16_add")]
  [TestCase(32, "binary", "rt_packed32_add")]
  [TestCase(16, "scalar", "rt_packed16_add_scalar")]
  [TestCase(16, "reduce", "rt_packed16_sum")] // O0145 owns the wrapping word sum
  [TestCase(16, "max", "rt_packed16_max")]
  public void Run_GivenLegalLoop_ThenCallsExactKernel(int bits, string shape, string kernel) {
    var lane = bits == 8 ? IrType.I8 : bits == 16 ? IrType.I16 : IrType.I32;
    var (fn, _, _, _) = Loop(lane, shape);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(fn.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>()
      .Select(call => ((IrFunction)call.Callee).Name), Is.EqualTo(new[] { kernel }));
  }

  [TestCase("byte-fadd", "rt_packed8_add")]
  [TestCase("byte-fsub", "rt_packed8_sub")]
  public void Run_GivenExactUnsignedByteFloatIntermediate_ThenCallsPackedKernel(string shape, string kernel) {
    var (fn, _, _, _) = Loop(IrType.U8, shape);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(fn.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>()
      .Select(call => ((IrFunction)call.Callee).Name), Is.EqualTo(new[] { kernel }));
  }

  // A 16-bit word binary loop over known arrays with a variable count is O0146's: the early pass
  // guards the count, calls the packed kernel and continues the retained scalar loop for the remainder
  // (as VectorTailTests also require).
  [Test]
  public void Run_GivenRuntimeBoundWordLoopOverKnownArrays_ThenO0146RewritesEarlyWithScalarRemainder() {
    var (fn, entry, header, _) = Loop(IrType.I16, "binary", runtime: true);
    Assert.That(PackedLoopVectorization.Run(fn, 16), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var call = fn.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>().Single();
    Assert.That(((IrFunction)call.Callee).Name, Is.EqualTo("rt_packed16_add"));
    Assert.That(entry.Terminator, Is.TypeOf<IrCondBr>(), "the packed call is guarded by the runtime count");
    Assert.That(fn.Blocks, Does.Contain(header), "the scalar loop remains for the remainder and other counts");
    Assert.That(call.Parent!.Successors, Does.Contain(header), "the packed path continues into the scalar remainder");
  }

  // Other variable counts are O0130's: the late deferred runtime versions call the same O0074 kernels
  // beside the retained scalar loop and merge the final counter from both paths.
  [TestCase(32, "binary", "rt_packed32_add")]
  [TestCase(16, "scalar", "rt_packed16_add_scalar")]
  public void RunDeferredRuntimeVersions_GivenRuntimeBound_ThenRetainsScalarFallbackAndMergesCounter(
      int bits, string shape, string kernel) {
    var (fn, _, header, _) = Loop(bits == 16 ? IrType.I16 : IrType.I32, shape, runtime: true);
    Assert.That(PackedLoopVectorization.Run(fn, 16), Is.Zero, "an unprofiled variable count is not rewritten early");
    Assert.That(LoopUnroll.RunDeferredRuntimeVersions(fn, 16), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(fn.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>()
      .Select(call => ((IrFunction)call.Callee).Name), Is.EqualTo(new[] { kernel }));
    Assert.That(fn.Blocks, Does.Contain(header), "the original loop remains for the other counts");
    var ret = fn.Blocks.SelectMany(block => block.Instructions).OfType<IrRet>().Single();
    Assert.That(ret.Value, Is.TypeOf<IrPhi>());
    var call = fn.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>().Single();
    Assert.That(((IrPhi)ret.Value!).IncomingBlocks, Does.Contain(call.Parent), "the packed path's final counter");
  }

  [TestCase("binary")]
  [TestCase("reduce")]
  public void Run_GivenPotentiallyTrappingUnusedOperation_ThenKeepsLoop(string shape) {
    var (fn, _, header, _) = Loop(IrType.I16, shape, mayTrap: true);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.Zero);
    Assert.That(fn.Blocks, Does.Contain(header));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(2, 128)]
  [TestCase(0, 32)]
  public void Run_GivenUnsafeExtentOrOverlap_ThenKeepsScalar(int shift, int extent) {
    var (fn, _, header, _) = Loop(IrType.I16, "binary", shift: shift, extent: extent);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.Zero);
    Assert.That(fn.Blocks, Does.Contain(header));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
