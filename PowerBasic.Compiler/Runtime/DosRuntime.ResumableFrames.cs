using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {

  private static readonly string[] _frameCells = ["rt_resume_bp", "rt_resume_sp", "rt_eresume_bp", "rt_eresume_sp"];

  /// <summary>What a fault latched of the statement that failed, and the cells that describe the current statement.</summary>
  internal static readonly (string Latched, string Live)[] LatchedStatement = [
    ("rt_eresume", "rt_resume"), ("rt_eresumenext", "rt_resumenext"),
    ("rt_eresume_bp", "rt_resume_bp"), ("rt_eresume_sp", "rt_resume_sp"),
  ];

  /// <summary>
  /// Whether statements publish the frame they run in, and a handler armed with no stack pointer runs below
  /// the frame that failed, for <c>RESUME</c> to go back to (#965, IrLowering.ResumableFrames).
  /// </summary>
  public bool ResumesInProcedures { get; set; }

  /// <summary>Whether <c>rt_raise</c> keeps the line of the error for ERL (IrLowering.LatchesErrorLine).</summary>
  public bool LatchesErrorLine { get; set; }

  /// <summary>
  /// The rest of <c>rt_raise</c> in such a program: latches the frame that failed, and goes to the handler on
  /// the stack it was armed with or, without one, below that frame. The procedures left either way release what
  /// they own - below the frame that failed only those that published none.
  /// </summary>
  private void EmitEnterResumingHandler(Assembler asm) {
    var armed = asm.DefineLabel();
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_resume_bp")));
    asm.Mov(Mem.Word(asm.Lbl("rt_eresume_bp")), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_resume_sp")));
    asm.Mov(Mem.Word(asm.Lbl("rt_eresume_sp")), Reg.AX);
    asm.Cmp(Mem.Word(asm.Lbl("rt_onerr_sp")), (Imm)0);
    asm.Je(armed);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_onerr_sp")));
    asm.MarkLabel(armed);
    if (this.RaiseUnwinds)
      asm.Call(asm.Lbl("rt_unwind_to"));   // keeps AX
    asm.Mov(Reg.SP, Reg.AX);
    asm.Mov(Reg.BP, Mem.Word(asm.Lbl("rt_onerr_bp")));
    asm.Mov(Mem.Word(asm.Lbl("rt_resume_sp")), Reg.SP);
    asm.Mov(Mem.Word(asm.Lbl("rt_resume_bp")), Reg.BP);
    asm.Jmp(Mem.Word(asm.Lbl("rt_onerr")));
  }

  private void EmitRestoreLatchedStatement(Assembler asm) {
    foreach (var (latched, live) in LatchedStatement) {
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(latched)));
      asm.Mov(Mem.Word(asm.Lbl(live)), Reg.AX);
    }
    asm.Mov(Reg.SP, Mem.Word(asm.Lbl("rt_eresume_sp")));
    asm.Mov(Reg.BP, Mem.Word(asm.Lbl("rt_eresume_bp")));
  }
}
