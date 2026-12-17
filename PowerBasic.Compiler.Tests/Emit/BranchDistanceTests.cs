using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class BranchDistanceTests {

  [TestCase(10UL, 1UL)]
  [TestCase(ulong.MaxValue, ulong.MaxValue)]
  public void Link_GivenEqualFallthroughWeight_ThenCloserTargetUsesShortBranch(ulong hot, ulong cold) {
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), hot);
    profile.AddEdgeCount(new("Work", 0), new("Work", 3), cold);
    var baseline = Link(null);
    var optimized = Link(profile);

    Assert.Multiple(() => {
      Assert.That(optimized.Fragments.Where(fragment => fragment.Function == "Work")
        .OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId), Is.EqualTo(new[] { 0, 1, 3, 2 }));
      Assert.That(optimized.Code[(int)optimized.ResolvedExports["Work"] + 1], Is.EqualTo(0x74));
      Assert.That(optimized.Fragments.Single(fragment => fragment.Function == "Work" && fragment.BlockId == 0).Length,
        Is.EqualTo(3));
      Assert.That(optimized.Code.Length, Is.EqualTo(baseline.Code.Length - 2), "word-aligned code image");
      Assert.That(PostLinkLayoutPlanner.MeasureWeightedBranchDistance(baseline, profile),
        Is.EqualTo((UInt128)201 * cold));
      Assert.That(PostLinkLayoutPlanner.MeasureWeightedBranchDistance(optimized, profile), Is.EqualTo((UInt128)cold));
    });
  }

  [Test]
  public void Plan_GivenNoPositiveProfile_ThenNoLayoutIsProposed() {
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 3), 0);

    Assert.That(PostLinkLayoutPlanner.Plan(BuildUnit(), profile), Is.Empty);
  }

  [Test]
  public void Plan_GivenHotterAlternativeFallthrough_ThenPrimaryObjectiveWins() {
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), 1);
    profile.AddEdgeCount(new("Work", 0), new("Work", 3), 10);

    Assert.That(PostLinkLayoutPlanner.Plan(BuildUnit(), profile)["Work"], Is.EqualTo(new[] { 0, 3, 1, 2 }));
  }

  [Test]
  public void Plan_GivenShorterOrderWithLessFallthrough_ThenKeepsTheHotEdgeAdjacent() {
    var unit = BuildUnit();
    unit.Fragments[1] = unit.Fragments[1] with { Length = 200, BodyLength = 200 };
    unit.Fragments[2] = unit.Fragments[2] with { Offset = 206, Length = 1, BodyLength = 1 };
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), 10);
    profile.AddEdgeCount(new("Work", 0), new("Work", 3), 1);

    // Putting #3 immediately after #0 would cost just 10 byte-counts instead of 200,
    // but would sacrifice nine executions of the fall-through edge.
    Assert.That(PostLinkLayoutPlanner.Plan(unit, profile)["Work"], Is.EqualTo(new[] { 0, 1, 3, 2 }));
  }

  [Test]
  public void Plan_GivenGreedyHeatTieBreakIsSuboptimal_ThenAdjacentSweepImprovesDistance() {
    var unit = BuildUnit();
    unit.Fragments[2] = unit.Fragments[2] with {
      Control = PbuFragmentControlKind.Unconditional, PrimaryTargetBlockId = 2, Successors = [2],
    };
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), 10);
    profile.AddEdgeCount(new("Work", 0), new("Work", 3), 1);
    profile.AddEdgeCount(new("Work", 2), new("Work", 2), 100);

    Assert.That(PostLinkLayoutPlanner.Plan(unit, profile)["Work"], Is.EqualTo(new[] { 0, 1, 3, 2 }));
  }

  [Test]
  public void Plan_GivenExactScoreTie_ThenRetainsOriginalOrder() {
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), 10);
    profile.AddBlockCount(new("Work", 3), 100);

    Assert.That(PostLinkLayoutPlanner.Plan(BuildUnit(), profile), Is.Empty);
  }

  private static LinkedImage Link(PostLinkProfile? profile) {
    var linker = new Linker();
    linker.AddUnit(BuildUnit());
    if (profile is not null)
      linker.UsePostLinkProfile(profile);
    return linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });
  }

  private static PbuFile BuildUnit() {
    var unit = new PbuFile { Name = "DISTANCE", Code = new byte[208] };
    unit.Code[0] = 0x90;
    unit.Code[1] = 0x75;
    unit.Code[2] = 3;
    unit.Code[3] = 0xE9;
    unit.Code[4] = 201;
    unit.Code[6] = 0xC3;
    Array.Fill(unit.Code, (byte)0x90, 7, 199);
    unit.Code[206] = 0xC3;
    unit.Code[207] = 0xC3;
    unit.Exports.Add(new("Work", PbuExportKind.Sub, 0, 0));
    unit.Fragments.Add(new("Work", 0, 0, 6, 1, PbuFragmentControlKind.Conditional,
      3, 1, (byte)Condition.Equal, [3, 1]));
    unit.Fragments.Add(new("Work", 1, 6, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 2, 7, 200, 200, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 3, 207, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 5, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 207));
    return unit;
  }
}
