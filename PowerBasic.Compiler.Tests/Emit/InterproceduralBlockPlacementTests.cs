using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class InterproceduralBlockPlacementTests {

  [Test]
  public void Link_GivenTwoSampledProcedures_ThenHotBlocksShareOneRegionAndTargetsMove() {
    var unit = BuildUnit();
    var image = Link(unit, Profile());

    Assert.Multiple(() => {
      Assert.That(image.Fragments.Select(fragment => (fragment.Function, fragment.BlockId)),
        Is.EqualTo(new[] { ("A", 0), ("A", 2), ("B", 0), ("B", 2), ("A", 1), ("B", 1) }));
      Assert.That(image.Code, Is.EqualTo(new byte[] {
        0xE8, 3, 0, 0x75, 5, 0xC3, 0x90, 0x75, 3, 0xC3, 0x90, 0xC3, 0x90, 0xC3,
      }));
      Assert.That(image.ResolvedExports["A"], Is.Zero);
      Assert.That(image.ResolvedExports["B"], Is.EqualTo(6));
      Assert.That(image.ResolvedExports["ColdA"], Is.EqualTo(10));
      Assert.That(image.Data, Is.EqualTo(new byte[] { 10, 0 }));
      Assert.That(unit.Code[1], Is.EqualTo(5), "the input remains reusable");
    });

    var sampled = PostLinkSampleAttribution.Attribute(image, [new(10, 7), new(6, 9)]);
    Assert.That(sampled.BlockCounts[new("A", 1)], Is.EqualTo(7));
    Assert.That(sampled.BlockCounts[new("B", 0)], Is.EqualTo(9));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Link_GivenNoUsableProfileOrOpaqueGap_ThenOrderIsUnchanged(bool gap) {
    var unit = BuildUnit(gap);
    var baseline = Link(unit, null);
    var image = Link(unit, gap ? Profile() : new PostLinkProfile());

    Assert.That(image.Code, Is.EqualTo(baseline.Code));
    Assert.That(image.Fragments, Is.EqualTo(baseline.Fragments));
  }

  [Test]
  public void Link_GivenAnUnsampledProcedure_ThenItIsNotReordered() {
    var unit = BuildUnit();
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("A", 0), 100);
    profile.AddBlockCount(new("A", 2), 100);

    Assert.That(Link(unit, profile).Code, Is.EqualTo(Link(unit, null).Code));
  }

  private static LinkedImage Link(PbuFile unit, PostLinkProfile? profile) {
    var linker = new Linker();
    if (profile is not null)
      linker.UsePostLinkProfile(profile);
    return linker.Link(unit);
  }

  private static PostLinkProfile Profile() {
    var profile = new PostLinkProfile();
    foreach (var function in new[] { "A", "B" }) {
      profile.AddBlockCount(new(function, 0), 100);
      profile.AddBlockCount(new(function, 1), 1);
      profile.AddBlockCount(new(function, 2), 100);
    }
    return profile;
  }

  private static PbuFile BuildUnit(bool gap = false) {
    var unit = new PbuFile { Name = "MAIN", Data = [5, 0] };
    var b = gap ? 9u : 8u;
    unit.Code = [
      0xE8, (byte)(b - 3), 0, 0x74, 2, 0x90, 0xC3, 0xC3,
      .. (gap ? new byte[] { 0xCC } : Array.Empty<byte>()),
      0x90, 0x74, 2, 0x90, 0xC3, 0xC3,
    ];
    unit.Exports.Add(new("A", PbuExportKind.Sub, 0, 0));
    unit.Exports.Add(new("B", PbuExportKind.Sub, 0, b));
    unit.Exports.Add(new("ColdA", PbuExportKind.Sub, 0, 5));
    unit.Fixups.Add(new(0, PbuFixupKind.NearCode, 0, InData: true));
    unit.Fragments.Add(new("A", 0, 0, 5, 3, PbuFragmentControlKind.Conditional, 2, 1, 4, [1, 2]));
    unit.Fragments.Add(new("A", 1, 5, 2, 2, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("A", 2, 7, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 0, b, 3, 1, PbuFragmentControlKind.Conditional, 2, 1, 4, [1, 2]));
    unit.Fragments.Add(new("B", 1, b + 3, 2, 2, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 2, b + 5, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, b));
    unit.RelativeFixups.Add(new(3, 2, PbuRelativeFixupKind.Conditional, 4, 7));
    unit.RelativeFixups.Add(new(b + 1, 2, PbuRelativeFixupKind.Conditional, 4, b + 5));
    return unit;
  }
}
