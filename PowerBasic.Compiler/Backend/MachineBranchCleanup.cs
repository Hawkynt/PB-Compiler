namespace PowerBasic.Compiler.Backend;

/// <summary>
/// The branch rewrites that follow from the block ORDER - the order the emitter lays blocks out in,
/// and so the order their labels land in. None can be done during instruction selection proper,
/// where a block's neighbour is not yet known, and some only become possible after allocation: a
/// block that held nothing but a phi copy is left holding a bare <c>JMP</c> once the coalescer has
/// merged the copy away.
/// </summary>
public static class MachineBranchCleanup {

  /// <summary>Threads jump-only blocks, places preferred arms and straightens the resulting layout.</summary>
  public static int Run(X86MachineFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    var made = ThreadJumpOnlyBlocks(function);
    made += InvertConditionalArms(function);
    made += PlaceJumpTargets(function);
    made += StraightenBranches(function);
    return made;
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
      var body = function.Blocks[b].Instructions;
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
  /// O0094: put the preferred arm first in a local diamond. A returning second arm can be moved
  /// ahead of the continuing arm, which then falls into the join without its closing jump.
  /// If both arms continue, the jump must move with the fallthrough decision, not disappear.
  /// </summary>
  private static int InvertConditionalArms(X86MachineFunction function) {
    if (function.Blocks.Count < 4 || function.AllInstructions.Any(i => i.Opcode == MOpcode.InlineAsm))
      return 0;
    var made = 0;
    for (var b = 0; b + 3 < function.Blocks.Count; ++b)
      if (TryInvertArms(function, b))
        ++made;
    return made;
  }

  private static bool TryInvertArms(X86MachineFunction function, int index) {
    var entry = function.Blocks[index];
    var first = function.Blocks[index + 1];
    var second = function.Blocks[index + 2];
    var join = function.Blocks[index + 3];
    var branchIndex = entry.Instructions.Count - 1;
    if (JumpsTo(entry, first.Label))
      --branchIndex; // the explicit fallthrough may not have been straightened yet
    if (branchIndex < 0
        || entry.Instructions[branchIndex] is not { Opcode: MOpcode.Jcc, Condition: { } condition } branch
        || branch.Operands is not [MOperand.LabelRef { Name: var taken }] || taken != second.Label
        || entry.Instructions.Take(branchIndex).Any(i => i.IsTerminator)
        || entry.Successors.Count != 2 || !entry.Successors.Contains(first.Label)
        || !entry.Successors.Contains(second.Label)
        || first.Successors is not [var continuation] || continuation != join.Label
        || !JumpsTo(first, join.Label)
        || first.Instructions.Take(first.Instructions.Count - 1).Any(i => i.IsTerminator))
      return false;

    var secondJumps = JumpsTo(second, join.Label);
    var secondReturns = second.Instructions is [.., { Opcode: MOpcode.Ret }] && second.Successors.Count == 0;
    if (!secondReturns && (second.Successors is not [var next] || next != join.Label
        || (!secondJumps && !FallsThrough(second))))
      return false;
    var secondSize = second.Instructions.Count - (secondJumps ? 1 : 0);
    if (second.Instructions.Take(secondSize - (secondReturns ? 1 : 0)).Any(i => i.IsTerminator)
        || !PreferSecondArm(first, second, secondSize, secondReturns))
      return false;

    // The local counts describe the two edges only when the arms are private to this condition.
    // Also rule out code addresses and direct branch references that a successor list might omit.
    if (NamedOutsideBranches(function, first.Label) || NamedOutsideBranches(function, second.Label)
        || function.Blocks.Any(block => block != entry && (ReferencesArm(block, first.Label)
          || ReferencesArm(block, second.Label))))
      return false;

    entry.Instructions[branchIndex] = new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(first.Label)],
      branch.Effect, Inverted(condition), branch.Clobbers);
    if (branchIndex + 1 < entry.Instructions.Count)
      entry.Instructions.RemoveAt(branchIndex + 1);
    first.Instructions.RemoveAt(first.Instructions.Count - 1);
    if (!secondReturns && !secondJumps)
      second.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(join.Label)], MInstrEffect.None));
    function.Blocks[index + 1] = second;
    function.Blocks[index + 2] = first;
    return true;
  }

  private static bool JumpsTo(MBlock block, string label)
    => block.Instructions is [.., { Opcode: MOpcode.Jmp, Condition: null } jump]
       && jump.Operands is [MOperand.LabelRef reference] && reference.Name == label;

  private static bool ReferencesArm(MBlock block, string label)
    => block.Successors.Contains(label) || block.Instructions.Any(i => (i.Opcode is MOpcode.Jmp or MOpcode.Jcc)
       && i.Operands is [MOperand.LabelRef reference] && reference.Name == label);

  private static bool PreferSecondArm(MBlock first, MBlock second, int secondSize, bool secondReturns) {
    if (first.ExecutionCount is { } firstCount && second.ExecutionCount is { } secondCount
        && firstCount != secondCount)
      return secondCount > firstCount;
    var firstSize = first.Instructions.Count - 1;
    return secondSize < firstSize || (secondReturns && secondSize == firstSize);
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
      function.Blocks.RemoveRange(at, run.Count);
      var insertAt = function.Blocks.IndexOf(from) + 1;
      function.Blocks.InsertRange(insertAt, run);
      ++made;
    }
    return made;
  }

  /// <summary>Whether control reaches the next block in layout order by running off the end of this one.</summary>
  private static bool FallsThrough(MBlock block)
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
