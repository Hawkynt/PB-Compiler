using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class CallSiteCloningTests {

  [TestCase(true, false)]
  [TestCase(false, false)]
  [TestCase(true, true)]
  public void Range_GivenDifferentSmallArguments_ThenOnlyOwnedCallsShareASpecializedBody(bool ownsAbi, bool intervals) {
    var module = new IrModule("t") { OwnsProcedureAbi = ownsAbi };
    var n = new IrArgument(IrType.I16, 0, "n");
    var callee = module.AddFunction(new IrFunction("small", IrType.I16, [n]));
    var body = callee.CreateBlock("entry");
    var test = body.Append(new IrCmp(IrCmpPred.Slt, n, new IrConstantInt(IrType.I16, 10)));
    body.Append(new IrRet(body.Append(new IrSelect(test, new IrConstantInt(IrType.I16, 1),
      new IrConstantInt(IrType.I16, 2)))));

    var input = new IrArgument(IrType.I16, 0, "input");
    var caller = module.AddFunction(new IrFunction("main", IrType.Void, [input]));
    var entry = caller.CreateBlock("entry");
    IrValue smallA = new IrConstantInt(IrType.I16, 3);
    IrValue smallB = new IrConstantInt(IrType.I16, 4);
    if (intervals) {
      smallA = entry.Append(new IrBinary(IrBinaryOp.And, input, smallA));
      smallB = entry.Append(new IrBinary(IrBinaryOp.And, input, new IrConstantInt(IrType.I16, 7)));
    }
    var a = entry.Append(new IrCall(IrType.I16, callee, [smallA]));
    var b = entry.Append(new IrCall(IrType.I16, callee, [smallB]));
    var c = entry.Append(new IrCall(IrType.I16, callee, [new IrConstantInt(IrType.I16, 10)]));
    entry.Append(new IrRet());

    Assert.That(CallSiteCloning.Run(module), Is.EqualTo(ownsAbi ? 1 : 0));
    Assert.That(c.Callee, Is.SameAs(callee));
    Assert.That(a.Callee, Is.SameAs(b.Callee));
    Assert.That(a.ArgCount, Is.EqualTo(1));
    if (ownsAbi) {
      Assert.That(a.Callee, Is.Not.SameAs(callee));
      var clone = (IrFunction)a.Callee;
      Assert.That(clone.ClonedFrom, Is.EqualTo(callee.Name));
      Assert.That(clone.AllInstructions.OfType<IrCmp>(), Is.Empty);
      Assert.That(CallSiteCloning.Run(module), Is.Zero);
    } else {
      Assert.That(a.Callee, Is.SameAs(callee));
    }
    foreach (var function in module.Functions)
      Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Alignment_GivenDominatingGuard_ThenOnlyAlignedCallsShareAClone() {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var p = new IrArgument(IrType.Ptr, 0, "p");
    var callee = module.AddFunction(new IrFunction("aligned", IrType.I1, [p]));
    var body = callee.CreateBlock("entry");
    body.Append(new IrRet(AlignmentTest(body, p)));
    var q = new IrArgument(IrType.Ptr, 0, "q");
    var caller = module.AddFunction(new IrFunction("main", IrType.Void, [q]));
    var entry = caller.CreateBlock("entry");
    var aligned = caller.CreateBlock("aligned");
    var unknown = caller.CreateBlock("unknown");
    entry.Append(new IrCondBr(AlignmentTest(entry, q), aligned, unknown));
    var fastCalls = Enumerable.Range(0, 3).Select(_ => aligned.Append(new IrCall(IrType.I1, callee, [q]))).ToArray();
    aligned.Append(new IrRet());
    var slow = unknown.Append(new IrCall(IrType.I1, callee, [q]));
    unknown.Append(new IrRet());

    Assert.That(CallSiteCloning.Run(module), Is.EqualTo(1));
    Assert.That(slow.Callee, Is.SameAs(callee));
    Assert.That(fastCalls.All(call => ReferenceEquals(call.Callee, fastCalls[0].Callee)), Is.True);
    Assert.That(fastCalls[0].Callee, Is.Not.SameAs(callee));
    Assert.That(((IrFunction)fastCalls[0].Callee).AllInstructions.OfType<IrCmp>(), Is.Empty);
  }

  private static IrCmp AlignmentTest(IrBasicBlock block, IrValue pointer) {
    var address = block.Append(new IrCast(IrCastOp.PtrToInt, pointer, IrType.U16));
    var bits = block.Append(new IrBinary(IrBinaryOp.And, address, new IrConstantInt(IrType.U16, 7)));
    return block.Append(new IrCmp(IrCmpPred.Eq, bits, new IrConstantInt(IrType.U16, 0)));
  }

  [Test]
  public void Alias_GivenDistinctObjects_ThenOnlyDisjointCallsAvoidReload() {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var p = new IrArgument(IrType.Ptr, 0, "p");
    var q = new IrArgument(IrType.Ptr, 1, "q");
    var callee = module.AddFunction(new IrFunction("reload", IrType.I16, [p, q]));
    var body = callee.CreateBlock("entry");
    var first = body.Append(new IrLoad(IrType.I16, p));
    body.Append(new IrStore(new IrConstantInt(IrType.I16, 7), q));
    var last = body.Append(new IrLoad(IrType.I16, p));
    body.Append(new IrRet(body.Append(new IrBinary(IrBinaryOp.Add, first, last))));
    var caller = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry = caller.CreateBlock("entry");
    var a = entry.Append(new IrAlloca(IrType.I16));
    var b = entry.Append(new IrAlloca(IrType.I16));
    var fastCalls = Enumerable.Range(0, 4).Select(_ => entry.Append(new IrCall(IrType.I16, callee, [a, b]))).ToArray();
    var slow = entry.Append(new IrCall(IrType.I16, callee, [a, a]));
    entry.Append(new IrRet());

    Assert.That(CallSiteCloning.Run(module), Is.EqualTo(1));
    Assert.That(slow.Callee, Is.SameAs(callee));
    Assert.That(fastCalls[0].Callee, Is.Not.SameAs(callee));
    Assert.That(((IrFunction)fastCalls[0].Callee).AllInstructions.OfType<IrLoad>().Count(), Is.EqualTo(1));
    Assert.That(callee.AllInstructions.OfType<IrLoad>().Count(), Is.EqualTo(2));
    foreach (var function in module.Functions)
      Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(0, 2, true)]
  [TestCase(0, 1, false)]
  [TestCase(0, 0, false)]
  [TestCase(65534, 0, true)]
  [TestCase(65535, 0, false)]
  public void Alias_GivenUnknownOffsetsIntoOneObject_ThenGuardedLoopCloneRetainsFallback(
      int offsetA, int offsetB, bool disjoint) {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var p = new IrArgument(IrType.Ptr, 0, "p");
    var q = new IrArgument(IrType.Ptr, 1, "q");
    var callee = module.AddFunction(new IrFunction("reloadLoop", IrType.I16, [p, q]));
    var start = callee.CreateBlock("entry");
    var loop = callee.CreateBlock("loop");
    var done = callee.CreateBlock("done");
    start.Append(new IrBr(loop));
    var first = loop.Append(new IrLoad(IrType.I16, p));
    loop.Append(new IrStore(new IrConstantInt(IrType.I16, 7), q));
    var last = loop.Append(new IrLoad(IrType.I16, p));
    var sum = loop.Append(new IrBinary(IrBinaryOp.Add, first, last));
    var repeat = loop.Append(new IrCmp(IrCmpPred.Ne, sum, new IrConstantInt(IrType.I16, 0)));
    loop.Append(new IrCondBr(repeat, loop, done));
    done.Append(new IrRet(sum));

    var i = new IrArgument(IrType.I32, 0, "i");
    var j = new IrArgument(IrType.I32, 1, "j");
    var caller = module.AddFunction(new IrFunction("main", IrType.I16, [i, j]));
    var entry = caller.CreateBlock("entry");
    var storage = entry.Append(new IrAlloca(IrType.I16) { Count = 8 });
    var a = entry.Append(new IrGep(storage, i));
    var b = entry.Append(new IrGep(storage, j));
    var call = entry.Append(new IrCall(IrType.I16, callee, [a, b]));
    entry.Append(new IrRet(call));

    Assert.That(CallSiteCloning.Run(module), Is.EqualTo(1));
    Assert.That(entry.Terminator, Is.TypeOf<IrCondBr>());
    var dispatch = (IrCondBr)entry.Terminator!;
    Assert.That(dispatch.IfFalse.Instructions.OfType<IrCall>().Single(), Is.SameAs(call));
    Assert.That(call.Callee, Is.SameAs(callee));
    var fastCall = dispatch.IfTrue.Instructions.OfType<IrCall>().Single();
    Assert.That(fastCall.Callee, Is.Not.SameAs(callee));
    Assert.That(fastCall.Args, Is.EqualTo(new IrValue[] { a, b }));
    Assert.That(((IrFunction)fastCall.Callee).AllInstructions.OfType<IrLoad>().Count(), Is.EqualTo(1));
    Assert.That(caller.AllInstructions.OfType<IrPhi>().Count(), Is.EqualTo(1));
    foreach (var function in module.Functions)
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    Assert.That(CallSiteCloning.Run(module), Is.Zero);

    // Evaluate the emitted predicate with concrete low offsets, including partial overlap and wrap.
    // The branch must be selected by the actual IR arithmetic rather than a duplicate test formula.
    var casts = entry.Instructions.OfType<IrCast>().Where(cast => cast.Op == IrCastOp.PtrToInt).ToArray();
    Assert.That(casts, Has.Length.EqualTo(2));
    casts[0].ReplaceAllUsesWith(new IrConstantInt(IrType.U16, offsetA));
    casts[1].ReplaceAllUsesWith(new IrConstantInt(IrType.U16, offsetB));
    Sccp.Run(caller);
    SimplifyCfg.Run(caller);
    var surviving = caller.AllInstructions.OfType<IrCall>().Single();
    Assert.That(surviving.Callee, Is.SameAs(disjoint ? fastCall.Callee : callee));
  }

  [TestCase(2)]
  [TestCase(5)]
  public void Range_GivenDistinctConstantLoopBounds_ThenSpecializeEachAndKeepUnknownGeneral(int shapes) {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var n = new IrArgument(IrType.I16, 0, "n");
    var callee = module.AddFunction(new IrFunction("count", IrType.I16, [n]));
    var start = callee.CreateBlock("entry");
    var loop = callee.CreateBlock("loop");
    var done = callee.CreateBlock("done");
    start.Append(new IrBr(loop));
    var i = loop.AppendPhi(new IrPhi(IrType.I16));
    var next = loop.Append(new IrBinary(IrBinaryOp.Add, i, new IrConstantInt(IrType.I16, 1)));
    var condition = loop.Append(new IrCmp(IrCmpPred.Slt, next, n));
    loop.Append(new IrCondBr(condition, loop, done));
    i.AddIncoming(new IrConstantInt(IrType.I16, 0), start);
    i.AddIncoming(next, loop);
    done.Append(new IrRet(next));

    var unknown = new IrArgument(IrType.I16, 0, "unknown");
    var caller = module.AddFunction(new IrFunction("main", IrType.Void, [unknown]));
    var entry = caller.CreateBlock("entry");
    var small = entry.Append(new IrCall(IrType.I16, callee, [new IrConstantInt(IrType.I16, 3)]));
    var big = entry.Append(new IrCall(IrType.I16, callee, [new IrConstantInt(IrType.I16, 30000)]));
    for (var index = 2; index < shapes; ++index)
      entry.Append(new IrCall(IrType.I16, callee, [new IrConstantInt(IrType.I16, index + 10)]));
    var general = entry.Append(new IrCall(IrType.I16, callee, [unknown]));
    entry.Append(new IrRet());

    Assert.That(CallSiteCloning.Run(module), Is.EqualTo(Math.Min(shapes, 3)));
    Assert.That(general.Callee, Is.SameAs(callee));
    Assert.That(small.Callee, Is.Not.SameAs(big.Callee));
    Assert.That(small.Callee, Is.Not.SameAs(callee));
    foreach (var call in new[] { small, big }) {
      var clone = (IrFunction)call.Callee;
      var comparison = clone.AllInstructions.OfType<IrCmp>().Single();
      Assert.That(((IrConstantInt)comparison.Rhs).Value, Is.EqualTo(((IrConstantInt)call.Args.Single()).Value));
    }
    foreach (var function in module.Functions)
      Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Recursion_GivenDirectCycle_ThenDoNotSpecializeEvenProfitableCalls() {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var n = new IrArgument(IrType.I16, 0, "n");
    var callee = module.AddFunction(new IrFunction("recursive", IrType.I16, [n]));
    var body = callee.CreateBlock("entry");
    var comparison = body.Append(new IrCmp(IrCmpPred.Slt, n, new IrConstantInt(IrType.I16, 10)));
    var recurse = callee.CreateBlock("recurse");
    var done = callee.CreateBlock("done");
    body.Append(new IrCondBr(comparison, done, recurse));
    recurse.Append(new IrRet(recurse.Append(new IrCall(IrType.I16, callee, [n]))));
    done.Append(new IrRet(n));

    var caller = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry = caller.CreateBlock("entry");
    for (var index = 0; index < 8; ++index)
      entry.Append(new IrCall(IrType.I16, callee, [new IrConstantInt(IrType.I16, 3)]));
    entry.Append(new IrCall(IrType.I16, callee, [new IrConstantInt(IrType.I16, 20)]));
    entry.Append(new IrRet());

    Assert.That(CallSiteCloning.Run(module), Is.Zero);
    Assert.That(module.Functions, Has.Count.EqualTo(2));
  }
}
