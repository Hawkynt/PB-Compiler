using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class StoreSinkingTests {

  [TestCase(false)]
  [TestCase(true)]
  public void Store_GivenLoad_ThenOnlyDisjointAccessCanMoveBeforeIt(bool aliases) {
    var fn = new IrFunction("f", IrType.I16);
    var block = fn.CreateBlock("entry");
    var b = new IrBuilder(block);
    var slot = b.Alloca(IrType.I32);
    var other = b.Gep(slot, IrBuilder.ConstI32(aliases ? 1 : 2));
    var store = b.Store(new IrConstantInt(IrType.I16, 7), slot);
    var load = b.Load(IrType.I16, other);
    b.Ret(load);

    Assert.That(StoreSinking.Run(fn), Is.EqualTo(aliases ? 0 : 1));
    Assert.That(block.Instructions.ToList().IndexOf(store) < block.Instructions.ToList().IndexOf(load),
      Is.EqualTo(aliases));
    Assert.That(StoreSinking.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Store_GivenArithmetic_ThenTrapPreventsMotion(bool traps) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var fn = new IrFunction("f", IrType.I32, [x]);
    var block = fn.CreateBlock("entry");
    var b = new IrBuilder(block);
    var slot = b.Alloca(IrType.I32);
    var store = b.Store(x, slot);
    var result = traps ? b.SDiv(IrBuilder.ConstI32(10), x) : b.Add(x, IrBuilder.ConstI32(1));
    b.Ret(result);

    Assert.That(StoreSinking.Run(fn), Is.EqualTo(traps ? 0 : 1));
    Assert.That(block.Instructions.ToList().IndexOf(store) < block.Instructions.ToList().IndexOf(result),
      Is.EqualTo(traps));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Join_GivenIncomingStores_ThenMergeOnlyIfEveryPathWrites(bool bypass) {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var fn = new IrFunction("f", IrType.I32, [condition]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var b = new IrBuilder(entry);
    var slot = b.Alloca(IrType.I32);
    b.CondBr(condition, left, right);
    b.Position(left);
    b.Store(IrBuilder.ConstI32(1), slot);
    b.Br(join);
    b.Position(right);
    if (!bypass)
      b.Store(IrBuilder.ConstI32(2), slot);
    b.Br(join);
    b.Position(join);
    b.Ret(b.Load(IrType.I32, slot));

    Assert.That(StoreSinking.Run(fn), Is.EqualTo(bypass ? 0 : 1));
    Assert.That(join.Instructions.OfType<IrStore>().Count(), Is.EqualTo(bypass ? 0 : 1));
    if (!bypass) {
      var phi = join.Phis.Single();
      Assert.That(((IrConstantInt)phi.IncomingFrom(left)!).Value, Is.EqualTo(1));
      Assert.That(((IrConstantInt)phi.IncomingFrom(right)!).Value, Is.EqualTo(2));
      Assert.That(fn.AllInstructions.OfType<IrStore>().Single().Value, Is.SameAs(phi));
    }
    Assert.That(StoreSinking.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Join_GivenEquivalentArmLocalAddresses_ThenRebuildsTheAddressAtTheJoin() {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var fn = new IrFunction("f", IrType.I16, [condition]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var b = new IrBuilder(entry);
    var slot = b.Alloca(IrType.I32);
    b.CondBr(condition, left, right);
    b.Position(left);
    b.Store(new IrConstantInt(IrType.I16, 1), b.Gep(slot, IrBuilder.ConstI32(2)));
    b.Br(join);
    b.Position(right);
    b.Store(new IrConstantInt(IrType.I16, 2), b.Gep(slot, IrBuilder.ConstI32(2)));
    b.Br(join);
    b.Position(join);
    b.Ret(b.Load(IrType.I16, b.Gep(slot, IrBuilder.ConstI32(2))));

    Assert.That(StoreSinking.Run(fn), Is.EqualTo(1));
    var store = fn.AllInstructions.OfType<IrStore>().Single();
    Assert.That(store.Parent, Is.SameAs(join));
    Assert.That(((IrGep)store.Pointer).BasePtr, Is.SameAs(slot));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(false, true)]
  public void Loop_GivenStore_ThenOnlyGuaranteedUnobservedWriteSinks(bool bypass, bool reads) {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var fn = new IrFunction("f", IrType.I32, [condition]);
    var entry = fn.CreateBlock("entry");
    var loop = fn.CreateBlock("loop");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var slot = b.Alloca(IrType.I32);
    if (bypass)
      b.CondBr(condition, loop, exit);
    else
      b.Br(loop);
    b.Position(loop);
    var value = b.Phi(IrType.I32);
    value.AddIncoming(IrBuilder.ConstI32(1), entry);
    var next = b.Add(value, IrBuilder.ConstI32(1));
    value.AddIncoming(next, loop);
    var store = b.Store(next, slot);
    if (reads)
      b.Load(IrType.I32, slot);
    b.CondBr(condition, loop, exit);
    b.Position(exit);
    b.Ret(b.Load(IrType.I32, slot));

    Assert.That(StoreSinking.Run(fn), Is.EqualTo(bypass || reads ? 0 : 1));
    Assert.That(store.Parent, Is.SameAs(bypass || reads ? loop : exit));
    Assert.That(StoreSinking.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Store_GivenOpaqueCall_ThenRemainsBeforeCall() {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var slot = b.Alloca(IrType.I32);
    b.Store(IrBuilder.ConstI32(1), slot);
    b.Call(IrType.Void, new IrFunction("observe", IrType.Void));
    b.Ret();

    Assert.That(StoreSinking.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
