namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0272 — consumes a loop trip-count histogram and specializes a canonical hot small-trip loop by
/// peeling its dominant prefix. The profile decides PROFITABILITY only: every peeled iteration keeps
/// the original loop test and every non-profiled/stale outcome falls through to the untouched loop,
/// so profile mismatch cannot change program behaviour.
///
/// <para>
/// Trip distributions also select runtime unroll factors, bimodal versioning and packed vector widths.
/// Native collection (O0268) remains a separate concern.
/// </para>
/// </summary>
public static class ProfileGuidedLoopOptimization {

  private const ulong _MIN_SAMPLES = 32;
  private const double _DOMINANT_SHARE = 0.90;
  private const int _MAX_PEEL_TRIPS = 8;
  private const int _MAX_CLONED_INSTRUCTIONS = 96;

  /// <summary>Optimizes profiled loops in <paramref name="fn"/>; returns the number transformed.</summary>
  public static int Run(IrFunction fn) {
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var transformed = 0;
    foreach (var header in fn.Blocks.ToList()) {
      if (header.IsSourceEmptyLoopHeader || !IrProfileMetadata.TryGetLoopTripCounts(header, out var profile)
          || ChoosePeelCount(profile) is not { } peelCount
          || Match(fn, header) is not { } loop
          || !Profitable(loop, peelCount))
        continue;

      PeelPrefix(fn, loop, peelCount);
      IrProfileMetadata.RemoveLoopTripCounts(header);
      ++transformed;
    }
    return transformed;
  }

  /// <summary>
  /// A high-confidence small mode is actionable. Zero trips means there is no body to peel; a broad
  /// or bimodal histogram deliberately has no answer — using the average here is exactly the mistake
  /// O0272 exists to avoid.
  /// </summary>
  private static int? ChoosePeelCount(IrLoopTripCountProfile profile) {
    if (profile.TotalSamples < _MIN_SAMPLES)
      return null;
    return profile.DominantTripCount(_DOMINANT_SHARE) switch {
      > 0 and <= _MAX_PEEL_TRIPS and var trips => (int)trips,
      _ => null,
    };
  }

  /// <summary>Whether the header carries a trip-count profile with enough samples to choose a factor.</summary>
  internal static bool HasTripProfile(IrBasicBlock header)
    => IrProfileMetadata.TryGetLoopTripCounts(header, out var profile) && profile.TotalSamples >= _MIN_SAMPLES;

  /// <summary>
  /// Selects the widest power-of-two runtime unroll factor reached by at least 90% of invocations.
  /// A missing or sparse profile preserves the original factor-four policy.
  /// </summary>
  public static int ChooseRuntimeUnrollFactor(IrBasicBlock header, int maximumFactor) {
    ArgumentNullException.ThrowIfNull(header);
    if (!IrProfileMetadata.TryGetLoopTripCounts(header, out var profile) || profile.TotalSamples < _MIN_SAMPLES)
      return maximumFactor >= 4 ? 4 : 0;

    foreach (var factor in new[] { 8, 4, 2 }) {
      if (factor > maximumFactor)
        continue;
      ulong reached = 0;
      foreach (var (trips, samples) in profile.Histogram)
        if (trips >= factor)
          reached += samples;
      if ((decimal)reached * 10 >= (decimal)profile.TotalSamples * 9)
        return factor;
    }
    return 0;
  }

  /// <summary>Finds separated small and large populations suitable for runtime versioning.</summary>
  internal static int ChooseRuntimeVersionFactor(IrBasicBlock header, int maximumFactor) {
    if (!IrProfileMetadata.TryGetLoopTripCounts(header, out var profile) || profile.TotalSamples < _MIN_SAMPLES)
      return 0;
    foreach (var factor in new[] { 8, 4, 2 }) {
      if (factor > maximumFactor)
        continue;
      ulong small = 0, large = 0;
      foreach (var (trips, samples) in profile.Histogram)
        if (trips < factor)
          small += samples;
        else if (trips >= 4 * factor)
          large += samples;
      var total = (decimal)profile.TotalSamples;
      if ((decimal)small * 5 >= total && (decimal)large * 5 >= total
          && (decimal)(small + large) * 10 >= total * 9)
        return factor;
    }
    return 0;
  }

