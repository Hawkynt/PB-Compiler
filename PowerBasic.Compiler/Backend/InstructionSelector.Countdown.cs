using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Backend;

public sealed partial class InstructionSelector {

  /// <summary>
  /// O0112: a private word induction value can represent the remaining trip count during selection.
  /// The SSA graph is not changed; the original counter is reconstructed only on its normal exit.
  /// </summary>
  private sealed record CountdownLoop(
    IrBasicBlock Header, IrBasicBlock Body, IrBasicBlock Preheader, IrBasicBlock Latch, IrBasicBlock Exit,
    IrPhi Counter, IrBinary Update, ushort Trips, short Final, bool RestoreFinal);

  private List<CountdownLoop> _countdownLoops = [];

  private static List<CountdownLoop> FindCountdownLoops(IrFunction fn) {
    if (fn.HasInlineAsm || fn.HasErrorHandler)
      return [];

    var analyses = new IrAnalysisManager(fn);
    var loops = analyses.Get(IrAnalyses.Loops);
    var result = new List<CountdownLoop>();
    foreach (var loop in loops.Loops)
      if (MatchCountdown(loop, analyses) is { } countdown)
        result.Add(countdown);
    return result;
  }

  private static CountdownLoop? MatchCountdown(IrLoopAnalysis.Loop loop, IrAnalysisManager analyses) {
    var header = loop.Header;
    if (loop.Preheader is not { } preheader || loop.Latches is not [var latch]
        || ReferenceEquals(header, latch) || latch.Terminator is not IrBr
        || loop.ExitingBlocks is not [var exiting] || !ReferenceEquals(exiting, header)
        || header.Terminator is not IrCondBr { Condition: IrCmp test } branch
        || !loop.Contains(branch.IfTrue) || loop.Contains(branch.IfFalse)
        || ReferenceEquals(branch.IfTrue, header)
        || branch.IfTrue.Phis.Any() || branch.IfFalse.Phis.Any()
        || branch.IfFalse.Predecessors.Count() != 1
        || header.Instructions.Any(instruction => instruction is not IrPhi
          && !ReferenceEquals(instruction, test) && !ReferenceEquals(instruction, branch))
        || test.Users.Count != 1
        || test.Lhs is not IrPhi counter || !ReferenceEquals(counter.Parent, header)
        || counter.Type != IrType.I16 || test.Rhs is not IrConstantInt
        || counter.IncomingFrom(preheader) is not IrConstantInt start
        || counter.IncomingFrom(latch) is not IrBinary { Op: IrBinaryOp.Add } update
        || !ReferenceEquals(update.Parent, latch) || !ReferenceEquals(update.Lhs, counter)
        || update.Rhs is not IrConstantInt step
        || update.Users.Count != 1 || !ReferenceEquals(update.Users[0], counter))
      return null;

    // AddressInduction may have removed the last direct subscript use of the counter. Keep its
    // established register-resident pointer stepping rather than changing the allocation of that loop.
    if (header.Phis.Any(phi => phi.Type.IsPointer && phi.IncomingFrom(latch) is IrGep))
      return null;

    // Other uses inside the natural loop include other phis, stores, calls and array subscripts.
    // They must see the actual BASIC induction value, not the private remaining-trip count.
    var observed = counter.Users.Where(user => !ReferenceEquals(user, test) && !ReferenceEquals(user, update))
      .ToList();
    if (observed.Any(user => user.Parent is null || loop.Contains(user.Parent)))
      return null;

    var delta = (short)step.Value;
    if (delta == 0 || (delta > 0
          ? test.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt)
          : test.Pred is not (IrCmpPred.Sge or IrCmpPred.Sgt)))
      return null;

    var evolution = analyses.Get(IrAnalyses.ScalarEvolution);
    if (evolution.RecurrenceFor(counter) is not { } recurrence || !ReferenceEquals(recurrence.Loop, loop)
        || evolution.ExactTripCount(loop) is not { } trips || trips is <= 0 or > ushort.MaxValue)
      return null;

    // Scalar evolution models modular arithmetic; O0112 additionally requires a wrap-free
    // mathematical final value. A monotone progression with both endpoints in range cannot wrap.
    var final = (short)start.Value + trips * delta;
    if (final is < short.MinValue or > short.MaxValue)
      return null;

    return new(header, branch.IfTrue, preheader, latch, branch.IfFalse, counter, update,
      (ushort)trips, (short)final, observed.Count > 0);
  }

  private void EmitCountdownRestore(IrBasicBlock block) {
    foreach (var loop in this._countdownLoops)
      if (ReferenceEquals(loop.Exit, block) && loop.RestoreFinal) {
        var counter = new MOperand.Register(this._vregs[loop.Counter]);
        var value = new MOperand.Immediate(loop.Final);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [counter, value], MovEffect(counter, value)));
      }
  }

  private void EmitCountdownLatches(Dictionary<string, MBlock> blocks) {
    foreach (var loop in this._countdownLoops) {
      // The other header phis have already received their parallel edge copies. The header has
      // no work left, so the taken edge goes straight to the body and the untaken edge to the exit.
      var latch = blocks[loop.Latch.Label];
      var counter = new MOperand.Register(this._vregs[loop.Counter]);
      latch.Instructions.RemoveAt(latch.Instructions.Count - 1);
      latch.Instructions.Add(new MInstr(MOpcode.Dec, [counter],
        new MInstrEffect([0], [0], ReadsFlags: false, WritesFlags: true, ReadsMemory: false, WritesMemory: false)));
      latch.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(loop.Body.Label)],
        new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false),
        Condition.NotZero));
      latch.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(loop.Exit.Label)], MInstrEffect.None));
      latch.Successors.Clear();
      latch.Successors.AddRange([loop.Body.Label, loop.Exit.Label]);
      // The back edge now enters the body, so the body is the loop top the emitter may align.
      var header = blocks[loop.Header.Label];
      var body = blocks[loop.Body.Label];
      if (header.LoopAlignmentPreference is { } preferAlignment)
        body.MergeLoopAlignmentPreference(preferAlignment);
      body.SuppressLoopAlignment |= header.SuppressLoopAlignment;
    }
  }
}
