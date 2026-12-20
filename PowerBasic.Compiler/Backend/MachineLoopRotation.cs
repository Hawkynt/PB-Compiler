namespace PowerBasic.Compiler.Backend;

/// <summary>
/// Rotates pre-tested machine loops under the SPEED objective. Keep the entry guard and repeat its
/// ordered test at the latch, sending the next iteration directly to the body.
/// </summary>
public static class MachineLoopRotation {

  private const int _MAX_GUARD_BLOCKS = 12;

  /// <summary>Rotates every conservative single-latch match and returns the number changed.</summary>
  public static int Run(X86MachineFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    if (function.AllInstructions.Any(instruction => instruction.Opcode == MOpcode.InlineAsm))
      return 0;

    var changed = 0;
    GraphComponents<string>? cycles = null;
    foreach (var header in function.Blocks.ToList()) {
      if (!IsCompareGuard(header))
        continue;
      // A latch jumps back to a header that reaches it, so the header lies on a cycle. Asking first
      // spares the walk from every other compare block, which on a chain of IFs ran to the end of the
      // function and rebuilt the label map each time. Only a rotation changes the graph.
      cycles ??= Cycles(function);
      if (!cycles.OnCycle(header.Label))
        continue;

      var blocks = function.Blocks.ToDictionary(block => block.Label, StringComparer.Ordinal);
      var predecessors = Predecessors(function, header);
      if (predecessors.Count != 2)
        continue;
      var latches = predecessors.Where(block => block.Successors.Count == 1
        && EndsWithJumpTo(block, header.Label)
        && header.Successors.Any(target => Reaches(blocks, target, block.Label, header.Label))).ToList();
      if (latches.Count != 1)
        continue;

      var latch = latches[0];
      var guard = CollectGuard(function, blocks, header, latch);
      var labels = guard.Select(block => block.Label).ToHashSet(StringComparer.Ordinal);
      var targets = guard.SelectMany(block => block.Successors).Where(target => !labels.Contains(target))
        .Distinct(StringComparer.Ordinal).ToList();
      if (targets.Count != 2 || targets.Any(target => !blocks.ContainsKey(target))
          || targets.Count(target => Reaches(blocks, target, latch.Label, header.Label)) != 1)
        continue;

      // The repeated target moves from the original guard to the body entry.
      if (header.LoopAlignmentPreference is { } preferAlignment) {
        var body = targets.Single(target => Reaches(blocks, target, latch.Label, header.Label));
        blocks[body].MergeLoopAlignmentPreference(preferAlignment);
      }
      DuplicateGuard(function, header, latch, guard);
      if (header.SuppressLoopAlignment) {
        var loopTop = targets.Single(target => Reaches(blocks, target, latch.Label, header.Label));
        blocks[loopTop].SuppressLoopAlignment = true;
      }
      ++changed;
      cycles = null;
    }
    return changed;
  }

  private static GraphComponents<string> Cycles(X86MachineFunction function) {
    var blocks = function.Blocks.ToDictionary(block => block.Label, StringComparer.Ordinal);
    return new(blocks.Keys,
      label => blocks.TryGetValue(label, out var block) ? block.Successors : [], StringComparer.Ordinal);
  }

  private static List<MBlock> Predecessors(X86MachineFunction function, MBlock block)
    => function.Blocks.Where(candidate => candidate.Successors.Contains(block.Label, StringComparer.Ordinal)).ToList();

  private static List<MBlock> CollectGuard(X86MachineFunction function, Dictionary<string, MBlock> blocks,
      MBlock header, MBlock latch) {
    var guard = new List<MBlock> { header };
    var seen = new HashSet<MBlock> { header, latch };
    while (guard.Count < _MAX_GUARD_BLOCKS) {
      // Only expand a successor after ALL its predecessors are in the guard. This admits diamonds
      // used to materialize wide comparisons, but not side entrances or a cyclic test region.
      var next = guard.SelectMany(block => block.Successors).Distinct(StringComparer.Ordinal)
        .Select(target => blocks.GetValueOrDefault(target))
        .FirstOrDefault(block => block is not null && !seen.Contains(block)
          && Reaches(blocks, block.Label, latch.Label, header.Label)
          && (IsCompareGuard(block) || IsBooleanMaterialization(function, block))
          && Predecessors(function, block).All(guard.Contains));
      if (next is null)
        break;
      guard.Add(next);
      seen.Add(next);
    }
    return guard;
  }

