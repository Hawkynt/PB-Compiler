using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Numerics;

namespace PowerBasic.Compiler.Tests.Exec;

/// <summary>
/// Where the executor's exact integer shortcut must still behave like an 8087: the sign of a zero
/// result and the precision-control field. A host <c>double</c> (or an <see cref="Int128"/>) has
/// no negative integer zero, while the coprocessor produces one from FCHS, a negative product, a
/// cancelling subtraction rounded downward and FRNDINT of a small negative value.
/// </summary>
[TestFixture]
public sealed class Cpu8086X87SignedZeroTests {

  private sealed record Data(Label Control, Label Word3, Label MinusFive, Label Zero, Label Small, Label Big, Label Half, Label Output);

  private static Extended80 Execute(Action<Assembler, Data> body, ushort control = 0x037F) {
    var asm = new Assembler();
    asm.Db(new byte[0x100]);
    var code = asm.DefineLabel();
    asm.Jmp(code);
    var controlWord = asm.MarkLabel("control");
    asm.Dw(control);
    var word3 = asm.MarkLabel("word3");
    asm.Dw(3);
    var minusFive = asm.MarkLabel("minusFive");
    asm.Dw(unchecked((ushort)-5));
    var zero = asm.MarkLabel("zero");
    asm.Dw(0);
    var small = asm.MarkLabel("small");
    asm.Dq(-0.3);
    var big = asm.MarkLabel("big");
    asm.Dq(Math.ScaleB(1, 52));
    var half = asm.MarkLabel("half");
    asm.Dq(0.5);
    var output = asm.MarkLabel("output");
    asm.Db(new byte[10]);
    asm.MarkLabel(code);
    asm.Fldcw(Mem.Word(controlWord));
    body(asm, new(controlWord, word3, minusFive, zero, small, big, half, output));
    asm.Fstp(Mem.Tbyte(output));
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    var cpu = Cpu8086.Run(asm.ToArray()[0x100..], exactFloatingPoint: true);
    return Extended80.FromBytes(Enumerable.Range(0, 10)
      .Select(i => cpu.MemoryAt(0x100, output.Position + i)).ToArray());
  }

  private static readonly byte[] _negativeZero = Extended80.NegativeZero.ToBytes();
  private static readonly byte[] _positiveZero = Extended80.Zero.ToBytes();

  [Test]
  public void Fchs_GivenLoadedZero_ThenProducesNegativeZero() {
    Assert.That(Execute((asm, _) => { asm.Fldz(); asm.Fchs(); }).ToBytes(), Is.EqualTo(_negativeZero));
  }

  [Test]
  public void Fimul_GivenZeroTimesANegativeInteger_ThenProducesNegativeZero() {
    Assert.That(Execute((asm, d) => { asm.Fild(Mem.Word(d.Zero)); asm.Fimul(Mem.Word(d.MinusFive)); }).ToBytes(),
      Is.EqualTo(_negativeZero));
  }

  [Test]
  public void Fisub_GivenEqualIntegersRoundingDown_ThenProducesNegativeZero() {
    Assert.That(Execute((asm, d) => { asm.Fild(Mem.Word(d.Word3)); asm.Fisub(Mem.Word(d.Word3)); }, control: 0x077F).ToBytes(),
      Is.EqualTo(_negativeZero));
  }

  [Test]
  public void Fisub_GivenEqualIntegersRoundingToNearest_ThenProducesPositiveZero() {
    Assert.That(Execute((asm, d) => { asm.Fild(Mem.Word(d.Word3)); asm.Fisub(Mem.Word(d.Word3)); }).ToBytes(),
      Is.EqualTo(_positiveZero));
  }

  [Test]
  public void Frndint_GivenASmallNegativeValue_ThenKeepsTheSignOfTheZero() {
    Assert.That(Execute((asm, d) => { asm.Fld(Mem.Qword(d.Small)); asm.Frndint(); }).ToBytes(),
      Is.EqualTo(_negativeZero));
  }

  [Test]
  public void Frndint_GivenNegativeZero_ThenKeepsIt() {
    Assert.That(Execute((asm, _) => { asm.Fldz(); asm.Fchs(); asm.Frndint(); }).ToBytes(),
      Is.EqualTo(_negativeZero));
  }

  [Test]
  public void Fadd_GivenAHalfBelowBinary64Resolution_ThenKeepsItInTheExtendedTemporary() {
    // 2^52 + 0.5 is not a binary64 value but is an exact extended one: a host-double executor rounds
    // the half away before the subtraction can bring it back.
    var result = Execute((asm, d) => {
      asm.Fld(Mem.Qword(d.Big));
      asm.Fadd(Mem.Qword(d.Half));
      asm.Fsub(Mem.Qword(d.Big));
    });
    Assert.That(result.ToBytes(), Is.EqualTo(Extended80.FromDouble(0.5).ToBytes()));
  }

  [Test]
  public void Arithmetic_GivenReducedPrecisionControl_ThenFailsLoudlyRatherThanRoundingTheWrongWidth() {
    // PC=10 (53-bit). The runtime never sets it; an executor that ignored it would silently keep
    // 64 significand bits where the coprocessor keeps 53.
    Assert.That(() => Execute((asm, d) => { asm.Fild(Mem.Word(d.Word3)); asm.Fld1(); asm.Fdivrp(); }, control: 0x027F),
      Throws.TypeOf<Cpu8086Exception>().With.Message.Contains("precision control"));
  }
}
