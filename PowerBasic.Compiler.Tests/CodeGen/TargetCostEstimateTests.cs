using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>O0174's deterministic estimate battery; no wall-clock or host CPU dependencies.</summary>
[TestFixture]
public sealed class TargetCostEstimateTests {
  [TestCase(X86Encoding.MovRegister, 2, 1, 2, 2, 2, 1, 1, 1)]
  [TestCase(X86Encoding.MovImmediate, 3, 1, 4, 2, 2, 1, 1, 1)]
  [TestCase(X86Encoding.AluRegister, 2, 1, 3, 2, 2, 1, 1, 1)]
  [TestCase(X86Encoding.AluAccumulatorImmediate, 3, 1, 4, 3, 2, 1, 1, 1)]
  [TestCase(X86Encoding.AluFullImmediate, 4, 1, 4, 3, 2, 1, 1, 1)]
  [TestCase(X86Encoding.AluShortImmediate, 3, 1, 4, 3, 2, 1, 1, 1)]
  [TestCase(X86Encoding.IncDecRegister, 1, 1, 2, 2, 2, 1, 1, 1)]
  [TestCase(X86Encoding.LoadRegister, 2, 1, 13, 5, 4, 1, 1, 3)]
  [TestCase(X86Encoding.StoreRegister, 2, 2, 14, 3, 2, 1, 1, 1)]
  [TestCase(X86Encoding.AluMemorySource, 2, 2, 14, 7, 6, 2, 2, 4)]
  [TestCase(X86Encoding.AluMemoryDestination, 2, 4, 21, 7, 7, 3, 3, 4)]
  [TestCase(X86Encoding.MultiplyRegister, 2, 3, 124, 21, 12, 15, 11, 4)]
  [TestCase(X86Encoding.DivideRegister, 2, 4, 154, 22, 27, 40, 25, 20)]
  [TestCase(X86Encoding.LoopTaken, 2, 4, 17, 8, 11, 7, 5, 8)]
  [TestCase(X86Encoding.ConditionalBranchTaken, 2, 1, 16, 7, 7, 3, 1, 1)]
  public void Encoding_GivenFormAndTier_WhenPriced_ThenReturnsDocumentedCosts(
      X86Encoding form, int bytes, int microOps, int i86, int i286, int i386, int i486, int p5, int p6) {
    int[] cycles = [i86, i286, i386, i486, p5, p6];
    foreach (var tier in Enum.GetValues<CpuTier>())
      foreach (var objective in Enum.GetValues<CostObjective>()) {
        var actual = new TargetCost(tier, objective).GetEncodingCost(form);
        Assert.That(actual, Is.EqualTo(new X86EncodingCost(bytes,
          tier == CpuTier.P6 ? microOps : null, cycles[(int)tier])), $"{tier}/{objective}");
      }
  }

  [Test]
  public void Estimates_GivenLoopAlternatives_WhenPriced_ThenSizeAndCyclesDisagreeOnP6() {
    var early = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    var late = new TargetCost(CpuTier.P6, CostObjective.Speed);
    X86Encoding[] loop = [X86Encoding.LoopTaken];
    X86Encoding[] expanded = [X86Encoding.IncDecRegister, X86Encoding.ConditionalBranchTaken];

    Assert.Multiple(() => {
      Assert.That(early.EstimateCycles(loop), Is.EqualTo(17));
      Assert.That(early.EstimateCycles(expanded), Is.EqualTo(18));
      Assert.That(late.EstimateCycles(loop), Is.EqualTo(8));
      Assert.That(late.EstimateCycles(expanded), Is.EqualTo(2));
      Assert.That(late.GetEncodingCost(loop[0]).Bytes, Is.LessThan(
        late.GetEncodingCost(expanded[0]).Bytes + late.GetEncodingCost(expanded[1]).Bytes));
      Assert.That(late.EstimateCycles([]), Is.Zero);
    });
  }

