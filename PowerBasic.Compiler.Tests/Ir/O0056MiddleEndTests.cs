using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>Regression coverage for O0056 reciprocal-multiply division in the IR middle end.</summary>
[TestFixture]
public sealed class O0056MiddleEndTests {

  [Test]
  public void ReciprocalDivision_GivenSignedDivideByTenForSpeed_WhenRun_ThenPortableMulHighReplacesDivide() {
    var (function, operation, _) = Build(IrBinaryOp.SDiv, 10);

    Assert.That(VerifiedArithmeticLowering.Run(function, optimizeForSpeed: true), Is.EqualTo(1));

    Assert.Multiple(() => {
      Assert.That(operation.Parent, Is.Null);
      Assert.That(function.AllInstructions.OfType<IrBinary>().Any(i => i.Op == IrBinaryOp.SDiv), Is.False);
      Assert.That(function.AllInstructions.OfType<IrCast>().Any(i => i.Op == IrCastOp.SExt && i.Type.Bits == 32), Is.True);
      Assert.That(function.AllInstructions.OfType<IrBinary>().Any(i => i.Op == IrBinaryOp.Mul && i.Type.Bits == 32), Is.True);
      Assert.That(function.AllInstructions.OfType<IrBinary>().Any(i => i.Op == IrBinaryOp.AShr
        && i.Type.Bits == 32 && i.Rhs is IrConstantInt { Value: 16 }), Is.True);
      Assert.That(function.AllInstructions.OfType<IrCast>().Any(i => i.Op == IrCastOp.Trunc && i.Type.Bits == 16), Is.True);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });

    var magic = function.AllInstructions.OfType<IrBinary>()
      .Single(i => i.Op == IrBinaryOp.Mul && i.Type.Bits == 32)
      .Operands.OfType<IrConstantInt>().Single();
    Assert.That(magic.Value, Is.EqualTo(26215), "signed /10 uses the standard verified Q16 reciprocal");
  }

