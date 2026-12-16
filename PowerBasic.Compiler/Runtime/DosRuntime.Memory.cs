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
    var compareBytes = asm.DefineLabel();

    asm.Push(Reg.DS);
    asm.Push(Reg.ES);
    asm.Mov(Reg.DS, Reg.DX);
    asm.Mov(Reg.ES, Reg.BX);
    asm.Xor(Reg.AX, Reg.AX);
    asm.MarkLabel(compareBytes);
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

    // O0214: CX counts WORDS here. Equal words imply equal bytes; on a mismatch, rewind
    // just that word and compare its two bytes to retain memcmp's unsigned byte ordering.
    // Both paths share the segment-restoring epilogue above.
    asm.MarkLabel("rt_memcmp_words");
    asm.Push(Reg.DS);
    asm.Push(Reg.ES);
    asm.Mov(Reg.DS, Reg.DX);
    asm.Mov(Reg.ES, Reg.BX);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Jcxz(done);
    asm.Repe();
    asm.Cmpsw();
    asm.Je(done);
    asm.Sub(Reg.SI, 2);
    asm.Sub(Reg.DI, 2);
    asm.Mov(Reg.CX, 2);
    asm.Jmp(compareBytes);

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
  }
}
