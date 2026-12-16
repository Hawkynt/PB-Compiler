using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0118: carries the last value of an unobserved fixed-address loop store in SSA.</summary>
public static class LoopDeadStoreElimination {

  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "loop-dse", Run);
  }

  internal static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.HasErrorHandler || fn.HasInlineAsm || analyses.Get(IrAnalyses.Dominators) is not { } dom)
      return IrPassResult.Unchanged;

    var identities = analyses.Get(IrAnalyses.PointerIdentity);
    var changed = 0;
    foreach (var loop in analyses.Get(IrAnalyses.Loops).Loops) {
      // Only disjoint innermost loops are rewritten: splitting an exit must not invalidate
      // the loop structure being used to prove an enclosing loop.
      if (!_TryGetExit(loop, out var exiting, out var exit))
        continue;
      var instructions = loop.Blocks.SelectMany(block => block.Instructions).ToArray();
      var stores = instructions.OfType<IrStore>()
        .Where(store => _CanSink(store, loop, exiting, dom, identities, instructions))
        .ToArray();
      if (stores.Length == 0)
        continue;
      var direct = stores.Where(store => dom.Dominates(store.Parent!, exiting)).ToArray();
      foreach (var store in direct)
        _SinkDirect(store, exit);
      var guarded = stores.Except(direct).ToArray();
      if (guarded.Length > 0)
        _SinkGuarded(fn, loop, exit, guarded);
      changed += stores.Length;
    }
    return changed == 0 ? IrPassResult.Unchanged : IrPassResult.Changed(changed);
  }

  private static bool _TryGetExit(IrLoopAnalysis.Loop loop, out IrBasicBlock exiting, out IrBasicBlock exit) {
    exiting = null!;
    exit = null!;
    if (loop.SubLoops.Count != 0 || !loop.IsLoopSimplifyForm
        || loop.ExitingBlocks.Count != 1 || loop.ExitBlocks.Count != 1)
      return false;
    exiting = loop.ExitingBlocks[0];
    exit = loop.ExitBlocks[0];
    if (exit.Predecessors.Count() != 1 || exiting.Terminator is not IrCondBr)
      return false;
    foreach (var block in loop.Blocks) {
      if (block.IsSourceEmptyLoopHeader || block.Terminator is not (IrBr or IrCondBr))
        return false;
      if (!ReferenceEquals(block, loop.Header) && block.Predecessors.Any(pred => !loop.Contains(pred)))
        return false;
    }
    return true;
  }

  private static bool _CanSink(IrStore store, IrLoopAnalysis.Loop loop, IrBasicBlock exiting,
      IrDominators dom, IrPointerIdentityAnalysis identities, IrInstruction[] instructions) {
    if (store.IsPackedMode13Write || store.IsPackedPrivateWrite
        || !store.Value.Type.IsInteger || store.Value.Type.Bits is not (8 or 16 or 32 or 64)
        || store.Pointer is IrInstruction def && loop.Contains(def.Parent!)
        || !_IsFixedObjectAccess(store, identities)
        || !dom.Dominates(store.Parent!, loop.Latches[0]))
      return false;
    // The only non-dominated exit we can flush is the pre-test at the header: the
    // latch supplies the last value and a separate phi records whether it ever ran.
    if (!dom.Dominates(store.Parent!, exiting) && !ReferenceEquals(exiting, loop.Header))
      return false;

    foreach (var instruction in instructions) {
      if (ReferenceEquals(instruction, store))
        continue;
      switch (instruction) {
        case IrLoad load when !load.IsDeviceRead
            && !IrAliasAnalysis.MayAlias(store.Pointer, store.Value.Type, load.Pointer, load.Type, identities):
          break;
        case IrStore other when !other.IsPackedMode13Write && !other.IsPackedPrivateWrite
            && !IrAliasAnalysis.MayAlias(store.Pointer, store.Value.Type, other.Pointer, other.Value.Type, identities):
          break;
        default:
          if (!IrEffects.ForInstruction(instruction).IsEffectFree)
            return false;
          break;
      }
    }
    return true;
  }

  private static bool _IsFixedObjectAccess(IrStore store, IrPointerIdentityAnalysis identities) {
    if (store.Pointer.Type.AddressSpace != 0
        || identities.TryResolve(store.Pointer) is not { IsUniqueObject: true, ByteOffset: >= 0 } address
        || IrAliasAnalysis.StorageBytes(store.Value.Type) is not { } width)
      return false;
    var (type, count) = address.Root switch {
      IrAlloca { EnvRole: ClosureEnvRole.None } frame => (frame.Allocated, frame.Count),
      IrGlobalVariable { HasConstantInitializer: false } global => (global.ValueType, global.Count),
      _ => (IrType.Void, 0),
    };
    return IrAliasAnalysis.StorageBytes(type) is { } elementBytes
      && address.ByteOffset!.Value <= (long)elementBytes * count - width;
  }

  private static void _SinkDirect(IrStore store, IrBasicBlock exit) {
    var replacement = new IrStore(store.Value, store.Pointer);
    exit.InsertAt(exit.Phis.Count(), replacement);
    store.EraseFromParent();
  }

  private static void _SinkGuarded(IrFunction fn, IrLoopAnalysis.Loop loop, IrBasicBlock exit,
      IrStore[] stores) {
    var header = loop.Header;
    var preheader = loop.Preheader!;
    var latch = loop.Latches[0];
    var executed = header.AppendPhi(new IrPhi(IrType.I1));
    executed.AddIncoming(new IrConstantInt(IrType.I1, 0), preheader);
    executed.AddIncoming(new IrConstantInt(IrType.I1, 1), latch);

    var guard = fn.CreateBlock($"loop.dse.guard.{fn.Blocks.Count}");
    var flush = fn.CreateBlock($"loop.dse.flush.{fn.Blocks.Count}");
    foreach (var store in stores) {
      var last = header.AppendPhi(new IrPhi(store.Value.Type));
      // The seed is never written: the guard bypasses the flush on a zero-trip execution.
      last.AddIncoming(new IrConstantInt(store.Value.Type, 0), preheader);
      last.AddIncoming(store.Value, latch);
      flush.Append(new IrStore(last, store.Pointer));
      store.EraseFromParent();
    }
    new IrBuilder(guard).CondBr(executed, flush, exit);
    new IrBuilder(flush).Br(exit);

    var branch = (IrCondBr)header.Terminator!;
    if (ReferenceEquals(branch.IfTrue, exit))
      branch.IfTrue = guard;
    else
      branch.IfFalse = guard;

    foreach (var phi in exit.Phis) {
      var value = phi.IncomingFrom(header)!;
      phi.RenameIncomingBlock(header, guard);
      phi.AddIncoming(value, flush);
    }
  }
}
