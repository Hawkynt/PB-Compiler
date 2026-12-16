using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class ImportCallLayoutTests {

  [Test]
  public void Link_GivenCompetingImportCalls_WhenProfiled_ThenHotEntryMovesNearer() {
    var main = new PbuFile { Name = "MAIN", Code = [0xE8, 0, 0, 0xE8, 0, 0, 0xC3] };
    main.Imports.Add(new("Cold", 0));
    main.Imports.Add(new("Hot", 0));
    main.Fixups.Add(new(1, PbuFixupKind.ImportCall, 0));
    main.Fixups.Add(new(4, PbuFixupKind.ImportCall, 1));
    main.Fragments.Add(new("Main", 0, 0, 3, 3, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    main.Fragments.Add(new("Main", 1, 3, 4, 4, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    var cold = Provider("Cold", 32);
    var hot = Provider("Hot", 32);
    var linker = new Linker();
    linker.AddUnit(cold);
    linker.AddUnit(hot);
    var baseline = linker.Link(main);
    linker.UsePostLinkProfile(new());
    Assert.That(linker.Link(main).Code, Is.EqualTo(baseline.Code), "equal static cost retains order");
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Main", 0), 1);
    profile.AddBlockCount(new("Main", 1), 100);
    linker.UsePostLinkProfile(profile);

    var image = linker.Link(main);

    Assert.Multiple(() => {
      Assert.That(baseline.ResolvedExports["Hot"], Is.EqualTo(40));
      Assert.That(image.ResolvedExports["Hot"], Is.EqualTo(8));
      Assert.That(image.ResolvedExports["Cold"], Is.EqualTo(40));
      Assert.That(CallTarget(image, 1), Is.EqualTo(image.ResolvedExports["Cold"]));
      Assert.That(CallTarget(image, 4), Is.EqualTo(image.ResolvedExports["Hot"]));
      Assert.That(image.Code.Length, Is.EqualTo(baseline.Code.Length));
      Assert.That(linker.Link(main).Code, Is.EqualTo(image.Code));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Link_GivenMovedProvider_WhenLinked_ThenEveryRelocationUsesFinalBase(bool foreign) {
    var main = new PbuFile { Name = "MAIN", Code = [0xE8, 0, 0, 0xB8, 1, 0, 0xC3], Data = [0x33] };
    main.Exports.Add(new("Entry", PbuExportKind.Sub, 0, 0));
    main.Imports.Add(new("Hot", 0));
    main.Fixups.Add(new(1, PbuFixupKind.ImportCall, 0));
    main.Fixups.Add(new(4, PbuFixupKind.ImportOffset, 0));
    var cold = Provider("Cold", 16);
    cold.Data = [0x11];
    var hot = Provider("Hot", 7);
    hot.Foreign = foreign;
    hot.Code = [0xB8, 0, 0, 0xA1, 0, 0, 0xC3];
    hot.Data = [2, 0, 0, 0];
    hot.Imports.Add(new("Entry", 0));
    hot.Fixups.Add(new(1, PbuFixupKind.NearCode, 0));
    hot.Fixups.Add(new(4, PbuFixupKind.DataOffset, 0));
    hot.Fixups.Add(new(0, PbuFixupKind.ImportOffset, 0, InData: true));
    hot.Fixups.Add(new(2, PbuFixupKind.Segment, 0, InData: true));
    hot.BssSize = 3;
    var linker = new Linker();
    linker.AddUnit(cold);
    linker.AddUnit(hot);
    var baseline = linker.Link(main);
    linker.UsePostLinkProfile(new());

    var image = linker.Link(main);

    Assert.Multiple(() => {
      Assert.That(image.ResolvedExports["Hot"], Is.EqualTo(8));
      Assert.That(CallTarget(image, 1), Is.EqualTo(8));
      Assert.That(ReadWord(image.Code, 4), Is.EqualTo(9));
      Assert.That(ReadWord(image.Code, 9), Is.EqualTo(8));
      Assert.That(ReadWord(image.Code, 12), Is.EqualTo(image.Code.Length + 4));
      Assert.That(image.SegmentRelocationSites, Is.EqualTo(new[] { image.Code.Length + 6 }));
      Assert.That(image.Code.Length, Is.EqualTo(baseline.Code.Length));
      Assert.That(image.Data, Is.EqualTo(baseline.Data));
      Assert.That(image.BssSize, Is.EqualTo(3));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Link_GivenNoPositiveCallWeight_ThenOriginalOrderIsRetained(bool useProfile) {
    var main = new PbuFile { Name = "MAIN", Code = [0xE8, 0, 0, 0xC3] };
    main.Imports.Add(new("Hot", 0));
    main.Fixups.Add(new(1, PbuFixupKind.ImportCall, 0));
    main.Fragments.Add(new("Main", 0, 0, 4, 4, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    var linker = new Linker();
    linker.AddUnit(Provider("Cold", 16));
    linker.AddUnit(Provider("Hot", 2));
    var baseline = linker.Link(main);
    if (useProfile) {
      var profile = new PostLinkProfile();
      profile.AddBlockCount(new("Main", 0), 0);
      linker.UsePostLinkProfile(profile);
    }

    var image = linker.Link(main);

    Assert.That(image.Code, Is.EqualTo(baseline.Code));
    Assert.That(image.ResolvedExports["Hot"], Is.EqualTo(20));
  }

  [Test]
  public void Link_GivenOnlyAddressTakenImport_ThenItDoesNotDrivePlacement() {
    var main = new PbuFile { Name = "MAIN", Code = [0xB8, 0, 0, 0xC3] };
    main.Imports.Add(new("Hot", 0));
    main.Fixups.Add(new(1, PbuFixupKind.ImportOffset, 0));
    var linker = new Linker();
    linker.AddUnit(Provider("Cold", 16));
    linker.AddUnit(Provider("Hot", 2));
    linker.UsePostLinkProfile(new());

    var image = linker.Link(main);

    Assert.That(image.ResolvedExports["Hot"], Is.EqualTo(20));
    Assert.That(ReadWord(image.Code, 1), Is.EqualTo(20));
  }

  [Test]
  public void Link_GivenTransitiveLibraryCalls_WhenProfiled_ThenExtractionAndBackwardCallsStillWork() {
    var main = new PbuFile { Name = "MAIN", Code = [0xE8, 0, 0, 0xC3, 0xC3] };
    main.Exports.Add(new("Leaf", PbuExportKind.Sub, 0, 4));
    main.Imports.Add(new("Work", 0));
    main.Fixups.Add(new(1, PbuFixupKind.ImportCall, 0));
    main.Fragments.Add(new("Main", 0, 0, 4, 4, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    var work = Provider("Work", 4);
    work.Code = [0xE8, 0, 0, 0xC3];
    work.Imports.Add(new("Helper", 0));
    work.Fixups.Add(new(1, PbuFixupKind.ImportCall, 0));
    var helper = Provider("Helper", 4);
    helper.Code = [0xE8, 0, 0, 0xC3];
    helper.Imports.Add(new("Leaf", 0));
    helper.Fixups.Add(new(1, PbuFixupKind.ImportCall, 0));
    var library = new PblFile();
    library.Units.Add(work);
    library.Units.Add(helper);
    library.Units.Add(Provider("Unused", 2));
    var linker = new Linker();
    linker.AddUnit(Provider("Cold", 16));
    linker.AddLibrary(library);
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Main", 0), ulong.MaxValue);
    linker.UsePostLinkProfile(profile);

    var image = linker.Link(main);

    Assert.Multiple(() => {
      Assert.That(image.ResolvedExports["Work"], Is.EqualTo(6));
      Assert.That(image.ResolvedExports["Helper"], Is.EqualTo(10));
      Assert.That(CallTarget(image, 1), Is.EqualTo(6));
      Assert.That(CallTarget(image, 7), Is.EqualTo(10));
      Assert.That(CallTarget(image, 11), Is.EqualTo(4));
      Assert.That(image.ResolvedExports.ContainsKey("Unused"), Is.False);
      Assert.That(image.Code.Length, Is.EqualTo(30));
    });
  }

  private static PbuFile Provider(string name, int length) {
    var unit = new PbuFile { Name = name, Code = new byte[length] };
    Array.Fill(unit.Code, (byte)0x90);
    unit.Code[0] = 0xC3;
    unit.Exports.Add(new(name, PbuExportKind.Sub, 0, 0));
    return unit;
  }

  private static ushort ReadWord(byte[] code, int site) => (ushort)(code[site] | code[site + 1] << 8);

  private static uint CallTarget(LinkedImage image, int site) => (ushort)(site + 2 + ReadWord(image.Code, site));
}
