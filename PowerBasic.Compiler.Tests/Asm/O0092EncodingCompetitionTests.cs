using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.Asm;

[TestFixture]
public sealed class O0092EncodingCompetitionTests {
  [TestCase(0xFF80, 0x80)]
  [TestCase(0xFFFF, 0xFF)]
  public void Immediate_GivenUnsignedWordSpelling_WhenOptimized_ThenUsesSignExtendedByte(int value, int encoded) {
    var asm = new Assembler { EncodingCost = TargetCost.For(86, true, false) };
    asm.Add(Reg.BX, (Imm)value);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x83, 0xC3, (byte)encoded }));
  }

  [TestCase(0x0080, 0x80, 0x00)]
  [TestCase(0xFF7F, 0x7F, 0xFF)]
  public void Immediate_GivenNonSignExtendedWord_WhenOptimized_ThenRetainsFullWidth(int value, int low, int high) {
    var asm = new Assembler { EncodingCost = TargetCost.For(86, true, false) };
    asm.Add(Reg.BX, (Imm)value);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x81, 0xC3, (byte)low, (byte)high }));
  }

  [Test]
  public void Immediate_GivenNoCostModel_ThenFaithfulEncodingRemains() {
    var asm = new Assembler();
    asm.Add(Reg.BX, (Imm)0xFFFF);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x81, 0xC3, 0xFF, 0xFF }));
  }

  [Test]
  public void Immediate_GivenSymbolicAccumulatorOperand_ThenPreservesFixup() {
    var asm = new Assembler { EncodingCost = TargetCost.For(586, true, false) };
    var label = asm.DefineLabel();
    asm.Add(Reg.AX, Imm.OffsetOf(label));
    asm.MarkLabel(label);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x05, 0x03, 0x00 }));
  }

  [Test]
  public void Immediate_GivenUnsignedWordMemoryOperand_WhenOptimized_ThenUsesSignExtendedByte() {
    var asm = new Assembler { EncodingCost = TargetCost.For(86, true, false) };
    asm.Add(Mem.Word(Reg.BX), (Imm)0xFFFF);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x83, 0x07, 0xFF }));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void DirectLoad_GivenAccumulatorAndLabel_WhenOptimized_ThenShrinksWithoutLosingFixup(bool optimize) {
    var asm = new Assembler { EncodingCost = optimize ? TargetCost.For(86, true, false) : null };
    var data = asm.DefineLabel();
    asm.Mov(Reg.AX, Mem.Word(data));
    asm.MarkLabel(data);
    asm.Dw(0x1234);
    var expected = optimize
      ? new byte[] { 0xA1, 0x03, 0x00, 0x34, 0x12 }
      : new byte[] { 0x8B, 0x06, 0x04, 0x00, 0x34, 0x12 };
    Assert.That(asm.ToArray(), Is.EqualTo(expected));
  }

  [Test]
  public void DirectLoad_GivenNonAccumulator_WhenOptimized_ThenRetainsModRm() {
    var asm = new Assembler { EncodingCost = TargetCost.For(86, true, false) };
    var data = asm.DefineLabel();
    asm.Mov(Reg.BX, Mem.Word(data));
    asm.MarkLabel(data);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x8B, 0x1E, 0x04, 0x00 }));
  }

  [Test]
  public void Cost_GivenCompetingDecoderShapes_ThenPentiumAndP6CanChooseDifferently() {
    var simple = new EncodingFormCost(8, 4, 4);
    var mixed = new EncodingFormCost(9, 2, 4, ComplexInstructions: 1);
    Assert.Multiple(() => {
      Assert.That(new TargetCost(CpuTier.Pentium, CostObjective.Speed).PreferEncoding(simple, mixed), Is.True);
      Assert.That(new TargetCost(CpuTier.P6, CostObjective.Speed).PreferEncoding(simple, mixed), Is.False);
      Assert.That(new TargetCost(CpuTier.P6, CostObjective.Size).PreferEncoding(simple, mixed), Is.True);
    });
  }

  [Test]
  public void Cost_GivenTooManyBytesForTheP6FetchWindow_ThenDecodePressureIncludesFetch() {
    var longer = new EncodingFormCost(17, 2, 2);
    var shorter = new EncodingFormCost(15, 3, 3);
    Assert.That(new TargetCost(CpuTier.P6, CostObjective.Speed).PreferEncoding(longer, shorter), Is.False);
  }

  [TestCase(86, true, false)]
  [TestCase(386, true, false)]
  [TestCase(586, false, true)]
  public void CountedLoop_GivenByteBoundOrSizeTarget_ThenRetainsLoop(int cpu, bool speed, bool size) {
    var asm = new Assembler { EncodingCost = TargetCost.For(cpu, speed, size) };
    var head = asm.DefineLabel();
    asm.MarkLabel(head);
    asm.LoopWithDeadFlags(head);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0xE2, 0xFE }));
  }

  [TestCase(486)]
  [TestCase(586)]
  [TestCase(686)]
  public void CountedLoop_GivenLaterSpeedTargetAndDeadFlags_ThenDecomposes(int cpu) {
    var asm = new Assembler { EncodingCost = TargetCost.For(cpu, true, false), Allow386Jcc = true };
    var head = asm.DefineLabel();
    asm.MarkLabel(head);
    asm.LoopWithDeadFlags(head);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x49, 0x75, 0xFD }));
  }

  [Test]
  public void CountedLoop_GivenLiteralLoop_ThenPreservesFlagsEvenUnderSpeed() {
    var asm = new Assembler { EncodingCost = TargetCost.For(686, true, false) };
    var head = asm.DefineLabel();
    asm.MarkLabel(head);
    asm.Loop(head);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0xE2, 0xFE }));
  }

  [Test]
  public void Selection_GivenExplicitSizeObjective_WhenCarryDies_ThenUsesInc() {
    var asm = new Assembler { EncodingCost = TargetCost.For(586, false, true), Allow386Jcc = true };
    asm.Add(Reg.BX, (Imm)1);
    asm.Cmp(Reg.DX, Reg.SI);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x43, 0x39, 0xF2 }));
  }

  [Test]
  public void Selection_GivenRelocatedZeroSegment_ThenNeverChangesItToXor() {
    var asm = new Assembler { EnableSchedule = true };
    asm.Mov(Reg.AX, Imm.Segment());
    asm.Cmp(Reg.DX, Reg.SI);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0xB8, 0x00, 0x00, 0x39, 0xF2 }));
  }

  [TestCase(CpuTier.I8086, 1)]
  [TestCase(CpuTier.I80486, 1)]
  [TestCase(CpuTier.Pentium, 2)]
  [TestCase(CpuTier.P6, 3)]
  public void Cost_GivenCpuTier_ThenModelsDecoderWidth(CpuTier tier, int width) {
    var cost = new TargetCost(tier, CostObjective.Speed);
    Assert.That(cost.DecodeWidth, Is.EqualTo(width));
  }

  [TestCase(CpuTier.I8086, CostObjective.Speed, 3, false, true)]
  [TestCase(CpuTier.P6, CostObjective.Size, 3, false, true)]
  [TestCase(CpuTier.P6, CostObjective.Speed, 3, false, false)]
  [TestCase(CpuTier.I8086, CostObjective.Size, 2, false, false)]
  [TestCase(CpuTier.I8086, CostObjective.Size, 3, true, false)]
  public void Allocation_GivenAccumulatorSavingsAndOneCopyHint_ThenPricesTheTrade(
      CpuTier tier, CostObjective objective, int uses, bool clobberAx, bool useAx) {
    var fn = new X86MachineFunction("encoding");
    var block = new MBlock("entry");
    var value = new MOperand.Register(MReg.Virtual(0));
    block.Instructions.Add(new MInstr(MOpcode.Mov, [value, new MOperand.Immediate(5)],
      new MInstrEffect([0], [], false, false, false, false)));
    if (clobberAx)
      block.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("callee")],
        MInstrEffect.None, clobbers: [Reg.AX]));
    for (var i = 0; i < uses; ++i)
      block.Instructions.Add(new MInstr(MOpcode.Add, [value, new MOperand.Immediate(0x1234)],
        new MInstrEffect([0], [0], false, true, false, false)));
    block.Instructions.Add(new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(Reg.BX)), value],
      new MInstrEffect([0], [1], false, false, false, false)));
    fn.Blocks.Add(block);
    fn.VirtualRegisterCount = 1;

    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: objective == CostObjective.Speed,
      OptimizeSize: objective == CostObjective.Size, Cost: new TargetCost(tier, objective));
    var allocation = LinearScanAllocator.Allocate(fn, target);
    Assert.That(allocation, Is.Not.Null);
    Assert.That(allocation![0], Is.EqualTo(useAx ? Reg.AX : Reg.BX));
  }
}
