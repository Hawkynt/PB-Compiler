using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Tests.Asm;

[TestFixture]
public sealed class JumpTableRelaxationTests {

  [TestCase(0, 6, true)]
  [TestCase(255, 6, true)]
  [TestCase(256, 6, false)]
  [TestCase(10, 4, false)]
  public void Assemble_GivenTargetSpanAndEntryCount_WhenSize_ThenOnlySmallerByteOffsetsAreUsed(
      int distance, int count, bool compressed) {
    var asm = new Assembler { EnableJumpTableCompression = true };
    var low = asm.DefineLabel();
    var high = asm.DefineLabel();
    var targets = Enumerable.Range(0, count).Select(i => i % 2 == 0 ? high : low).ToArray();
    asm.EmitDenseJumpTable(targets, null);
    asm.MarkLabel(low);
    asm.Db(new byte[distance]);
    asm.MarkLabel(high);
    asm.Ret();

    var image = asm.ToRelocatable();
    var tableStart = compressed ? 10 : 6;
    Assert.That(low.Position, Is.EqualTo(tableStart + count * (compressed ? 1 : 2)));
    Assert.That(image.Image.Length, Is.EqualTo(low.Position + distance + 1));
    if (compressed) {
      Assert.That(image.Image[..10], Is.EqualTo(new byte[] {
        0x8A, 0x9F, 10, 0, 0x81, 0xC3, (byte)low.Position, 0, 0xFF, 0xE3,
      }));
      Assert.That(image.Image[10..low.Position], Is.EqualTo(
        targets.Select(target => (byte)(target.Position - low.Position))));
      Assert.That(image.Relocations.Select(relocation => relocation.Site), Is.EquivalentTo(new[] { 2, 6 }));
    } else {
      Assert.That(image.Image[..4], Is.EqualTo(new byte[] { 0xD1, 0xE3, 0xFF, 0xA7 }));
      for (var i = 0; i < count; ++i)
        Assert.That(image.Image[6 + 2 * i] | image.Image[7 + 2 * i] << 8, Is.EqualTo(targets[i].Position));
    }
    Assert.That(asm.ToArray(), Is.EqualTo(image.Image), "finalization is idempotent");
  }

  [Test]
  public void Assemble_GivenTwoTables_WhenBothShrink_ThenEarlierOffsetsUseTheFinalLayout() {
    var asm = new Assembler { EnableJumpTableCompression = true };
    var low = asm.DefineLabel();
    var high = asm.DefineLabel();
    var targets = new[] { low, high, low, high, low, high };
    asm.EmitDenseJumpTable(targets, null);
    asm.MarkLabel(low);
    asm.EmitDenseJumpTable(targets, null);
    asm.MarkLabel(high);
    asm.Ret();

    var image = asm.ToArray();
    Assert.That(high.Position - low.Position, Is.EqualTo(16));
    Assert.That(image[10..16], Is.EqualTo(new byte[] { 0, 16, 0, 16, 0, 16 }));
    Assert.That(image[26..32], Is.EqualTo(new byte[] { 0, 16, 0, 16, 0, 16 }));
  }

  [Test]
  public void Assemble_GivenMovableLinkImage_WhenSize_ThenWordRelocationsRemain() {
    var asm = new Assembler { EnableJumpTableCompression = true };
    var target = asm.DefineLabel();
    asm.EmitDenseJumpTable(Enumerable.Repeat(target, 6).ToArray(), null);
    asm.MarkLabel(target);
    asm.Ret();
    var image = asm.ToPostLinkRelocatable();
    Assert.That(image.Image[..4], Is.EqualTo(new byte[] { 0xD1, 0xE3, 0xFF, 0xA7 }));
    Assert.That(image.Relocations, Has.Count.EqualTo(7));
  }
}
