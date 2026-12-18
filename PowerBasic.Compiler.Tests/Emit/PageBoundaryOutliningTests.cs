using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class PageBoundaryOutliningTests {

  [TestCase(4088, true, "H")]
  [TestCase(4087, false, "C")] // odd preceding unit still word-aligns Work to 4088
  public void Link_GivenColdBytesCrossPage_ThenHotCodeFitsAndBothPathsExecute(
      int mainSize, bool hotPath, string expected) {
    var baseline = Link(mainSize, hotPath, null);
    var optimized = Link(mainSize, hotPath, Profile());
    var fragments = optimized.Fragments.OrderBy(fragment => fragment.Offset).ToArray();

    Assert.Multiple(() => {
      Assert.That(Order(baseline), Is.EqualTo(new[] { 0, 1, 2 }));
      Assert.That(Order(optimized), Is.EqualTo(new[] { 0, 2, 1 }));
      Assert.That(fragments[0].Offset, Is.EqualTo(4088));
      Assert.That((fragments[1].Offset + fragments[1].Length - 1) / 4096, Is.EqualTo(0));
      Assert.That(optimized.ResolvedExports["Work"], Is.EqualTo(baseline.ResolvedExports["Work"]));
      Assert.That(optimized.Code.Length, Is.EqualTo(baseline.Code.Length));
    });

    var before = Execute(baseline);
    var after = Execute(optimized);
    Assert.Multiple(() => {
      Assert.That(before.ExitCode, Is.Zero);
      Assert.That(after.ExitCode, Is.Zero);
      Assert.That(before.Output, Is.EqualTo(expected));
      Assert.That(after.Output, Is.EqualTo(before.Output));
    });
  }

  [TestCase(4074, 4096, 1, true)] // last byte is exactly 4095
  [TestCase(4090, 4096, 1, true)] // hot body cannot fit
  [TestCase(4088, 4096, 100, true)] // intervening block is hot
  [TestCase(4088, 4096, 1, false)] // incomplete profile
  [TestCase(4088, 65536, 1, true)] // real-mode segment does not cross
  public void Link_GivenNoBoundaryBenefit_ThenKeepsOrdinaryLayout(
      int mainSize, int pageSize, int coldCount, bool isComplete) {
    // O0366/O0363 also consume these counts; compare with the profiled layout that cannot
    // gain a boundary (real-mode segment), isolating O0400's own decision.
    var baseline = Link(mainSize, true, Profile(65536, (ulong)coldCount, isComplete));
    var profile = Profile((uint)pageSize, (ulong)coldCount, isComplete);
    var linked = Link(mainSize, true, profile);
    Assert.Multiple(() => {
      Assert.That(Order(linked), Is.EqualTo(Order(baseline)));
      Assert.That(linked.Code, Is.EqualTo(baseline.Code));
    });
  }

  [Test]
  public void Link_GivenWeightedFallthroughWouldBeLost_ThenKeepsOrdinaryLayout() {
    var profile = Profile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), 1);
    var ordinary = Profile(65536);
    ordinary.AddEdgeCount(new("Work", 0), new("Work", 1), 1);

    var baseline = Link(4088, false, ordinary);
    var linked = Link(4088, false, profile);

    Assert.That(linked.Code, Is.EqualTo(baseline.Code));
  }

  [Test]
  public void Link_GivenLongerBranchPreventsHotFit_ThenKeepsOrdinaryLayout() {
    // At 3962 there are 134 bytes left. The hot body plus original branch is 133
    // bytes, but moving the cold block requires a five-byte long conditional.
    var baseline = Link(3962, true, Profile(65536), hotLength: 130);
    var linked = Link(3962, true, Profile(), hotLength: 130);

    Assert.That(linked.Code, Is.EqualTo(baseline.Code));
  }

  [TestCase(0, true)]
  [TestCase(61428, false)] // baseline code + data is exactly 65536 bytes
  public void Link_GivenLongerBranch_ThenAcceptsOnlyWithImageHeadroom(int dataLength, bool shouldOutline) {
    var baseline = Link(3960, true, null, hotLength: 130, dataLength: dataLength);
    var linked = Link(3960, true, Profile(), hotLength: 130, dataLength: dataLength);

    Assert.Multiple(() => {
      Assert.That(Order(linked), Is.EqualTo(shouldOutline ? new[] { 0, 2, 1 } : new[] { 0, 1, 2 }));
      Assert.That(linked.Code.Length + linked.Data.Length, Is.LessThanOrEqualTo(65536));
      if (!shouldOutline)
        Assert.That(linked.Code, Is.EqualTo(baseline.Code));
    });
  }

  [Test]
  public void Profile_GivenZeroBoundarySize_ThenRejectsIt() {
    Assert.Throws<ArgumentOutOfRangeException>(() => _ = new PostLinkProfile { CodePageSize = 0 });
  }

  private static PostLinkProfile Profile(uint pageSize = 4096, ulong coldCount = 1, bool isComplete = true) {
    var profile = new PostLinkProfile { CodePageSize = pageSize };
    profile.AddBlockCount(new("Work", 0), 100);
    if (isComplete)
      profile.AddBlockCount(new("Work", 1), coldCount);
    profile.AddBlockCount(new("Work", 2), 99);
    return profile;
  }

  private static int[] Order(LinkedImage image)
    => image.Fragments.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId).ToArray();

  private static LinkedImage Link(int mainSize, bool hotPath, PostLinkProfile? profile, int hotLength = 4, int dataLength = 0) {
    var main = new PbuFile { Name = "MAIN", Code = new byte[mainSize], Data = new byte[dataLength] };
    byte[] caller = [
      0xB8, (byte)(hotPath ? 0 : 1), 0x00, 0x09, 0xC0, // MOV AX, value; OR AX, AX
      0xE8, 0, 0, // CALL Work
      0x88, 0xC2, 0xB4, 0x02, 0xCD, 0x21, // print returned AL
      0xB8, 0x00, 0x4C, 0xCD, 0x21, // exit
    ];
    caller.CopyTo(main.Code, 0);
    main.Imports.Add(new("Work", 0));
    main.Fixups.Add(new(6, PbuFixupKind.ImportCall, 0));

    var unit = new PbuFile { Name = "WORK", Code = new byte[18 + hotLength] };
    Array.Fill(unit.Code, (byte)0x90);
    unit.Code[1] = 0x74; // JE hot
    unit.Code[2] = 15;
    unit.Code[3] = 0xB0; unit.Code[4] = (byte)'C'; unit.Code[17] = 0xC3;
    unit.Code[18] = 0xB0; unit.Code[19] = (byte)'H'; unit.Code[^1] = 0xC3;
    unit.Exports.Add(new("Work", PbuExportKind.Function, 0, 0));
    unit.Fragments.Add(new("Work", 0, 0, 3, 1, PbuFragmentControlKind.Conditional,
      2, 1, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 3, 15, 15, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 2, 18, (uint)hotLength, (uint)hotLength, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 18));

    var linker = new Linker();
    linker.AddUnit(unit);
    if (profile is not null)
      linker.UsePostLinkProfile(profile);
    return linker.Link(main);
  }

  private static Cpu8086 Execute(LinkedImage image) {
    var writer = new MzExeWriter([.. image.Code, .. image.Data]);
    writer.SetStackAfterImage(1024);
    writer.AddRelocations(image.SegmentRelocationSites);
    return Cpu8086.Run(writer.ToArray());
  }
}