  [TestCase(CpuTier.I8086, 1, 0, 0)]
  [TestCase(CpuTier.I80286, 1, 0, 0)]
  [TestCase(CpuTier.I80386, 1, 0, 0)]
  [TestCase(CpuTier.I80486, 1, 16, 16)]
  [TestCase(CpuTier.Pentium, 2, 32, 16)]
  [TestCase(CpuTier.P6, 3, 32, 16)]
  public void FrontEnd_GivenTier_WhenQueried_ThenReportsDecoderAndCacheParameters(
      CpuTier tier, int width, int cacheLine, int fetchBlock) {
    var cost = new TargetCost(tier, CostObjective.Balanced);
    Assert.Multiple(() => {
      Assert.That(cost.DecoderWidth, Is.EqualTo(width));
      Assert.That(cost.DataCacheLineBytes, Is.EqualTo(cacheLine));
      Assert.That(cost.InstructionFetchBlockBytes, Is.EqualTo(fetchBlock == 0 ? (int?)null : fetchBlock));
      Assert.That(cost.ComplexDecoderMicroOps, Is.EqualTo(tier == CpuTier.P6 ? (int?)4 : null));
      Assert.That(cost.SimpleDecoderMaxBytes, Is.EqualTo(tier == CpuTier.P6 ? (int?)7 : null));
    });
  }

  [TestCase(CpuTier.P6, 7, 1, true)]
  [TestCase(CpuTier.P6, 8, 1, false)]
  [TestCase(CpuTier.P6, 7, 2, false)]
  [TestCase(CpuTier.Pentium, 2, 1, false)]
  public void SimpleDecoder_GivenInstructionShape_WhenPriced_ThenRespectsSlotLimits(
      CpuTier tier, int bytes, int microOps, bool expected) {
    Assert.That(new TargetCost(tier, CostObjective.Speed).CanUseSimpleDecoder(bytes, microOps),
      Is.EqualTo(expected));
  }

  [Test]
  public void Multiply_GivenFourShiftAddPairs_WhenPriced_ThenOnlyEarlyCoreWins() {
    var early = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    var late = new TargetCost(CpuTier.P6, CostObjective.Speed);
    Assert.Multiple(() => {
      Assert.That(4 * early.ShiftAddCycles, Is.LessThan(early.GetEncodingCost(X86Encoding.MultiplyRegister).Cycles));
      Assert.That(4 * late.ShiftAddCycles, Is.GreaterThan(late.GetEncodingCost(X86Encoding.MultiplyRegister).Cycles));
    });
  }

  [TestCase(CpuTier.I8086, 1, 2, 4)]
  [TestCase(CpuTier.I80286, 1, 2, 4)]
  [TestCase(CpuTier.I80386, 1, 2, 0)]
  [TestCase(CpuTier.I80386, 3, 2, 2)]
  [TestCase(CpuTier.I80486, 1, 2, 3)]
  [TestCase(CpuTier.I80486, 14, 2, 0)]
  [TestCase(CpuTier.I80486, 15, 2, 6)]
  [TestCase(CpuTier.Pentium, 30, 2, 0)]
  [TestCase(CpuTier.Pentium, 31, 2, 6)]
  [TestCase(CpuTier.P6, 1, 2, 0)]
  [TestCase(CpuTier.P6, 3, 2, 3)]
  [TestCase(CpuTier.P6, 28, 4, 0)]
  [TestCase(CpuTier.P6, 29, 4, 9)]
  [TestCase(CpuTier.P6, long.MaxValue, 1, 0)]
  [TestCase(CpuTier.P6, long.MaxValue, 2, 9)]
  public void Memory_GivenScalarAddress_WhenPriced_ThenOnlyApplicablePenaltyIsCharged(
      CpuTier tier, long address, int width, int expected) {
    Assert.That(new TargetCost(tier, CostObjective.Speed).MemoryAccessPenaltyCycles(address, width),
      Is.EqualTo(expected));
  }

  [Test]
  public void Queries_GivenInvalidFormOrMemoryShape_WhenPriced_ThenRejectsIt() {
    var cost = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    Assert.Multiple(() => {
      Assert.Throws<ArgumentOutOfRangeException>(() => cost.GetEncodingCost((X86Encoding)int.MaxValue));
      Assert.Throws<ArgumentOutOfRangeException>(() => cost.CanUseSimpleDecoder(0, 1));
      Assert.Throws<ArgumentOutOfRangeException>(() => cost.CanUseSimpleDecoder(16, 1));
      Assert.Throws<ArgumentOutOfRangeException>(() => cost.CanUseSimpleDecoder(2, 0));
      Assert.Throws<ArgumentOutOfRangeException>(() => cost.MemoryAccessPenaltyCycles(-1, 1));
      Assert.Throws<ArgumentOutOfRangeException>(() => cost.MemoryAccessPenaltyCycles(0, 0));
      Assert.Throws<ArgumentOutOfRangeException>(() => cost.MemoryAccessPenaltyCycles(0, 3));
      Assert.Throws<ArgumentOutOfRangeException>(() => cost.MemoryAccessPenaltyCycles(0, 4));
    });
  }
}
