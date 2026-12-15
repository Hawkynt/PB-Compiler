using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class SpeculativeLoadHoistingTests {

  [TestCase(0, true)]
  [TestCase(3, true)]
  [TestCase(-1, false)]
  [TestCase(4, false)]
  public void Run_GivenAnArrayElement_ThenHoistsOnlyWithinBounds(int index, bool expected) {
    var (fn, entry, arm, _, result) = BuildDiamond();
    var array = new IrGlobalVariable("a", IrType.I16) { Count = 4 };
    var address = arm.InsertBefore(new IrGep(array, IrBuilder.ConstI32(index), IrType.I16), arm.Terminator!);
    var load = arm.InsertBefore(new IrLoad(IrType.I16, address), arm.Terminator!);
    result.AddIncoming(load, arm);

    Assert.That(SpeculativeLoadHoisting.Run(fn), Is.EqualTo(expected ? 1 : 0));
    Assert.That(load.Parent, Is.SameAs(expected ? entry : arm));
    Assert.That(address.Parent, Is.SameAs(expected ? entry : arm));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(SpeculativeLoadHoisting.Run(fn), Is.Zero);
    if (expected) {
      Assert.That(IfConversion.Run(fn), Is.EqualTo(1));
      Assert.That(fn.AllInstructions.OfType<IrCondBr>(), Is.Empty);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenAnEarlierStore_ThenRequiresDisjointStorage(bool aliases) {
    var (fn, entry, arm, _, result) = BuildDiamond();
    var array = new IrGlobalVariable("a", IrType.I16);
    var target = aliases ? array : new IrGlobalVariable("b", IrType.I16);
    var store = arm.InsertBefore(new IrStore(new IrConstantInt(IrType.I16, 7), target), arm.Terminator!);
    var load = arm.InsertBefore(new IrLoad(IrType.I16, array), arm.Terminator!);
    result.AddIncoming(load, arm);

    Assert.That(SpeculativeLoadHoisting.Run(fn), Is.EqualTo(aliases ? 0 : 1));
    Assert.That(load.Parent, Is.SameAs(aliases ? arm : entry));
    Assert.That(store.Parent, Is.SameAs(arm));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenAnUnknownPointer_ThenDoesNotSpeculate(bool device) {
    var (fn, _, arm, _, result) = BuildDiamond();
    var pointer = fn.AddParameter(new IrArgument(IrType.Ptr, 1, "p"));
    var load = arm.InsertBefore(new IrLoad(IrType.I16, pointer) { IsDeviceRead = device }, arm.Terminator!);
    result.AddIncoming(load, arm);

    Assert.That(SpeculativeLoadHoisting.Run(fn), Is.Zero);
    Assert.That(load.Parent, Is.SameAs(arm));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenAnEntrySlot_ThenRequiresInitializationBeforeSpeculation(bool initialized) {
    var (fn, entry, arm, _, result) = BuildDiamond();
    var slot = entry.InsertBefore(new IrAlloca(IrType.I16), entry.Terminator!);
    if (initialized)
      entry.InsertBefore(new IrStore(new IrConstantInt(IrType.I16, 5), slot), entry.Terminator!);
    var load = arm.InsertBefore(new IrLoad(IrType.I16, slot), arm.Terminator!);
    result.AddIncoming(load, arm);

    Assert.That(SpeculativeLoadHoisting.Run(fn), Is.EqualTo(initialized ? 1 : 0));
    Assert.That(load.Parent, Is.SameAs(initialized ? entry : arm));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenAnIndexBoundedOnlyOnTheTakenEdge_ThenDoesNotUseThatFact(bool maskBeforeBranch) {
    var (fn, entry, arm, other, result) = BuildDiamond();
    var index = fn.AddParameter(new IrArgument(IrType.I32, 1, "i"));
    var branch = (IrCondBr)entry.Terminator!;
    var bound = entry.InsertBefore(new IrCmp(IrCmpPred.Ult, index, IrBuilder.ConstI32(4)), branch);
    branch.EraseFromParent();
    entry.Append(new IrCondBr(bound, arm, other));
    IrValue subscript = maskBeforeBranch
      ? entry.InsertBefore(new IrBinary(IrBinaryOp.And, index, IrBuilder.ConstI32(3)), entry.Terminator!)
      : index;
    var array = new IrGlobalVariable("a", IrType.I16) { Count = 4 };
    var address = arm.InsertBefore(new IrGep(array, subscript, IrType.I16), arm.Terminator!);
    var load = arm.InsertBefore(new IrLoad(IrType.I16, address), arm.Terminator!);
    result.AddIncoming(load, arm);

    Assert.That(SpeculativeLoadHoisting.Run(fn), Is.EqualTo(maskBeforeBranch ? 1 : 0));
    Assert.That(load.Parent, Is.SameAs(maskBeforeBranch ? entry : arm));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(2, true)]
  [TestCase(3, false)]
  public void Run_GivenScaledByteOffset_ThenRequiresTheElementStride(int stride, bool expected) {
    var (fn, entry, arm, _, result) = BuildDiamond();
    var index = fn.AddParameter(new IrArgument(IrType.I32, 1, "i"));
    var bounded = entry.InsertBefore(new IrBinary(IrBinaryOp.And, index, IrBuilder.ConstI32(3)), entry.Terminator!);
    var offset = arm.InsertBefore(new IrBinary(IrBinaryOp.Mul, bounded, IrBuilder.ConstI32(stride)), arm.Terminator!);
    var array = new IrGlobalVariable("a", IrType.I16) { Count = 4 };
    var address = arm.InsertBefore(new IrGep(array, offset), arm.Terminator!);
    var load = arm.InsertBefore(new IrLoad(IrType.I16, address), arm.Terminator!);
    result.AddIncoming(load, arm);

    Assert.That(SpeculativeLoadHoisting.Run(fn), Is.EqualTo(expected ? 1 : 0));
    Assert.That(offset.Parent, Is.SameAs(expected ? entry : arm));
    Assert.That(address.Parent, Is.SameAs(expected ? entry : arm));
    Assert.That(load.Parent, Is.SameAs(expected ? entry : arm));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_GivenADeviceReadThroughAnOtherwiseSafeAddress_ThenLeavesItConditional() {
    var (fn, _, arm, _, result) = BuildDiamond();
    var array = new IrGlobalVariable("a", IrType.I16);
    var load = arm.InsertBefore(new IrLoad(IrType.I16, array) { IsDeviceRead = true }, arm.Terminator!);
    result.AddIncoming(load, arm);

    Assert.That(SpeculativeLoadHoisting.Run(fn), Is.Zero);
    Assert.That(load.Parent, Is.SameAs(arm));
  }

  [Test]
  public void Run_GivenAnOpaqueCallBeforeTheLoad_ThenLeavesTheLoadConditional() {
    var (fn, _, arm, _, result) = BuildDiamond();
    var callee = new IrFunction("opaque", IrType.Void);
    var array = new IrGlobalVariable("a", IrType.I16);
    arm.InsertBefore(new IrCall(IrType.Void, callee, []), arm.Terminator!);
    var load = arm.InsertBefore(new IrLoad(IrType.I16, array), arm.Terminator!);
    result.AddIncoming(load, arm);

    Assert.That(SpeculativeLoadHoisting.Run(fn), Is.Zero);
    Assert.That(load.Parent, Is.SameAs(arm));
  }

  private static (IrFunction Fn, IrBasicBlock Entry, IrBasicBlock Arm, IrBasicBlock Other, IrPhi Result)
      BuildDiamond() {
    var condition = new IrArgument(IrType.I1, 0, "c");
    var fn = new IrFunction("f", IrType.I16, [condition]);
    var entry = fn.CreateBlock("entry");
    var arm = fn.CreateBlock("arm");
    var other = fn.CreateBlock("other");
    var merge = fn.CreateBlock("merge");
    new IrBuilder(entry).CondBr(condition, arm, other);
    new IrBuilder(arm).Br(merge);
    new IrBuilder(other).Br(merge);
    var result = new IrBuilder(merge).Phi(IrType.I16);
    result.AddIncoming(new IrConstantInt(IrType.I16, 0), other);
    new IrBuilder(merge).Ret(result);
    return (fn, entry, arm, other, result);
  }
}
