using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

/// <summary>O0367: places exception-only machine code at the tail of its original function.</summary>
public static class ExceptionHandlerOutlining {

  /// <summary>Finds exceptional landings and conditional nonreturning error stubs without a profile.</summary>
  public static HashSet<IrBasicBlock> Classify(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    if (function.Entry is not { } entry || function.HasInlineAsm)
      return [];

    var landings = new HashSet<IrBasicBlock>();
    var normalEntries = new HashSet<IrBasicBlock> { entry };
    var syntheticEdges = new HashSet<(IrBasicBlock Source, IrBasicBlock Target)>();
    foreach (var block in function.Blocks) {
      foreach (var instruction in block.Instructions) {
        foreach (var address in instruction.Operands.OfType<IrBlockAddress>()) {
          if (!CallsRuntime(instruction, "rt_onerr_arm")) {
            normalEntries.Add(address.Block);
            continue;
          }
          landings.Add(address.Block);
          // Lowering exposes a fake false edge solely for SSA verification; the runtime jumps
          // to the address independently of the ordinary CFG.
          if (block.Terminator is IrCondBr { Condition: IrConstantInt { Value: 0 } } branch
              && ReferenceEquals(branch.IfTrue, address.Block)
              && !ReferenceEquals(branch.IfFalse, address.Block))
            syntheticEdges.Add((block, address.Block));
        }
        // RESUME label is an explicit branch after clearing the error. It returns to the
        // protected program rather than extending the handler region.
        if (CallsRuntime(instruction, "rt_err_clear"))
          normalEntries.UnionWith(block.Successors);
      }
    }

    var normal = Reachable(normalEntries, syntheticEdges);
    var cold = Reachable(landings, syntheticEdges);
    cold.ExceptWith(normal);

    foreach (var block in function.Blocks)
      if (!normalEntries.Contains(block) && IsConditionalTrap(block))
        cold.Add(block);

    cold.Remove(entry);
    return cold;
  }

  private static bool CallsRuntime(IrInstruction instruction, string name)
    => instruction is IrCall { Callee: IrFunction callee } && callee.Name == name;

  private static bool IsConditionalTrap(IrBasicBlock block)
    => block.Instructions is [.., var raise, IrUnreachable]
       && CallsRuntime(raise, "rt_error")
       && block.Predecessors.Any()
       && block.Predecessors.All(predecessor => predecessor.Terminator is IrCondBr branch
         && !ReferenceEquals(branch.IfTrue, branch.IfFalse));

  private static HashSet<IrBasicBlock> Reachable(IEnumerable<IrBasicBlock> roots,
      HashSet<(IrBasicBlock Source, IrBasicBlock Target)> syntheticEdges) {
    var seen = new HashSet<IrBasicBlock>();
    var pending = new Stack<IrBasicBlock>(roots);
    while (pending.TryPop(out var block)) {
      if (!seen.Add(block))
        continue;
      foreach (var successor in block.Successors)
        if (!syntheticEdges.Contains((block, successor)))
          pending.Push(successor);
    }
    return seen;
  }

  /// <summary>
  /// Stable-partitions complete fallthrough chains. No instruction, label or frame is changed.
  /// Mixed chains and the entry chain stay hot; a function that falls off its end is not movable.
  /// </summary>
  public static int Place(X86MachineFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    var blocks = function.Blocks;
    if (blocks.Count < 2 || !blocks.Any(block => block.IsExceptionCold)
        || function.AllInstructions.Any(instruction => instruction.Opcode == MOpcode.InlineAsm)
        || MachineBranchCleanup.FallsThrough(blocks[^1]))
      return 0;

    var hot = new List<MBlock>(blocks.Count);
    var cold = new List<MBlock>();
    for (var start = 0; start < blocks.Count;) {
      var end = start;
      while (MachineBranchCleanup.FallsThrough(blocks[end]))
        ++end;
      var chain = blocks.GetRange(start, end - start + 1);
      (start != 0 && chain.All(block => block.IsExceptionCold) ? cold : hot).AddRange(chain);
      start = end + 1;
    }

    hot.AddRange(cold);
    var changed = blocks.Where((block, index) => !ReferenceEquals(block, hot[index])).Count();
    if (changed == 0)
      return 0;
    blocks.Clear();
    blocks.AddRange(hot);
    return changed;
  }
}
