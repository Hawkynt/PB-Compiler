using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class ConstantMultiplyPlanTests {
  private static TargetCost Speed(CpuTier tier) => new(tier, CostObjective.Speed);

  [Test]
  public void Choose_GivenEveryWordConstant_When8086Speed_ThenChainReproducesTheModularProduct() {
    var cost = Speed(CpuTier.I8086);
    int[] operands = [0, 1, -1, 12345, -12345, 32767, -32768];
    for (var raw = 0; raw <= ushort.MaxValue; ++raw) {
      var multiplier = unchecked((short)raw);
      if (multiplier is 0 or 1 or -1)
        continue;
      var plan = ConstantMultiplyPlan.Choose(raw, 16, cost);
      if (plan is null)
        Assert.Fail($"8086 should decompose {multiplier}");
      foreach (var operand in operands) {
        var actual = 0;
        foreach (var digit in plan!.Digits)
          actual = unchecked((short)(2 * actual + digit * operand));
        if (actual != unchecked((short)(operand * multiplier)))
          Assert.Fail($"{operand} * {multiplier}: got {actual}");
      }
    }
  }

  [TestCase(8, 127L, -128L)]
  [TestCase(8, 171L, 117L)]
  [TestCase(16, 341L, 30000L)]
  [TestCase(16, -341L, -32768L)]
  [TestCase(32, 341L, 2147483647L)]
  [TestCase(32, -31L, -2147483648L)]
  public void Choose_GivenWidthAndOperand_WhenChainIsEvaluated_ThenLowBitsAgree(
      int bits, long multiplier, long operand) {
    var plan = ConstantMultiplyPlan.Choose(multiplier, bits, Speed(CpuTier.I8086));
    Assert.That(plan, Is.Not.Null);
    var mask = (1L << bits) - 1;
    var actual = 0L;
    foreach (var digit in plan!.Digits)
      actual = (2 * actual + digit * operand) & mask;
    Assert.That(actual, Is.EqualTo((operand * multiplier) & mask));
  }

  [Test]
  public void Choose_GivenDenseConstant_WhenSignedDigitsAreCheaper_ThenUsesSubtraction() {
    var plan = ConstantMultiplyPlan.Choose(31, 16, Speed(CpuTier.I8086));
    Assert.That(plan, Is.Not.Null);
    Assert.That(plan!.Digits, Is.EqualTo(new sbyte[] { 1, 0, 0, 0, 0, -1 }));
  }

  [TestCase(CpuTier.I80386, CostObjective.Speed, 23)]
  [TestCase(CpuTier.I80386, CostObjective.Speed, 341)]
  [TestCase(CpuTier.I8086, CostObjective.Size, 341)]
  [TestCase(CpuTier.I8086, CostObjective.Balanced, 341)]
  [TestCase(CpuTier.I8086, CostObjective.Speed, 0)]
  [TestCase(CpuTier.I8086, CostObjective.Speed, 1)]
  [TestCase(CpuTier.I8086, CostObjective.Speed, -1)]
  public void Choose_GivenUnprofitableOrFoldableMultiply_ThenLeavesExistingPath(
      CpuTier tier, CostObjective objective, int multiplier) {
    Assert.That(ConstantMultiplyPlan.Choose(multiplier, 16, new TargetCost(tier, objective)), Is.Null);
  }
}
