using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

/// <summary>O0372 structural shutdown placement at the x86-16 selection boundary.</summary>
internal static class ShutdownCodeIsolation {

  /// <summary>
  /// Stable-partitions reachable terminal blocks after normal code. A terminal block cannot
  /// dominate any other reachable block, so moving it later preserves SSA selection order.
  /// The entry, unknown control flow and ordinary procedure returns are not shutdown evidence.
  /// </summary>
  internal static IReadOnlyList<IrBasicBlock> Order(IrFunction function, IReadOnlyList<IrBasicBlock> reversePostorder) {
    if (function.HasErrorHandler || function.HasInlineAsm || function.AddressTakenBlocks().Count != 0
        || reversePostorder.Count < 2)
      return reversePostorder;

    var isMain = function.Name == "main";
    var normal = new List<IrBasicBlock>(reversePostorder.Count) { reversePostorder[0] };
    var shutdown = new List<IrBasicBlock>();
    foreach (var block in reversePostorder.Skip(1))
      if (IsShutdown(block, isMain))
        shutdown.Add(block);
      else
        normal.Add(block);

    if (shutdown.Count == 0)
      return reversePostorder;
    normal.AddRange(shutdown);
    return normal;
  }

  // A cleanup call is only phase evidence in a block whose continuations are already shutdown.
  // These are machine ABI labels, not BASIC spelling or heuristic name prefixes.
  private static bool IsCleanupCall(string name) => name is
    "rt_fclose" or "rt_fcloseall" or "rt_screenmode" or "rt_strfree" or "rt_arr_free" or "rt_arr_free_ptr"
    or "rt_hugefree" or "rt_emsfree" or "rt_chclose" or "rt_capoff";

  /// <summary>
  /// Plans the final machine blocks after allocation and branch cleanup, whose layout may differ
  /// from selection. Only reachable non-entry termination blocks and their cleanup-only
  /// predecessors are deferred. Ordinary procedure returns are not process exits.
  /// </summary>
  internal static HashSet<MBlock> PlanMachine(X86MachineFunction function, bool isMain) {
    var blocks = function.Blocks;
    var cold = new HashSet<MBlock>();
    if (blocks.Count < 2 || MachineBranchCleanup.FallsThrough(blocks[^1])
        || function.AllInstructions.Any(instruction => instruction.Opcode == MOpcode.InlineAsm
          || instruction.Operands.Any(operand => operand is MOperand.BlockOffset
            || operand is MOperand.LabelRef { Name: var name } && name.StartsWith("thk_", StringComparison.Ordinal))))
      return cold;

    var byLabel = blocks.ToDictionary(block => block.Label, StringComparer.Ordinal);
    var successors = new Dictionary<MBlock, HashSet<MBlock>>();
    for (var index = 0; index < blocks.Count; ++index) {
      var block = blocks[index];
      var targets = new HashSet<MBlock>();
      foreach (var name in block.Successors) {
        if (!byLabel.TryGetValue(name, out var target))
          return cold;
        targets.Add(target);
      }
      if (index + 1 < blocks.Count && MachineBranchCleanup.FallsThrough(block))
        targets.Add(blocks[index + 1]);
      successors.Add(block, targets);
    }

    var reachable = new HashSet<MBlock>();
    var pending = new Stack<MBlock>();
    pending.Push(blocks[0]);
    while (pending.TryPop(out var block))
      if (reachable.Add(block))
        foreach (var successor in successors[block])
          pending.Push(successor);

    foreach (var candidate in blocks.Skip(1))
      if (reachable.Contains(candidate) && successors[candidate].Count == 0 && IsMachineExit(candidate, isMain))
        cold.Add(candidate);

    // A least fixed point excludes cycles and shared cleanup with a non-shutdown continuation.
    bool changed;
    do {
      changed = false;
      foreach (var candidate in blocks.Skip(1))
        if (reachable.Contains(candidate) && !cold.Contains(candidate)
            && successors[candidate].Count != 0 && successors[candidate].All(cold.Contains)
            && IsCleanup(candidate))
          changed |= cold.Add(candidate);
    } while (changed);
    return cold;
  }

