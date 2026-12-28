using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {

  /// <summary>
  /// Whether <c>rt_raise</c> releases what the procedures it leaves own (#984). Off in the trimmer's
  /// probe: the reference would otherwise put the unwinder into every program that can raise an error.
  /// </summary>
  public bool RaiseUnwinds { get; set; }

  /// <summary>
  /// The chain of unwind records (#984). A procedure that owns strings or arrays links one from its
  /// frame: <c>+0</c> the record of an outer frame, <c>+2</c> its static table, <c>+4</c> its BP. The table
  /// holds near code addresses that each release one thing, with the BP offsets that code reads behind
  /// each, and ends in 0 (IrLowering.Unwind). The stack grows down, so the frames a
  /// handler's SP abandons are exactly those with a record below it.
  /// </summary>
  private void EmitUnwindProcedures(Assembler asm) {
    // BX = the record, AX = its table, BP = the frame
    asm.MarkLabel("rt_unwind_push");
    asm.Mov(Mem.Word(Reg.BX, 2), Reg.AX);
    asm.Mov(Mem.Word(Reg.BX, 4), Reg.BP);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_unwind")));
    asm.Mov(Mem.Word(Reg.BX), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_unwind")), Reg.BX);
    asm.Ret();

    asm.MarkLabel("rt_unwind_pop");
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_unwind")));
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    asm.Mov(Mem.Word(asm.Lbl("rt_unwind")), Reg.AX);
    asm.Ret();

    // A record leaves the chain before its code runs, so an error in there cannot run it again.
    asm.MarkLabel("rt_unwind_to");
    var done = asm.DefineLabel();
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_unwind")));
    asm.Test(Reg.BX, Reg.BX);
    asm.Jz(done);
    asm.Cmp(Reg.BX, Reg.AX);
    asm.Jae(done);
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    asm.Mov(Mem.Word(asm.Lbl("rt_unwind")), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX, 4));
    asm.Mov(Mem.Word(asm.Lbl("rt_unwind_frame")), Reg.AX);
    asm.Mov(Reg.BX, Mem.Word(Reg.BX, 2));
    var next = asm.DefineLabel();
    var released = asm.DefineLabel();
    asm.MarkLabel(next);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(released);
    asm.Inc(Reg.BX);
    asm.Inc(Reg.BX);
    asm.Mov(Mem.Word(asm.Lbl("rt_unwind_cells")), Reg.BX);
    asm.Call(Reg.AX);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_unwind_cells")));   // moved on over the offsets
    asm.Jmp(next);
    asm.MarkLabel(released);
    asm.Pop(Reg.AX);
    asm.Jmp(asm.Lbl("rt_unwind_to"));
    asm.MarkLabel(done);
    asm.Ret();

    asm.Align(2);
    asm.MarkLabel("rt_unwind");
    asm.Dw(0);
    asm.MarkLabel("rt_unwind_frame");
    asm.Dw(0);
    asm.MarkLabel("rt_unwind_cells");
    asm.Dw(0);
  }
}
