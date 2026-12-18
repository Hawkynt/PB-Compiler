using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Runtime;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// O0174 the per-target cost model (docs/optimizations/O0174). These pin the trade-offs the model exists to
/// arbitrate - the ones that contradict each other across the four decades of targets the compiler emits for -
/// so a profitability-gated pass reading the model gets the historically correct answer per tier.
/// </summary>
[TestFixture]
public sealed class TargetCostTests {

  private static TargetCost Cost(CpuTier tier, CostObjective objective = CostObjective.Balanced) => new(tier, objective);

  [Test]
  public void For_GivenCpuAndOptimizeFlags_WhenBuilt_ThenMapsToTierAndObjective() {
    Assert.Multiple(() => {
      Assert.That(TargetCost.For(86, false, false).Tier, Is.EqualTo(CpuTier.I8086));
      Assert.That(TargetCost.For(286, false, false).Tier, Is.EqualTo(CpuTier.I80286));
      Assert.That(TargetCost.For(386, false, false).Tier, Is.EqualTo(CpuTier.I80386));
      Assert.That(TargetCost.For(486, false, false).Tier, Is.EqualTo(CpuTier.I80486));
      Assert.That(TargetCost.For(586, false, false).Tier, Is.EqualTo(CpuTier.Pentium));
      Assert.That(TargetCost.For(686, false, false).Tier, Is.EqualTo(CpuTier.P6));
      Assert.That(TargetCost.For(86, true, false).Objective, Is.EqualTo(CostObjective.Speed));
      Assert.That(TargetCost.For(86, false, true).Objective, Is.EqualTo(CostObjective.Size));
      Assert.That(TargetCost.For(86, false, false).Objective, Is.EqualTo(CostObjective.Balanced));
    });
  }

  [TestCase(0, 64, false, 0)]
  [TestCase(7, 64, false, 0)]
  [TestCase(8, 8, false, 8)]
  [TestCase(8, 64, false, 16)]
  [TestCase(20, 64, false, 32)]
  [TestCase(24, 64, false, 16)]
  [TestCase(64, 32, false, 32)]
  [TestCase(64, 64, false, 64)]
  [TestCase(31, 64, true, 0)]
  [TestCase(32, 64, true, 32)]
  [TestCase(63, 64, true, 16)]
  [TestCase(64, 64, true, 64)]
  [TestCase(64, 0, false, 0)]
  [TestCase(int.MaxValue, 64, false, 64)]
  public void ChoosePackedIntegerWidth_GivenTripCountAndLegalWidth_ThenMinimizesCost(
      int trips, int maximumBytes, bool checkedLoop, int expected) {
    Assert.That(Cost(CpuTier.P6, CostObjective.Speed).ChoosePackedIntegerWidth(trips, maximumBytes, checkedLoop),
      Is.EqualTo(expected));
  }

  [TestCase(CostObjective.Balanced)]
  [TestCase(CostObjective.Size)]
  public void ChoosePackedIntegerWidth_GivenNonSpeedObjective_ThenKeepsScalar(CostObjective objective) {
    Assert.That(Cost(CpuTier.P6, objective).ChoosePackedIntegerWidth(128, 64, checkedLoop: false), Is.Zero);
  }

  [TestCase(CpuTier.I8086, 16, 3, 4)]
  [TestCase(CpuTier.I80286, 16, 4, 6)]
  [TestCase(CpuTier.I80386, 32, 4, 8)]
  [TestCase(CpuTier.I80486, 32, 6, 12)]
  [TestCase(CpuTier.Pentium, 32, 8, 16)]
  [TestCase(CpuTier.P6, 32, 8, 16)]
  public void MemoryRoutineBudget_GivenCpuTier_ThenWidthAndStoreLimitsAreTargetSpecific(
      CpuTier tier, int scalarBits, int memcpyStores, int memsetStores) {
    var cost = Cost(tier, CostObjective.Speed);

    Assert.Multiple(() => {
      Assert.That(cost.MemoryScalarBits, Is.EqualTo(scalarBits));
      Assert.That(cost.MaxStoresPerMemcpy, Is.EqualTo(memcpyStores));
      Assert.That(cost.MaxStoresPerMemset, Is.EqualTo(memsetStores));
    });
  }

