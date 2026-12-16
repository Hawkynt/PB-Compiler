using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

/// <summary>Raw memory operations shared by UDTs, arrays, and fixed-width storage.</summary>
public sealed partial class DosRuntime {

  public Label MemCompare { get; private set; } = null!;
  public Label MemCopy { get; private set; } = null!;
  public Label MemSet { get; private set; } = null!;
  public Label MemScan { get; private set; } = null!;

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
    this.EmitRepMovsbWidened(asm, allowWordCopy: true);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.Ret();

    this.MemSet = asm.MarkLabel("rt_memset");
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Reg.BX);
    if (this.Use32BitFastPath) {
      // Only a zero byte may be widened by the zero-fill helper. Preserve the accumulator and
      // flags, which the original byte-string operation leaves untouched.
      var nonzero = asm.DefineLabel();
      var filled = asm.DefineLabel();
      asm.Pushf();
      asm.Test(Reg.AL, Reg.AL);
      asm.Jnz(nonzero);
      asm.Push(Reg.EAX);
      this.EmitRepStosbZeroWidened(asm);
      asm.Pop(Reg.EAX);
      asm.Jmp(filled);
      asm.MarkLabel(nonzero);
      asm.Rep();
      asm.Stosb();
      asm.MarkLabel(filled);
      asm.Popf();
    } else {
      asm.Rep();
      asm.Stosb();
    }
    asm.Pop(Reg.ES);
    asm.Ret();

    this.EmitMemoryScan(asm);
    this.EmitMemoryMoveBackward(asm);
  }

  /// <summary>Snapshot-equivalent reverse traversal, with both pointers at their lowest byte.</summary>
  private void EmitMemoryMoveBackward(Assembler asm) {
    asm.MarkLabel("rt_memmove_backward");
    var done = asm.DefineLabel();
    asm.Jcxz(done);
    asm.Push(Reg.DS);
    asm.Push(Reg.ES);
    asm.Mov(Reg.DS, Reg.DX);
    asm.Mov(Reg.ES, Reg.BX);
    asm.Add(Reg.SI, Reg.CX);
    asm.Add(Reg.DI, Reg.CX);
    asm.Dec(Reg.SI);
    asm.Dec(Reg.DI);
    asm.Std();
    asm.Rep();
    asm.Movsb();
    asm.Cld();
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.MarkLabel(done);
    asm.Ret();
  }

  /// <summary>BX:DI buffer, AL needle, CX length; AX = first index or length when absent.</summary>
  private void EmitMemoryScan(Assembler asm) {
    this.MemScan = asm.MarkLabel("rt_mem_scan");
    var done = asm.DefineLabel();
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Reg.BX);
    asm.Mov(Reg.DX, Reg.CX);
    asm.Jcxz(done);
    asm.Cld();
    asm.Repne();
    asm.Scasb();
    asm.Jne(done);
    asm.Sub(Reg.DX, Reg.CX);
    asm.Dec(Reg.DX);
    asm.MarkLabel(done);
    asm.Mov(Reg.AX, Reg.DX);
    asm.Pop(Reg.ES);
    asm.Ret();
  }
}
