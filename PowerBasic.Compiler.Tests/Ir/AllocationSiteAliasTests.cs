using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class AllocationSiteAliasTests {

  private static IrCall Allocate(IrBuilder builder, int bytes = 16)
    => builder.Call(IrType.FarPtr, new IrFunction("rt_arr_alloc", IrType.FarPtr,
      [new IrArgument(IrType.I32, 0, "bytes")]), IrBuilder.ConstI32(bytes));

  private static IrCall String(IrBuilder builder)
    => builder.Call(IrType.Ptr, new IrFunction("rt_str_chr", IrType.Ptr,
      [new IrArgument(IrType.I32, 0, "character")]), IrBuilder.ConstI32(65));

  private static IrAllocationSiteAnalysis Analyze(IrFunction function)
    => new IrAnalysisManager(function).Get(IrAnalyses.AllocationSites);

  [Test]
  public void IndependentAllocations_OnlyProvenInBoundsAccessesAreDisjoint() {
    var function = new IrFunction("f", IrType.Void);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var first = Allocate(builder);
    var second = Allocate(builder);
    var empty = Allocate(builder, 0);
    var last = builder.Gep(first, IrBuilder.ConstI32(14));
    var overrun = builder.Gep(first, IrBuilder.ConstI32(15));
    var negative = builder.Gep(first, IrBuilder.ConstI32(-1));
    builder.Ret();

    var sites = Analyze(function);
    Assert.Multiple(() => {
      Assert.That(sites.AreDistinctObjects(first, second), Is.True);
      Assert.That(IrAliasAnalysis.Alias(last, IrType.I16, second, IrType.I16, allocations: sites),
        Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(overrun, IrType.I16, second, IrType.I16, allocations: sites),
        Is.EqualTo(IrAliasResult.MayAlias));
      Assert.That(IrAliasAnalysis.Alias(negative, IrType.I16, second, IrType.I16, allocations: sites),
        Is.EqualTo(IrAliasResult.MayAlias));
      Assert.That(sites.AreDistinctObjects(empty, second), Is.False);
      Assert.That(sites.AreDistinctObjects(first, first), Is.False);
    });
  }

  [Test]
  public void DescriptorCopiesAndSwap_FollowReachingHandleRatherThanSlot() {
    var function = new IrFunction("f", IrType.Void);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var a = builder.Alloca(IrType.FarPtr);
    var b = builder.Alloca(IrType.FarPtr);
    var copy = builder.Alloca(IrType.FarPtr);
    var first = Allocate(builder);
    var second = Allocate(builder);
    builder.Store(first, a);
    builder.Store(second, b);
    var oldA = builder.Load(IrType.FarPtr, a);
    var oldB = builder.Load(IrType.FarPtr, b);
    builder.Store(oldA, copy);
    builder.Store(oldB, a);
    builder.Store(oldA, b);
    var newA = builder.Load(IrType.FarPtr, a);
    var newB = builder.Load(IrType.FarPtr, b);
    var copied = builder.Load(IrType.FarPtr, copy);
    builder.Ret();

    var sites = Analyze(function);
    Assert.Multiple(() => {
      Assert.That(sites.AreDistinctObjects(newA, copied), Is.True);
      Assert.That(sites.AreDistinctObjects(newA, second), Is.False);
      Assert.That(sites.AreDistinctObjects(newB, first), Is.False);
      Assert.That(sites.AreDistinctObjects(newB, copied), Is.False);
      Assert.That(IrAliasAnalysis.Alias(newA, IrType.I16, newB, IrType.I16, allocations: sites),
        Is.EqualTo(IrAliasResult.NoAlias));
    });
  }

  [Test]
  public void Preserve_TracksNewSiteButDoesNotTrustReleasedOldSite() {
    var function = new IrFunction("f", IrType.Void);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var first = Allocate(builder);
    var second = Allocate(builder);
    var resized = builder.Call(IrType.FarPtr, new IrFunction("rt_arr_realloc", IrType.FarPtr,
      [new IrArgument(IrType.FarPtr, 0, "old"), new IrArgument(IrType.I32, 1, "oldBytes"),
        new IrArgument(IrType.I32, 2, "newBytes")]), first, IrBuilder.ConstI32(16), IrBuilder.ConstI32(32));
    builder.Ret();

    var sites = Analyze(function);
    Assert.Multiple(() => {
      Assert.That(sites.AreDistinctObjects(first, second), Is.False);
      Assert.That(sites.AreDistinctObjects(resized, second), Is.True);
    });
  }

  [Test]
  public void StringHandles_ProveObjectIdentityButNotRawMemoryAlias() {
    var function = new IrFunction("f", IrType.Void);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var first = String(builder);
    var second = String(builder);
    var cell = builder.Alloca(IrType.Ptr);
    builder.Store(first, cell);
    var copied = builder.Load(IrType.Ptr, cell);
    builder.Ret();

    var sites = Analyze(function);
    Assert.Multiple(() => {
      Assert.That(sites.AreDistinctObjects(copied, second), Is.True);
      Assert.That(sites.AreDistinctObjects(copied, first), Is.False);
      Assert.That(sites.AreDistinctObjects(new IrNullPtr(), first), Is.False);
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I8, second, IrType.I8, allocations: sites),
        Is.EqualTo(IrAliasResult.MayAlias));
    });
  }

  [Test]
  public void ConflictingPhiAndByRef_StayUnknown() {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var byRef = new IrArgument(IrType.FarPtr, 1, "byref");
    var function = new IrFunction("f", IrType.Void, [condition, byRef]);
    var entry = new IrBuilder(function.CreateBlock("entry"));
    var left = function.CreateBlock("left");
    var right = function.CreateBlock("right");
    var join = function.CreateBlock("join");
    var first = Allocate(entry);
    var second = Allocate(entry);
    var third = Allocate(entry);
    entry.CondBr(condition, left, right);
    new IrBuilder(left).Br(join);
    new IrBuilder(right).Br(join);
    var builder = new IrBuilder(join);
    var agreed = builder.Phi(IrType.FarPtr);
    agreed.AddIncoming(first, left);
    agreed.AddIncoming(first, right);
    var conflict = builder.Phi(IrType.FarPtr);
    conflict.AddIncoming(first, left);
    conflict.AddIncoming(second, right);
    builder.Ret();

    var sites = Analyze(function);
    Assert.Multiple(() => {
      Assert.That(sites.AreDistinctObjects(agreed, third), Is.True);
      Assert.That(sites.AreDistinctObjects(conflict, third), Is.False);
      Assert.That(sites.AreDistinctObjects(byRef, third), Is.False);
    });
  }

  [Test]
  public void OpaqueByRefCall_InvalidatesAllocationProof() {
    var function = new IrFunction("f", IrType.Void);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var cell = builder.Alloca(IrType.FarPtr);
    var first = Allocate(builder);
    var second = Allocate(builder);
    builder.Store(first, cell);
    builder.Call(IrType.Void, new IrFunction("external", IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "descriptor")]), cell);
    var loaded = builder.Load(IrType.FarPtr, cell);
    builder.Ret();

    var sites = Analyze(function);
    Assert.Multiple(() => {
      Assert.That(sites.AreDistinctObjects(loaded, second), Is.False);
      Assert.That(sites.AreDistinctObjects(first, second), Is.False);
    });
  }
}