  [Test]
  public void MemoryRoutineBudget_GivenSizeObjective_ThenLaterTargetsAreClamped() {
    var p6Speed = Cost(CpuTier.P6, CostObjective.Speed);
    var p6Size = Cost(CpuTier.P6, CostObjective.Size);

    Assert.Multiple(() => {
      Assert.That(p6Speed.MaxStoresPerMemcpy, Is.EqualTo(8));
      Assert.That(p6Size.MaxStoresPerMemcpy, Is.EqualTo(4));
      Assert.That(p6Speed.MaxStoresPerMemset, Is.EqualTo(16));
      Assert.That(p6Size.MaxStoresPerMemset, Is.EqualTo(8));
      Assert.That(p6Size.MemoryScalarBits, Is.EqualTo(32),
        "SIZE changes the profitability budget, not which scalar instructions the CPU can execute");
    });
  }

  [Test]
  public void DataPerfectHash_GivenExpensiveShift_ThenProfitabilityDependsOnTarget() {
    Assert.Multiple(() => {
      Assert.That(Cost(CpuTier.I8086, CostObjective.Speed).PreferDataPerfectHash(8, 8, 4), Is.True);
      Assert.That(Cost(CpuTier.I8086, CostObjective.Speed).PreferDataPerfectHash(8, 8, 13), Is.False);
      Assert.That(Cost(CpuTier.I80386, CostObjective.Speed).PreferDataPerfectHash(8, 8, 13), Is.True);
      Assert.That(Cost(CpuTier.I80386, CostObjective.Size).PreferDataPerfectHash(8, 8, 4), Is.False);
      Assert.That(Cost(CpuTier.I80386, CostObjective.Speed).PreferDataPerfectHash(8, 32, 4), Is.False);
      Assert.That(Cost(CpuTier.I80386, CostObjective.Speed).PreferDataPerfectHash(8, 8, 0), Is.False);
    });
  }

  [Test]
  public void PreferBranchless_GivenNoPredictorTiers_WhenAsked_ThenKeepsTheBranch() {
    // 8086/286/386 have no dynamic predictor: a not-taken branch is nearly free, so branchless mask
    // arithmetic is pure overhead regardless of arm size.
    foreach (var tier in new[] { CpuTier.I8086, CpuTier.I80286, CpuTier.I80386 })
      Assert.That(Cost(tier, CostObjective.Speed).PreferBranchless(armInstrBytes: 2, sideEffectFree: true),
        Is.False, $"{tier} should keep the branch");
  }

  [Test]
  public void PreferBranchless_GivenPipelinedTierAndTinyArms_WhenAsked_ThenGoesBranchless() {
    // A real predictor to defeat and arms small enough that executing both is cheaper than a flush.
    Assert.That(Cost(CpuTier.Pentium, CostObjective.Speed).PreferBranchless(armInstrBytes: 3, sideEffectFree: true), Is.True);
    Assert.That(Cost(CpuTier.P6, CostObjective.Speed).PreferBranchless(armInstrBytes: 6, sideEffectFree: true), Is.True);
  }

  [Test]
  public void PreferBranchless_GivenLargeArmsOrSideEffectsOrSizeObjective_WhenAsked_ThenKeepsTheBranch() {
    var p6 = Cost(CpuTier.P6, CostObjective.Speed);
    Assert.Multiple(() => {
      Assert.That(p6.PreferBranchless(armInstrBytes: 40, sideEffectFree: true), Is.False, "arms too large");
      Assert.That(p6.PreferBranchless(armInstrBytes: 2, sideEffectFree: false), Is.False, "arm has a side effect - both would run");
      Assert.That(Cost(CpuTier.P6, CostObjective.Size).PreferBranchless(armInstrBytes: 2, sideEffectFree: true),
        Is.False, "size objective never prefers the wider mask form");
    });
  }

  [Test]
  public void SubRegisterPacking_GivenTier_WhenAsked_ThenWinsBelowP6AndStallsOnIt() {
    // The headline contradiction from the doc: 8-bit sub-register packing is a win on an 8086 and a stall on a P6.
    Assert.That(Cost(CpuTier.I8086).SubRegisterPackingProfitable, Is.True);
    Assert.That(Cost(CpuTier.I80486).SubRegisterPackingProfitable, Is.True);
    Assert.That(Cost(CpuTier.P6).SubRegisterPackingProfitable, Is.False);
  }

