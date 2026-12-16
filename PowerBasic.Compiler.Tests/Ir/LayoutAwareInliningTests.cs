using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LayoutAwareInliningTests {

  [Test]
  public void Run_GivenEqualWeights_ThenPageCrossingCanKeepTheCallOutOfLine() {
    var layout = new IrInlineLayout(4, 16, 64);
    var (compactModule, compactCall) = BuildSingleCall(0);
    var (crowdedModule, crowdedCall) = BuildSingleCall(12);

    Assert.That(Inliner.Run(compactModule, callEdgeCount: _ => 48UL, layout: layout), Is.EqualTo(1));
    Assert.That(compactCall.Parent, Is.Null);
    Assert.That(Inliner.Run(crowdedModule, callEdgeCount: _ => 48UL, layout: layout), Is.Zero);
    Assert.That(crowdedCall.Parent, Is.Not.Null);
    Assert.That(IrVerifier.Verify(compactModule), Is.Empty);
    Assert.That(IrVerifier.Verify(crowdedModule), Is.Empty);
  }

  [Test]
  public void Run_GivenDifferentPlacementOffsets_ThenOnlyLineCrossingSpendsExtraBudget() {
    var aligned = BuildCallee(out var alignedCallee, bodyInstructions: 4);
    var alignedCall = AddCaller(aligned, alignedCallee, "main", 0);
    var unaligned = BuildCallee(out var unalignedCallee, bodyInstructions: 4);
    var unalignedCall = AddCaller(unaligned, unalignedCallee, "main", 0);

    Assert.That(Inliner.Run(aligned, callEdgeCount: _ => 14UL, layout: new(4, 16, 4096)), Is.EqualTo(1));
    Assert.That(alignedCall.Parent, Is.Null);
    Assert.That(Inliner.Run(unaligned, callEdgeCount: _ => 14UL,
      layout: new(4, 16, 4096, _ => 8UL)), Is.Zero);
    Assert.That(unalignedCall.Parent, Is.Not.Null);
    Assert.That(IrVerifier.Verify(aligned), Is.Empty);
    Assert.That(IrVerifier.Verify(unaligned), Is.Empty);
  }

  [Test]
  public void Run_GivenHotEdge_ThenItCanAffordTheSamePageCrossing() {
    var (module, call) = BuildSingleCall(12);

    Assert.That(Inliner.Run(module, callEdgeCount: _ => 100UL, layout: new(4, 16, 64)), Is.EqualTo(1));
    Assert.That(call.Parent, Is.Null);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenRepeatedCalleeAcrossCallers_ThenAcceptedGrowthConsumesLayoutBudget() {
    var module = BuildCallee(out var callee);
    var first = AddCaller(module, callee, "first", 0);
    var second = AddCaller(module, callee, "second", 0);

    Assert.That(Inliner.Run(module, callEdgeCount: _ => 48UL, layout: new(4, 16, 64)), Is.EqualTo(1));
    Assert.That(first.Parent, Is.Null);
    Assert.That(second.Parent, Is.Not.Null);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenRepeatedSweeps_ThenTheSameGrowthLedgerDoesNotForgetAcceptedCopies() {
    var module = BuildCallee(out var callee);
    var first = AddCaller(module, callee, "first", 0);
    var second = AddCaller(module, callee, "second", 0);
    var ledger = new IrInlineGrowthLedger();
    var layout = new IrInlineLayout(4, 16, 64);

    Assert.That(Inliner.Run(module, callEdgeCount: _ => 48UL, layout: layout, growthLedger: ledger), Is.EqualTo(1));
    Assert.That(Inliner.Run(module, callEdgeCount: _ => 48UL, layout: layout, growthLedger: ledger), Is.Zero);
    Assert.That(first.Parent, Is.Null);
    Assert.That(second.Parent, Is.Not.Null);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenRejectedFirstEdge_ThenItDoesNotSpendTheLaterEdgesBudget() {
    var module = BuildCallee(out var callee);
    var first = AddCaller(module, callee, "first", 12);
    var second = AddCaller(module, callee, "second", 0);

    Assert.That(Inliner.Run(module, callEdgeCount: _ => 48UL, layout: new(4, 16, 64)), Is.EqualTo(1));
    Assert.That(first.Parent, Is.Not.Null);
    Assert.That(second.Parent, Is.Null);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenSizeObjective_ThenProfileCannotOverrideItsHardCap() {
    var (module, call) = BuildSingleCall(0);

    Assert.That(Inliner.Run(module, callEdgeCount: _ => ulong.MaxValue,
      optimizeForSize: true, layout: new(4, 64, 4096)), Is.Zero);
    Assert.That(call.Parent, Is.Not.Null);
  }

  [Test]
  public void Run_GivenZeroProfileOrNoInline_ThenLayoutCannotOverrideTheGate() {
    var (coldModule, coldCall) = BuildSingleCall(0);
    var pinnedModule = BuildCallee(out var pinned, noInline: true);
    var pinnedCall = AddCaller(pinnedModule, pinned, "main", 0);

    Assert.That(Inliner.Run(coldModule, callEdgeCount: _ => 0UL), Is.Zero);
    Assert.That(coldCall.Parent, Is.Not.Null);
    Assert.That(Inliner.Run(pinnedModule, callEdgeCount: _ => ulong.MaxValue), Is.Zero);
    Assert.That(pinnedCall.Parent, Is.Not.Null);
  }

  [Test]
  public void Run_GivenNonGrowingBody_ThenEvenTinyLayoutUnitsAddNoSurcharge() {
    var module = BuildCallee(out var callee, bodyInstructions: 1);
    var call = AddCaller(module, callee, "main", 12);

    Assert.That(Inliner.Run(module, optimizeForSize: true, layout: new(4, 1, 1)), Is.EqualTo(1));
    Assert.That(call.Parent, Is.Null);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenDefaultGeometryAndManyUnprofiledCopies_ThenGrowthEventuallyStopsInlining() {
    var module = BuildCallee(out var callee, bodyInstructions: 40);
    var calls = Enumerable.Range(0, 20).Select(i => AddCaller(module, callee, $"caller{i}", 0)).ToArray();

    var inlined = Inliner.Run(module);

    Assert.That(inlined, Is.GreaterThan(0).And.LessThan(calls.Length));
    Assert.That(calls.Count(call => call.Parent is null), Is.EqualTo(inlined));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenExtremeGeometry_ThenLargeCostsDoNotWrap() {
    var (module, call) = BuildSingleCall(0);

    Assert.That(Inliner.Run(module, optimizeForSpeed: true, callEdgeCount: _ => ulong.MaxValue,
      layout: new(int.MaxValue, 1, 1)), Is.Zero);
    Assert.That(call.Parent, Is.Not.Null);
  }

  [TestCase(0, 64, 4096)]
  [TestCase(4, 0, 4096)]
  [TestCase(4, 64, 0)]
  public void Constructor_GivenInvalidGeometry_ThenRejectIt(int instructionBytes, int lineBytes, int pageBytes)
    => Assert.Throws<ArgumentOutOfRangeException>(() => new IrInlineLayout(instructionBytes, lineBytes, pageBytes));

  private static (IrModule Module, IrCall Call) BuildSingleCall(int paddingInstructions) {
    var module = BuildCallee(out var callee);
    return (module, AddCaller(module, callee, "main", paddingInstructions));
  }

  private static IrModule BuildCallee(out IrFunction callee, bool noInline = false, int bodyInstructions = 12) {
    var module = new IrModule("T");
    var n = new IrArgument(IrType.I32, 0, "n");
    callee = new IrFunction("callee", IrType.I32, [n]) { NoInline = noInline };
    var builder = new IrBuilder(callee.CreateBlock("entry"));
    IrValue value = n;
    for (var i = 0; i < bodyInstructions; ++i)
      value = builder.Add(value, IrBuilder.ConstI32(i + 1));
    builder.Ret(value);
    module.AddFunction(callee);
    return module;
  }

  private static IrCall AddCaller(IrModule module, IrFunction callee, string name, int paddingInstructions) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var caller = new IrFunction(name, IrType.I32, [x]);
    var builder = new IrBuilder(caller.CreateBlock("entry"));
    IrValue value = x;
    for (var i = 0; i < paddingInstructions; ++i)
      value = builder.Add(value, IrBuilder.ConstI32(i + 1));
    var call = builder.Call(IrType.I32, callee, value);
    builder.Ret(call);
    module.AddFunction(caller);
    return call;
  }
}
