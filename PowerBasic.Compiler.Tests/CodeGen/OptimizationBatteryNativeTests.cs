using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class OptimizationBatteryNativeTests {
  [TestCase("x86-64-sse2", 128)]
  [TestCase("x86-64-avx2", 256)]
  [TestCase("x86-64-avx512", 512)]
  public void Target_GivenNativeProfile_ThenItUsesX64AndItsVectorBudget(string name, int bits) {
    var profile = OptimizationBatteryTarget.Parse(name);
    Assert.Multiple(() => {
      Assert.That(profile.IsNative, Is.True);
      Assert.That(profile.VectorBits, Is.EqualTo(bits));
      Assert.That(profile.Cost.Tier, Is.EqualTo(CpuTier.P6));
    });
  }

  [TestCase(new byte[] { 0x66, 0x0F, 0xFE, 0xC1 }, 128, "paddd")]
  [TestCase(new byte[] { 0xC5, 0xFD, 0xFE, 0xC1 }, 256, "vpaddd")]
  [TestCase(new byte[] { 0x62, 0xF1, 0x7D, 0x48, 0xFE, 0xC1 }, 512, "vpaddd")]
  public void Decode_GivenPackedAdd_ThenWidthAndLaneCountAreObserved(byte[] code, int bits, string name) {
    var profile = OptimizationBatteryTarget.Parse("x86-64-avx512");
    var result = OptimizationBatteryNativeMetrics.Measure(code, profile);
    Assert.Multiple(() => {
      Assert.That(result.VectorBits, Is.EqualTo(bits));
      Assert.That(result.Lanes, Is.EqualTo(bits / 32));
      Assert.That(result.Mnemonics, Does.Contain(name));
      Assert.That(result.Loads, Is.Zero);
    });
  }

  [Test]
  public void Measure_GivenFoldedVectorLoad_ThenItCountsAndNormalizesMemoryTraffic() {
    var profile = OptimizationBatteryTarget.Parse("x86-64-avx2");
    byte[] code = [0xC5, 0xFE, 0x6F, 0x03, 0xC5, 0xFD, 0xFE, 0x06, 0xC5, 0xFE, 0x7F, 0x07];
    var result = OptimizationBatteryNativeMetrics.Measure(code, profile);
    Assert.Multiple(() => {
      Assert.That(result.Loads, Is.EqualTo(2));
      Assert.That(result.LoadsPerElement, Is.EqualTo(0.25));
      Assert.That(result.CyclesPerElement, Is.LessThan(
        OptimizationBatteryNativeMetrics.Measure([0x8B, 0x03, 0x03, 0x06, 0x89, 0x07], profile).CyclesPerElement));
    });
  }

  [Test]
  public void Assert_GivenPackedLoopAndScalarBaseline_ThenTheAssertionsObserveActualMetrics() {
    var profile = OptimizationBatteryTarget.Parse("x86-64-avx2");
    var packed = OptimizationBatteryNativeMetrics.Measure(
      [0xC5, 0xFE, 0x6F, 0x03, 0xC5, 0xFD, 0xFE, 0x06, 0xC5, 0xFE, 0x7F, 0x07], profile);
    var scalar = OptimizationBatteryNativeMetrics.Measure([0x8B, 0x03, 0x03, 0x06, 0x89, 0x07], profile);
    Assert.Multiple(() => {
      Assert.That(OptimizationBatteryNativeMetrics.EvaluateLoop("vectorized-loop", "", profile, packed).Ok, Is.True);
      Assert.That(OptimizationBatteryNativeMetrics.EvaluateLoop("no-scalar-main-loop", "", profile, packed).Ok, Is.True);
      Assert.That(OptimizationBatteryNativeMetrics.EvaluateLoop("require", "vector-width 256", profile, packed).Ok, Is.True);
      Assert.That(OptimizationBatteryNativeMetrics.EvaluateLoop("require", "vector-width 128", profile, packed).Ok, Is.False);
      Assert.That(OptimizationBatteryNativeMetrics.EvaluateLoop("max-loads-per-iteration", "0.25", profile, packed).Ok, Is.True);
      Assert.That(OptimizationBatteryNativeMetrics.EvaluateLoop("max-loads-per-iteration", "0.24", profile, packed).Ok, Is.False);
      Assert.That(OptimizationBatteryNativeMetrics.EvaluateLoop("max-loads-per-iteration", "NaN", profile, packed).Ok, Is.False);
      Assert.That(OptimizationBatteryNativeMetrics.EvaluateLoop("estimated-throughput-better-than-unoptimized", "",
        profile, packed, scalar).Ok, Is.True);
      Assert.That(OptimizationBatteryNativeMetrics.EvaluateLoop("estimated-throughput-better-than-unoptimized", "",
        profile, scalar, scalar).Ok, Is.False);
      Assert.That(OptimizationBatteryNativeMetrics.EvaluateLoop("vectorized-loop", "", profile, scalar).Ok, Is.False);
    });
  }

  [Test]
  public void Measure_GivenPackedOpcodeInImmediate_ThenItDoesNotCountAsVectorized() {
    var profile = OptimizationBatteryTarget.Parse("x86-64-avx2");
    var result = OptimizationBatteryNativeMetrics.Measure([0xB8, 0xC5, 0xFD, 0xFE, 0xC1], profile);
    Assert.That(result.VectorBits, Is.Zero);
    Assert.That(result.Mnemonics, Does.Not.Contain("vpaddd"));
  }

  [TestCase(new byte[] { 0x62, 0xF1, 0x7D, 0x49, 0xFE, 0xC1 })] // masked
  [TestCase(new byte[] { 0xC5, 0xFD, 0xFE })] // truncated
  [TestCase(new byte[] { 0xE8, 0, 0, 0, 0 })] // opaque call
  public void Measure_GivenUnknownWork_ThenTheEstimateDeclines(byte[] code) {
    var profile = OptimizationBatteryTarget.Parse("x86-64-avx512");
    Assert.Throws<InvalidOperationException>(() => OptimizationBatteryNativeMetrics.Measure(code, profile));
  }

  [Test]
  public void Measure_GivenAvxOnSse2Profile_ThenItDeclines() {
    var profile = OptimizationBatteryTarget.Parse("x86-64-sse2");
    Assert.Throws<InvalidOperationException>(() =>
      OptimizationBatteryNativeMetrics.Measure([0xC5, 0xFD, 0xFE, 0xC1], profile));
  }
}
