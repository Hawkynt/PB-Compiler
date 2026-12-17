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
    this.EmitRepMovsbWidened(asm);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.Ret();

    // The probe and faithful targets bind the streaming label at the ordinary entry without
    // emitting extra bytes. Only an eligible native target gets the distinct RAM-only path.
    asm.MarkLabel("rt_memset_stream");
    if (this.EnableTargetOptimizations && this.Target.HasSse && this.NonTemporalStoreThresholdBytes is not null) {
      asm.Push(Reg.ES);
      asm.Mov(Reg.ES, Reg.BX);
      this.EmitStreamingArrayZeroPrefix(asm);
      asm.Rep();
      asm.Stosb();
      asm.Pop(Reg.ES);
      asm.Ret();
    }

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

    // BX:DI is the destination, AX the full word pattern, CX the word count.
    asm.MarkLabel("rt_memfill16");
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Reg.BX);
    asm.Cld();
    if (this.Use32BitFastPath) {
      var even = asm.DefineLabel();
      asm.Mov(Reg.DX, Reg.AX);
      asm.Shl(Reg.EAX, 16);
      asm.Mov(Reg.AX, Reg.DX);
      asm.Shr(Reg.CX, 1);
      asm.Rep();
      asm.Stosd();
      asm.Jnc(even);
      asm.Stosw();
      asm.MarkLabel(even);
    } else {
      asm.Rep();
      asm.Stosw();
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
