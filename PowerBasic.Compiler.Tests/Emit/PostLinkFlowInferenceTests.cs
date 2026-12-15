using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class PostLinkFlowInferenceTests {

  [Test]
  public void Attribute_GivenKnownPredecessorAtJoin_ThenAmbiguousFlowSatisfiesOtherTarget() {
    var profile = Attribute([[1, 2], [3, 4], [3], [], []], [120, 60, 60, 60, 60]);

    Assert.Multiple(() => {
      Assert.That(Edge(profile, 0, 1), Is.EqualTo(60));
      Assert.That(Edge(profile, 0, 2), Is.EqualTo(60));
      Assert.That(Edge(profile, 1, 3), Is.Zero);
      Assert.That(Edge(profile, 1, 4), Is.EqualTo(60));
      Assert.That(Edge(profile, 2, 3), Is.EqualTo(60));
    });
  }

  [Test]
  public void Attribute_GivenBalancedIntermediateTarget_ThenReassignsAcrossSeveralBranches() {
    var profile = Attribute([[3, 4], [4, 5], [3], [], [], []], [10, 20, 10, 10, 20, 10]);

    Assert.Multiple(() => {
      Assert.That(Edge(profile, 0, 3), Is.Zero);
      Assert.That(Edge(profile, 0, 4), Is.EqualTo(10UL));
      Assert.That(Edge(profile, 1, 4), Is.EqualTo(10UL));
      Assert.That(Edge(profile, 1, 5), Is.EqualTo(10UL));
      Assert.That(Edge(profile, 2, 3), Is.EqualTo(10UL));
    });
  }

  [Test]
  public void Attribute_GivenLoopBackedge_ThenEntryFlowIsReconciledWithLoopHeader() {
    var profile = Attribute([[1, 2], [2, 3], [1], []], [10, 100, 90, 10]);

    Assert.Multiple(() => {
      Assert.That(Edge(profile, 0, 1), Is.EqualTo(10));
      Assert.That(Edge(profile, 0, 2), Is.Zero);
      Assert.That(Edge(profile, 1, 2), Is.EqualTo(90));
      Assert.That(Edge(profile, 1, 3), Is.EqualTo(10));
      Assert.That(Edge(profile, 2, 1), Is.EqualTo(90));
    });
  }

  [Test]
  public void Attribute_GivenInconsistentObservations_ThenOutgoingFlowRemainsConserved() {
    var profile = Attribute([[1, 2], [2], []], [ulong.MaxValue, ulong.MaxValue, 1]);
    Assert.Multiple(() => {
      Assert.That((UInt128)Edge(profile, 0, 1) + Edge(profile, 0, 2), Is.EqualTo((UInt128)ulong.MaxValue));
      Assert.That(Edge(profile, 1, 2), Is.EqualTo(ulong.MaxValue));
    });
  }

  private static ulong Edge(PostLinkProfile profile, int source, int target)
    => profile.EdgeCounts.GetValueOrDefault(new(new("Work", source), new("Work", target)));

  private static PostLinkProfile Attribute(int[][] successors, ulong[] counts) {
    var image = new LinkedImage(new byte[successors.Length], [], 0, [], new Dictionary<string, uint>()) {
      Fragments = successors.Select((edges, id) => new LinkedFragment("MAIN", "Work", id, (uint)id, 1, edges))
        .ToArray(),
    };
    return PostLinkSampleAttribution.Attribute(image,
      counts.Select((count, id) => new PostLinkIpSample((uint)id, count)));
  }
}
