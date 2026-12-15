using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PackedSelectVectorizationTests {

  private static (IrModule Module, IrFunction Function) Loop(int shift = 0, bool sameArray = false,
      int count = 16, bool extraStore = false) {
    var module = new IrModule("select");
    var fn = module.AddFunction(new IrFunction("work", IrType.I16, []));
    var left = module.AddGlobal(new IrGlobalVariable("left", IrType.I16) { Count = 16 });
    var right = module.AddGlobal(new IrGlobalVariable("right", IrType.I16) { Count = 16 });
    var yes = module.AddGlobal(new IrGlobalVariable("yes", IrType.I16) { Count = 16 });
    var no = module.AddGlobal(new IrGlobalVariable("no", IrType.I16) { Count = 16 });
    var dst = sameArray ? yes : module.AddGlobal(new IrGlobalVariable("dst", IrType.I16) { Count = count });
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var take = fn.CreateBlock("take");
    var leave = fn.CreateBlock("leave");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(head));
    var counter = head.AppendPhi(new IrPhi(IrType.I16));
    var cmp = head.Append(new IrCmp(IrCmpPred.Sle, counter, new IrConstantInt(IrType.I16, 11)));
    head.Append(new IrCondBr(cmp, body, exit));
    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, counter, new IrConstantInt(IrType.I16, 2)));
    IrGep Address(IrBasicBlock block, IrValue root, IrValue index) => block.Append(new IrGep(root, index));
    var a = body.Append(new IrLoad(IrType.I16, Address(body, left, offset)));
    var b = body.Append(new IrLoad(IrType.I16, Address(body, right, offset)));
    var condition = body.Append(new IrCmp(IrCmpPred.Sgt, a, b));
    var destOffset = shift == 0 ? (IrValue)offset
      : body.Append(new IrBinary(IrBinaryOp.Add, offset, new IrConstantInt(IrType.I16, shift)));
    body.Append(new IrCondBr(condition, take, leave));
    var t = take.Append(new IrLoad(IrType.I16, Address(take, yes, offset)));
    take.Append(new IrStore(t, Address(take, dst, destOffset)));
    if (extraStore)
      take.Append(new IrStore(t, Address(take, right, offset)));
    take.Append(new IrBr(latch));
    var f = leave.Append(new IrLoad(IrType.I16, Address(leave, no, offset)));
    leave.Append(new IrStore(f, Address(leave, dst, destOffset)));
    leave.Append(new IrBr(latch));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(head));
    exit.Append(new IrRet(counter));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 1), entry);
    counter.AddIncoming(next, latch);
    return (module, fn);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenIndependentArmValuesAndSafeAlias_ThenReplacesLoopAndPreservesCounter(bool sameArray) {
    var (module, fn) = Loop(sameArray: sameArray);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(module), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrCall>().Single().Callee.Name, Is.EqualTo("rt_packed16_select_sgt_00"));
      Assert.That(fn.AllInstructions.OfType<IrRet>().Single().Value, Is.TypeOf<IrConstantInt>());
      Assert.That(((IrConstantInt)fn.AllInstructions.OfType<IrRet>().Single().Value!).Value, Is.EqualTo(12));
    });
  }

  [TestCase(2, true, 16, false)]
  [TestCase(0, false, 11, false)]
  [TestCase(0, false, 16, true)]
  public void Run_GivenUnsafeRangeOrExtraStore_ThenKeepsLoop(int shift, bool sameArray, int count, bool extraStore) {
    var (module, fn) = Loop(shift, sameArray, count, extraStore);
    var before = IrPrinter.Print(module);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.Zero);
    Assert.That(IrPrinter.Print(module), Is.EqualTo(before));
  }
}
