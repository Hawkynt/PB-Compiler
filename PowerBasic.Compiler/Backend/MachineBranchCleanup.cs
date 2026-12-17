namespace PowerBasic.Compiler.Backend;

/// <summary>
/// The branch rewrites that follow from the block ORDER - the order the emitter lays blocks out in,
/// and so the order their labels land in. None can be done during instruction selection proper,
/// where a block's neighbour is not yet known, and some only become possible after allocation: a
/// block that held nothing but a phi copy is left holding a bare <c>JMP</c> once the coalescer has
/// merged the copy away.
/// </summary>
public static class MachineBranchCleanup {

  /// <summary>Threads jump-only blocks, then straightens what that exposes. Answers the rewrites made.</summary>
  public static int Run(X86MachineFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    var made = ThreadJumpOnlyBlocks(function);
    made += OutlineColdReturns(function);
    made += PlaceJumpTargets(function);
    made += ExceptionHandlerOutlining.Place(function);
    made += StraightenBranches(function);
    return made;
  }

  /// <summary>
  /// O0369 — move an interleaved early return to the function's cold suffix. The continuation
  /// becomes the fall-through without changing the guard's successor set or the return's body.
  /// </summary>
  public static int OutlineColdReturns(X86MachineFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    if (function.Blocks.Count < 3 || FallsThrough(function.Blocks[^1])
        || function.AllInstructions.Any(instruction => instruction.Opcode is
          MOpcode.InlineAsm or MOpcode.JmpIndirect or MOpcode.JmpIndexed))
      return 0;

    var moved = 0;
    for (var index = 0; index + 2 < function.Blocks.Count; ++index) {
      var guard = function.Blocks[index];
      var cold = function.Blocks[index + 1];
      var hot = function.Blocks[index + 2];
      if (guard.Successors.Count != 2 || !guard.Successors.Contains(cold.Label)
          || !guard.Successors.Contains(hot.Label) || !IsReturnBlock(cold)
          || !IsColderReturn(cold, hot)
          || function.Blocks.Count(block => block.Successors.Contains(cold.Label)) != 1
          || NamedOutsideBranches(function, cold.Label))
        continue;

      if (!TryMakeColdBranch(guard, cold.Label, hot.Label))
        continue;

      function.Blocks.RemoveAt(index + 1);
      function.Blocks.Add(cold);
      ++moved;
    }
    return moved;
  }

  private static bool IsReturnBlock(MBlock block)
    => block.Successors.Count == 0 && block.Instructions.LastOrDefault()?.Opcode == MOpcode.Ret
       && !block.Instructions.Take(block.Instructions.Count - 1).Any(instruction => instruction.IsTerminator);

  private static bool IsColderReturn(MBlock cold, MBlock hot) {
    if (cold.ExecutionCount is { } coldCount && hot.ExecutionCount is { } hotCount)
      return coldCount < hotCount;
    if (cold.ExecutionCount.HasValue || hot.ExecutionCount.HasValue)
      return false;
    return !IsReturnBlock(hot) || cold.Instructions.Count < hot.Instructions.Count;
  }

