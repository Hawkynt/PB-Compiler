using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0122 — interchange adjacent levels of a rectangular counted-loop nest when doing so makes the innermost
/// memory walk cheaper and the current IR proves reordering safe.
///
/// <para>
/// This first slice intentionally recognizes a small canonical shape: both loops are
/// <see cref="CountedLoop"/>s with constant start/limit/step, the inner loop is the only body of the
/// outer loop, and the innermost body is an acyclic single-entry region. The CFG topology itself is already the
/// topology an interchanged nest needs, so the transform keeps every block and swaps only the loop
/// control SSA: the old inner counter becomes the outer counter and vice versa. Body instructions stay
/// in place and their counter operands are rewired.
/// </para>
/// <para>
/// Memory legality uses direction-constrained affine byte overlap. Distinct objects are dismissed
/// by <see cref="IrAliasAnalysis"/>. A dependence with opposite nonzero directions in the two
/// dimensions reverses order after interchange and blocks the transformation. Unknown facts
/// remain conservative.
/// </para>
/// <para>
/// Profitability follows the actual byte strides, using the target's locality cost when available.
/// The proposed inner direction must be strictly cheaper, independent of source array layout.
/// </para>
/// </summary>
public static class LoopInterchange {

  private const int _MAX_AFFINE_DEPTH = 20;

  internal sealed record Nest(
    CountedLoop Outer,
    CountedLoop Inner,
    IrCondBr OuterBranch,
    IrCondBr InnerBranch,
    IrBinary OuterNext,
    IrBinary InnerNext,
    CounterInfo OuterCounter,
    CounterInfo InnerCounter,
    IReadOnlyList<IrPhi> InnerExitCarriers,
    IReadOnlyList<MemoryAccess> Accesses,
    long[] Trips,
    int SwapAxis);

  internal readonly record struct CounterInfo(
    IrConstantInt Start,
    IrConstantInt StepConstant,
    long Step,
    long Minimum,
    long Maximum,
    IrConstantInt Final);

  private sealed record Dimension(CountedLoop Loop, CounterInfo Counter);

  private readonly record struct AffineExpression(long[] Coefficients, long Constant);

  internal sealed record MemoryAccess(
    IrInstruction Instruction,
    IrValue Pointer,
    IrType AccessType,
    bool Writes,
    NestedAddress Address);

  /// <summary>Per-dimension byte strides; <paramref name="IsWithinObject"/> proves every visited
  /// access stays inside a fixed-size root object (O0124 tiling legality).</summary>
  internal readonly record struct NestedAddress(IrValue Root, long[] Strides, long Constant, int Bytes,
      bool IsWithinObject = false) {
    public IrNestedAffineAddress Affine => new(Strides, Constant, Bytes);
  }

  /// <summary>Interchanges all profitable canonical nests in <paramref name="fn"/>; returns the number changed.</summary>
  public static int Run(IrFunction fn) => Run(fn, null);

