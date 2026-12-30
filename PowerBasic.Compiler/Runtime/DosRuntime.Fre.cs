using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

/// <summary>
/// FRE and the DOS-block allocator (#954, #973).
///
/// <para>
/// FRE reports pbc's own memory, never PBC 3.50's figures: a program asks FRE whether an allocation
/// will fit, and only the memory it really has can answer that (docs/QUIRKS.md). <c>rt_fre</c> takes
/// the FRE argument in AX and answers a LONG in DX:AX:
/// </para>
/// <list type="bullet">
///   <item>-1: the bytes of the largest block DOS can still give an array (INT 21h 48h), without its header paragraph;</item>
///   <item>-2: the stack left, SP at the call minus <c>rt_stackmin</c> (0 when SP is already below it);</item>
///   <item>anything else: the free string space, 0xFFF0 minus <c>rt_strtop</c> after a compaction.</item>
/// </list>
///
/// <para>
/// The DOS-block allocator serves the dynamic arrays (DosRuntime.ArrayBlocks.cs). Every block carries one header paragraph, as PBC 3.50 charges one, that
/// holds the byte count; the caller sees the segment of the data behind it. Failures come back as
/// CF=1 with the BASIC error in AX (7 out of memory, 9 a block over 65535 bytes), so the caller
/// chooses whether to raise.
/// </para>
/// <list type="bullet">
///   <item><c>rt_dosblk_alloc</c>: DX:AX = bytes -> AX = data segment, zero-filled;</item>
///   <item><c>rt_dosblk_free</c>: AX = data segment (0 is no block);</item>
///   <item><c>rt_dosblk_resize</c>: BX = data segment, DX:AX = new bytes -> AX = data segment, in place
///   when DOS can grow the block, otherwise moved; the kept bytes are copied, the new ones zeroed.</item>
/// </list>
/// </summary>
public sealed partial class DosRuntime {

  /// <summary>The largest block <c>rt_dosblk_alloc</c> hands out without <c>HUGE</c>.</summary>
  public const int DosBlockMaxBytes = 0xFFFF;

  private void EmitFreProcedures(Assembler asm) {
    asm.MarkLabel("rt_fre");
    var arrays = asm.DefineLabel();
    var stack = asm.DefineLabel();
    var answer = asm.DefineLabel();
    asm.Cmp(Reg.AX, (Imm)(-1));
    asm.Je(arrays);
    asm.Cmp(Reg.AX, (Imm)(-2));
    asm.Je(stack);

    // the string space: what a compaction leaves between the top and the heap's limit
    asm.Call(asm.Lbl("rt_strcompact"));
    asm.Mov(Reg.AX, 0xFFF0);
    asm.Sub(Reg.AX, Mem.Word(asm.Lbl("rt_strtop")));
    asm.Jmp(answer);

    asm.MarkLabel(arrays);
    asm.Push(Reg.BX);
    asm.Mov(Reg.BX, (Imm)0xFFFF);       // more than DOS has: BX comes back as its largest free block
    asm.Mov(Reg.AH, 0x48);
    asm.Int(0x21);
    asm.Mov(Reg.AX, Reg.BX);
    asm.Pop(Reg.BX);
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(answer);
    asm.Dec(Reg.AX);                    // the header paragraph of the array that would take it
    asm.Mov(Reg.CX, 16);
    asm.Mul(Reg.CX);
    asm.Ret();

    // the caller's SP is this routine's plus its return address
    asm.MarkLabel(stack);
    asm.Mov(Reg.AX, Reg.SP);
    asm.Add(Reg.AX, 2);
    asm.Sub(Reg.AX, Mem.Word(asm.Lbl("rt_stackmin")));
    asm.Jnc(answer);
    asm.Xor(Reg.AX, Reg.AX);

    asm.MarkLabel(answer);
    asm.Xor(Reg.DX, Reg.DX);
    asm.Ret();
  }

  private void EmitDosBlockProcedures(Assembler asm) {
    var tooBig = asm.DefineLabel();
    var noMemory = asm.DefineLabel();

    // DX:AX = bytes -> BX = paragraphs with the header, or CF=1, AX=9 past 65535 bytes
    var paragraphs = asm.MarkLabel("rt_dosblk_paras");
    asm.Test(Reg.DX, Reg.DX);
    asm.Jnz(tooBig);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Add(Reg.BX, 15);
    asm.Rcr(Reg.BX, 1);                 // the carry of the +15 is bit 16 of the sum
    asm.Mov(Reg.CL, (Imm)3);
    asm.Shr(Reg.BX, Reg.CL);
    asm.Inc(Reg.BX);                    // the header paragraph
    asm.Clc();
    asm.Ret();
    asm.MarkLabel(tooBig);
    asm.Mov(Reg.AX, 9);
    asm.Stc();
    asm.Ret();

    // ES = data segment, AX = first byte to clear, CX = the block's byte count: zero [AX, CX)
    var clear = asm.DefineLabel("rt_dosblk_clear");
    var cleared = asm.DefineLabel();
    asm.MarkLabel(clear);
    asm.Push(Reg.DI);
    asm.Mov(Reg.DI, Reg.AX);
    asm.Sub(Reg.CX, Reg.AX);
    asm.Jbe(cleared);
    asm.Cld();
    if (this.Use32BitFastPath)
      asm.Push(Reg.EAX);
    if (this.EnableTargetOptimizations && this.Target.HasSse && this.NonTemporalStoreThresholdBytes is not null) {
      // O0142: stream the aligned bulk of a large fill; the widened kernel finishes the tail
      asm.Xor(Reg.AL, Reg.AL);
      this.EmitStreamingArrayZeroPrefix(asm);
    }
    this.EmitRepStosbZeroWidened(asm);
    if (this.Use32BitFastPath)
      asm.Pop(Reg.EAX);
    asm.MarkLabel(cleared);
    asm.Pop(Reg.DI);
    asm.Ret();

    asm.MarkLabel("rt_dosblk_alloc");
    {
      var failed = asm.DefineLabel();
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.ES);
      asm.Push(Reg.AX);                 // the byte count
      asm.Call(paragraphs);
      asm.Jc(failed);
      asm.Mov(Reg.AH, 0x48);
      asm.Int(0x21);
      asm.Jc(noMemory);
      asm.Mov(Reg.ES, Reg.AX);          // the header: the byte count at offset 0
      asm.Pop(Reg.CX);
      asm.Mov(Mem.Word(0).Es(), Reg.CX);
      asm.Inc(Reg.AX);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Push(Reg.AX);
      asm.Xor(Reg.AX, Reg.AX);
      asm.Call(clear);
      asm.Pop(Reg.AX);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Clc();
      asm.Ret();

      asm.MarkLabel(noMemory);
      asm.Mov(Reg.AX, 7);
      asm.MarkLabel(failed);
      asm.Pop(Reg.BX);                  // the byte count, dropped
      asm.Pop(Reg.ES);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Stc();
      asm.Ret();
    }

