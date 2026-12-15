using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

/// <summary>Raw memory operations shared by UDTs, arrays, and fixed-width storage.</summary>
public sealed partial class DosRuntime {

  public Label MemCompare { get; private set; } = null!;
  public Label MemCopy { get; private set; } = null!;
  public Label MemSet { get; private set; } = null!;

  /// <summary>
  /// Compares CX bytes at DX:SI and BX:DI. The signed AX result is -1, 0, or 1 according to the
  /// first unequal unsigned byte; DS and ES are restored before returning.
  /// </summary>
  private void EmitMemoryProcedures(Assembler asm) {
    this.MemCompare = asm.MarkLabel("rt_memcmp");
    var done = asm.DefineLabel();
    var greater = asm.DefineLabel();

    asm.Push(Reg.DS);
    asm.Push(Reg.ES);
    asm.Mov(Reg.DS, Reg.DX);
    asm.Mov(Reg.ES, Reg.BX);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Jcxz(done);
    asm.Repe();
    asm.Cmpsb();
    asm.Je(done);
    asm.Mov(Reg.AX, -1);
    asm.Ja(greater);
    asm.Jmp(done);
    asm.MarkLabel(greater);
    asm.Mov(Reg.AX, 1);
    asm.MarkLabel(done);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.Ret();

    this.MemCopy = asm.MarkLabel("rt_memcpy");
    asm.Push(Reg.DS);
    asm.Push(Reg.ES);
    asm.Mov(Reg.DS, Reg.DX);
    asm.Mov(Reg.ES, Reg.BX);
    this.EmitRepMovsbWidened(asm);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.Ret();

    this.MemSet = asm.MarkLabel("rt_memset");
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Reg.BX);
    asm.Rep();
    asm.Stosb();
    asm.Pop(Reg.ES);
    asm.Ret();
  }

  /// <summary>
  /// Whole-unit SPEED kernels. CX is already a word/DWORD count, not a byte count.
  /// The selector proves the complete extent, so neither division nor a byte tail is needed.
  /// </summary>
  private void EmitCountedMemoryProcedures(Assembler asm) {
    if (!this.EnableTargetOptimizations)
      return;

    asm.MarkLabel("rt_memcpy_units");
    asm.Push(Reg.DS);
    asm.Push(Reg.ES);
    asm.Mov(Reg.DS, Reg.DX);
    asm.Mov(Reg.ES, Reg.BX);
    asm.Rep();
    if (this.Use32BitFastPath)
      asm.Movsd();
    else
      asm.Movsw();
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.Ret();

    asm.MarkLabel("rt_memset_units");
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Reg.BX);
    asm.Mov(Reg.AH, Reg.AL);
    if (this.Use32BitFastPath) {
      // Broadcast the repeated word into the upper half without any dependence on incoming EAX.
      asm.Mov(Reg.DX, Reg.AX);
      asm.Shl(Reg.EAX, 16);
      asm.Mov(Reg.AX, Reg.DX);
      asm.Rep();
      asm.Stosd();
    } else {
      asm.Rep();
      asm.Stosw();
    }
    asm.Pop(Reg.ES);
    asm.Ret();
  }
}
