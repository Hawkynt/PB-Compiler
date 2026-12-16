using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Backend;

/// <summary>O0104: places a statically preferred trace while machine branches still name explicit targets.</summary>
internal static class MachineBlockPlacement {

  internal static void Run(IrFunction source, X86MachineFunction machine,
      IReadOnlyDictionary<string, MBlock> selectedExits) {
    if (source.HasErrorHandler || source.HasInlineAsm || source.AddressTakenBlocks().Count != 0
        || machine.Blocks.Count < 2 || machine.AllInstructions.Any(i => i.Opcode == MOpcode.InlineAsm)
        || machine.Blocks.Any(block => !IsClosed(block)))
      return;

    var probabilities = IrBranchProbabilities.Infer(source);
    var preferred = new Dictionary<MBlock, string>();
    foreach (var block in source.Blocks) {
      if (block.Terminator is not IrCondBr branch || ReferenceEquals(branch.IfTrue, branch.IfFalse)
          || !selectedExits.TryGetValue(block.Label, out var selected)
          || !HasExplicitArms(selected, branch.IfTrue.Label, branch.IfFalse.Label))
        continue;
      var probability = probabilities[(block, branch.IfTrue)];
      if (probability != 0.5)
        preferred.Add(selected, probability > 0.5 ? branch.IfTrue.Label : branch.IfFalse.Label);
    }

    // Only biased edges start a trace. Once started, follow its single-successor continuation;
    // a tie, an already placed target (including a loop backedge), or an exit ends that trace.
    // Moving only later blocks preserves the entry and the relative order of all other blocks.
    var tracing = false;
    for (var index = 0; index < machine.Blocks.Count; ++index) {
      var block = machine.Blocks[index];
      if (!preferred.TryGetValue(block, out var target)) {
        if (!tracing || block.Successors.Count != 1
            || block.Instructions.LastOrDefault() is not { Opcode: MOpcode.Jmp, Condition: null,
              Operands: [MOperand.LabelRef { Name: var jumpTarget }] }
            || jumpTarget != block.Successors[0]) {
          tracing = false;
          continue;
        }
        target = block.Successors[0];
      }

      var next = machine.Blocks.FindIndex(index + 1, candidate => candidate.Label == target);
      tracing = next >= 0;
      if (!tracing || next == index + 1)
        continue;
      var successor = machine.Blocks[next];
      machine.Blocks.RemoveAt(next);
      machine.Blocks.Insert(index + 1, successor);
    }
  }

  private static bool IsClosed(MBlock block)
    => block.Instructions.LastOrDefault() is { Opcode: MOpcode.Jmp, Condition: null }
       or { Opcode: MOpcode.Ret or MOpcode.JmpIndirect or MOpcode.JmpIndexed };

  private static bool HasExplicitArms(MBlock block, string yes, string no)
    => block.Successors.Count == 2 && block.Successors.Contains(yes) && block.Successors.Contains(no)
       && block.Instructions is [.., { Opcode: MOpcode.Jcc, Condition: not null,
         Operands: [MOperand.LabelRef { Name: var taken }] },
         { Opcode: MOpcode.Jmp, Condition: null, Operands: [MOperand.LabelRef { Name: var other }] }]
       && (taken == yes && other == no || taken == no && other == yes);
}
