namespace PowerBasic.Compiler.Backend;

/// <summary>
/// O0348/O0349 — conservative x87 expression-stack scheduling and value retention after instruction
/// selection. Private TBYTE temporaries are stackified whenever the eight-register depth can be
/// proven safe, and a value with several readers may stay resident across basic-block edges when every
/// path admits the same x87 stack state. For adjacent pure x87 subtrees, O0348 also chooses the
/// lower-pressure evaluation order and inserts FXCH when a non-commutative root needs the original
/// operand order restored.
///
/// <para>
/// Selection deliberately begins from the simple form where every floating SSA result is materialized
/// in its own TBYTE frame slot. A TBYTE spill/reload preserves the x87 value, so removing a private
/// <c>FSTP tmp / FLD tmp</c> pair changes only its location. A SINGLE/DOUBLE store is a semantic
/// rounding point and is never removed.
/// </para>
/// <para>
/// Multi-use retention removes the defining TBYTE store and turns each later reload into the existing
/// assembler's <c>FLD ST(i)</c> form. The resident value stays below ordinary transient expression
/// values, block edges are crossed only with those transients drained, and the final region exits pop
/// the resident copy. Calls, inline assembly, clobbers, inconsistent joins and unmodelled x87 effects
/// veto a candidate rather than guessing.
/// </para>
/// <para>
/// Reordering is deliberately narrower than retention: both subtrees must be contiguous, fully-modelled
/// x87 code with no stores, calls, inline assembly, terminators or physical clobbers. That proves moving
/// the right subtree before the left cannot move a side effect. Unknown x87 stack effects remain a
/// hard barrier.
/// </para>
/// </summary>
public static class X87StackOptimizer {

  private const int _X87_DEPTH = 8;

  private readonly record struct X87Effect(int Required, int Delta);

  private sealed record Candidate(
    MOperand.StackSlot Slot,
    MBlock WriterBlock,
    MInstr Writer,
    IReadOnlyList<(MBlock Block, MInstr Instruction)> Readers);

  private sealed record ResidencyPlan(
    HashSet<MBlock> Blocks,
    Dictionary<MInstr, MInstr?> Rewrites,
    HashSet<MBlock> FlushBlocks);

  private readonly record struct Subtree(int Start, int End, int Peak);

  /// <summary>Stackifies eligible x87 temporaries; returns the number of spill/reload groups removed.</summary>
  public static int Run(X86MachineFunction function) {
    ArgumentNullException.ThrowIfNull(function);

    var residentBlocks = new HashSet<MBlock>();
    var total = RetainLoopValues(function, residentBlocks);
    total += RetainMultiUseValues(function, residentBlocks);
    for (var round = 0; round < 16; ++round) {
      var uses = SlotUses(function);
      var made = 0;
      foreach (var block in function.Blocks) {
        if (residentBlocks.Contains(block))
          continue;
        made += RetainTreeValues(block, uses);
        made += RemoveImmediateReloads(block, uses);
      }
      total += made;
      if (made == 0)
        break;
    }
    return total;
  }

  // A changing phi has two definitions, unlike the immutable values handled by the other pass.
  private static int RetainLoopValues(X86MachineFunction function, HashSet<MBlock> occupied) {
    if (function.Blocks.Count == 0 || function.AllInstructions.Any(i =>
        i.Opcode is MOpcode.InlineAsm or MOpcode.JmpIndirect or MOpcode.JmpIndexed
        || i.Operands.Any(operand => operand is MOperand.BlockOffset)))
      return 0; // the loop proof needs a complete, explicit CFG

    var graph = FlowGraph.Build(function);
    var made = 0;
    var uses = SlotUses(function);
    foreach (var accesses in SlotReferences(function).Values) {
      if (accesses.Any(a => a.Slot is not { Size: MRegSize.Tbyte, Disp: 0 }
          || !IsStoreOf(a.Instruction, a.Slot) && !IsLoadOf(a.Instruction, a.Slot)))
        continue;
      var writers = accesses.Where(a => IsStoreOf(a.Instruction, a.Slot)).ToArray();
      if (writers.Length != 2 || writers[0].Block == writers[1].Block)
        continue;
      foreach (var entry in writers) {
        var update = entry.Equals(writers[0]) ? writers[1] : writers[0];
        if (!TryLoopRegion(graph, function.Blocks, entry.Block, update.Block, out var loop, out var exits)
            || !accesses.Any(a => loop.Contains(a.Block) && IsLoadOf(a.Instruction, a.Slot))
            || accesses.Any(a => a.Block == entry.Block && IsLoadOf(a.Instruction, a.Slot)))
          continue;
        var blocks = new HashSet<MBlock>(loop) { entry.Block };
        blocks.UnionWith(exits);
        if (blocks.Overlaps(occupied)
            || !TryPlanLoop(entry.Block, entry.Instruction, update.Instruction, entry.Slot,
              loop, exits, out var plan))
          continue;
        foreach (var (block, instructions) in plan) {
          block.Instructions.Clear();
          block.Instructions.AddRange(instructions);
        }
        // Adjacent private TBYTE pairs cannot increase the already proved peak depth.
        foreach (var block in loop)
          made += RemoveImmediateReloads(block, uses);
        occupied.UnionWith(blocks);
        ++made;
        break;
      }
    }
    return made;
  }