  /// <summary>Selects a supported packed integer width without treating a profile as a legality proof.</summary>
  public static int ChooseVectorWidth(IrBasicBlock header, int maximumBytes, long actualTrips, bool checkedLoop) {
    ArgumentNullException.ThrowIfNull(header);
    if (!IrProfileMetadata.TryGetLoopTripCounts(header, out var profile) || profile.TotalSamples < _MIN_SAMPLES)
      return maximumBytes;

    foreach (var width in new[] { 64, 32, 16, 8 }) {
      // SSE2 and later targets need not declare MMX, and MMX aliases the x87 stack.
      if (width > maximumBytes || width == 8 && maximumBytes != 8)
        continue;
      var minimum = checkedLoop ? Math.Max(32, width) : Math.Max(8, width / 2);
      if (actualTrips < minimum)
        continue;
      ulong reached = 0;
      foreach (var (trips, samples) in profile.Histogram)
        if (trips >= minimum)
          reached += samples;
      if ((decimal)reached * 10 >= (decimal)profile.TotalSamples * 9)
        return width;
    }
    return 0;
  }

  /// <summary>Cold loops do not justify loop-top padding on an otherwise eligible target.</summary>
  public static bool SuppressLoopAlignment(IrBasicBlock header) {
    ArgumentNullException.ThrowIfNull(header);
    if (!IrProfileMetadata.TryGetLoopTripCounts(header, out var profile) || profile.TotalSamples < _MIN_SAMPLES)
      return false;
    ulong repeated = 0;
    foreach (var (trips, samples) in profile.Histogram)
      if (trips >= 2)
        repeated += samples;
    return (decimal)repeated * 10 < profile.TotalSamples;
  }

  private sealed record Loop(
    IrBasicBlock Header,
    IrBasicBlock Preheader,
    IReadOnlyList<IrBasicBlock> Body,
    IrBasicBlock Latch,
    IrCmp Test,
    IReadOnlyList<IrPhi> Phis);

