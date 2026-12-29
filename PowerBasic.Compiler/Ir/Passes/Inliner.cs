namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Function inlining for direct calls to non-recursive defined callees within a size
/// budget. The callee's blocks are cloned into the caller (IrCloner), parameters are
/// mapped to the call arguments, the call site's block is split so the code after the
/// call becomes a continuation, each cloned <c>ret</c> branches to that continuation,
/// and the call's result is the single returned value (or a phi over the returns).
/// Eliminates call overhead and exposes the callee body to the caller's optimizer.
/// </summary>
public static class Inliner {

  private const int DefaultMaxCalleeInstructions = 64;

  /// <summary>
  /// SIZE's budget: a body about the size of the call it replaces - argument pushes, the CALL, the
  /// callee's frame and RET - so inlining it cannot grow the program. SIZE used to skip inlining
  /// entirely and then lost to the default objective on exactly the small helpers it could have
  /// absorbed for free.
  /// </summary>
  private const int SizeMaxCalleeInstructions = 8;
  private const int SpeedMaxCalleeInstructions = 256;
  private const int ProfileMaxCalleeInstructions = 512;
  private const int SpeedProfileMaxCalleeInstructions = 1024;
  private const ulong DefaultProfileGrowthPenalty = 8;
  private const ulong SpeedProfileGrowthPenalty = 4;

  /// <summary>
  /// Inlines eligible direct calls across the module; returns how many were inlined. SPEED accepts a
  /// larger body because eliminating call/argument/return overhead and exposing the body to the rest
  /// of the SSA pipeline matters more than code growth. <c>NOINLINE</c> remains an absolute contract.
  /// </summary>
  /// <param name="module">The module whose direct calls may be substituted.</param>
  /// <param name="optimizeForSpeed">Whether code growth is traded more aggressively for runtime work.</param>
  /// <param name="callEdgeCount">
  /// Optional profile lookup for a call edge. A returned count is the observed execution count for
  /// that exact call site; <see langword="null"/> means no profile is available for the site and keeps
  /// the ordinary static budget. An explicit zero means the profiled edge was never taken and therefore
  /// earns no inline budget. O0268 can supply this lookup once profile loading/stable identities exist;
  /// keeping the lookup abstract here avoids coupling the inliner to that representation.
  /// </param>
  /// <param name="optimizeForSize">Whether to retain SIZE's strict instruction budget.</param>
  /// <param name="layout">Optional target footprint geometry; null uses the default IR estimate.</param>
  /// <param name="growthLedger">Optional shared duplication accounting for repeated middle-end sweeps.</param>
  public static int Run(IrModule module, bool optimizeForSpeed = false, Func<IrCall, ulong?>? callEdgeCount = null,
      bool optimizeForSize = false, IrInlineLayout? layout = null, IrInlineGrowthLedger? growthLedger = null)
    => RunSelected(module, _ => true, optimizeForSpeed, callEdgeCount, optimizeForSize, layout, growthLedger);

