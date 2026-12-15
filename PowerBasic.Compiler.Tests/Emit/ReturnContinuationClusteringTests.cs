using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class ReturnContinuationClusteringTests {

  [TestCase(1UL, 100UL, "Hot")]
  [TestCase(100UL, 1UL, "Cold")]
  public void Run_GivenCompetingReturnSites_ThenWeightedDistanceDecreases(
      ulong coldCount, ulong hotCount, string preferred) {
    var unit = SharedCallee();
    var profile = new PostLinkProfile();
    profile.AddReturnCount(new("Work", 0), new("Cold", 0), 0, coldCount);
    profile.AddReturnCount(new("Work", 0), new("Hot", 0), 0, hotCount);

    var rewritten = ReturnContinuationClustering.Run(unit, profile);

    Assert.Multiple(() => {
      Assert.That(WeightedDistance(rewritten, coldCount, hotCount),
        Is.LessThanOrEqualTo(WeightedDistance(unit, coldCount, hotCount)));
      Assert.That(Distance(rewritten, preferred), Is.LessThanOrEqualTo(Distance(unit, preferred)));
      if (preferred == "Hot")
        Assert.That(WeightedDistance(rewritten, coldCount, hotCount),
          Is.LessThan(WeightedDistance(unit, coldCount, hotCount)));
      Assert.That(rewritten.Fragments.Single(f => f.Function == "Anchor").Offset, Is.Zero);
      Assert.That(rewritten.Code.Length, Is.EqualTo(unit.Code.Length));
      foreach (var call in rewritten.RelativeFixups) {
        var address = (int)call.InstructionOffset;
        var displacement = unchecked((short)(rewritten.Code[address + 1] | rewritten.Code[address + 2] << 8));
        Assert.That(address + 3 + displacement, Is.EqualTo(Offset(rewritten, "Work")));
        Assert.That(rewritten.Code[address + 3], Is.EqualTo(0xC3));
      }
      Assert.That(rewritten.Exports.Single(e => e.Name == "Work").CodeOffset,
        Is.EqualTo(Offset(rewritten, "Work")));
      Assert.That(unit.Code[2], Is.EqualTo(0xE8));
    });
  }

  [Test]
  public void Run_GivenMissingOrStaleEvidence_ThenOriginalUnitIsReturned() {
    var unit = SharedCallee();
    var profile = new PostLinkProfile();
    Assert.That(ReturnContinuationClustering.Run(unit, profile), Is.SameAs(unit));
    profile.AddReturnCount(new("Work", 0), new("Hot", 0), 0, 0);
    profile.AddReturnCount(new("Work", 0), new("Hot", 0), 1, ulong.MaxValue);
    profile.AddReturnCount(new("Padding", 0), new("Hot", 0), 0, ulong.MaxValue);
    Assert.That(ReturnContinuationClustering.Run(unit, profile), Is.SameAs(unit));
  }

  [Test]
  public void Link_GivenReturnProfile_ThenFinalFragmentMapReflectsClustering() {
    var unit = SharedCallee();
    var profile = new PostLinkProfile();
    profile.AddReturnCount(new("Work", 0), new("Hot", 0), 0, 100);
    var linker = new Linker();
    linker.AddUnit(unit);
    linker.UsePostLinkProfile(profile);

    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });

    var work = image.Fragments.Single(f => f.Function == "Work");
    var hot = image.Fragments.Single(f => f.Function == "Hot");
    Assert.That(Math.Abs((long)work.Offset + work.Length - hot.Offset - 3), Is.LessThan(5));
  }

  [Test]
  public void Run_GivenMovedNonEntryExit_ThenCalleeBranchAndCallTargetAreRepaired() {
    var unit = SharedCallee();
    unit.Code = [0xC3, 0x90, 0x90, 0xC3, 0xE8, 0xFA, 0xFF, 0xC3,
      0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0xC3, 0xE8, 0xEE, 0xFF, 0xC3];
    for (var index = 2; index < unit.Fragments.Count; ++index) {
      unit.Fragments[index] = unit.Fragments[index] with { Offset = unit.Fragments[index].Offset + 2 };
      unit.Exports[index] = unit.Exports[index] with { CodeOffset = unit.Exports[index].CodeOffset + 2 };
    }
    unit.Fragments[1] = new("Work", 0, 1, 2, 2, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]);
    unit.Fragments.Add(new("Work", 1, 3, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups[0] = unit.RelativeFixups[0] with { InstructionOffset = 4 };
    unit.RelativeFixups[1] = unit.RelativeFixups[1] with { InstructionOffset = 16 };
    var profile = new PostLinkProfile();
    profile.AddReturnCount(new("Work", 1), new("Hot", 0), 0, 100);

    var rewritten = ReturnContinuationClustering.Run(unit, profile);

    var entry = rewritten.Fragments.Single(f => f.Function == "Work" && f.BlockId == 0);
    var exit = rewritten.Fragments.Single(f => f.Function == "Work" && f.BlockId == 1);
    var hot = rewritten.Fragments.Single(f => f.Function == "Hot");
    var jump = rewritten.RelativeFixups.Single(f => f.Kind == PbuRelativeFixupKind.Jump);
    Assert.Multiple(() => {
      Assert.That(rewritten, Is.Not.SameAs(unit));
      Assert.That(jump.TargetOffset, Is.EqualTo(exit.Offset));
      Assert.That(jump.InstructionOffset, Is.EqualTo(entry.Offset + entry.BodyLength));
      Assert.That(entry.Successors, Is.EqualTo(new[] { 1 }));
      Assert.That(rewritten.RelativeFixups.Where(f => f.Kind == PbuRelativeFixupKind.Call)
        .Select(f => f.TargetOffset), Is.All.EqualTo(entry.Offset));
      Assert.That(Math.Abs((long)exit.Offset + exit.Length - hot.Offset - 3), Is.LessThan(5));
      Assert.That(rewritten.Code[(int)exit.Offset], Is.EqualTo(0xC3));
    });
  }

  [Test]
  public void Run_GivenOpaqueGap_ThenReturnFragmentsDoNotCrossIt() {
    var unit = SharedCallee();
    unit.Fragments.RemoveAll(f => f.Function == "Padding");
    var profile = new PostLinkProfile();
    profile.AddReturnCount(new("Work", 0), new("Hot", 0), 0, 100);
    Assert.That(ReturnContinuationClustering.Run(unit, profile), Is.SameAs(unit));
  }

  private static long WeightedDistance(PbuFile unit, ulong cold, ulong hot)
    => checked(Distance(unit, "Cold") * (long)cold + Distance(unit, "Hot") * (long)hot);

  private static long Distance(PbuFile unit, string caller)
    => Math.Abs((long)Offset(unit, "Work") + 1 - Offset(unit, caller) - 3);

  private static uint Offset(PbuFile unit, string function)
    => unit.Fragments.Single(f => f.Function == function).Offset;

  private static PbuFile SharedCallee() {
    var unit = new PbuFile {
      Name = "RETURNS",
      Code = [0xC3, 0xC3, 0xE8, 0xFC, 0xFF, 0xC3,
        0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0xC3,
        0xE8, 0xF0, 0xFF, 0xC3],
    };
    foreach (var (name, offset, length) in new (string, uint, uint)[] {
      ("Anchor", 0, 1), ("Work", 1, 1), ("Cold", 2, 4), ("Padding", 6, 8), ("Hot", 14, 4),
    }) {
      unit.Exports.Add(new(name, PbuExportKind.Sub, 0, offset));
      unit.Fragments.Add(new(name, 0, offset, length, length, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    }
    unit.RelativeFixups.Add(new(2, 3, PbuRelativeFixupKind.Call, 0, 1));
    unit.RelativeFixups.Add(new(14, 3, PbuRelativeFixupKind.Call, 0, 1));
    return unit;
  }
}