  /// <summary>
  /// A helper is cold only if a shutdown call reaches it and no ordinary call (or unknown root)
  /// reaches it. Once a whole helper is cold, all of its outgoing calls are shutdown calls too.
  /// </summary>
  internal static HashSet<string> PlanFunctions(IReadOnlyList<X86MachineFunction> functions,
      IReadOnlySet<string> visible) {
    var cold = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var byName = functions.ToDictionary(function => function.Name, StringComparer.OrdinalIgnoreCase);
    if (!byName.ContainsKey("main"))
      return cold;

    var edges = new Dictionary<string, List<(string Target, bool IsCold)>>(StringComparer.OrdinalIgnoreCase);
    var incoming = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var opaque = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var function in functions) {
      var localCold = PlanMachine(function, function.Name.Equals("main", StringComparison.OrdinalIgnoreCase));
      var outgoing = new List<(string Target, bool IsCold)>();
      edges.Add(function.Name, outgoing);
      foreach (var block in function.Blocks)
        foreach (var instruction in block.Instructions) {
          if (instruction.Opcode == MOpcode.CallFar || instruction.Opcode == MOpcode.InlineAsm
              || instruction.Opcode == MOpcode.Call && instruction.Operands.FirstOrDefault() is not MOperand.LabelRef)
            return cold;
          if (instruction.Opcode is MOpcode.Jmp or MOpcode.Jcc or MOpcode.JmpIndexed)
            continue;
          foreach (var operand in instruction.Operands.OfType<MOperand.LabelRef>()) {
            if (operand.Name.StartsWith("thk_", StringComparison.Ordinal))
              return cold;
            if (!byName.ContainsKey(operand.Name))
              continue;
            if (instruction.Opcode == MOpcode.Call && ReferenceEquals(instruction.Operands[0], operand)
                || instruction.Opcode == MOpcode.Ret && instruction.Operands is [MOperand.LabelRef, MOperand.Immediate]) {
              outgoing.Add((operand.Name, localCold.Contains(block)));
              incoming.Add(operand.Name);
            } else
              opaque.Add(operand.Name);
          }
        }
    }

    var warm = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var pending = new Stack<string>(functions.Select(function => function.Name)
      .Where(name => name.Equals("main", StringComparison.OrdinalIgnoreCase)
        || !visible.Contains(name) || !incoming.Contains(name) || opaque.Contains(name)));
    while (pending.TryPop(out var name))
      if (warm.Add(name))
        foreach (var edge in edges[name])
          if (!edge.IsCold)
            pending.Push(edge.Target);

    foreach (var name in warm)
      foreach (var edge in edges[name])
        if (edge.IsCold)
          pending.Push(edge.Target);
    while (pending.TryPop(out var name))
      if (!warm.Contains(name) && visible.Contains(name) && cold.Add(name))
        foreach (var edge in edges[name])
          pending.Push(edge.Target);
    return cold;
  }

  private static bool IsMachineExit(MBlock block, bool isMain)
    => block.Instructions is [.., { Opcode: MOpcode.Ret, Operands: [] }]
       && (isMain || block.Instructions.Any(instruction => instruction is
         { Opcode: MOpcode.Call, Operands: [MOperand.LabelRef { Name: "rt_exit" }] }));

  private static bool IsCleanup(MBlock block) {
    var hasCleanup = false;
    foreach (var instruction in block.Instructions) {
      if (instruction.Opcode == MOpcode.CallFar)
        return false;
      if (instruction.Opcode != MOpcode.Call)
        continue;
      if (instruction.Operands is not [MOperand.LabelRef { Name: var name }] || !IsCleanupCall(name))
        return false;
      hasCleanup = true;
    }
    return hasCleanup;
  }

  private static bool IsShutdown(IrBasicBlock block, bool isMain)
    => block.Terminator is IrRet && isMain
       || block.Instructions is [.., IrCall { Callee: IrFunction { Name: "rt_end", IsDeclaration: true } }, IrUnreachable];
}
