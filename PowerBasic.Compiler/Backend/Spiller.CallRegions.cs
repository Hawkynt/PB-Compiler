namespace PowerBasic.Compiler.Backend;

internal static partial class Spiller {

  /// <summary>
  /// O0264: retain one register per call-free region instead of reloading for every use.
  /// A private spill cell carries the value across calls and CFG edges; the ordinary allocator
  /// still checks the resulting intervals against all physical-register constraints.
  /// </summary>
  internal static bool SplitCallRegionsOne(X86MachineFunction function) {
    if (function.HasOpaqueControlFlow || function.Blocks.Any(_HasUnmodelledTransfer))
      return false;
    var liveness = LivenessAnalysis.Analyze(function);
    var crossing = new HashSet<int>();
    var at = 0;
    foreach (var instruction in function.AllInstructions) {
      if (_IsCallBoundary(instruction))
        foreach (var value in liveness.LiveAfter[at])
          if (liveness.LiveAt[at].Contains(value) && !Mentions(instruction, value))
            crossing.Add(value);
      ++at;
    }
    foreach (var interval in liveness.Intervals
        .Where(i => crossing.Contains(i.VirtualId) && !function.MovedValues.Contains(i.VirtualId))
        .OrderByDescending(i => i.End - i.Start).ThenBy(i => i.VirtualId))
      if (_TrySplitCallRegions(function, interval.VirtualId, liveness))
        return true;
    return false;
  }

  private static bool _IsCallBoundary(MInstr instruction)
    => instruction.Opcode is MOpcode.Call or MOpcode.CallFar && instruction.Clobbers.Count > 0;

  // A branch pair at the end of a block is fine; an early branch would require edge-specific
  // stores. Inline assembly and RESUME may transfer control on edges not represented here.
  private static bool _HasUnmodelledTransfer(MBlock block) {
    var terminated = false;
    foreach (var instruction in block.Instructions) {
      if (instruction.Opcode is MOpcode.InlineAsm or MOpcode.JmpIndirect
          || terminated && !instruction.IsTerminator)
        return true;
      terminated |= instruction.IsTerminator;
    }
    return false;
  }

  private static bool _TrySplitCallRegions(X86MachineFunction function, int value,
      LivenessAnalysis.Liveness liveness) {
    if (function.AllInstructions.Any(i => _IsCallBoundary(i) && Mentions(i, value)))
      return false;
    var size = FindVirtualSize(function, value);
    if (size is not (MRegSize.Byte or MRegSize.Word or MRegSize.Dword))
      return false;

    MOperand cell;
    var argumentIndex = function.ArgumentLoads.FindIndex(a => a.VirtualId == value);
    if (argumentIndex >= 0) {
      if (function.AllInstructions.Any(i => LivenessAnalysis.RegistersOf(i).Writes.Contains(value)))
        return false;
      var argument = function.ArgumentLoads[argumentIndex];
      cell = new MOperand.ParamCell(argument.ArgumentIndex, argument.ByteDelta, size.Value);
      function.ArgumentLoads.RemoveAt(argumentIndex);
    } else {
      if (!TryFindDefinitions(function, value, out var definitions, out var target)
          || target.Size != size || definitions.Any(i => i.Condition is not null || i.IsTerminator))
        return false;
      cell = new MOperand.StackSlot(function.StackSlots.Count, size.Value);
      function.StackSlots.Add(StorageBytes(size.Value));
    }

    var offset = 0;
    foreach (var block in function.Blocks) {
      var rewritten = new List<MInstr>(block.Instructions.Count);
      var start = 0;
      for (var i = 0; i <= block.Instructions.Count; ++i) {
        if (i < block.Instructions.Count && !_IsCallBoundary(block.Instructions[i]))
          continue;
        _RewriteCallRegion(function, block, start, i, offset, value, size.Value, cell, liveness, rewritten);
        if (i < block.Instructions.Count)
          rewritten.Add(block.Instructions[i]);
        start = i + 1;
      }
      offset += block.Instructions.Count;
      block.Instructions.Clear();
      block.Instructions.AddRange(rewritten);
    }
    return true;
  }

  private static void _RewriteCallRegion(X86MachineFunction function, MBlock block, int start, int end,
      int offset, int value, MRegSize size, MOperand cell, LivenessAnalysis.Liveness liveness,
      List<MInstr> rewritten) {
    var first = -1;
    var lastWrite = -1;
    var needsLoad = false;
    for (var i = start; i < end; ++i) {
      var instruction = block.Instructions[i];
      if (!Mentions(instruction, value))
        continue;
      var (reads, writes) = LivenessAnalysis.RegistersOf(instruction);
      if (first < 0) {
        first = i;
        needsLoad = reads.Contains(value);
      }
      if (writes.Contains(value))
        lastWrite = i;
    }
    if (first < 0) {
      for (var i = start; i < end; ++i)
        rewritten.Add(block.Instructions[i]);
      return;
    }

    var fresh = MReg.Virtual(function.VirtualRegisterCount++, size);
    function.MovedValues.Add(fresh.VirtualId);
    var needsStore = lastWrite >= 0 && liveness.LiveAfter[offset + end - 1].Contains(value);
    for (var i = start; i < end; ++i) {
      if (i == first && needsLoad)
        rewritten.Add(Reload(fresh, cell, WithPendingStaging(block, i, [])));
      var instruction = block.Instructions[i];
      rewritten.Add(Mentions(instruction, value) ? ReplaceMentions(instruction, value, fresh) : instruction);
      if (i == lastWrite && needsStore)
        rewritten.Add(new MInstr(MOpcode.Mov, [cell, new MOperand.Register(fresh)],
          new MInstrEffect([], [1], false, false, false, true)));
    }
  }
}
