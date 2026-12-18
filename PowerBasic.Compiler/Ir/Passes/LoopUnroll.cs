using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Loop unrolling in SSA IR.
///
/// <para>
/// O0130 selects a scalar version for short runtime loops before entering the O0063 prologue.
/// O0007 fully unrolls the narrow counted-loop shape emitted for <c>FOR i = a TO b [STEP c]</c>
/// when its trip count is a small compile-time constant. O0063 handles the complementary unit-stride
/// case whose trip count is only known at run time: it keeps the original loop as a prologue bounded
/// by <c>trips MOD factor</c> and follows it with a loop whose body has that many copies, so the loop
/// condition is tested once per group. A trip-count profile chooses the factor (O0272); otherwise
/// O0129 chooses it from the target cost model.
/// </para>
/// <para>
/// Both transforms are deliberately narrow. They accept a header holding only phis, one compare and
/// the conditional branch, plus a straight-line body/latch chain. Anything else declines, because an
/// unroller that is clever about which loops it recognises is an unroller that is eventually wrong
/// about one.
/// </para>
/// <para>
/// Full unrolling deletes the loop: each iteration's copy of the body is cloned with every header phi
/// mapped to its value at that iteration. O0066 additionally seeds the induction phi with the exact
/// literal for that copy instead of carrying the previous copy's increment node, so arithmetic and
/// addressing derived from the counter are immediately exposed to constant folding. What flows out of
/// the loop is each phi's value after the last iteration, which is what uses after the loop are
/// rewritten to. Runtime unrolling instead keeps both cycles single-entry, which is what lets the
/// loop passes after it - LICM above all - still recognise them; a merge block publishes the state
/// the code after the loop reads, whether the loop ran or not.
/// </para>
/// <para>
/// It is checked the way every IR pass here is: by rendering the IR back to BASIC before and after
/// and running both programs (<c>IrPassObservableEquivalenceTests</c>). Unrolling changes the code by
/// definition, so no statement about the code itself would mean anything - only the output can.
/// </para>
/// </summary>
public static class LoopUnroll {

  /// <summary>The most iterations to fully unroll; beyond this the code growth stops paying.</summary>
  private const int _MAX_TRIPS = 16;

  /// <summary>The most instructions an unrolled loop may become, counting every copy.</summary>
  private const int _MAX_INSTRUCTIONS = 192;

  /// <summary>O0130's unroll factor for packed candidates versioned after the late SIMD pass.</summary>
  private const int _DEFERRED_RUNTIME_FACTOR = 4;

  /// <summary>O0063's historical factor for callers without a target cost model.</summary>
  private const int _RUNTIME_FACTOR = 4;

