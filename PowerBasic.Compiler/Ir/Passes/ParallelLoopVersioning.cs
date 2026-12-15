using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0311 — versions a large, proven-independent counted loop with a hosted parallel path.
///
/// <para>
/// The original loop is deliberately retained as the sequential version. Its preheader asks the
/// hosted runtime whether parallel execution is worthwhile; only the true edge calls the outlined
/// one-iteration helper. That makes the trip-count/thread-count decision a runtime policy and avoids
/// paying callback overhead on the sequential path.
/// </para>
/// <para>
/// This first slice is intentionally narrow. It accepts the straight-line loop shape emitted for a
/// simple constant-bound <c>FOR</c>, requires <see cref="IrLoopDependenceAnalysis"/> to be complete and
/// to prove no loop-carried dependence, accepts only signed 8/16/32-bit counters, rejects
/// calls/trapping arithmetic and rejects captures other than constants/globals. The counter-width
/// restriction keeps the hosted runtime's <c>int64_t</c> iteration reconstruction away from signed
/// overflow; 64-bit induction stays sequential until that arithmetic is explicitly overflow-safe.
/// The capture restriction keeps the outlined helper target-independent: the IR has opaque pointers
/// and therefore has no portable byte layout for an arbitrary closure object.
/// </para>
/// <para>
/// The pass is hosted-only by policy, not by IR mechanics. Callers must opt in only for C/LLVM output;
/// the native DOS pipeline never invokes it. The runtime entry points live in <c>runtime/pbc_parallel.c</c>.
/// </para>
/// </summary>
public static class ParallelLoopVersioning {

  /// <summary>Below this many iterations the sequential loop always wins the static profitability gate.</summary>
  public const int MinimumTrips = 1024;

  private sealed record Candidate(
    CountedLoop Loop,
    IrBasicBlock Body,
    IrBinary Next,
    IrConstantInt Start,
    IrConstantInt Step);

  /// <summary>Versions every eligible loop in <paramref name="module"/>; returns the number changed.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);

    var changed = 0;
    IrFunction? shouldRun = null;
    IrFunction? parallelFor = null;
    var helperOrdinal = 0;

    foreach (var fn in module.Functions.Where(function => !function.IsDeclaration).ToList()) {
      if (fn.HasErrorHandler || fn.HasInlineAsm)
        continue;

      foreach (var header in fn.Blocks.ToList()) {
        if (header.Parent is null)
          continue;

        if (TryCollapse(fn, header) is { } nest) {
          shouldRun ??= GetOrCreateShouldRun(module);
          parallelFor ??= GetOrCreateParallelFor(module);
          var collapsed = OutlineCollapsedIteration(module, nest, ref helperOrdinal);
          PreserveFinalCounters(nest);
          Apply(nest.Outer, collapsed, shouldRun, parallelFor, 0, 1, nest.Outer.Trips * nest.Inner.Trips);
          ++changed;
          continue;
        }

        if (TryMatch(fn, header) is not { } candidate)
          continue;

        var dependence = IrLoopDependenceAnalysis.Analyze(fn, header);
        if (dependence is not { IsComplete: true, HasLoopCarriedDependence: false }
            || dependence.Accesses.Count == 0
            || !dependence.Accesses.Any(access => access.Writes))
          continue;

        shouldRun ??= GetOrCreateShouldRun(module);
        parallelFor ??= GetOrCreateParallelFor(module);
        var helper = OutlineIteration(module, candidate, ref helperOrdinal);
        Apply(candidate.Loop, helper, shouldRun, parallelFor,
          Signed(candidate.Start), Signed(candidate.Step), candidate.Loop.Trips);
        ++changed;
      }
    }

