using PowerBasic.Compiler.Hir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// <c>RESUME</c> and <c>RESUME NEXT</c> into a procedure (#965). A handler answers for everything its body
/// calls, and in PBC 3.50 it goes back to the statement that failed, in the procedure that failed. So the
/// frame that failed has to outlive the handler, and the runtime has to know it.
///
/// <para>
/// In a program with such a <c>RESUME</c> every procedure publishes its statements, and beside them the frame
/// they run in: <c>rt_resume_frame</c> stores the frame and stack pointers in <c>rt_resume_bp</c> and
/// <c>rt_resume_sp</c>. The four cells are the caller's again once the procedure returns, because the rest of
/// the caller's statement can fail too.
/// </para>
///
/// <para>
/// Arming a handler whose body can resume leaves nought in <c>rt_onerr_sp</c>. The raise then runs the handler
/// below the frame that failed instead of on the stack it was armed with. Every other handler - <c>TRY</c>, and
/// a body that only ever says <c>RESUME label</c> - keeps its stack pointer there and gives the frames up at
/// once, and the triple <c>TRY</c> and a procedure save carries the difference by itself.
/// <c>RESUME label</c>, and a return, give up the frames such a handler kept.
/// </para>
/// </summary>
public sealed partial class IrLowering {

  private static readonly string[] _resumeCells = ["rt_resume", "rt_resumenext", "rt_resume_bp", "rt_resume_sp"];

  /// <summary>Whether this body has published its frame, so its statements can be resumed at from another one.</summary>
  private bool _framePublished;

  /// <summary>The caller's statement and frame, put back on every return; the module body has no caller.</summary>
  private IrAlloca[]? _callersStatement;

  /// <summary>This body's own frame and stack pointers, for a body whose handler runs below the frame that failed.</summary>
  private (IrAlloca Frame, IrAlloca Stack)? _ownFrame;

  /// <summary>The boundaries of the statement being lowered.</summary>
  private (IrBasicBlock Start, IrBasicBlock After)? _statement;

  /// <summary>Whether an error can go back to a statement of the program that a <c>RESUME</c> does not name.</summary>
  internal static bool ResumesInProcedures(SemanticModel model)
    => ContainsResume(model.MainBody) || model.ProcedureList.Any(proc => proc.Body is { } body && ContainsResume(body));

  /// <summary>
  /// Whether this procedure publishes its statements for a handler in a caller. A procedure behind a
  /// <c>$SEGMENT</c> does not: the resume cells hold near addresses, so an error in one goes back to the
  /// nearest procedure of the main segment.
  /// </summary>
  private bool PublishesForCallers
    => this._module is { ResumesInProcedures: true } && this._proc is { CodeSegment: 0 };

  private void EnterResumableFrame(IReadOnlyList<HirStatement> body) {
    if (!this._resumeTracking || this._module is null)
      return;
    this._framePublished = true;
    // control comes back to a statement on an edge the CFG does not show
    this._fn.HasErrorHandler = true;
    if (this._proc is not null || this._isModuleEventDispatcher)
      this._callersStatement = [.. _resumeCells.Select(this.SaveResumeCell)];
    this._b.Call(IrType.Void, this.RuntimeFn("rt_resume_frame", IrType.Void));
    if (ContainsHirResume(body))
      this._ownFrame = (this.SaveResumeCell("rt_resume_bp"), this.SaveResumeCell("rt_resume_sp"));
  }

  private void LeaveResumableFrame() {
    if (this._callersStatement is not { } saved)
      return;
    for (var index = 0; index < saved.Length; ++index)
      this.RestoreResumeCell(saved[index], _resumeCells[index]);
  }

  /// <summary>Lets the handler just armed run below the frame that fails, for its <c>RESUME</c> to go back to.</summary>
  private void KeepFaultingFrame() {
    if (this._ownFrame is not null)
      this._b.Store(new IrNullPtr(), this.RuntimeCell("rt_onerr_sp", IrType.Ptr));
  }

  /// <summary>Releases the frames below this one that a handler of this body may have kept, and takes the stack back.</summary>
  private void GiveUpFramesBelow() {
    if (this._ownFrame is not var (frame, stack))
      return;
    this.RestoreResumeCell(frame, "rt_resume_bp");
    this.RestoreResumeCell(stack, "rt_resume_sp");
    this.UnwindTo("rt_resume_sp");
    this._b.Call(IrType.Void, this.RuntimeFn("rt_resume_release", IrType.Void));
  }

  private void MarkStatement(IrBasicBlock start, IrBasicBlock after)
    => this._b.Call(IrType.Void, this.RuntimeFn("rt_resume_mark", IrType.Void, IrType.Ptr, IrType.Ptr),
      new IrBlockAddress(start), new IrBlockAddress(after));

  private IrAlloca SaveResumeCell(string cell) {
    var slot = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.Ptr) { Name = "saved." + cell });
    this._b.Store(this._b.Load(IrType.Ptr, this.RuntimeCell(cell, IrType.Ptr)), slot);
    return slot;
  }

  private void RestoreResumeCell(IrAlloca slot, string cell)
    => this._b.Store(this._b.Load(IrType.Ptr, slot), this.RuntimeCell(cell, IrType.Ptr));
}
