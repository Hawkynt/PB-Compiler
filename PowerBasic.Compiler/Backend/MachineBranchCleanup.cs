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
    var made = SplitColdBlocksCore(function, function.LayoutEdgeProbabilities);
    made += ThreadJumpOnlyBlocks(function);
    made += InvertConditionalArms(function);
    made += OutlineColdReturns(function);
    made += PlaceJumpTargets(function);
    made += SplitColdBlocksCore(function, function.LayoutEdgeProbabilities);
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
          || !IsColderReturn(function, cold, hot)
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

  private static bool IsColderReturn(X86MachineFunction function, MBlock cold, MBlock hot) {
    if (cold.ExecutionCount is { } coldCount && hot.ExecutionCount is { } hotCount)
      return coldCount < hotCount;
    if (cold.ExecutionCount.HasValue || hot.ExecutionCount.HasValue)
      return false;
    return OutlinesUnprofiledReturns(function)
      && (!IsReturnBlock(hot) || cold.Instructions.Count < hot.Instructions.Count);
  }

  /// <summary>
  /// O0094 and O0369 disagree only about an unprofiled short returning arm. SIZE keeps O0094's
  /// static placement beside its branch, which drops the closing jump; SPEED lets O0369 treat the
  /// early return as cold and move it to the function's end. Measured counts decide both the same way.
  /// </summary>
  private static bool OutlinesUnprofiledReturns(X86MachineFunction function) => function.PrefersSpeedLayout;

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
        || !PreferSecondArm(function, first, second, secondSize, secondReturns))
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

  private static bool PreferSecondArm(X86MachineFunction function, MBlock first, MBlock second,
      int secondSize, bool secondReturns) {
    if (first.ExecutionCount is { } firstCount && second.ExecutionCount is { } secondCount
        && firstCount != secondCount)
      return secondCount > firstCount;
    if (secondReturns && OutlinesUnprofiledReturns(function))
      return false;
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
      if (FallsThrough(function.Blocks[end]) || (b >= at && b <= end)
          || function.Blocks.Skip(at).Take(end - at + 1).Any(block => block.IsCold != from.IsCold))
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

  /// <summary>O0105: move exclusive diagnostic/error arms behind the hot body.</summary>
  public static int SplitColdBlocks(X86MachineFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    return SplitColdBlocksCore(function, null);
  }

  /// <summary>
  /// Move exclusive cold arms identified by normalized edge probabilities, without guessing
  /// missing estimates. Branch encodings are chosen after placement by the assembler.
  /// </summary>
  public static int SplitColdBlocks(X86MachineFunction function,
    IReadOnlyDictionary<(string Source, string Target), double> edgeProbabilities) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(edgeProbabilities);
    return SplitColdBlocksCore(function, edgeProbabilities);
  }

  private static int SplitColdBlocksCore(X86MachineFunction function,
    IReadOnlyDictionary<(string Source, string Target), double>? probabilities) {
    if (function.Blocks.Count < 3 || probabilities is { Count: 0 } || function.AllInstructions.Any(instr =>
          instr.Opcode is MOpcode.InlineAsm or MOpcode.JmpIndirect
          || instr.Operands.Any(operand => operand is MOperand.BlockOffset or MOperand.BlockAddressTable)))
      return 0;

    var blocks = function.Blocks;
    var byLabel = blocks.ToDictionary(block => block.Label, StringComparer.Ordinal);
    var incoming = blocks.SelectMany(block => block.Successors.Distinct().Select(label => (label, block)))
      .ToLookup(edge => edge.label, edge => edge.block, StringComparer.Ordinal);
    var positions = blocks.Select((block, index) => (block, index)).ToDictionary(x => x.block, x => x.index);
    var nonBranchReferences = function.AllInstructions.Where(instr => instr.Opcode is not (MOpcode.Jmp or MOpcode.Jcc))
      .SelectMany(instr => instr.Operands.OfType<MOperand.LabelRef>()).Select(label => label.Name)
      .ToHashSet(StringComparer.Ordinal);
    var heads = new Dictionary<MBlock, (MBlock Guard, MBlock Hot)>();
    var coldBlocks = blocks.Where(block => block.IsCold).ToHashSet();
    foreach (var guard in blocks) {
      if (coldBlocks.Contains(guard) || guard.Successors is not [var first, var second] || first == second
          || !byLabel.TryGetValue(first, out var a) || !byLabel.TryGetValue(second, out var b))
        continue;
      var (aCold, bCold) = probabilities is null
        ? (false, false)
        : EstimateColdEdges(probabilities, guard.Label, first, second);
      if (probabilities is not null && aCold == bCold)
        continue;
      List<MBlock> armA = probabilities is null || aCold ? CollectArm(function, guard, a, b, byLabel, incoming, positions, nonBranchReferences) : [];
      List<MBlock> armB = probabilities is null || bCold ? CollectArm(function, guard, b, a, byLabel, incoming, positions, nonBranchReferences) : [];
      if (probabilities is null) {
        aCold = IsDiagnosticArm(a) || armA.Any(IsDiagnosticArm);
        bCold = IsDiagnosticArm(b) || armB.Any(IsDiagnosticArm);
      }
      if (aCold == bCold)
        continue;
      var cold = aCold ? a : b;
      var hot = aCold ? b : a;
      var region = aCold ? armA : armB;
      if (region.Count == 0 || coldBlocks.Contains(guard) || coldBlocks.Contains(hot)
          || region.Any(coldBlocks.Contains) || !IsConditionalGuard(guard, cold, hot, blocks))
        continue;
      heads.Add(cold, (guard, hot));
      coldBlocks.UnionWith(region);
    }

    var lastHot = blocks.FindLastIndex(block => !coldBlocks.Contains(block));
    var moved = blocks.Take(lastHot + 1).Count(coldBlocks.Contains);
    if (coldBlocks.Count == 0)
      return 0;
    List<MBlock> order = [.. blocks.Where(block => !coldBlocks.Contains(block)), .. blocks.Where(coldBlocks.Contains)];
    if (!TryPreserveFallthroughs(blocks, order, heads, coldBlocks))
      return 0;
    foreach (var block in coldBlocks)
      block.IsCold = true;
    if (moved != 0) {
      blocks.Clear();
      blocks.AddRange(order);
    }
    return moved;
  }

  private static List<MBlock> CollectArm(X86MachineFunction function, MBlock guard, MBlock start, MBlock other,
    Dictionary<string, MBlock> byLabel, ILookup<string, MBlock> incoming, Dictionary<MBlock, int> positions,
    HashSet<string> nonBranchReferences) {
    var hot = Reachable(other, guard, byLabel);
    var region = Reachable(start, guard, byLabel);
    region.ExceptWith(hot);
    region.RemoveWhere(block => positions[block] <= positions[guard]
      || nonBranchReferences.Contains(block.Label)
      || (FallsThrough(block) && (positions[block] + 1 >= function.Blocks.Count
        || !block.Successors.Contains(function.Blocks[positions[block] + 1].Label))));

    // Remove shared or externally entered islands to a fixpoint. Internal joins are allowed,
    // but no edge from outside the region may enter except guard -> start.
    for (var changed = true; changed;)
      changed = region.RemoveWhere(block => incoming[block.Label].Any(pred =>
        !region.Contains(pred) && !(ReferenceEquals(block, start) && ReferenceEquals(pred, guard)))) != 0;

    if (!region.Contains(start) || region.Any(block => block.Successors.Contains(guard.Label)))
      return [];
    var connected = Reachable(start, guard, byLabel, region);
    return function.Blocks.Where(connected.Contains).ToList();
  }

  private static HashSet<MBlock> Reachable(MBlock start, MBlock stop,
    Dictionary<string, MBlock> byLabel, HashSet<MBlock>? allowed = null) {
    var reached = new HashSet<MBlock>();
    var pending = new Stack<MBlock>();
    pending.Push(start);
    while (pending.TryPop(out var block)) {
      if (ReferenceEquals(block, stop) || (allowed is not null && !allowed.Contains(block)) || !reached.Add(block))
        continue;
      foreach (var successor in block.Successors)
        if (byLabel.TryGetValue(successor, out var next))
          pending.Push(next);
    }
    return reached;
  }

  private static (bool, bool) EstimateColdEdges(
    IReadOnlyDictionary<(string Source, string Target), double> probabilities, string guard, string a, string b) {
    if (!probabilities.TryGetValue((guard, a), out var p) || !probabilities.TryGetValue((guard, b), out var q)
        || !double.IsFinite(p) || !double.IsFinite(q) || p is < 0 or > 1 || q is < 0 or > 1
        || Math.Abs(p + q - 1) > 1e-9)
      return (false, false);
    return (p <= 0.2 && q >= 0.8, q <= 0.2 && p >= 0.8);
  }

  /// <summary>Only known runtime diagnostics are a static cold hint; two such arms are ambiguous.</summary>
  private static bool IsDiagnosticArm(MBlock block)
    => block.Instructions.Any(instr => instr is { Opcode: MOpcode.Call, Operands: [MOperand.LabelRef { Name:
      "rt_raise" or "rt_exit" or "rt_print_str" or "rt_str_print" or "rt_str_print_view"
      or "rt_print_i16" or "rt_print_i32" or "rt_print_i64" or "rt_print_f32" or "rt_print_f64" }] });

  private static bool IsConditionalGuard(MBlock guard, MBlock cold, MBlock hot, List<MBlock> blocks) {
    if (guard.Instructions is [.., { Opcode: MOpcode.Jcc, Condition: not null,
          Operands: [MOperand.LabelRef taken] },
          { Opcode: MOpcode.Jmp, Condition: null, Operands: [MOperand.LabelRef other] }])
      return (taken.Name == cold.Label && other.Name == hot.Label)
        || (taken.Name == hot.Label && other.Name == cold.Label);
    if (guard.Instructions is not [.., { Opcode: MOpcode.Jcc, Condition: not null,
          Operands: [MOperand.LabelRef target] }])
      return false;
    var next = blocks.IndexOf(guard) + 1;
    return next < blocks.Count
      && ((target.Name == cold.Label && ReferenceEquals(blocks[next], hot))
        || (target.Name == hot.Label && ReferenceEquals(blocks[next], cold)));
  }

  private static bool TryPreserveFallthroughs(List<MBlock> blocks, List<MBlock> order,
    Dictionary<MBlock, (MBlock Guard, MBlock Hot)> heads, HashSet<MBlock> coldBlocks) {
    var positions = order.Select((block, index) => (block, index)).ToDictionary(x => x.block, x => x.index);
    var rewrites = new List<(MBlock Block, MInstr Branch)>();
    var coldJumps = new List<(MBlock Block, MInstr Branch)>();
    for (var i = 0; i < blocks.Count; ++i) {
      var block = blocks[i];
      if (!FallsThrough(block))
        continue;
      var oldNext = i + 1 < blocks.Count ? blocks[i + 1] : null;
      var nextIndex = positions[block] + 1;
      var newNext = nextIndex < order.Count ? order[nextIndex] : null;
      if (ReferenceEquals(oldNext, newNext))
        continue;
      if (coldBlocks.Contains(block) && oldNext is not null && block.Successors.Contains(oldNext.Label)) {
        coldJumps.Add((block, new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(oldNext.Label)], MInstrEffect.None)));
        continue;
      }
      // Only invert a guard whose formerly cold fallthrough is replaced by its taken hot edge.
      // Delay all mutations until every fallthrough has been checked.
      if (oldNext is null || newNext is null || !heads.TryGetValue(oldNext, out var head)
          || !ReferenceEquals(head.Guard, block) || !ReferenceEquals(head.Hot, newNext)
          || block.Instructions is not [.., { Opcode: MOpcode.Jcc, Condition: { } condition } branch]
          || branch.Operands is not [MOperand.LabelRef target] || target.Name != newNext.Label)
        return false;
      rewrites.Add((block, new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(oldNext.Label)],
        branch.Effect, Inverted(condition), branch.Clobbers)));
    }
    foreach (var (block, branch) in rewrites)
      block.Instructions[^1] = branch;
    foreach (var (block, branch) in coldJumps)
      block.Instructions.Add(branch);
    return true;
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