    return changed;
  }

  private static LoopInterchange.ParallelNest? TryCollapse(IrFunction fn, IrBasicBlock header) {
    if (LoopInterchange.MatchParallelNest(fn, header) is not { } nest
        || nest.Outer.Trips >= MinimumTrips || nest.Inner.Trips >= MinimumTrips
        || nest.Outer.Trips * nest.Inner.Trips < MinimumTrips)
      return null;

    var body = nest.Body.Instructions
      .Where(instruction => !instruction.IsTerminator && !ReferenceEquals(instruction, nest.InnerNext))
      .ToHashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    foreach (var instruction in body) {
      if (!IsParallelBodyInstruction(instruction)
          || instruction is IrLoad { IsDeviceRead: true }
          || instruction is IrStore { IsPackedMode13Write: true } or IrStore { IsPackedPrivateWrite: true }
          || instruction.Users.Any(user => !body.Contains(user)))
        return null;
      foreach (var operand in instruction.Operands)
        if (!ReferenceEquals(operand, nest.Inner.Counter)
            && !IsAvailableInOutlinedBody(operand, nest.Outer.Counter, body))
          return null;
    }

    return nest;
  }

  private static IrFunction OutlineCollapsedIteration(
      IrModule module, LoopInterchange.ParallelNest nest, ref int ordinal) {
    var helper = CreateHelper(module, ref ordinal, out var iteration);
    var entry = helper.CreateBlock("entry");
    IrConstantInt C(long value) => new(IrType.I64, value);
    IrValue Binary(IrBinaryOp op, IrValue left, IrValue right) => entry.Append(new IrBinary(op, left, right));

    var extent = nest.Inner.Trips;
    IrValue outerIndex;
    IrValue innerIndex;
    if ((extent & (extent - 1)) == 0) {
      outerIndex = Binary(IrBinaryOp.LShr, iteration, C(System.Numerics.BitOperations.Log2((ulong)extent)));
      innerIndex = Binary(IrBinaryOp.And, iteration, C(extent - 1));
    } else {
      outerIndex = Binary(IrBinaryOp.SDiv, iteration, C(extent));
      innerIndex = Binary(IrBinaryOp.Sub, iteration, Binary(IrBinaryOp.Mul, outerIndex, C(extent)));
    }

    IrValue Reconstruct(IrValue index, long start, long step, IrType type) {
      // The original signed progression is proven wrap-free. Widening also avoids intermediate
      // overflow when the distance from a negative start does not fit the source type.
      var scaled = step == 1 ? index : Binary(IrBinaryOp.Mul, index, C(step));
      var value = start == 0 ? scaled : Binary(IrBinaryOp.Add, scaled, C(start));
      return entry.Append(new IrCast(IrCastOp.Trunc, value, type));
    }

    var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance) {
      [nest.Outer.Counter] = Reconstruct(outerIndex, nest.OuterStart, nest.OuterStep, nest.Outer.Counter.Type),
      [nest.Inner.Counter] = Reconstruct(innerIndex, nest.InnerStart, nest.InnerStep, nest.Inner.Counter.Type),
    };
    CloneBody(helper, entry, nest.Body, nest.InnerNext, seed);
    return helper;
  }

  private static void PreserveFinalCounters(LoopInterchange.ParallelNest nest) {
    foreach (var user in nest.Outer.Counter.Users.ToArray())
      if (user.Parent is { } parent && !nest.Outer.Region.Contains(parent))
        user.ReplaceOperand(nest.Outer.Counter, nest.OuterFinal);

    foreach (var carrier in nest.Carriers) {
      carrier.ReplaceAllUsesWith(nest.InnerFinal);
      carrier.EraseFromParent();
    }
  }

  private static Candidate? TryMatch(IrFunction fn, IrBasicBlock header) {
    if (CountedLoop.Match(fn, header) is not { } loop
        || !loop.Counter.Type.IsInteger
        || !loop.Counter.Type.Signed
        || loop.Counter.Type.Bits is not (8 or 16 or 32)
        || loop.Trips < MinimumTrips
        || loop.Region.Count != 2)
      return null;

    var phis = loop.Header.Phis.ToList();
    if (phis.Count != 1
        || !ReferenceEquals(phis[0], loop.Counter)
        || loop.Header.Instructions.Count != 3
        || loop.Header.Instructions[^2] is not IrCmp test
        || !ReferenceEquals(test, loop.Test)
        || loop.Header.Terminator is not IrCondBr branch
        || !ReferenceEquals(branch.IfTrue, loop.Latch)
        || loop.Latch.Terminator is not IrBr back
        || !ReferenceEquals(back.Target, loop.Header)
        || loop.Preheader.Terminator is not IrBr preheaderBranch
        || !ReferenceEquals(preheaderBranch.Target, loop.Header)
        || loop.Counter.IncomingFrom(loop.Preheader) is not IrConstantInt start
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary { Op: IrBinaryOp.Add } next
        || !ReferenceEquals(next.Lhs, loop.Counter)
        || next.Rhs is not IrConstantInt step
        || !ReferenceEquals(next.Parent, loop.Latch)
        || next.Users.Any(user => !ReferenceEquals(user, loop.Counter))
        || loop.Exit.Phis.Any(phi => phi.IncomingFrom(loop.Header) is not null))
      return null;

    // The parallel path does not execute the original counter phi, so an observable post-loop counter
    // would need a merge carrying its mathematically final value. Leave that to the generalized slice.
    if (loop.Counter.Users.Any(user => user.Parent is not { } parent || !loop.Region.Contains(parent)))
      return null;

    var body = loop.Latch.Instructions
      .Where(instruction => !instruction.IsTerminator && !ReferenceEquals(instruction, next))
      .ToList();
    if (body.Count == 0 || body.Any(instruction => !IsParallelBodyInstruction(instruction)))
      return null;

    // A value escaping the iteration can denote a different iteration when execution is concurrent.
    // Memory is the communication channel this slice understands; SSA values are not.
    if (body.Where(instruction => !instruction.Type.IsVoid)
        .Any(instruction => instruction.Users.Any(user => user.Parent is not { } parent || !loop.Region.Contains(parent))))
      return null;

    var bodySet = body.ToHashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    foreach (var instruction in body)
      foreach (var operand in instruction.Operands)
        if (!IsAvailableInOutlinedBody(operand, loop.Counter, bodySet))
          return null;

    return new(loop, loop.Latch, next, start, step);
  }

  private static bool IsParallelBodyInstruction(IrInstruction instruction) => instruction switch {
    IrBinary { Op: not (IrBinaryOp.SDiv or IrBinaryOp.UDiv or IrBinaryOp.SRem or IrBinaryOp.URem or IrBinaryOp.FDiv) } => true,
    IrCmp => true,
    IrCast { Op: IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt or IrCastOp.FPTrunc or IrCastOp.FPExt or IrCastOp.BitCast } => true,
    IrGep => true,
    IrSelect => true,
    IrLoad => true,
    IrStore => true,
    _ => false,
  };

  private static bool IsAvailableInOutlinedBody(
      IrValue value,
      IrPhi counter,
      HashSet<IrInstruction> body) => value switch {
    _ when ReferenceEquals(value, counter) => true,
    IrInstruction instruction => body.Contains(instruction),
    IrGlobalValue => true,
    IrConstantInt or IrConstantFloat or IrNullPtr or IrUndef => true,
    _ => false,
  };

  private static IrFunction OutlineIteration(IrModule module, Candidate candidate, ref int ordinal) {
    var helper = CreateHelper(module, ref ordinal, out var iteration);
    var entry = helper.CreateBlock("entry");
    IrValue counter = iteration;
    if (!Equals(candidate.Loop.Counter.Type, IrType.I64))
      counter = entry.Append(new IrCast(IrCastOp.Trunc, iteration, candidate.Loop.Counter.Type));

    var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance) {
      [candidate.Loop.Counter] = counter,
    };
    CloneBody(helper, entry, candidate.Body, candidate.Next, seed);
    return helper;
  }

  private static IrFunction CreateHelper(IrModule module, ref int ordinal, out IrArgument iteration) {
    string name;
    do
      name = $"pb_parallel_body_{ordinal++}";
    while (module.FindFunction(name) is not null);

    iteration = new IrArgument(IrType.I64, 0, "iteration");
    return module.AddFunction(new IrFunction(name, IrType.Void, [iteration]) { NoInline = true });
  }

  private static void CloneBody(IrFunction helper, IrBasicBlock entry, IrBasicBlock body, IrBinary next,
      Dictionary<IrValue, IrValue> seed) {
    var blocks = IrCloner.Clone(helper, [body], seed, "body.", out var values);
    var clonedBody = blocks[body];
    entry.Append(new IrBr(clonedBody));

    if (values.TryGetValue(next, out var clonedNext) && clonedNext is IrInstruction instruction)
      instruction.EraseFromParent();
    clonedBody.Terminator?.EraseFromParent();
    clonedBody.Append(new IrRet());
  }

  private static void Apply(
      CountedLoop loop,
      IrFunction helper,
      IrFunction shouldRun,
      IrFunction parallelFor,
      long start, long step, long tripCount) {
    var preheader = loop.Preheader;
    preheader.Terminator!.EraseFromParent();

    var trips = new IrConstantInt(IrType.I64, tripCount);
    var should = preheader.Append(new IrCall(IrType.I32, shouldRun, [trips]));
    var condition = preheader.Append(new IrCmp(IrCmpPred.Ne, should, new IrConstantInt(IrType.I32, 0)));
    var parallel = preheader.Parent!.CreateBlock(loop.Header.Label + ".parallel");
    preheader.Append(new IrCondBr(condition, parallel, loop.Header));

    parallel.Append(new IrCall(IrType.Void, parallelFor, [
      new IrConstantInt(IrType.I64, start),
      new IrConstantInt(IrType.I64, step),
      trips,
      helper,
    ]));
    parallel.Append(new IrBr(loop.Exit));
  }

  private static IrFunction GetOrCreateShouldRun(IrModule module)
    => module.FindFunction("rt_parallel_should_run") ?? module.AddFunction(new IrFunction(
      "rt_parallel_should_run",
      IrType.I32,
      [new IrArgument(IrType.I64, 0, "trips")]));

  private static IrFunction GetOrCreateParallelFor(IrModule module)
    => module.FindFunction("rt_parallel_for") ?? module.AddFunction(new IrFunction(
      "rt_parallel_for",
      IrType.Void,
      [
        new IrArgument(IrType.I64, 0, "first"),
        new IrArgument(IrType.I64, 1, "step"),
        new IrArgument(IrType.I64, 2, "trips"),
      ]) { IsVarArgs = true });

  private static long Signed(IrConstantInt value) => value.Type.Bits switch {
    8 => (sbyte)value.Value,
    16 => (short)value.Value,
    32 => (int)value.Value,
    _ => value.Value,
  };
}