  [TestCase("8086", false)]
  [TestCase("80586", false)]
  [TestCase("686", false)]
  [TestCase("SSE2", false)]
  [TestCase("SSSE3", true)]
  [TestCase("SSE42", true)]
  [TestCase("AVX", true)]
  public void MacroFusion_GivenTargetFeatures_WhenAsked_ThenMattersOnlyForCoreEraProxy(string cpu, bool expected) {
    Assert.That(TargetCost.For(RuntimeTarget.For(cpu), true, false).MacroFusionMatters, Is.EqualTo(expected));
    Assert.That(Cost(CpuTier.P6).MacroFusionMatters, Is.False);
  }

  [Test]
  public void Mul16_GivenTier_WhenAsked_ThenFallsSteeplyFrom8086ToP6() {
    // The multiply-to-shift/add rewrite (O0078) is a huge win on an 8086 and a wash on a P6 - the model must
    // rank the tiers monotonically so the decomposition pass can price it.
    Assert.That(Cost(CpuTier.I8086).Mul16Cycles, Is.GreaterThan(Cost(CpuTier.I80386).Mul16Cycles));
    Assert.That(Cost(CpuTier.I80386).Mul16Cycles, Is.GreaterThanOrEqualTo(Cost(CpuTier.P6).Mul16Cycles));
    // On an 8086 a MUL dwarfs a shift/add pair; on a P6 they are within a small factor.
    Assert.That(Cost(CpuTier.I8086).Mul16Cycles, Is.GreaterThan(Cost(CpuTier.I8086).ShiftAddCycles * 10));
    Assert.That(Cost(CpuTier.P6).Mul16Cycles, Is.LessThan(Cost(CpuTier.P6).ShiftAddCycles * 10));
  }

  [Test]
  public void ReciprocalReuse_GivenX87Generation_WhenPriced_ThenBreakEvenMovesWithTheFpu() {
    Assert.Multiple(() => {
      Assert.That(Cost(CpuTier.I8086, CostObjective.Speed).X87DivideCycles,
        Is.GreaterThan(Cost(CpuTier.I8086, CostObjective.Speed).X87MultiplyCycles));
      Assert.That(Cost(CpuTier.I8086, CostObjective.Speed).PreferReciprocalReuse(IrType.F80, 2), Is.False,
        "one 8087 FDIV plus two FMULs is slower than two FDIVs");
      Assert.That(Cost(CpuTier.I8086, CostObjective.Speed).PreferReciprocalReuse(IrType.F80, 4), Is.True);
      Assert.That(Cost(CpuTier.I80386, CostObjective.Speed).PreferReciprocalReuse(IrType.F64, 2), Is.False);
      Assert.That(Cost(CpuTier.I80386, CostObjective.Speed).PreferReciprocalReuse(IrType.F64, 3), Is.True);
      Assert.That(Cost(CpuTier.I80486, CostObjective.Speed).PreferReciprocalReuse(IrType.F32, 2), Is.True);
      Assert.That(Cost(CpuTier.Pentium, CostObjective.Speed).PreferReciprocalReuse(IrType.F80, 2), Is.True);
      Assert.That(Cost(CpuTier.Pentium, CostObjective.Size).PreferReciprocalReuse(IrType.F80, 8), Is.False,
        "a size objective must not introduce the reciprocal plus multiply form");
    });
  }

  [Test]
  public void PreferShiftAddMultiply_GivenSetBitsAndTier_WhenAsked_ThenDecomposesWhereTheMultiplyIsSlow() {
    // A four-set-bit chain (~8 instructions) only beats IMUL where the multiply is genuinely expensive:
    // the 8086's microcoded MUL. From the 386 up the compact IMUL is a handful of cycles and wins.
    Assert.That(Cost(CpuTier.I8086).PreferShiftAddMultiply(4), Is.True, "8086 MUL is ~124 cycles");
    Assert.That(Cost(CpuTier.I80386).PreferShiftAddMultiply(4), Is.False);
    Assert.That(Cost(CpuTier.Pentium).PreferShiftAddMultiply(4), Is.False);
    // A single shift (power of two) wins everywhere.
    Assert.That(Cost(CpuTier.Pentium).PreferShiftAddMultiply(1), Is.True);
  }

