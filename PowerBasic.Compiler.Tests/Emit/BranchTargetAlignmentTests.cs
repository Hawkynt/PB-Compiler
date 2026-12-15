using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class BranchTargetAlignmentTests {

  [TestCase(32UL, 16, true)]
  [TestCase(31UL, 16, false)]
  [TestCase(0UL, 16, false)]
  [TestCase(1000UL, 1, false)]
  public void Link_GivenProfiledJumpTarget_ThenOnlyHotSupportedTargetsAreAligned(
      ulong count, int alignment, bool expected) {
    var unit = JumpUnit();
    var linked = Link(unit, count, alignment);
    var target = linked.Fragments.Single(fragment => fragment.BlockId == 1);
    var address = expected ? 16u : 8u;

    Assert.Multiple(() => {
      Assert.That(target.Offset, Is.EqualTo(address));
      Assert.That(target.Length, Is.EqualTo(1));
      Assert.That(linked.Code[(int)address], Is.EqualTo(0xC3));
      Assert.That(linked.ResolvedExports["Destination"], Is.EqualTo(address));
      Assert.That(linked.Code[3] | linked.Code[4] << 8, Is.EqualTo(address));
      Assert.That(linked.Data[0] | linked.Data[1] << 8, Is.EqualTo(address));
      Assert.That(linked.Code[6] | linked.Code[7] << 8, Is.EqualTo(address - 8));
      Assert.That(linked.Code[8..(int)address], Is.EqualTo(Enumerable.Repeat((byte)0x90, (int)address - 8)));
      Assert.That(unit.Code, Is.EqualTo(new byte[] { 0xB8, 6, 0, 0xE9, 0, 0, 0xC3 }));
    });
  }

  [Test]
  public void Link_GivenFallthrough_ThenDoesNotPadEvenWithHotEdge() {
    var unit = JumpUnit();
    unit.Code = [0xB8, 3, 0, 0xC3];
    unit.Exports[0] = unit.Exports[0] with { CodeOffset = 3 };
    unit.Data = [3, 0];
    unit.RelativeFixups.Clear();
    unit.Fragments[0] = unit.Fragments[0] with { Length = 3 };
    unit.Fragments[1] = unit.Fragments[1] with { Offset = 3 };

    var linked = Link(unit, 1000, 16);

    Assert.That(linked.ResolvedExports["Destination"], Is.EqualTo(5));
  }

  [Test]
  public void Link_GivenIndexedDispatch_ThenHotArmStartsOnBoundary() {
    var unit = new PbuFile { Name = "INDEXED", Code = [0xFF, 0xE0, 0xC3, 0xC3, 0xC3] };
    unit.Fragments.Add(new("Work", 0, 0, 2, 2, PbuFragmentControlKind.Preserve, -1, -1, 0, [1, 2, 3]));
    for (var id = 1; id <= 3; ++id)
      unit.Fragments.Add(new("Work", id, (uint)(id + 1), 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));

    var linked = Link(unit, 1000, 16);

    Assert.That(linked.Fragments.Single(fragment => fragment.BlockId == 1).Offset, Is.EqualTo(16));
    Assert.That(linked.Fragments.Single(fragment => fragment.BlockId == 2).Offset, Is.EqualTo(17));
  }

  [Test]
  public void Link_GivenShortBranchAtLimit_ThenOptionalPaddingIsDeclined() {
    var unit = new PbuFile { Name = "LIMIT", Code = new byte[130] };
    unit.Code[0] = 0x74;
    unit.Code[1] = 0x7F;
    unit.Code[2] = 0xE9;
    unit.Code[129] = 0xC3;
    unit.Fragments.Add(new("Work", 0, 0, 5, 2, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("Work", 1, 5, 125, 125, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(0, 2, PbuRelativeFixupKind.Conditional, 4, 129));
    unit.RelativeFixups.Add(new(2, 3, PbuRelativeFixupKind.Jump, 0, 5));

    var linked = Link(unit, 1000, 16);

    Assert.That(linked.Fragments.Single(fragment => fragment.BlockId == 1).Offset, Is.EqualTo(7));
    Assert.That(linked.Code[2..132], Is.EqualTo(unit.Code));
  }

  [TestCase(CpuTier.I8086, CostObjective.Speed, 1)]
  [TestCase(CpuTier.I80386, CostObjective.Speed, 1)]
  [TestCase(CpuTier.I80486, CostObjective.Speed, 16)]
  [TestCase(CpuTier.Pentium, CostObjective.Speed, 16)]
  [TestCase(CpuTier.Pentium, CostObjective.Size, 1)]
  [TestCase(CpuTier.Pentium, CostObjective.Balanced, 1)]
  public void TargetCost_GivenCpuAndObjective_ThenSelectsFetchGranularity(
      CpuTier tier, CostObjective objective, int alignment)
    => Assert.That(new TargetCost(tier, objective).BranchTargetAlignment, Is.EqualTo(alignment));

  [Test]
  public void Link_GivenNoProfile_ThenRetainsOriginalCode() {
    var linker = new Linker();
    linker.AddUnit(JumpUnit());

    var linked = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3, 0x90] });

    Assert.That(linked.ResolvedExports["Destination"], Is.EqualTo(8));
  }

  [Test]
  public void Link_GivenNearImageAtCapacity_ThenDeclinesPadding() {
    var unit = JumpUnit();
    // Two bytes of main, eight bytes of word-aligned unit code, and 65526 bytes of data.
    unit.Data = new byte[65526];
    unit.Data[0] = 6;

    var linked = Link(unit, 1000, 16);

    Assert.That(linked.Code.Length + linked.Data.Length, Is.EqualTo(65536));
    Assert.That(linked.ResolvedExports["Destination"], Is.EqualTo(8));
  }

  private static PbuFile JumpUnit() {
    var unit = new PbuFile { Name = "JUMP", Code = [0xB8, 6, 0, 0xE9, 0, 0, 0xC3], Data = [6, 0] };
    unit.Exports.Add(new("Destination", PbuExportKind.Sub, 0, 6));
    unit.Fixups.Add(new(1, PbuFixupKind.NearCode, 0));
    unit.Fixups.Add(new(0, PbuFixupKind.NearCode, 0, true));
    unit.Fragments.Add(new("Work", 0, 0, 6, 3, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("Work", 1, 6, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(3, 3, PbuRelativeFixupKind.Jump, 0, 6));
    return unit;
  }

  private static LinkedImage Link(PbuFile unit, ulong count, int alignment) {
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), count);
    var linker = new Linker();
    linker.AddUnit(unit);
    linker.UsePostLinkProfile(profile, alignment);
    return linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3, 0x90] });
  }
}
