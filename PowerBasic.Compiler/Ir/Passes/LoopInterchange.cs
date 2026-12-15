using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0122 — interchange a rectangular two-level counted-loop nest when doing so makes the innermost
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

  private sealed record Nest(
    CountedLoop Outer,
    CountedLoop Inner,
    IrCondBr OuterBranch,
    IrCondBr InnerBranch,
    IrBinary OuterNext,
    IrBinary InnerNext,
    CounterInfo OuterCounter,
    CounterInfo InnerCounter,
    IReadOnlyList<IrPhi> InnerExitCarriers,
    IReadOnlyList<MemoryAccess> Accesses);

  private readonly record struct CounterInfo(
    IrConstantInt Start,
    IrConstantInt StepConstant,
    long Step,
    long Minimum,
    long Maximum,
    IrConstantInt Final);

  private readonly record struct Affine2(long Outer, long Inner, long Constant);

  private sealed record MemoryAccess(
    IrInstruction Instruction,
    IrValue Pointer,
    IrType AccessType,
    bool Writes,
    Address2 Address);

  private readonly record struct Address2(
    IrValue Root,
    long OuterStride,
    long InnerStride,
    long Constant,
    int Bytes) {
    public IrNestedAffineAddress Affine => new(OuterStride, InnerStride, Constant, Bytes);
  }

  /// <summary>Interchanges all profitable canonical nests in <paramref name="fn"/>; returns the number changed.</summary>
  public static int Run(IrFunction fn) => Run(fn, null);

  /// <summary>Interchanges profitable nests using the available target locality model.</summary>
  public static int Run(IrFunction fn, IIrLoopCostModel? costModel, int vectorBytes = 0) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentOutOfRangeException.ThrowIfNegative(vectorBytes);
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var changed = 0;
    foreach (var header in fn.Blocks.ToList())
      if (header.Parent is not null && TryMatch(fn, header) is { } nest && IsLegal(nest) && IsProfitable(nest, costModel, vectorBytes)) {
        Apply(nest);
        ++changed;
      }
    return changed;
  }

  private static Nest? TryMatch(IrFunction fn, IrBasicBlock outerHeader) {
    if (CountedLoop.Match(fn, outerHeader) is not { } outer
        || outer.Header.Terminator is not IrCondBr outerBranch
        || outerBranch.IfTrue.Instructions is not { Count: 1 } innerPreheaderInstructions
        || innerPreheaderInstructions[0] is not IrBr innerEntry
        || CountedLoop.Match(fn, innerEntry.Target) is not { } inner
        || !ReferenceEquals(inner.Preheader, outerBranch.IfTrue)
        || inner.Header.Terminator is not IrCondBr innerBranch
        || !TryPerfectBody(fn, outer, inner))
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

    var body = fn.Blocks.Where(block => inner.Region.Contains(block) && !ReferenceEquals(block, inner.Header))
      .SelectMany(block => block.Instructions)
      .Where(instruction => !instruction.IsTerminator && !ReferenceEquals(instruction, innerNext))
      .ToList();
    if (body.Any(instruction => !IsReorderableBodyInstruction(instruction)))
      return null;

    // A body value escaping the nest can denote a different LAST iteration after interchange. A
    // proper LCSSA/value-permutation layer can preserve it later; this first slice simply declines.
    if (body.Where(instruction => !instruction.Type.IsVoid)
        .Any(instruction => instruction.Users.Any(user => user.Parent is not { } parent || !outer.Region.Contains(parent))))
      return null;

    if (!CollectMemoryAccesses(body, outer, inner, outerCounter, innerCounter, out var accesses))
      return null;

    return new(outer, inner, outerBranch, innerBranch, outerNext, innerNext,
      outerCounter, innerCounter, carriers, accesses);
  }

  /// <summary>Recognizes a perfect nest with an acyclic inner body and no alternate entries or exits.</summary>
  private static bool TryPerfectBody(IrFunction fn, CountedLoop outer, CountedLoop inner) {
    var expected = new HashSet<IrBasicBlock>(inner.Region, ReferenceEqualityComparer.Instance) {
      outer.Header, inner.Preheader, outer.Latch,
    };
    if (!ReferenceEquals(inner.Exit, outer.Latch)) {
      if (inner.Exit.Instructions.Count != 1 || inner.Exit.Terminator is not IrBr forwarding
          || !ReferenceEquals(forwarding.Target, outer.Latch))
        return false;
      expected.Add(inner.Exit);
    }

    if (!outer.Region.SetEquals(expected)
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

    return IsAcyclicBody(inner);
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
      CountedLoop inner,
      CounterInfo outerCounter,
      CounterInfo innerCounter,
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

      if (!TryAddress(pointer, type, outer, inner, outerCounter, innerCounter, out var address)) {
        accesses = [];
        return false;
      }
      result.Add(new(instruction, pointer, type, writes, address));
    }
    accesses = result;
    return true;
  }

  private static bool TryAddress(
      IrValue pointer,
      IrType accessType,
      CountedLoop outer,
      CountedLoop inner,
      CounterInfo outerCounter,
      CounterInfo innerCounter,
      out Address2 address) {
    address = default;
    if (IrAliasAnalysis.StorageBytes(accessType) is not { } bytes || bytes <= 0)
      return false;

    var root = pointer;
    var total = new Affine2(0, 0, 0);
    while (root is IrGep gep) {
      if (!TryAffine(gep.ByteOffset, outer, inner, outerCounter, innerCounter, _MAX_AFFINE_DEPTH, out var displacement))
        return false;
      if (gep.ElementType is { } elementType) {
        if (IrAliasAnalysis.StorageBytes(elementType) is not { } elementBytes
            || !TryScale(displacement, elementBytes, out displacement))
          return false;
      }
      if (!TryAdd(total, displacement, out total))
        return false;
      root = gep.BasePtr;
    }

    if (root is IrInstruction definition && definition.Parent is { } parent && outer.Region.Contains(parent))
      return false;

    try {
      address = new(root,
        checked(total.Outer * outerCounter.Step),
        checked(total.Inner * innerCounter.Step),
        checked(checked(total.Outer * Signed(outerCounter.Start))
          + checked(total.Inner * Signed(innerCounter.Start)) + total.Constant),
        bytes);
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool TryAffine(
      IrValue value,
      CountedLoop outer,
      CountedLoop inner,
      CounterInfo outerCounter,
      CounterInfo innerCounter,
      int depth,
      out Affine2 affine) {
    affine = default;
    if (depth <= 0 || !value.Type.IsInteger || !value.Type.Signed)
      return false;

    if (ReferenceEquals(value, outer.Counter)) {
      affine = new(1, 0, 0);
      return Fits(affine, value.Type, outerCounter, innerCounter);
    }
    if (ReferenceEquals(value, inner.Counter)) {
      affine = new(0, 1, 0);
      return Fits(affine, value.Type, outerCounter, innerCounter);
    }
    if (value is IrConstantInt constant) {
      affine = new(0, 0, Signed(constant));
      return Fits(affine, value.Type, outerCounter, innerCounter);
    }

    if (value is IrCast cast) {
      if (!TryAffine(cast.Value, outer, inner, outerCounter, innerCounter, depth - 1, out var source))
        return false;
      if (cast.Op == IrCastOp.SExt && cast.Value.Type.Signed) {
        affine = source;
        return Fits(affine, cast.Type, outerCounter, innerCounter);
      }
      if (cast.Op == IrCastOp.Trunc && cast.Type.Signed && Fits(source, cast.Type, outerCounter, innerCounter)) {
        affine = source;
        return true;
      }
      return false;
    }

    if (value is not IrBinary binary
        || !TryAffine(binary.Lhs, outer, inner, outerCounter, innerCounter, depth - 1, out var left)
        || !TryAffine(binary.Rhs, outer, inner, outerCounter, innerCounter, depth - 1, out var right))
      return false;

    switch (binary.Op) {
      case IrBinaryOp.Add:
        if (!TryAdd(left, right, out affine)) return false;
        break;
      case IrBinaryOp.Sub:
        if (!TrySubtract(left, right, out affine)) return false;
        break;
      case IrBinaryOp.Mul when IsConstant(left):
        if (!TryScale(right, left.Constant, out affine)) return false;
        break;
      case IrBinaryOp.Mul when IsConstant(right):
        if (!TryScale(left, right.Constant, out affine)) return false;
        break;
      case IrBinaryOp.Shl when IsConstant(right) && right.Constant is >= 0 and <= 62:
        if (!TryScale(left, 1L << (int)right.Constant, out affine)) return false;
        break;
      default:
        return false;
    }

    return Fits(affine, binary.Type, outerCounter, innerCounter);
  }

  private static bool IsLegal(Nest nest) {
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

        // Test both orientations: a pair is unordered here, and either site may execute first.
        // Equal or same-sign directions retain their relative order under the permutation.
        if (IrNestedLoopDependenceAnalysis.MayOverlap(first.Address.Affine, second.Address.Affine,
              nest.Outer.Trips, nest.Inner.Trips, IrDependenceDirection.Less, IrDependenceDirection.Greater)
            || IrNestedLoopDependenceAnalysis.MayOverlap(first.Address.Affine, second.Address.Affine,
              nest.Outer.Trips, nest.Inner.Trips, IrDependenceDirection.Greater, IrDependenceDirection.Less))
          return false;
      }
    return true;
  }

  private static bool IsProfitable(Nest nest, IIrLoopCostModel? costModel, int vectorBytes) {
    ulong current = 0;
    ulong interchanged = 0;
    foreach (var access in nest.Accesses) {
      var inner = Magnitude(access.Address.InnerStride);
      var outer = Magnitude(access.Address.OuterStride);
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

  private static bool Fits(Affine2 affine, IrType type, CounterInfo outer, CounterInfo inner) {
    if (!type.IsInteger || !type.Signed || type.Bits >= 64 || !TryRange(affine, outer, inner, out var lo, out var hi))
      return false;
    var allowed = ValueRange.OfType(type);
    return lo >= allowed.Lo && hi <= allowed.Hi;
  }

  private static bool TryRange(Affine2 affine, CounterInfo outer, CounterInfo inner, out long lo, out long hi) {
    lo = long.MaxValue;
    hi = long.MinValue;
    foreach (var outerValue in new[] { outer.Minimum, outer.Maximum })
      foreach (var innerValue in new[] { inner.Minimum, inner.Maximum }) {
        long value;
        try {
          value = checked(checked(affine.Outer * outerValue)
            + checked(affine.Inner * innerValue)
            + affine.Constant);
        } catch (OverflowException) {
          return false;
        }
        lo = Math.Min(lo, value);
        hi = Math.Max(hi, value);
      }
    return true;
  }

  private static bool TryAdd(Affine2 left, Affine2 right, out Affine2 result) {
    result = default;
    try {
      result = new(checked(left.Outer + right.Outer), checked(left.Inner + right.Inner), checked(left.Constant + right.Constant));
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool TrySubtract(Affine2 left, Affine2 right, out Affine2 result) {
    result = default;
    try {
      result = new(checked(left.Outer - right.Outer), checked(left.Inner - right.Inner), checked(left.Constant - right.Constant));
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool TryScale(Affine2 value, long factor, out Affine2 result) {
    result = default;
    try {
      result = new(checked(value.Outer * factor), checked(value.Inner * factor), checked(value.Constant * factor));
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool IsConstant(Affine2 value) => value.Outer == 0 && value.Inner == 0;

  private static ulong Magnitude(long value)
    => value == long.MinValue ? 1UL << 63 : (ulong)Math.Abs(value);

  private static ulong SaturatingAdd(ulong left, ulong right)
    => ulong.MaxValue - left < right ? ulong.MaxValue : left + right;

  private static long Signed(IrConstantInt constant) {
    if (constant.Type.Bits >= 64)
      return constant.Value;
    var bits = constant.Type.Bits;
    var pattern = constant.ZeroExtended;
    var sign = 1UL << (bits - 1);
    return unchecked((long)((pattern ^ sign) - sign));
  }
}