  [Test]
  public void PreferLoopInstruction_GivenTierAndObjective_WhenAsked_ThenAvoidsMicrocodedLoopOn486PlusUnlessSize() {
    Assert.That(Cost(CpuTier.I80386, CostObjective.Speed).PreferLoopInstruction, Is.True, "LOOP is still fast <=386");
    Assert.That(Cost(CpuTier.I80486, CostObjective.Speed).PreferLoopInstruction, Is.False, "microcoded from the 486");
    Assert.That(Cost(CpuTier.Pentium, CostObjective.Size).PreferLoopInstruction, Is.True, "a size objective still takes the one-byte form");
  }

  [Test]
  public void UnrollFactor_GivenTierTripAndBody_WhenAsked_ThenScalesWithTierAndRespectsSizeAndShortTrips() {
    Assert.Multiple(() => {
      Assert.That(Cost(CpuTier.I8086, CostObjective.Speed).UnrollFactor(tripCount: 0, bodyInstrBytes: 8), Is.EqualTo(2),
        "fetch-bound: modest unrolling");
      Assert.That(Cost(CpuTier.P6, CostObjective.Speed).UnrollFactor(tripCount: 0, bodyInstrBytes: 8), Is.EqualTo(8),
        "superscalar: wide unrolling to expose parallelism");
      Assert.That(Cost(CpuTier.P6, CostObjective.Size).UnrollFactor(tripCount: 0, bodyInstrBytes: 8), Is.EqualTo(1),
        "a size objective never unrolls");
      Assert.That(Cost(CpuTier.P6, CostObjective.Speed).UnrollFactor(tripCount: 3, bodyInstrBytes: 8), Is.EqualTo(1),
        "too few iterations to amortise a tail");
      Assert.That(Cost(CpuTier.P6, CostObjective.Speed).UnrollFactor(tripCount: 0, bodyInstrBytes: 200), Is.EqualTo(1),
        "a fat body must not blow the instruction-fetch window");
      Assert.That(Cost(CpuTier.P6, CostObjective.Speed).UnrollFactor(tripCount: 6, bodyInstrBytes: 8), Is.EqualTo(6),
        "prefer a factor that divides the trip count so no remainder tail is needed");
    });
  }


  [TestCase(CpuTier.I8086, 2)]
  [TestCase(CpuTier.I80386, 4)]
  [TestCase(CpuTier.I80486, 4)]
  [TestCase(CpuTier.Pentium, 8)]
  [TestCase(CpuTier.P6, 8)]
  public void PartialUnrollFactor_GivenTinyRuntimeLoop_ThenUsesTargetTier(CpuTier tier, int expected) {
    Assert.That(Cost(tier, CostObjective.Speed).PartialUnrollFactor(0, 8, 3, 1), Is.EqualTo(expected));
  }

  [Test]
  public void PartialUnrollFactor_GivenCostsAndTripCounts_ThenClampsOrDeclines() {
    var cost = Cost(CpuTier.P6, CostObjective.Speed);
    Assert.Multiple(() => {
      Assert.That(cost.PartialUnrollFactor(0, 32, 3, 1), Is.EqualTo(4));
      Assert.That(cost.PartialUnrollFactor(0, 129, 3, 1), Is.EqualTo(1));
      Assert.That(cost.PartialUnrollFactor(0, 8, 20, 1), Is.EqualTo(2));
      Assert.That(cost.PartialUnrollFactor(0, 8, 3, 40), Is.EqualTo(2));
      Assert.That(cost.PartialUnrollFactor(0, 8, 3, int.MaxValue), Is.EqualTo(1));
      Assert.That(cost.PartialUnrollFactor(3, 8, 3, 1), Is.EqualTo(1));
      Assert.That(cost.PartialUnrollFactor(12, 8, 3, 1), Is.EqualTo(4));
      Assert.That(cost.PartialUnrollFactor(17, 8, 3, 1), Is.EqualTo(8));
      Assert.That(Cost(CpuTier.P6, CostObjective.Size).PartialUnrollFactor(0, 8, 3, 1), Is.EqualTo(1));
      Assert.That(Cost(CpuTier.P6).PartialUnrollFactor(0, 8, 3, 1), Is.EqualTo(1));
    });
  }