  private static bool TryMakeColdBranch(MBlock guard, string cold, string hot) {
    var body = guard.Instructions;
    if (body.Count == 0)
      return false;
    var branchIndex = body.Count - 1;
    var fallthrough = cold;
    if (body[^1] is { Opcode: MOpcode.Jmp, Condition: null, Operands: [MOperand.LabelRef jump] }) {
      fallthrough = jump.Name;
      --branchIndex;
    }
    if (branchIndex < 0
        || body[branchIndex] is not { Opcode: MOpcode.Jcc, Condition: { } condition,
          Operands: [MOperand.LabelRef target] } branch
        || body.Take(branchIndex).Any(instruction => instruction.IsTerminator))
      return false;
    if (target.Name == hot && fallthrough == cold)
      body[branchIndex] = new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(cold)],
        branch.Effect, Inverted(condition), branch.Clobbers);
    else if (target.Name != cold || fallthrough != hot)
      return false;

    // The branch now names the cold exit explicitly. Its other arm reaches the next block,
    // so an explicit closing jump is redundant even before generic branch straightening.
    if (branchIndex + 1 < body.Count)
      body.RemoveAt(branchIndex + 1);
    return true;
  }

  /// <summary>
  /// A <c>JMP</c> to the block laid out next is the fallthrough and is deleted, and a
  /// <c>Jcc next / JMP away</c> pair is <c>J!cc away</c>. Both leave the successor set alone - the
  /// same two blocks are reachable on the same two conditions.
  ///
  /// <para>
  /// A pair whose two arms are the SAME block is left alone: it is degenerate and not this pass's to
  /// reason about. An ABI-pinned branch is not - a jump writes no register, so its clobber list is a
  /// barrier the pinned sequence's other members carry too; the inverted branch keeps it, and a
  /// deleted one takes nothing with it that the instruction in front of it does not still say.
  /// </para>
  /// </summary>
  public static int StraightenBranches(X86MachineFunction function) {
    var made = 0;
    for (var b = 0; b + 1 < function.Blocks.Count; ++b) {
      var block = function.Blocks[b];
      // Do not turn a hot/cold boundary into an implicit edge that pins the next placement.
      if (block.IsExceptionCold != function.Blocks[b + 1].IsExceptionCold)
        continue;
      var body = block.Instructions;
      var next = function.Blocks[b + 1].Label;

      if (body.Count >= 2
          && body[^1] is { Opcode: MOpcode.Jmp, Condition: null } away
          && away.Operands is [MOperand.LabelRef elsewhere]
          && body[^2] is { Opcode: MOpcode.Jcc, Condition: { } taken } branch
          && branch.Operands is [MOperand.LabelRef whenTaken]
          && whenTaken.Name == next && elsewhere.Name != next) {
        body[^2] = new MInstr(MOpcode.Jcc, [elsewhere], branch.Effect, Inverted(taken), branch.Clobbers);
        body.RemoveAt(body.Count - 1);
        ++made;
      }

      if (body.Count >= 1
          && body[^1] is { Opcode: MOpcode.Jmp, Condition: null } tail
          && tail.Operands is [MOperand.LabelRef fallsInto] && fallsInto.Name == next) {
        body.RemoveAt(body.Count - 1);
        ++made;
      }
    }
    return made;
  }

  /// <summary>
  /// A block holding nothing but <c>JMP X</c> is a detour: every branch to it is retargeted at
  /// <c>X</c>, a predecessor that FALLS into it gets the <c>JMP X</c> itself, and the block goes.
  ///
  /// <para>
  /// It is kept whenever anything else could name its label - a jump table, a block address taken
  /// for an error handler or a GOSUB return, the entry - and the whole pass stands aside for a
  /// function with inline assembly, whose text may jump to a BASIC label by name.
  /// </para>
  /// </summary>
  public static int ThreadJumpOnlyBlocks(X86MachineFunction function) {
    if (function.Blocks.Count < 2 || function.AllInstructions.Any(i => i.Opcode == MOpcode.InlineAsm))
      return 0;
    var made = 0;
    for (var b = 1; b < function.Blocks.Count; ++b) {
      var detour = function.Blocks[b];
      if (detour.Instructions is not [{ Opcode: MOpcode.Jmp, Condition: null } jump]
          || jump.Operands is not [MOperand.LabelRef { Name: var target }]
          || target == detour.Label || NamedOutsideBranches(function, detour.Label))
        continue;

      foreach (var block in function.Blocks) {
        for (var i = 0; i < block.Instructions.Count; ++i)
          if (block.Instructions[i] is { Opcode: MOpcode.Jmp or MOpcode.Jcc } branch
              && branch.Operands is [MOperand.LabelRef { Name: var name }] && name == detour.Label)
            block.Instructions[i] = new MInstr(branch.Opcode, [new MOperand.LabelRef(target)],
              branch.Effect, branch.Condition, branch.Clobbers);
        for (var s = 0; s < block.Successors.Count; ++s)
          if (block.Successors[s] == detour.Label)
            block.Successors[s] = target;
      }

      // A threaded loop entry still carries the original alignment profitability decision.
      if (detour.LoopAlignmentPreference is { } preferAlignment
          && function.Blocks.Find(block => block.Label == target) is { } destination)
        destination.MergeLoopAlignmentPreference(preferAlignment);
      var previous = function.Blocks[b - 1];
      if (FallsThrough(previous))
        previous.Instructions.Add(jump);
      function.Blocks.RemoveAt(b);
      --b;
      ++made;
    }
    return made;
  }

  /// <summary>
  /// A block that ends in <c>JMP T</c>, where nothing falls into <c>T</c>, gets <c>T</c> - and the run
  /// of blocks <c>T</c> falls through - moved to directly after it, so the jump becomes the fallthrough
  /// <see cref="StraightenBranches"/> then deletes.
  ///
  /// <para>
  /// A rotated loop is the shape it is for: the entry jumps over the loop's exit block into the body,
  /// and the latch jumps back to the exit. With the body placed after the entry, both jumps go - the
  /// entry falls into the body and the latch falls into the exit. The entry block stays first, and a
  /// run is only moved as a whole: splitting a fallthrough chain would change where control goes.
  /// </para>
  /// </summary>
  public static int PlaceJumpTargets(X86MachineFunction function) {
    var made = 0;
    for (var b = 0; b < function.Blocks.Count; ++b) {
      var from = function.Blocks[b];
      if (from.Instructions is not [.., { Opcode: MOpcode.Jmp, Condition: null } jump]
          || jump.Operands is not [MOperand.LabelRef { Name: var target }])
        continue;
      var at = function.Blocks.FindIndex(block => block.Label == target);
      if (at <= 0 || at == b + 1 || FallsThrough(function.Blocks[at - 1]))
        continue;
      var end = at;
      while (end < function.Blocks.Count - 1 && FallsThrough(function.Blocks[end]))
        ++end;
      if (FallsThrough(function.Blocks[end]) || (b >= at && b <= end))
        continue;                                // the run ends by falling off the function, or holds the jump itself
      var run = function.Blocks.GetRange(at, end - at + 1);
      if (run.Any(block => block.IsExceptionCold != from.IsExceptionCold))
        continue;
      // A rare dispatch target is deliberately distant. Do not trade that placement away for
      // a fallthrough, or move a shared hot continuation into the cold partition.
      if (run.Any(block => block.IsColdCaseArm != from.IsColdCaseArm))
        continue;
      function.Blocks.RemoveRange(at, run.Count);
      var insertAt = function.Blocks.IndexOf(from) + 1;
      function.Blocks.InsertRange(insertAt, run);
      ++made;
    }
    return made;
  }

  /// <summary>Whether control reaches the next block in layout order by running off the end of this one.</summary>
  internal static bool FallsThrough(MBlock block)
    => block.Instructions.Count == 0
       || block.Instructions[^1] is not ({ Opcode: MOpcode.Jmp, Condition: null }
         or { Opcode: MOpcode.Ret or MOpcode.JmpIndirect or MOpcode.JmpIndexed });

  /// <summary>Whether any operand other than a plain branch target mentions the label.</summary>
  private static bool NamedOutsideBranches(X86MachineFunction function, string label) {
    foreach (var instr in function.AllInstructions) {
      var isBranch = instr.Opcode is MOpcode.Jmp or MOpcode.Jcc;
      foreach (var operand in instr.Operands)
        switch (operand) {
          case MOperand.LabelRef reference when reference.Name == label && !isBranch:
          case MOperand.BlockOffset offset when offset.Block == label:
          case MOperand.BlockAddressTable table when table.Blocks.Contains(label):
            return true;
        }
    }
    return false;
  }

  /// <summary>The condition that is taken exactly where this one is not - the encoding's low bit.</summary>
  private static Asm.Condition Inverted(Asm.Condition condition) => (Asm.Condition)((byte)condition ^ 1);
}