  private static bool TryLoopRegion(FlowGraph graph, List<MBlock> layout, MBlock entry, MBlock latch,
      out HashSet<MBlock> loop, out HashSet<MBlock> exits) {
    loop = [];
    exits = [];
    if (!graph.Reachable.Contains(entry) || graph.Successors[entry] is not [var header]
        || header == entry || !graph.Successors[latch].Contains(header)
        || !graph.Dominates(entry, header) || !graph.Dominates(header, latch))
      return false;

    // Only the header may be entered from outside, and only through the initializing edge.
    loop = graph.ForwardFrom(header);
    loop.IntersectWith(graph.BackwardFrom([latch]));
    if (loop.Contains(entry))
      return false;
    foreach (var block in loop) {
      if (!graph.Dominates(header, block) || !HasDirectExit(graph, layout, block))
        return false;
      foreach (var predecessor in graph.Predecessors[block])
        if (!loop.Contains(predecessor) && (block != header || predecessor != entry))
          return false;
      foreach (var successor in graph.Successors[block])
        if (!loop.Contains(successor))
          exits.Add(successor);
    }

    if (!HasDirectExit(graph, layout, entry) || exits.Count == 0)
      return false;
    // Inserting a store at an exit is sound only when every incoming edge carries ST(0).
    foreach (var exit in exits)
      foreach (var predecessor in graph.Predecessors[exit])
        if (!loop.Contains(predecessor))
          return false;
    return true;
  }

  private static bool HasDirectExit(FlowGraph graph, List<MBlock> layout, MBlock block) {
    if (graph.Successors[block].Count == 0
        || graph.Successors[block].Count != block.Successors.Distinct(StringComparer.Ordinal).Count())
      return false;
    var targets = new HashSet<string>(StringComparer.Ordinal);
    var closed = false;
    foreach (var instruction in block.Instructions) {
      if (closed)
        return false;
      if (!instruction.IsTerminator) {
        if (targets.Count != 0)
          return false;
        continue;
      }
      if (instruction.Opcode is not (MOpcode.Jmp or MOpcode.Jcc)
          || instruction.Operands is not [MOperand.LabelRef target]
          || !block.Successors.Contains(target.Name))
        return false;
      targets.Add(target.Name);
      closed = instruction is { Opcode: MOpcode.Jmp, Condition: null };
    }
    // Peephole straightens branches before scheduling: an omitted JMP is the layout successor.
    if (!closed) {
      var next = layout.IndexOf(block) + 1;
      if (next >= layout.Count)
        return false;
      targets.Add(layout[next].Label);
    }
    return targets.SetEquals(block.Successors);
  }

  private static bool TryPlanLoop(MBlock entry, MInstr initial, MInstr update, MOperand.StackSlot slot,
      HashSet<MBlock> loop, HashSet<MBlock> exits, out Dictionary<MBlock, List<MInstr>> plan) {
    plan = [];
    if (!TryRewriteLoopBlock(entry, slot, initial, update, false, out var prefix))
      return false;
    plan.Add(entry, prefix);
    foreach (var block in loop) {
      if (!TryRewriteLoopBlock(block, slot, initial, update, true, out var instructions))
        return false;
      plan.Add(block, instructions);
    }
    foreach (var exit in exits)
      plan.Add(exit, [new MInstr(MOpcode.Fstp, [slot], initial.Effect), .. exit.Instructions]);
    return true;
  }