  [Test]
  public void MaxFullUnrollTrips_GivenTier_WhenAsked_ThenWidensOn486Plus() {
    Assert.That(Cost(CpuTier.I8086).MaxFullUnrollTrips, Is.EqualTo(4), "fetch-bound: conservative");
    Assert.That(Cost(CpuTier.I80386).MaxFullUnrollTrips, Is.EqualTo(4));
    Assert.That(Cost(CpuTier.I80486).MaxFullUnrollTrips, Is.EqualTo(8), "an instruction cache tolerates a wider unroll");
    Assert.That(Cost(CpuTier.Pentium).MaxFullUnrollTrips, Is.EqualTo(8));
  }


  [Test]
  public void IndirectCallPromotion_GivenHistoricalProfileBoundary_ThenTargetCostOwnsTheThirtyPercentPolicy() {
    foreach (var tier in Enum.GetValues<CpuTier>())
      Assert.Multiple(() => {
        Assert.That(Cost(tier, CostObjective.Balanced).PreferIndirectCallPromotion(29, 100), Is.False);
        Assert.That(Cost(tier, CostObjective.Balanced).PreferIndirectCallPromotion(30, 100), Is.True);
      });
  }

  [Test]
  public void AlignHotLoops_GivenTierAndObjective_WhenAsked_ThenOnlySpeedOn486Plus() {
    Assert.That(Cost(CpuTier.I80386, CostObjective.Speed).AlignHotLoops, Is.False);
    Assert.That(Cost(CpuTier.I80486, CostObjective.Speed).AlignHotLoops, Is.True);
    Assert.That(Cost(CpuTier.Pentium, CostObjective.Speed).AlignHotLoops, Is.True);
    Assert.That(Cost(CpuTier.I80486, CostObjective.Size).AlignHotLoops, Is.False);
    Assert.That(Cost(CpuTier.I80486, CostObjective.Balanced).AlignHotLoops, Is.False);
  }

  [TestCase(CpuTier.I8086, CostObjective.Size, 5, true)]
  [TestCase(CpuTier.I8086, CostObjective.Size, 16, true)]
  [TestCase(CpuTier.I8086, CostObjective.Speed, 9, false)]
  [TestCase(CpuTier.I80286, CostObjective.Speed, 9, true)]
  [TestCase(CpuTier.I80286, CostObjective.Size, 17, false)]
  [TestCase(CpuTier.I80386, CostObjective.Size, 17, true)]
  [TestCase(CpuTier.I80386, CostObjective.Size, 32, true)]
  [TestCase(CpuTier.I80386, CostObjective.Size, 33, false)]
  [TestCase(CpuTier.I80386, CostObjective.Balanced, 9, false)]
  public void PreferBitTestDispatch_GivenCompetingShapes_ThenHonorsObjectiveAndCpu(
      CpuTier tier, CostObjective objective, int span, bool expected)
    => Assert.That(Cost(tier, objective).PreferBitTestDispatch(span), Is.EqualTo(expected));
  [Test]
  public void LoopTileSize_GivenCacheBudgetAndElementWidths_ThenFitsTheTarget() {
    Assert.Multiple(() => {
      Assert.That(Cost(CpuTier.I80386, CostObjective.Speed).LoopTileSize(4), Is.Zero);
      Assert.That(Cost(CpuTier.I80486, CostObjective.Speed).LoopTileSize(4), Is.EqualTo(16));
      Assert.That(Cost(CpuTier.I80486, CostObjective.Speed).LoopTileSize(2), Is.EqualTo(32));
      Assert.That(Cost(CpuTier.P6, CostObjective.Speed).LoopTileSize(4), Is.EqualTo(32));
      Assert.That(Cost(CpuTier.P6, CostObjective.Size).LoopTileSize(4), Is.Zero);
      Assert.That(Cost(CpuTier.P6, CostObjective.Speed).LoopTileSize(0), Is.Zero);
      Assert.That(Cost(CpuTier.P6, CostObjective.Speed).LoopTileSize(int.MaxValue), Is.Zero);
    });
  }
}
