namespace PowerBasic.Compiler.Backend;

/// <summary>
/// The first-fit search the flat back ends use to share frame cells between values whose lives never
/// meet. The live cells are kept sorted by offset, so a search is one forward pass over them instead
/// of a rescan of every cell per step.
/// </summary>
internal static class FrameSlotPacking {

  /// <summary>
  /// Inserts a cell after every cell at a lower or equal offset, so cells at one offset keep the order
  /// they were added in - the order a stable sort of the unsorted list would give them.
  /// </summary>
  public static void Insert(List<(int End, int Offset, int Bytes)> sortedActive, (int End, int Offset, int Bytes) slot) {
    var at = sortedActive.Count;
    while (at > 0 && sortedActive[at - 1].Offset > slot.Offset)
      --at;
    sortedActive.Insert(at, slot);
  }

  /// <summary>
  /// The offset reached from <paramref name="offset"/> by repeatedly moving past the furthest end of
  /// every live cell the candidate overlaps, rounded up to <paramref name="alignment"/>. The cells that
  /// start below the candidate's end form a prefix of the sorted list; its furthest end tells both
  /// whether any of them overlaps and where the next candidate lies, and the prefix only grows.
  /// </summary>
  public static int FirstFreeOffset(List<(int End, int Offset, int Bytes)> sortedActive, int offset, int bytes,
      int alignment) {
    var reach = int.MinValue;
    var next = 0;
    while (true) {
      for (; next < sortedActive.Count && sortedActive[next].Offset < offset + bytes; ++next)
        reach = Math.Max(reach, sortedActive[next].Offset + sortedActive[next].Bytes);
      if (reach <= offset)
        return offset;
      offset = (reach + alignment - 1) / alignment * alignment;
    }
  }
}
