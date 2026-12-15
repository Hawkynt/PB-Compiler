using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class AliasProvenanceTests {

  private static IrCall Allocate(IrBuilder b, int bytes, string name = "rt_arr_alloc") {
    var allocator = new IrFunction(name, IrType.FarPtr, [new IrArgument(IrType.I32, 0)]);
    return b.Call(IrType.FarPtr, allocator, IrBuilder.ConstI32(bytes));
  }

  [Test]
  public void GivenFreshPositiveAllocations_WhenAccessesAreInBounds_ThenDisjoint() {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = Allocate(b, 8);
    var second = Allocate(b, 8, "rt_arr_alloc_nz");
    var element = b.Gep(first, IrBuilder.ConstI32(3), IrType.I16);
    b.Ret();

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(element, IrType.I16, second, IrType.I16),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(second, IrType.I16, element, IrType.I16),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(element, IrType.I32, second, IrType.I16),
        Is.EqualTo(IrAliasResult.MayAlias), "access crosses the end of the allocation");
    });
  }

  [Test]
  public void GivenPrivateDescriptorCopies_WhenLoaded_ThenOriginalAllocationIsRetained() {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var firstSlot = b.Alloca(IrType.FarPtr);
    var copySlot = b.Alloca(IrType.FarPtr);
    var first = Allocate(b, 8);
    var second = Allocate(b, 8);
    b.Store(first, firstSlot);
    b.Store(b.Load(IrType.FarPtr, firstSlot), copySlot);
    var copy = b.Load(IrType.FarPtr, copySlot);
    b.Ret();

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(copy, IrType.I16, second, IrType.I16),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(copy, IrType.I16, first, IrType.I16),
        Is.Not.EqualTo(IrAliasResult.NoAlias));
    });
  }

  [TestCase(0, "rt_arr_alloc")]
  [TestCase(8, "unknown_allocator")]
  public void GivenUnprovenAllocation_WhenQueried_ThenMayAlias(int size, string name) {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = Allocate(b, size, name);
    var second = Allocate(b, 8);
    b.Ret();

    Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, second, IrType.I16),
      Is.EqualTo(IrAliasResult.MayAlias));
  }

  [Test]
  public void GivenRewrittenPrivateDescriptor_WhenLoaded_ThenLatestDefinitionWins() {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var slot = b.Alloca(IrType.FarPtr);
    var first = Allocate(b, 8);
    var second = Allocate(b, 8);
    b.Store(first, slot);
    b.Store(second, slot);
    var unknown = b.Load(IrType.FarPtr, slot);
    b.Ret();

    Assert.That(IrAliasAnalysis.Alias(unknown, IrType.I16, first, IrType.I16),
      Is.EqualTo(IrAliasResult.NoAlias));
  }

  [Test]
  public void GivenTypedStorageChoice_WhenAllAlternativesDisjoint_ThenNoAlias() {
    var condition = new IrArgument(IrType.I1, 0);
    var first = new IrAlloca(IrType.I16);
    var alternate = new IrAlloca(IrType.I16);
    var unrelated = new IrAlloca(IrType.F32);
    var choice = new IrSelect(condition, first, alternate);

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(choice, IrType.I16, unrelated, IrType.F32),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(choice, IrType.I16, first, IrType.F32),
        Is.EqualTo(IrAliasResult.MayAlias), "an alternate type cannot hide a possible UNION overlay");
    });
  }

  [Test]
  public void GivenDifferentAccessTypesThroughByRef_WhenQueried_ThenMayAlias() {
    var first = new IrArgument(IrType.Ptr, 0);
    var second = new IrArgument(IrType.Ptr, 1);

    Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, second, IrType.F32),
      Is.EqualTo(IrAliasResult.MayAlias));
  }

  [Test]
  public void GivenDisjointAllocationStore_WhenMemorySsaWalks_ThenItSkipsStore() {
    var fn = new IrFunction("f", IrType.I16);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = Allocate(b, 8);
    var second = Allocate(b, 8);
    var initial = b.Store(new IrConstantInt(IrType.I16, 7), first);
    b.Store(new IrConstantInt(IrType.I16, 9), second);
    var load = b.Load(IrType.I16, first);
    b.Ret(load);

    var memory = IrMemorySsa.Build(fn);
    Assert.That(memory.GetClobberingAccess(load), Is.SameAs(memory.AccessFor(initial)));
  }

  [Test]
  public void GivenLoadsOnEitherSideOfDescriptorWrite_WhenQueried_ThenDefinitionsStayDistinct() {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var slot = b.Alloca(IrType.FarPtr);
    var uninitialized = b.Load(IrType.FarPtr, slot);
    var first = Allocate(b, 8);
    var second = Allocate(b, 8);
    b.Store(first, slot);
    var before = b.Load(IrType.FarPtr, slot);
    b.Store(second, slot);
    var after = b.Load(IrType.FarPtr, slot);
    b.Ret();

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(before, IrType.I16, after, IrType.I16),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(uninitialized, IrType.I16, first, IrType.I16),
        Is.EqualTo(IrAliasResult.MayAlias));
    });
  }

  [Test]
  public void GivenBoundedDynamicOffset_WhenEveryByteFits_ThenDistinctAllocationsAreDisjoint() {
    var index = new IrArgument(IrType.I1, 0);
    var fn = new IrFunction("f", IrType.Void, [index]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = Allocate(b, 4);
    var second = Allocate(b, 4);
    var address = b.Gep(first, b.ZExt(index, IrType.I32), IrType.I16);
    b.Ret();

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(address, IrType.I16, second, IrType.I16),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(address, IrType.I32, second, IrType.I16),
        Is.EqualTo(IrAliasResult.MayAlias));
    });
  }

  [Test]
  public void GivenAllocationPassedToOpaqueCall_WhenQueried_ThenMayAlias() {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = Allocate(b, 8);
    var second = Allocate(b, 8);
    var opaque = new IrFunction("opaque", IrType.Void, [new IrArgument(IrType.FarPtr, 0)]);
    b.Call(IrType.Void, opaque, first);
    b.Ret();

    Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, second, IrType.I16),
      Is.EqualTo(IrAliasResult.MayAlias));
  }

  [Test]
  public void GivenBranchDependentDescriptor_WhenEveryReachingAllocationIsDisjoint_ThenNoAlias() {
    var condition = new IrArgument(IrType.I1, 0);
    var fn = new IrFunction("f", IrType.Void, [condition]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var b = new IrBuilder(entry);
    var descriptor = b.Alloca(IrType.FarPtr);
    var unrelated = Allocate(b, 8);
    b.CondBr(condition, left, right);
    b.Position(left);
    var a = Allocate(b, 8);
    b.Store(a, descriptor);
    b.Br(join);
    b.Position(right);
    b.Store(Allocate(b, 8), descriptor);
    b.Br(join);
    b.Position(join);
    var choice = b.Load(IrType.FarPtr, descriptor);
    b.Ret();

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(choice, IrType.I16, unrelated, IrType.I16),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(choice, IrType.I16, a, IrType.I16),
        Is.EqualTo(IrAliasResult.MayAlias));
    });
  }

  [Test]
  public void GivenPointerCountAllocation_WhenMinimumExtentFits_ThenNoAlias() {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = Allocate(b, 4, "rt_arr_alloc_ptr");
    var second = Allocate(b, 8);
    var address = b.Gep(first, IrBuilder.ConstI32(6));
    b.Ret();

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(address, IrType.I16, second, IrType.I16),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(address, IrType.I32, second, IrType.I16),
        Is.EqualTo(IrAliasResult.MayAlias));
    });
  }

  [Test]
  public void GivenKnownReallocation_WhenComparedWithUnrelatedLiveRoot_ThenNoAlias() {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = Allocate(b, 8);
    var unrelated = Allocate(b, 8);
    var realloc = new IrFunction("rt_arr_realloc", IrType.FarPtr,
      [new IrArgument(IrType.FarPtr, 0), new IrArgument(IrType.I32, 1), new IrArgument(IrType.I32, 2)]);
    var resized = b.Call(IrType.FarPtr, realloc, first, IrBuilder.ConstI32(8), IrBuilder.ConstI32(16));
    b.Ret();

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(resized, IrType.I16, unrelated, IrType.I16),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, resized, IrType.I16),
        Is.EqualTo(IrAliasResult.MayAlias), "a context-free query cannot prove a retired allocation live");
    });
  }

  [Test]
  public void GivenNarrowUnsignedIndex_WhenTargetInterpretationsDisagree_ThenMayAlias() {
    var index = new IrArgument(IrType.U8, 0);
    var fn = new IrFunction("f", IrType.Void, [index]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = Allocate(b, 256);
    var second = Allocate(b, 8);
    var address = b.Gep(first, index);
    b.Ret();

    Assert.That(IrAliasAnalysis.Alias(address, IrType.I8, second, IrType.I8),
      Is.EqualTo(IrAliasResult.MayAlias));
  }

  [Test]
  public void GivenIndependentNonemptyStrings_WhenQueriedAsHandles_ThenDistinctFromByteAddresses() {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var producer = new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]);
    var duplicate = new IrFunction("rt_str_dup", IrType.Ptr, [new IrArgument(IrType.Ptr, 0)]);
    var literal = new IrGlobalVariable("literal", IrType.I8) { Bytes = [65] };
    var slot = b.Alloca(IrType.Ptr);
    var first = b.Call(IrType.Ptr, producer, literal, IrBuilder.ConstI32(1));
    var second = b.Call(IrType.Ptr, duplicate, first);
    b.Store(second, slot);
    var copy = b.Load(IrType.Ptr, slot);
    var empty = b.Call(IrType.Ptr, producer, literal, IrBuilder.ConstI32(0));
    b.Ret();

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.AliasAllocationHandles(first, copy, IrAllocationHandleKind.String),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.AliasAllocationHandles(second, copy, IrAllocationHandleKind.String),
        Is.Not.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.AliasAllocationHandles(first, empty, IrAllocationHandleKind.String),
        Is.EqualTo(IrAliasResult.MayAlias));
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I8, second, IrType.I8),
        Is.EqualTo(IrAliasResult.MayAlias), "DOS string handles are not byte addresses");
    });
  }

  [TestCase("rt_huge_alloc", IrAllocationHandleKind.Huge)]
  [TestCase("rt_ems_alloc", IrAllocationHandleKind.Ems)]
  public void GivenIndependentPagedAllocations_WhenQueriedAsHandles_ThenDisjoint(
      string name, IrAllocationHandleKind kind) {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var allocator = new IrFunction(name, IrType.I16, [new IrArgument(IrType.I32, 0)]);
    var slot = b.Alloca(IrType.I16);
    var first = b.Call(IrType.I16, allocator, IrBuilder.ConstI32(64));
    var second = b.Call(IrType.I16, allocator, IrBuilder.ConstI32(64));
    b.Store(second, slot);
    var copy = b.Load(IrType.I16, slot);
    b.Ret();

    Assert.That(IrAliasAnalysis.AliasAllocationHandles(first, copy, kind),
      Is.EqualTo(IrAliasResult.NoAlias));
  }

  [Test]
  public void GivenReleasedStringHandle_WhenQueriedWithoutProgramPoint_ThenMayAlias() {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var producer = new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]);
    var release = new IrFunction("rt_str_free", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
    var literal = new IrGlobalVariable("literal", IrType.I8) { Bytes = [65] };
    var first = b.Call(IrType.Ptr, producer, literal, IrBuilder.ConstI32(1));
    b.Call(IrType.Void, release, first);
    var second = b.Call(IrType.Ptr, producer, literal, IrBuilder.ConstI32(1));
    b.Ret();

    Assert.That(IrAliasAnalysis.AliasAllocationHandles(first, second, IrAllocationHandleKind.String),
      Is.EqualTo(IrAliasResult.MayAlias));
  }
}
