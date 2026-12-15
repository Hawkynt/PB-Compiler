namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0336 — collapses exclusive state/input dispatch regions into next-state lookups.</summary>
internal static class FsmTransitionCompilation {

  private const int _BYTE_DOMAIN = 256;
  private const int _MAX_STATES = 15;
  private const int _MIN_NAMED_INPUTS = 32;

  private sealed record Machine(IrValue Input, IrType ResultType, IrBasicBlock? Join, IrPhi? Phi,
    HashSet<IrBasicBlock> Removed, byte[] Transitions);

  internal static int Run(IrModule module, IrFunction fn) {
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;
    var changed = 0;
    var addressed = fn.AddressTakenBlocks();
    foreach (var dispatch in fn.AllInstructions.OfType<IrSwitch>().ToList())
      if (dispatch.Parent is not null && Match(fn, dispatch, addressed) is { } machine) {
        Rewrite(module, fn, dispatch, machine);
        ++changed;
      }
    return changed;
  }

  private static Machine? Match(IrFunction fn, IrSwitch outer, HashSet<IrBasicBlock> addressed) {
    var head = outer.Parent!;
    var stateCount = outer.Cases.Count;
    if (!outer.Condition.Type.IsInteger || outer.Condition.Type.Bits is not (8 or 16)
        || stateCount is < 2 or > _MAX_STATES
        || !outer.Cases.Select(item => outer.PatternOf(item.Value)).OrderBy(value => value)
          .SequenceEqual(Enumerable.Range(0, stateCount).Select(value => (ulong)value)))
      return null;

    var rows = Enumerable.Range(0, stateCount).Select(state => outer.TargetFor(state))
      .Append(outer.DefaultTarget).ToArray();
    var switches = new HashSet<IrBasicBlock>();
    var leaves = new HashSet<IrBasicBlock>();
    IrValue? input = null;
    var named = 0;
    foreach (var row in rows.Distinct()) {
      if (row.Terminator is not IrSwitch dispatch) {
        leaves.Add(row);
        continue;
      }
      if (!CanRemove(fn, head, row, addressed) || row.Predecessors.Any(pred => !ReferenceEquals(pred, head))
          || row.Instructions.Any(instruction => !IsDiscardableRowInstruction(instruction, dispatch, row))
          || !dispatch.Condition.Type.IsInteger || dispatch.Condition.Type.Bits != 8
          || ReferenceEquals(dispatch.Condition, outer.Condition)
          || dispatch.Condition is not (IrArgument or IrInstruction)
          || dispatch.Condition is IrInstruction instruction && !ReferenceEquals(instruction.Parent, head))
        return null;
      input ??= dispatch.Condition;
      if (!ReferenceEquals(input, dispatch.Condition))
        return null;
      switches.Add(row);
      named += dispatch.Cases.Select(item => dispatch.PatternOf(item.Value)).Distinct().Count();
      leaves.UnionWith(dispatch.Successors);
    }
    if (input is null || switches.Count < 2 || named < _MIN_NAMED_INPUTS || leaves.Overlaps(switches))
      return null;

    return MatchLeaves(fn, head, rows, switches, leaves, input, addressed);
  }

  private static Machine? MatchLeaves(IrFunction fn, IrBasicBlock head, IrBasicBlock[] rows,
      HashSet<IrBasicBlock> switches, HashSet<IrBasicBlock> leaves, IrValue input,
      HashSet<IrBasicBlock> addressed) {
    if (leaves.Any(leaf => !CanRemove(fn, head, leaf, addressed) || leaf.Instructions.Count != 1
        || leaf.Predecessors.Any(pred => !ReferenceEquals(pred, head) && !switches.Contains(pred))))
      return null;

    IrBasicBlock? join = null;
    IrPhi? phi = null;
    var resultType = fn.ReturnType;
    if (leaves.First().Terminator is IrBr branch) {
      join = branch.Target;
      if (switches.Contains(join) || leaves.Contains(join) || join.Phis.ToList() is not [IrPhi result])
        return null;
      phi = result;
      resultType = result.Type;
    }
    if (!resultType.IsInteger || resultType.Bits is not (8 or 16))
      return null;

    var values = new Dictionary<IrBasicBlock, byte>();
    foreach (var leaf in leaves) {
      var value = phi is null
        ? (leaf.Terminator as IrRet)?.Value
        : leaf.Terminator is IrBr jump && ReferenceEquals(jump.Target, join) ? phi.IncomingFrom(leaf) : null;
      if (value is not IrConstantInt constant || !constant.Type.SameStorage(resultType)
          || resultType.Bits == 16 && constant.Value is < 0 or > byte.MaxValue)
        return null;
      values.Add(leaf, unchecked((byte)constant.Value));
    }

    var bytes = new byte[rows.Length * _BYTE_DOMAIN];
    for (var row = 0; row < rows.Length; ++row)
      for (var symbol = 0; symbol < _BYTE_DOMAIN; ++symbol) {
        var leaf = rows[row].Terminator is IrSwitch dispatch ? dispatch.TargetFor(symbol) : rows[row];
        bytes[row * _BYTE_DOMAIN + symbol] = values[leaf];
      }
    switches.UnionWith(leaves);
    return new Machine(input, resultType, join, phi, switches, bytes);
  }

