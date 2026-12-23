using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A same-width integer bit cast on x86-16, the shape KnownBitsSimplify leaves when it keeps a
/// result's type (#940). It changes only the signedness, so it is a copy of the bits: one word, a pair
/// of words, or the eight-byte cell. The selector copied only the 8- and 16-bit ones, so a
/// <c>BitCast u32 -&gt; i32</c> declined its whole procedure, and routing is mandatory.
/// </summary>
[TestFixture]
public sealed class X86SameWidthBitCastTests {

  private static IrFunction Cast(IrType from, IrType to) {
    var x = new IrArgument(from, 0, "x");
    var fn = new IrFunction("f", to.Bits == 64 ? IrType.I32 : to, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var cast = b.Cast(IrCastOp.BitCast, x, to);
    b.Ret(to.Bits == 64 ? b.Cast(IrCastOp.Trunc, cast, IrType.I32) : cast);
    return fn;
  }

  private static IEnumerable<TestCaseData> Shapes() {
    yield return new TestCaseData(IrType.U32, IrType.I32).SetName("BitCast_GivenU32ToI32_ThenItIsSelected");
    yield return new TestCaseData(IrType.I32, IrType.U32).SetName("BitCast_GivenI32ToU32_ThenItIsSelected");
    yield return new TestCaseData(IrType.U64, IrType.I64).SetName("BitCast_GivenU64ToI64_ThenItIsSelected");
    yield return new TestCaseData(IrType.I64, IrType.U64).SetName("BitCast_GivenI64ToU64_ThenItIsSelected");
    yield return new TestCaseData(IrType.U16, IrType.I16).SetName("BitCast_GivenU16ToI16_ThenItIsSelected");
  }

  [TestCaseSource(nameof(Shapes))]
  public void BitCast_GivenASameWidthIntegerCast_ThenItIsSelected(IrType from, IrType to) {
    var machine = InstructionSelector.TrySelect(Cast(from, to), out var reason);

    Assert.That(machine, Is.Not.Null, reason);
  }

  /// <summary>
  /// The DWORD copy keeps both halves: AX and DX of the returned LONG trace back through the copies to
  /// two different incoming words. A copy of one word into both halves would select too.
  /// </summary>
  [TestCase(true)]
  [TestCase(false)]
  public void BitCast_GivenADword_ThenEachHalfIsItsOwnWord(bool fromUnsigned) {
    var machine = InstructionSelector.TrySelect(fromUnsigned ? Cast(IrType.U32, IrType.I32) : Cast(IrType.I32, IrType.U32), out var reason);
    Assert.That(machine, Is.Not.Null, reason);
    var copies = machine!.AllInstructions
      .Where(i => i.Opcode == MOpcode.Mov && i.Operands is [MOperand.Register, MOperand.Register])
      .ToList();
    MReg Root(MReg register) {
      while (copies.LastOrDefault(i => ((MOperand.Register)i.Operands[0]).Reg.Equals(register)) is { } copy)
        register = ((MOperand.Register)copy.Operands[1]).Reg;
      return register;
    }

    var low = Root(MReg.Physical_(Reg.AX, MRegSize.Word));
    var high = Root(MReg.Physical_(Reg.DX, MRegSize.Word));
    Assert.Multiple(() => {
      Assert.That(low.IsVirtual && high.IsVirtual, Is.True, $"AX from {low}, DX from {high}");
      Assert.That(low, Is.Not.EqualTo(high), "the low and the high word are different words");
    });
  }
}
