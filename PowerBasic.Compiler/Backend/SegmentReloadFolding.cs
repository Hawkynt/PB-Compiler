using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// O0071: loads a segment from its frame or data cell straight into <c>ES</c>. A dynamic array's
/// segment is an ordinary word value (#954) that rarely keeps a register to itself, and its reload cost
/// one: <c>MOV AX,[BP-4] / MOV ES,AX</c> is <c>MOV ES,[BP-4]</c>, and nothing at all where the emitter
/// knows that <c>ES</c> still holds that cell.
///
/// <para>
/// Runs right behind register allocation, while every value still has its own definition: the late
/// load/store forwarding lets one register stand for several values, and then a reload whose value is
/// used once may no longer be dropped.
/// </para>
/// </summary>
internal static class SegmentReloadFolding {

  public static int Run(X86MachineFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    if (!MachineOptimizationState.TryGetFirstSpillSlot(function, out var firstSpillSlot))
      return 0;

    var mentions = new Dictionary<int, int>();
    foreach (var instruction in function.AllInstructions)
      foreach (var operand in instruction.Operands)
        switch (operand) {
          case MOperand.Register register: Count(register.Reg); break;
          case MOperand.Memory memory: Count(memory.Base); Count(memory.Index); Count(memory.Segment); break;
        }

    var folded = 0;
    foreach (var block in function.Blocks)
      for (var i = 0; i < block.Instructions.Count; ++i)
        if (block.Instructions[i] is { Opcode: MOpcode.Mov, Condition: null, Clobbers.Count: 0,
              Operands: [MOperand.Register { Reg: { IsVirtual: true, Size: MRegSize.Word } value }, var source] } load
            && source is MOperand.StackSlot { Size: MRegSize.Word } or MOperand.ParamCell { Size: MRegSize.Word }
              or MOperand.DataCell { Size: MRegSize.Word }
            && mentions[value.VirtualId] == 2
            && FindUse(block, i, value, source, firstSpillSlot) is var use and >= 0) {
          var es = MReg.Physical_(Reg.ES, MRegSize.Word);
          var instruction = block.Instructions[use];
          block.Instructions[use] = new(instruction.Opcode, instruction.Operands.Select(operand
              => operand is MOperand.Memory memory && memory.Segment.Equals(value) ? memory with { Segment = es } : operand).ToArray(),
            instruction.Effect, instruction.Condition, instruction.Clobbers);
          block.Instructions.Insert(use, new(MOpcode.Mov, [new MOperand.Register(es), source], load.Effect));
          block.Instructions.RemoveAt(i);
          --i;
          ++folded;
        }
    return folded;

    void Count(MReg? register) {
      if (register is { IsVirtual: true } value)
        mentions[value.VirtualId] = mentions.GetValueOrDefault(value.VirtualId) + 1;
    }
  }

  /// <summary>The one use of the loaded value as a segment, when the cell still holds the value there; -1 otherwise.</summary>
  private static int FindUse(MBlock block, int load, MReg value, MOperand source, int firstSpillSlot) {
    for (var i = load + 1; i < block.Instructions.Count; ++i) {
      var instruction = block.Instructions[i];
      if (instruction.Operands.Any(operand => operand is MOperand.Memory memory && memory.Segment.Equals(value)))
        return instruction.Operands.OfType<MOperand.Memory>().Any(memory => memory.Segment is { } other && !other.Equals(value)
          || memory.SegmentCell is not null) ? -1 : i;
      if (instruction.Operands.Any(operand => Mentions(operand, value))
          || instruction.IsTerminator || MayChange(instruction, source, firstSpillSlot))
        return -1;
    }
    return -1;
  }

  private static bool Mentions(MOperand operand, MReg value) => operand switch {
    MOperand.Register register => register.Reg.VirtualId == value.VirtualId && register.Reg.IsVirtual,
    MOperand.Memory memory => memory.Base is { IsVirtual: true } first && first.VirtualId == value.VirtualId
      || memory.Index is { IsVirtual: true } second && second.VirtualId == value.VirtualId,
    _ => false,
  };

  /// <summary>
  /// Whether <paramref name="instruction"/> may write <paramref name="cell"/>. Nothing but an operand
  /// naming it reaches a spill slot; any other cell may be written through every memory operand.
  /// </summary>
  internal static bool MayChange(MInstr instruction, MOperand cell, int firstSpillSlot) {
    if (instruction.Opcode is MOpcode.Call or MOpcode.CallFar or MOpcode.InlineAsm)
      return true;
    if (cell is MOperand.StackSlot slot && slot.Index >= firstSpillSlot)
      return instruction.Opcode != MOpcode.Push && instruction.Effect.WritesMemory
        && instruction.Operands.Any(operand => operand is MOperand.StackSlot other && other.Index == slot.Index);
    return instruction.Effect.WritesMemory;
  }
}
