using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// Chooses a result register for one full-width, lane-wise word operation. The lane map names
/// the logical element at each physical position, not merely the occupied register. Liveness
/// comes from the caller's use chain; no live source may be overwritten.
/// </summary>
internal static class PackedLaneAllocator {

  internal readonly record struct Operand(Reg? Register, ReadOnlyMemory<int> Lanes, bool IsLastUse);
  internal readonly record struct Plan(Reg Destination, Reg FirstSource, Reg? SecondSource, bool NeedsCopy);

  /// <summary>
  /// Returns a plan without lane shuffles, or null if the requested layout or register pressure
  /// requires a different lowering. The first source must be in a register; the second may be
  /// memory. The caller supplies a free register, if any, from the same register file.
  /// </summary>
  internal static Plan? Allocate(Operand left, Operand right, ReadOnlySpan<int> resultLanes,
      Reg? free, bool destructive, bool commutative) {
    if (left.Register is not { } first || !MatchesWidth(first, resultLanes.Length)
        || !left.Lanes.Span.SequenceEqual(resultLanes) || !right.Lanes.Span.SequenceEqual(resultLanes))
      return null;
    if (right.Register is { } second && !MatchesWidth(second, resultLanes.Length))
      return null;
    if (left.IsLastUse && (right.Register != first || right.IsLastUse))
      return new(first, first, right.Register, false);
    if (right.Register is { } last && last != first && right.IsLastUse) {
      if (!destructive)
        return new(last, first, last, false);
      if (commutative)
        return new(last, last, first, false);
    }
    if (free is not { } available || available == first || available == right.Register
        || !MatchesWidth(available, resultLanes.Length))
      return null;
    return new(available, first, right.Register, destructive);
  }

  private static bool MatchesWidth(Reg register, int lanes) => register.Index() < 8 && (lanes switch {
    4 => register.IsMmx(),
    8 => register.IsXmm(),
    16 => register.IsYmm(),
    32 => register.IsZmm(),
    _ => false,
  });
}
