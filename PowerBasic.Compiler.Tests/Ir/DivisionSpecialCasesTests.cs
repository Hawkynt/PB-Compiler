using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class DivisionSpecialCasesTests {

  [TestCase(IrBinaryOp.SDiv, 1, "operand")]
  [TestCase(IrBinaryOp.SRem, 1, "zero")]
  [TestCase(IrBinaryOp.SDiv, -1, "negate")]
  [TestCase(IrBinaryOp.SRem, -1, "zero")]
  [TestCase(IrBinaryOp.SDiv, 8, "zero")]
  [TestCase(IrBinaryOp.SDiv, -8, "zero")]
  [TestCase(IrBinaryOp.SRem, 8, "operand")]
  [TestCase(IrBinaryOp.SRem, -8, "operand")]
  [TestCase(IrBinaryOp.SRem, 4, "mask")]
  [TestCase(IrBinaryOp.SDiv, 7, "keep")]
  [TestCase(IrBinaryOp.SRem, 7, "keep")]
  [TestCase(IrBinaryOp.SDiv, 0, "keep")]
  [TestCase(IrBinaryOp.SRem, 0, "keep")]
  public void GivenBoundedDividend_WhenSimplified_ThenOnlyProvenIdentitiesApply(
      IrBinaryOp op, int divisor, string expected) {
    var (function, entry, source, _) = Build(IrType.I16);
    var bounded = entry.Append(new IrBinary(IrBinaryOp.And, source, C(source.Type, 7)));
    Check(function, entry, op, bounded, C(source.Type, divisor), expected);
  }

  [TestCase(IrBinaryOp.SDiv, 8, "zero")]
  [TestCase(IrBinaryOp.SRem, 8, "operand")]
  [TestCase(IrBinaryOp.SRem, 4, "keep")]
  public void GivenNegativeDividend_WhenSimplified_ThenTruncationAndRemainderSignArePreserved(
      IrBinaryOp op, int divisor, string expected) {
    var (function, entry, source, _) = Build(IrType.I32);
    var magnitude = entry.Append(new IrBinary(IrBinaryOp.And, source, C(source.Type, 7)));
    var negative = entry.Append(new IrBinary(IrBinaryOp.Sub, C(source.Type, 0), magnitude));
    Check(function, entry, op, negative, C(source.Type, divisor), expected);
  }

  [TestCase(IrBinaryOp.SDiv, 10, "zero")]
  [TestCase(IrBinaryOp.SRem, 10, "operand")]
  [TestCase(IrBinaryOp.SDiv, 0, "keep")]
  [TestCase(IrBinaryOp.SRem, 0, "keep")]
  [TestCase(IrBinaryOp.SDiv, -17, "zero")]
  [TestCase(IrBinaryOp.SRem, -17, "operand")]
  public void GivenVariableDivisor_WhenSimplified_ThenItsWholeRangeMustQualify(
      IrBinaryOp op, int offset, string expected) {
    var (function, entry, source, divisor) = Build(IrType.I32);
    var bounded = entry.Append(new IrBinary(IrBinaryOp.And, source, C(source.Type, 7)));
    var lowBits = entry.Append(new IrBinary(IrBinaryOp.And, divisor, C(source.Type, 7)));
    var shifted = entry.Append(new IrBinary(IrBinaryOp.Add, lowBits, C(source.Type, offset)));
    Check(function, entry, op, bounded, shifted, expected);
  }

  [TestCase(IrBinaryOp.SDiv, -1)]
  [TestCase(IrBinaryOp.SRem, -1)]
  [TestCase(IrBinaryOp.SRem, 8)]
  public void GivenUnknownSignedWord_WhenSimplified_ThenPotentialOverflowOrNegativeRemainderStays(
      IrBinaryOp op, int divisor) {
    var (function, entry, source, _) = Build(IrType.I16);
    Check(function, entry, op, source, C(source.Type, divisor), "keep");
  }

  [Test]
  public void GivenUnknownLong_WhenRemainderByMinusOne_ThenSoftwareRemainderIsZero() {
    var (function, entry, source, _) = Build(IrType.I32);
    Check(function, entry, IrBinaryOp.SRem, source, C(source.Type, -1), "zero");
  }

  [Test]
  public void GivenUnknownLong_WhenDividedByMinusOne_ThenSignedMinimumRemainsPossible() {
    var (function, entry, source, _) = Build(IrType.I32);
    Check(function, entry, IrBinaryOp.SDiv, source, C(source.Type, -1), "keep");
  }

  [TestCase(IrBinaryOp.UDiv, "zero")]
  [TestCase(IrBinaryOp.URem, "operand")]
  public void GivenUnsignedDividend_WhenDivisorExceedsItsRange_ThenUseUnsignedMagnitude(
      IrBinaryOp op, string expected) {
    var (function, entry, source, _) = Build(IrType.U16);
    var bounded = entry.Append(new IrBinary(IrBinaryOp.And, source, C(source.Type, 32767)));
    Check(function, entry, op, bounded, C(source.Type, 65535), expected);
  }

  [Test]
  public void GivenMinimumDivisor_WhenDividendIsSmaller_ThenMagnitudeComparisonDoesNotOverflow() {
    var (function, entry, source, _) = Build(IrType.I64);
    var bounded = entry.Append(new IrBinary(IrBinaryOp.And, source, C(source.Type, 7)));
    Check(function, entry, IrBinaryOp.SDiv, bounded, C(source.Type, long.MinValue), "zero");
  }

  [Test]
  public void GivenGuardedDividend_WhenRemainderIsUsedAsValue_ThenDominatingNonnegativeFactEnablesMask() {
    var (function, entry, source, _) = Build(IrType.I16);
    var positive = function.CreateBlock("positive");
    var negative = function.CreateBlock("negative");
    var condition = entry.Append(new IrCmp(IrCmpPred.Sge, source, C(source.Type, 0)));
    entry.Append(new IrCondBr(condition, positive, negative));
    negative.Append(new IrRet(C(source.Type, 0)));
    Check(function, positive, IrBinaryOp.SRem, source, C(source.Type, 8), "mask");
  }

  [Test]
  public void GivenLogicalShift_WhenRangeDoesNotKnowSign_ThenKnownZeroSignBitEnablesMask() {
    var (function, entry, source, _) = Build(IrType.I16);
    var shifted = entry.Append(new IrBinary(IrBinaryOp.LShr, source, C(source.Type, 1)));
    Check(function, entry, IrBinaryOp.SRem, shifted, C(source.Type, 8), "mask");
  }

  [TestCase(false)]
  [TestCase(true)]
  public void GivenBoundedDivision_WhenProductionPipelineRuns_ThenBothObjectivesRemoveDivide(bool speed) {
    var (function, entry, source, _) = Build(IrType.I32);
    var bounded = entry.Append(new IrBinary(IrBinaryOp.And, source, C(source.Type, 7)));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.SDiv, bounded, C(source.Type, 10)))));

    IrMiddleEndPipeline.Standard(optimizeForSpeed: speed).RunToFixpoint(function);

    Assert.That(function.AllInstructions.OfType<IrRet>().Single().Value,
      Is.InstanceOf<IrConstantInt>().And.Property(nameof(IrConstantInt.Value)).EqualTo(0L));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(16, short.MinValue)]
  [TestCase(32, int.MinValue)]
  [TestCase(64, long.MinValue)]
  public void GivenConstantSignedMinimum_WhenDividedByMinusOne_ThenConstantFolderDoesNotEraseOverflow(
      int bits, long minimum) {
    var type = IrType.Integer(bits);
    var division = new IrBinary(IrBinaryOp.SDiv, C(type, minimum), C(type, -1));
    Assert.That(IrConstFold.TryFold(division), Is.Null);
  }

  [Test]
  public void GivenNarrowConstantMinimum_WhenRemainderByMinusOne_ThenConstantFolderPreservesFault() {
    var remainder = new IrBinary(IrBinaryOp.SRem, C(IrType.I16, short.MinValue), C(IrType.I16, -1));
    Assert.That(IrConstFold.TryFold(remainder), Is.Null);
  }

  [Test]
  public void GivenWideConstantMinimum_WhenRemainderByMinusOne_ThenConstantFolderReturnsZero() {
    var remainder = new IrBinary(IrBinaryOp.SRem, C(IrType.I64, long.MinValue), C(IrType.I64, -1));
    Assert.That(IrConstFold.TryFold(remainder),
      Is.InstanceOf<IrConstantInt>().And.Property(nameof(IrConstantInt.Value)).EqualTo(0L));
  }

  [Test]
  public void GivenRawZeroDivisor_WhenConstantFolded_ThenItIsNotEvaluated() {
    var division = new IrBinary(IrBinaryOp.SDiv, C(IrType.I16, 5), C(IrType.I16, 65536));
    Assert.That(IrConstFold.TryFold(division), Is.Null);
  }

  private static (IrFunction Function, IrBasicBlock Entry, IrArgument Source, IrArgument Divisor) Build(IrType type) {
    var source = new IrArgument(type, 0, "x");
    var divisor = new IrArgument(type, 1, "d");
    var function = new IrFunction("f", type, [source, divisor]);
    return (function, function.CreateBlock("entry"), source, divisor);
  }

  private static IrConstantInt C(IrType type, long value) => new(type, value);

  private static void Check(IrFunction function, IrBasicBlock block, IrBinaryOp op,
      IrValue dividend, IrValue divisor, string expected) {
    var operation = block.Append(new IrBinary(op, dividend, divisor));
    var ret = block.Append(new IrRet(operation));

    var changes = DivisionSpecialCases.Run(function);

    Assert.That(changes, Is.EqualTo(expected == "keep" ? 0 : 1));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
    switch (expected) {
      case "keep":
        Assert.That(ret.Value, Is.SameAs(operation));
        return;
      case "zero":
        Assert.That(ret.Value, Is.InstanceOf<IrConstantInt>().And.Property(nameof(IrConstantInt.Value)).EqualTo(0L));
        break;
      case "operand":
        Assert.That(ret.Value, Is.SameAs(dividend));
        break;
      case "negate":
        Assert.That(ret.Value, Is.InstanceOf<IrBinary>());
        var negate = (IrBinary)ret.Value!;
        Assert.That(negate.Op, Is.EqualTo(IrBinaryOp.Sub));
        Assert.That(negate.Lhs, Is.InstanceOf<IrConstantInt>().And.Property(nameof(IrConstantInt.Value)).EqualTo(0L));
        Assert.That(negate.Rhs, Is.SameAs(dividend));
        break;
      case "mask":
        Assert.That(ret.Value, Is.InstanceOf<IrBinary>());
        var mask = (IrBinary)ret.Value!;
        Assert.That(mask.Op, Is.EqualTo(IrBinaryOp.And));
        Assert.That(mask.Lhs, Is.SameAs(dividend));
        Assert.That(mask.Rhs, Is.InstanceOf<IrConstantInt>().And.Property(nameof(IrConstantInt.Value))
          .EqualTo(((IrConstantInt)divisor).Value - 1));
        break;
      default:
        Assert.Fail("Unknown expected rewrite");
        break;
    }
    Assert.That(operation.Parent, Is.Null);
  }
}
