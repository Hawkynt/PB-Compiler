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
    var address = b.Gep(first, index, IrType.I16);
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
}