  private static bool IsDiscardableRowInstruction(IrInstruction instruction, IrSwitch dispatch, IrBasicBlock row)
    => ReferenceEquals(instruction, dispatch) || (instruction is IrCmp { Lhs.Type.IsInteger: true, Rhs.Type.IsInteger: true }
      or IrCast { Op: IrCastOp.ZExt or IrCastOp.SExt, Value.Type.IsInteger: true, Type.IsInteger: true }
      or IrBinary { Op: IrBinaryOp.And or IrBinaryOp.Or, Type.IsInteger: true })
      && instruction.Users.All(user => ReferenceEquals(user.Parent, row));

  private static bool CanRemove(IrFunction fn, IrBasicBlock head, IrBasicBlock block,
      HashSet<IrBasicBlock> addressed)
    => ReferenceEquals(block.Parent, fn) && !ReferenceEquals(block, head)
      && !ReferenceEquals(block, fn.Entry) && !addressed.Contains(block);

  private static void Rewrite(IrModule module, IrFunction fn, IrSwitch outer, Machine machine) {
    var head = outer.Parent!;
    var ordinal = 0;
    string name;
    do
      name = $".fsm.transition.{fn.Name}.{ordinal++}";
    while (module.FindGlobal(name) is not null);
    var table = module.AddGlobal(new IrGlobalVariable(name, IrType.U8) {
      Bytes = machine.Transitions,
      Count = machine.Transitions.Length,
      IsZeroInitialized = false,
    });

    // The unsigned guard maps every unknown state, including negative spellings, to the default row.
    var state = outer.Condition.Type.Bits == 8
      ? head.InsertBefore(new IrCast(IrCastOp.ZExt, outer.Condition, IrType.I16), outer)
      : outer.Condition;
    var limit = new IrConstantInt(state.Type, outer.Cases.Count);
    var valid = head.InsertBefore(new IrCmp(IrCmpPred.Ult, state, limit), outer);
    var row = head.InsertBefore(new IrSelect(valid, state, limit), outer);
    var offset = head.InsertBefore(new IrBinary(IrBinaryOp.Shl, row, new IrConstantInt(row.Type, 8)), outer);
    var symbol = head.InsertBefore(new IrCast(IrCastOp.ZExt, machine.Input, IrType.I16), outer);
    var index = head.InsertBefore(new IrBinary(IrBinaryOp.Add, offset, symbol), outer);
    var address = head.InsertBefore(new IrGep(table, index, IrType.U8), outer);
    IrValue next = head.InsertBefore(new IrLoad(machine.ResultType.Bits == 8 ? machine.ResultType : IrType.U8,
      address), outer);
    if (machine.ResultType.Bits == 16)
      next = head.InsertBefore(new IrCast(IrCastOp.ZExt, next, machine.ResultType), outer);

    outer.EraseFromParent();
    if (machine.Phi is { } phi) {
      foreach (var block in machine.Removed)
        phi.RemoveIncoming(block);
      phi.AddIncoming(next, head);
      head.Append(new IrBr(machine.Join!));
    } else
      head.Append(new IrRet(next));

    foreach (var block in machine.Removed)
      fn.RemoveBlock(block);
  }
}
