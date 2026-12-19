using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// The flat back ends' frame-cell first fit, kept sorted for speed, against the rescanning search it
/// replaced: both must pick the same offset for every cell, or the frames - and the bytes - change.
/// </summary>
[TestFixture]
public sealed class FrameSlotPackingTests {

  /// <summary>The original search: while anything overlaps, move past the furthest overlapping end.</summary>
  private static int Rescanning(List<(int End, int Offset, int Bytes)> active, int offset, int bytes, int alignment) {
    while (active.Any(slot => offset + bytes > slot.Offset && slot.Offset + slot.Bytes > offset))
      offset = (active.Where(slot => offset + bytes > slot.Offset && slot.Offset + slot.Bytes > offset)
        .Max(slot => slot.Offset + slot.Bytes) + alignment - 1) / alignment * alignment;
    return offset;
  }

  [Test]
  public void FirstFreeOffset_GivenRandomLiveCells_ThenPicksWhatRescanningPicks() {
    var random = new Random(903);
    for (var round = 0; round < 200; ++round) {
      var unsorted = new List<(int End, int Offset, int Bytes)>();
      var sorted = new List<(int End, int Offset, int Bytes)>();
      for (var value = 0; value < 60; ++value) {
        var start = value + random.Next(3);
        unsorted.RemoveAll(slot => slot.End < start);
        sorted.RemoveAll(slot => slot.End < start);
        var size = 1 << random.Next(4);
        var alignment = round % 2 == 0 ? size : 1;
        var from = round % 3 == 0 ? random.Next(16) : 0;

        var expected = Rescanning(unsorted, from, size, alignment);
        var actual = FrameSlotPacking.FirstFreeOffset(sorted, from, size, alignment);

        Assert.That(actual, Is.EqualTo(expected), $"round {round}, value {value}");
        var cell = (start + random.Next(20), actual, size);
        unsorted.Add(cell);
        FrameSlotPacking.Insert(sorted, cell);
        Assert.That(sorted, Is.EqualTo(unsorted.OrderBy(slot => slot.Offset).ToList()),
          "sorted by offset, ties in insertion order, as a stable sort of the unsorted list");
      }
    }
  }

  [Test]
  public void FirstFreeOffset_GivenNoLiveCells_ThenKeepsTheStart() {
    Assert.That(FrameSlotPacking.FirstFreeOffset([], 0, 4, 4), Is.Zero);
    Assert.That(FrameSlotPacking.FirstFreeOffset([], 7, 2, 1), Is.EqualTo(7));
  }

  [Test]
  public void FirstFreeOffset_GivenACellTouchingTheCandidate_ThenTouchingIsNoOverlap() {
    List<(int End, int Offset, int Bytes)> active = [(10, 0, 4), (10, 8, 4)];

    Assert.That(FrameSlotPacking.FirstFreeOffset(active, 0, 4, 4), Is.EqualTo(4));
    Assert.That(FrameSlotPacking.FirstFreeOffset(active, 0, 8, 8), Is.EqualTo(16));
  }
}
