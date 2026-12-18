using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// A loop-carried integer reduction that may be split into worker-private partial results once a
/// hosted back end has proved the surrounding loop parallelizable.
/// </summary>
/// <param name="Accumulator">The loop-header phi carrying the running result.</param>
/// <param name="Update">The associative operation feeding the accumulator's latch edge.</param>
/// <param name="InitialValue">The value entering the accumulator from the loop preheader.</param>
/// <param name="Input">The per-iteration operand combined with the private accumulator.</param>
/// <param name="Identity">The operator identity used to seed each worker-private accumulator.</param>
/// <param name="Header">The counted-loop header.</param>
/// <param name="Preheader">The block entering the loop from outside.</param>
/// <param name="Latch">The unique block carrying the back edge.</param>
/// <param name="Exit">The loop exit block.</param>
/// <param name="Trips">The exact iteration count proved by <see cref="CountedLoop"/>.</param>
public sealed record IrParallelReduction(
  IrPhi Accumulator,
  IrBinary Update,
  IrValue InitialValue,
  IrValue Input,
  IrConstantInt Identity,
  IrBasicBlock Header,
  IrBasicBlock Preheader,
  IrBasicBlock Latch,
  IrBasicBlock Exit,
  long Trips);

/// <summary>
/// O0312 — recognizes reductions that a hosted parallel-loop lowering may safely privatize and
/// combine after the workers finish.
///
/// <para>
/// This pass is deliberately analysis-only. O0311 owns the proof that iterations of the surrounding
/// loop are independent and the hosted back end owns worker creation. Conflating those proofs here
/// would make a valid reduction look like permission to parallelize an otherwise dependent loop.
/// </para>
/// <para>
/// Integer <c>add</c>, <c>mul</c>, <c>and</c>, <c>or</c> and <c>xor</c> are exact associative
/// operations modulo their IR width, so their partial results may be regrouped. Floating-point
/// arithmetic is rejected: regrouping changes rounding unless a separate relaxed-FP contract permits
/// it, and O0312 does not silently invent that contract.
/// </para>
/// </summary>
public static class ParallelReduction {

  /// <summary>Finds every worker-privatizable reduction in <paramref name="fn"/>.</summary>
  public static IReadOnlyList<IrParallelReduction> Analyze(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    IReadOnlyList<IrParallelReduction> result = [];
    IrFunctionPassPipeline.RunStandalone(fn, "parallel-reduction", (function, analyses) => {
      result = Analyze(function, analyses);
      return IrPassResult.Unchanged;
    });
    return result;
  }

  /// <summary>Finds worker-privatizable reductions using the caller's shared function analyses.</summary>
  public static IReadOnlyList<IrParallelReduction> Analyze(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return [];

    var reductions = analyses.Get(IrAnalyses.Reductions);
    var result = new List<IrParallelReduction>();
    foreach (var header in fn.Blocks)
      if (CountedLoop.Match(fn, header) is { } loop)
        foreach (var phi in header.Instructions.OfType<IrPhi>())
          if (TryMatch(loop, phi, reductions) is { } reduction)
            result.Add(reduction);
    return result;
  }

  internal static IrParallelReduction? TryMatch(CountedLoop loop, IrPhi phi, IrReductionAnalysis reductions) {
    if (ReferenceEquals(phi, loop.Counter)
        || reductions.ReductionFor(phi) is not { Update: IrBinary update } reduction
        || !ReferenceEquals(reduction.Loop.Header, loop.Header)
        || !ReferenceEquals(phi.IncomingFrom(loop.Latch), update)
        || !ReferenceEquals(phi.IncomingFrom(loop.Preheader), reduction.InitialValue)
        || update.Parent is not { } updateBlock || !loop.Region.Contains(updateBlock))
      return null;

    // A worker may only own a private accumulator when the running value is invisible inside the
    // iteration. Reads after the loop are fine: they consume the final combined result.
    if (phi.Users.Any(user => IsInside(user, loop.Region) && !ReferenceEquals(user, update)))
      return null;
    if (update.Users.Any(user => IsInside(user, loop.Region) && !ReferenceEquals(user, phi)))
      return null;

    return new(
      phi,
      update,
      reduction.InitialValue,
      reduction.Input,
      reduction.Identity,
      loop.Header,
      loop.Preheader,
      loop.Latch,
      loop.Exit,
      loop.Trips);
  }

  private static bool IsInside(IrInstruction instruction, HashSet<IrBasicBlock> region) =>
    instruction.Parent is { } block && region.Contains(block);
}
