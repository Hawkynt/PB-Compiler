using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Deletes a counted loop that computes nothing anyone reads.
///
/// <para>
/// It is the other half of <see cref="RecurrenceClosedForm"/>. Closing an accumulator answers what
/// the loop produced without running it, but the loop is still there afterwards, turning its counter
/// four hundred times to arrive at a number already written into the exit block. Once nothing outside
/// reads anything the loop defines, and the body writes to nothing and calls no one, the iterations
/// are unobservable and the whole region can go.
/// </para>
/// <para>
/// Three things must hold together, and dropping any one of them makes this unsound rather than
/// merely less effective:
/// </para>
/// <list type="bullet">
///   <item>the trip count must be a known finite number, because deleting a loop that never ends
///   replaces a program that hangs with one that does not, and that is a change in behaviour even
///   though nobody wanted the hang;</item>
///   <item>every instruction in the body must be discardable according to the central effect
///   contract; stores, traps, calls with unknown effects and inline assembly therefore keep it;</item>
///   <item>nothing defined inside may be read outside except the header counter, whose final
///   value is determined by the same constant progression and exact trip count used to prove
///   termination. The substitution is committed only when the entire region can be deleted.</item>
/// </list>
/// <para>
/// A fourth belongs with them and is about the rewire rather than the deletion: the preheader keeps
/// every edge that did not go into the header. It is not always an unconditional branch - a loop
/// <see cref="LoopUnswitch"/> has cloned is entered through a <c>condbr</c> choosing between the two
/// copies - and rewiring by replacing that terminator deletes the OTHER copy along with this one.
/// </para>
/// <para>
/// <b>Gated on <c>$OPTIMIZE SPEED</c>.</b> A DOS-era delay loop is precisely this shape written on
/// purpose: <c>FOR i = 1 TO 30000 / NEXT</c> has no effect the IR can see and every effect the author
/// wanted. Source-empty loop headers therefore carry provenance from the AST: those waits remain
/// under every objective. A computation loop emptied by other optimizations has no such tag and
/// remains eligible for deletion under SPEED.
/// </para>
/// </summary>
public static class DeadLoopElimination {

  /// <summary>Deletes what it can in <paramref name="fn"/>; returns how many loops went.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;                                    // control can arrive where the CFG does not say

