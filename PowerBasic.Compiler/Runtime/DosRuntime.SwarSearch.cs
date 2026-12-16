using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  /// <summary>
  /// ZF is set iff neither byte of value is zero. A borrow may flag an extra high lane,
  /// so callers must not use the individual mask bits as an exact lane index.
  /// </summary>
  private static void EmitSwarWordHasZero(Assembler asm, Reg value, Reg scratch) {
    asm.Mov(scratch, value);
    asm.Sub(value, 0x0101);
    asm.Not(scratch);
    asm.And(value, scratch);
    asm.Test(value, (Imm)0x8080);
  }

  /// <summary>
  /// Bounded scan of ES:DI for DL, CX bytes. On a hit DI is one past the first matching byte;
  /// otherwise DI is one past the range. CX counts the unexamined bytes. AX, BX and DH are scratch.
  /// </summary>
  private static void EmitSwarByteScan(Assembler asm, Label found, Label none) {
    var loop = asm.DefineLabel();
    var scalar = asm.DefineLabel();
    var hit = asm.DefineLabel();

    asm.Mov(Reg.DH, Reg.DL);
    asm.MarkLabel(loop);
    asm.Test(Reg.CX, Reg.CX);
    asm.Jz(none);
    asm.Cmp(Reg.CX, 2);
    asm.Jb(scalar);
    asm.Cmp(Reg.DI, (Imm)0xFFFF);
    asm.Je(scalar);
    asm.Mov(Reg.AX, Mem.Word(Reg.DI).Es());
    asm.Xor(Reg.AX, Reg.DX);
    EmitSwarWordHasZero(asm, Reg.AX, Reg.BX);
    asm.Jnz(scalar);
    asm.Add(Reg.DI, 2);
    asm.Sub(Reg.CX, 2);
    asm.Jmp(loop);

    asm.MarkLabel(scalar);
    asm.Cmp(Mem.Byte(Reg.DI).Es(), Reg.DL);
    asm.Je(hit);
    asm.Inc(Reg.DI);
    asm.Dec(Reg.CX);
    asm.Jmp(loop);

    asm.MarkLabel(hit);
    asm.Inc(Reg.DI);
    asm.Dec(Reg.CX);
    asm.Jmp(found);
  }
}
