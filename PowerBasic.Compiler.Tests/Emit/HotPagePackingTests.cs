using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class HotPagePackingTests {

  [Test]
  public void Link_GivenHotBlocksSeparatedByColdPage_ThenPacksAndRebuildsControlFlow() {
    var baseline = Link(null);
    var packed = Link(new PostLinkPageModel(4096, 0));
    var fragments = packed.Fragments.ToDictionary(fragment => fragment.BlockId);

    Assert.Multiple(() => {
      Assert.That(HotPages(baseline, 4096, 0), Is.EqualTo(2));
      Assert.That(HotPages(packed, 4096, 0), Is.EqualTo(1));
      Assert.That(packed.Fragments.Select(fragment => fragment.BlockId), Is.EqualTo(new[] { 0, 2, 1 }));
      Assert.That(packed.ResolvedExports["Work"], Is.EqualTo(baseline.ResolvedExports["Work"]));
      Assert.That(packed.ResolvedExports["Hot"], Is.EqualTo(fragments[2].Offset));
      Assert.That(packed.Code[2..6], Is.EqualTo(new byte[] { 0x90, 0x75, 0x01, 0xC3 }));
      Assert.That(packed.Code[(int)fragments[1].Offset..(int)(fragments[1].Offset + fragments[1].Length)],
        Is.EqualTo(baseline.Code[7..4103]));
    });
  }

  [Test]
  public void Link_GivenOnePageOrEmptyProfile_ThenRetainsOriginalLayout() {
    var baseline = Link(null);
    Assert.Multiple(() => {
      Assert.That(Link(new PostLinkPageModel(8192, 0)).Code, Is.EqualTo(baseline.Code));
      Assert.That(Link(new PostLinkPageModel(4096, 0), false).Code, Is.EqualTo(baseline.Code));
      Assert.That(baseline.Fragments.Select(fragment => fragment.BlockId), Is.EqualTo(new[] { 0, 1, 2 }));
    });
  }

  [Test]
  public void Link_GivenUnalignedImage_ThenCountsEveryPageTouched() {
    var model = new PostLinkPageModel(4096, 4092);
    Assert.Multiple(() => {
      Assert.That(HotPages(Link(null), 4096, 4092), Is.EqualTo(3));
      Assert.That(HotPages(Link(model), 4096, 4092), Is.EqualTo(2));
    });
  }

  [TestCase(0u, 0u)]
  [TestCase(4095u, 0u)]
  [TestCase(4096u, 4096u)]
  public void Model_GivenInvalidPageGeometry_ThenRejectsIt(uint size, uint offset)
    => Assert.Throws<ArgumentOutOfRangeException>(() => new PostLinkPageModel(size, offset));

  private static int HotPages(LinkedImage image, uint pageSize, uint offset) {
    var pages = new HashSet<uint>();
    foreach (var fragment in image.Fragments.Where(fragment => fragment.BlockId != 1))
      for (var page = (offset + fragment.Offset) / pageSize;
           page <= (offset + fragment.Offset + fragment.Length - 1) / pageSize; ++page)
        pages.Add(page);
    return pages.Count;
  }

  private static LinkedImage Link(PostLinkPageModel? model, bool sampled = true) {
    var unit = new PbuFile { Name = "PACK", CpuFlags = PbuCpuFlags.Needs386, Code = new byte[4102] };
    new byte[] { 0x90, 0x0F, 0x84, 0x00, 0x10 }.CopyTo(unit.Code, 0);
    Array.Fill(unit.Code, (byte)0x90, 5, 4095);
    unit.Code[4100] = 0xC3;
    unit.Code[4101] = 0xC3;
    unit.Exports.Add(new("Work", PbuExportKind.Sub, 0, 0));
    unit.Exports.Add(new("Hot", PbuExportKind.Sub, 0, 4101));
    unit.Fragments.Add(new("Work", 0, 0, 5, 1, PbuFragmentControlKind.Conditional,
      2, 1, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 5, 4096, 4096, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 2, 4101, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 4, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 4101));

    var profile = new PostLinkProfile();
    if (sampled) {
      profile.AddBlockCount(new("Work", 0), ulong.MaxValue);
      profile.AddBlockCount(new("Work", 2), ulong.MaxValue);
      // Above O0366's 1% split threshold, so the baseline keeps its layout and only O0374 moves blocks.
      profile.AddBlockCount(new("Work", 1), ulong.MaxValue / 50);
    }
    var linker = new Linker { PostLinkPageModel = model };
    linker.AddUnit(unit);
    linker.UsePostLinkProfile(profile);
    return linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });
  }
}