  private static bool TryRewriteLoopBlock(MBlock block, MOperand.StackSlot slot, MInstr initial, MInstr update,
      bool resident, out List<MInstr> replacement) {
    replacement = [];
    var depth = 0;
    foreach (var instruction in block.Instructions) {
      if (instruction.Opcode is MOpcode.Call or MOpcode.CallFar or MOpcode.InlineAsm
          || instruction.Clobbers.Count > 0)
        return false;
      if (instruction.IsTerminator && depth != 0)
        return false;
      if (ReferenceEquals(instruction, initial) || ReferenceEquals(instruction, update)) {
        if (depth != 1 || resident != ReferenceEquals(instruction, update))
          return false;
        if (resident) {
          // ST(0)=next, ST(1)=old. Exchange then discard old; next becomes the new ST(0).
          replacement.Add(Op(MOpcode.Fxch));
          replacement.Add(Op(MOpcode.FstpSt0));
        }
        resident = true;
        depth = 0;
        continue;
      }
      if (IsLoadOf(instruction, slot)) {
        if (!resident || depth + 2 > _X87_DEPTH)
          return false;
        replacement.Add(DuplicateResident(depth));
        ++depth;
        continue;
      }
      if (MOpcodes.UsesX87(instruction.Opcode)) {
        // A narrow transient store must still execute: its rounding is not a spill.
        var effect = instruction is { Opcode: MOpcode.Fstp,
          Operands: [MOperand.StackSlot { Size: MRegSize.Dword or MRegSize.Qword }] }
          ? new X87Effect(1, -1) : StackEffect(instruction);
        if (effect is not { } known || known.Required > depth)
          return false;
        depth += known.Delta;
        if (depth < 0 || depth + (resident ? 1 : 0) > _X87_DEPTH)
          return false;
      }
      replacement.Add(instruction);
    }
    return resident && depth == 0;
  }

  private static int RetainMultiUseValues(X86MachineFunction function, HashSet<MBlock> residentBlocks) {
    if (function.Blocks.Count == 0)
      return 0;

    var graph = FlowGraph.Build(function);
    var made = 0;
    foreach (var candidate in MultiUseCandidates(function).OrderByDescending(c => c.Readers.Count)) {
      if (!TryPlanResidency(graph, candidate, residentBlocks, out var plan))
        continue;

      Apply(plan);
      residentBlocks.UnionWith(plan.Blocks);
      ++made;
    }
    return made;
  }

  private static Dictionary<int, List<(MBlock Block, MInstr Instruction, MOperand.StackSlot Slot)>>
      SlotReferences(X86MachineFunction function) {
    var refs = new Dictionary<int, List<(MBlock Block, MInstr Instruction, MOperand.StackSlot Slot)>>();
    foreach (var block in function.Blocks)
      foreach (var instruction in block.Instructions)
        foreach (var slot in instruction.Operands.OfType<MOperand.StackSlot>())
          (refs.TryGetValue(slot.Index, out var found) ? found : refs[slot.Index] = []).Add((block, instruction, slot));
    return refs;
  }

  private static List<Candidate> MultiUseCandidates(X86MachineFunction function) {
    var refs = SlotReferences(function);
    var result = new List<Candidate>();
    foreach (var accesses in refs.Values) {
      if (accesses.Any(access => access.Slot is not { Size: MRegSize.Tbyte, Disp: 0 }))
        continue;

      var writers = accesses.Where(access => IsStoreOf(access.Instruction, access.Slot)).ToList();
      var readers = accesses.Where(access => IsLoadOf(access.Instruction, access.Slot)).ToList();
      if (writers.Count != 1 || readers.Count == 0 || writers.Count + readers.Count != accesses.Count)
        continue;

      var writer = writers[0];
      if (readers.Count == 1 && ReferenceEquals(readers[0].Block, writer.Block))
        continue; // single-block single-use shapes are cheaper in the existing local stackifier
      result.Add(new Candidate(writer.Slot, writer.Block, writer.Instruction,
        readers.Select(reader => (reader.Block, reader.Instruction)).ToList()));
    }
    return result;
  }