    var deleted = 0;
    foreach (var header in fn.Blocks.ToList())
      if (header.Parent is not null && TryDelete(fn, header))
        ++deleted;
    return deleted;
  }

  private static bool TryDelete(IrFunction fn, IrBasicBlock header) {
    if (CountedLoop.Match(fn, header) is not { } loop || !loop.RunsItsFullCount(fn))
      return false;
    var (_, preheader, _, exit, region, _, counter, _) = loop;
    if (!TryExitValue(loop, out var finalCounter))
      return false;
    if (region.Any(block => block.IsSourceEmptyLoopHeader))
      return false; // Includes a delay nested inside a computation loop.

    // The preheader is rewired to reach the exit directly, and only the edges that went into the
    // header may move: it can perfectly well end in a CONDITIONAL branch, which is exactly what
    // LoopUnswitch leaves behind, and a rewire that replaced the terminator outright would drop the
    // other clone on the floor. It cost a silent miscompile to learn - the same one LoopUnroll cost -
    // and here it was worse than a wrong answer: an $ERROR OVERFLOW loop unswitches into a trapping
    // copy and an empty one, this pass deleted the empty copy AND the branch that chose between them,
    // and the program that had to raise Error 6 ran to completion.
    var entryBranch = preheader.Terminator;
    if (entryBranch is not (IrBr or IrCondBr))
      return false;                                // a switch preheader: not a shape this rewires
    // and the exit must not already be reachable from the preheader, in one step or none: after the
    // rewire that block would enter the exit twice, and a phi there has room for one value per
    // predecessor - which of the two it should carry is a question this pass cannot answer
    if (ReferenceEquals(preheader, exit) || entryBranch.Successors.Any(s => ReferenceEquals(s, exit)))
      return false;

    // nothing may jump into the middle of the region: the loop is deleted as a unit, and a block
    // outside it that branches to a block inside would be left pointing at nothing
    foreach (var block in fn.Blocks)
      if (!region.Contains(block) && block.Terminator is { } terminator)
        foreach (var successor in terminator.Successors)
          if (region.Contains(successor) && !ReferenceEquals(successor, header))
            return false;

    // ...and nothing may LEAVE it except by the one door the rewire reopens - the header's exit edge,
    // which becomes the preheader's. Two shapes break that, and the corpus contains neither:
    //
    // * a block inside that RETURNS. `EXIT SUB` / `EXIT FUNCTION` written inside the loop lowers to a
    //   `ret` in the middle of the region, and `CollectRegion` absorbs it happily because a `ret` has
    //   no successors to walk. Deleting the region deletes the early return with it, so a procedure
    //   that had to leave on the first iteration ran on to its final PRINT instead.
    // * a block inside that branches straight to the EXIT - which is what `EXIT LOOP` is. That edge is
    //   a second predecessor of the exit block, and the rewire below only renames the HEADER's
    //   incoming in the exit's phis: the break's incoming is left naming a block that no longer
    //   exists, and the value the exit reads is whichever one the phi still holds.
    //
    // A terminator is otherwise not an effect - the branching is exactly what is being deleted - which
    // is why this is a reachability rule rather than a row in HasEffect.
    foreach (var block in region) {
      if (block.Terminator is not { } leaving || leaving is IrRet or IrUnreachable)
        return false;
      if (ReferenceEquals(block, header))
        continue;                                  // the header's exit edge IS the door
      foreach (var successor in leaving.Successors)
        if (!region.Contains(successor))
          return false;
    }

    if (HasInternalCycle(loop))
      return false;

    foreach (var block in region)
      foreach (var instruction in block.Instructions) {
        if (HasEffect(instruction))
          return false;
        foreach (var user in instruction.Users)
          if (user.Parent is { } where && !region.Contains(where) && !ReferenceEquals(instruction, counter))
            return false;                          // an uncomputed live-out value
      }

    // Only the header counter has its exact exit value proved; replace external uses, not the recurrence.
    foreach (var user in counter.Users.ToArray())
      if (user.Parent is { } where && !region.Contains(where))
        user.ReplaceOperand(counter, finalCounter);

    // the exit used to be reached from the header's false edge; now it is reached from the preheader
    Retarget(preheader, header, exit);
    foreach (var phi in exit.Instructions.OfType<IrPhi>())
      phi.RenameIncomingBlock(header, preheader);
    foreach (var block in region)
      fn.RemoveBlock(block);
    return true;
  }

  /// <summary>Derives the first failing header-test value from the matched progression.</summary>
  private static bool TryExitValue(CountedLoop loop, out IrConstantInt value) {
    value = null!;
    var type = loop.Counter.Type;
    if (type.Bits is not (8 or 16 or 32 or 64)
        || !loop.TryConstantProgression(out var start, out var step)
        || loop.Test.Rhs is not IrConstantInt limit
        || !Equals(limit.Type, type)
        || CountedLoop.Truncate(type, start.Value) != start.Value
        || CountedLoop.Truncate(type, limit.Value) != limit.Value)
      return false; // The historical trip simulation compares sign-extended constants.

    value = new IrConstantInt(type, CountedLoop.Truncate(type, unchecked(start.Value + step.Value * loop.Trips)));
    return true;
  }

  /// <summary>
  /// A finite counter does not prove that the body reaches its latch. Topologically remove the
  /// counted back edge and require the remaining region to be acyclic.
  /// </summary>
  private static bool HasInternalCycle(CountedLoop loop) {
    var incoming = loop.Region.ToDictionary(block => block, _ => 0);
    foreach (var block in loop.Region)
      foreach (var successor in block.Successors)
        if (!ReferenceEquals(successor, loop.Header) && incoming.ContainsKey(successor))
          ++incoming[successor];

    var ready = new Queue<IrBasicBlock>(incoming.Where(pair => pair.Value == 0).Select(pair => pair.Key));
    var visited = 0;
    while (ready.TryDequeue(out var block)) {
      ++visited;
      foreach (var successor in block.Successors)
        if (!ReferenceEquals(successor, loop.Header) && incoming.ContainsKey(successor) && --incoming[successor] == 0)
          ready.Enqueue(successor);
    }

    return visited != loop.Region.Count;
  }

  /// <summary>
  /// Whether an instruction does something the program could notice. A terminator is not an effect -
  /// the branching is what is being deleted - but everything <see cref="Dce"/> refuses to remove is.
  /// </summary>
  private static bool HasEffect(IrInstruction instruction)
    => !IrEffects.ForInstruction(instruction).CanDiscard;

  /// <summary>
  /// Sends every edge <paramref name="block"/> has into <paramref name="header"/> to
  /// <paramref name="target"/> instead, and leaves the edges that went anywhere else exactly where
  /// they were - the branch is EDITED, never replaced.
  /// </summary>
  private static void Retarget(IrBasicBlock block, IrBasicBlock header, IrBasicBlock target) {
    switch (block.Terminator) {
      case IrBr br:
        br.Target = target;
        break;
      case IrCondBr conditional:
        if (ReferenceEquals(conditional.IfTrue, header))
          conditional.IfTrue = target;
        if (ReferenceEquals(conditional.IfFalse, header))
          conditional.IfFalse = target;
        break;
    }
  }
}