  private static bool IsCompareGuard(MBlock block) {
    var instructions = block.Instructions;
    if (instructions.Count < 3 || instructions[^1].Opcode != MOpcode.Jmp)
      return false;
    var at = instructions.Count - 1;
    while (at > 0 && instructions[at - 1].Opcode == MOpcode.Jcc)
      --at;
    if (at == instructions.Count - 1 || at == 0)
      return false;

    // A wide comparison may have several trailing conditional branches consuming the SAME flags.
    // Branches interspersed with computations are not a scheduling-safe machine block.
    var targets = new HashSet<string>(StringComparer.Ordinal);
    foreach (var branch in instructions.Skip(at)) {
      if (branch.Operands is not [MOperand.LabelRef target]
          || (branch.Opcode == MOpcode.Jcc && branch.Condition is null))
        return false;
      targets.Add(target.Name);
    }
    if (targets.Count < 2 || !targets.SetEquals(block.Successors))
      return false;

    return instructions.Take(at).Select(instruction => instruction.Opcode).ToArray() switch {
      [MOpcode.Cmp] => true,
      [MOpcode.Fld, MOpcode.Fcomp, MOpcode.FstswAx, MOpcode.Sahf] => true,
      [MOpcode.Fld, MOpcode.Fld, MOpcode.Fxch, MOpcode.Fcompp, MOpcode.FstswAx, MOpcode.Sahf] => true,
      [MOpcode.Fild, MOpcode.Fild, MOpcode.Fxch, MOpcode.Fcompp, MOpcode.FstswAx, MOpcode.Sahf] => true,
      _ => false,
    };
  }

  private static bool IsBooleanMaterialization(X86MachineFunction function, MBlock block) {
    if (block.Successors is not [var target] || block.Instructions.Count is < 1 or > 2
        || block.Instructions[0] is not { Opcode: MOpcode.Mov,
          Operands: [MOperand.Register { Reg.IsVirtual: true }, MOperand.Immediate { Value: 0 or -1 }] })
      return false;
    if (block.Instructions.Count == 2)
      return EndsWithJumpTo(block, target);
    var index = function.Blocks.IndexOf(block);
    return index >= 0 && index + 1 < function.Blocks.Count && function.Blocks[index + 1].Label == target;
  }

  private static void DuplicateGuard(X86MachineFunction function, MBlock header, MBlock latch,
      List<MBlock> guard) {
    var clones = new Dictionary<string, MBlock>(StringComparer.Ordinal) { [header.Label] = latch };
    var labels = function.Blocks.Select(block => block.Label).ToHashSet(StringComparer.Ordinal);
    foreach (var block in guard.Skip(1)) {
      var index = 0;
      string label;
      do {
        label = $"{block.Label}.rotated{index++}";
      } while (!labels.Add(label));
      var clone = new MBlock(label) { IsColdCaseArm = latch.IsColdCaseArm };
      clones.Add(block.Label, clone);
      var coldStart = latch.IsColdCaseArm ? -1 : function.Blocks.FindIndex(candidate => candidate.IsColdCaseArm);
      if (coldStart < 0)
        function.Blocks.Add(clone);
      else
        function.Blocks.Insert(coldStart, clone);
    }

    string Map(string target) => clones.TryGetValue(target, out var clone) ? clone.Label : target;

    latch.Instructions.RemoveAt(latch.Instructions.Count - 1);
    latch.Successors.Clear();
    foreach (var source in guard) {
      var target = clones[source.Label];
      foreach (var instruction in source.Instructions) {
        var operands = instruction.Opcode is MOpcode.Jcc or MOpcode.Jmp
          ? instruction.Operands.Select(operand => operand is MOperand.LabelRef label
            ? new MOperand.LabelRef(Map(label.Name)) : operand).ToArray()
          : instruction.Operands;
        target.Instructions.Add(new MInstr(instruction.Opcode, operands, instruction.Effect,
          instruction.Condition, instruction.Clobbers));
      }
      target.Successors.AddRange(source.Successors.Select(Map));
      // A cloned materialization block is no longer next to its old fall-through successor.
      if (source.Instructions[^1].Opcode != MOpcode.Jmp)
        target.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(target.Successors.Single())],
          MInstrEffect.None));
    }
  }

  private static bool EndsWithJumpTo(MBlock block, string target)
    => block.Instructions.LastOrDefault() is { Opcode: MOpcode.Jmp, Operands: [MOperand.LabelRef label] }
       && label.Name == target;

  /// <summary>Whether target is reachable without passing through the loop header.</summary>
  private static bool Reaches(Dictionary<string, MBlock> blocks, string start, string target, string header) {
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var pending = new Queue<string>([start]);
    while (pending.TryDequeue(out var label)) {
      if (label == target)
        return true;
      if (label == header || !seen.Add(label) || !blocks.TryGetValue(label, out var block))
        continue;
      foreach (var successor in block.Successors)
        pending.Enqueue(successor);
    }
    return false;
  }
}
