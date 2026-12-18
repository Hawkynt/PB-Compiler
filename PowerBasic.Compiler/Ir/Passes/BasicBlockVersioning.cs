using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0305 — static basic-block versioning for profitable path contexts at a reconvergence.
///
/// <para>
/// A branch establishes facts on each outgoing edge. When control later reconverges, ordinary SSA
/// must represent every incoming context in one region and those facts can disappear. This pass
/// materializes useful contexts in the CFG: it clones a small acyclic single-entry region for an
/// outcome that makes a later guard decidable, routes that edge to the specialized copy, and leaves
/// the original region as the fully general fallback for every context that was not worth versioning.
/// </para>
/// <para>
/// The specialization domain is deliberately small and proof-driven. Besides the branch condition
/// itself, integer comparisons against constants consume the existing <see cref="IrRangeAnalysis"/>
/// fact at the guard and refine it with the selected edge. Pointer-alignment checks recognize the
/// canonical <c>(ptrtoint p AND (2^k-1)) == 0</c> / <c>!= 0</c> form and propagate subset/superset
/// low-bit implications. No load/store alignment is asserted: the IR does not carry such metadata
/// yet, so O0305 only folds checks whose truth is proved.
/// </para>
/// <para>
/// Successor phis gain mapped incoming values for each specialized exit. Directly escaping
/// definitions are repaired with live-in, iterated dominance-frontier phi placement.
/// </para>
/// </summary>
public static class BasicBlockVersioning {

  /// <summary>Default instruction budget for the whole source region copied for one context.</summary>
  private const int _MAX_INSTRUCTIONS = 32;

  /// <summary>Default maximum number of blocks in one acyclic versioned region.</summary>
  private const int _MAX_REGION_BLOCKS = 4;

