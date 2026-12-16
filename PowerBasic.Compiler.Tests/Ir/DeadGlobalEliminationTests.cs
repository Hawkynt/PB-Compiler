using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class DeadGlobalEliminationTests {

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenWriteOnlyGlobalAndDeadReader_ThenStoresAndHandlerDisappear(bool removeGlobals) {
    var module = new IrModule("m");
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var writer = module.AddFunction(new IrFunction("writer", IrType.Void));
    var reader = module.AddFunction(new IrFunction("reader", IrType.Void));
    var handler = module.AddFunction(new IrFunction("handler", IrType.Void));
    var dead = module.AddGlobal(new IrGlobalVariable("g.dead", IrType.I16));
    var hook = module.AddGlobal(new IrGlobalVariable("g.hook", IrType.I32));
    var runtime = module.AddGlobal(new IrGlobalVariable("rt_cell", IrType.I16));
    var descriptor = module.AddGlobal(new IrGlobalVariable(".dyn.array.lo", IrType.I16));

    var entry = main.CreateBlock("entry");
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, 1), dead));
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, 3), runtime));
    var address = entry.Append(new IrCast(IrCastOp.PtrToInt, handler, IrType.I32));
    entry.Append(new IrStore(address, hook));
    entry.Append(new IrCall(IrType.Void, writer, []));
    entry.Append(new IrRet());
    var body = writer.CreateBlock("entry");
    body.Append(new IrStore(new IrConstantInt(IrType.I16, 2), dead));
    body.Append(new IrRet());
    var read = reader.CreateBlock("entry");
    read.Append(new IrLoad(IrType.I16, dead));
    read.Append(new IrRet());
    handler.CreateBlock("entry").Append(new IrRet());

    GlobalDce.Run(module, removeGlobals, removeDeadStores: true);

    Assert.Multiple(() => {
      Assert.That(dead.HasNoUsers, Is.True);
      Assert.That(hook.HasNoUsers, Is.True);
      Assert.That(module.FindFunction("reader"), Is.Null);
      Assert.That(module.FindFunction("handler"), Is.Null);
      Assert.That(module.FindFunction("writer"), Is.Not.Null);
      Assert.That(runtime.HasNoUsers, Is.False);
      Assert.That(module.Globals.Contains(descriptor), Is.EqualTo(!removeGlobals));
      Assert.That(module.Globals, Does.Not.Contain(dead));
      Assert.That(module.Globals, Does.Not.Contain(hook));
    });
  }

  [Test]
  public void Run_GivenLiveOrEscapedStorageAndEffectfulRhs_ThenOnlyDeadStoreDisappears() {
    var module = new IrModule("m");
    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var effect = module.AddFunction(new IrFunction("rt_test_effect", IrType.I16));
    var escape = module.AddFunction(new IrFunction("rt_test_escape", IrType.Void, [new IrArgument(IrType.Ptr, 0)]));
    var dead = module.AddGlobal(new IrGlobalVariable("g.dead", IrType.I16));
    var live = module.AddGlobal(new IrGlobalVariable("g.live", IrType.I16));
    var escaped = module.AddGlobal(new IrGlobalVariable("g.escaped", IrType.I16));
    var entry = main.CreateBlock("entry");
    var call = entry.Append(new IrCall(IrType.I16, effect, []));
    entry.Append(new IrStore(call, dead));
    var liveStore = entry.Append(new IrStore(new IrConstantInt(IrType.I16, 7), live));
    var read = entry.Append(new IrLoad(IrType.I16, live));
    var escapedStore = entry.Append(new IrStore(new IrConstantInt(IrType.I16, 8), escaped));
    entry.Append(new IrCall(IrType.Void, escape, [escaped]));
    entry.Append(new IrRet(read));

    GlobalDce.Run(module, removeDeadStores: true);

    Assert.Multiple(() => {
      Assert.That(module.FindGlobal("g.dead"), Is.Null);
      Assert.That(call.Parent, Is.SameAs(entry));
      Assert.That(liveStore.Parent, Is.SameAs(entry));
      Assert.That(escapedStore.Parent, Is.SameAs(entry));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenOpaqueModule_ThenWriteOnlyStoreSurvives(bool inlineAsm) {
    var module = new IrModule("m");
    var main = module.AddFunction(new IrFunction("main", IrType.Void) {
      HasInlineAsm = inlineAsm, HasErrorHandler = !inlineAsm,
    });
    var dead = module.AddGlobal(new IrGlobalVariable("g.dead", IrType.I16));
    var entry = main.CreateBlock("entry");
    var store = entry.Append(new IrStore(new IrConstantInt(IrType.I16, 1), dead));
    entry.Append(new IrRet());

    GlobalDce.Run(module, removeDeadStores: true);

    Assert.That(store.Parent, Is.SameAs(entry));
  }
}
