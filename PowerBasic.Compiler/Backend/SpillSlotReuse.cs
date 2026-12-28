using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// Colors compiler-private spill cells after the last instruction rewrite. The interference proof
/// uses machine instructions rather than the virtual registers that spilling has already removed.
/// </summary>
internal static class SpillSlotReuse {

  public static int Run(X86MachineFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    if (!MachineOptimizationState.TryGetFirstSpillSlot(function, out var first)
        || function.StackSlots.Count - first < 2 || function.Blocks.Count == 0)
      return 0;
    if (function.ZeroStartSlots?.Any(slot => slot >= first) == true
        || function.ClosureEnvSlots is { } env && (env.Offset >= first || env.Segment >= first))
      return 0;

    var flow = BuildFlow(function, first);
    if (flow is null)
      return 0;
    var liveIn = ComputeLiveIn(flow);
    var conflicts = Enumerable.Range(0, function.StackSlots.Count).Select(_ => new HashSet<int>()).ToArray();
    for (var b = 0; b < flow.Length; ++b)
      WalkBackward(flow[b], liveIn, b, conflicts);

    // An entry-live cell may depend on the prologue's initialization rather than a machine store.
    // Keep it private for the entire invocation, even if its later uses appear disjoint.
    var colors = Color(function.StackSlots, first, conflicts, liveIn[0]);
    var removed = function.StackSlots.Count - first - colors.Count;
    if (removed == 0)
      return 0;
    Rewrite(function, first, colors);
    return removed;
  }

  private readonly record struct Access(MOpcode Opcode, int Target, int[] Slots, int FullStore);

  private static Access[][]? BuildFlow(X86MachineFunction function, int first) {
    var labels = function.Blocks.Select((block, index) => (block.Label, index))
      .ToDictionary(pair => pair.Label, pair => pair.index, StringComparer.Ordinal);
    var result = new Access[function.Blocks.Count][];
    for (var b = 0; b < result.Length; ++b) {
      var instructions = function.Blocks[b].Instructions;
      var accesses = new Access[instructions.Count];
      for (var i = 0; i < instructions.Count; ++i) {
        var instruction = instructions[i];
        if (instruction.Opcode is MOpcode.InlineAsm or MOpcode.JmpIndirect or MOpcode.JmpIndexed
            || HasOpaqueFrameAddress(instruction))
          return null;
        // A local CALL can enter another block without a new frame; this is not ordinary CFG flow.
        if (instruction.Opcode is MOpcode.Call or MOpcode.CallFar
            && instruction.Operands.OfType<MOperand.LabelRef>().Any(callee => labels.ContainsKey(callee.Name)))
          return null;
        var target = -1;
        if (instruction.Opcode is MOpcode.Jmp or MOpcode.Jcc
            && (instruction.Operands is not [MOperand.LabelRef label]
                || !labels.TryGetValue(label.Name, out target)))
          return null;
        var slots = instruction.Operands.OfType<MOperand.StackSlot>().ToArray();
        foreach (var slot in slots) {
          if (slot.Index < 0 || slot.Index >= function.StackSlots.Count || slot.Disp < 0)
            return null;
          if (slot.Index >= first && (instruction.Opcode is MOpcode.Lea or MOpcode.LeaFrameTable
              || slot.Disp > function.StackSlots[slot.Index] - Bytes(slot.Size)))
            return null;
        }
        var mentions = slots.Where(slot => slot.Index >= first).Select(slot => slot.Index).Distinct().ToArray();
        var fullStore = instruction.Opcode == MOpcode.Mov
            && instruction.Operands is [MOperand.StackSlot destination, MOperand.Register or MOperand.Immediate]
            && destination.Index >= first && destination.Disp == 0
            && Bytes(destination.Size) == function.StackSlots[destination.Index]
          ? destination.Index : -1;
        accesses[i] = new(instruction.Opcode, target, mentions, fullStore);
      }
      result[b] = accesses;
    }
    return result;
  }

  private static bool HasOpaqueFrameAddress(MInstr instruction) {
    // Ordinary caller stack cleanup does not expose a frame address.
    if (instruction.Opcode is MOpcode.Add or MOpcode.Sub
        && instruction.Operands is [MOperand.Register { Reg: { IsVirtual: false, Physical: Reg.SP or Reg.ESP } },
          MOperand.Immediate])
      return false;
    return instruction.Operands.Any(IsOpaqueOperand);
  }

