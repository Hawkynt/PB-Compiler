using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PackedMinMaxTests {
  [TestCase(IrCmpPred.Sgt, false, "rt_packed16_reduce_max")]
  [TestCase(IrCmpPred.Sle, false, "rt_packed16_reduce_min")]
  [TestCase(IrCmpPred.Sgt, true, "rt_packed16_reduce_min")]
  [TestCase(IrCmpPred.Eq, false, null)]
  [TestCase(IrCmpPred.Ugt, false, null)]
  public void Run_GivenCompareSelectReduction_ThenOnlySignedExtremaArePacked(
      IrCmpPred predicate, bool swap, string? expected) {
    var fn = Build(predicate, swap, 13);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(expected is null ? 0 : 1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var calls = fn.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>().ToArray();
    if (expected is null) {
      Assert.That(calls, Is.Empty);
      return;
    }
    Assert.That(calls, Has.Length.EqualTo(1));
    Assert.That(((IrFunction)calls[0].Callee).Name, Is.EqualTo(expected));
    Assert.That(((IrConstantInt)calls[0].Args.ElementAt(1)).Value, Is.EqualTo(-123));
    Assert.That(((IrConstantInt)calls[0].Args.ElementAt(2)).Value, Is.EqualTo(13));
    Assert.That(fn.Blocks.SelectMany(block => block.Instructions).OfType<IrRet>().Single().Value,
      Is.SameAs(calls[0]));
  }

  [TestCase(8, true, IrCmpPred.Slt, "rt_packed8s_reduce_min")]
  [TestCase(8, false, IrCmpPred.Ugt, "rt_packed8u_reduce_max")]
  [TestCase(16, false, IrCmpPred.Ult, "rt_packed16u_reduce_min")]
  public void Run_GivenOtherIntegerLaneTypes_ThenPicksTheSignednessAndWidth(
      int bits, bool signed, IrCmpPred predicate, string expected) {
    var fn = Build(predicate, false, 19, lane: IrType.Integer(bits, signed));
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var call = fn.AllInstructions.OfType<IrCall>().Single();
    Assert.That(((IrFunction)call.Callee).Name, Is.EqualTo(expected));
  }

  [TestCase(IrCmpPred.Sgt, "rt_packed16_reduce_max")]
  [TestCase(IrCmpPred.Slt, "rt_packed16_reduce_min")]
  public void Run_GivenConditionalUpdateWithReload_ThenRecognizesTheSameReduction(
      IrCmpPred predicate, string expected) {
    var fn = Build(predicate, false, 13, conditional: true);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(((IrFunction)fn.AllInstructions.OfType<IrCall>().Single().Callee).Name, Is.EqualTo(expected));
  }

  [TestCase(4, 8, 1)]
  [TestCase(13, 0, 1)]
  [TestCase(13, 8, 2)]
  [TestCase(65, 8, 1)]
  public void Run_GivenShortUnsupportedStridedOrOutOfBoundsLoop_ThenKeepsScalar(int count, int width, int stride) {
    var fn = Build(IrCmpPred.Sgt, false, count, stride);
    Assert.That(PackedLoopVectorization.Run(fn, width), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static IrFunction Build(IrCmpPred predicate, bool swap, int count, int stride = 1,
      IrType? lane = null, bool conditional = false) {
    lane ??= IrType.I16;
    var module = new IrModule("minmax");
    var array = module.AddGlobal(new IrGlobalVariable("a", lane) { Count = 64 });
    var fn = module.AddFunction(new IrFunction("f", lane));
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var i = header.AppendPhi(new IrPhi(IrType.I16));
    var m = header.AppendPhi(new IrPhi(lane));
    var test = header.Append(new IrCmp(IrCmpPred.Slt, i, new IrConstantInt(IrType.I16, count)));
    header.Append(new IrCondBr(test, body, exit));
    var builder = new IrBuilder(body);
    var offset = builder.Mul(builder.SExt(i, IrType.I32), new IrConstantInt(IrType.I32, lane.Bits / 8 * stride));
    var candidate = builder.Load(lane, builder.Gep(array, offset));
    var compare = builder.Cmp(predicate, m, candidate);
    IrValue selected;
    var latch = body;
    if (conditional) {
      // m REL candidate: retain m on the true edge; reload the same element on the false edge.
      var reload = fn.CreateBlock("reload");
      latch = fn.CreateBlock("latch");
      builder.CondBr(compare, latch, reload);
      builder.Position(reload);
      var other = builder.Load(lane, builder.Gep(array, offset));
      builder.Br(latch);
      builder.Position(latch);
      var merged = builder.Phi(lane);
      merged.AddIncoming(m, body);
      merged.AddIncoming(other, reload);
      selected = merged;
    } else
      selected = builder.Select(compare, swap ? candidate : m, swap ? m : candidate);
    var next = builder.Add(i, new IrConstantInt(IrType.I16, 1));
    builder.Br(header);
    i.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    i.AddIncoming(next, latch);
    m.AddIncoming(new IrConstantInt(lane, lane.Signed ? -123 : 123), entry);
    m.AddIncoming(selected, latch);
    new IrBuilder(exit).Ret(m);
    return fn;
  }
}
