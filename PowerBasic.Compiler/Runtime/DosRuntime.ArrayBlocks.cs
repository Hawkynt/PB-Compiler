using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

/// <summary>
/// The storage of a dynamic array that has a DOS block of its own (#954): the block allocator of
/// DosRuntime.Fre.cs with its failures raised as BASIC errors, and with the segments an array
/// PARAMETER can bring along that name no such block - 0 for an array without elements, DGROUP for a
/// caller's static array, the far array heap for an arena's.
/// <list type="bullet">
///   <item><c>rt_blk_alloc</c>: DX:AX = bytes -> AX = segment, zero-filled;</item>
///   <item><c>rt_blk_alloc_nz</c>: the same for a block the program overwrites before reading it;</item>
///   <item><c>rt_blk_free</c>: AX = segment, left alone when it names no block;</item>
///   <item><c>rt_blk_resize</c>: BX:SI = old data, CX = old bytes, DX:AX = new bytes -> AX = segment.</item>
/// </list>
/// </summary>
public sealed partial class DosRuntime {

  /// <summary>
  /// Set when the program has no array in the far array heap. That heap is not reserved then, and a DOS
  /// block may well lie at the segment <c>rt_arrseg</c> names, so the cell must not mark a block foreign.
  /// </summary>
  internal bool ArraysAreAllDosBlocks { get; set; }

  private void EmitArrayBlockProcedures(Assembler asm) {
    var foreign = asm.DefineLabel("rt_blk_foreign");
    var raise = asm.DefineLabel("rt_blk_raise");

    asm.MarkLabel("rt_blk_alloc");
    asm.Call(asm.Lbl("rt_dosblk_alloc"));
    asm.Jc(raise);
    asm.Ret();

    // AX = 7 or 9
    asm.MarkLabel(raise);
    asm.Jmp(asm.Lbl("rt_err_arr_ax"));

    // BX = segment -> ZF=1 when it is no block of an array
    asm.MarkLabel(foreign);
    {
      var known = asm.DefineLabel();
      asm.Test(Reg.BX, Reg.BX);
      asm.Jz(known);
      if (!this.ArraysAreAllDosBlocks) {
        asm.Cmp(Reg.BX, Mem.Word(asm.Lbl("rt_arrseg")));
        asm.Je(known);
      }
      asm.Push(Reg.AX);
      asm.Mov(Reg.AX, Reg.DS);
      asm.Cmp(Reg.BX, Reg.AX);
      asm.Pop(Reg.AX);
      asm.MarkLabel(known);
      asm.Ret();
    }

    asm.MarkLabel("rt_blk_free");
    {
      var done = asm.DefineLabel();
      asm.Push(Reg.BX);
      asm.Mov(Reg.BX, Reg.AX);
      asm.Call(foreign);
      asm.Pop(Reg.BX);
      asm.Je(done);
      asm.Jmp(asm.Lbl("rt_dosblk_free"));
      asm.MarkLabel(done);
      asm.Ret();
    }

    asm.MarkLabel("rt_blk_resize");
    {
      var copied = asm.DefineLabel();
      var fits = asm.DefineLabel();
      var done = asm.DefineLabel();
      asm.Call(foreign);
      asm.Je(copied);
      asm.Call(asm.Lbl("rt_dosblk_resize"));
      asm.Jc(raise);
      asm.Ret();

      asm.MarkLabel(copied);
      asm.Push(Reg.AX);                 // the new byte count
      asm.Call(asm.Lbl("rt_dosblk_alloc"));
      asm.Pop(Reg.DX);
      asm.Jc(raise);
      asm.Cmp(Reg.CX, Reg.DX);
      asm.Jbe(fits);
      asm.Mov(Reg.CX, Reg.DX);
      asm.MarkLabel(fits);
      asm.Jcxz(done);
      asm.Push(Reg.DS);
      asm.Push(Reg.ES);
      asm.Push(Reg.DI);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Mov(Reg.DS, Reg.BX);
      asm.Xor(Reg.DI, Reg.DI);
      asm.Cld();
      asm.Rep();
      asm.Movsb();
      asm.Pop(Reg.DI);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.DS);
      asm.MarkLabel(done);
      asm.Ret();
    }
  }

  private void EmitUninitializedArrayBlockProcedure(Assembler asm) {
    asm.MarkLabel("rt_blk_alloc_nz");
    {
      var failed = asm.DefineLabel();
      var outOfMemory = asm.DefineLabel();
      asm.Push(Reg.ES);
      asm.Push(Reg.AX);
      asm.Call(asm.Lbl("rt_dosblk_paras"));
      asm.Jc(failed);
      asm.Mov(Reg.AH, 0x48);
      asm.Int(0x21);
      asm.Jc(failed);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Pop(Mem.Word(0).Es());        // the header's byte count
      asm.Inc(Reg.AX);
      asm.Pop(Reg.ES);
      asm.Ret();
      asm.MarkLabel(failed);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.ES);
      asm.Test(Reg.DX, Reg.DX);         // past one segment, or out of memory
      asm.Mov(Reg.AX, 7);
      asm.Jz(outOfMemory);
      asm.Mov(Reg.AX, 9);
      asm.MarkLabel(outOfMemory);
      asm.Jmp(asm.Lbl("rt_err_arr_ax"));
    }
  }
}
