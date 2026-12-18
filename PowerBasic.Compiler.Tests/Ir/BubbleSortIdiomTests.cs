using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class BubbleSortIdiomTests {

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(false, true)]
  [TestCase(true, true)]
  public void Sort_GivenCompleteAdjacentSwapLoops_ThenCallsNumericArraySort(bool unsigned, bool descend) {
    var (module, fn, _) = Build(unsigned, descend, false, false);

    Assert.That(BubbleSortRecognition.Run(module), Is.EqualTo(1));
    var calls = fn.AllInstructions.OfType<IrCall>().Select(call => call.Callee.Name).ToList();
    Assert.Multiple(() => {
      Assert.That(calls, Does.Contain("rt_arr_desc"));
      Assert.That(calls, Does.Contain("rt_array_sort_num"));
      Assert.That(fn.AllInstructions.OfType<IrLoad>(), Is.Empty);
      Assert.That(fn.Blocks, Has.Count.EqualTo(2));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      var direction = fn.AllInstructions.OfType<IrStore>()
        .Single(store => store.Pointer.Name == "rt_num_desc");
      Assert.That(((IrConstantInt)direction.Value).Value, Is.EqualTo(descend ? 1 : 0));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Sort_GivenAdjacentSwapInsertionLoop_ThenCallsArraySort(bool earlyStop) {
    var (module, fn, _) = Build(false, false, false, false, insertion: true, earlyStop: earlyStop);

    Assert.That(BubbleSortRecognition.Run(module), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrCall>().Select(call => call.Callee.Name),
      Does.Contain("rt_array_sort_num"));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(false, true)]
  [TestCase(true, true)]
  public void Sort_GivenReloadedValuesAndEitherBranchPolarity_ThenRecognizesTheSwap(bool inverted, bool bridge) {
    var (module, fn, _) = Build(false, false, false, false, reload: true, inverted: inverted, bridge: bridge);

    Assert.That(BubbleSortRecognition.Run(module), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrCall>().Select(call => call.Callee.Name),
      Does.Contain("rt_array_sort_num"));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Sort_GivenAReadOfTheOverwrittenElement_ThenDoesNotMistakeItForASwap() {
    var (module, fn, store) = Build(false, false, false, false, reload: true, overwritten: true);

    Assert.That(BubbleSortRecognition.Run(module), Is.Zero);
    Assert.That(store.Parent, Is.Not.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(true, false)]
  [TestCase(false, true)]
  public void Sort_GivenObservedCounterOrWrongOrdering_ThenDeclines(bool observed, bool wrongSignedness) {
    var (module, fn, store) = Build(false, false, observed, wrongSignedness);

    Assert.That(BubbleSortRecognition.Run(module), Is.Zero);
    Assert.That(store.Parent, Is.Not.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static (IrModule Module, IrFunction Function, IrStore Store) Build(
      bool unsigned, bool descend, bool observed, bool wrongSignedness, bool insertion = false,
      bool earlyStop = false, bool reload = false, bool inverted = false, bool overwritten = false, bool bridge = false) {
    const int count = 20;
    var type = unsigned ? IrType.U16 : IrType.I16;
    var module = new IrModule("sort");
    var data = module.AddGlobal(new IrGlobalVariable("data", type) { Count = count });
    var fn = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = fn.CreateBlock("entry");
    var outer = fn.CreateBlock("outer");
    var innerPre = fn.CreateBlock("inner.pre");
    var inner = fn.CreateBlock("inner");
    var compare = fn.CreateBlock("compare");
    var swap = fn.CreateBlock("swap");
    var innerLatch = fn.CreateBlock("inner.latch");
    var outerLatch = fn.CreateBlock("outer.latch");
    var exit = fn.CreateBlock("exit");
    IrConstantInt Word(int value) => new(IrType.I16, value);
    entry.Append(new IrBr(outer));
    var i = outer.AppendPhi(new IrPhi(IrType.I16));
    outer.Append(new IrCondBr(outer.Append(new IrCmp(IrCmpPred.Sle, i, Word(insertion ? count - 1 : count - 2))), innerPre, exit));
    IrValue limit = insertion ? Word(1) : innerPre.Append(new IrBinary(IrBinaryOp.Sub, Word(count - 2), i));
    innerPre.Append(new IrBr(inner));
    var j = inner.AppendPhi(new IrPhi(IrType.I16));
    inner.Append(new IrCondBr(inner.Append(new IrCmp(insertion ? IrCmpPred.Sge : IrCmpPred.Sle, j, limit)), compare, outerLatch));
    var nextIndex = compare.Append(new IrBinary(insertion ? IrBinaryOp.Sub : IrBinaryOp.Add, j, Word(1)));
    var left = compare.Append(new IrGep(data, insertion ? nextIndex : j, type));
    var right = compare.Append(new IrGep(data, insertion ? j : nextIndex, type));
    var a = compare.Append(new IrLoad(type, left));
    var b = compare.Append(new IrLoad(type, right));
    var predicate = (unsigned ^ wrongSignedness, descend) switch {
      (true, true) => IrCmpPred.Ult,
      (true, false) => IrCmpPred.Ugt,
      (false, true) => IrCmpPred.Slt,
      _ => IrCmpPred.Sgt,
    };
    if (inverted)
      predicate = IrCmpPred.Sle;
    var condition = compare.Append(new IrCmp(predicate, a, b));
    var ordered = earlyStop ? outerLatch : innerLatch;
    if (bridge) {
      var forwarding = fn.CreateBlock("ordered.bridge");
      forwarding.Append(new IrBr(ordered));
      ordered = forwarding;
    }
    compare.Append(inverted ? new IrCondBr(condition, ordered, swap) : new IrCondBr(condition, swap, ordered));
    var originalLeft = reload ? swap.Append(new IrLoad(type, left)) : (IrValue)a;
    var originalRight = reload ? swap.Append(new IrLoad(type, right)) : (IrValue)b;
    var store = swap.Append(new IrStore(originalRight, left));
    if (overwritten)
      originalLeft = swap.Append(new IrLoad(type, left));
    swap.Append(new IrStore(originalLeft, right));
    swap.Append(new IrBr(innerLatch));
    var nextJ = innerLatch.Append(new IrBinary(IrBinaryOp.Add, j, Word(insertion ? -1 : 1)));
    innerLatch.Append(new IrBr(inner));
    var nextI = outerLatch.Append(new IrBinary(IrBinaryOp.Add, i, Word(1)));
    outerLatch.Append(new IrBr(outer));
    i.AddIncoming(Word(insertion ? 1 : 0), entry);
    i.AddIncoming(nextI, outerLatch);
    j.AddIncoming(insertion ? i : Word(0), innerPre);
    j.AddIncoming(nextJ, innerLatch);
    exit.Append(new IrRet(observed ? i : Word(0)));
    return (module, fn, store);
  }
}
