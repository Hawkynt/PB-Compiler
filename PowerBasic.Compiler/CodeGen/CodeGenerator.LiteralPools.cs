using System.Text;
using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {
  private readonly List<Label> _hotLiteralLabels = [];
  internal IReadOnlyList<int> HotLiteralOffsetsForTesting => this._hotLiteralLabels.Select(label => label.Position).ToArray();

  /// <summary>Emit each proven hot host after a machine block which cannot fall through.</summary>
  /// <remarks>
  /// The plan is made when the first block has been emitted, not here: the machine emitter still runs
  /// its late peepholes and O0364 hot-path chaining over the function before it emits anything, and
  /// both reorder blocks and drop jumps. A plan taken earlier can name a block that has since become a
  /// fall-through, and the pool after it would then be executed as code.
  /// </remarks>
  private Action<MBlock>? HotLiteralPoolsAfter(IrMachineFunction machine) {
    var function = machine.Function;
    if (this._backendModule is not { } module
        || !module.Globals.Any(global => global.HotLiteralRegion is { } region && region.Function == function.Name))
      return null;
    Dictionary<MBlock, List<Ir.IrGlobalVariable>>? pools = null;
    return block => {
      pools ??= Plan();
      if (!pools.TryGetValue(block, out var literals))
        return;
      foreach (var literal in literals) {
        var label = this.LiteralOf(Encoding.Latin1.GetString(literal.Bytes!));
        if (label.IsBound)
          continue;
        this._asm.MarkLabel(label);
        this._asm.Db(literal.Bytes!);
        this._hotLiteralLabels.Add(label);
      }
    };

    Dictionary<MBlock, List<Ir.IrGlobalVariable>> Plan() => LiteralPoolPlacement.Plan(function.Name, function.Blocks, module.Globals,
      block => block.Label,
      index => function.Blocks[index].Instructions.LastOrDefault() is
        { Opcode: MOpcode.Jmp, Condition: null } or { Opcode: MOpcode.Ret or MOpcode.JmpIndirect or MOpcode.JmpIndexed },
      (block, global) => block.Instructions.Any(instruction => instruction.Operands.Any(operand => operand switch {
        MOperand.DataOffset offset => offset.Name == global.Name,
        MOperand.DataCell cell => cell.Name == global.Name,
        _ => false,
      })));
  }
}
