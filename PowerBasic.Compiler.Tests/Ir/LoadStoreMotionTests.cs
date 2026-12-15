using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoadStoreMotionTests {

  [TestCase(false)]
  [TestCase(true)]
  public void GivenDisjointCells_WhenScheduled_ThenLoadPrecedesStore(bool acrossBlock) {
    var fn = new IrFunction("f", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var b = new IrBuilder(entry);
    var a = b.Alloca(IrType.I16);
    var other = b.Alloca(IrType.I16);
    var store = b.Store(IrBuilder.ConstInt(IrType.I16, 7), other);
    var next = acrossBlock ? fn.CreateBlock("next") : entry;
    if (acrossBlock) {
      b.Br(next);
      b.Position(next);
    }
    var load = b.Load(IrType.I16, a);
    b.Ret(load);

    Assert.That(LoadStoreMotion.Run(fn), Is.EqualTo(1));
    Assert.That(entry.Instructions.TakeWhile(i => !ReferenceEquals(i, store)), Does.Contain(load));
    Assert.That(LoadStoreMotion.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(0, false)]
  [TestCase(1, false)]
  [TestCase(2, true)]
  [TestCase(4, false)]
  public void GivenByteRanges_WhenScheduled_ThenOnlyDisjointInBoundsRangesMove(int offset, bool moves) {
    var fn = new IrFunction("f", IrType.I16);
    var block = fn.CreateBlock("entry");
    var slot = block.Append(new IrAlloca(IrType.I16) { Count = 2 });
    var pointer = block.Append(new IrGep(slot, IrBuilder.ConstInt(IrType.I16, offset)));
    var store = block.Append(new IrStore(IrBuilder.ConstInt(IrType.I16, 7), slot));
    var load = block.Append(new IrLoad(IrType.I16, pointer));
    new IrBuilder(block).Ret(load);

    Assert.That(LoadStoreMotion.Run(fn), Is.EqualTo(moves ? 1 : 0));
    Assert.That(block.Instructions.TakeWhile(i => !ReferenceEquals(i, store)).Contains(load), Is.EqualTo(moves));
  }

  [Test]
  public void GivenAddressDefinedAfterStore_WhenScheduled_ThenStoreSinks() {
    var fn = new IrFunction("f", IrType.I16);
    var block = fn.CreateBlock("entry");
    var a = block.Append(new IrAlloca(IrType.I16) { Count = 2 });
    var other = block.Append(new IrAlloca(IrType.I16));
    var store = block.Append(new IrStore(IrBuilder.ConstInt(IrType.I16, 7), other));
    var ptr = block.Append(new IrGep(a, IrBuilder.ConstInt(IrType.I16, 2)));
    var load = block.Append(new IrLoad(IrType.I16, ptr));
    new IrBuilder(block).Ret(load);

    Assert.That(LoadStoreMotion.Run(fn), Is.EqualTo(1));
    Assert.That(block.Instructions.TakeWhile(i => !ReferenceEquals(i, store)), Does.Contain(load));
    Assert.That(block.Instructions.TakeWhile(i => !ReferenceEquals(i, load)), Does.Contain(ptr));
  }

  [Test]
  public void GivenOpaqueCall_WhenScheduled_ThenStoreDoesNotMove() {
    var fn = new IrFunction("f", IrType.I16);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var a = b.Alloca(IrType.I16);
    var other = b.Alloca(IrType.I16);
    b.Store(IrBuilder.ConstInt(IrType.I16, 7), other);
    b.Call(IrType.Void, new IrFunction("opaque", IrType.Void));
    b.Ret(b.Load(IrType.I16, a));

    Assert.That(LoadStoreMotion.Run(fn), Is.Zero);
  }

  [Test]
  public void GivenConditionalEdge_WhenScheduled_ThenLoadIsNotSpeculated() {
    var condition = new IrArgument(IrType.I1, 0);
    var fn = new IrFunction("f", IrType.I16, [condition]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    var a = b.Alloca(IrType.I16);
    var other = b.Alloca(IrType.I16);
    b.Store(IrBuilder.ConstInt(IrType.I16, 7), other);
    b.CondBr(condition, yes, no);
    b.Position(yes);
    b.Ret(b.Load(IrType.I16, a));
    b.Position(no);
    b.Ret(IrBuilder.ConstInt(IrType.I16, 0));

    Assert.That(LoadStoreMotion.Run(fn), Is.Zero);
  }
  [TestCase(3, true)]
  [TestCase(7, false)]
  public void GivenDynamicIndex_WhenScheduled_ThenOnlyProvenInBoundsAccessMoves(int mask, bool moves) {
    var index = new IrArgument(IrType.I16, 0);
    var fn = new IrFunction("f", IrType.I16, [index]);
    var block = fn.CreateBlock("entry");
    var b = new IrBuilder(block);
    var a = block.Append(new IrAlloca(IrType.I16) { Count = 4 });
    var other = b.Alloca(IrType.I16);
    var bounded = b.Binary(IrBinaryOp.And, index, IrBuilder.ConstInt(IrType.I16, mask));
    var pointer = b.Gep(a, bounded, IrType.I16);
    var store = b.Store(IrBuilder.ConstInt(IrType.I16, 7), other);
    var load = b.Load(IrType.I16, pointer);
    b.Ret(load);

    Assert.That(LoadStoreMotion.Run(fn), Is.EqualTo(moves ? 1 : 0));
    Assert.That(block.Instructions.TakeWhile(i => !ReferenceEquals(i, store)).Contains(load), Is.EqualTo(moves));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void GivenUnknownPointer_WhenScheduled_ThenStoreDoesNotMove() {
    var address = new IrArgument(IrType.Ptr, 0);
    var fn = new IrFunction("f", IrType.I16, [address]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var other = b.Alloca(IrType.I16);
    b.Store(IrBuilder.ConstInt(IrType.I16, 7), other);
    b.Ret(b.Load(IrType.I16, address));

    Assert.That(LoadStoreMotion.Run(fn), Is.Zero);
  }

  [Test]
  public void GivenPotentialTrap_WhenScheduled_ThenStoreDoesNotMove() {
    var divisor = new IrArgument(IrType.I16, 0);
    var fn = new IrFunction("f", IrType.I16, [divisor]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var a = b.Alloca(IrType.I16);
    var other = b.Alloca(IrType.I16);
    b.Store(IrBuilder.ConstInt(IrType.I16, 7), other);
    b.Binary(IrBinaryOp.SDiv, IrBuilder.ConstInt(IrType.I16, 1), divisor);
    b.Ret(b.Load(IrType.I16, a));

    Assert.That(LoadStoreMotion.Run(fn), Is.Zero);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void GivenOptimizationObjective_WhenPipelineBuilt_ThenMotionIsSpeedOnly(bool speed) {
    Assert.That(IrMiddleEndPipeline.Standard(optimizeForSpeed: speed).PassPlan
      .Any(pass => pass.Name == "load-store-motion"), Is.EqualTo(speed));
    Assert.That(IrMiddleEndPipeline.Legalize().PassPlan
      .Any(pass => pass.Name == "load-store-motion"), Is.False);
  }
}