  /// <summary>
  /// Recognizes the same conservative FOR-like shape as the full unroller, except the bound and trip
  /// count may be runtime values. Header work is only phis + compare + branch, and the body is one
  /// straight-line block chain ending at a single latch. That makes cloning one iteration mechanical
  /// instead of speculative CFG surgery.
  /// </summary>
  private static Loop? Match(IrFunction fn, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp test } branch)
      return null;

    var phis = header.Instructions.OfType<IrPhi>().ToList();
    if (phis.Count == 0
        || header.Instructions.Count != phis.Count + 2
        || !ReferenceEquals(header.Instructions[^2], test)
        || !ReferenceEquals(header.Instructions[^1], branch)
        || test.Users.Count != 1 || !ReferenceEquals(test.Users[0], branch))
      return null;

    var exit = branch.IfFalse;
    var body = new List<IrBasicBlock>();
    IrBasicBlock? latch = null;
    for (var at = branch.IfTrue; latch is null;) {
      if (ReferenceEquals(at, header) || ReferenceEquals(at, exit) || body.Contains(at))
        return null;
      body.Add(at);
      if (at.Phis.Any() || at.Terminator is not IrBr next)
        return null;
      if (ReferenceEquals(next.Target, header))
        latch = at;
      else
        at = next.Target;
    }

    var predecessors = header.Predecessors.ToList();
    if (predecessors.Count != 2)
      return null;
    var preheader = predecessors.SingleOrDefault(block => !ReferenceEquals(block, latch));
    if (preheader?.Terminator is not IrBr preBranch || !ReferenceEquals(preBranch.Target, header))
      return null;

    foreach (var phi in phis)
      if (phi.IncomingBlocks.Count != 2
          || phi.IncomingFrom(preheader) is null
          || phi.IncomingFrom(latch) is null)
        return null;

    // No block other than the header may enter the body from outside. A cloned straight-line prefix
    // otherwise bypasses an edge whose value/side effects it did not reproduce.
    foreach (var block in fn.Blocks)
      if (!body.Contains(block) && !ReferenceEquals(block, header) && block.Terminator is { } terminator)
        foreach (var successor in terminator.Successors)
          if (body.Contains(successor))
            return null;

    foreach (var block in body)
      foreach (var instruction in block.Instructions)
        if (instruction.Users.Any(user => user.Parent is { } where && !body.Contains(where)
            && !ReferenceEquals(where, header)))
          return null;

    var addressTaken = fn.AddressTakenBlocks();
    if (addressTaken.Contains(preheader) || addressTaken.Contains(header) || addressTaken.Overlaps(body))
      return null;

    return new(header, preheader, body, latch, test, phis);
  }

  private static bool Profitable(Loop loop, int peelCount) {
    var bodyInstructions = loop.Body.Sum(static block => block.Instructions.Count);
    // Each copy also gets one compare + conditional branch. Keep a hard cap so a hot-but-large loop
    // does not turn one histogram bucket into a code-size accident.
    return checked((bodyInstructions + 2) * peelCount) <= _MAX_CLONED_INSTRUCTIONS;
  }

  /// <summary>
  /// Builds N guarded copies in front of the original loop. A guard that says "not another trip"
  /// enters the original header with the current phi values; the header repeats the pure comparison
  /// and exits normally. After N successful copies the last cloned latch also enters the original
  /// header, which executes every remaining iteration. The fallback is therefore exact for zero,
  /// shorter, modal, longer, and stale-profile trip counts alike.
  /// </summary>
  private static void PeelPrefix(IrFunction fn, Loop loop, int peelCount) {
    var current = new Dictionary<IrPhi, IrValue>(ReferenceEqualityComparer.Instance);
    var latchValues = new Dictionary<IrPhi, IrValue>(ReferenceEqualityComparer.Instance);
    foreach (var phi in loop.Phis) {
      current[phi] = phi.IncomingFrom(loop.Preheader)!;
      latchValues[phi] = phi.IncomingFrom(loop.Latch)!;
    }

    var stem = "pgo.peel";
    for (var suffix = 1; fn.Blocks.Any(block => block.Label.StartsWith(stem, StringComparison.Ordinal)); ++suffix)
      stem = $"pgo.{suffix}.peel";

    var guardIncomings = new List<(IrBasicBlock Guard, Dictionary<IrPhi, IrValue> Values)>(peelCount);
    IrBasicBlock? firstGuard = null;
    IrBasicBlock? previousLatch = null;

    for (var trip = 0; trip < peelCount; ++trip) {
      var guard = fn.CreateBlock($"{stem}{trip}.guard");
      firstGuard ??= guard;
      if (previousLatch is not null)
        Retarget(previousLatch, guard);

      var before = new Dictionary<IrPhi, IrValue>(current, ReferenceEqualityComparer.Instance);
      var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
      foreach (var phi in loop.Phis)
        seed[phi] = current[phi];

      var clones = IrCloner.Clone(fn, loop.Body, seed, $"{stem}{trip}.");
      var clonedEntry = clones[loop.Body[0]];
      var clonedLatch = clones[loop.Latch];

      var cmp = guard.Append(new IrCmp(
        loop.Test.Pred,
        MapHeaderValue(loop.Test.Lhs, current),
        MapHeaderValue(loop.Test.Rhs, current)) {
          IsSourceCondition = loop.Test.IsSourceCondition,
          FastMathFlags = loop.Test.FastMathFlags,
        });
      guard.Append(new IrCondBr(cmp, clonedEntry, loop.Header));
      guardIncomings.Add((guard, before));

      var next = new Dictionary<IrPhi, IrValue>(ReferenceEqualityComparer.Instance);
      foreach (var phi in loop.Phis) {
        var carried = latchValues[phi];
        next[phi] = seed.GetValueOrDefault(carried, carried);
      }
      current = next;
      previousLatch = clonedLatch;
    }

    // peelCount is positive by policy, so both are established.
    Retarget(previousLatch!, loop.Header);
    Retarget(loop.Preheader, firstGuard!);

    foreach (var phi in loop.Phis) {
      phi.RemoveIncoming(loop.Preheader);
      foreach (var (guard, values) in guardIncomings)
        phi.AddIncoming(values[phi], guard);
      phi.AddIncoming(current[phi], previousLatch!);
    }
  }

  private static IrValue MapHeaderValue(IrValue value, IReadOnlyDictionary<IrPhi, IrValue> current)
    => value is IrPhi phi && current.TryGetValue(phi, out var mapped) ? mapped : value;

  private static void Retarget(IrBasicBlock block, IrBasicBlock target) {
    if (block.Terminator is { } old)
      old.EraseFromParent();
    block.Append(new IrBr(target));
  }
}