  private static bool TryPlanResidency(FlowGraph graph, Candidate candidate, HashSet<MBlock> occupied,
      out ResidencyPlan plan) {
    plan = null!;
    var writerIndex = candidate.WriterBlock.Instructions.IndexOf(candidate.Writer);
    if (writerIndex < 0 || !graph.Reachable.Contains(candidate.WriterBlock))
      return false;
    if (candidate.Readers.Any(reader => !graph.Reachable.Contains(reader.Block)
        || !graph.Dominates(candidate.WriterBlock, reader.Block)
        || ReferenceEquals(reader.Block, candidate.WriterBlock)
          && reader.Block.Instructions.IndexOf(reader.Instruction) < writerIndex))
      return false;

    var region = RegionBetween(graph, candidate.WriterBlock, candidate.Readers.Select(reader => reader.Block));
    if (!CloseRegion(graph, candidate.WriterBlock, region) || region.Overlaps(occupied))
      return false;

    var rewrites = new Dictionary<MInstr, MInstr?>(ReferenceEqualityComparer.Instance) {
      [candidate.Writer] = null,
    };
    var flushBlocks = new HashSet<MBlock>();
    if (!WriterStartsFromEmpty(candidate, writerIndex))
      return false;
    foreach (var block in region)
      if (!PlanActiveBlock(graph, candidate, block, region, writerIndex, rewrites, flushBlocks))
        return false;

    plan = new ResidencyPlan(region, rewrites, flushBlocks);
    return true;
  }

  private static HashSet<MBlock> RegionBetween(FlowGraph graph, MBlock writer, IEnumerable<MBlock> readers) {
    var forward = graph.ForwardFrom(writer);
    var backward = graph.BackwardFrom(readers);
    forward.IntersectWith(backward);
    forward.Add(writer);
    return forward;
  }

  private static bool CloseRegion(FlowGraph graph, MBlock writer, HashSet<MBlock> region) {
    bool changed;
    do {
      changed = false;
      foreach (var block in region.ToArray()) {
        if (!graph.Dominates(writer, block))
          return false;
        if (block != writer)
          foreach (var predecessor in graph.Predecessors[block].Where(graph.Reachable.Contains))
            if (!region.Contains(predecessor)) {
              if (!graph.Dominates(writer, predecessor))
                return false;
              region.Add(predecessor);
              changed = true;
            }

        var successors = graph.Successors[block];
        if (!successors.Any(region.Contains) || successors.All(region.Contains))
          continue;
        foreach (var successor in successors) {
          if (!graph.Dominates(writer, successor))
            return false;
          changed |= region.Add(successor);
        }
      }
      if (graph.Predecessors[writer].Any(region.Contains))
        return false;
    } while (changed);
    return true;
  }

  private static bool WriterStartsFromEmpty(Candidate candidate, int writerIndex) {
    var depth = 0;
    for (var i = 0; i < writerIndex; ++i) {
      var instruction = candidate.WriterBlock.Instructions[i];
      if (instruction.Opcode is MOpcode.Call or MOpcode.CallFar or MOpcode.InlineAsm)
        return false;
      if (!MOpcodes.UsesX87(instruction.Opcode))
        continue;
      if (StackEffect(instruction) is not { } effect || effect.Required > depth)
        return false;
      depth += effect.Delta;
      if (depth is < 0 or > _X87_DEPTH)
        return false;
    }
    return depth == 1;
  }

  private static bool PlanActiveBlock(FlowGraph graph, Candidate candidate, MBlock block, HashSet<MBlock> region,
      int writerIndex, Dictionary<MInstr, MInstr?> rewrites, HashSet<MBlock> flushBlocks) {
    var depth = 0;
    var start = ReferenceEquals(block, candidate.WriterBlock) ? writerIndex + 1 : 0;
    for (var i = start; i < block.Instructions.Count; ++i) {
      var instruction = block.Instructions[i];
      if (IsLoadOf(instruction, candidate.Slot)) {
        if (depth + 2 > _X87_DEPTH)
          return false;
        rewrites[instruction] = DuplicateResident(depth);
        ++depth;
        continue;
      }
      if (instruction.Opcode is MOpcode.Call or MOpcode.CallFar or MOpcode.InlineAsm || instruction.Clobbers.Count > 0)
        return false;
      if (!MOpcodes.UsesX87(instruction.Opcode))
        continue;
      if (StackEffect(instruction) is not { } effect || effect.Required > depth)
        return false;
      depth += effect.Delta;
      if (depth is < 0 or >= _X87_DEPTH)
        return false;
    }
    if (depth != 0)
      return false;

    if (!graph.Successors[block].Any(region.Contains))
      flushBlocks.Add(block);
    return true;
  }

