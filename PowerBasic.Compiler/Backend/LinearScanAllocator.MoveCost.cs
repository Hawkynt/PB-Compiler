using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Backend;

public sealed partial class LinearScanAllocator {

  private static IReadOnlyDictionary<int, Reg>? TryPreferredAllocation(X86MachineFunction function,
      IReadOnlyDictionary<int, IReadOnlyList<Reg>> asmHeld, SelectionTarget target, bool preferLoopResidents) {
    if (preferLoopResidents && LivenessAnalysis.LoopCarried(function) is { Count: > 0 } carried
        && TryAllocate(function, asmHeld, target, carried) is { } preferred)
      return preferred;
    return TryAllocate(function, asmHeld, target);
  }

  private static IReadOnlyDictionary<int, Reg>? TryUncoalescedAllocation(X86MachineFunction function,
      SelectionTarget target, bool preferLoopResidents) {
    var asmHeld = AsmHeldByIndex(function, out var conflict);
    return conflict is null ? TryPreferredAllocation(function, asmHeld, target, preferLoopResidents) : null;
  }

  private static bool HasAccumulatorOpportunity(X86MachineFunction function)
    => function.AllInstructions.Any(i => AccumulatorOperand(i) is { IsVirtual: true });

  /// <summary>
  /// Relative cost between spill-free assignments: the only changed instructions are copies and
  /// register substitutions. Price plain GPR copies and the accumulator-specific byte savings
  /// actually emitted by the assembler; other instructions are deliberately not estimated.
  /// </summary>
  private static long MoveCost(X86MachineFunction function, IReadOnlyDictionary<int, Reg> assignment,
      TargetCost cost) {
    long result = 0;
    foreach (var instruction in function.AllInstructions) {
      if (instruction is { Opcode: MOpcode.Mov, Condition: null }
          && instruction.Operands is [MOperand.Register { Reg: var to }, MOperand.Register { Reg: var from }]
          && to.Size == from.Size && to.Size is MRegSize.Byte or MRegSize.Word or MRegSize.Dword
          && PostRegisterAllocationPeepholes.Resolve(to, assignment) is { } destination
          && PostRegisterAllocationPeepholes.Resolve(from, assignment) is { } source
          && !destination.IsSegment() && !source.IsSegment()) {
        // A self-copy disappears in the optimized post-allocation peephole.
        if (destination != source)
          result += cost.RegisterMoveCost(to.Size switch { MRegSize.Byte => 8, MRegSize.Word => 16, _ => 32 });
      }
      if (AccumulatorOperand(instruction) is { } operand
          && PostRegisterAllocationPeepholes.Resolve(operand, assignment) is Reg.AL or Reg.AX or Reg.EAX)
        --result;
    }
    return result;
  }

  /// <summary>The operand which saves one byte in AL/AX/EAX, following the assembler's encodings.</summary>
  private static MReg? AccumulatorOperand(MInstr instruction) {
    if (instruction.Opcode == MOpcode.Mov
        && instruction.Operands is [MOperand.DataCell or MOperand.Memory { Base: null, Index: null },
          MOperand.Register { Reg: var source }])
      return source;
    if (instruction.Operands is not [MOperand.Register { Reg: var destination }, MOperand.Immediate { Value: var value }])
      return null;
    if (instruction.Opcode == MOpcode.Test)
      return destination;
    if (instruction.Opcode is not (MOpcode.Add or MOpcode.Sub or MOpcode.Adc or MOpcode.Sbb
        or MOpcode.And or MOpcode.Or or MOpcode.Xor or MOpcode.Cmp))
      return null;
    // The sign-extended imm8 form has the same length for all word/dword registers.
    return destination.Size == MRegSize.Byte || value is < sbyte.MinValue or > sbyte.MaxValue
      ? destination : null;
  }
}
