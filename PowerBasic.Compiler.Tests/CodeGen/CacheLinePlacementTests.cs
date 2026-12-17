using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class CacheLinePlacementTests {
  [TestCase(13, 4, 3)]
  [TestCase(12, 4, 0)]
  [TestCase(16, 4, 0)]
  [TestCase(11, 6, 0)]
  [TestCase(15, 1, 0)]
  [TestCase(15, 17, 0)]
  public void Assemble_GivenEntrySpan_ThenPadsOnlyAffordableStraddles(int offset, int length, int expected) {
    var asm = new Assembler { CacheLineBoundary = 16 };
    asm.Db(new byte[offset]);
    var entry = asm.MarkLabel("entry");
    asm.Db(new byte[length]);
    var end = asm.MarkLabel("end");
    asm.TrackCacheLineEntry(entry, end);

    var image = asm.ToArray();

    Assert.Multiple(() => {
      Assert.That(entry.Position, Is.EqualTo(offset + expected));
      Assert.That(image.Length, Is.EqualTo(offset + length + expected));
      Assert.That(image.Skip(offset).Take(expected), Is.EqualTo(Enumerable.Repeat((byte)0x90, expected)));
      Assert.That(asm.CacheLinePaddingBytes, Is.EqualTo(expected));
    });
  }

  [Test]
  public void Assemble_GivenEntryPaddingBeforeAlignedCode_ThenTheLaterAlignmentStillHolds() {
    var asm = new Assembler { CacheLineBoundary = 16 };
    asm.Db(new byte[13]);
    var entry = asm.MarkLabel("entry");
    asm.Db(new byte[4]);
    asm.TrackCacheLineEntry(entry, asm.MarkLabel("end"));
    asm.Db(new byte[5]);
    asm.AlignCode(16);
    var loop = asm.MarkLabel("loop");
    asm.Db(0xC3);

    var image = asm.ToArray();

    Assert.Multiple(() => {
      Assert.That(entry.Position, Is.EqualTo(16));
      Assert.That(loop.Position, Is.EqualTo(32));
      Assert.That(image.Length, Is.EqualTo(33));
      Assert.That(asm.CacheLinePaddingBytes, Is.EqualTo(3));
    });
  }

  [Test]
  public void Assemble_GivenRelaxedBranch_ThenUsesFinalOffsetAndRemapsAbsoluteReference() {
    var asm = new Assembler { CacheLineBoundary = 16, EnableJumpRelaxation = true };
    var entry = asm.Lbl("entry");
    asm.Jmp(entry);
    asm.Db(new byte[11]);
    asm.MarkLabel(entry);
    asm.Db(0xB8, 0x34, 0x12, 0x90);
    asm.TrackCacheLineEntry(entry, asm.MarkLabel("end"));
    asm.Dw(entry);

    var image = asm.ToArray();

    Assert.Multiple(() => {
      Assert.That(entry.Position, Is.EqualTo(16));
      Assert.That(image[..2], Is.EqualTo(new byte[] { 0xEB, 14 }));
      Assert.That(image[13..16], Is.EqualTo(new byte[] { 0x90, 0x90, 0x90 }));
      Assert.That(image[16..20], Is.EqualTo(new byte[] { 0xB8, 0x34, 0x12, 0x90 }));
      Assert.That(image[20..], Is.EqualTo(new byte[] { 16, 0 }));
      Assert.That(asm.ToArray(), Is.EqualTo(image), "finalization is idempotent");
    });
  }

  [Test]
  public void Assemble_GivenShortBranchAtLimit_ThenRejectsNudge() {
    var other = new Assembler { CacheLineBoundary = 16, EnableJumpRelaxation = true };
    var destination = other.Lbl("destination");
    other.Jmp(destination);
    other.Db(new byte[11]);
    var entry = other.MarkLabel("entry");
    other.Db(0xB8, 0x34, 0x12, 0x90);
    other.TrackCacheLineEntry(entry, other.MarkLabel("end"));
    other.Db(new byte[112]);
    other.MarkLabel(destination);
    other.Db(0xC3);

    var image = other.ToArray();

    Assert.Multiple(() => {
      Assert.That(image[..2], Is.EqualTo(new byte[] { 0xEB, 127 }));
      Assert.That(entry.Position, Is.EqualTo(13));
      Assert.That(other.CacheLinePaddingBytes, Is.Zero);
    });
  }

  [TestCase(0, 0)]
  [TestCase(16, 1)]
  public void Emit_GivenMachineBranchTarget_ThenNudgeItsActualEncodedEntry(int boundary, int expected) {
    var asm = new Assembler { CacheLineBoundary = boundary };
    asm.Db(new byte[12]);
    var function = new X86MachineFunction("work");
    var entry = new MBlock("entry");
    var target = new MBlock("target");
    entry.Successors.Add(target.Label);
    entry.Instructions.Add(new(MOpcode.Jmp, [new MOperand.LabelRef(target.Label)], MInstrEffect.None));
    target.Instructions.Add(new(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(Reg.AX)), new MOperand.Immediate(42)], MInstrEffect.None));
    target.Instructions.Add(new(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.AddRange([entry, target]);

    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 0, allowFrameElision: true);
    var image = asm.ToArray();

    Assert.Multiple(() => {
      Assert.That(asm.CacheLinePaddingBytes, Is.EqualTo(expected));
      Assert.That(image[12..15], Is.EqualTo(new byte[] { 0xE9, (byte)expected, 0 }));
      Assert.That(image[(15 + expected)..], Is.EqualTo(new byte[] { 0xB8, 42, 0, 0xC3 }));
    });
  }

  [Test]
  public void Assemble_GivenRelocationAfterEntry_ThenMovesItsSite() {
    var asm = new Assembler { CacheLineBoundary = 16 };
    asm.Db(new byte[15]);
    var entry = asm.MarkLabel("entry");
    asm.Db(0xB8, 42, 0);
    asm.TrackCacheLineEntry(entry, asm.MarkLabel("end"));
    asm.DwSegment();

    var image = asm.ToRelocatable();

    Assert.Multiple(() => {
      Assert.That(entry.Position, Is.EqualTo(16));
      Assert.That(asm.SegmentRelocations, Is.EqualTo(new[] { 19 }));
      Assert.That(image.Image[15..19], Is.EqualTo(new byte[] { 0x90, 0xB8, 42, 0 }));
    });
  }

  [TestCase(CpuTier.I80386, CostObjective.Speed, 0)]
  [TestCase(CpuTier.I80486, CostObjective.Size, 0)]
  [TestCase(CpuTier.I80486, CostObjective.Speed, 16)]
  [TestCase(CpuTier.Pentium, CostObjective.Speed, 32)]
  public void Target_GivenCpuAndObjective_ThenReportsCacheLineBytes(CpuTier tier, CostObjective objective, int bytes)
    => Assert.That(new TargetCost(tier, objective).CacheLineEntryBytes, Is.EqualTo(bytes));
}
