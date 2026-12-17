using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class InterproceduralDeadStoreTests {

  [TestCase(false, false, false, true)]
  [TestCase(true, false, false, false)]
  [TestCase(false, true, false, false)]
  [TestCase(false, false, true, false)]
  public void GlobalStore_GivenCalleePaths_ThenOnlyMustOverwriteKills(
      bool readsFirst, bool skipsWrite, bool partial, bool isDead) {
    var module = new IrModule("t");
    var global = module.AddGlobal(new IrGlobalVariable("g", IrType.I16));
    var flag = new IrArgument(IrType.I1, 0);
    var reset = module.AddFunction(new IrFunction("reset", IrType.Void, [flag]));
    var b = new IrBuilder(reset.CreateBlock("entry"));
    var left = reset.CreateBlock("left");
    var right = reset.CreateBlock("right");
    if (readsFirst)
      b.Load(IrType.I16, global);
    b.CondBr(flag, left, right);
    b.Position(left);
    b.Store(new IrConstantInt(partial ? IrType.I8 : IrType.I16, 0), global);
    b.Ret();
    b.Position(right);
    if (!skipsWrite)
      b.Store(new IrConstantInt(IrType.I16, 1), global);
    b.Ret();

    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    b = new IrBuilder(main.CreateBlock("entry"));
    var old = b.Store(new IrConstantInt(IrType.I16, 42), global);
    b.Call(IrType.Void, reset, new IrConstantInt(IrType.I1, 1));
    b.Ret();

    Assert.That(InterproceduralDeadStoreElim.Run(module), Is.EqualTo(isDead ? 1 : 0));
    Assert.That(old.Parent is null, Is.EqualTo(isDead));
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }

  [TestCase(false, true)]
  [TestCase(true, false)]
  public void ByRefStore_GivenForwardedAlias_ThenOnlyUnobservedBytesDie(bool readsAlias, bool isDead) {
    var module = new IrModule("t");
    var p = new IrArgument(IrType.Ptr, 0);
    var q = new IrArgument(IrType.Ptr, 1);
    var reset = module.AddFunction(new IrFunction("reset", IrType.Void, [p, q]));
    var b = new IrBuilder(reset.CreateBlock("entry"));
    if (readsAlias)
      b.Load(IrType.I16, q);
    b.Store(new IrConstantInt(IrType.I16, 0), p);
    b.Ret();

    var arg = new IrArgument(IrType.Ptr, 0);
    var wrapper = module.AddFunction(new IrFunction("wrapper", IrType.Void, [arg]));
    b = new IrBuilder(wrapper.CreateBlock("entry"));
    b.Call(IrType.Void, reset, arg, arg);
    b.Ret();

    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    b = new IrBuilder(main.CreateBlock("entry"));
    var slot = b.Alloca(IrType.I32);
    slot.IsSourceVariable = true;
    var address = b.Gep(slot, IrBuilder.ConstI32(2));
    var old = b.Store(new IrConstantInt(IrType.I16, 42), address);
    b.Call(IrType.Void, wrapper, address);
    b.Ret();

    Assert.That(InterproceduralDeadStoreElim.Run(module), Is.EqualTo(isDead ? 1 : 0));
    Assert.That(old.Parent is null, Is.EqualTo(isDead));
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }

  [TestCase(false, true)]
  [TestCase(true, false)]
  public void IgnoredByRef_GivenTemporaryOrSourceSlot_ThenOnlyTemporaryDies(bool source, bool isDead) {
    var module = new IrModule("t");
    var ignored = new IrArgument(IrType.Ptr, 0);
    var sink = module.AddFunction(new IrFunction("sink", IrType.Void, [ignored]));
    new IrBuilder(sink.CreateBlock("entry")).Ret();
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var b = new IrBuilder(main.CreateBlock("entry"));
    var slot = b.Alloca(IrType.I16);
    slot.IsSourceVariable = source;
    var old = b.Store(new IrConstantInt(IrType.I16, 42), slot);
    b.Call(IrType.Void, sink, slot);
    b.Ret();

    Assert.That(InterproceduralDeadStoreElim.Run(module), Is.EqualTo(isDead ? 1 : 0));
    Assert.That(old.Parent is null, Is.EqualTo(isDead));
  }

  [TestCase("external")]
  [TestCase("recursive")]
  [TestCase("handler")]
  [TestCase("trap")]
  public void Store_GivenUnprovenCalleePrefix_ThenStoreStays(string barrier) {
    var module = new IrModule("t");
    var global = module.AddGlobal(new IrGlobalVariable("g", IrType.I16));
    var reset = module.AddFunction(new IrFunction("reset", IrType.Void));
    var b = new IrBuilder(reset.CreateBlock("entry"));
    switch (barrier) {
      case "external":
        b.Call(IrType.Void, module.AddFunction(new IrFunction("unknown", IrType.Void)));
        break;
      case "recursive":
        b.Call(IrType.Void, reset);
        break;
      case "handler":
        reset.HasErrorHandler = true;
        break;
      case "trap":
        b.Binary(IrBinaryOp.SDiv, new IrConstantInt(IrType.I16, 1), new IrConstantInt(IrType.I16, 0));
        break;
    }
    b.Store(new IrConstantInt(IrType.I16, 0), global);
    b.Ret();
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    b = new IrBuilder(main.CreateBlock("entry"));
    var old = b.Store(new IrConstantInt(IrType.I16, 42), global);
    b.Call(IrType.Void, reset);
    b.Ret();

    Assert.That(InterproceduralDeadStoreElim.Run(module), Is.Zero);
    Assert.That(old.Parent, Is.Not.Null);
  }

  [Test]
  public void Store_GivenObservableProducer_ThenOnlyStoreDies() {
    var module = new IrModule("t");
    var global = module.AddGlobal(new IrGlobalVariable("g", IrType.I16));
    var reset = module.AddFunction(new IrFunction("reset", IrType.Void));
    var b = new IrBuilder(reset.CreateBlock("entry"));
    b.Store(new IrConstantInt(IrType.I16, 0), global);
    b.Ret();
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    b = new IrBuilder(main.CreateBlock("entry"));
    var producer = b.Call(IrType.I16, module.AddFunction(new IrFunction("observable", IrType.I16)));
    var old = b.Store(producer, global);
    b.Call(IrType.Void, reset);
    b.Ret();

    Assert.That(InterproceduralDeadStoreElim.Run(module), Is.EqualTo(1));
    Dce.Run(main);
    Assert.That(old.Parent, Is.Null);
    Assert.That(producer.Parent, Is.Not.Null);
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Store_GivenCallsOnSuccessorPaths_ThenEveryPathMustKill(bool bothKill) {
    var module = new IrModule("t");
    var global = module.AddGlobal(new IrGlobalVariable("g", IrType.I16));
    var reset = module.AddFunction(new IrFunction("reset", IrType.Void));
    var b = new IrBuilder(reset.CreateBlock("entry"));
    b.Store(new IrConstantInt(IrType.I16, 0), global);
    b.Ret();

    var flag = new IrArgument(IrType.I1, 0);
    var main = module.AddFunction(new IrFunction("main", IrType.Void, [flag]));
    b = new IrBuilder(main.CreateBlock("entry"));
    var left = main.CreateBlock("left");
    var right = main.CreateBlock("right");
    var old = b.Store(new IrConstantInt(IrType.I16, 42), global);
    b.CondBr(flag, left, right);
    b.Position(left);
    b.Call(IrType.Void, reset);
    b.Ret();
    b.Position(right);
    if (bothKill)
      b.Call(IrType.Void, reset);
    b.Ret();

    Assert.That(InterproceduralDeadStoreElim.Run(module), Is.EqualTo(bothKill ? 1 : 0));
    Assert.That(old.Parent is null, Is.EqualTo(bothKill));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }
}
