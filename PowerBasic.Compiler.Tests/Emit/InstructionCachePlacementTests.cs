using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class InstructionCachePlacementTests {

  [Test]
  public void Link_GivenExhaustedPentiumSet_ThenMovesThirdEntryAndRemapsReferences() {
    var unit = MakeUnit();
    var image = Link(unit, CpuTier.Pentium, CostObjective.Speed);

    Assert.Multiple(() => {
      Assert.That(image.ResolvedExports["P0"], Is.Zero);
      Assert.That(image.ResolvedExports["P1"], Is.EqualTo(4096));
      Assert.That(image.ResolvedExports["P2"], Is.EqualTo(8224));
      Assert.That(image.Code[1] | image.Code[2] << 8, Is.EqualTo(8221));
      Assert.That(image.Data[0] | image.Data[1] << 8, Is.EqualTo(8224));
      Assert.That(image.Code[8192..8224], Is.All.EqualTo(0x90));
      Assert.That(image.Code[8224], Is.EqualTo(0xC3));
      Assert.That(image.Fragments.Select(fragment => fragment.Offset), Is.EqualTo(new uint[] { 0, 4096, 8224 }));
      Assert.That(unit.Code.Length, Is.EqualTo(8193));
    });
  }

  [TestCase(CpuTier.I8086, CostObjective.Speed, 3)]
  [TestCase(CpuTier.I80286, CostObjective.Speed, 3)]
  [TestCase(CpuTier.I80386, CostObjective.Speed, 3)]
  [TestCase(CpuTier.Pentium, CostObjective.Size, 3)]
  [TestCase(CpuTier.Pentium, CostObjective.Balanced, 3)]
  [TestCase(CpuTier.Pentium, CostObjective.Speed, 2)]
  [TestCase(CpuTier.Pentium, CostObjective.Speed, 0)]
  [TestCase(CpuTier.I80486, CostObjective.Speed, 3)]
  [TestCase(CpuTier.P6, CostObjective.Speed, 3)]
  public void Link_GivenNoProvenPressureOrNoSpeedTarget_ThenPreservesImage(
      CpuTier tier, CostObjective objective, int hotCount) {
    var unit = MakeUnit();
    var baseline = new Linker().Link(unit);
    var actual = Link(unit, tier, objective, hotCount);
    Assert.Multiple(() => {
      Assert.That(actual.Code, Is.EqualTo(baseline.Code));
      Assert.That(actual.Data, Is.EqualTo(baseline.Data));
      Assert.That(actual.ResolvedExports["P2"], Is.EqualTo(8192));
    });
  }

  [Test]
  public void Link_GivenInsufficientImageSpace_ThenDoesNotPad() {
    var unit = MakeUnit();
    unit.Data = new byte[65536 - 8194];
    var baseline = new Linker().Link(unit);
    var actual = Link(unit, CpuTier.Pentium, CostObjective.Speed);
    Assert.That(actual.Code, Is.EqualTo(baseline.Code));
  }

  [Test]
  public void Link_GivenRetainedShortBranchWouldOverflow_ThenDoesNotPad() {
    var unit = MakeUnit();
    unit.Code[8066] = 0xEB;
    unit.Code[8067] = 124;
    unit.RelativeFixups.Add(new(8066, 2, PbuRelativeFixupKind.Jump, 0, 8192));
    var baseline = new Linker().Link(unit);
    var actual = Link(unit, CpuTier.Pentium, CostObjective.Speed);
    Assert.That(actual.Code, Is.EqualTo(baseline.Code));
  }

  [Test]
  public void Link_GivenNoProfile_ThenDoesNotPad() {
    var unit = MakeUnit();
    var linker = new Linker();
    linker.UseInstructionCachePlacement(new(CpuTier.Pentium, CostObjective.Speed));
    Assert.That(linker.Link(unit).Code, Is.EqualTo(new Linker().Link(unit).Code));
  }

  [TestCase(0, 4100, 8196, 8228)]
  [TestCase(0, 4, 4096, 4096)]
  [TestCase(0, 4096, 8212, 8212)]
  public void Link_GivenDifferentLinePositions_ThenCountsDistinctLinesAcrossLoadPhases(
      int first, int second, int third, int expected) {
    var unit = MakeEntries([first, second, third]);
    var actual = Link(unit, CpuTier.Pentium, CostObjective.Speed);
    Assert.That(actual.ResolvedExports["P2"], Is.EqualTo(expected));
  }

  [Test]
  public void Link_GivenOccupiedDestinationSet_ThenDoesNotPad() {
    var unit = MakeEntries([0, 36, 4096, 4132, 8192]);
    var actual = Link(unit, CpuTier.Pentium, CostObjective.Speed, 5);
    Assert.That(actual.ResolvedExports["P4"], Is.EqualTo(8192));
  }

  [TestCase(CpuTier.I80486, 16)]
  [TestCase(CpuTier.P6, 32)]
  public void Link_GivenFiveCongruentEntriesOnFourWayCache_ThenMovesFifth(CpuTier tier, int lineSize) {
    var unit = MakeEntries([0, 2048, 4096, 6144, 8192]);
    var actual = Link(unit, tier, CostObjective.Speed, 5);
    Assert.That(actual.ResolvedExports["P4"], Is.EqualTo(8192 + lineSize));
  }

  [Test]
  public void Link_GivenConflictAcrossUnits_ThenMovesThirdEntry() {
    var main = MakeEntries([0, 4096]);
    main.Code = [..main.Code, ..new byte[4095]];
    var third = new PbuFile { Name = "THIRD", Code = [0xC3] };
    third.Exports.Add(new("P2", PbuExportKind.Sub, 0, 0));
    third.Fragments.Add(new("P2", 0, 0, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    var profile = new PostLinkProfile();
    for (var index = 0; index < 3; ++index)
      profile.AddBlockCount(new($"P{index}", 0), 100);
    var linker = new Linker();
    linker.AddUnit(third);
    linker.UsePostLinkProfile(profile);
    linker.UseInstructionCachePlacement(new(CpuTier.Pentium, CostObjective.Speed));
    var actual = linker.Link(main);
    Assert.That(actual.ResolvedExports["P2"], Is.EqualTo(8224));
  }

  private static PbuFile MakeEntries(int[] offsets) {
    var unit = new PbuFile { Name = "MAIN", Code = new byte[offsets[^1] + 1] };
    Array.Fill(unit.Code, (byte)0x90);
    for (var index = 0; index < offsets.Length; ++index) {
      var offset = (uint)offsets[index];
      var name = $"P{index}";
      unit.Code[offset] = 0xC3;
      unit.Exports.Add(new(name, PbuExportKind.Sub, 0, offset));
      unit.Fragments.Add(new(name, 0, offset, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    }
    return unit;
  }

  private static LinkedImage Link(PbuFile unit, CpuTier tier, CostObjective objective, int hotCount = 3) {
    var profile = new PostLinkProfile();
    for (var index = 0; index < hotCount; ++index)
      profile.AddBlockCount(new($"P{index}", 0), 100);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);
    linker.UseInstructionCachePlacement(new(tier, objective));
    return linker.Link(unit);
  }

  private static PbuFile MakeUnit() {
    var unit = new PbuFile { Name = "MAIN", Code = new byte[8193], Data = [0, 32] };
    Array.Fill(unit.Code, (byte)0x90);
    unit.Code[0] = 0xE8;
    unit.Code[1] = 0xFD;
    unit.Code[2] = 0x1F;
    unit.Code[3] = 0xC3;
    unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, 8192));
    unit.Fixups.Add(new(0, PbuFixupKind.NearCode, 0, true));
    for (var index = 0; index < 3; ++index) {
      var offset = (uint)(index * 4096);
      var length = index == 0 ? 4u : 1u;
      var name = $"P{index}";
      unit.Code[offset + length - 1] = 0xC3;
      unit.Exports.Add(new(name, PbuExportKind.Sub, 0, offset));
      unit.Fragments.Add(new(name, 0, offset, length, length, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    }
    return unit;
  }
}