  internal static int RunSelected(IrModule module, Func<IrCall, bool> filter,
      bool optimizeForSpeed = false, Func<IrCall, ulong?>? callEdgeCount = null, bool optimizeForSize = false,
      IrInlineLayout? layout = null, IrInlineGrowthLedger? growthLedger = null) {
    ArgumentNullException.ThrowIfNull(module);
    ArgumentNullException.ThrowIfNull(filter);
    layout ??= IrInlineLayout.Default;
    growthLedger ??= new();
    var inlined = 0;
    foreach (var fn in module.Functions.ToList()) {   // clearing a variable can declare the fill routine
      // A function with an armed error handler is not duplicable, in either direction. Its blocks are
      // the target of a jump the CFG does not show, and IrBlockAddress is a CONSTANT - IrCloner maps
      // values, so a cloned handler address still points at the original function's block, which the
      // emitter then cannot find. Inlining into such a caller is no better: the handler's saved frame
      // describes a frame whose contents just changed underneath it.
      //
      // Inline assembly is the same kind of wall. It may name the caller's frame slots and BASIC
      // labels, so changing that frame by cloning another body into it is not a transformation the IR
      // can prove safe. The ordinary function pipeline already skips such bodies; the module inliner
      // must honour the same boundary rather than sneaking around it.
      if (fn.IsDeclaration || fn.HasErrorHandler || fn.HasInlineAsm)
        continue;
      var calls = fn.AllInstructions.OfType<IrCall>()
        .Where(call => filter(call) && call.Callee is IrFunction callee && !callee.HasErrorHandler && IsInlinable(callee, fn))
        .Select(call => (Call: call, Count: callEdgeCount?.Invoke(call))).ToList();
      // Capture edge counts before splitting blocks: later call ordinals and block identities can move.
      foreach (var (call, count) in calls) {
        if (call.Parent is null || call.Callee is not IrFunction callee)
          continue;
        var repeats = Repeats(call.Parent);
        if (repeats && !callee.ForceInline && !VariablesOf(callee).All(FrameVariables.ClearsCheaply))
          continue;
        var budget = optimizeForSize
          ? count is null ? SizeMaxCalleeInstructions
            : Math.Min(SizeMaxCalleeInstructions, InlineBudgetFor(call, false, count))
          : InlineBudgetFor(call, optimizeForSpeed, count);
        var calleeInstructions = callee.AllInstructions.Count();
        var growth = layout.GrowthBytes(calleeInstructions, call.ArgCount);
        var priorGrowth = growthLedger.GetGrowth(callee);
        // FORCEINLINE overrides the size and layout budget, never the legality checks above.
        if (!callee.ForceInline && !layout.Fits(fn, calleeInstructions, budget, growth, priorGrowth))
          continue;
        InlineCall(module, call, callee, fn, inlined, repeats);
        growthLedger.Record(callee, growth);
        ++inlined;
      }
    }
    return inlined;
  }

  /// <summary>
  /// Converts one edge count into the maximum body growth that edge has earned. The static inliner is
  /// deliberately binary: a callee is either under 64/256 instructions or it is not. A profile lets
  /// the budget follow payoff instead. Each execution is credited with two target-neutral units for
  /// eliminating CALL/RET plus one for every argument transfer; the accumulated credit is divided by
  /// a code-growth penalty and capped so even pathological profiles cannot inline an arbitrarily large
  /// body. SPEED halves the penalty and raises the cap, matching its existing willingness to spend size.
  /// </summary>
  private static int InlineBudgetFor(IrCall call, bool optimizeForSpeed, ulong? edgeCount) {
    if (edgeCount is null)
      return optimizeForSpeed ? SpeedMaxCalleeInstructions : DefaultMaxCalleeInstructions;

    var payoffPerExecution = 2UL + (ulong)call.ArgCount;
    var count = edgeCount.Value;
    var weightedPayoff = count > ulong.MaxValue / payoffPerExecution
      ? ulong.MaxValue
      : count * payoffPerExecution;
    var growthPenalty = optimizeForSpeed ? SpeedProfileGrowthPenalty : DefaultProfileGrowthPenalty;
    var earnedBudget = weightedPayoff / growthPenalty;
    var hardCap = optimizeForSpeed ? SpeedProfileMaxCalleeInstructions : ProfileMaxCalleeInstructions;
    return (int)Math.Min((ulong)hardCap, earnedBudget);
  }

  private static bool IsInlinable(IrFunction callee, IrFunction caller) =>
    !callee.IsDeclaration
    && !callee.NoInline                               // the source pinned it as a real call
    // ...and neither is a body holding inline assembly, for the same reason an error handler is not:
    // IrCloner has no case for IrInlineAsm and throws. The block is deliberately OPAQUE - it carries
    // its text and the operands the lowering bound, and nothing maps that through a clone - so the
    // attempt aborted the whole compile with "cannot clone IrInlineAsm" on any `!` block inside a SUB
    // small enough to inline, valid assembly included. Declining to inline it is the same trade
    // HasErrorHandler already makes, and it costs nothing: the block is an optimization barrier
    // wherever it sits.
    && !callee.HasInlineAsm
    && !ReferenceEquals(callee, caller)               // no direct recursion
    && (!callee.ForceInline || !ReachesRecursiveEdge(callee, caller));