  /// <summary>Interchanges profitable nests using the available target locality model.</summary>
  public static int Run(IrFunction fn, IIrLoopCostModel? costModel, int vectorBytes = 0) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentOutOfRangeException.ThrowIfNegative(vectorBytes);
    return IrFunctionPassPipeline.RunStandalone(fn, "interchange",
      (function, analyses) => RunAnalyzed(function, analyses, costModel, vectorBytes));
  }

  /// <summary>Uses the shared loop forest and preserves CFG analyses while invalidating SSA facts.</summary>
  public static IrPassResult RunAnalyzed(IrFunction fn, IrAnalysisManager analyses,
      IIrLoopCostModel? costModel = null, int vectorBytes = 0) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    ArgumentOutOfRangeException.ThrowIfNegative(vectorBytes);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return IrPassResult.Unchanged;

    var changed = 0;
    // Interchange preserves CFG topology, so the natural-loop forest remains valid across swaps.
    var loops = analyses.Get(IrAnalyses.Loops);
    foreach (var header in fn.Blocks.ToList())
      if (header.Parent is not null && TryMatch(fn, header, loops) is { } nest && IsLegal(nest) && IsProfitable(nest, costModel, vectorBytes)) {
        Apply(nest);
        ++changed;
      }
    return changed == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(changed, IrAnalysisSets.Cfg);
  }

  // O0316 needs the same perfect-nest and affine legality facts, but not interchange's stride cost.
  internal sealed record ParallelNest(
    CountedLoop Outer, CountedLoop Inner, IrBasicBlock Body, IrBinary InnerNext,
    long OuterStart, long OuterStep, long InnerStart, long InnerStep,
    IrConstantInt OuterFinal, IrConstantInt InnerFinal, IReadOnlyList<IrPhi> Carriers);

  internal static ParallelNest? MatchParallelNest(IrFunction fn, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr branch || branch.IfTrue.Instructions.Count != 1
        || branch.IfTrue.Terminator is not IrBr
        || TryMatch(fn, header) is not { Trips.Length: 2 } nest || !IsLegal(nest)
        || !nest.Accesses.Any(access => access.Writes))
      return null;

    // Require distinct global objects for different sites involving a write. Same-iteration
    // disjointness alone is not sufficient for concurrent iterations.
    // Interchange legality admits a write repeated across outer iterations; concurrent iterations
    // additionally need every write's own instances to be pairwise disjoint.
    foreach (var first in nest.Accesses) {
      if (!IsWithinGlobal(first)
          || first.Writes && !SelfAccessIsDisjoint(first.Address, nest.Trips[0], nest.Trips[1]))
        return null;
      foreach (var second in nest.Accesses)
        if (!ReferenceEquals(first, second) && (first.Writes || second.Writes)
            && ReferenceEquals(first.Address.Root, second.Address.Root))
          return null;
    }

    var outer = nest.Outer;
    var inner = nest.Inner;
    if (outer.Preheader.Terminator is not IrBr entry || !ReferenceEquals(entry.Target, header)
        || outer.Exit.Phis.Any()
        || outer.Counter.Type.Bits is not (8 or 16 or 32)
        || inner.Counter.Type.Bits is not (8 or 16 or 32)
        || !HasCanonicalSignedControl(outer, nest.OuterCounter)
        || !HasCanonicalSignedControl(inner, nest.InnerCounter)
        || !outer.RunsItsFullCount(fn) || !inner.RunsItsFullCount(fn))
      return null;

    // No other entry may bypass the guard or introduce an additional iteration.
    foreach (var block in outer.Region)
      if (block.Predecessors.Any(pred => !outer.Region.Contains(pred)
          && !(ReferenceEquals(block, header) && ReferenceEquals(pred, outer.Preheader))))
        return null;

    var body = nest.InnerBranch.IfTrue;
    if (nest.OuterNext.Users.Any(user => !ReferenceEquals(user, outer.Counter))
        || nest.InnerNext.Users.Any(user => !ReferenceEquals(user, inner.Counter))
        || outer.Test.Users.Any(user => !ReferenceEquals(user, nest.OuterBranch))
        || inner.Test.Users.Any(user => !ReferenceEquals(user, nest.InnerBranch))
        || inner.Counter.Users.Any(user => !ReferenceEquals(user.Parent, body)
          && !ReferenceEquals(user, nest.InnerNext) && !ReferenceEquals(user, inner.Test)
          && !nest.InnerExitCarriers.Any(carrier => ReferenceEquals(carrier, user))))
      return null;

    return new(outer, inner, body, nest.InnerNext,
      Signed(nest.OuterCounter.Start), nest.OuterCounter.Step,
      Signed(nest.InnerCounter.Start), nest.InnerCounter.Step,
      nest.OuterCounter.Final, nest.InnerCounter.Final, nest.InnerExitCarriers);
  }

  // CountedLoop's historical simulation uses the stored constant spelling. Only trust it
  // when those values already have the signed interpretation of the loop's control operands.
  private static bool HasCanonicalSignedControl(CountedLoop loop, CounterInfo counter)
    => loop.Test.Rhs is IrConstantInt limit
      && Equals(counter.Start.Type, loop.Counter.Type) && Equals(limit.Type, loop.Counter.Type)
      && counter.Start.Value == Signed(counter.Start) && counter.StepConstant.Value == counter.Step
      && limit.Value == Signed(limit);

  // The affine proof includes the final counter for wrap safety, but the memory access executes
  // only before NEXT. The address's object proof bounds the actual visited points (PointRange).
  private static bool IsWithinGlobal(MemoryAccess access)
    => access.Address.Root is IrGlobalVariable global
      && !(access.Writes && global.Bytes is not null)
      && access.Address.IsWithinObject;

  /// <summary>Matches a nest at <paramref name="outerHeader"/> against a freshly built loop forest
  /// (O0124/O0125/O0126 reuse). <paramref name="allowConstantDivision"/> admits positive constant
  /// SDiv in the body for skewing, which never reorders a trapping divisor.</summary>
  internal static Nest? TryMatch(IrFunction fn, IrBasicBlock outerHeader, bool allowConstantDivision = false)
    => CountedLoop.Match(fn, outerHeader) is null
      ? null
      : TryMatch(fn, outerHeader, IrLoopAnalysis.Build(fn, IrDominators.Build(fn)), allowConstantDivision);

  private static Nest? TryMatch(IrFunction fn, IrBasicBlock outerHeader, IrLoopAnalysis loops,
      bool allowConstantDivision = false) {
    if (CountedLoop.Match(fn, outerHeader) is not { } outer
        || outer.Header.Terminator is not IrCondBr outerBranch
        || outerBranch.IfTrue.Terminator is not IrBr innerEntry
        || CountedLoop.Match(fn, innerEntry.Target) is not { } inner
        || !ReferenceEquals(inner.Preheader, outerBranch.IfTrue)
        || inner.Header.Terminator is not IrCondBr innerBranch
        || !IsPerfectPair(fn, outer, inner))
      return null;

    if (!TryCounter(outer, out var outerCounter, out var outerNext)
        || !TryCounter(inner, out var innerCounter, out var innerNext))
      return null;

    if (!HeaderIsControlOnly(outer)
        || !HeaderIsControlOnly(inner)
        || !LatchIsControlOnly(outer.Latch, outerNext)
        || !ReferenceEquals(innerNext.Parent, inner.Latch)
        || inner.Latch.Terminator is not IrBr innerBack
        || !ReferenceEquals(innerBack.Target, inner.Header)
        || outer.Test.Users.Any(user => !ReferenceEquals(user, outerBranch))
        || inner.Test.Users.Any(user => !ReferenceEquals(user, innerBranch))
        || outerNext.Users.Any(user => !ReferenceEquals(user, outer.Counter))
        || innerNext.Users.Any(user => !ReferenceEquals(user, inner.Counter)))
      return null;

    if (!TryClassifyCarriedValues(outer, inner, out var carriers))
      return null;

    if (!TryCollectDimensions(fn, loops, new(outer, outerCounter), new(inner, innerCounter), innerNext,
          out var dimensions, out var swapAxis, out var body))
      return null;
    if (body.Any(instruction => !IsReorderableBodyInstruction(instruction)
        && !(allowConstantDivision && instruction is IrBinary { Op: IrBinaryOp.SDiv, Rhs: IrConstantInt divisor }
          && Signed(divisor) > 0)))
      return null;

    // A body value escaping the nest can denote a different LAST iteration after interchange. A
    // proper LCSSA/value-permutation layer can preserve it later; this first slice simply declines.
    if (body.Where(instruction => !instruction.Type.IsVoid)
        .Any(instruction => instruction.Users.Any(user => user.Parent is not { } parent || !outer.Region.Contains(parent))))
      return null;

    if (!CollectMemoryAccesses(body, outer, dimensions, out var accesses))
      return null;

    return new(outer, inner, outerBranch, innerBranch, outerNext, innerNext,
      outerCounter, innerCounter, carriers, accesses, dimensions.Select(d => d.Loop.Trips).ToArray(), swapAxis);
  }

  /// <summary>Checks adjacent control positions and their enclosing region, independently of leaf shape.</summary>
  private static bool IsPerfectPair(IrFunction fn, CountedLoop outer, CountedLoop inner) {
    var expected = new HashSet<IrBasicBlock>(inner.Region, ReferenceEqualityComparer.Instance) {
      outer.Header, inner.Preheader, outer.Latch,
    };
    if (!ReferenceEquals(inner.Exit, outer.Latch)) {
      if (inner.Exit.Instructions.Count != 1 || inner.Exit.Terminator is not IrBr forwarding
          || !ReferenceEquals(forwarding.Target, outer.Latch))
        return false;
      expected.Add(inner.Exit);
    }

    if (!IsInvariantPreheader(outer, inner.Preheader)
        || !outer.Region.SetEquals(expected)
        || inner.Region.Contains(outer.Header) || inner.Region.Contains(outer.Latch)
        || inner.Region.Contains(inner.Preheader)
        || outer.Latch.Terminator is not IrBr outerBack || !ReferenceEquals(outerBack.Target, outer.Header))
      return false;

    foreach (var block in fn.Blocks) {
      if (outer.Region.Contains(block) || block.Terminator is not { } terminator)
        continue;
      if (terminator.Successors.Any(successor => outer.Region.Contains(successor)
          && !(ReferenceEquals(block, outer.Preheader) && ReferenceEquals(successor, outer.Header))))
        return false;
    }

    return true;
  }

  private static bool IsInvariantPreheader(CountedLoop outer, IrBasicBlock preheader) {
    var invariant = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    foreach (var instruction in preheader.Instructions) {
      if (instruction.IsTerminator)
        continue;
      if (instruction is not (IrBinary or IrCmp or IrCast or IrGep or IrSelect or IrFarPtr)
          || !IrEffects.ForInstruction(instruction).CanSpeculate
          || instruction.Operands.Any(operand => operand is IrInstruction def && def.Parent is { } parent
            && outer.Region.Contains(parent) && !invariant.Contains(def))
          || instruction.Users.Any(user => user.Parent is not { } parent || !outer.Region.Contains(parent)))
        return false;
      invariant.Add(instruction);
    }
    return true;
  }

  private static bool TryCollectDimensions(
      IrFunction fn, IrLoopAnalysis loops, Dimension outer, Dimension inner, IrBinary innerNext,
      out List<Dimension> dimensions, out int swapAxis, out List<IrInstruction> body) {
    dimensions = [];
    body = [];
    // Earlier natural-loop counters are invariant for this swap, but their values still contribute
    // to affine address bounds and same-prefix dependence queries.
    var ancestors = new Stack<Dimension>();
    for (var ancestor = loops.LoopFor(outer.Loop.Header)?.Parent; ancestor is not null; ancestor = ancestor.Parent)
      if (CountedLoop.Match(fn, ancestor.Header) is { } counted && TryCounter(counted, out var info, out _))
        ancestors.Push(new(counted, info));
    dimensions.AddRange(ancestors);
    swapAxis = dimensions.Count;
    dimensions.Add(outer);
    dimensions.Add(inner);

    var leaf = inner.Loop;
    var leafNext = innerNext;
    while (!IsAcyclicBody(leaf)) {
      if (!LatchIsControlOnly(leaf.Latch, leafNext)
          || leaf.Header.Terminator is not IrCondBr branch
          || branch.IfTrue.Terminator is not IrBr entry
          || CountedLoop.Match(fn, entry.Target) is not { } child
          || !ReferenceEquals(child.Preheader, branch.IfTrue)
          || !IsPerfectPair(fn, leaf, child)
          || !TryCounter(child, out var counter, out var next)
          || !HeaderIsControlOnly(child) || child.Header.Phis.Count() != 1
          || !ReferenceEquals(next.Parent, child.Latch)
          || child.Latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, child.Header)
          || child.Test.Users.Any(user => !ReferenceEquals(user, child.Header.Terminator))
          || next.Users.Any(user => !ReferenceEquals(user, child.Counter))
          || child.Counter.Users.Any(user => user.Parent is not { } parent || !child.Region.Contains(parent)))
        return false;
      dimensions.Add(new(child, counter));
      leaf = child;
      leafNext = next;
    }

    body = fn.Blocks.Where(block => leaf.Region.Contains(block) && !ReferenceEquals(block, leaf.Header))
      .SelectMany(block => block.Instructions)
      .Where(instruction => !instruction.IsTerminator && !ReferenceEquals(instruction, leafNext))
      .ToList();
    return true;
  }

  private static bool IsAcyclicBody(CountedLoop inner) {
    var incoming = new Dictionary<IrBasicBlock, int>(ReferenceEqualityComparer.Instance);
    foreach (var block in inner.Region)
      if (!ReferenceEquals(block, inner.Header))
        incoming.Add(block, 0);

    if (incoming.Count == 0)
      return false;
    foreach (var block in incoming.Keys.ToArray()) {
      if (block.Terminator is not (IrBr or IrCondBr))
        return false;
      foreach (var successor in block.Terminator.Successors) {
        if (ReferenceEquals(block, inner.Latch) && ReferenceEquals(successor, inner.Header))
          continue;
        if (!incoming.TryGetValue(successor, out var count))
          return false;
        incoming[successor] = count + 1;
      }
    }

    var ready = new Queue<IrBasicBlock>(incoming.Where(pair => pair.Value == 0).Select(pair => pair.Key));
    if (inner.Header.Terminator is not IrCondBr header || ready.Count != 1
        || !ReferenceEquals(ready.Peek(), header.IfTrue))
      return false;
    var visited = 0;
    while (ready.TryDequeue(out var block)) {
      ++visited;
      foreach (var successor in block.Terminator!.Successors)
        if (!ReferenceEquals(successor, inner.Header) && --incoming[successor] == 0)
          ready.Enqueue(successor);
    }
    return visited == incoming.Count;
  }

  private static bool HeaderIsControlOnly(CountedLoop loop) {
    var ordinary = loop.Header.Instructions
      .Where(instruction => instruction is not IrPhi && !instruction.IsTerminator)
      .ToList();
    return ordinary.Count == 1 && ReferenceEquals(ordinary[0], loop.Test);
  }

  private static bool LatchIsControlOnly(IrBasicBlock latch, IrBinary next) {
    var ordinary = latch.Instructions.Where(instruction => !instruction.IsTerminator).ToList();
    return ordinary.Count == 1 && ReferenceEquals(ordinary[0], next)
      && latch.Terminator is IrBr;
  }

  private static bool TryClassifyCarriedValues(CountedLoop outer, CountedLoop inner, out List<IrPhi> carriers) {
    carriers = [];
    var recognizedInner = new HashSet<IrPhi>(ReferenceEqualityComparer.Instance) { inner.Counter };
    foreach (var phi in outer.Header.Phis) {
      if (ReferenceEquals(phi, outer.Counter))
        continue;
      if (IsInnerExitCarrier(phi, outer, inner)) {
        carriers.Add(phi);
        continue;
      }
      if (!TryClosedCarriedValue(phi, outer, inner, out var accumulator) || !recognizedInner.Add(accumulator))
        return false;
    }
    return recognizedInner.SetEquals(inner.Header.Phis);
  }

  private static bool TryClosedCarriedValue(
      IrPhi outerPhi, CountedLoop outer, CountedLoop inner, out IrPhi innerPhi) {
    innerPhi = null!;
    if (outerPhi.IncomingBlocks.Count != 2
        || outerPhi.IncomingFrom(outer.Latch) is not IrPhi accumulator
        || ReferenceEquals(accumulator, inner.Counter)
        || !ReferenceEquals(accumulator.Parent, inner.Header)
        || !Equals(accumulator.Type, outerPhi.Type)
        || accumulator.IncomingBlocks.Count != 2
        || !ReferenceEquals(accumulator.IncomingFrom(inner.Preheader), outerPhi)
        || accumulator.IncomingFrom(inner.Latch) is not { } value
        || outerPhi.Users.Any(user => !ReferenceEquals(user, accumulator)
          && (user.Parent is not { } parent || outer.Region.Contains(parent))))
      return false;

    // A last-value carrier is overwritten each iteration and only its completed value is used.
    // Both traversals end at the same tuple of a nonempty rectangular iteration space.
    if (!accumulator.Users.All(user => ReferenceEquals(user, outerPhi))
        && !IsClosedReduction(accumulator, outerPhi, inner, value))
      return false;

    innerPhi = accumulator;
    return true;
  }

  private static bool IsClosedReduction(IrPhi accumulator, IrPhi outerPhi, CountedLoop inner, IrValue value) {
    if (!accumulator.Type.IsInteger || value is not IrBinary update
        || update.Op is not (IrBinaryOp.Add or IrBinaryOp.Mul or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor)
        || !Equals(update.Type, accumulator.Type)
        || ReferenceEquals(update.Lhs, accumulator) == ReferenceEquals(update.Rhs, accumulator)
        || update.Parent is not { } block || !inner.Region.Contains(block) || ReferenceEquals(block, inner.Header))
      return false;

    // No intermediate accumulator may influence the set of terms, addresses, branch conditions,
    // or an observable result. The enclosing phi alone denotes the completed reduction.
    return accumulator.Users.All(user => ReferenceEquals(user, update) || ReferenceEquals(user, outerPhi))
      && update.Users.All(user => ReferenceEquals(user, accumulator));
  }

  private static bool IsInnerExitCarrier(IrPhi phi, CountedLoop outer, CountedLoop inner) {
    if (!Equals(phi.Type, inner.Counter.Type)
        || phi.IncomingBlocks.Count != 2
        || phi.IncomingFrom(outer.Latch) is not { } fromLatch
        || !ReferenceEquals(fromLatch, inner.Counter))
      return false;

    // The carrier exists only to make the inner FOR counter available after the OUTER loop. If it
    // participates in the loop body, replacing it by the final constant would change an iteration.
    return phi.Users.All(user => ReferenceEquals(user, phi)
      || user.Parent is not { } parent
      || !outer.Region.Contains(parent));
  }

  private static bool TryCounter(CountedLoop loop, out CounterInfo counter, out IrBinary next) {
    counter = default;
    next = null!;
    if (!loop.Counter.Type.IsInteger || !loop.Counter.Type.Signed || loop.Counter.Type.Bits >= 64
        || loop.Counter.IncomingFrom(loop.Preheader) is not IrConstantInt start
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary { Op: IrBinaryOp.Add } recurrence
        || !ReferenceEquals(recurrence.Lhs, loop.Counter)
        || recurrence.Rhs is not IrConstantInt stepConstant
        || !Equals(stepConstant.Type, loop.Counter.Type))
      return false;

    var first = Signed(start);
    var step = Signed(stepConstant);
    if (step == 0)
      return false;

    long final;
    try {
      final = checked(first + checked(step * loop.Trips));
    } catch (OverflowException) {
      return false;
    }

    // A constant-step recurrence is monotone in mathematical integers. If both endpoints fit the
    // signed machine type, every intermediate value fits too; no million-iteration re-simulation is
    // needed just to establish the same fact CountedLoop already proved about the trip count.
    var allowed = ValueRange.OfType(loop.Counter.Type);
    if (!allowed.Contains(first) || !allowed.Contains(final))
      return false;

    counter = new(start, stepConstant, step, Math.Min(first, final), Math.Max(first, final),
      new IrConstantInt(loop.Counter.Type, final));
    next = recurrence;
    return true;
  }

  private static bool IsReorderableBodyInstruction(IrInstruction instruction) => instruction switch {
    IrBinary { Op: not (IrBinaryOp.SDiv or IrBinaryOp.UDiv or IrBinaryOp.SRem or IrBinaryOp.URem or IrBinaryOp.FDiv) } => true,
    IrPhi => true,
    IrCmp => true,
    IrCast { Op: IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt or IrCastOp.FPTrunc or IrCastOp.FPExt or IrCastOp.BitCast } => true,
    IrGep => true,
    IrFarPtr => true,
    IrSelect => true,
    IrLoad => true,
    IrStore => true,
    _ => false,
  };

  private static bool CollectMemoryAccesses(
      IReadOnlyList<IrInstruction> body,
      CountedLoop outer,
      IReadOnlyList<Dimension> dimensions,
      out IReadOnlyList<MemoryAccess> accesses) {
    var result = new List<MemoryAccess>();
    foreach (var instruction in body) {
      IrValue pointer;
      IrType type;
      var writes = false;
      switch (instruction) {
        case IrLoad load:
          pointer = load.Pointer;
          type = load.Type;
          break;
        case IrStore store:
          pointer = store.Pointer;
          type = store.Value.Type;
          writes = true;
          break;
        default:
          continue;
      }

      if (!TryAddress(pointer, type, outer, dimensions, out var address)) {
        accesses = [];
        return false;
      }
      result.Add(new(instruction, pointer, type, writes, address));
    }
    accesses = result;
    return true;
  }

  private static bool TryAddress(
      IrValue pointer, IrType accessType, CountedLoop outer, IReadOnlyList<Dimension> dimensions,
      out NestedAddress address) {
    address = default;
    if (IrAliasAnalysis.StorageBytes(accessType) is not { } bytes || bytes <= 0)
      return false;

    var root = pointer;
    var total = new AffineExpression(new long[dimensions.Count], 0);
    while (root is IrGep gep) {
      if (!TryAffine(gep.ByteOffset, dimensions, _MAX_AFFINE_DEPTH, out var displacement))
        return false;
      if (gep.ElementType is { } elementType) {
        if (IrAliasAnalysis.StorageBytes(elementType) is not { } elementBytes
            || !TryScale(displacement, elementBytes, out displacement))
          return false;
      }
      if (!TryCombine(total, displacement, false, out total))
        return false;
      root = gep.BasePtr;
    }

    if (root is IrInstruction definition && definition.Parent is { } parent && outer.Region.Contains(parent))
      return false;

    try {
      var strides = new long[dimensions.Count];
      var constant = total.Constant;
      for (var i = 0; i < strides.Length; ++i) {
        strides[i] = checked(total.Coefficients[i] * dimensions[i].Counter.Step);
        constant = checked(constant + checked(total.Coefficients[i] * Signed(dimensions[i].Counter.Start)));
      }
      address = new(root, strides, constant, bytes, IsWithinObject(root, total, bytes, dimensions));
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  // Use the last visited point, not the failed test's counter, for object bounds.
  private static CounterInfo PointRange(CounterInfo counter) {
    var first = Signed(counter.Start);
    var last = Signed(counter.Final) - counter.Step;
    return counter with { Minimum = Math.Min(first, last), Maximum = Math.Max(first, last) };
  }

  private static bool IsWithinObject(
      IrValue root, AffineExpression offset, int width, IReadOnlyList<Dimension> dimensions) {
    var size = root switch {
      IrAlloca slot when IrAliasAnalysis.StorageBytes(slot.Allocated) is { } bytes => (long)slot.Count * bytes,
      IrGlobalVariable global when IrAliasAnalysis.StorageBytes(global.ValueType) is { } bytes =>
        (long)global.Count * bytes,
      _ => 0,
    };
    if (size is <= 0 or > 65536)
      return false;                               // the DOS near address space must not wrap into an adjacent object
    long lo = offset.Constant, hi = offset.Constant;
    try {
      for (var i = 0; i < dimensions.Count; ++i) {
        var points = PointRange(dimensions[i].Counter);
        var a = checked(offset.Coefficients[i] * points.Minimum);
        var b = checked(offset.Coefficients[i] * points.Maximum);
        lo = checked(lo + Math.Min(a, b));
        hi = checked(hi + Math.Max(a, b));
      }
    } catch (OverflowException) {
      return false;
    }
    return lo >= 0 && hi <= size - width;
  }

  private static bool TryAffine(
      IrValue value, IReadOnlyList<Dimension> dimensions, int depth, out AffineExpression affine) {
    affine = default;
    if (depth <= 0 || !value.Type.IsInteger || !value.Type.Signed)
      return false;

    for (var i = 0; i < dimensions.Count; ++i)
      if (ReferenceEquals(value, dimensions[i].Loop.Counter)) {
        var coefficients = new long[dimensions.Count];
        coefficients[i] = 1;
        affine = new(coefficients, 0);
        return Fits(affine, value.Type, dimensions);
      }
    if (value is IrConstantInt constant) {
      affine = new(new long[dimensions.Count], Signed(constant));
      return Fits(affine, value.Type, dimensions);
    }

    if (value is IrCast cast) {
      if (!TryAffine(cast.Value, dimensions, depth - 1, out var source))
        return false;
      if (cast.Op is not (IrCastOp.SExt or IrCastOp.Trunc) || !cast.Value.Type.Signed)
        return false;
      affine = source;
      return Fits(affine, cast.Type, dimensions);
    }

    if (value is not IrBinary binary
        || !TryAffine(binary.Lhs, dimensions, depth - 1, out var left)
        || !TryAffine(binary.Rhs, dimensions, depth - 1, out var right))
      return false;

    switch (binary.Op) {
      case IrBinaryOp.Add:
        if (!TryCombine(left, right, false, out affine)) return false;
        break;
      case IrBinaryOp.Sub:
        if (!TryCombine(left, right, true, out affine)) return false;
        break;
      case IrBinaryOp.Mul when IsConstant(left):
        if (!TryScale(right, left.Constant, out affine)) return false;
        break;
      case IrBinaryOp.Mul when IsConstant(right):
        if (!TryScale(left, right.Constant, out affine)) return false;
        break;
      case IrBinaryOp.Shl when IsConstant(right) && right.Constant >= 0 && right.Constant < binary.Type.Bits:
        if (!TryScale(left, 1L << (int)right.Constant, out affine)) return false;
        break;
      default:
        return false;
    }

    return Fits(affine, binary.Type, dimensions);
  }

  internal static bool IsLegal(Nest nest) {
    var accesses = nest.Accesses;
    for (var i = 0; i < accesses.Count; ++i)
      for (var j = i; j < accesses.Count; ++j) {
        var first = accesses[i];
        var second = accesses[j];
        if (!first.Writes && !second.Writes)
          continue;
        if (!ReferenceEquals(first.Address.Root, second.Address.Root)) {
          if (IrAliasAnalysis.Alias(first.Pointer, first.AccessType, second.Pointer, second.AccessType)
              != IrAliasResult.NoAlias)
            return false; // unknown relation between the invariant roots
          continue;
        }

        // Earlier dimensions stay equal and later dimensions are unrestricted. Only opposite
        // nonzero directions at the swapped positions reverse lexicographic order.
        if (IrNestedLoopDependenceAnalysis.MayReverseAdjacent(
              first.Address.Affine, second.Address.Affine, nest.Trips, nest.SwapAxis))
          return false;
      }
    return true;
  }

  /// <summary>O0124: a write's own instances are pairwise disjoint over a two-level nest.</summary>
  internal static bool SelfAccessIsDisjoint(NestedAddress address, long outerTrips, long innerTrips) {
    if (address.Strides.Length != 2)
      return false;
    var outerStride = address.Strides[0];
    var innerStride = address.Strides[1];
    if (outerTrips <= 1 && innerTrips <= 1)
      return true;
    if (outerTrips > 1 && outerStride == 0)
      return false;
    if (innerTrips > 1 && innerStride == 0)
      return false;
    if (!TryGcd(outerStride, innerStride, out var gcd) || gcd <= 0 || address.Bytes > gcd)
      return false;

    if (outerStride == 0 || innerStride == 0)
      return true;                                // the varying dimension is separated by >= width

    var outerDelta = Math.Abs(innerStride / gcd);
    var innerDelta = Math.Abs(outerStride / gcd);
    return outerDelta > outerTrips - 1 || innerDelta > innerTrips - 1;
  }

  private static bool TryGcd(long left, long right, out long gcd) {
    gcd = 0;
    if (left == long.MinValue || right == long.MinValue)
      return false;
    var a = Math.Abs(left);
    var b = Math.Abs(right);
    while (b != 0)
      (a, b) = (b, a % b);
    gcd = a;
    return true;
  }

  private static bool IsProfitable(Nest nest, IIrLoopCostModel? costModel, int vectorBytes) {
    ulong current = 0;
    ulong interchanged = 0;
    foreach (var access in nest.Accesses) {
      var inner = Magnitude(access.Address.Strides[nest.SwapAxis + 1]);
      var outer = Magnitude(access.Address.Strides[nest.SwapAxis]);
      current = SaturatingAdd(current, costModel?.LoopAccessCost(inner, access.Address.Bytes, vectorBytes) ?? inner);
      interchanged = SaturatingAdd(interchanged,
        costModel?.LoopAccessCost(outer, access.Address.Bytes, vectorBytes) ?? outer);
    }
    return interchanged < current;
  }

  private static void Apply(Nest nest) {
    var outerHeader = nest.Outer.Header;
    var innerHeader = nest.Inner.Header;
    var outerTerminator = nest.OuterBranch;
    var innerTerminator = nest.InnerBranch;

    var newOuterCounter = outerHeader.AppendPhi(new IrPhi(nest.Inner.Counter.Type) { Name = nest.Inner.Counter.Name });
    var newInnerCounter = innerHeader.AppendPhi(new IrPhi(nest.Outer.Counter.Type) { Name = nest.Outer.Counter.Name });

    var newOuterTest = outerHeader.InsertBefore(
      new IrCmp(nest.Inner.Test.Pred, newOuterCounter, nest.Inner.Test.Rhs) {
        IsSourceCondition = nest.Inner.Test.IsSourceCondition,
      }, outerTerminator);
    var newInnerTest = innerHeader.InsertBefore(
      new IrCmp(nest.Outer.Test.Pred, newInnerCounter, nest.Outer.Test.Rhs) {
        IsSourceCondition = nest.Outer.Test.IsSourceCondition,
      }, innerTerminator);
    outerTerminator.SetOperand(0, newOuterTest);
    innerTerminator.SetOperand(0, newInnerTest);

    var newInnerNext = nest.Inner.Latch.InsertBefore(
      new IrBinary(IrBinaryOp.Add, newInnerCounter, nest.OuterCounter.StepConstant),
      nest.Inner.Latch.Terminator!);
    var newOuterNext = nest.Outer.Latch.InsertBefore(
      new IrBinary(IrBinaryOp.Add, newOuterCounter, nest.InnerCounter.StepConstant),
      nest.Outer.Latch.Terminator!);

    newOuterCounter.AddIncoming(nest.InnerCounter.Start, nest.Outer.Preheader);
    newOuterCounter.AddIncoming(newOuterNext, nest.Outer.Latch);
    newInnerCounter.AddIncoming(nest.OuterCounter.Start, nest.Inner.Preheader);
    newInnerCounter.AddIncoming(newInnerNext, nest.Inner.Latch);

    RewireCounter(nest.Outer.Counter, newInnerCounter, nest.OuterCounter.Final, nest.Outer.Region,
      nest.Outer.Test, nest.OuterNext);
    RewireCounter(nest.Inner.Counter, newOuterCounter, nest.InnerCounter.Final, nest.Outer.Region,
      nest.Inner.Test, nest.InnerNext);

    foreach (var carrier in nest.InnerExitCarriers) {
      carrier.ReplaceAllUsesWith(nest.InnerCounter.Final);
      carrier.EraseFromParent();
    }

    nest.Outer.Test.EraseFromParent();
    nest.Inner.Test.EraseFromParent();
    nest.Outer.Counter.EraseFromParent();
    nest.Inner.Counter.EraseFromParent();
    nest.OuterNext.EraseFromParent();
    nest.InnerNext.EraseFromParent();
  }

  private static void RewireCounter(
      IrPhi oldCounter,
      IrPhi insideReplacement,
      IrConstantInt outsideReplacement,
      HashSet<IrBasicBlock> region,
      params IrInstruction[] ignored) {
    var skip = ignored.ToHashSet(ReferenceEqualityComparer.Instance);
    foreach (var user in oldCounter.Users.ToArray()) {
      if (skip.Contains(user))
        continue;
      var replacement = user.Parent is { } parent && region.Contains(parent)
        ? (IrValue)insideReplacement
        : outsideReplacement;
      user.ReplaceOperand(oldCounter, replacement);
    }
  }

  private static bool Fits(AffineExpression affine, IrType type, IReadOnlyList<Dimension> dimensions) {
    if (!type.IsInteger || !type.Signed || type.Bits >= 64)
      return false;
    try {
      var lo = affine.Constant;
      var hi = affine.Constant;
      for (var i = 0; i < dimensions.Count; ++i) {
        var counter = dimensions[i].Counter;
        var a = checked(affine.Coefficients[i] * counter.Minimum);
        var b = checked(affine.Coefficients[i] * counter.Maximum);
        lo = checked(lo + Math.Min(a, b));
        hi = checked(hi + Math.Max(a, b));
      }
      var allowed = ValueRange.OfType(type);
      return lo >= allowed.Lo && hi <= allowed.Hi;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool TryCombine(AffineExpression left, AffineExpression right, bool subtract,
      out AffineExpression result) {
    result = default;
    try {
      var coefficients = new long[left.Coefficients.Length];
      for (var i = 0; i < coefficients.Length; ++i)
        coefficients[i] = subtract
          ? checked(left.Coefficients[i] - right.Coefficients[i])
          : checked(left.Coefficients[i] + right.Coefficients[i]);
      result = new(coefficients, subtract
        ? checked(left.Constant - right.Constant)
        : checked(left.Constant + right.Constant));
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool TryScale(AffineExpression value, long factor, out AffineExpression result) {
    result = default;
    try {
      var coefficients = new long[value.Coefficients.Length];
      for (var i = 0; i < coefficients.Length; ++i)
        coefficients[i] = checked(value.Coefficients[i] * factor);
      result = new(coefficients, checked(value.Constant * factor));
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool IsConstant(AffineExpression value) => value.Coefficients.All(coefficient => coefficient == 0);

  private static ulong Magnitude(long value)
    => value == long.MinValue ? 1UL << 63 : (ulong)Math.Abs(value);

  private static ulong SaturatingAdd(ulong left, ulong right)
    => ulong.MaxValue - left < right ? ulong.MaxValue : left + right;

  internal static long Signed(IrConstantInt constant) {
    if (constant.Type.Bits >= 64)
      return constant.Value;
    var bits = constant.Type.Bits;
    var pattern = constant.ZeroExtended;
    var sign = 1UL << (bits - 1);
    return unchecked((long)((pattern ^ sign) - sign));
  }
}