  private static MInstr DuplicateResident(int transientDepth)
    => new(MOpcode.FldSt, [new MOperand.Immediate(transientDepth)], MInstrEffect.None);

  private static void Apply(ResidencyPlan plan) {
    foreach (var block in plan.Blocks) {
      var old = block.Instructions.ToArray();
      block.Instructions.Clear();
      var flushed = false;
      foreach (var instruction in old) {
        if (!flushed && plan.FlushBlocks.Contains(block) && instruction.IsTerminator) {
          block.Instructions.Add(Op(MOpcode.FstpSt0));
          flushed = true;
        }
        if (!plan.Rewrites.TryGetValue(instruction, out var replacement))
          block.Instructions.Add(instruction);
        else if (replacement is not null)
          block.Instructions.Add(replacement);
      }
      if (plan.FlushBlocks.Contains(block) && !flushed)
        block.Instructions.Add(Op(MOpcode.FstpSt0));
    }
  }

  private static MInstr Op(MOpcode opcode) => new(opcode, [], MInstrEffect.None);

  private static Dictionary<int, int> SlotUses(X86MachineFunction function) {
    var uses = new Dictionary<int, int>();
    foreach (var instruction in function.AllInstructions)
      foreach (var operand in instruction.Operands)
        if (operand is MOperand.StackSlot slot)
          uses[slot.Index] = uses.GetValueOrDefault(slot.Index) + 1;
    return uses;
  }

  private static bool SingleUse(MOperand.StackSlot slot, IReadOnlyDictionary<int, int> uses)
    => slot is { Size: MRegSize.Tbyte, Disp: 0 } && uses.GetValueOrDefault(slot.Index) == 2;

  private static int RemoveImmediateReloads(MBlock block, IReadOnlyDictionary<int, int> uses) {
    var made = 0;
    for (var i = 0; i + 1 < block.Instructions.Count; ++i) {
      if (!TryStore(block.Instructions[i], out var stored) || !SingleUse(stored, uses)
          || !TryLoad(block.Instructions[i + 1], out var loaded) || !stored.Equals(loaded))
        continue;
      block.Instructions.RemoveRange(i, 2);
      --i;
      ++made;
    }
    return made;
  }

  /// <summary>
  /// Rewrites the selector shape
  /// <c>left; FSTP A; right; FSTP B; FLD A; FLD B; FopP</c>. The normal form retains A below the
  /// right subtree. If both subtrees are pure and evaluating right first strictly lowers the measured
  /// peak depth, their order is exchanged; FSUBP/FDIVP then receive one FXCH so ST(1)=left and
  /// ST(0)=right at the root.
  /// </summary>
  private static int RetainTreeValues(MBlock block, IReadOnlyDictionary<int, int> uses) {
    var made = 0;
    for (var root = 3; root < block.Instructions.Count; ++root) {
      if (!IsPoppingBinary(block.Instructions[root].Opcode)
          || !TryStore(block.Instructions[root - 3], out var right) || !SingleUse(right, uses)
          || !TryLoad(block.Instructions[root - 2], out var loadedLeft)
          || !TryLoad(block.Instructions[root - 1], out var loadedRight)
          || !right.Equals(loadedRight) || !SingleUse(loadedLeft, uses))
        continue;

      var leftWriter = FindWriter(block, loadedLeft, root - 4);
      if (leftWriter < 0)
        continue;

      var keepLeftFirst = FitsWithOneResident(block, leftWriter + 1, root - 3);
      if (TryProfileSubtree(block, leftWriter, out var left)
          && TryProfileSubtree(block, root - 3, out var profiledRight)
          && profiledRight.Start == leftWriter + 1) {
        var leftFirstPeak = Math.Max(left.Peak, 1 + profiledRight.Peak);
        var rightFirstPeak = Math.Max(profiledRight.Peak, 1 + left.Peak);
        if (rightFirstPeak <= _X87_DEPTH && rightFirstPeak < leftFirstPeak) {
          root = ScheduleRightFirst(block, root, left, profiledRight);
          ++made;
          continue;
        }
      }

      if (!keepLeftFirst)
        continue;

      block.Instructions.RemoveAt(root - 1);
      block.Instructions.RemoveAt(root - 2);
      block.Instructions.RemoveAt(root - 3);
      block.Instructions.RemoveAt(leftWriter);
      root -= 4;
      ++made;
    }
    return made;
  }

