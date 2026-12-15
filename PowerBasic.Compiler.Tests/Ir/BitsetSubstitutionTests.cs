using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0331 — Boolean-domain proof and whole-array preservation for bitset substitution.</summary>
[TestFixture]
public sealed class BitsetSubstitutionTests {

  [Test]
  public void BooleanGlobalArray_GivenRangeProvenComputedBooleanStore_ThenItPacksToBits() {
    var module = new IrModule("test");
    var flags = module.AddGlobal(new IrGlobalVariable("flags", IrType.I16) {
      Count = 32,
      IsZeroInitialized = true,
    });
    var input = new IrArgument(IrType.I16, 0, "input");
    var index = new IrArgument(IrType.I16, 1, "index");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void, [input, index]));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var compare = entry.Append(new IrCmp(IrCmpPred.Sgt, input, new IrConstantInt(IrType.I16, 0)));
    var widened = entry.Append(new IrCast(IrCastOp.ZExt, compare, IrType.I16));
    var boolean = entry.Append(new IrBinary(IrBinaryOp.Sub, new IrConstantInt(IrType.I16, 0), widened));
    var at = entry.Append(new IrGep(flags, index, IrType.I16));
    entry.Append(new IrStore(boolean, at));
    entry.Append(new IrRet());

    Assert.That(BitsetSubstitution.Run(module), Is.EqualTo(1));
    var packed = module.FindGlobal("flags");
    Assert.That(packed, Is.Not.Null);
    Assert.Multiple(() => {
      Assert.That(packed!.ValueType.SameStorage(IrType.I8), Is.True);
      Assert.That(packed.Count, Is.EqualTo(4));
      Assert.That(fn.AllInstructions.OfType<IrCast>().Any(cast =>
        cast.Op == IrCastOp.Trunc && ReferenceEquals(cast.Value, boolean) && cast.Type.SameStorage(IrType.I8)), Is.True,
        "the proven 0/-1 value should feed the selected packed bit rather than require a branch");
      Assert.That(fn.AllInstructions.OfType<IrStore>().All(store => store.Value.Type.SameStorage(IrType.I8)), Is.True);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void BooleanGlobalArray_GivenAnUnprovenComputedStore_ThenItStaysUnpacked() {
    var module = new IrModule("test");
    var flags = module.AddGlobal(new IrGlobalVariable("flags", IrType.I16) {
      Count = 32,
      IsZeroInitialized = true,
    });
    var value = new IrArgument(IrType.I16, 0, "value");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void, [value]));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var at = entry.Append(new IrGep(flags, new IrConstantInt(IrType.I16, 7), IrType.I16));
    entry.Append(new IrStore(value, at));
    entry.Append(new IrRet());

    Assert.That(BitsetSubstitution.Run(module), Is.Zero);
    Assert.That(module.FindGlobal("flags")!.ValueType.SameStorage(IrType.I16), Is.True);
  }

  [Test]
  public void BooleanGlobalArray_GivenWholeArrayZeroing_ThenMemsetTargetsPackedStorage() {
    var module = new IrModule("test");
    var flags = module.AddGlobal(new IrGlobalVariable("flags", IrType.I16) {
      Count = 32,
      IsZeroInitialized = true,
    });
    var memset = AddMemset(module);
    var fn = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var zero = entry.Append(new IrCall(IrType.Void, memset, [
      flags,
      new IrConstantInt(IrType.I8, 0),
      new IrConstantInt(IrType.I32, 64),
      new IrConstantInt(IrType.I1, 0),
    ]));
    var at = entry.Append(new IrGep(flags, new IrConstantInt(IrType.I16, 9), IrType.I16));
    entry.Append(new IrRet(entry.Append(new IrLoad(IrType.I16, at))));

    Assert.That(BitsetSubstitution.Run(module), Is.EqualTo(1));
    var packed = module.FindGlobal("flags");
    Assert.That(packed, Is.Not.Null);
    Assert.Multiple(() => {
      Assert.That(zero.Args.ElementAt(0), Is.SameAs(packed));
      Assert.That(((IrConstantInt)zero.Args.ElementAt(2)).ZeroExtended, Is.EqualTo(4));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void BooleanGlobalArray_GivenPartialZeroing_ThenItsOriginalLayoutRemainsObservable() {
    var module = new IrModule("test");
    var flags = module.AddGlobal(new IrGlobalVariable("flags", IrType.I16) {
      Count = 32,
      IsZeroInitialized = true,
    });
    var memset = AddMemset(module);
    var fn = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var zero = entry.Append(new IrCall(IrType.Void, memset, [
      flags,
      new IrConstantInt(IrType.I8, 0),
      new IrConstantInt(IrType.I32, 62),
      new IrConstantInt(IrType.I1, 0),
    ]));
    var at = entry.Append(new IrGep(flags, new IrConstantInt(IrType.I16, 9), IrType.I16));
    entry.Append(new IrRet(entry.Append(new IrLoad(IrType.I16, at))));

    Assert.That(BitsetSubstitution.Run(module), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(module.FindGlobal("flags"), Is.SameAs(flags));
      Assert.That(zero.Args.ElementAt(0), Is.SameAs(flags));
      Assert.That(((IrConstantInt)zero.Args.ElementAt(2)).ZeroExtended, Is.EqualTo(62));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(1, 5)]
  [TestCase(3, 9)]
  [TestCase(-2, 9)]
  [TestCase(-8, 17)]
  [TestCase(15, 17)]
  [TestCase(16, 0)]
  [TestCase(-9, 0)]
  public void SmallDomain_GivenBoundedWords_ThenItUsesTheSmallestField(int value, int bytes) {
    var module = new IrModule("test");
    var array = module.AddGlobal(new IrGlobalVariable("values", IrType.I16) { Count = 33 });
    var index = new IrArgument(IrType.I16, 0, "index");
    var fn = module.AddFunction(new IrFunction("f", IrType.I16, [index]));
    var entry = fn.CreateBlock("entry");
    var pointer = entry.Append(new IrGep(array, index, IrType.I16));
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, value), pointer));
    entry.Append(new IrRet(entry.Append(new IrLoad(IrType.I16, pointer))));

    Assert.That(BitsetSubstitution.Run(module), Is.EqualTo(bytes == 0 ? 0 : 1));
    Assert.Multiple(() => {
      Assert.That(module.FindGlobal("values")!.Count, Is.EqualTo(bytes == 0 ? 33 : bytes));
      Assert.That(module.FindGlobal("values")!.ValueType.Bits, Is.EqualTo(bytes == 0 ? 16 : 8));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(BitsetSubstitution.Run(module), Is.Zero);
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void LocalArray_GivenInitializationOrNone_ThenOnlyInitializedStoragePacks(bool initialized) {
    var module = new IrModule("test");
    var memset = AddMemset(module);
    var fn = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = fn.CreateBlock("entry");
    var local = entry.Append(new IrAlloca(IrType.I16) { Count = 32, Name = "values", IsSourceVariable = true });
    if (initialized)
      entry.Append(new IrCall(IrType.Void, memset, [
        local, new IrConstantInt(IrType.I8, 0), new IrConstantInt(IrType.I32, 64),
        new IrConstantInt(IrType.I1, 0),
      ]));
    var at = entry.Append(new IrGep(local, new IrConstantInt(IrType.I32, 16)));
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, 3), at));
    entry.Append(new IrRet(entry.Append(new IrLoad(IrType.I16, at))));

    Assert.That(BitsetSubstitution.Run(module), Is.EqualTo(initialized ? 1 : 0));
    var slot = fn.AllInstructions.OfType<IrAlloca>().Single();
    Assert.Multiple(() => {
      Assert.That(slot.Count, Is.EqualTo(initialized ? 8 : 32));
      Assert.That(slot.IsSourceVariable, Is.True);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(255, 0, 64, true)]
  [TestCase(1, 0, 64, false)]
  [TestCase(255, 1, 64, false)]
  [TestCase(255, 0, 62, false)]
  public void WholeArrayFill_GivenBytePatternAndSize_ThenOnlyExactRepresentableFillsPack(
      int fill, int volatility, int bytes, bool expected) {
    var module = new IrModule("test");
    var array = module.AddGlobal(new IrGlobalVariable("values", IrType.I16) { Count = 32 });
    var memset = AddMemset(module);
    var fn = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = fn.CreateBlock("entry");
    var call = entry.Append(new IrCall(IrType.Void, memset, [
      array, new IrConstantInt(IrType.I8, fill), new IrConstantInt(IrType.I32, bytes),
      new IrConstantInt(IrType.I1, volatility),
    ]));
    entry.Append(new IrRet(entry.Append(new IrLoad(IrType.I16, array))));

    Assert.That(BitsetSubstitution.Run(module), Is.EqualTo(expected ? 1 : 0));
    Assert.Multiple(() => {
      Assert.That(((IrConstantInt)call.Args.ElementAt(2)).ZeroExtended, Is.EqualTo(expected ? 4 : bytes));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(0, true)]
  [TestCase(1, false)]
  public void RawByteGep_GivenAnAlignedOrUnalignedOffset_ThenOnlyAlignedArraysPack(int offset, bool expected) {
    var module = new IrModule("test");
    var array = module.AddGlobal(new IrGlobalVariable("values", IrType.I16) { Count = 32 });
    var fn = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = fn.CreateBlock("entry");
    var at = entry.Append(new IrGep(array, new IrConstantInt(IrType.I32, offset)));
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, 3), at));
    entry.Append(new IrRet(entry.Append(new IrLoad(IrType.I16, at))));

    Assert.That(BitsetSubstitution.Run(module), Is.EqualTo(expected ? 1 : 0));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void SmallArray_GivenManyDynamicAccesses_ThenAccessCostRetainsOriginalStorage() {
    var module = new IrModule("test");
    var array = module.AddGlobal(new IrGlobalVariable("values", IrType.I16) { Count = 8 });
    var index = new IrArgument(IrType.I16, 0, "index");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void, [index]));
    var entry = fn.CreateBlock("entry");
    var at = entry.Append(new IrGep(array, index, IrType.I16));
    for (var i = 0; i < 10; ++i)
      entry.Append(new IrStore(new IrConstantInt(IrType.I16, i & 3), at));
    entry.Append(new IrRet());

    Assert.That(BitsetSubstitution.Run(module), Is.Zero);
    Assert.That(module.FindGlobal("values"), Is.SameAs(array));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase("g.values")]
  [TestCase("static.f.values")]
  public void SourceGlobal_GivenIndependentNativeStorage_ThenLayoutDoesNotChange(string name) {
    var module = new IrModule("test");
    var array = module.AddGlobal(new IrGlobalVariable(name, IrType.I16) { Count = 32 });
    var fn = module.AddFunction(new IrFunction("f", IrType.Void));
    var entry = fn.CreateBlock("entry");
    var at = entry.Append(new IrGep(array, new IrConstantInt(IrType.I16, 1), IrType.I16));
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, 3), at));
    entry.Append(new IrRet());

    Assert.That(BitsetSubstitution.Run(module, preserveSourceGlobalLayout: true), Is.Zero);
    Assert.That(module.FindGlobal(name), Is.SameAs(array));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static IrFunction AddMemset(IrModule module)
    => module.AddFunction(new IrFunction("llvm.memset.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0, "destination"),
      new IrArgument(IrType.I8, 1, "value"),
      new IrArgument(IrType.I32, 2, "bytes"),
      new IrArgument(IrType.I1, 3, "volatile"),
    ]));
}
