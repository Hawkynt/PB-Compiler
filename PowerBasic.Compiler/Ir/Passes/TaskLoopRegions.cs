using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0314 — extracts consecutive closed counted-loop regions as whole tasks.</summary>
internal static class TaskLoopRegions {

  internal static int Run(IrModule module, HashSet<IrFunction> loopTasks, ref int ordinal) {
    var changed = 0;
    foreach (var function in module.Functions.ToArray()) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var header in function.Blocks.ToArray()) {
        if (header.Parent is null || _Match(function, header) is not { } first
            || first.Exit.Instructions is not [IrBr toSecond]
            || _Match(function, toSecond.Target) is not { } second
            || !ReferenceEquals(first.Exit, second.Preheader) || first.Region.Overlaps(second.Region)
            || !IrLoopDependenceAnalysis.CanRunConcurrently(function, first, second))
          continue;
        _Apply(module, function, first, second, loopTasks, ref ordinal);
        ++changed;
      }
    }
    return changed;
  }

  private static CountedLoop? _Match(IrFunction fn, IrBasicBlock header) {
    if (header.IsSourceEmptyLoopHeader || CountedLoop.Match(fn, header) is not { } loop
        || !loop.TryConstantProgression(out var start, out var step)
        || !loop.Counter.Type.Signed || loop.Counter.Type.Bits is not (8 or 16 or 32)
        || loop.Test.Rhs is not IrConstantInt limit
        || !Equals(limit.Type, loop.Counter.Type)
        || CountedLoop.Truncate(start.Type, start.Value) != start.Value
        || CountedLoop.Truncate(step.Type, step.Value) != step.Value
        || CountedLoop.Truncate(limit.Type, limit.Value) != limit.Value
        || header.Instructions is not [IrPhi, IrCmp, IrCondBr branch]
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary next
        || !ReferenceEquals(next.Parent, loop.Latch)
        || loop.Preheader.Terminator is not IrBr entry || !ReferenceEquals(entry.Target, header)
        || loop.Latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, header))
      return null;

    var final = (Int128)start.Value + (Int128)step.Value * loop.Trips;
    var maximum = ((Int128)1 << (loop.Counter.Type.Bits - 1)) - 1;
    if (final < -maximum - 1 || final > maximum)
      return null;

    var body = branch.IfTrue;
    if (!ReferenceEquals(body, loop.Latch)
        && (body.Terminator is not IrBr toLatch || !ReferenceEquals(toLatch.Target, loop.Latch)
          || !loop.Latch.Predecessors.SequenceEqual([body])))
      return null;
    if (!body.Predecessors.SequenceEqual([header]) || !loop.Exit.Predecessors.SequenceEqual([header])
        || !loop.Region.SetEquals([header, body, loop.Latch]) || loop.Exit.Phis.Any())
      return null;

    var taken = fn.AddressTakenBlocks();
    if (taken.Contains(loop.Exit) || loop.Region.Any(taken.Contains))
      return null;
    foreach (var instruction in loop.Region.SelectMany(block => block.Instructions)) {
      if (!_IsSafe(instruction) || instruction.Users.Any(user =>
          user.Parent is not { } parent || !loop.Region.Contains(parent)))
        return null;
      foreach (var operand in instruction.Operands)
        if (operand is not (IrConstantInt or IrGlobalVariable)
            && (operand is not IrInstruction definition || definition.Parent is not { } parent
              || !loop.Region.Contains(parent)))
          return null;
    }
    return loop;
  }

  private static bool _IsSafe(IrInstruction instruction) => instruction switch {
    IrPhi or IrBr or IrCondBr => true,
    IrLoad { IsDeviceRead: false } => true,
    IrStore { IsPackedMode13Write: false } => true,
    IrGep { BasePtr: IrGlobalVariable } gep => !gep.HasNoUsers && gep.Users.All(user => user switch {
      IrLoad load => ReferenceEquals(load.Pointer, gep),
      IrStore store => ReferenceEquals(store.Pointer, gep) && !ReferenceEquals(store.Value, gep),
      _ => false,
    }),
    _ => TaskGraphExtraction.IsSafeIntegerOperation(instruction),
  };

  private static void _Apply(IrModule module, IrFunction fn, CountedLoop first, CountedLoop second,
      HashSet<IrFunction> loopTasks, ref int ordinal) {
    var firstTask = _Outline(module, first, ref ordinal);
    var secondTask = _Outline(module, second, ref ordinal);
    loopTasks.Add(firstTask);
    loopTasks.Add(secondTask);
    var preheader = first.Preheader;
    var terminator = (IrBr)preheader.Terminator!;
    var firstCall = preheader.InsertBefore(new IrCall(IrType.Void, firstTask, []), terminator);
    var secondCall = preheader.InsertBefore(new IrCall(IrType.Void, secondTask, []), terminator);
    terminator.Target = second.Exit;
    foreach (var block in first.Region.Concat(second.Region).Append(first.Exit))
      fn.RemoveBlock(block);
    var dispatch = ParallelLoopVersioning.GetOrCreateParallelFor(module);
    TaskGraphExtraction.ApplyBatch(module, dispatch, [firstCall, secondCall], ref ordinal);
  }

  private static IrFunction _Outline(IrModule module, CountedLoop loop, ref int ordinal) {
    string name;
    do
      name = $"pb_parallel_region_{ordinal++}";
    while (module.FindFunction(name) is not null || module.FindGlobal(name) is not null);

    var helper = module.AddFunction(new IrFunction(name, IrType.Void) { NoInline = true });
    var entry = helper.CreateBlock("entry");
    var blocks = IrCloner.Clone(helper, loop.Region.ToArray(),
      new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance), "region.");
    var exit = helper.CreateBlock("exit");
    entry.Append(new IrBr(blocks[loop.Header]));
    ((IrCondBr)blocks[loop.Header].Terminator!).IfFalse = exit;
    foreach (var phi in blocks[loop.Header].Phis)
      phi.RenameIncomingBlock(loop.Preheader, entry);
    exit.Append(new IrRet());
    return helper;
  }
}