  private static bool IsOpaqueOperand(MOperand operand) => operand switch {
    MOperand.BlockOffset => true,
    MOperand.Register register => IsFrameRegister(register.Reg),
    MOperand.Memory memory => IsFrameRegister(memory.Base) || IsFrameRegister(memory.Index),
    _ => false,
  };

  private static bool IsFrameRegister(MReg? register)
    => register is { IsVirtual: false, Physical: Reg.BP or Reg.SP or Reg.EBP or Reg.ESP };

  private static int Bytes(MRegSize size) => size switch {
    MRegSize.Byte => 1,
    MRegSize.Word => 2,
    MRegSize.Dword => 4,
    MRegSize.Qword => 8,
    MRegSize.Tbyte => 10,
    _ => int.MaxValue,
  };

  private static HashSet<int>[] ComputeLiveIn(Access[][] flow) {
    var liveIn = flow.Select(_ => new HashSet<int>()).ToArray();
    bool changed;
    do {
      changed = false;
      for (var b = flow.Length - 1; b >= 0; --b) {
        var live = WalkBackward(flow[b], liveIn, b, null);
        if (live.SetEquals(liveIn[b]))
          continue;
        liveIn[b] = live;
        changed = true;
      }
    } while (changed);
    return liveIn;
  }

  // Follow actual branch instructions, including conditional exits in the middle of a machine
  // block. Treating all successor edges as if they left the last instruction would let a later
  // store kill a value on a path that skips that store.
  private static HashSet<int> WalkBackward(Access[] block, HashSet<int>[] liveIn, int index,
      HashSet<int>[]? conflicts) {
    var live = index + 1 < liveIn.Length ? new HashSet<int>(liveIn[index + 1]) : [];
    for (var i = block.Length - 1; i >= 0; --i) {
      var access = block[i];
      if (access.Opcode is MOpcode.Jmp or MOpcode.Ret)
        live.Clear();
      if (access.Target >= 0)
        live.UnionWith(liveIn[access.Target]);

      if (conflicts is not null)
        foreach (var slot in access.Slots) {
          foreach (var other in live)
            AddConflict(conflicts, slot, other);
          foreach (var other in access.Slots)
            AddConflict(conflicts, slot, other);
        }

      if (access.FullStore >= 0)
        live.Remove(access.FullStore);
      foreach (var slot in access.Slots)
        if (slot != access.FullStore)
          live.Add(slot);
    }
    return live;
  }

  private static void AddConflict(HashSet<int>[] conflicts, int left, int right) {
    if (left == right)
      return;
    conflicts[left].Add(right);
    conflicts[right].Add(left);
  }

  private sealed record Cell(int Bytes, List<int> Slots, bool IsPrivate);

  private static List<Cell> Color(List<int> sizes, int first, HashSet<int>[] conflicts, HashSet<int> entryLive) {
    var colors = new List<Cell>();
    for (var slot = first; slot < sizes.Count; ++slot) {
      var isPrivate = entryLive.Contains(slot);
      var color = isPrivate ? null : colors.FirstOrDefault(cell => !cell.IsPrivate && cell.Bytes == sizes[slot]
        && !cell.Slots.Any(conflicts[slot].Contains));
      if (color is null)
        colors.Add(new(sizes[slot], [slot], isPrivate));
      else
        color.Slots.Add(slot);
    }
    return colors;
  }

  private static void Rewrite(X86MachineFunction function, int first, List<Cell> colors) {
    var map = new int[function.StackSlots.Count];
    for (var c = 0; c < colors.Count; ++c)
      foreach (var slot in colors[c].Slots)
        map[slot] = first + c;
    foreach (var block in function.Blocks)
      for (var i = 0; i < block.Instructions.Count; ++i) {
        var instruction = block.Instructions[i];
        if (!instruction.Operands.OfType<MOperand.StackSlot>().Any(slot => slot.Index >= first))
          continue;
        var operands = instruction.Operands.Select(operand => operand is MOperand.StackSlot slot && slot.Index >= first
          ? slot with { Index = map[slot.Index] } : operand).ToArray();
        block.Instructions[i] = new MInstr(instruction.Opcode, operands, instruction.Effect,
          instruction.Condition, instruction.Clobbers);
      }
    function.StackSlots.RemoveRange(first, function.StackSlots.Count - first);
    function.StackSlots.AddRange(colors.Select(cell => cell.Bytes));
  }
}
