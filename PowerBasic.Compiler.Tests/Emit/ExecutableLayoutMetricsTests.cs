using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class ExecutableLayoutMetricsTests {

  private static LinkedImage Image(params LinkedFragment[] fragments)
    => new(new byte[64], [], 0, [], new Dictionary<string, uint>()) { Fragments = fragments };

  [Test]
  public void Replay_GivenCrossingHotRanges_ThenCountsDistinctGranulesAndWeightedEdges() {
    var image = Image(
      new("MAIN", "Work", 0, 3, 3, [1, 2]),
      new("MAIN", "Work", 1, 6, 2, []),
      new("MAIN", "Work", 2, 20, 2, []));
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), 10);
    profile.AddBlockCount(new("Work", 1), 9);
    profile.AddBlockCount(new("Work", 2), 0);
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), 9);
    profile.AddEdgeCount(new("Work", 0), new("Work", 2), 1);
    var startup = new PostLinkProfile();
    startup.AddBlockCount(new("Work", 2), 1);

    var metrics = ExecutableLayoutMetrics.Replay(image, profile, startup, 8, 4);

    Assert.Multiple(() => {
      Assert.That(metrics.HotPages, Is.EqualTo(1));
      Assert.That(metrics.HotCacheLines, Is.EqualTo(2));
      Assert.That(metrics.StartupPages, Is.EqualTo(1));
      Assert.That(metrics.WeightedAdjacencyRatio, Is.EqualTo(0.9m));
      Assert.That(metrics.WeightedFallthroughRatio, Is.Null);
      Assert.That(metrics.WeightedBranchDistance, Is.EqualTo(1.4m));
      Assert.That(metrics.HotToColdTransfers, Is.EqualTo(1m));
    });
  }

  [Test]
  public void Replay_GivenEmptyProfile_ThenEdgeMetricsAreUnknown() {
    var metrics = ExecutableLayoutMetrics.Replay(Image(), new PostLinkProfile());

    Assert.Multiple(() => {
      Assert.That(metrics.WeightedAdjacencyRatio, Is.Null);
      Assert.That(metrics.WeightedBranchDistance, Is.Null);
      Assert.That(metrics.HotPages, Is.Zero);
      Assert.That(metrics.StartupPages, Is.Null);
    });
  }

  [Test]
  public void Replay_GivenStalePositiveCount_ThenRejectsInsteadOfReportingZeroCost() {
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Missing", 0), 1);

    Assert.Throws<InvalidDataException>(() => ExecutableLayoutMetrics.Replay(Image(), profile));
  }

  [Test]
  public void Replay_GivenKnownBlocksButStaleEdge_ThenRejectsProfile() {
    var image = Image(new("MAIN", "A", 0, 0, 2, []), new("MAIN", "A", 1, 2, 2, []));
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("A", 0), new("A", 1), 1);

    Assert.Throws<InvalidDataException>(() => ExecutableLayoutMetrics.Replay(image, profile));
    Assert.Throws<InvalidDataException>(() => ExecutableLayoutMetrics.Replay(image, new(), profile));
  }

  [Test]
  public void Replay_GivenOverlappingRanges_ThenRejectsMap() {
    var image = Image(new("MAIN", "A", 0, 0, 5, []), new("MAIN", "B", 0, 4, 2, []));

    Assert.Throws<InvalidDataException>(() => ExecutableLayoutMetrics.Replay(image, new()));
  }

  [Test]
  public void Replay_GivenDuplicateIdentity_ThenRejectsMap() {
    var image = Image(new("MAIN", "A", 0, 0, 4, []), new("OTHER", "A", 0, 4, 2, []));

    Assert.Throws<InvalidDataException>(() => ExecutableLayoutMetrics.Replay(image, new()));
  }

  [Test]
  public void AreAdjacent_GivenContiguousFunctions_ThenTrueButInterleavedFunctionsAreFalse() {
    var contiguous = Image(new("MAIN", "A", 0, 0, 2, []), new("MAIN", "B", 0, 2, 2, []));
    var interleaved = Image(new("MAIN", "A", 0, 0, 2, []), new("MAIN", "B", 0, 2, 2, []),
      new("MAIN", "A", 1, 4, 2, []));

    Assert.Multiple(() => {
      Assert.That(ExecutableLayoutMetrics.AreAdjacent(contiguous, "A", "B"), Is.True);
      Assert.That(ExecutableLayoutMetrics.AreAdjacent(interleaved, "A", "B"), Is.False);
      Assert.That(ExecutableLayoutMetrics.AreAdjacent(contiguous, "A", "A"), Is.False);
      Assert.Throws<InvalidDataException>(() => ExecutableLayoutMetrics.AreAdjacent(contiguous, "A", "Missing"));
    });
  }

  [Test]
  public void Replay_GivenMaximumCounts_ThenWeightedMeanDoesNotOverflow() {
    var image = Image(new("MAIN", "A", 0, 0, 1, [1, 2]), new("MAIN", "A", 1, 1, 1, []),
      new("MAIN", "A", 2, 3, 1, []));
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("A", 0), new("A", 1), ulong.MaxValue);
    profile.AddEdgeCount(new("A", 0), new("A", 2), ulong.MaxValue);

    var metrics = ExecutableLayoutMetrics.Replay(image, profile);

    Assert.Multiple(() => {
      Assert.That(metrics.WeightedAdjacencyRatio, Is.EqualTo(0.5m));
      Assert.That(metrics.WeightedBranchDistance, Is.EqualTo(1m));
    });
  }

  [Test]
  public void IsCold_GivenKnownColdFunction_ThenRequiresPlacementOutsideHotSpan() {
    var image = Image(new("MAIN", "Hot", 0, 0, 2, []), new("MAIN", "Cold", 0, 8, 2, []),
      new("MAIN", "Other", 0, 12, 2, []));
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Hot", 0), 1);

    Assert.That(ExecutableLayoutMetrics.IsCold(image, profile, "Cold"), Is.False);
    profile.AddBlockCount(new("Cold", 0), 0);
    Assert.That(ExecutableLayoutMetrics.IsCold(image, profile, "Cold"), Is.True);
    profile.AddBlockCount(new("Other", 0), 1);
    Assert.That(ExecutableLayoutMetrics.IsCold(image, profile, "Cold"), Is.False);
  }

  [Test]
  public void ReplayTrace_GivenEvictionAndReturn_ThenCountsColdStartLruMisses() {
    var image = Image(new("MAIN", "Work", 0, 0, 5, []), new("MAIN", "Work", 1, 8, 4, []));
    PostLinkBlockId[] trace = [new("Work", 0), new("Work", 1), new("Work", 0)];

    var result = ExecutableLayoutMetrics.ReplayTrace(image, trace, pageSize: 8, cacheLineSize: 4,
      pageCapacity: 1, lineCapacity: 2);

    Assert.Multiple(() => {
      Assert.That(result.EstimatedInstructionCacheMisses, Is.EqualTo(5UL));
      Assert.That(result.EstimatedInstructionTlbMisses, Is.EqualTo(3UL));
      Assert.That(ExecutableLayoutMetrics.ReplayTrace(image, [], 8, 4, 1, 2)
        .EstimatedInstructionCacheMisses, Is.Zero);
      Assert.Throws<InvalidDataException>(() =>
        ExecutableLayoutMetrics.ReplayTrace(image, [new("Missing", 0)], 8, 4, 1, 2));
      Assert.Throws<ArgumentOutOfRangeException>(() =>
        ExecutableLayoutMetrics.ReplayTrace(image, trace, 8, 4, 0, 2));
    });
  }

  [Test]
  public void Replay_GivenKnownPaddingAndBranchRecords_ThenOnlyCountsRecordedBytesAndBranches() {
    var image = Image(new("MAIN", "A", 0, 0, 2, []), new("OTHER", "B", 0, 8, 2, [])) with {
      KnownPadding = [(3u, 1u), (20u, 1u)],
      RelativeFixups = [
        new(0, 2, PbuRelativeFixupKind.Conditional, 0, 8),
        new(4, 3, PbuRelativeFixupKind.Jump, 0, 8),
        new(10, 3, PbuRelativeFixupKind.Call, 0, 0),
      ],
    };
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("A", 0), 1);
    profile.AddBlockCount(new("B", 0), 1);

    var metrics = ExecutableLayoutMetrics.Replay(image, profile);

    Assert.Multiple(() => {
      Assert.That(metrics.KnownPaddingBytesInHotSpan, Is.EqualTo(1));
      Assert.That(metrics.MappedShortBranches, Is.EqualTo(1));
      Assert.That(metrics.MappedLongBranches, Is.EqualTo(1));
    });
  }
}