  [Test]
  public void ReciprocalDivision_GivenAddBackDivisorForSpeed_WhenRun_ThenSignedMagicAddBackIsPreserved() {
    var (function, operation, source) = Build(IrBinaryOp.SRem, 255);

    Assert.That(VerifiedArithmeticLowering.Run(function, optimizeForSpeed: true), Is.EqualTo(1));

    var wideMultiply = function.AllInstructions.OfType<IrBinary>()
      .Single(i => i.Op == IrBinaryOp.Mul && i.Type.Bits == 32);
    var magic = wideMultiply.Operands.OfType<IrConstantInt>().Single();
    Assert.Multiple(() => {
      Assert.That(operation.Parent, Is.Null);
      Assert.That(magic.Value, Is.EqualTo(-32639), "255 exercises the magic-sign-bit/add-dividend path");
      Assert.That(function.AllInstructions.OfType<IrBinary>().Any(i => i.Op == IrBinaryOp.Add
        && i.Type.Bits == 16 && i.Operands.Contains(source)), Is.True);
      Assert.That(function.AllInstructions.OfType<IrBinary>().Any(i => i.Op == IrBinaryOp.SRem), Is.False);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void ReciprocalDivision_GivenNonPowerOfTwoWithoutSpeed_WhenRun_ThenDivideIsKept() {
    var (function, operation, _) = Build(IrBinaryOp.SDiv, 10);

    Assert.That(VerifiedArithmeticLowering.Run(function), Is.Zero);
    Assert.That(operation.Parent, Is.Not.Null);
    Assert.That(function.AllInstructions.OfType<IrRet>().Single().Value, Is.SameAs(operation));
  }

  [Test]
  public void ReciprocalDivision_GivenNegativeNonPowerOfTwoForSpeed_WhenRun_ThenDivideIsRemoved() {
    var (function, operation, _) = Build(IrBinaryOp.SDiv, -10);

    Assert.That(VerifiedArithmeticLowering.Run(function, optimizeForSpeed: true), Is.EqualTo(1));
    Assert.That(operation.Parent, Is.Null);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void ReciprocalDivision_GivenLoweredDivideForX86Speed_WhenSelected_ThenUsesAccumulatorImulInsteadOfIdivOrWideHelper() {
    var (function, _, _) = Build(IrBinaryOp.SDiv, 10);
    Assert.That(VerifiedArithmeticLowering.Run(function, optimizeForSpeed: true), Is.EqualTo(1));

    var machine = InstructionSelector.TrySelect(function, out var reason,
      new SelectionTarget(Optimize: true, OptimizeSpeed: true));

    Assert.That(machine, Is.Not.Null, $"O0056 IR declined during x86 selection: {reason}");
    var opcodes = machine!.AllInstructions.Select(instruction => instruction.Opcode).ToList();
    Assert.Multiple(() => {
      Assert.That(opcodes, Does.Contain(MOpcode.Imul));
      Assert.That(opcodes, Does.Not.Contain(MOpcode.Idiv));
      Assert.That(opcodes, Does.Not.Contain(MOpcode.Call),
        "the portable i32 mul-high spelling must not fall through to the 32-bit runtime multiply helper");
    });
  }

  [TestCase(16, true, -3L)]
  [TestCase(16, true, -255L)]
  [TestCase(16, false, 3L)]
  [TestCase(16, false, 7L)]
  [TestCase(16, false, 65535L)]
  [TestCase(32, true, 10L)]
  [TestCase(32, true, -7L)]
  [TestCase(32, true, 2147483647L)]
  [TestCase(32, true, -2147483647L)]
  [TestCase(32, false, 10L)]
  [TestCase(32, false, 7L)]
  [TestCase(32, false, 65535L)]
  [TestCase(32, false, 2147483649L)]
  [TestCase(32, false, 4294967295L)]
  public void Reciprocal_GivenFullWidthInputs_WhenLowered_ThenQuotientAndRemainderMatch(
      int bits, bool signed, long divisor) {
    var type = IrType.Integer(bits, signed);
    var mask = (1L << bits) - 1;
    var random = new Random(347);
    var samples = new List<long> { 0, 1, 2, mask, mask - 1, mask >> 1, (mask >> 1) + 1 };
    var magnitude = Math.Abs(divisor);
    foreach (var multiple in new[] { magnitude, 2 * magnitude, mask / magnitude * magnitude }) {
      for (var delta = -1; delta <= 1; ++delta) {
        samples.Add((multiple + delta) & mask);
        samples.Add((-multiple + delta) & mask);
      }
    }
    for (var i = 0; i < 256; ++i)
      samples.Add(random.NextInt64(0, mask + 1));

    foreach (var remainder in new[] { false, true }) {
      var op = (signed, remainder) switch {
        (true, false) => IrBinaryOp.SDiv,
        (true, true) => IrBinaryOp.SRem,
        (false, false) => IrBinaryOp.UDiv,
        _ => IrBinaryOp.URem,
      };
      var (function, arithmetic, source) = Build(type, op, divisor);
      Assert.That(VerifiedArithmeticLowering.Run(function, optimizeForSpeed: true), Is.EqualTo(1));
      Assert.That(arithmetic.Parent, Is.Null);
      Assert.That(function.AllInstructions.OfType<IrBinary>().Any(i =>
        i.Op is IrBinaryOp.SDiv or IrBinaryOp.SRem or IrBinaryOp.UDiv or IrBinaryOp.URem), Is.False);
      Assert.That(IrVerifier.Verify(function), Is.Empty);

      foreach (var raw in samples) {
        var dividend = signed ? IrConstFold.Wrap(raw, type) : raw;
        var expected = remainder ? dividend % divisor : dividend / divisor;
        Assert.That(Evaluate(function, source, raw), Is.EqualTo(expected & mask),
          $"i{bits}, {op}, {dividend}, divisor {divisor}");
      }
    }
  }

  [TestCase(16, true, 0L, true)]
  [TestCase(16, true, -1L, true)]
  [TestCase(32, true, -1L, true)]
  [TestCase(32, false, 0L, true)]
  [TestCase(32, true, -7L, false)]
  [TestCase(32, false, 7L, false)]
  [TestCase(16, false, 7L, false)]
  public void Reciprocal_GivenIneligibleDivision_WhenRun_ThenOperationRemains(
      int bits, bool signed, long divisor, bool speed) {
    var (function, operation, _) = Build(IrType.Integer(bits, signed),
      signed ? IrBinaryOp.SDiv : IrBinaryOp.UDiv, divisor);

    Assert.That(VerifiedArithmeticLowering.Run(function, optimizeForSpeed: speed), Is.Zero);
    Assert.That(operation.Parent, Is.Not.Null);
  }

  [TestCase(16, false, 7L)]
  [TestCase(32, true, -7L)]
  [TestCase(32, false, 10L)]
  public void Reciprocal_GivenLoweredDivide_WhenSelected_ThenNoDivideHelper(
      int bits, bool signed, long divisor) {
    var (function, _, _) = Build(IrType.Integer(bits, signed),
      signed ? IrBinaryOp.SDiv : IrBinaryOp.UDiv, divisor);
    Assert.That(VerifiedArithmeticLowering.Run(function, optimizeForSpeed: true), Is.EqualTo(1));

    var machine = InstructionSelector.TrySelect(function, out var reason,
      new SelectionTarget(Optimize: true, OptimizeSpeed: true));
    Assert.That(machine, Is.Not.Null, reason);
    var instructions = machine!.AllInstructions.ToArray();
    Assert.That(instructions.Any(i => i.Opcode is MOpcode.Mul or MOpcode.Imul), Is.True);
    Assert.That(instructions.Any(i => i.Opcode is MOpcode.Div or MOpcode.Idiv), Is.False);
    Assert.That(instructions.SelectMany(i => i.Operands).OfType<MOperand.LabelRef>()
      .Any(i => i.ToString().Contains("div", StringComparison.OrdinalIgnoreCase)), Is.False);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Reciprocal_GivenUnsignedAddBack_WhenSelected_ThenCarryChainUsesPinnedWords(bool cpu386) {
    var (function, _, _) = Build(IrType.U32, IrBinaryOp.UDiv, 7);
    Assert.That(VerifiedArithmeticLowering.Run(function, optimizeForSpeed: true), Is.EqualTo(1));

    var machine = InstructionSelector.TrySelect(function, out var reason,
      new SelectionTarget(Optimize: true, OptimizeSpeed: true, CpuLevel: cpu386 ? 386 : 86));
    Assert.That(machine, Is.Not.Null, reason);
    var instructions = machine!.AllInstructions.ToArray();
    Assert.Multiple(() => {
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.Sbb && i.Clobbers.Count > 0), Is.True);
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.Rcr && i.Clobbers.Count > 0), Is.True);
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.Adc && i.Clobbers.Count > 0), Is.True);
    });
  }

  private static long Evaluate(IrFunction function, IrArgument source, long raw) {
    var values = new Dictionary<IrValue, IrConstantInt> {
      [source] = new(source.Type, IrConstFold.Wrap(raw, source.Type)),
    };
    IrConstantInt Get(IrValue value) => value is IrConstantInt constant ? constant : values[value];

    foreach (var instruction in function.AllInstructions) {
      if (instruction is IrRet ret)
        return (long)Get(ret.Value!).ZeroExtended;
      var folded = instruction switch {
        IrBinary b => IrConstFold.TryFold(new IrBinary(b.Op, Get(b.Lhs), Get(b.Rhs))),
        IrCast c => IrConstFold.TryFold(new IrCast(c.Op, Get(c.Value), c.Type)),
        _ => null,
      };
      Assert.That(folded, Is.TypeOf<IrConstantInt>(), $"cannot evaluate {instruction}");
      values[instruction] = (IrConstantInt)folded!;
    }
    throw new InvalidOperationException("No return");
  }

  private static (IrFunction Function, IrBinary Operation, IrArgument Source) Build(IrBinaryOp operation, short divisor) {
    return Build(IrType.I16, operation, divisor);
  }

  private static (IrFunction Function, IrBinary Operation, IrArgument Source) Build(
      IrType type, IrBinaryOp operation, long divisor) {
    var source = new IrArgument(type, 0, "x");
    var function = new IrFunction("f", type, [source]);
    var entry = function.CreateBlock("entry");
    var arithmetic = entry.Append(new IrBinary(operation, source, new IrConstantInt(type, IrConstFold.Wrap(divisor, type))));
    entry.Append(new IrRet(arithmetic));
    return (function, arithmetic, source);
  }
}
