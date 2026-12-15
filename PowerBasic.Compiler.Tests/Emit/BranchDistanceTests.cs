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
      Assert.That(optimized.Code.Length, Is.EqualTo(baseline.Code.Length - 3));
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
