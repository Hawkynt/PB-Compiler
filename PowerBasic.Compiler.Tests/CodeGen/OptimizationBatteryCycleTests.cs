using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class OptimizationBatteryCycleTests {
  [Test]
  public void Estimate_GivenLargerShiftAddSequence_ThenItWinsOn8086ButNotP6() {
    byte[] multiply = [0xF7, 0xEB]; // IMUL BX
    byte[] shifts = [0xD1, 0xE0, 0x01, 0xD8, 0xD1, 0xE0, 0x01, 0xD8, 0xD1, 0xE0, 0x01, 0xD8];
    var early = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    var late = new TargetCost(CpuTier.P6, CostObjective.Speed);
    Assert.Multiple(() => {
      Assert.That(shifts.Length, Is.GreaterThan(multiply.Length));
      Assert.That(OptimizationBatteryCycles.Estimate(multiply, early), Is.EqualTo(early.Mul16Cycles));
      Assert.That(OptimizationBatteryCycles.Estimate(shifts, early),
        Is.EqualTo(3 * early.ShiftAddCycles));
      Assert.That(OptimizationBatteryCycles.Estimate(shifts, early),
        Is.LessThan(OptimizationBatteryCycles.Estimate(multiply, early)));
      Assert.That(OptimizationBatteryCycles.Estimate(shifts, late),
        Is.GreaterThan(OptimizationBatteryCycles.Estimate(multiply, late)));
    });
  }

  [Test]
  public void Estimate_GivenOpcodeBytesInImmediateAndDisplacement_ThenTheyAreNotInstructions() {
    var cost = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    Assert.Multiple(() => {
      Assert.That(OptimizationBatteryCycles.Estimate([0xB8, 0xF7, 0xEB], cost),
        Is.EqualTo(OptimizationBatteryCycles.Estimate([0xB8, 0, 0], cost)));
      Assert.That(OptimizationBatteryCycles.Estimate([0x8B, 0x86, 0xF7, 0xEB], cost),
        Is.EqualTo(OptimizationBatteryCycles.Estimate([0x8B, 0x86, 0, 0], cost)));
      Assert.That(OptimizationBatteryCycles.Estimate([0x03, 0x07], cost),
        Is.GreaterThan(OptimizationBatteryCycles.Estimate([0x03, 0xC7], cost)));
    });
  }

  [TestCase(new byte[] { 0xB8, 0x01 })]
  [TestCase(new byte[] { 0x90, 0x0F })]
  [TestCase(new byte[] { 0xFF, 0x27 })]
  [TestCase(new byte[] { 0xD3, 0xE0 })]
  [TestCase(new byte[] { 0xF3, 0xAB })]
  public void Estimate_GivenIncompleteOrUnsupportedCode_ThenItDeclines(byte[] code) {
    var cost = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    Assert.Throws<InvalidOperationException>(() => OptimizationBatteryCycles.Estimate(code, cost));
  }

  [TestCase(CpuTier.I8086)]
  [TestCase(CpuTier.P6)]
  public void Estimate_GivenX87IntegerMultiplyRoundTrip_ThenUsesSharedCoprocessorCosts(CpuTier tier) {
    var cost = new TargetCost(tier, CostObjective.Speed);
    // FILD word [BP+4]; FILD dword [BP-4]; FMULP ST(1); FISTP word [BP-6].
    byte[] code = [0xDF, 0x46, 4, 0xDB, 0x46, 0xFC, 0xDE, 0xC9, 0xDF, 0x5E, 0xFA];
    Assert.That(OptimizationBatteryCycles.Estimate(code, cost),
      Is.EqualTo(2 * cost.X87IntegerLoadCycles + cost.X87MultiplyCycles
        + cost.X87IntegerStoreCycles + 3 * cost.ScalarMemoryAccessCycles));
    Assert.That(OptimizationBatteryCycles.Estimate([0xDF, 0x86, 0xF7, 0xEB], cost),
      Is.EqualTo(cost.X87IntegerLoadCycles + cost.ScalarMemoryAccessCycles));
    Assert.That(OptimizationBatteryCycles.Estimate([0xDE, 0x0F], cost),
      Is.EqualTo(cost.X87MultiplyCycles + cost.ScalarMemoryAccessCycles));
  }

  [TestCase(new byte[] { 0xDF })]
  [TestCase(new byte[] { 0xDF, 0x86, 0x01 })]
  [TestCase(new byte[] { 0xDF, 0x27 })] // FBLD, not an ordinary integer load
  [TestCase(new byte[] { 0xD9, 0xFE })] // FSIN is outside the basic arithmetic subset
  public void Estimate_GivenUnsupportedOrTruncatedX87_ThenItDeclines(byte[] code) {
    var cost = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    Assert.Throws<InvalidOperationException>(() => OptimizationBatteryCycles.Estimate(code, cost));
  }

  [Test]
  public void Estimate_GivenKnownFrameZeroFill_ThenCostsScaleWithItsWordCount() {
    var cost = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    var one = OptimizationBatteryCycles.Estimate([0xB9, 1, 0, 0x31, 0xC0, 0xF3, 0xAB], cost);
    var two = OptimizationBatteryCycles.Estimate([0xB9, 2, 0, 0x31, 0xC0, 0xF3, 0xAB], cost);
    Assert.That(two - one, Is.EqualTo(cost.ScalarAluCycles + cost.ScalarMemoryAccessCycles));
  }

  [Test]
  public void Estimate_GivenTakenJump_ThenItIsNotPricedAsFallThrough() {
    var cost = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    Assert.That(OptimizationBatteryCycles.Estimate([0xEB, 0], cost),
      Is.GreaterThan(OptimizationBatteryCycles.Estimate([0x90, 0x90], cost)));
  }

  [TestCase("8086-speed", "8086", "SPEED", CpuTier.I8086)]
  [TestCase("386-speed", "80386", "SPEED", CpuTier.I80386)]
  [TestCase("pentium-speed", "80586", "SPEED", CpuTier.Pentium)]
  [TestCase("p6-speed", "686", "SPEED", CpuTier.P6)]
  [TestCase("generic-size", "8086", "SIZE", CpuTier.I8086)]
  public void Target_GivenProfile_ThenSourceAndModelAgree(string name, string cpu, string objective, CpuTier tier) {
    var target = OptimizationBatteryTarget.Parse(name);
    var source = target.ConfigureSource("$CPU 8086\r\n$OPTIMIZE OFF\r\nPRINT 1");
    Assert.Multiple(() => {
      Assert.That(source, Does.StartWith($"$CPU {cpu}\n$OPTIMIZE {objective}\n"));
      Assert.That(source, Does.Not.Contain("$OPTIMIZE OFF"));
      Assert.That(source, Does.EndWith("PRINT 1"));
      Assert.That(target.Cost.Tier, Is.EqualTo(tier));
      Assert.That(target.Cost.Objective, Is.EqualTo(objective == "SIZE" ? CostObjective.Size : CostObjective.Speed));
    });
  }

  [TestCase("unknown")]
  [TestCase("x86-64-avx")]
  public void Target_GivenUnsupportedName_ThenItCannotPass(string name)
    => Assert.Throws<InvalidOperationException>(() => OptimizationBatteryTarget.Parse(name));

  [Test]
  public void Assert_GivenCycleComparison_ThenEqualityAndSizeAreIndependent() {
    var cost = new TargetCost(CpuTier.I8086, CostObjective.Speed);
    byte[] multiply = [0xF7, 0xEB];
    byte[] chain = [0xD1, 0xE0, 0x01, 0xD8];
    Assert.Multiple(() => {
      Assert.That(OptimizationBatteryCycles.Evaluate("estimated-cycles-better-than-unoptimized", "", chain,
        multiply, cost).Ok, Is.True);
      Assert.That(OptimizationBatteryCycles.Evaluate("estimated-cycles-better-than-unoptimized", "", chain,
        chain, cost).Ok, Is.False);
      Assert.That(OptimizationBatteryCycles.Evaluate("estimated-cycles<=", cost.ShiftAddCycles.ToString(),
        chain, [], cost).Ok, Is.True);
      Assert.That(OptimizationBatteryCycles.Evaluate("estimated-cycles<=", "-1", chain, [], cost).Ok, Is.False);
      Assert.That(OptimizationBatteryCycles.Evaluate("estimated-cycles<=", "bad", chain, [], cost).Ok, Is.False);
    });
  }
}
