using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Exec;

[TestFixture]
public sealed class Cpu8086LeaTests {

  [TestCase(0x1234, 0, 0, 0x1234)]
  [TestCase(0x1234, 0, -6, 0x122E)]
  [TestCase(0x1234, 0x42, 300, 0x13A2)]
  [TestCase(0xFFFE, 0, 4, 2)]
  public void Execute_GivenDistinctSegments_WhenLeaUsesBp_ThenOnlyTheEffectiveOffsetIsLoaded(
      int basis, int index, int displacement, int expected) {
    var asm = new Assembler();
    var fail = asm.Lbl("fail");
    asm.Mov(Reg.AX, Reg.SS);
    asm.Mov(Reg.DX, Reg.DS);
    asm.Cmp(Reg.AX, Reg.DX);
    asm.Je(fail); // This must actually exercise distinct segment bases.
    asm.Mov(Reg.BP, basis);
    asm.Mov(Reg.SI, index);
    var operand = index == 0 ? Mem.Word(Reg.BP, displacement) : Mem.Word(Reg.BP, Reg.SI, displacement);
    asm.Lea(Reg.AX, operand);
    asm.Cmp(Reg.AX, expected);
    asm.Jne(fail);
    // An explicit override must not change the result, either.
    asm.Lea(Reg.AX, operand.Ds());
    asm.Cmp(Reg.AX, expected);
    asm.Jne(fail);
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, 0x4C01);
    asm.Int(0x21);

    var image = new MzExeWriter(asm.ToArray());
    image.SetStackAfterImage(2048);
    Assert.That(Cpu8086.Run(image.ToArray()).ExitCode, Is.Zero);
  }
}
