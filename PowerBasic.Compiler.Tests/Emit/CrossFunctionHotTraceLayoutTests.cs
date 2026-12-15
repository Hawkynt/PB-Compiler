using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class CrossFunctionHotTraceLayoutTests {

  [Test]
  public void Link_GivenHotCallAcrossProcedures_ThenCalleeFollowsCallSiteAndTransfersRemainValid() {
    var unit = CallUnit();
    var profile = HotProfile();
    var linker = new Linker();
    linker.AddUnit(unit);
    linker.UsePostLinkProfile(profile);

    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });
    var fragments = image.Fragments.Where(fragment => fragment.Unit == unit.Name)
      .OrderBy(fragment => fragment.Offset).ToArray();
    var start = (int)fragments[0].Offset;

    Assert.Multiple(() => {
      Assert.That(fragments.Select(fragment => new PostLinkBlockId(fragment.Function, fragment.BlockId)),
        Is.EqualTo(new PostLinkBlockId[] { new("A", 0), new("B", 0), new("B", 1), new("A", 1) }));
      Assert.That(image.Code[start..(start + 8)],
        Is.EqualTo(new byte[] { 0xE8, 2, 0, 0xEB, 2, 0x90, 0xC3, 0xC3 }));
      Assert.That(image.ResolvedExports["A"], Is.EqualTo(start));
      Assert.That(image.ResolvedExports["B"], Is.EqualTo(start + 5));
      Assert.That(fragments[0].Successors, Is.EqualTo(new[] { 1 }));
      Assert.That(unit.Code, Is.EqualTo(new byte[] { 0xE8, 1, 0, 0xC3, 0x90, 0xC3 }));
    });
  }

  [Test]
  public void Link_GivenNestedHotCalls_ThenThreeProceduresFormOneTraceWithValidContinuations() {
    var unit = new PbuFile {
      Name = "NESTED",
      Code = [0xE8, 1, 0, 0xC3, 0xE8, 1, 0, 0xC3, 0x90, 0xC3],
    };
    unit.Exports.Add(new("A", PbuExportKind.Sub, 0, 0));
    unit.Exports.Add(new("B", PbuExportKind.Sub, 0, 4));
    unit.Exports.Add(new("C", PbuExportKind.Sub, 0, 8));
    unit.Fragments.Add(new("A", 0, 0, 3, 3, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("A", 1, 3, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 0, 4, 3, 3, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("B", 1, 7, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("C", 0, 8, 1, 1, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("C", 1, 9, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, 4));
    unit.RelativeFixups.Add(new(4, 3, PbuRelativeFixupKind.Call, 0, 8));

    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("A", 0), new("B", 0), 100);
    profile.AddEdgeCount(new("B", 0), new("C", 0), 90);
    profile.AddEdgeCount(new("C", 0), new("C", 1), 80);
    profile.AddEdgeCount(new("A", 0), new("A", 1), 10);
    profile.AddEdgeCount(new("B", 0), new("B", 1), 10);
    var linker = new Linker();
    linker.AddUnit(unit);
    linker.UsePostLinkProfile(profile);

    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });
    var fragments = image.Fragments.OrderBy(fragment => fragment.Offset).ToArray();
    var start = (int)fragments[0].Offset;

    Assert.Multiple(() => {
      Assert.That(fragments.Select(fragment => new PostLinkBlockId(fragment.Function, fragment.BlockId)),
        Is.EqualTo(new PostLinkBlockId[] {
          new("A", 0), new("B", 0), new("C", 0), new("C", 1), new("A", 1), new("B", 1),
        }));
      Assert.That(image.Code[start..(start + 14)], Is.EqualTo(new byte[] {
        0xE8, 2, 0, 0xEB, 7, 0xE8, 2, 0, 0xEB, 3, 0x90, 0xC3, 0xC3, 0xC3,
      }));
      Assert.That(image.ResolvedExports["B"], Is.EqualTo(start + 5));
      Assert.That(image.ResolvedExports["C"], Is.EqualTo(start + 10));
    });
  }

  [Test]
  public void Link_GivenNoCrossProcedureEvidence_ThenOriginalLayoutRemains() {
    var unit = CallUnit();
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("A", 0), new("A", 1), 10);
    var linker = new Linker();
    linker.AddUnit(unit);
    linker.UsePostLinkProfile(profile);

    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });

    Assert.That(image.Fragments.OrderBy(fragment => fragment.Offset)
      .Select(fragment => new PostLinkBlockId(fragment.Function, fragment.BlockId)),
      Is.EqualTo(new PostLinkBlockId[] { new("A", 0), new("A", 1), new("B", 0), new("B", 1) }));
  }

  [Test]
  public void Link_GivenOpaqueGap_ThenHotCallDoesNotMoveFragmentsAcrossIt() {
    var unit = CallUnit(gap: true);
    var linker = new Linker();
    linker.AddUnit(unit);
    linker.UsePostLinkProfile(HotProfile());

    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });
    var start = (int)image.ResolvedExports["A"];

    Assert.Multiple(() => {
      Assert.That(image.ResolvedExports["B"], Is.EqualTo(start + 5));
      Assert.That(image.Code[start..(start + 7)], Is.EqualTo(unit.Code));
    });
  }

  [Test]
  public void Link_GivenCrossEdgeWithoutRecordedCall_ThenRejectsStaleProfile() {
    var unit = CallUnit();
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("A", 1), new("B", 0), 100);
    var linker = new Linker();
    linker.AddUnit(unit);
    linker.UsePostLinkProfile(profile);

    Assert.That(() => linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] }),
      Throws.TypeOf<LinkException>().With.Message.Contains("stale post-link profile edge"));
  }

  [Test]
  public void Link_GivenRetainedShortJumpCannotReach_ThenDeclinesCrossFunctionMovement() {
    var unit = new PbuFile { Name = "TRACE", Code = new byte[206] };
    Array.Fill(unit.Code, (byte)0x90);
    unit.Code[0] = 0xE8;
    unit.Code[1] = 2;
    unit.Code[2] = 0;
    unit.Code[3] = 0xEB;
    unit.Code[4] = 0;
    unit.Code[205] = 0xC3;
    unit.Exports.Add(new("A", PbuExportKind.Sub, 0, 0));
    unit.Exports.Add(new("B", PbuExportKind.Sub, 0, 5));
    unit.Fragments.Add(new("A", 0, 0, 3, 3, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("A", 1, 3, 2, 2, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 0, 5, 200, 200, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("B", 1, 205, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, 5));
    unit.RelativeFixups.Add(new(3, 2, PbuRelativeFixupKind.Jump, 0, 5));

    var linker = new Linker();
    linker.AddUnit(unit);
    linker.UsePostLinkProfile(HotProfile());
    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });
    var start = (int)image.ResolvedExports["A"];

    Assert.Multiple(() => {
      Assert.That(image.ResolvedExports["B"], Is.EqualTo(start + 5));
      Assert.That(image.Code[start..(start + unit.Code.Length)], Is.EqualTo(unit.Code));
    });
  }

  private static PostLinkProfile HotProfile() {
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("A", 0), new("B", 0), 100);
    profile.AddEdgeCount(new("B", 0), new("B", 1), 100);
    profile.AddEdgeCount(new("A", 0), new("A", 1), 10);
    return profile;
  }

  private static PbuFile CallUnit(bool gap = false) {
    var target = gap ? 5u : 4u;
    var unit = new PbuFile {
      Name = "TRACE",
      Code = gap ? [0xE8, 2, 0, 0xC3, 0xCC, 0x90, 0xC3] : [0xE8, 1, 0, 0xC3, 0x90, 0xC3],
    };
    unit.Exports.Add(new("A", PbuExportKind.Sub, 0, 0));
    unit.Exports.Add(new("B", PbuExportKind.Sub, 0, target));
    unit.Fragments.Add(new("A", 0, 0, 3, 3, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("A", 1, 3, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 0, target, 1, 1, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("B", 1, target + 1, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, target));
    return unit;
  }
}