  private static int ScheduleRightFirst(MBlock block, int root, Subtree left, Subtree right) {
    var rootInstruction = block.Instructions[root];
    var replacement = new List<MInstr>(
      (right.End - right.Start) + (left.End - left.Start) + (NeedsExchange(rootInstruction.Opcode) ? 2 : 1));
    replacement.AddRange(block.Instructions.GetRange(right.Start, right.End - right.Start));
    replacement.AddRange(block.Instructions.GetRange(left.Start, left.End - left.Start));
    if (NeedsExchange(rootInstruction.Opcode))
      replacement.Add(new MInstr(MOpcode.Fxch, [], MInstrEffect.None));
    replacement.Add(rootInstruction);

    block.Instructions.RemoveRange(left.Start, root - left.Start + 1);
    block.Instructions.InsertRange(left.Start, replacement);
    return left.Start + replacement.Count - 1;
  }

  private static bool TryProfileSubtree(MBlock block, int closingStore, out Subtree subtree) {
    subtree = default;
    var needed = 1;
    var start = -1;

    for (var i = closingStore - 1; i >= 0; --i) {
      var instruction = block.Instructions[i];
      if (!CanReorder(instruction) || StackEffect(instruction) is not { } effect)
        return false;
      needed -= effect.Delta;
      if (needed < 0)
        return false;
      if (needed == 0) {
        start = i;
        break;
      }
    }

    if (start < 0)
      return false;

    var depth = 0;
    var maximum = 0;
    for (var i = start; i < closingStore; ++i) {
      var instruction = block.Instructions[i];
      if (!CanReorder(instruction) || StackEffect(instruction) is not { } effect
          || effect.Required > depth)
        return false;
      depth += effect.Delta;
      maximum = Math.Max(maximum, depth);
      if (maximum > _X87_DEPTH)
        return false;
    }

    if (depth != 1)
      return false;

    subtree = new Subtree(start, closingStore, maximum);
    return true;
  }

  private static bool CanReorder(MInstr instruction)
    => instruction.Opcode is not (MOpcode.Call or MOpcode.CallFar or MOpcode.InlineAsm)
      && !instruction.IsTerminator
      && instruction.Clobbers.Count == 0
      && !instruction.Effect.WritesMemory
      && MOpcodes.UsesX87(instruction.Opcode);

  private static int FindWriter(MBlock block, MOperand.StackSlot slot, int from) {
    for (var i = from; i >= 0; --i) {
      if (TryStore(block.Instructions[i], out var stored) && stored.Equals(slot))
        return i;
      if (block.Instructions[i].Opcode is MOpcode.Call or MOpcode.CallFar or MOpcode.InlineAsm || block.Instructions[i].IsTerminator)
        return -1;
      if (MOpcodes.UsesX87(block.Instructions[i].Opcode) && StackEffect(block.Instructions[i]) is null)
        return -1;
    }
    return -1;
  }

  private static bool FitsWithOneResident(MBlock block, int from, int closingStore) {
    var depth = 0;
    var maximum = 0;
    for (var i = from; i < closingStore; ++i) {
      var instruction = block.Instructions[i];
      if (instruction.Opcode is MOpcode.Call or MOpcode.CallFar or MOpcode.InlineAsm || instruction.IsTerminator
          || instruction.Clobbers.Count > 0)
        return false;
      if (!MOpcodes.UsesX87(instruction.Opcode))
        continue;
      if (StackEffect(instruction) is not { } effect || effect.Required > depth)
        return false;
      depth += effect.Delta;
      maximum = Math.Max(maximum, depth);
      if (maximum + 1 > _X87_DEPTH)
        return false;
    }
    return depth == 1;
  }

