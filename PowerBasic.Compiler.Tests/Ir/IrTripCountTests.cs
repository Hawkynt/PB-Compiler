using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class IrTripCountTests {
  [TestCase(1, 10, 3, IrCmpPred.Sle, 4L)]
  [TestCase(10, 1, -3, IrCmpPred.Sge, 4L)]
  [TestCase(1, 10, 3, IrCmpPred.Slt, 3L)]
  [TestCase(10, 1, -3, IrCmpPred.Sgt, 3L)]
  [TestCase(10, 1, 3, IrCmpPred.Sle, 0L)]
  [TestCase(10, 1, 0, IrCmpPred.Sle, 0L)]
  [TestCase(1, 10, 0, IrCmpPred.Sle, null)]
  [TestCase(32766, 32767, 2, IrCmpPred.Sle, null)]
  [TestCase(32766, 32766, 3, IrCmpPred.Sle, 43691L)]
  [TestCase(32766, -32768, 2, IrCmpPred.Ne, 1L)]
  [TestCase(0, 3, 2, IrCmpPred.Ne, null)]
  [TestCase(65534, 65535, 1, IrCmpPred.Ule, null)]
  [TestCase(65534, 65535, 1, IrCmpPred.Ult, 1L)]
  [TestCase(5, 5, 1, IrCmpPred.Eq, 1L)]
  public void Count_GivenFixedWidthProgression_ThenMatchesTheFirstFailingTest(
      long start, long bound, long step, IrCmpPred predicate, long? expected)
    => Assert.That(IrTripCount.Calculate(IrType.I16, start, bound, step, predicate), Is.EqualTo(expected));

  [Test]
  public void Count_GivenLongProgressions_ThenDoesNotDependOnASimulationBudget() {
    Assert.Multiple(() => {
      Assert.That(IrTripCount.Calculate(IrType.I32, 0, int.MaxValue, 1, IrCmpPred.Slt),
        Is.EqualTo((long)int.MaxValue));
      Assert.That(IrTripCount.Calculate(IrType.I64, 0, long.MaxValue, 1, IrCmpPred.Slt),
        Is.EqualTo(long.MaxValue));
      Assert.That(IrTripCount.Calculate(IrType.I64, long.MinValue, 0, 1, IrCmpPred.Slt), Is.Null);
    });
  }

  [Test]
  public void Count_GivenByteRecurrences_ThenAgreesWithAnIndependentIncrementAndTestOracle() {
    foreach (var start in new[] { 0, 1, 64, 127, 128, 254, 255 })
      foreach (var bound in new[] { 0, 1, 63, 127, 128, 254, 255 })
        foreach (var step in new[] { 0, 1, 2, 3, 127, 128, 129, 254, 255 })
          foreach (var predicate in new[] { IrCmpPred.Slt, IrCmpPred.Sle, IrCmpPred.Sgt, IrCmpPred.Sge,
                       IrCmpPred.Ult, IrCmpPred.Ule, IrCmpPred.Ugt, IrCmpPred.Uge, IrCmpPred.Eq, IrCmpPred.Ne })
            Assert.That(IrTripCount.Calculate(IrType.U8, start, bound, step, predicate),
              Is.EqualTo(Oracle(start, bound, step, predicate)), $"{start}, {bound}, {step}, {predicate}");
  }

  private static long? Oracle(int start, int bound, int step, IrCmpPred predicate) {
    var value = start;
    for (var count = 0; count < 256; ++count) {
      var holds = predicate switch {
        IrCmpPred.Slt => (sbyte)value < (sbyte)bound,
        IrCmpPred.Sle => (sbyte)value <= (sbyte)bound,
        IrCmpPred.Sgt => (sbyte)value > (sbyte)bound,
        IrCmpPred.Sge => (sbyte)value >= (sbyte)bound,
        IrCmpPred.Ult => value < bound,
        IrCmpPred.Ule => value <= bound,
        IrCmpPred.Ugt => value > bound,
        IrCmpPred.Uge => value >= bound,
        IrCmpPred.Eq => value == bound,
        IrCmpPred.Ne => value != bound,
        _ => throw new ArgumentOutOfRangeException(nameof(predicate)),
      };
      if (!holds)
        return count;
      value = (value + step) & 255;
    }
    return null;
  }
}