  // A forced body may not expand indefinitely across pipeline rounds, including mutual recursion.
  private static bool ReachesRecursiveEdge(IrFunction callee, IrFunction caller) {
    var seen = new HashSet<IrFunction>();
    var pending = new Stack<IrFunction>();
    pending.Push(callee);
    while (pending.TryPop(out var function)) {
      if (!seen.Add(function))
        continue;
      foreach (var call in function.AllInstructions.OfType<IrCall>()) {
        if (call.Callee is not IrFunction target)
          continue;
        if (ReferenceEquals(target, callee) || ReferenceEquals(target, caller))
          return true;
        pending.Push(target);
      }
    }
    return false;
  }

  /// <summary>The variables a call of <paramref name="function"/> finds at zero.</summary>
  private static IEnumerable<IrAlloca> VariablesOf(IrFunction function)
    => function.AllInstructions.OfType<IrAlloca>().Where(slot => slot is { IsSourceVariable: true, HasUnobservableZeroStart: false });

  /// <summary>Whether control can come back to <paramref name="block"/>.</summary>
  private static bool Repeats(IrBasicBlock block) {
    var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<IrBasicBlock>(block.Successors);
    while (pending.TryPop(out var next)) {
      if (ReferenceEquals(next, block))
        return true;
      if (seen.Add(next))
        foreach (var successor in next.Successors)
          pending.Push(successor);
    }
    return false;
  }

  private static void InlineCall(IrModule module, IrCall call, IrFunction callee, IrFunction caller, int id, bool repeats) {
    var host = call.Parent!;
    var prefix = $"inl{id}.";

    // 1. split the host block at the call: everything after it becomes the continuation
    var cont = caller.CreateBlock(prefix + "cont");
    var after = host.Instructions.SkipWhile(i => !ReferenceEquals(i, call)).Skip(1).ToList();
    foreach (var inst in after) {
      host.Remove(inst);
      cont.Append(inst);
    }
    // the moved terminator now leaves from cont, so successor phis must name cont, not host
    foreach (var succ in cont.Successors)
      foreach (var phi in succ.Phis)
        phi.RenameIncomingBlock(host, cont);

    // 2. map parameters to the call arguments and clone the callee body in
    var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < callee.Parameters.Count; ++i)
      seed[callee.Parameters[i]] = call.GetOperand(1 + i);
    var variables = VariablesOf(callee).ToList();
    var slots = callee.AllInstructions.OfType<IrAlloca>().ToList();
    var blocks = IrCloner.Clone(caller, callee.Blocks, seed, prefix, out var values);

    // The callee's frame becomes part of the caller's, which is made once: its slots stand in the caller's
    // entry, and where the call can run again its variables start at zero there, not in the prologue (#1034).
    for (var i = 0; i < slots.Count; ++i) {
      var slot = (IrAlloca)values[slots[i]];
      slot.Parent!.Remove(slot);
      caller.Entry!.InsertAt(i, slot);
    }
    if (repeats)
      FrameVariables.Clear(module, variables.Select(variable => (IrAlloca)values[variable]), blocks[callee.Entry!].Instructions[0]);

    // 3. turn each cloned return into a branch to the continuation, collecting its value
    var returns = new List<(IrValue Value, IrBasicBlock From)>();
    foreach (var cloned in blocks.Values)
      if (cloned.Terminator is IrRet ret) {
        if (ret.HasValue)
          returns.Add((ret.Value!, cloned));
        ret.EraseFromParent();
        cloned.Append(new IrBr(cont));
      }

    // 4. wire the call's result and the entry edge
    if (!call.Type.IsVoid && returns.Count > 0) {
      if (returns.Count == 1) {
        call.ReplaceAllUsesWith(returns[0].Value);
      } else {
        var phi = new IrPhi(call.Type);
        cont.AppendPhi(phi);
        foreach (var (value, from) in returns)
          phi.AddIncoming(value, from);
        call.ReplaceAllUsesWith(phi);
      }
    }

    call.EraseFromParent();
    host.Append(new IrBr(blocks[callee.Entry!]));
  }
}
