using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Folds an integer comparison the reduced value-fact analysis decides, which is how a runtime trap that cannot
/// fire stops being emitted.
///
/// <para>
/// <c>$ERROR BOUNDS ON</c>, <c>$ERROR OVERFLOW ON</c> and the divide-by-zero guard all reach the IR
/// in one shape: <c>IrLowering.RaiseWhen</c> emits <c>condbr &lt;a compare&gt;, trap, ok</c>. So the
/// question "can this check be elided" is exactly the question "is this compare decided", and there
/// is no need for a pass that knows what a bounds check looks like - proving the compare and letting
/// <c>simplifycfg</c> and <c>dce</c> collect the unreachable trap is the whole transform.
/// </para>
///
/// <para>
/// <b>The overflow trap looked like it would need a special case and does not</b>, which is worth
/// recording because the special case was written first and thrown away. A bounds check and a zero
/// guard compare the value being checked, so an interval decides them outright; the signed
/// <c>+</c>/<c>-</c> trap instead asks the textbook SIGN rule - <c>(~(l^r) &amp; (sum^l)) &lt; 0</c> -
/// because a target-independent IR has no flags register. That is a fact about three CORRELATED
/// values, and interval arithmetic does lose the correlation. What rescues it is the ASYMMETRIC AND
/// rule in <see cref="ValueRange.And"/>: with <c>l</c> and <c>r</c> known non-negative and small the
/// right-hand half is bounded and non-negative on its own, that survives the <c>AND</c> whatever the
/// left-hand half is, and the comparison against zero decides. The version that matched the sign rule
/// syntactically instead was correct and useless - <c>instcombine</c> had already folded the two
/// <c>XOR</c>s into one by the time it ran.
/// </para>
///
/// <para>
/// It is not limited to traps and deliberately so. The same fold removes a dead <c>IF</c> arm the
/// front end could not see was dead, which is the direct emitter's O16 behaviour arriving on the IR
/// path by the same route rather than by a second mechanism.
/// </para>
///
/// <para>
/// <b>The direction that matters.</b> A compare is replaced only when the analysis decides it for
/// EVERY value its operands can take. Anything else is left standing: eliding a check that could fire
/// is a silent miscompile, and there is no measurement that would notice - the program simply
/// computes with a subscript outside its array. The analysis over-approximates on purpose, so an
/// undecided answer is the common one and costs only the check that was going to be emitted anyway.
/// </para>
/// </summary>
public static class RangeCheckElim {

  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "rangefold", Run);
  }

  /// <summary>Runs range-based comparison folding using the shared branch-refined range analysis.</summary>
  public static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.Entry is null)
      return IrPassResult.Unchanged;
    var facts = analyses.Get(IrAnalyses.Facts);

    // Decided first, replaced afterwards. The analysis reads the operand graph, and rewiring one
    // compare while still questioning the next would be asking about a graph it was not built for.
    // Path contexts only refine intervals; the reduced product above has already used every
    // point-independent fact, so the path query runs only when that one stays undecided.
    var allowPathFacts = !fn.HasErrorHandler && !fn.HasInlineAsm && fn.AddressTakenBlocks().Count == 0;
    var pathRanges = allowPathFacts ? analyses.Get(IrAnalyses.Ranges) : null;
    var decided = new List<(IrCmp Cmp, bool Outcome)>();
    foreach (var block in fn.Blocks)
      foreach (var cmp in block.Instructions.OfType<IrCmp>())
        if (!cmp.HasNoUsers && (facts.DecideInteger(cmp, block)
            ?? (pathRanges?.DecideAcrossPaths(cmp, block))) is { } outcome)
          decided.Add((cmp, outcome));

    var backedges = DecideBackedges(fn, analyses);
    foreach (var (cmp, outcome) in decided)
      cmp.ReplaceAllUsesWith(IrBuilder.ConstBool(outcome));

    var changes = decided.Count;
    foreach (var (branch, outcome) in backedges) {
      if (branch.Condition is IrConstantInt)
        continue; // already folded at the definition
      branch.SetOperand(0, IrBuilder.ConstBool(outcome));
      ++changes;
    }

    // Replacing condition uses leaves CFG topology unchanged, but invalidates value-derived range facts.
    return changes == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(changes, IrAnalysisSets.Cfg);
  }

  /// <summary>
  /// Decide a latch's use of a comparison under loop-entry facts, even if its definition lies
  /// outside the loop. Never replace other uses with a fact that holds only inside the loop.
  /// </summary>
  private static Dictionary<IrCondBr, bool> DecideBackedges(IrFunction fn, IrAnalysisManager analyses) {
    var decided = new Dictionary<IrCondBr, bool>();
    // Indirect entries can bypass the guard on which a program-point proof depends.
    if (fn.AddressTakenBlocks().Any() || analyses.Get(IrAnalyses.Dominators) is not { } dom)
      return decided;

    IrValueFacts? facts = null;
    foreach (var loop in analyses.Get(IrAnalyses.Loops).Loops)
      foreach (var latch in loop.Latches) {
        if (latch.Terminator is not IrCondBr { Condition: IrCmp { Parent: { } definition } cmp } branch
            || ReferenceEquals(branch.IfTrue, branch.IfFalse) || decided.ContainsKey(branch))
          continue;
        // A pre-loop comparison is stable throughout this natural loop. For a comparison
        // computed inside it, use only facts at its actual definition (never a later iteration).
        if (loop.Contains(definition) && !ReferenceEquals(definition, loop.Header)
            && !ReferenceEquals(definition, latch))
          continue;
        if (!loop.Contains(definition) && !dom.Dominates(definition, loop.Header))
          continue;

        var point = ReferenceEquals(definition, latch) ? latch : loop.Header;
        facts ??= analyses.Get(IrAnalyses.Facts);
        var outcome = facts.Decide(cmp, point);
        // The range solver does not collect entry-edge facts at a header with a backedge.
        // Query the unique guarded entry directly. Both comparisons execute in the entering
        // block, so their shared operands describe the same dynamic SSA values.
        if (outcome is null && loop.UniqueEnteringBlock is { Terminator: IrCondBr entry } entering
            && ReferenceEquals(definition, entering)
            && entry.Condition is IrCmp guard && ReferenceEquals(guard.Parent, entering)
            && dom.EdgeDominates(entering, loop.Header, loop.Header))
          outcome = analyses.Get(IrAnalyses.Ranges)?.DecideUnder(
            cmp, guard, ReferenceEquals(entry.IfTrue, loop.Header));
        if (outcome is { } known)
          decided.Add(branch, known);
      }
    return decided;
  }
}
