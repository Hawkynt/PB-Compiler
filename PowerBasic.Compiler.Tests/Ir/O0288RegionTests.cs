using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class O0288RegionTests {

  [TestCase("rt_str_const")]
  [TestCase("rt_str_chr")]
  [TestCase("rt_str_space")]
  [TestCase("rt_str_string")]
  public void NestedDiamond_GivenScalarBypass_WhenRun_ThenOnlyDeepReaderAllocates(string producer) {
    var (module, fn, condition, allocate, release, length) = Fixture(producer);
    var entry = fn.CreateBlock("entry");
    var outer = fn.CreateBlock("outer");
    var rare = fn.CreateBlock("rare");
    var skip = fn.CreateBlock("skip");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var value = Allocate(b, allocate);
    b.CondBr(condition, outer, skip);
    new IrBuilder(outer).CondBr(condition, rare, skip);
    var reader = new IrBuilder(rare);
    reader.Call(IrType.I32, length, value);
    reader.Br(exit);
    var bypass = new IrBuilder(skip);
    bypass.Add(IrBuilder.ConstI32(1), IrBuilder.ConstI32(2));
    bypass.Br(exit);
    var tail = new IrBuilder(exit);
    var cleanup = tail.Call(IrType.Void, release, value);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(1));
    Assert.That(value.Parent, Is.SameAs(rare));
    Assert.That(cleanup.Parent, Is.SameAs(rare));
    Assert.That(skip.Instructions.OfType<IrCall>(), Is.Empty);
    Assert.That(AllocationSinking.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void MultipleExits_GivenOneAllocatingRegion_WhenRun_ThenCleanupUsesEdgeCorrectPhi() {
    var (module, fn, condition, allocate, release, length) = Fixture("rt_str_const");
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var value = Allocate(b, allocate);
    b.CondBr(condition, rare, exit);
    var reader = new IrBuilder(rare);
    reader.Call(IrType.I32, length, value);
    reader.CondBr(condition, left, right);
    new IrBuilder(left).Br(exit);
    new IrBuilder(right).Br(exit);
    var tail = new IrBuilder(exit);
    var cleanup = tail.Call(IrType.Void, release, value);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(1));
    Assert.That(value.Parent, Is.SameAs(rare));
    Assert.That(cleanup.Parent, Is.SameAs(exit));
    Assert.That(cleanup.GetOperand(1), Is.TypeOf<IrPhi>());
    var phi = (IrPhi)cleanup.GetOperand(1);
    Assert.That(phi.IncomingFrom(left), Is.SameAs(value));
    Assert.That(phi.IncomingFrom(right), Is.SameAs(value));
    Assert.That(phi.IncomingFrom(entry), Is.TypeOf<IrNullPtr>());
    Assert.That(AllocationSinking.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase("call")]
  [TestCase("division")]
  [TestCase("cycle")]
  [TestCase("other-reader")]
  [TestCase("fre")]
  [TestCase("append")]
  public void Diamond_GivenUnsafePathOrHeapObserver_WhenRun_ThenAllocationStays(string barrier) {
    var (module, fn, condition, allocate, release, length) = Fixture("rt_str_const");
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var skip = fn.CreateBlock("skip");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var value = Allocate(b, allocate);
    b.CondBr(condition, rare, skip);
    var reader = new IrBuilder(rare);
    reader.Call(IrType.I32, length, value);
    reader.Br(exit);
    var bypass = new IrBuilder(skip);
    switch (barrier) {
      case "call":
        bypass.Call(IrType.Void, Runtime(module, "opaque", IrType.Void));
        break;
      case "division":
        bypass.SDiv(IrBuilder.ConstI32(1), IrBuilder.ConstI32(0));
        break;
      case "other-reader":
        bypass.Call(IrType.I32, length, value);
        break;
      case "fre":
      case "append":
        var observer = module.AddFunction(new IrFunction("observer", IrType.Void));
        var observe = new IrBuilder(observer.CreateBlock("entry"));
        if (barrier == "fre")
          observe.Call(IrType.I32, Runtime(module, "rt_ems_fre", IrType.I32));
        else
          observe.Call(IrType.Ptr, Runtime(module, "rt_str_append_var", IrType.Ptr, IrType.Ptr, IrType.Ptr),
            new IrNullPtr(), new IrNullPtr());
        observe.Ret();
        break;
    }
    if (barrier == "cycle")
      bypass.CondBr(condition, skip, exit);
    else
      bypass.Br(exit);
    var tail = new IrBuilder(exit);
    var cleanup = tail.Call(IrType.Void, release, value);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.Zero);
    Assert.That(value.Parent, Is.SameAs(entry));
    Assert.That(cleanup.Parent, Is.SameAs(exit));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase("rt_arr_alloc", "rt_arr_free", true, false)]
  [TestCase("rt_arr_alloc", "rt_arr_free", true, true)]
  [TestCase("rt_arr_alloc_nz", "rt_arr_free", true, true)]
  [TestCase("rt_arr_alloc_ptr", "rt_arr_free_ptr", true, true)]
  [TestCase("rt_arr_alloc", "rt_arr_free_ptr", false, true)]
  public void Array_GivenMatchedLifetime_WhenRun_ThenOnlyMatchingReleaseSinks(
      string allocator, string releaser, bool expected, bool far) {
    var module = new IrModule("test");
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void, [condition]));
    var pointerType = far ? IrType.FarPtr : IrType.Ptr;
    var allocate = Runtime(module, allocator, pointerType, IrType.I32);
    var release = Runtime(module, releaser, IrType.Void, pointerType, IrType.I32);
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var count = IrBuilder.ConstI32(8);
    var value = b.Call(pointerType, allocate, count);
    b.CondBr(condition, rare, exit);
    var reader = new IrBuilder(rare);
    reader.Store(IrBuilder.ConstI32(42), value);
    reader.Load(IrType.I32, value);
    reader.Br(exit);
    var tail = new IrBuilder(exit);
    var cleanup = tail.Call(IrType.Void, release, value, count);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(expected ? 1 : 0));
    Assert.That(value.Parent, Is.SameAs(expected ? rare : entry));
    Assert.That(cleanup.Parent, Is.SameAs(expected ? rare : exit));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase("rt_str_left", false)]
  [TestCase("rt_str_right", false)]
  [TestCase("rt_str_mid", false)]
  [TestCase("rt_str_mid2", false)]
  [TestCase("rt_str_left", true)]
  public void Substring_GivenOwnedInput_WhenRun_ThenBypassReleasesItExactlyOnce(string name, bool shared) {
    var (module, fn, condition, allocate, release, length) = Fixture("rt_str_const");
    var slice = name == "rt_str_mid"
      ? Runtime(module, name, IrType.Ptr, IrType.Ptr, IrType.I32, IrType.I32)
      : Runtime(module, name, IrType.Ptr, IrType.Ptr, IrType.I32);
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var input = Allocate(b, allocate);
    if (shared)
      b.Call(IrType.I32, length, input);
    var value = name == "rt_str_mid"
      ? b.Call(IrType.Ptr, slice, input, IrBuilder.ConstI32(1), IrBuilder.ConstI32(2))
      : b.Call(IrType.Ptr, slice, input, IrBuilder.ConstI32(2));
    b.CondBr(condition, rare, exit);
    var reader = new IrBuilder(rare);
    reader.Call(IrType.I32, length, value);
    reader.Br(exit);
    var tail = new IrBuilder(exit);
    var cleanup = tail.Call(IrType.Void, release, value);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(shared ? 0 : 1));
    Assert.That(input.Parent, Is.SameAs(entry));
    Assert.That(value.Parent, Is.SameAs(shared ? entry : rare));
    if (!shared) {
      var calls = exit.Instructions.OfType<IrCall>().ToArray();
      Assert.That(calls, Has.Length.EqualTo(2));
      Assert.That(calls[1], Is.SameAs(cleanup));
      var inputPhi = (IrPhi)calls[0].GetOperand(1);
      Assert.That(inputPhi.IncomingFrom(entry), Is.SameAs(input));
      Assert.That(inputPhi.IncomingFrom(rare), Is.TypeOf<IrNullPtr>());
      var resultPhi = (IrPhi)cleanup.GetOperand(1);
      Assert.That(resultPhi.IncomingFrom(entry), Is.TypeOf<IrNullPtr>());
      Assert.That(resultPhi.IncomingFrom(rare), Is.SameAs(value));
    }
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void IntermediateJoin_GivenMixedPredecessors_WhenRun_ThenCleanupHandleFlowsThroughJoin() {
    var (module, fn, condition, allocate, release, length) = Fixture("rt_str_const");
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var shared = fn.CreateBlock("shared");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var value = Allocate(b, allocate);
    b.CondBr(condition, rare, shared);
    var reader = new IrBuilder(rare);
    reader.Call(IrType.I32, length, value);
    reader.Br(shared);
    new IrBuilder(shared).Br(exit);
    var tail = new IrBuilder(exit);
    var cleanup = tail.Call(IrType.Void, release, value);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(1));
    Assert.That(value.Parent, Is.SameAs(rare));
    var phi = shared.Phis.Single();
    Assert.That(phi.IncomingFrom(entry), Is.TypeOf<IrNullPtr>());
    Assert.That(phi.IncomingFrom(rare), Is.SameAs(value));
    Assert.That(cleanup.GetOperand(1), Is.SameAs(phi));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Array_GivenPointerStoredThroughItsDerivedAddress_WhenRun_ThenEscapePreventsSinking() {
    var module = new IrModule("test");
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void, [condition]));
    var allocate = Runtime(module, "rt_arr_alloc", IrType.Ptr, IrType.I32);
    var release = Runtime(module, "rt_arr_free", IrType.Void, IrType.Ptr, IrType.I32);
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var count = IrBuilder.ConstI32(8);
    var value = b.Call(IrType.Ptr, allocate, count);
    b.CondBr(condition, rare, exit);
    var reader = new IrBuilder(rare);
    var derived = reader.Gep(value, IrBuilder.ConstI32(0));
    reader.Store(value, derived);
    reader.Br(exit);
    var tail = new IrBuilder(exit);
    tail.Call(IrType.Void, release, value, count);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.Zero);
    Assert.That(value.Parent, Is.SameAs(entry));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Array_GivenMultipleAllocatingExits_WhenRun_ThenEachExitReleasesOnce() {
    var module = new IrModule("test");
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void, [condition]));
    var allocate = Runtime(module, "rt_arr_alloc", IrType.FarPtr, IrType.I32);
    var release = Runtime(module, "rt_arr_free", IrType.Void, IrType.FarPtr, IrType.I32);
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var count = IrBuilder.ConstI32(8);
    var value = b.Call(IrType.FarPtr, allocate, count);
    b.CondBr(condition, rare, exit);
    var reader = new IrBuilder(rare);
    reader.Store(IrBuilder.ConstI32(42), value);
    reader.CondBr(condition, left, right);
    new IrBuilder(left).Br(exit);
    new IrBuilder(right).Br(exit);
    var tail = new IrBuilder(exit);
    tail.Call(IrType.Void, release, value, count);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(1));
    Assert.That(value.Parent, Is.SameAs(rare));
    Assert.That(exit.Instructions.OfType<IrCall>(), Is.Empty);
    foreach (var block in new[] { left, right }) {
      var cleanup = block.Instructions.OfType<IrCall>().Single();
      Assert.That(cleanup.Callee, Is.SameAs(release));
      Assert.That(cleanup.GetOperand(1), Is.SameAs(value));
      Assert.That(cleanup.GetOperand(2), Is.SameAs(count));
    }
    Assert.That(AllocationSinking.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Phi_GivenConditionalBorrowedAlias_WhenRun_ThenOnlyNonConsumingUsesSink(bool consumes) {
    var (module, fn, condition, allocate, release, length) = Fixture("rt_str_const");
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var value = Allocate(b, allocate);
    b.CondBr(condition, rare, exit);
    new IrBuilder(rare).CondBr(condition, left, right);
    new IrBuilder(left).Br(join);
    new IrBuilder(right).Br(join);
    var phi = join.AppendPhi(new IrPhi(IrType.Ptr));
    phi.AddIncoming(value, left);
    phi.AddIncoming(new IrNullPtr(), right);
    var reader = new IrBuilder(join);
    if (consumes)
      reader.Call(IrType.I32, Runtime(module, "rt_str_len", IrType.I32, IrType.Ptr), phi);
    else
      reader.Call(IrType.I32, length, phi);
    reader.Br(exit);
    var tail = new IrBuilder(exit);
    var cleanup = tail.Call(IrType.Void, release, value);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(consumes ? 0 : 1));
    Assert.That(value.Parent, Is.SameAs(consumes ? entry : left));
    Assert.That(phi.IncomingFrom(left), Is.SameAs(value));
    Assert.That(cleanup.Parent, Is.SameAs(exit));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Array_GivenMixedSuccessorEdge_WhenRun_ThenOnlyAllocatingEdgesRelease() {
    var module = new IrModule("test");
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void, [condition]));
    var allocate = Runtime(module, "rt_arr_alloc", IrType.FarPtr, IrType.I32);
    var release = Runtime(module, "rt_arr_free", IrType.Void, IrType.FarPtr, IrType.I32);
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var use = fn.CreateBlock("use");
    var join = fn.CreateBlock("join");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var count = IrBuilder.ConstI32(8);
    var value = b.Call(IrType.FarPtr, allocate, count);
    b.CondBr(condition, rare, join);
    var reader = new IrBuilder(rare);
    reader.Store(IrBuilder.ConstI32(42), value);
    reader.CondBr(condition, join, use);
    var later = new IrBuilder(use);
    later.Load(IrType.I32, value);
    later.Br(join);
    var phi = join.AppendPhi(new IrPhi(IrType.I32));
    var bypassValue = IrBuilder.ConstI32(1);
    var rareValue = IrBuilder.ConstI32(2);
    var useValue = IrBuilder.ConstI32(3);
    phi.AddIncoming(bypassValue, entry);
    phi.AddIncoming(rareValue, rare);
    phi.AddIncoming(useValue, use);
    new IrBuilder(join).Br(exit);
    var tail = new IrBuilder(exit);
    tail.Call(IrType.Void, release, value, count);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(1));
    Assert.That(value.Parent, Is.SameAs(rare));
    var split = ((IrCondBr)rare.Terminator!).IfTrue;
    Assert.That(split, Is.Not.SameAs(join));
    Assert.That(split.Successors.Single(), Is.SameAs(join));
    Assert.That(phi.IncomingFrom(split), Is.SameAs(rareValue));
    Assert.That(phi.IncomingFrom(rare), Is.Null);
    Assert.That(phi.IncomingFrom(entry), Is.SameAs(bypassValue));
    Assert.That(phi.IncomingFrom(use), Is.SameAs(useValue));
    foreach (var block in new[] { split, use }) {
      var cleanup = block.Instructions.OfType<IrCall>().Single();
      Assert.That(cleanup.Callee, Is.SameAs(release));
      Assert.That(cleanup.GetOperand(1), Is.SameAs(value));
      Assert.That(cleanup.GetOperand(2), Is.SameAs(count));
    }
    Assert.That(join.Instructions.OfType<IrCall>(), Is.Empty);
    Assert.That(exit.Instructions.OfType<IrCall>(), Is.Empty);
    Assert.That(AllocationSinking.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Phi_GivenMixedJoinReader_WhenRun_ThenOnlyBorrowedAliasSinks(bool consumes) {
    var (module, fn, condition, allocate, release, length) = Fixture("rt_str_const");
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var join = fn.CreateBlock("join");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var value = Allocate(b, allocate);
    b.CondBr(condition, rare, join);
    new IrBuilder(rare).Br(join);
    var phi = join.AppendPhi(new IrPhi(IrType.Ptr));
    phi.AddIncoming(value, rare);
    phi.AddIncoming(new IrNullPtr(), entry);
    var reader = new IrBuilder(join);
    var read = consumes
      ? Runtime(module, "rt_str_len", IrType.I32, IrType.Ptr)
      : length;
    reader.Call(IrType.I32, read, phi);
    reader.Br(exit);
    var tail = new IrBuilder(exit);
    var cleanup = tail.Call(IrType.Void, release, value);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(consumes ? 0 : 1));
    Assert.That(value.Parent, Is.SameAs(consumes ? entry : rare));
    Assert.That(phi.IncomingFrom(rare), Is.SameAs(value));
    Assert.That(cleanup.Parent, Is.SameAs(exit));
    if (!consumes) {
      var owned = (IrPhi)cleanup.GetOperand(1);
      Assert.That(owned.IncomingFrom(rare), Is.SameAs(value));
      Assert.That(owned.IncomingFrom(entry), Is.TypeOf<IrNullPtr>());
    }
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void String_GivenConsumingLengthAndExplicitFree_WhenRun_ThenAllocationStays() {
    var (module, fn, condition, allocate, release, _) = Fixture("rt_str_const");
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var value = Allocate(b, allocate);
    b.CondBr(condition, rare, exit);
    var reader = new IrBuilder(rare);
    reader.Call(IrType.I32, Runtime(module, "rt_str_len", IrType.I32, IrType.Ptr), value);
    reader.Br(exit);
    var tail = new IrBuilder(exit);
    tail.Call(IrType.Void, release, value);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.Zero);
    Assert.That(value.Parent, Is.SameAs(entry));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(32750, 0, true)]
  [TestCase(32751, 0, false)]
  [TestCase(5, 3, false)]
  public void HeapDemand_GivenBoundedOrExhaustedStringHeap_WhenRun_ThenOnlyProvenAllocationSinks(
      int size, int otherAllocations, bool expected) {
    var (module, fn, condition, allocate, release, length) = Fixture("rt_str_const");
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var value = b.Call(IrType.Ptr, allocate, new IrNullPtr(), IrBuilder.ConstI32(size));
    b.CondBr(condition, rare, exit);
    var reader = new IrBuilder(rare);
    reader.Call(IrType.I32, length, value);
    reader.Br(exit);
    var tail = new IrBuilder(exit);
    tail.Call(IrType.Void, release, value);
    tail.Ret();
    if (otherAllocations > 0) {
      var other = module.AddFunction(new IrFunction("other", IrType.Void));
      var ob = new IrBuilder(other.CreateBlock("entry"));
      for (var i = 0; i < otherAllocations; ++i)
        ob.Call(IrType.Ptr, allocate, new IrNullPtr(), IrBuilder.ConstI32(32750));
      ob.Ret();
    }

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(expected ? 1 : 0));
    Assert.That(value.Parent, Is.SameAs(expected ? rare : entry));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(2, true)]
  [TestCase(32750, false)]
  public void Repeat_GivenOwnedInputAndBoundedLength_WhenRun_ThenBypassReleasesInput(int count, bool expected) {
    var (module, fn, condition, allocate, release, length) = Fixture("rt_str_const");
    var repeat = Runtime(module, "rt_str_repeat", IrType.Ptr, IrType.I32, IrType.Ptr);
    var entry = fn.CreateBlock("entry");
    var rare = fn.CreateBlock("rare");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var input = Allocate(b, allocate);
    var value = b.Call(IrType.Ptr, repeat, IrBuilder.ConstI32(count), input);
    b.CondBr(condition, rare, exit);
    var reader = new IrBuilder(rare);
    reader.Call(IrType.I32, length, value);
    reader.Br(exit);
    var tail = new IrBuilder(exit);
    tail.Call(IrType.Void, release, value);
    tail.Ret();

    Assert.That(AllocationSinking.Run(fn), Is.EqualTo(expected ? 1 : 0));
    Assert.That(value.Parent, Is.SameAs(expected ? rare : entry));
    if (expected) {
      var bypass = (IrPhi)exit.Instructions.OfType<IrCall>().First().GetOperand(1);
      Assert.That(bypass.IncomingFrom(entry), Is.SameAs(input));
      Assert.That(bypass.IncomingFrom(rare), Is.TypeOf<IrNullPtr>());
    }
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  private static (IrModule Module, IrFunction Function, IrArgument Condition,
      IrFunction Allocate, IrFunction Release, IrFunction Length) Fixture(string producer) {
    var module = new IrModule("test");
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void, [condition]));
    var allocate = producer switch {
      "rt_str_const" => Runtime(module, producer, IrType.Ptr, IrType.Ptr, IrType.I32),
      "rt_str_string" => Runtime(module, producer, IrType.Ptr, IrType.I32, IrType.I32),
      _ => Runtime(module, producer, IrType.Ptr, IrType.I32),
    };
    return (module, fn, condition, allocate,
      Runtime(module, "rt_str_free", IrType.Void, IrType.Ptr),
      Runtime(module, "rt_str_len_borrow", IrType.I32, IrType.Ptr));
  }

  private static IrCall Allocate(IrBuilder builder, IrFunction allocate) => allocate.Name switch {
    "rt_str_const" => builder.Call(IrType.Ptr, allocate, new IrNullPtr(), IrBuilder.ConstI32(5)),
    "rt_str_string" => builder.Call(IrType.Ptr, allocate, IrBuilder.ConstI32(5), IrBuilder.ConstI32('a')),
    _ => builder.Call(IrType.Ptr, allocate, IrBuilder.ConstI32(5)),
  };

  private static IrFunction Runtime(IrModule module, string name, IrType result, params IrType[] parameters)
    => module.AddFunction(new IrFunction(name, result,
      parameters.Select((type, index) => new IrArgument(type, index))));
}
