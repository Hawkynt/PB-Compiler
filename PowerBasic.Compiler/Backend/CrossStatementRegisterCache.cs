namespace PowerBasic.Compiler.Backend;

/// <summary>
/// O0084: park an unchanged word cell in a read-only virtual register for a profitable
/// straight-line run. Allocation decides whether the extra interval actually fits.
/// </summary>
internal static class CrossStatementRegisterCache {
  private const int _MIN_READS = 3;

  internal static HashSet<int> Run(X86MachineFunction function) {
    var residents = new HashSet<int>();
    foreach (var block in function.Blocks) {
      var pending = new Dictionary<MOperand, List<int>>();
      var runs = new List<(MOperand Cell, List<int> Reads)>();
      void Finish(MOperand cell) {
        var reads = pending[cell];
        if (reads.Count >= _MIN_READS)
          runs.Add((cell, reads));
        pending.Remove(cell);
      }

      for (var i = 0; i < block.Instructions.Count; ++i) {
        var instruction = block.Instructions[i];
        if (!IsClean(instruction)) {
          foreach (var cell in pending.Keys.ToArray())
            Finish(cell);
          continue;
        }
        if (instruction.Effect.WritesMemory) {
          foreach (var cell in pending.Keys.ToArray())
            if (!IsDisjoint(function, cell, instruction))
              Finish(cell);
        }
        if (ReadCell(function, instruction) is not { } read)
          continue;
        if (!pending.TryGetValue(read, out var positions))
          pending.Add(read, positions = []);
        positions.Add(i);
      }
      foreach (var cell in pending.Keys.ToArray())
        Finish(cell);
      Rewrite(function, block, runs, residents);
    }
    return residents;
  }

  private static void Rewrite(X86MachineFunction function, MBlock block,
      List<(MOperand Cell, List<int> Reads)> runs, HashSet<int> residents) {
    var inserts = new List<(int At, MInstr Load)>();
    foreach (var (cell, reads) in runs) {
      var register = new MOperand.Register(MReg.Virtual(function.VirtualRegisterCount++));
      residents.Add(register.Reg.VirtualId);
      inserts.Add((reads[0], new MInstr(MOpcode.Mov, [register, cell],
        new MInstrEffect([0], [], false, false, true, false))));
      foreach (var index in reads) {
        var destination = block.Instructions[index].Operands[0];
        block.Instructions[index] = new MInstr(MOpcode.Mov, [destination, register],
          new MInstrEffect([0], [1], false, false, false, false));
      }
    }
    foreach (var (at, load) in inserts.OrderByDescending(item => item.At))
      block.Instructions.Insert(at, load);
  }

  private static MOperand? ReadCell(X86MachineFunction function, MInstr instruction) =>
    instruction is {
      Opcode: MOpcode.Mov,
      Effect: { WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: true, WritesMemory: false },
      Operands: [MOperand.Register { Reg: { IsVirtual: true, Size: MRegSize.Word } }, var cell],
    } && IsWordCell(function, cell) ? cell : null;

  // Unknown instructions, physical register setup, calls, asm and transfers end the proof.
  // Keep the whitelist deliberately small: nothing here can implicitly write a segment or memory.
  private static bool IsClean(MInstr instruction) =>
    instruction.Condition is null && instruction.Clobbers.Count == 0
    && instruction.Opcode is (MOpcode.Mov or MOpcode.Add or MOpcode.Sub or MOpcode.And or MOpcode.Or
      or MOpcode.Xor or MOpcode.Cmp or MOpcode.Test or MOpcode.Inc or MOpcode.Dec or MOpcode.Neg
      or MOpcode.Not or MOpcode.Shl or MOpcode.Shr or MOpcode.Sar)
    && instruction.Operands.All(operand => operand is MOperand.Register { Reg.IsVirtual: true }
      or MOperand.Immediate or MOperand.StackSlot or MOperand.DataCell or MOperand.ParamCell);

  private static bool IsWordCell(X86MachineFunction function, MOperand cell) => cell switch {
    MOperand.StackSlot { Size: MRegSize.Word, Disp: 0 } slot =>
      slot.Index >= 0 && slot.Index < function.StackSlots.Count && function.StackSlots[slot.Index] >= 2,
    MOperand.DataCell { Size: MRegSize.Word, Disp: 0 } data =>
      data.Name.StartsWith("g.", StringComparison.Ordinal) || data.Name.StartsWith("static.", StringComparison.Ordinal),
    _ => false,
  };

  private static bool IsDisjoint(X86MachineFunction function, MOperand cached, MInstr write) {
    if (write is not { Opcode: MOpcode.Mov, Effect.ReadsMemory: false, Operands: [var destination, _] }
        || !IsWordCell(function, destination))
      return false;
    return (cached, destination) switch {
      (MOperand.StackSlot left, MOperand.StackSlot right) => left.Index != right.Index,
      (MOperand.DataCell left, MOperand.DataCell right) => AreDistinctDataCells(left.Name, right.Name),
      _ => false,
    };
  }

  // The emitter can resolve a suffixed and an unsuffixed global name to the same symbol.
  // Compare their base names conservatively and do not assume different storage families disjoint.
  private static bool AreDistinctDataCells(string left, string right) =>
    ((left.StartsWith("g.", StringComparison.Ordinal) && right.StartsWith("g.", StringComparison.Ordinal))
      || (left.StartsWith("static.", StringComparison.Ordinal) && right.StartsWith("static.", StringComparison.Ordinal)))
    && !MayShareBaseName(BaseName(left), BaseName(right));

  private static bool MayShareBaseName(string left, string right) =>
    string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
    // The binder also spells the extended-precision suffix E in its canonical key.
    || string.Equals(left, right + "E", StringComparison.OrdinalIgnoreCase)
    || string.Equals(right, left + "E", StringComparison.OrdinalIgnoreCase);

  private static string BaseName(string name) =>
    name.TrimEnd('%', '&', '!', '#', '
}
, '@', '?');
}