  /// <summary>
  /// Versions at most one reconvergence per invocation. A reconvergence may gain one true and one
  /// false copy; the pass manager reaches further candidates at fixpoint.
  /// </summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "bbversion", Run);
  }

  /// <summary>Runs BBV through the shared range/alignment fact infrastructure.</summary>
  public static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses)
    => Run(fn, analyses, optimizeForSize: false, vectorBytes: 1, branchPenalty: 0);

  internal static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses,
      bool optimizeForSize, int vectorBytes, int branchPenalty,
      bool narrowProvenWords = false, int minimumIntegerStorageBits = 16) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.Entry is null || fn.HasErrorHandler || fn.HasInlineAsm)
      return IrPassResult.Unchanged;

    if (analyses.Get(IrAnalyses.Ranges) is not { } ranges
        || analyses.Get(IrAnalyses.Dominators) is not { } dominators)
      return IrPassResult.Unchanged;
    var facts = analyses.Get(IrAnalyses.Facts);

    var addressed = fn.AddressTakenBlocks();
    foreach (var guard in fn.Blocks.ToList()) {
      if (!dominators.IsReachable(guard) || addressed.Contains(guard))
        continue;
      if (guard.Terminator is not IrCondBr branch || ReferenceEquals(branch.IfTrue, branch.IfFalse))
        continue;
      var target = new TargetEvidence(vectorBytes, branchPenalty, narrowProvenWords, minimumIntegerStorageBits);
      var budget = GetBudget(fn, guard, branch, optimizeForSize, target);
      if (TryMatch(guard, branch, addressed, dominators, ranges, facts, budget, target) is not { } match)
        continue;

      Version(fn, branch, match);
      return IrPassResult.Changed(1);
    }
    return IrPassResult.Unchanged;
  }

  private readonly record struct Budget(int Blocks, int Instructions, bool? HotOutcome);

  private readonly record struct TargetEvidence(
    int VectorBytes, int BranchPenalty, bool NarrowProvenWords, int MinimumIntegerStorageBits);

  private static Budget GetBudget(IrFunction fn, IrBasicBlock guard, IrCondBr branch,
      bool optimizeForSize, TargetEvidence target) {
    if (optimizeForSize)
      return new(2, 16, null);
    if (fn.Module?.Profile is not { } profile)
      return new(_MAX_REGION_BLOCKS, _MAX_INSTRUCTIONS, null);
    var trueCount = profile.GetEdgeCount(guard, branch.IfTrue);
    var falseCount = profile.GetEdgeCount(guard, branch.IfFalse);
    var total = (double)trueCount + falseCount;
    if (total < 1024 || Math.Max(trueCount, falseCount) / total < 0.9)
      return new(_MAX_REGION_BLOCKS, _MAX_INSTRUCTIONS, null);
    var largeTarget = target.VectorBytes > 1 || target.BranchPenalty >= 4
      || target.NarrowProvenWords || target.MinimumIntegerStorageBits < 64;
    return new(largeTarget ? 8 : 6, largeTarget ? 64 : 48, trueCount > falseCount);
  }

  private sealed record IncomingEdge(IrBasicBlock From, bool IsDirect);

  private sealed record ComparisonFact(IrCmp Comparison, bool? WhenTrue, bool? WhenFalse);

  private sealed record Candidate(
    IReadOnlyList<IrBasicBlock> Region,
    IncomingEdge WhenTrue,
    IncomingEdge WhenFalse,
    IReadOnlyList<ComparisonFact> Comparisons,
    IReadOnlyList<IrInstruction> EscapingValues,
    bool VersionTrue,
    bool VersionFalse) {
    public IrBasicBlock Entry => this.Region[0];
  }

  private sealed record VersionCopy(
    bool Outcome,
    IReadOnlyDictionary<IrBasicBlock, IrBasicBlock> Blocks,
    IReadOnlyDictionary<IrValue, IrValue> Values);

  private sealed record ScalarComparison(IrValue Value, IrCmpPred Pred, IrConstantInt Constant);

  private static Candidate? TryMatch(
      IrBasicBlock guard,
      IrCondBr branch,
      IReadOnlySet<IrBasicBlock> addressed,
      IrDominators dominators,
      IrRangeAnalysis ranges,
      IrValueFacts facts,
      Budget budget,
      TargetEvidence target) {
    foreach (var (trueJoin, trueEdge) in JoinCandidates(guard, branch.IfTrue))
      foreach (var (falseJoin, falseEdge) in JoinCandidates(guard, branch.IfFalse)) {
        if (!ReferenceEquals(trueJoin, falseJoin))
          continue;

        var join = trueJoin;
        if (ReferenceEquals(join, guard) || ReferenceEquals(trueEdge.From, falseEdge.From)
            || ReferenceEquals(join, guard.Parent?.Entry) || addressed.Contains(join)
            || addressed.Contains(trueEdge.From) || addressed.Contains(falseEdge.From))
          continue;

        var predecessors = join.Predecessors.ToList();
        if (!predecessors.Any(p => ReferenceEquals(p, trueEdge.From))
            || !predecessors.Any(p => ReferenceEquals(p, falseEdge.From)))
          continue;
        if (predecessors.Any(predecessor => !dominators.IsReachable(predecessor)
            || dominators.Dominates(join, predecessor)))
          continue;                                  // no loop-header/back-edge versioning in this slice

        foreach (var region in RegionPrefixes(join, addressed, dominators, budget)) {
          if (HasParallelBoundaryEdges(region))
            continue;                                // phis are predecessor-indexed, not parallel-edge-indexed

          var (comparisons, conditionUsedAsGuard) = Facts(branch, guard, region, trueEdge.From, falseEdge.From, ranges, facts, addressed.Count == 0);
          var versionTrue = conditionUsedAsGuard || comparisons.Any(fact => fact.WhenTrue is not null);
          var versionFalse = conditionUsedAsGuard || comparisons.Any(fact => fact.WhenFalse is not null);
          var instructions = region.Sum(block => block.Instructions.Count);
          if (region.Count > 6 || instructions > 48) {
            if (budget.HotOutcome is not { } hot
                || !HasUpperTierBenefit(region, guard, branch, hot ? trueEdge : falseEdge, hot, ranges, target))
              continue;
          }
          if (region.Count > _MAX_REGION_BLOCKS || instructions > _MAX_INSTRUCTIONS) {
            versionTrue &= budget.HotOutcome == true;
            versionFalse &= budget.HotOutcome == false;
          }
          if (!versionTrue && !versionFalse)
            continue;                                // every copy must buy a concrete guard simplification

          var escaping = DirectEscapes(region);
          return new(region, trueEdge, falseEdge, comparisons, escaping, versionTrue, versionFalse);
        }
      }
    return null;
  }

  private static bool HasUpperTierBenefit(
      IReadOnlyList<IrBasicBlock> region, IrBasicBlock guard, IrCondBr branch,
      IncomingEdge edge, bool outcome, IrRangeAnalysis ranges, TargetEvidence target) {
    if (target.BranchPenalty >= 4)
      return true;
    if (branch.Condition is IrCmp assumption) {
      foreach (var block in region)
        foreach (var instruction in block.Instructions) {
          var pointer = instruction switch {
            IrLoad load => load.Pointer,
            IrStore store => store.Pointer,
            _ => null,
          };
          if (target.VectorBytes > 1 && pointer is not null
              && IrAlignmentAnalysis.GuardedMinimumUnder(pointer, assumption, outcome) >= (ulong)target.VectorBytes)
            return true;
          if (target.NarrowProvenWords && instruction is IrCmp comparison
              && !ProvenIntegerNarrowing.CanNarrowComparison(comparison, value => ranges.RangeAt(value, block))
              && ProvenIntegerNarrowing.CanNarrowComparison(comparison,
                value => RangeUnder(value, block, guard, assumption, outcome, ranges)))
            return true;
        }
    }

    foreach (var phi in region[0].Phis) {
      if (!phi.Type.IsInteger || phi.Type.Bits <= target.MinimumIntegerStorageBits
          || phi.HasNoUsers || phi.IncomingFrom(edge.From) is not { } selected)
        continue;
      var before = StorageNarrowing.NarrowestInteger(phi.Type, ranges.RangeOf(phi), target.MinimumIntegerStorageBits);
      var after = StorageNarrowing.NarrowestInteger(phi.Type, ranges.RangeAt(selected, edge.From),
        target.MinimumIntegerStorageBits);
      if (after.Bits < before.Bits)
        return true;
    }
    return false;
  }

  private static ValueRange RangeUnder(IrValue value, IrBasicBlock block, IrBasicBlock guard,
      IrCmp assumption, bool outcome, IrRangeAnalysis ranges) {
    var own = ranges.RangeAt(value, block);
    if (NormalizeScalar(assumption) is not { } fact || !ReferenceEquals(fact.Value, value)
        || Singleton(ranges.RangeOf(fact.Constant)) is not { } constant
        || (outcome ? fact.Pred : Negate(fact.Pred)) is not { } pred
        || Constrain(ranges.RangeAt(value, guard), pred, constant) is not { } constrained)
      return own;
    return own.Meet(constrained);
  }

  /// <summary>
  /// Enumerates bounded single-entry DAGs in increasing block count. An added block must have
  /// all predecessors already in the region, which permits diamonds but excludes loops and
  /// external entries. Canonical membership keys avoid exploring the same diamond twice.
  /// </summary>
  private static IEnumerable<IReadOnlyList<IrBasicBlock>> RegionPrefixes(
      IrBasicBlock entry,
      IReadOnlySet<IrBasicBlock> addressed,
      IrDominators dominators,
      Budget budget) {
    if (entry.Instructions.Count > budget.Instructions)
      yield break;

    var order = new Dictionary<IrBasicBlock, int>(ReferenceEqualityComparer.Instance);
    foreach (var block in dominators.ReversePostorder)
      order.Add(block, order.Count);
    var pending = new Queue<IReadOnlyList<IrBasicBlock>>();
    var seen = new HashSet<string>();
    pending.Enqueue(new[] { entry });

    while (pending.TryDequeue(out var region)) {
      yield return region;
      if (region.Count >= budget.Blocks)
        continue;
      var inside = BlockSet(region);
      var instructions = region.Sum(block => block.Instructions.Count);
      foreach (var next in region.Where(block => block.Terminator is IrBr or IrCondBr)
          .SelectMany(block => block.Successors)) {
        if (inside.Contains(next) || addressed.Contains(next) || !dominators.IsReachable(next)
            || next.Successors.Any(inside.Contains) || !next.Predecessors.All(inside.Contains)
            || instructions + next.Instructions.Count > budget.Instructions)
          continue;
        var extended = region.Append(next).ToArray();
        var key = string.Join(",", extended.Select(block => order[block]).OrderBy(index => index));
        if (seen.Add(key))
          pending.Enqueue(extended);
      }
    }
  }

  private static (IReadOnlyList<ComparisonFact> Comparisons, bool ConditionUsedAsGuard) Facts(
      IrCondBr branch,
      IrBasicBlock guard,
      IReadOnlyList<IrBasicBlock> region,
      IrBasicBlock truePredecessor,
      IrBasicBlock falsePredecessor,
      IrRangeAnalysis ranges,
      IrValueFacts facts,
      bool allowPathFacts) {
    var inside = BlockSet(region);
    var conditionUsedAsGuard = branch.Condition.Users.Any(user =>
      user.Parent is { } block && inside.Contains(block) && user is IrCondBr or IrSelect);

    var comparisons = new List<ComparisonFact>();
    foreach (var comparison in region.SelectMany(block => block.Instructions).OfType<IrCmp>()) {
      if (!IsGuardUse(comparison, inside))
        continue;
      var whenTrue = Decide(branch, comparison, guard, ranges, facts, outcome: true);
      var whenFalse = Decide(branch, comparison, guard, ranges, facts, outcome: false);
      if (allowPathFacts && PathTo(region, comparison.Parent) is { } path) {
        whenTrue ??= ranges.DecideOnPath(comparison, path, truePredecessor);
        whenFalse ??= ranges.DecideOnPath(comparison, path, falsePredecessor);
      }
      if (whenTrue is not null || whenFalse is not null)
        comparisons.Add(new(comparison, whenTrue, whenFalse));
    }
    return (comparisons, conditionUsedAsGuard);
  }

  /// <summary>
  /// The blocks every entry passes before reaching <paramref name="target"/>, or null. A branched
  /// region is not one path, and an edge after the comparison must not refine it: the path query
  /// would otherwise apply the comparison's own outcome, or a sibling arm's guard, to every copy.
  /// </summary>
  private static IReadOnlyList<IrBasicBlock>? PathTo(IReadOnlyList<IrBasicBlock> region, IrBasicBlock? target) {
    var path = new List<IrBasicBlock>();
    foreach (var block in region) {
      if (path.Count > 0 && (block.Predecessors.Count() != 1 || !ReferenceEquals(block.Predecessors.First(), path[^1])))
        return null;
      path.Add(block);
      if (ReferenceEquals(block, target))
        return path;
    }
    return null;
  }

  private static bool IsGuardUse(IrCmp comparison, IReadOnlySet<IrBasicBlock> region)
    => comparison.Users.Any(user =>
      user.Parent is { } block && region.Contains(block) && user is IrCondBr or IrSelect);

  private static List<IrInstruction> DirectEscapes(IReadOnlyList<IrBasicBlock> region) {
    var inside = BlockSet(region);
    return region
      .SelectMany(block => block.Instructions)
      .Where(value => !value.Type.IsVoid && value.Users.Any(user =>
        user.Parent is { } block && !inside.Contains(block) && !IsBoundaryPhiUse(value, user, inside)))
      .ToList();
  }

  private static bool IsBoundaryPhiUse(
      IrValue value,
      IrInstruction user,
      IReadOnlySet<IrBasicBlock> region) {
    if (user is not IrPhi phi || phi.Parent is null)
      return false;
    for (var i = 0; i < phi.IncomingBlocks.Count; ++i)
      if (ReferenceEquals(phi.GetOperand(i), value) && !region.Contains(phi.IncomingBlocks[i]))
        return false;
    return true;
  }

  private static bool HasParallelBoundaryEdges(IReadOnlyList<IrBasicBlock> region) {
    var inside = BlockSet(region);
    foreach (var block in region) {
      var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
      foreach (var successor in block.Successors)
        if (!inside.Contains(successor) && !seen.Add(successor))
          return true;
    }
    return false;
  }

  private static HashSet<IrBasicBlock> BlockSet(IEnumerable<IrBasicBlock> blocks)
    => new(blocks, ReferenceEqualityComparer.Instance);

  private static IEnumerable<(IrBasicBlock Join, IncomingEdge Edge)> JoinCandidates(
      IrBasicBlock guard, IrBasicBlock target) {
    yield return (target, new(guard, IsDirect: true));

    var predecessors = target.Predecessors.ToList();
    if (predecessors.Count != 1 || !ReferenceEquals(predecessors[0], guard)
        || target.Terminator is not IrBr bridge || ReferenceEquals(bridge.Target, target))
      yield break;
    yield return (bridge.Target, new(target, IsDirect: false));
  }

  private static bool? Decide(
      IrCondBr branch,
      IrCmp comparison,
      IrBasicBlock guard,
      IrRangeAnalysis ranges,
      IrValueFacts facts,
      bool outcome) {
    var pending = new Stack<IrValue>();
    var seen = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    pending.Push(branch.Condition);
    while (pending.TryPop(out var condition)) {
      if (!seen.Add(condition))
        continue;
      if (condition is IrBinary binary && binary.Type.Equals(IrType.I1)
          && (outcome ? binary.Op == IrBinaryOp.And : binary.Op == IrBinaryOp.Or)) {
        pending.Push(binary.Lhs);
        pending.Push(binary.Rhs);
        continue;
      }
      if (condition is not IrCmp branchComparison)
        continue;
      if (SameComparison(branchComparison, comparison))
        return outcome;
      var decision = DecideRange(branchComparison, comparison, guard, ranges, outcome)
        ?? facts.DecideAlignmentUnder(comparison, branchComparison, outcome, guard)
        ?? DecideNullness(branchComparison, comparison, outcome)
        ?? DecidePointerEquality(branchComparison, comparison, outcome);
      if (decision is not null)
        return decision;
    }
    return null;
  }

  private static bool? DecideNullness(IrCmp assumption, IrCmp comparison, bool outcome) {
    if (!IrNullnessAnalysis.TryNullTest(assumption, out var guarded, out var assumptionMeansNull)
        || !IrNullnessAnalysis.TryNullTest(comparison, out var tested, out var comparisonMeansNull)
        || !ReferenceEquals(guarded, tested))
      return null;
    return (outcome == assumptionMeansNull) == comparisonMeansNull;
  }

  private static bool? DecidePointerEquality(IrCmp assumption, IrCmp comparison, bool outcome) {
    if (assumption.Pred is not (IrCmpPred.Eq or IrCmpPred.Ne)
        || comparison.Pred is not (IrCmpPred.Eq or IrCmpPred.Ne)
        || !assumption.Lhs.Type.IsPointer || !assumption.Rhs.Type.IsPointer
        || !comparison.Lhs.Type.IsPointer || !comparison.Rhs.Type.IsPointer)
      return null;
    if (!(SameOperand(assumption.Lhs, comparison.Lhs) && SameOperand(assumption.Rhs, comparison.Rhs))
        && !(SameOperand(assumption.Lhs, comparison.Rhs) && SameOperand(assumption.Rhs, comparison.Lhs)))
      return null;
    return assumption.Pred == comparison.Pred ? outcome : !outcome;
  }

  private static bool SameComparison(IrCmp left, IrCmp right)
    => left.Pred == right.Pred && SameOperand(left.Lhs, right.Lhs) && SameOperand(left.Rhs, right.Rhs);

  private static bool SameOperand(IrValue left, IrValue right) {
    if (ReferenceEquals(left, right))
      return true;
    return left is IrConstantInt l && right is IrConstantInt r
      && l.Type.SameStorage(r.Type) && l.ZeroExtended == r.ZeroExtended;
  }

  #region integer range facts

  private static bool? DecideRange(
      IrCmp branchComparison,
      IrCmp comparison,
      IrBasicBlock guard,
      IrRangeAnalysis ranges,
      bool outcome) {
    if (NormalizeScalar(branchComparison) is not { } branchFact
        || NormalizeScalar(comparison) is not { } candidate
        || !ReferenceEquals(branchFact.Value, candidate.Value))
      return null;
    var branchConstant = Singleton(ranges.RangeOf(branchFact.Constant));
    var candidateConstant = Singleton(ranges.RangeOf(candidate.Constant));
    if (branchConstant is null || candidateConstant is null)
      return null;

    var pred = outcome ? branchFact.Pred : Negate(branchFact.Pred);
    if (pred is null)
      return null;
    var pathRange = Constrain(ranges.RangeAt(branchFact.Value, guard), pred.Value, branchConstant.Value);
    return pathRange is { IsEmpty: false }
      ? Decide(candidate.Pred, pathRange.Value, candidateConstant.Value)
      : null;
  }

  private static ScalarComparison? NormalizeScalar(IrCmp comparison) {
    if (!comparison.Lhs.Type.IsInteger || !comparison.Rhs.Type.IsInteger || IsFloat(comparison.Pred))
      return null;
    if (comparison.Rhs is IrConstantInt right && comparison.Lhs is not IrConstant)
      return new(comparison.Lhs, comparison.Pred, right);
    if (comparison.Lhs is IrConstantInt left && comparison.Rhs is not IrConstant)
      return new(comparison.Rhs, Swap(comparison.Pred), left);
    return null;
  }

  private static long? Singleton(ValueRange range)
    => !range.IsEmpty && !range.IsTop && range.Lo == range.Hi ? range.Lo : null;

  private static ValueRange? Constrain(ValueRange own, IrCmpPred pred, long constant) {
    if (own.IsEmpty || own.IsTop)
      return null;
    if (IsUnsigned(pred) && (own.Lo < 0 || constant < 0))
      return null;

    ValueRange bound;
    switch (pred) {
      case IrCmpPred.Eq:
        bound = ValueRange.Of(constant);
        break;
      case IrCmpPred.Ne when own.Lo == constant && own.Lo < own.Hi:
        bound = new(own.Lo + 1, own.Hi);
        break;
      case IrCmpPred.Ne when own.Hi == constant && own.Lo < own.Hi:
        bound = new(own.Lo, own.Hi - 1);
        break;
      case IrCmpPred.Ne:
        return own.Contains(constant) ? null : own;
      case IrCmpPred.Slt or IrCmpPred.Ult when constant > long.MinValue:
        bound = new(long.MinValue, constant - 1);
        break;
      case IrCmpPred.Sle or IrCmpPred.Ule:
        bound = new(long.MinValue, constant);
        break;
      case IrCmpPred.Sgt or IrCmpPred.Ugt when constant < long.MaxValue:
        bound = new(constant + 1, long.MaxValue);
        break;
      case IrCmpPred.Sge or IrCmpPred.Uge:
        bound = new(constant, long.MaxValue);
        break;
      default:
        return null;
    }
    return own.Meet(bound);
  }

  private static bool? Decide(IrCmpPred pred, ValueRange own, long constant) {
    if (own.IsEmpty || own.IsTop || (IsUnsigned(pred) && (own.Lo < 0 || constant < 0)))
      return null;
    return pred switch {
      IrCmpPred.Eq => !own.Contains(constant) ? false : own.Lo == own.Hi ? true : null,
      IrCmpPred.Ne => !own.Contains(constant) ? true : own.Lo == own.Hi ? false : null,
      IrCmpPred.Slt or IrCmpPred.Ult => own.Hi < constant ? true : own.Lo >= constant ? false : null,
      IrCmpPred.Sle or IrCmpPred.Ule => own.Hi <= constant ? true : own.Lo > constant ? false : null,
      IrCmpPred.Sgt or IrCmpPred.Ugt => own.Lo > constant ? true : own.Hi <= constant ? false : null,
      IrCmpPred.Sge or IrCmpPred.Uge => own.Lo >= constant ? true : own.Hi < constant ? false : null,
      _ => null,
    };
  }

  #endregion

  private static void Version(IrFunction fn, IrCondBr branch, Candidate match) {
    var copies = new List<VersionCopy>(2);
    if (match.VersionTrue)
      copies.Add(CreateVersion(fn, branch, match, outcome: true, match.WhenTrue.From));
    if (match.VersionFalse)
      copies.Add(CreateVersion(fn, branch, match, outcome: false, match.WhenFalse.From));

    foreach (var copy in copies)
      ExpandBoundaryPhis(match.Region, copy);

    foreach (var copy in copies) {
      var edge = copy.Outcome ? match.WhenTrue : match.WhenFalse;
      Retarget(branch, copy.Outcome, edge, copy.Blocks[match.Entry]);
    }

    foreach (var phi in match.Entry.Phis.ToList()) {
      if (match.VersionTrue)
        phi.RemoveIncoming(match.WhenTrue.From);
      if (match.VersionFalse)
        phi.RemoveIncoming(match.WhenFalse.From);
    }

    var keepOriginal = match.Entry.Predecessors.Any();
    if (!keepOriginal)
      RemoveOriginalBoundaryPhiInputs(match.Region);
    if (match.EscapingValues.Count > 0)
      MergeEscapingValues(fn, match, copies, keepOriginal);

    if (keepOriginal)
      return;
    for (var i = match.Region.Count - 1; i >= 0; --i)
      fn.RemoveBlock(match.Region[i]);
  }

  private static VersionCopy CreateVersion(
      IrFunction fn,
      IrCondBr branch,
      Candidate match,
      bool outcome,
      IrBasicBlock keepIncoming) {
    var prefix = outcome ? "bbv.t." : "bbv.f.";
    var blocks = IrCloner.Clone(fn, match.Region, Seed(branch.Condition, outcome), prefix, out var values);
    Specialize(blocks[match.Entry], values, match.Comparisons, outcome, keepIncoming);
    return new(outcome, blocks, values);
  }

  private static Dictionary<IrValue, IrValue> Seed(IrValue condition, bool outcome)
    => new(ReferenceEqualityComparer.Instance) {
      [condition] = IrBuilder.ConstBool(outcome),
    };

  private static void Specialize(
      IrBasicBlock entry,
      IReadOnlyDictionary<IrValue, IrValue> values,
      IReadOnlyList<ComparisonFact> comparisons,
      bool outcome,
      IrBasicBlock keepIncoming) {
    foreach (var phi in entry.Phis.ToList())
      foreach (var incoming in phi.IncomingBlocks.Where(candidate => !ReferenceEquals(candidate, keepIncoming)).ToList())
        phi.RemoveIncoming(incoming);

    foreach (var fact in comparisons) {
      var decided = outcome ? fact.WhenTrue : fact.WhenFalse;
      if (decided is { } value && values.TryGetValue(fact.Comparison, out var clone))
        clone.ReplaceAllUsesWith(IrBuilder.ConstBool(value));
    }
  }

  /// <summary>
  /// A cloned region exits through cloned predecessors, so every pre-existing phi in an outside
  /// successor needs the corresponding mapped incoming value. This is the same obligation LLVM's
  /// CloneBasicBlock documentation calls out explicitly; <see cref="IrCloner"/> intentionally cannot
  /// perform it because the successor lies outside the cloned set.
  /// </summary>
  private static void ExpandBoundaryPhis(IReadOnlyList<IrBasicBlock> region, VersionCopy copy) {
    var inside = BlockSet(region);
    foreach (var source in region)
      foreach (var successor in source.Successors)
        if (!inside.Contains(successor)) {
          var clonedPredecessor = copy.Blocks[source];
          foreach (var phi in successor.Phis.ToList()) {
            var incoming = phi.IncomingFrom(source)
              ?? throw new InvalidOperationException("prechecked boundary phi is missing its source predecessor");
            phi.AddIncoming(copy.Values.GetValueOrDefault(incoming, incoming), clonedPredecessor);
          }
        }
  }

  private static void MergeEscapingValues(
      IrFunction fn, Candidate match, IReadOnlyList<VersionCopy> copies, bool keepOriginal) {
    var dominators = IrDominators.Build(fn)!;
    var inside = BlockSet(match.Region);
    foreach (var original in match.EscapingValues) {
      var source = original.Parent!;
      var definitions = new Dictionary<IrBasicBlock, IrValue>(ReferenceEqualityComparer.Instance);
      if (keepOriginal)
        definitions.Add(source, original);
      foreach (var copy in copies)
        definitions.Add(copy.Blocks[source], copy.Values[original]);
      IrSsaUpdater.Rewrite(original, definitions, inside, dominators);
    }
  }

  private static void RemoveOriginalBoundaryPhiInputs(IReadOnlyList<IrBasicBlock> region) {
    var inside = BlockSet(region);
    foreach (var source in region)
      foreach (var successor in source.Successors)
        if (!inside.Contains(successor))
          foreach (var phi in successor.Phis.ToList())
            phi.RemoveIncoming(source);
  }

  private static void Retarget(IrCondBr branch, bool outcome, IncomingEdge edge, IrBasicBlock target) {
    if (edge.IsDirect) {
      if (outcome)
        branch.IfTrue = target;
      else
        branch.IfFalse = target;
      return;
    }

    if (edge.From.Terminator is not IrBr bridge)
      throw new InvalidOperationException("prechecked versioning edge is no longer an unconditional branch");
    bridge.Target = target;
  }

  private static bool IsUnsigned(IrCmpPred pred)
    => pred is IrCmpPred.Ult or IrCmpPred.Ule or IrCmpPred.Ugt or IrCmpPred.Uge;

  private static bool IsFloat(IrCmpPred pred) => pred is >= IrCmpPred.Foeq;

  private static IrCmpPred? Negate(IrCmpPred pred) => pred switch {
    IrCmpPred.Eq => IrCmpPred.Ne,
    IrCmpPred.Ne => IrCmpPred.Eq,
    IrCmpPred.Slt => IrCmpPred.Sge,
    IrCmpPred.Sle => IrCmpPred.Sgt,
    IrCmpPred.Sgt => IrCmpPred.Sle,
    IrCmpPred.Sge => IrCmpPred.Slt,
    IrCmpPred.Ult => IrCmpPred.Uge,
    IrCmpPred.Ule => IrCmpPred.Ugt,
    IrCmpPred.Ugt => IrCmpPred.Ule,
    IrCmpPred.Uge => IrCmpPred.Ult,
    _ => null,
  };

  private static IrCmpPred Swap(IrCmpPred pred) => pred switch {
    IrCmpPred.Slt => IrCmpPred.Sgt,
    IrCmpPred.Sle => IrCmpPred.Sge,
    IrCmpPred.Sgt => IrCmpPred.Slt,
    IrCmpPred.Sge => IrCmpPred.Sle,
    IrCmpPred.Ult => IrCmpPred.Ugt,
    IrCmpPred.Ule => IrCmpPred.Uge,
    IrCmpPred.Ugt => IrCmpPred.Ult,
    IrCmpPred.Uge => IrCmpPred.Ule,
    _ => pred,
  };
}
