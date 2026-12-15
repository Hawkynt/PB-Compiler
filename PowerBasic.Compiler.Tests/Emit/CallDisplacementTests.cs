using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class CallDisplacementTests {

  [TestCase(0, false)]
  [TestCase(0, true)]
  [TestCase(32768, false)]
  [TestCase(32768, true)]
  public void Assemble_GivenDirectCall_WhenRelaxedOrNot_ThenNearEncodingRemains(int gap, bool relax) {
    var asm = new Assembler { EnableJumpRelaxation = relax };
    var target = asm.DefineLabel();
    asm.Call(target);
    for (var i = 0; i < gap; ++i)
      asm.Nop();
    asm.MarkLabel(target);
    asm.Ret();

    var code = asm.ToArray();
    Assert.That(code[..3], Is.EqualTo(new byte[] { 0xE8, (byte)gap, (byte)(gap >> 8) }));
    Assert.That(code.Length, Is.EqualTo(gap + 4));
  }

  [TestCase(4, false)]
  [TestCase(32768, false)]
  [TestCase(32770, false)]
  [TestCase(65534, false)]
  [TestCase(4, true)]
  [TestCase(32768, true)]
  [TestCase(65532, true)]
  public void Link_GivenSameSegmentTarget_WhenPlaced_ThenCallReachesTarget(int distance, bool backward) {
    var first = new PbuFile { Name = "FIRST", Code = new byte[distance] };
    var second = new PbuFile { Name = "SECOND", Code = new byte[backward ? 4 : 2] };
    var caller = backward ? second : first;
    var callee = backward ? first : second;
    caller.Code[0] = 0xE8;
    caller.Code[3] = 0xC3;
    caller.Imports.Add(new("Target", 0));
    caller.Fixups.Add(new(1, PbuFixupKind.ImportCall, 0));
    callee.Code[0] = 0xC3;
    callee.Exports.Add(new("Target", PbuExportKind.Sub, 0, 0));

    var linker = new Linker();
    linker.AddUnit(second);
    var image = linker.Link(first);
    var site = backward ? distance : 0;
    var target = backward ? 0 : distance;
    var displacement = unchecked((ushort)(target - (site + 3)));

    Assert.Multiple(() => {
      Assert.That(image.Code[site..(site + 4)], Is.EqualTo(
        new byte[] { 0xE8, (byte)displacement, (byte)(displacement >> 8), 0xC3 }));
      Assert.That(image.Code.Length, Is.EqualTo(first.Code.Length + second.Code.Length));
      Assert.That(image.ResolvedExports["Target"], Is.EqualTo(target));
      Assert.That(image.SegmentRelocationSites, Is.Empty);
    });
  }

  [TestCase(65536, 0)]
  [TestCase(65534, 2)]
  public void Link_GivenFullSegment_WhenLinked_ThenBoundaryIsAccepted(int code, int data) {
    var main = new PbuFile { Name = "MAIN", Code = new byte[code], Data = new byte[data] };
    var image = new Linker().Link(main);
    Assert.That(image.Code.Length + image.Data.Length, Is.EqualTo(65536));
  }

  [TestCase(65537, 0)]
  [TestCase(65535, 1)]
  [TestCase(65534, 3)]
  public void Link_GivenOversizedSegment_WhenLinked_ThenDiagnostic(int code, int data) {
    var main = new PbuFile { Name = "MAIN", Code = new byte[code], Data = new byte[data] };
    var error = Assert.Throws<LinkException>(() => new Linker().Link(main));
    Assert.That(error!.Message, Does.Contain("64 KiB"));
  }
}
