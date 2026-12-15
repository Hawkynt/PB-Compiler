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
  }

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
}