  /// <summary>
  /// Stack effects that are safe with an unrelated resident value below the transient expression.
  /// Narrow stores remain deliberately unmodelled because they are semantic rounding boundaries.
  /// </summary>
  private static X87Effect? StackEffect(MInstr instruction) => instruction.Opcode switch {
    MOpcode.Fld or MOpcode.Fild
      or MOpcode.Fld1 or MOpcode.Fldln2 or MOpcode.Fldlg2 or MOpcode.Fldl2e or MOpcode.Fldl2t
      => new(0, +1),
    MOpcode.FldSt when instruction.Operands is [MOperand.Immediate { Value: >= 0 and < _X87_DEPTH } index]
      => new((int)index.Value + 1, +1),
    MOpcode.Fstp when instruction.Operands is [MOperand.StackSlot { Size: MRegSize.Tbyte }]
      => new(1, -1),
    MOpcode.Faddp or MOpcode.Fsubp or MOpcode.Fmulp or MOpcode.Fdivp
      => new(2, -1),
    MOpcode.Fadd or MOpcode.Fsub or MOpcode.Fmul or MOpcode.Fdiv
      or MOpcode.Fiadd or MOpcode.Fisub or MOpcode.Fimul or MOpcode.Fidiv
      or MOpcode.Fsqrt or MOpcode.Fabs or MOpcode.Fchs or MOpcode.Fsin or MOpcode.Fcos
      => new(1, 0),
    // FXCH swaps ST(0) with ST(1), so it needs two transient slots of its own; with only one it would
    // exchange a retained value out from under the region that owns it.
    MOpcode.Fxch => new(2, 0),
    _ => null,
  };

  private static bool IsPoppingBinary(MOpcode opcode)
    => opcode is MOpcode.Faddp or MOpcode.Fsubp or MOpcode.Fmulp or MOpcode.Fdivp;

  private static bool NeedsExchange(MOpcode opcode)
    => opcode is MOpcode.Fsubp or MOpcode.Fdivp;

  private static bool IsStoreOf(MInstr instruction, MOperand.StackSlot slot)
    => TryStore(instruction, out var stored) && stored.Equals(slot);

  private static bool IsLoadOf(MInstr instruction, MOperand.StackSlot slot)
    => TryLoad(instruction, out var loaded) && loaded.Equals(slot);

  private static bool TryStore(MInstr instruction, out MOperand.StackSlot slot) {
    if (instruction is { Opcode: MOpcode.Fstp, Operands: [MOperand.StackSlot candidate] }
        && candidate is { Size: MRegSize.Tbyte, Disp: 0 }) {
      slot = candidate;
      return true;
    }
    slot = null!;
    return false;
  }

  private static bool TryLoad(MInstr instruction, out MOperand.StackSlot slot) {
    if (instruction is { Opcode: MOpcode.Fld, Operands: [MOperand.StackSlot candidate] }
        && candidate is { Size: MRegSize.Tbyte, Disp: 0 }) {
      slot = candidate;
      return true;
    }
    slot = null!;
    return false;
  }

  internal sealed class FlowGraph {

    private readonly Dictionary<MBlock, (int Enter, int Exit)> _dominators;

    public IReadOnlyDictionary<MBlock, List<MBlock>> Successors { get; }
    public IReadOnlyDictionary<MBlock, List<MBlock>> Predecessors { get; }
    public HashSet<MBlock> Reachable { get; }

    private FlowGraph(Dictionary<MBlock, List<MBlock>> successors,
        Dictionary<MBlock, List<MBlock>> predecessors, HashSet<MBlock> reachable,
        Dictionary<MBlock, (int Enter, int Exit)> dominators) {
      this.Successors = successors;
      this.Predecessors = predecessors;
      this.Reachable = reachable;
      this._dominators = dominators;
    }

    public static FlowGraph Build(X86MachineFunction function) {
      var byLabel = function.Blocks.ToDictionary(block => block.Label, StringComparer.Ordinal);
      var successors = function.Blocks.ToDictionary(block => block, _ => new List<MBlock>());
      var predecessors = function.Blocks.ToDictionary(block => block, _ => new List<MBlock>());
      foreach (var block in function.Blocks)
        foreach (var label in block.SuccessorsWithAsmJumps().Distinct(StringComparer.Ordinal))
          if (byLabel.TryGetValue(label, out var successor)) {
            successors[block].Add(successor);
            predecessors[successor].Add(block);
          }

      var reachable = Traverse([function.Blocks[0]], successors);
      var dominators = Dominators(function.Blocks[0], successors, predecessors);
      return new FlowGraph(successors, predecessors, reachable, dominators);
    }