  /// <summary>Unrolls what it can in <paramref name="fn"/>; returns how many loops it took.</summary>
  /// <param name="runtimeUnrolling">
  /// Whether O0063 may run. It always grows the code - a prologue loop plus the factor's copies of the body -
  /// and buys only cycles, so the pipeline allows it under <c>$OPTIMIZE SPEED</c> alone, like every
  /// other size-growing rewrite; before, the default objective unrolled every runtime-count loop.
  /// </param>
  /// <param name="packedVectorBytes">Native packed width; eligible runtime loops are reserved for O0146 and O0152.</param>
  /// <param name="fpReductionFlags">Relaxed floating-point permissions, supplied only on targets
  /// where breaking the recurrence is profitable. None keeps the original serial recurrence.</param>
  /// <param name="targetCost">O0129's factor model; null keeps the historical factor of four.</param>
  /// <param name="interleaveLoads">O0127: pair adjacent copies' loads when the target hides load latency.</param>
  public static int Run(IrFunction fn, bool runtimeUnrolling = true, int packedVectorBytes = 0,
      TargetCost? moduloCost = null, bool deferPackedRuntime = false,
      IrFastMathFlags fpReductionFlags = IrFastMathFlags.None, TargetCost? targetCost = null,
      bool interleaveLoads = false) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "unroll",
      (function, analyses) => Run(function, analyses, runtimeUnrolling, targetCost, interleaveLoads,
        packedVectorBytes, moduloCost, deferPackedRuntime, fpReductionFlags));
  }

  /// <summary>Runs unrolling with the pipeline-owned analysis cache.</summary>
  internal static IrPassResult Run(
      IrFunction fn, IrAnalysisManager analyses, bool runtimeUnrolling, TargetCost? targetCost,
      bool interleaveLoads = false, int packedVectorBytes = 0, TargetCost? moduloCost = null,
      bool deferPackedRuntime = false, IrFastMathFlags fpReductionFlags = IrFastMathFlags.None) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return IrPassResult.Unchanged;            // a fault can enter this function anywhere - see IrFunction

    // O0272 consumes runtime trip distributions before the compile-time-only full unroller. The two
    // transforms share this early loop slot because both want the pristine SSA loop shape and both
    // expose straight-line copies for the simplification passes that follow.
    var unrolled = ProfileGuidedLoopOptimization.Run(fn);
    if (unrolled > 0)
      analyses.Clear();
    foreach (var header in fn.Blocks.ToList()) {
      if (!ReferenceEquals(header.Parent, fn) || header.IsSourceEmptyLoopHeader)
        continue;
      // Keep O0007's established full-unroll policy: downstream constant folding and instruction
      // selection rely on these small loops being copied in full, not split into remainder/main.
      if (Match(fn, header) is { } loop && TryUnroll(fn, loop, interleaveLoads)) {
        ++unrolled;
        analyses.Clear();
        continue;
      }
      if (!runtimeUnrolling || targetCost is { Objective: not CostObjective.Speed }
          || IrProfileMetadata.IsLoopTripProfileConsumed(header)
          || MatchRuntime(fn, header, fpReductionFlags) is not { } runtime
          || deferPackedRuntime && MayBePacked(runtime)
          || PackedLoopVectorization.ShouldDeferRuntimeUnroll(runtime.Counter, runtime.Init, runtime.Limit,
            runtime.Test.Pred, runtime.Body, packedVectorBytes)
          || ReservePackedCandidate(fn, runtime, packedVectorBytes))
        continue;
      // O0130 always keeps a scalar version beside the prologue and the grouped copies, so every
      // factor is budgeted for the body plus its scalar clone.
      var size = runtime.Body.Sum(block => block.Instructions.Count);
      var budget = _MAX_INSTRUCTIONS / size - 2;
      int factor;
      if (ProfileGuidedLoopOptimization.HasTripProfile(header)) {
        factor = ProfileGuidedLoopOptimization.ChooseRuntimeUnrollFactor(header, budget);
        if (factor == 0)
          factor = ProfileGuidedLoopOptimization.ChooseRuntimeVersionFactor(header,
            (_MAX_INSTRUCTIONS - header.Instructions.Count - 3) / size - 2);
      } else if (IsConstantFpReduction(runtime)) {
        factor = budget >= _RUNTIME_FACTOR ? _RUNTIME_FACTOR : 0;   // O0344's proved constant reduction
      } else {
        factor = SelectFactor(runtime, targetCost, analyses);
        while (factor > 1 && factor > budget)
          factor /= 2;
      }
      if (factor > 1 && TryRuntimeUnroll(fn, runtime, factor, fpReductionFlags, moduloCost: moduloCost,
            interleaveLoads: interleaveLoads)) {
        IrProfileMetadata.RemoveLoopTripCounts(header);
        ++unrolled;
        analyses.Clear();
      }
    }
    return unrolled == 0 ? IrPassResult.Unchanged : IrPassResult.Changed(unrolled);
  }

  private const int _PREFIX_TRIPS = 4;
  private const int _PREFIX_MAX_PHIS = 8;
  private const int _PREFIX_MAX_BODY = 32;

  /// <summary>
  /// O0133: execute a bounded prefix of a pure counted loop, then seed its original header with
  /// the exact state selected by the runtime bound. No copied body instructions execute at runtime.
  /// </summary>
  public static int RunPrefixEvaluation(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var count = 0;
    foreach (var header in fn.Blocks.ToList()) {
      if (header.IsSourceEmptyLoopHeader || MatchRuntime(fn, header, IrFastMathFlags.None) is not { } loop
          || IsCompileTimeConstant(loop.Init) && IsCompileTimeConstant(loop.Limit)
          || loop.Phis.Count is < 2 or > _PREFIX_MAX_PHIS
          || loop.Body.Sum(b => b.Instructions.Count) > _PREFIX_MAX_BODY)
        continue;
      if (EvaluatePrefix(loop) is not { Count: >= 3 } states)
        continue;
      MaterializePrefix(fn, loop, states);
      ++count;
    }
    return count;
  }

  /// <summary>Compute complete iteration states without modifying the original IR or its use-lists.</summary>
  private static List<Dictionary<IrValue, IrConstantInt>>? EvaluatePrefix(RuntimeLoop loop) {
    var initial = new Dictionary<IrValue, IrConstantInt>(ReferenceEqualityComparer.Instance);
    foreach (var phi in loop.Phis) {
      if (!IsPrefixInteger(phi.Type) || ResolvePrefixConstant(phi.IncomingFrom(loop.Preheader)!, 8) is not { } c)
        return null;
      initial.Add(phi, c);
    }

    var states = new List<Dictionary<IrValue, IrConstantInt>> { initial };
    for (var trip = 0; trip < _PREFIX_TRIPS; ++trip) {
      if (EvaluateIteration(loop, states[^1]) is not { } next)
        break;
      states.Add(next);
    }
    return states;
  }

  private static bool IsPrefixInteger(IrType type) => type.IsInteger && type.Bits is 1 or 8 or 16 or 32 or 64;

  private static IrConstantInt? ResolvePrefixConstant(IrValue value, int remaining) {
    if (!IsPrefixInteger(value.Type))
      return null;
    if (value is IrConstantInt literal)
      return literal;
    if (remaining > 0 && value is IrCast cast && ResolvePrefixConstant(cast.Value, remaining - 1) is { } operand)
      return FoldPrefixInstruction(cast, [operand]);
    return null;
  }

  private static Dictionary<IrValue, IrConstantInt>? EvaluateIteration(
      RuntimeLoop loop, Dictionary<IrValue, IrConstantInt> state) {
    var values = new Dictionary<IrValue, IrConstantInt>(state, ReferenceEqualityComparer.Instance);
    foreach (var block in loop.Body)
      foreach (var inst in block.Instructions) {
        if (inst is IrBr)
          continue;
        // A select does not require the value of its unchosen operand. An opaque runtime
        // argument on that arm can become relevant later without preventing earlier snapshots.
        if (inst is IrSelect choice) {
          if (!IsPrefixInteger(choice.Type) || Resolve(choice.Condition, values) is not { } condition
              || Resolve(condition.IsZero ? choice.IfFalse : choice.IfTrue, values) is not { } selected)
            return null;
          values.Add(inst, selected);
          continue;
        }
        var operands = new List<IrConstantInt>();
        foreach (var operand in inst.Operands) {
          if ((Resolve(operand, values)) is not { } known)
            return null;
          operands.Add(known);
        }
        if (FoldPrefixInstruction(inst, operands) is not { } result)
          return null;
        values.Add(inst, result);
      }

    var next = new Dictionary<IrValue, IrConstantInt>(ReferenceEqualityComparer.Instance);
    foreach (var phi in loop.Phis) {
      var incoming = phi.IncomingFrom(loop.Latch)!;
      if ((Resolve(incoming, values)) is not { } known)
        return null;
      next.Add(phi, known);
    }
    return next;
  }

  private static IrConstantInt? Resolve(IrValue value, Dictionary<IrValue, IrConstantInt> values)
    => values.GetValueOrDefault(value) ?? ResolvePrefixConstant(value, 8);

  private static IrConstantInt? FoldPrefixInstruction(IrInstruction inst, IReadOnlyList<IrConstantInt> operands) {
    if (!IsPrefixInteger(inst.Type))
      return null;
    // Divisions/remainders can trap on target-specific overflow; neither speculate nor erase them.
    IrInstruction? temporary = inst switch {
      IrBinary b when b.Op is IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
          or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor
          or IrBinaryOp.Shl or IrBinaryOp.LShr or IrBinaryOp.AShr
        => new IrBinary(b.Op, operands[0], operands[1]),
      IrCmp c => new IrCmp(c.Pred, operands[0], operands[1]),
      IrCast c when c.Op is IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt
        => new IrCast(c.Op, operands[0], c.Type),
      _ => null,
    };
    if (temporary is null)
      return null;
    try {
      return IrConstFold.TryFold(temporary) as IrConstantInt;
    } finally {
      temporary.DropOperandUses();
    }
  }

  private static void MaterializePrefix(
      IrFunction fn, RuntimeLoop loop, IReadOnlyList<Dictionary<IrValue, IrConstantInt>> states) {
    var suffix = loop.Header.ProfileId;
    var join = fn.CreateBlock($"prefix.join.{suffix}");
    var guards = new List<IrBasicBlock>();
    for (var i = 0; i < states.Count - 1; ++i)
      guards.Add(fn.CreateBlock($"prefix.guard.{suffix}.{i}"));
    var done = fn.CreateBlock($"prefix.done.{suffix}");
    done.Append(new IrBr(join));

    // Each failed original comparison selects the state before that iteration. The all-true
    // path selects the final snapshot. Testing in order also preserves modular counter wrap.
    for (var i = 0; i < guards.Count; ++i) {
      var test = guards[i].Append(new IrCmp(loop.Test.Pred, states[i][loop.Counter], loop.Limit));
      guards[i].Append(new IrCondBr(test, i + 1 < guards.Count ? guards[i + 1] : done, join));
    }

    foreach (var phi in loop.Phis) {
      var seed = join.AppendPhi(new IrPhi(phi.Type) { Name = phi.Name });
      for (var i = 0; i < guards.Count; ++i)
        seed.AddIncoming(states[i][phi], guards[i]);
      seed.AddIncoming(states[^1][phi], done);
      phi.RemoveIncoming(loop.Preheader);
      phi.AddIncoming(seed, join);
    }
    join.Append(new IrBr(loop.Header));
    Retarget(loop.Preheader, guards[0]);
  }

  // Integer recovery and CFG cleanup can expose the exact packed shape later. Reserve this narrow
  // class rather than cloning its memory operations four times before the vectorizer sees them.
  private static bool ReservePackedCandidate(IrFunction fn, RuntimeLoop loop, int vectorBytes) {
    if (vectorBytes < 8 || fn.HasInlineAsm || loop.Counter.Type != IrType.I16
        || loop.Init is not IrConstantInt || !loop.Ascending || loop.Phis.Count != 1)
      return false;
    var instructions = loop.Body.SelectMany(block => block.Instructions).ToList();
    return !instructions.Any(i => i is IrCall)
      && instructions.OfType<IrStore>().ToList() is [{ Value: IrBinary { Type: { IsInteger: true, Bits: 16 } } operation }]
      && PackedLoopVectorization.KernelFor(operation.Op) is not null
      && instructions.OfType<IrLoad>().ToList() is [{ Type: { IsInteger: true, Bits: 16 } },
        { Type: { IsInteger: true, Bits: 16 } }];
  }

  /// <summary>
  /// Native SIMD candidates were kept intact until the late packed pass, so address and arithmetic
  /// simplification can expose the elementwise operation. Version the survivors here, where adding
  /// a runtime declaration cannot invalidate the ordinary function-pass enumeration.
  /// </summary>
  internal static int RunDeferredRuntimeVersions(IrFunction fn, int vectorBytes) {
    if (fn.HasErrorHandler || fn.HasInlineAsm || fn.Module is null)
      return 0;
    var changed = 0;
    foreach (var header in fn.Blocks.ToList())
      // A loop O0272 already versioned from its profile keeps that decision; its scalar fallback
      // must not receive a second packed version.
      if (!header.IsSourceEmptyLoopHeader && !IrProfileMetadata.IsLoopTripProfileConsumed(header)
          && MatchRuntime(fn, header, IrFastMathFlags.None) is { } loop && MayBePacked(loop)
          && !IsCompileTimeConstant(loop.Limit)
          && (_DEFERRED_RUNTIME_FACTOR + 2) * loop.Body.Sum(block => block.Instructions.Count) <= _MAX_INSTRUCTIONS
          && TryRuntimeUnroll(fn, loop, _DEFERRED_RUNTIME_FACTOR, IrFastMathFlags.None, PackedLoopVectorization.PlanRuntime(loop.Counter,
            loop.Init, loop.Body, vectorBytes)))
        ++changed;
    return changed;
  }

  private static bool MayBePacked(RuntimeLoop loop)
    => loop.Ascending && loop.Test.Pred == IrCmpPred.Sle && loop.Counter.Type == IrType.I16
      && loop.Phis.Count == 1 && IsCompileTimeConstant(loop.Init)
      && loop.Body.SelectMany(b => b.Instructions).Any(i => i is IrStore)
      && loop.Body.SelectMany(b => b.Instructions).OfType<IrLoad>().Any();

  /// <summary>A recognized constant-trip counted loop.</summary>
  private sealed record Loop(
    IrBasicBlock Header, IReadOnlyList<IrBasicBlock> Body, IrBasicBlock Latch,
    IrBasicBlock Preheader, IrBasicBlock Exit, IrPhi Counter,
    IrConstantInt CounterInit, IrConstantInt CounterStep, int Trips);

  /// <summary>A recognized unit-stride loop eligible for bounded four-copy unrolling.</summary>
  private sealed record RuntimeLoop(
    IrBasicBlock Header, IReadOnlyList<IrBasicBlock> Body, IrBasicBlock Latch,
    IrBasicBlock Preheader, IrBasicBlock Exit, IReadOnlyList<IrPhi> Phis,
    IrPhi Counter, IrCmp Test, IrValue Init, IrValue Limit, bool Ascending) {
    /// <summary>O0344 proved a long constant floating-point reduction that it may reassociate.</summary>
    public bool IsConstantFpReduction { get; init; }
  }

  private static bool IsConstantFpReduction(RuntimeLoop loop) => loop.IsConstantFpReduction;

  private static Loop? Match(IrFunction fn, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr branch || branch.Condition is not IrCmp test)
      return null;

    // the header holds phis, the compare and the branch - nothing else, so there is no work in it to
    // be duplicated or lost
    var phis = header.Instructions.OfType<IrPhi>().ToList();
    if (header.Instructions.Count != phis.Count + 2
        || !ReferenceEquals(header.Instructions[^1], branch)
        || !ReferenceEquals(header.Instructions[^2], test))
      return null;

    var predecessors = fn.Blocks.Where(b => b.Terminator is { } t && t.Successors.Contains(header)).ToList();
    if (predecessors.Count != 2)
      return null;

    // The body is the straight-line chain from the true edge until something branches back to the
    // header - and that block is the LATCH. Picking the latch out of the header's predecessors
    // instead does not work: the PREHEADER also ends in an unconditional branch to the header, and
    // is indistinguishable from a latch by its terminator alone. Walking forward decides it.
    var exit = branch.IfFalse;
    var bodyBlocks = new List<IrBasicBlock>();
    IrBasicBlock? latch = null;
    for (var at = branch.IfTrue; latch is null; ) {
      if (ReferenceEquals(at, header) || bodyBlocks.Contains(at))
        return null;          // the chain leaves the loop or goes round twice
      bodyBlocks.Add(at);
      if (at.Terminator is not IrBr onward)
        return null;          // control flow of its own: this pass copies, it does not reason
      if (ReferenceEquals(onward.Target, header))
        latch = at;
      else
        at = onward.Target;
    }

    var preheader = predecessors.SingleOrDefault(b => !ReferenceEquals(b, latch));
    if (preheader is null || predecessors.Count != 2)
      return null;
    // The preheader is REWIRED to fall into the first unrolled copy (Retarget below), which replaces
    // its terminator outright - so it has to be an unconditional branch, and a conditional one is not
    // a shape to work around but a loop to leave alone until the branch resolves. It cost a
    // miscompile to learn: LoopUnswitch clones a loop under a condition it could not fold, leaving a
    // header whose preheader ends in `condbr c, this-clone, that-clone`; unrolling it dropped the
    // condition and ran the clone specialized for the arm that was NOT taken. The next sweep folds
    // the condition and unrolls the survivor, so nothing is lost but the round trip.
    if (preheader.Terminator is not IrBr)
      return null;
    if (ReferenceEquals(exit, header) || bodyBlocks.Contains(exit))
      return null;
    // only the header may be entered from outside the chain
    foreach (var block in fn.Blocks)
      if (!bodyBlocks.Contains(block) && !ReferenceEquals(block, header) && block.Terminator is { } outside)
        foreach (var successor in outside.Successors)
          if (bodyBlocks.Contains(successor))
            return null;

    // the counter is the phi the test looks at, against a constant limit
    if (test.Lhs is not IrPhi counter || !phis.Contains(counter) || test.Rhs is not IrConstantInt limit)
      return null;
    if (counter.IncomingFrom(preheader) is not IrConstantInt init)
      return null;
    if (counter.IncomingFrom(latch) is not IrBinary { Op: IrBinaryOp.Add } next
        || next.Rhs is not IrConstantInt step || !ReferenceEquals(next.Lhs, counter) || step.Value == 0)
      return null;

    // nothing inside may be read outside except through the phis, whose value on exit this transform
    // knows; a body value read after the loop would need a phi this pass does not build
    foreach (var block in bodyBlocks)
      foreach (var instruction in block.Instructions)
        foreach (var user in instruction.Users)
          if (user.Parent is { } where && !bodyBlocks.Contains(where) && !ReferenceEquals(where, header))
            return null;

    var trips = TripCount(counter.Type, init, step, limit, test.Pred);
    var size = bodyBlocks.Sum(b => b.Instructions.Count);
    if (trips is not { } count || count == 0 || (count + 1) * size > _MAX_INSTRUCTIONS)
      return null;

    return new(header, bodyBlocks, latch, preheader, exit, counter, init, step, count);
  }

  /// <summary>
  /// Matches O0063's safe core: a variable-trip, unit-stride integer FOR loop. Unit stride is not an
  /// arbitrary first slice. With a larger modular step, PB can jump across the comparison boundary,
  /// wrap, and become true again; the mathematical quotient of <c>(limit-init)/step</c> then is not
  /// the machine loop's trip count. With +/-1 the boundary cannot be skipped, and fixed-width wrap is
  /// preserved because both the trip remainder and the counter itself are computed in their original
  /// integer width.
  /// </summary>
  private static RuntimeLoop? MatchRuntime(IrFunction fn, IrBasicBlock header, IrFastMathFlags fpReductionFlags) {
    if (header.Terminator is not IrCondBr branch || branch.Condition is not IrCmp test)
      return null;

    var phis = header.Instructions.OfType<IrPhi>().ToList();
    if (header.Instructions.Count != phis.Count + 2
        || !ReferenceEquals(header.Instructions[^1], branch)
        || !ReferenceEquals(header.Instructions[^2], test))
      return null;

    var predecessors = fn.Blocks.Where(b => b.Terminator is { } t && t.Successors.Contains(header)).ToList();
    if (predecessors.Count != 2)
      return null;

    var exit = branch.IfFalse;
    var bodyBlocks = new List<IrBasicBlock>();
    IrBasicBlock? latch = null;
    for (var at = branch.IfTrue; latch is null; ) {
      if (ReferenceEquals(at, header) || bodyBlocks.Contains(at))
        return null;
      bodyBlocks.Add(at);
      if (at.Phis.Any() || at.Terminator is not IrBr onward)
        return null;
      if (ReferenceEquals(onward.Target, header))
        latch = at;
      else
        at = onward.Target;
    }

    var preheader = predecessors.SingleOrDefault(b => !ReferenceEquals(b, latch));
    if (preheader is null || preheader.Terminator is not IrBr)
      return null;
    if (ReferenceEquals(exit, header) || bodyBlocks.Contains(exit))
      return null;

    foreach (var block in fn.Blocks)
      if (!bodyBlocks.Contains(block) && !ReferenceEquals(block, header) && block.Terminator is { } outside)
        foreach (var successor in outside.Successors)
          if (bodyBlocks.Contains(successor))
            return null;

    if (test.Lhs is not IrPhi counter || !phis.Contains(counter))
      return null;
    // The prologue keeps the header but replaces its bound, so the original comparison stops being
    // the loop's exit condition. Anything else reading it - a body compare GVN merged into it on an
    // earlier sweep, say - would read a value that no longer means what it did.
    if (test.Users.Count != 1 || !ReferenceEquals(test.Users[0], branch))
      return null;
    var limit = test.Rhs;
    if (limit is IrInstruction { Parent: { } limitBlock }
        && (ReferenceEquals(limitBlock, header) || bodyBlocks.Contains(limitBlock)))
      return null;                                  // the bound has to be loop invariant

    var init = counter.IncomingFrom(preheader);
    if (init is null)
      return null;
    if (counter.IncomingFrom(latch) is not IrBinary { Op: IrBinaryOp.Add } next
        || next.Rhs is not IrConstantInt step || !ReferenceEquals(next.Lhs, counter))
      return null;

    var ascending = step.Value == 1 && test.Pred is IrCmpPred.Sle or IrCmpPred.Ule;
    var descending = step.Value == -1 && test.Pred == IrCmpPred.Sge;
    if (!ascending && !descending)
      return null;

    // O0007 normally owns constant-trip loops. O0129 prices the remaining ones (SelectFactor), and
    // O0344 may reassociate a long constant reduction only after proving its complete trip count below.
    var constantBound = IsCompileTimeConstant(init) && IsCompileTimeConstant(limit);

    foreach (var phi in phis)
      if (phi.IncomingFrom(preheader) is null || phi.IncomingFrom(latch) is null)
        return null;

    foreach (var block in bodyBlocks)
      foreach (var instruction in block.Instructions)
        foreach (var user in instruction.Users)
          if (user.Parent is { } where && !bodyBlocks.Contains(where) && !ReferenceEquals(where, header))
            return null;

    var addressTaken = fn.AddressTakenBlocks();
    if (addressTaken.Contains(preheader) || addressTaken.Contains(header) || addressTaken.Overlaps(bodyBlocks)
        || counter.Type is not { IsInteger: true, Bits: >= 8 })
      return null;

    var match = new RuntimeLoop(header, bodyBlocks, latch, preheader, exit, phis, counter, test, init, limit, ascending);
    if (constantBound && fpReductionFlags != IrFastMathFlags.None) {
      var inside = new HashSet<IrBasicBlock>(bodyBlocks, ReferenceEqualityComparer.Instance) { header };
      if (FindFpReduction(fn, match, inside, fpReductionFlags) is not null) {
        if (CountedLoop.Match(fn, header) is not { Trips: > _MAX_TRIPS } counted || !counted.RunsItsFullCount(fn))
          return null;
        return match with { IsConstantFpReduction = true };
      }
    }
    return match;
  }

  // MatchRuntime proves legality only. O0129 prices that shape before any CFG mutation.
  private static int SelectFactor(RuntimeLoop loop, TargetCost? cost, IrAnalysisManager analyses) {
    var size = loop.Body.Sum(b => b.Instructions.Count);
    if (size >= _MAX_INSTRUCTIONS)
      return 1;
    var constantBounds = IsCompileTimeConstant(loop.Init) && IsCompileTimeConstant(loop.Limit);
    if (cost is null)
      return !constantBounds && (_RUNTIME_FACTOR + 1L) * size <= _MAX_INSTRUCTIONS
        ? _RUNTIME_FACTOR : 1;

    int factor;
    if (constantBounds) {
      // O0026 and O0030 consume the original counter-indexed address form after Standard.
      // Newly eligible constant-trip array loops must reach those transforms before any scalar
      // duplication; the historical runtime-unroll path is unaffected by this reservation.
      if (loop.Body.SelectMany(block => block.Instructions).Any(instruction => instruction is IrGep or IrFarPtr))
        return 1;
      var natural = analyses.Get(IrAnalyses.Loops).LoopFor(loop.Header);
      if (natural is null || analyses.Get(IrAnalyses.ScalarEvolution).ExactTripCount(natural) is not { } trips
          || trips <= 0)
        return 1; // casts may fold on a later sweep; do not treat an unproved constant as unknown
      factor = PriceLoop(loop, cost, trips);
    } else
      factor = PriceLoop(loop, cost, 0);

    // Keep the original prologue plus all main copies within the independent IR growth limit.
    while (factor > 1 && (factor + 1L) * size > _MAX_INSTRUCTIONS)
      factor /= 2;
    return factor;
  }

  private static int PriceLoop(RuntimeLoop loop, TargetCost cost, long trips) {
    var instructions = loop.Body.SelectMany(block => block.Instructions).ToArray();
    var bodyBytes = 4 * instructions.Count(instruction => !instruction.IsTerminator);
    var latency = 1;
    foreach (var instruction in instructions)
      latency = Math.Max(latency, instruction switch {
        IrBinary { Op: IrBinaryOp.Mul } => cost.Mul16Cycles,
        IrBinary { Op: IrBinaryOp.SDiv or IrBinaryOp.UDiv or IrBinaryOp.SRem or IrBinaryOp.URem }
          => cost.Div16Cycles,
        IrBinary { Op: IrBinaryOp.FMul } => cost.X87MultiplyCycles,
        IrBinary { Op: IrBinaryOp.FDiv } => cost.X87DivideCycles,
        IrCall => int.MaxValue, // opaque call: no bounded latency or register-clobber estimate
        _ => 1,
      });
    return cost.PartialUnrollFactor(trips, bodyBytes, PeakLiveValues(loop, instructions), latency);
  }

  private static int PeakLiveValues(RuntimeLoop loop, IReadOnlyList<IrInstruction> instructions) {
    // All latch values and the loop invariant bound must survive to the next test. Walking the
    // straight-line body backwards gives a target-neutral estimate of simultaneous SSA values.
    var live = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    foreach (var phi in loop.Phis)
      if (phi.IncomingFrom(loop.Latch) is IrInstruction or IrArgument)
        live.Add(phi.IncomingFrom(loop.Latch)!);
    if (loop.Limit is IrInstruction or IrArgument)
      live.Add(loop.Limit);
    var peak = live.Count;
    for (var index = instructions.Count - 1; index >= 0; --index) {
      var instruction = instructions[index];
      live.Remove(instruction);
      foreach (var operand in instruction.Operands)
        if (operand is IrInstruction or IrArgument)
          live.Add(operand);
      peak = Math.Max(peak, live.Count);
    }
    return Math.Max(peak, loop.Phis.Count);
  }

  /// <summary>Whether the value is a literal, including one the lowering wrapped in width casts.</summary>
  private static bool IsCompileTimeConstant(IrValue value) => value switch {
    IrConstant => true,
    IrCast cast => IsCompileTimeConstant(cast.Value),
    _ => false,
  };

  /// <summary>Only unroll small, wrap-free counts: the cloned counter literals must remain exact.</summary>
  private static int? TripCount(IrType type, IrConstantInt init, IrConstantInt step,
      IrConstantInt limit, IrCmpPred pred) {
    if (pred is not (IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge
        or IrCmpPred.Eq or IrCmpPred.Ne)
        || !Equals(init.Type, type) || !Equals(step.Type, type) || !Equals(limit.Type, type)
        || IrTripCount.Calculate(type, init.Value, limit.Value, step.Value, pred) is not { } count
        || count > _MAX_TRIPS)
      return null;

    // Keep the historical short-sized unroll budget, and additionally respect narrower counters.
    var range = ValueRange.OfType(type.WithSign(true));
    var last = (Int128)init.Value + (Int128)step.Value * count;
    if (!range.Contains(init.Value) || !range.Contains(step.Value) || !range.Contains(limit.Value)
        || last < Math.Max(range.Lo, short.MinValue) || last > Math.Min(range.Hi, short.MaxValue))
      return null;
    return (int)count;
  }

  /// <summary>Points a block's terminator at <paramref name="target"/>, replacing whatever it was.</summary>
  private static void Retarget(IrBasicBlock block, IrBasicBlock target) {
    if (block.Terminator is { } existing)
      block.Remove(existing);
    block.Append(new IrBr(target));
  }

  private static bool TryUnroll(IrFunction fn, Loop loop, bool interleaveLoads) {
    var phis = loop.Header.Instructions.OfType<IrPhi>().ToList();

    // each phi's value at the start of the iteration about to be cloned
    var current = new Dictionary<IrPhi, IrValue>(ReferenceEqualityComparer.Instance);
    foreach (var phi in phis) {
      if (phi.IncomingFrom(loop.Preheader) is not { } entry)
        return false;
      current[phi] = entry;
    }

    // O0066: the induction value is not merely derivable for every copy, it is already KNOWN here.
    // Keep it as a literal instead of threading the previous copy's cloned `counter + step` through
    // the next seed. That makes every counter-derived expression local constant-folding material and
    // also makes the value after the fully-unrolled loop a literal.
    var counterValue = loop.CounterInit.Value;

    IrBasicBlock? first = null, previousLatch = null;
    var interleave = interleaveLoads && LoopInterleaving.CanInterleave(loop.Body);
    IReadOnlyList<IrBasicBlock>? previousCopy = null;
    for (var trip = 0; trip < loop.Trips; ++trip) {
      current[loop.Counter] = new IrConstantInt(loop.Counter.Type, counterValue);

      var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
      foreach (var phi in phis)
        seed[phi] = current[phi];
      var clones = IrCloner.Clone(fn, loop.Body, seed, $"unroll{trip}.");
      if (interleave) {
        var copy = loop.Body.Select(b => clones[b]).ToArray();
        if (previousCopy is not null) {
          LoopInterleaving.TryInterleave(previousCopy, copy);
          previousCopy = null;
        } else
          previousCopy = copy;
      }

      // the copies run one after another: the previous iteration's latch falls into this one's entry
      first ??= clones[loop.Body[0]];
      if (previousLatch is not null)
        Retarget(previousLatch, clones[loop.Body[0]]);
      previousLatch = clones[loop.Latch];

      // what each phi carries into the NEXT iteration is what this copy computed for it, which is
      // the clone of the value the latch edge named
      var carried = new Dictionary<IrPhi, IrValue>(ReferenceEqualityComparer.Instance);
      foreach (var phi in phis) {
        var latched = phi.IncomingFrom(loop.Latch)!;
        carried[phi] = seed.GetValueOrDefault(latched, latched);
      }
      foreach (var phi in phis)
        current[phi] = carried[phi];

      counterValue += loop.CounterStep.Value;
      current[loop.Counter] = new IrConstantInt(loop.Counter.Type, counterValue);
    }
    if (first is null || previousLatch is null)
      return false;
    Retarget(previousLatch, loop.Exit);

    // uses after the loop see the value each phi ended on
    foreach (var phi in phis)
      phi.ReplaceAllUsesWith(current[phi]);

    Retarget(loop.Preheader, first);
    foreach (var phi in loop.Exit.Instructions.OfType<IrPhi>())
      phi.RenameIncomingBlock(loop.Header, previousLatch);

    foreach (var block in loop.Body)
      fn.RemoveBlock(block);
    fn.RemoveBlock(loop.Header);
    return true;
  }

  /// <summary>
  /// O0063/O0129/O0272: unroll a unit-stride loop by the selected bounded power-of-two factor.
  ///
  /// <para>
  /// The shape is the conventional one for a count that is only known at run time. A zero-trip guard
  /// runs the original entry test; the ORIGINAL loop is then kept as a prologue bounded by
  /// <c>trips MOD factor</c>, and a second loop follows whose body has that many copies, so its
  /// test runs once per group. Nothing here is shared between the two, which is the point:
  /// both loops keep one header and one entry, and that is the only shape the dominator-based loop
  /// machinery downstream - LICM, GVN, the counted-loop recognisers - is able to reason about.
  /// Duff's own computed entry would instead give one cycle four entry points; the IR stays valid,
  /// but every loop pass after this one declines it and loop-invariant work ends up recomputed in
  /// each copy.
  /// </para>
  /// </summary>
  private static bool TryRuntimeUnroll(IrFunction fn, RuntimeLoop loop, int factor,
      IrFastMathFlags fpReductionFlags, PackedLoopVectorization.RuntimeVersion? packed = null,
      TargetCost? moduloCost = null, bool interleaveLoads = false) {
    if (loop.Header.Terminator is not IrCondBr headerBranch)
      return false;

    var entry = new Dictionary<IrPhi, IrValue>(ReferenceEqualityComparer.Instance);
    var latched = new Dictionary<IrPhi, IrValue>(ReferenceEqualityComparer.Instance);
    foreach (var phi in loop.Phis) {
      if (phi.IncomingFrom(loop.Preheader) is not { } first || phi.IncomingFrom(loop.Latch) is not { } next)
        return false;
      entry[phi] = first;
      latched[phi] = next;
    }

    // Record the uses that are genuinely outside the loop BEFORE the new blocks exist. They have to
    // read the merge block: the initial state on the zero-trip edge, the state after the last group
    // otherwise. The old header phi would dominate neither path once the guard is in front of it.
    var inside = new HashSet<IrBasicBlock>(loop.Body, ReferenceEqualityComparer.Instance) { loop.Header };
    var reductionInfo = FindFpReduction(fn, loop, inside, fpReductionFlags);
    var reduction = reductionInfo?.Accumulator;
    var outsideUses = new Dictionary<IrPhi, List<(IrInstruction User, int Operand)>>(ReferenceEqualityComparer.Instance);
    foreach (var phi in loop.Phis) {
      var uses = new List<(IrInstruction, int)>();
      foreach (var block in fn.Blocks)
        if (!inside.Contains(block))
          foreach (var instruction in block.Instructions)
            for (var i = 0; i < instruction.Operands.Count; ++i)
              if (ReferenceEquals(instruction.GetOperand(i), phi))
                uses.Add((instruction, i));
      outsideUses[phi] = uses;
    }

    var pred = loop.Test.Pred;
    var isSourceCondition = loop.Test.IsSourceCondition;
    var stem = UniqueStem(fn, factor);
    var guard = fn.CreateBlock($"{stem}.guard");
    var dispatch = fn.CreateBlock($"{stem}.dispatch");
    var setup = fn.CreateBlock($"{stem}.setup");
    var main = fn.CreateBlock($"{stem}.main");
    var merge = fn.CreateBlock($"{stem}.exit");

    // the guard is the original entry test, so a loop that never ran still never runs
    var guardTest = guard.Append(new IrCmp(pred, loop.Init, loop.Limit) { IsSourceCondition = isSourceCondition });
    guard.Append(new IrCondBr(guardTest, dispatch, merge));

    // O0130: keep an untouched scalar version for counts smaller than one group. Clone before
    // changing the original header to the remainder test.
    var scalar = IrCloner.Clone(fn, [loop.Header, .. loop.Body],
      new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance), $"{stem}.scalar.", out var scalarValues);
    var scalarHeader = scalar[loop.Header];
    foreach (var phi in scalarHeader.Phis)
      phi.RenameIncomingBlock(loop.Preheader, dispatch);
    ((IrCondBr)scalarHeader.Terminator!).IfFalse = merge;

    // For a unit stride the exact finite trip count is distance + 1, and computing it in the
    // counter's own width is intentional rather than sloppy: wrap is modulo 2^bits and 2^bits is
    // divisible by the selected factor, so its low bits encode the mathematical remainder even at the
    // signed edge. The prologue therefore stops at init + step * (trips MOD factor), which an equality
    // test reaches exactly - a relational one could be fooled by the same wrap.
    var distance = dispatch.Append(new IrBinary(IrBinaryOp.Sub,
      loop.Ascending ? loop.Limit : loop.Init,
      loop.Ascending ? loop.Init : loop.Limit));
    // After a successful entry comparison the unsigned distance is exact, even if the
    // signed subtraction crossed zero. Comparing distance rather than distance + 1 also
    // avoids overflow for the full-width range.
    var longEnough = dispatch.Append(new IrCmp(IrCmpPred.Uge, distance,
      new IrConstantInt(loop.Counter.Type, factor - 1)));
    var packedExit = packed is null ? null : fn.CreateBlock($"{stem}.packed");
    var packedDispatch = packed is null ? setup : fn.CreateBlock($"{stem}.packed.guard");
    dispatch.Append(new IrCondBr(longEnough, packedDispatch, scalarHeader));
    IrValue? packedCounter = null;
    if (packed is not null && packedExit is not null) {
      // The unsigned distance is already exact. A bounded interval proves the kernel's
      // count, address ranges and final increment; all other counts keep the scalar versions.
      var min = packedDispatch.Append(new IrCmp(IrCmpPred.Uge, distance,
        new IrConstantInt(loop.Counter.Type, packed.MinimumCount - 1)));
      var max = packedDispatch.Append(new IrCmp(IrCmpPred.Ule, distance,
        new IrConstantInt(loop.Counter.Type, packed.MaximumCount - 1)));
      var canPack = packedDispatch.Append(new IrBinary(IrBinaryOp.And, min, max));
      packedDispatch.Append(new IrCondBr(canPack, packedExit, setup));
      var count = packedExit.Append(new IrBinary(IrBinaryOp.Add, distance,
        new IrConstantInt(loop.Counter.Type, 1)));
      packedCounter = packedExit.Append(new IrBinary(IrBinaryOp.Add, loop.Limit,
        new IrConstantInt(loop.Counter.Type, 1)));
      var jump = packedExit.Append(new IrBr(merge));
      PackedLoopVectorization.EmitRuntime(fn.Module!, packedExit, jump, packed, count);
    }
    var trips = setup.Append(new IrBinary(IrBinaryOp.Add, distance, new IrConstantInt(loop.Counter.Type, 1)));
    var remainder = setup.Append(new IrBinary(IrBinaryOp.And, trips, new IrConstantInt(loop.Counter.Type, factor - 1)));
    var prologueEnd = setup.Append(new IrBinary(
      loop.Ascending ? IrBinaryOp.Add : IrBinaryOp.Sub, loop.Init, remainder));
    setup.Append(new IrBr(loop.Header));

    // the original loop, kept whole, is the prologue - only its bound and its exit change
    Retarget(loop.Preheader, guard);
    foreach (var phi in loop.Phis)
      phi.RenameIncomingBlock(loop.Preheader, setup);
    headerBranch.EraseFromParent();
    loop.Test.EraseFromParent();                   // the match proved the branch was its only user
    var prologueTest = loop.Header.Append(new IrCmp(IrCmpPred.Ne, loop.Counter, prologueEnd));
    loop.Header.Append(new IrCondBr(prologueTest, loop.Body[0], main));

    // the main loop: what is left is a multiple of the factor, so the original test admits a whole group
    var mainPhis = new Dictionary<IrPhi, IrPhi>(ReferenceEqualityComparer.Instance);
    foreach (var phi in loop.Phis) {
      var carried = main.AppendPhi(new IrPhi(phi.Type));
      carried.AddIncoming(phi, loop.Header);
      mainPhis[phi] = carried;
    }
    IrPhi? alternatePhi = null;
    IrValue? alternate = null;
    if (reduction is not null) {
      alternatePhi = main.AppendPhi(new IrPhi(reduction.Type));
      alternatePhi.AddIncoming(new IrConstantFloat(reduction.Type,
        reductionInfo!.Arithmetic.Op == IrBinaryOp.FMul ? 1 : 0),
        loop.Header);
      alternate = alternatePhi;
    }
    var mainTest = main.Append(new IrCmp(pred, mainPhis[loop.Counter], loop.Limit) {
      IsSourceCondition = isSourceCondition,
    });

    var current = new Dictionary<IrPhi, IrValue>(ReferenceEqualityComparer.Instance);
    foreach (var phi in loop.Phis)
      current[phi] = mainPhis[phi];

    var copies = new List<IReadOnlyList<IrBasicBlock>>();
    // O0127 pairs adjacent copies' loads. It only reorders within the new copies, so it and the
    // O0267 expansion below are exclusive: an interleaved kernel keeps its paired order.
    var interleave = interleaveLoads && reduction is null && LoopInterleaving.CanInterleave(loop.Body);
    var interleaved = false;
    IReadOnlyList<IrBasicBlock>? previousCopy = null;
    IrBasicBlock? firstCopy = null, previousLatch = null;
    for (var copy = 0; copy < factor; ++copy) {
      var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
      foreach (var phi in loop.Phis)
        seed[phi] = current[phi];

      // Alternate the four existing copies between two independent recurrence chains.
      var oddLane = reduction is not null && (copy & 1) != 0;
      if (oddLane)
        seed[reduction!] = alternate!;
      var clones = IrCloner.Clone(fn, loop.Body, seed, $"{stem}.c{copy}.", out var values);
      copies.Add(loop.Body.Select(block => clones[block]).ToArray());
      if (interleave) {
        if (previousCopy is not null) {
          interleaved |= LoopInterleaving.TryInterleave(previousCopy, copies[^1]);
          previousCopy = null;
        } else
          previousCopy = copies[^1];
      }
      firstCopy ??= clones[loop.Body[0]];
      if (previousLatch is not null)
        Retarget(previousLatch, clones[loop.Body[0]]);
      previousLatch = clones[loop.Latch];

      // what this copy hands the next one is its clone of the value the latch edge named
      foreach (var phi in loop.Phis) {
        var next = values.GetValueOrDefault(latched[phi], latched[phi]);
        if (ReferenceEquals(phi, reduction)) {
          ((IrBinary)values[reductionInfo!.Arithmetic]).FastMathFlags |= FpFastMath.ArithmeticFlags(fpReductionFlags);
          if (oddLane) {
            alternate = next;
            continue;
          }
        }
        current[phi] = next;
      }
    }
    if (firstCopy is null || previousLatch is null)
      return false;
    Retarget(previousLatch, main);
    foreach (var phi in loop.Phis)
      mainPhis[phi].AddIncoming(current[phi], previousLatch);
    var mainExit = merge;
    IrValue? reduced = null;
    if (reduction is not null) {
      alternatePhi!.AddIncoming(alternate!, previousLatch);
      mainExit = fn.CreateBlock($"{stem}.reduce");
      reduced = CombineFpReduction(mainExit, reductionInfo!, mainPhis[reduction], alternatePhi!, fpReductionFlags);
      mainExit.Append(new IrBr(merge));
    }
    main.Append(new IrCondBr(mainTest, firstCopy, mainExit));

    // the exit now sees one block, whichever way the loop finished
    var exitState = new Dictionary<IrPhi, IrPhi>(ReferenceEqualityComparer.Instance);
    foreach (var phi in loop.Phis) {
      var merged = merge.AppendPhi(new IrPhi(phi.Type));
      merged.AddIncoming(entry[phi], guard);
      merged.AddIncoming((IrPhi)scalarValues[phi], scalarHeader);
      merged.AddIncoming(ReferenceEquals(phi, reduction) ? reduced! : mainPhis[phi],
        ReferenceEquals(mainExit, merge) ? main : mainExit);
      if (packedExit is not null)
        merged.AddIncoming(packedCounter!, packedExit);
      exitState[phi] = merged;
    }
    merge.Append(new IrBr(loop.Exit));
    foreach (var phi in loop.Phis)
      foreach (var (user, operand) in outsideUses[phi])
        user.SetOperand(operand, exitState[phi]);
    foreach (var phi in loop.Exit.Phis.ToList())
      phi.RenameIncomingBlock(loop.Header, merge);

    if (!fn.HasInlineAsm && !interleaved)
      ModuloUnroll.TryApply(loop.Body, loop.Latch, loop.Phis, copies, moduloCost);
    return true;
  }

  private sealed record FpReduction(IrPhi Accumulator, IrBinary Arithmetic);

  /// <summary>
  /// O0344: one unobserved recurrence can use two lanes without increasing the body-copy count.
  /// Only the direct update or BASIC's single-use widen/operate/narrow chain may consume the phi.
  /// </summary>
  private static FpReduction? FindFpReduction(IrFunction fn, RuntimeLoop loop, HashSet<IrBasicBlock> inside,
      IrFastMathFlags flags) {
    const IrFastMathFlags required = IrFastMathFlags.Reassociate | IrFastMathFlags.NoSignedZeros;
    if (fn.HasInlineAsm || (flags & required) != required)
      return null;
    foreach (var phi in loop.Phis) {
      if (!phi.Type.IsIeeeFloat || phi.Type.Bits is not (32 or 64)
          || phi.IncomingFrom(loop.Latch) is not IrInstruction update
          || !Equals(update.Type, phi.Type) || !IsBodyInstruction(update, loop)
          || !IsOnlyUser(update, phi))
        continue;

      var arithmetic = update switch {
        IrBinary binary => binary,
        IrCast { Op: IrCastOp.FPTrunc, Value: IrBinary binary } when IsOnlyUser(binary, update)
          && binary.Type.Bits > phi.Type.Bits => binary,
        _ => null,
      };
      if (arithmetic is null || !arithmetic.Type.IsIeeeFloat
          || arithmetic.Op is not (IrBinaryOp.FAdd or IrBinaryOp.FMul)
          || !IsBodyInstruction(arithmetic, loop))
        continue;

      var left = AccumulatorUse(arithmetic.Lhs, phi, arithmetic, loop);
      var right = AccumulatorUse(arithmetic.Rhs, phi, arithmetic, loop);
      if ((left is null) == (right is null))
        continue;
      var use = left ?? right;
      if (phi.Users.Any(user => user.Parent is { } parent && inside.Contains(parent)
          && !ReferenceEquals(user, use)))
        continue;
      return new(phi, arithmetic);
    }
    return null;
  }

  private static bool IsBodyInstruction(IrInstruction instruction, RuntimeLoop loop)
    => instruction.Parent is { } block && loop.Body.Contains(block);

  private static bool IsOnlyUser(IrInstruction instruction, IrInstruction user)
    => instruction.Users.Count == 1 && ReferenceEquals(instruction.Users[0], user);

  private static IrInstruction? AccumulatorUse(IrValue value, IrPhi phi, IrBinary arithmetic, RuntimeLoop loop) {
    if (ReferenceEquals(value, phi))
      return arithmetic;
    return value is IrCast { Op: IrCastOp.FPExt } extension
      && ReferenceEquals(extension.Value, phi) && Equals(extension.Type, arithmetic.Type)
      && extension.Type.Bits > phi.Type.Bits
      && IsOnlyUser(extension, arithmetic) && IsBodyInstruction(extension, loop)
      ? extension : null;
  }

  private static IrValue CombineFpReduction(IrBasicBlock block, FpReduction reduction, IrValue left,
      IrValue right, IrFastMathFlags flags) {
    var arithmeticType = reduction.Arithmetic.Type;
    var storageType = reduction.Accumulator.Type;
    var widened = !Equals(arithmeticType, storageType);
    if (widened) {
      left = block.Append(new IrCast(IrCastOp.FPExt, left, arithmeticType));
      right = block.Append(new IrCast(IrCastOp.FPExt, right, arithmeticType));
    }
    var combined = block.Append(new IrBinary(reduction.Arithmetic.Op, left, right) {
      FastMathFlags = FpFastMath.ArithmeticFlags(flags),
    });
    return widened ? block.Append(new IrCast(IrCastOp.FPTrunc, combined, storageType)) : combined;
  }

  /// <summary>
  /// A label stem no block in <paramref name="fn"/> already uses, so a second runtime unroll in the
  /// same function does not mint a duplicate label. Block labels reach the assembler, and the machine
  /// passes index blocks by label, so a collision is not cosmetic.
  /// </summary>
  private static string UniqueStem(IrFunction fn, int factor) {
    for (var suffix = 1; ; ++suffix) {
      var stem = suffix == 1 ? $"unroll{factor}" : $"unroll{factor}.{suffix}";
      if (fn.Blocks.All(block => !block.Label.StartsWith(stem + ".", StringComparison.Ordinal)))
        return stem;
    }
  }
}