    asm.MarkLabel("rt_dosblk_free");
    {
      var done = asm.DefineLabel();
      asm.Test(Reg.AX, Reg.AX);
      asm.Jz(done);
      asm.Push(Reg.AX);
      asm.Push(Reg.ES);
      asm.Dec(Reg.AX);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Mov(Reg.AH, 0x49);
      asm.Int(0x21);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.AX);
      asm.MarkLabel(done);
      asm.Ret();
    }

    asm.MarkLabel("rt_dosblk_resize");
    {
      var failed = asm.DefineLabel();
      var moved = asm.DefineLabel();
      var placed = asm.DefineLabel();
      var keep = asm.DefineLabel();
      var copy = asm.DefineLabel();
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.Push(Reg.DI);
      asm.Push(Reg.DS);
      asm.Push(Reg.ES);
      asm.Mov(Reg.SI, Reg.BX);          // SI = the old data segment
      asm.Mov(Reg.DI, Reg.AX);          // DI = the new byte count
      asm.Call(paragraphs);
      asm.Jc(failed);
      asm.Mov(Reg.AX, Reg.SI);
      asm.Dec(Reg.AX);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Mov(Reg.AH, 0x4A);            // grow or shrink in place
      asm.Int(0x21);
      asm.Jc(moved);
      asm.Mov(Reg.AX, Reg.SI);
      asm.Jmp(placed);

      // DOS cannot grow it where it is: a new block, the kept bytes copied, the old block freed
      asm.MarkLabel(moved);
      asm.Mov(Reg.AX, Reg.DI);
      asm.Xor(Reg.DX, Reg.DX);
      asm.Call(paragraphs);
      asm.Mov(Reg.AH, 0x48);
      asm.Int(0x21);
      asm.Jnc(keep);
      asm.Mov(Reg.AX, 7);
      asm.Jmp(failed);
      asm.MarkLabel(keep);
      asm.Inc(Reg.AX);
      asm.Mov(Reg.ES, Reg.AX);          // ES = the new data segment
      asm.Mov(Reg.BX, Reg.SI);          // the old byte count, from the header before the old data
      asm.Dec(Reg.BX);
      asm.Mov(Reg.DS, Reg.BX);
      asm.Mov(Reg.CX, Mem.Word(0));
      asm.Cmp(Reg.CX, Reg.DI);
      asm.Jbe(copy);
      asm.Mov(Reg.CX, Reg.DI);          // shrinking: only the bytes the new block keeps
      asm.MarkLabel(copy);
      asm.Mov(Reg.DS, Reg.SI);
      asm.Push(Reg.CX);
      asm.Push(Reg.SI);
      asm.Push(Reg.DI);
      asm.Xor(Reg.SI, Reg.SI);
      asm.Xor(Reg.DI, Reg.DI);
      asm.Cld();
      asm.Rep();
      asm.Movsb();
      asm.Pop(Reg.DI);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.CX);
      asm.Mov(Reg.AX, Reg.ES);          // the new header holds the copied count until placed rewrites it
      asm.Dec(Reg.AX);
      asm.Mov(Reg.DS, Reg.AX);
      asm.Mov(Mem.Word(0), Reg.CX);
      asm.Mov(Reg.AX, Reg.SI);          // free the old block through its header paragraph
      asm.Dec(Reg.AX);
      asm.Push(Reg.ES);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Mov(Reg.AH, 0x49);
      asm.Int(0x21);
      asm.Pop(Reg.ES);
      asm.Mov(Reg.AX, Reg.ES);

      // AX = SI = the data segment; the old byte count is read before the header takes the new one
      asm.MarkLabel(placed);
      asm.Mov(Reg.BX, Reg.AX);
      asm.Dec(Reg.BX);
      asm.Mov(Reg.ES, Reg.BX);
      asm.Mov(Reg.CX, Mem.Word(0).Es());
      asm.Mov(Mem.Word(0).Es(), Reg.DI);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Push(Reg.AX);
      asm.Mov(Reg.AX, Reg.CX);          // clear from the old end to the new one
      asm.Mov(Reg.CX, Reg.DI);
      asm.Call(clear);
      asm.Pop(Reg.AX);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.DS);
      asm.Pop(Reg.DI);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Clc();
      asm.Ret();

      asm.MarkLabel(failed);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.DS);
      asm.Pop(Reg.DI);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Stc();
      asm.Ret();
    }
  }
}