    public bool Dominates(MBlock dominator, MBlock block)
      => this._dominators.TryGetValue(block, out var inner) && this._dominators.TryGetValue(dominator, out var outer)
        && outer.Enter <= inner.Enter && inner.Exit <= outer.Exit;

    public HashSet<MBlock> ForwardFrom(MBlock block) => Traverse([block], this.Successors);

    public HashSet<MBlock> BackwardFrom(IEnumerable<MBlock> blocks) => Traverse(blocks, this.Predecessors);

    private static HashSet<MBlock> Traverse(IEnumerable<MBlock> starts,
        IReadOnlyDictionary<MBlock, List<MBlock>> edges) {
      var result = new HashSet<MBlock>();
      var work = new Queue<MBlock>(starts);
      while (work.TryDequeue(out var block)) {
        if (!result.Add(block))
          continue;
        foreach (var next in edges[block])
          work.Enqueue(next);
      }
      return result;
    }

    /// <summary>
    /// The dominator tree as preorder intervals: <c>d</c> dominates <c>b</c> exactly when <c>b</c>'s
    /// interval nests in <c>d</c>'s. Built with the Cooper-Harvey-Kennedy iteration over reverse
    /// postorder; the relation is the one the per-block dominator SETS described, which cost the square
    /// of the block count to hold and to intersect.
    /// </summary>
    private static Dictionary<MBlock, (int Enter, int Exit)> Dominators(MBlock entry,
        IReadOnlyDictionary<MBlock, List<MBlock>> successors, IReadOnlyDictionary<MBlock, List<MBlock>> predecessors) {
      var postorder = new List<MBlock>();
      var visited = new HashSet<MBlock> { entry };
      var stack = new Stack<(MBlock Block, int Next)>([(entry, 0)]);
      while (stack.TryPop(out var frame)) {
        var edges = successors[frame.Block];
        if (frame.Next < edges.Count) {
          stack.Push((frame.Block, frame.Next + 1));
          if (visited.Add(edges[frame.Next]))
            stack.Push((edges[frame.Next], 0));
          continue;
        }
        postorder.Add(frame.Block);
      }
      var order = new Dictionary<MBlock, int>();
      for (var i = 0; i < postorder.Count; ++i)
        order[postorder[i]] = i;

      var idom = new Dictionary<MBlock, MBlock> { [entry] = entry };
      for (var changed = true; changed;) {
        changed = false;
        for (var i = postorder.Count - 1; i >= 0; --i) {
          var block = postorder[i];
          if (ReferenceEquals(block, entry))
            continue;
          MBlock? next = null;
          foreach (var predecessor in predecessors[block])
            if (idom.ContainsKey(predecessor))
              next = next is null ? predecessor : Intersect(predecessor, next);
          if (next is not null && (!idom.TryGetValue(block, out var current) || !ReferenceEquals(current, next))) {
            idom[block] = next;
            changed = true;
          }
        }
      }

      MBlock Intersect(MBlock a, MBlock b) {
        while (!ReferenceEquals(a, b)) {
          while (order[a] < order[b])
            a = idom[a];
          while (order[b] < order[a])
            b = idom[b];
        }
        return a;
      }

      var children = new Dictionary<MBlock, List<MBlock>>();
      foreach (var (block, parent) in idom)
        if (!ReferenceEquals(block, parent))
          (children.TryGetValue(parent, out var list) ? list : children[parent] = []).Add(block);
      var intervals = new Dictionary<MBlock, (int Enter, int Exit)>();
      var clock = 0;
      var walk = new Stack<(MBlock Block, bool Done)>([(entry, false)]);
      while (walk.TryPop(out var item)) {
        if (item.Done) {
          intervals[item.Block] = (intervals[item.Block].Enter, clock++);
          continue;
        }
        intervals[item.Block] = (clock++, 0);
        walk.Push((item.Block, true));
        foreach (var child in children.GetValueOrDefault(item.Block) ?? [])
          walk.Push((child, false));
      }
      return intervals;
    }
  }
}
