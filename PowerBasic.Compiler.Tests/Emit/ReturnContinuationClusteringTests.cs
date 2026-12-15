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
