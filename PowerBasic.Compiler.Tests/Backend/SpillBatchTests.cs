using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// After <see cref="LinearScanAllocator.SingleMoveRounds"/> rounds the allocator recomputes, spills and
/// splits several values per round from one analysis of the function (#997). A value is taken in a batch
/// only while the analysis still describes it: recomputing and splitting leave alone every value named in
/// no block they touched, spilling every value that shares no instruction with one already moved.
/// </summary>
[TestFixture]
public sealed class SpillBatchTests {

  [TestCase(0, 1)]
  [TestCase(31, 1)]
  [TestCase(32, 2)]
  [TestCase(33, 4)]
  [TestCase(47, 65536)]
  [TestCase(48, 65536)]
  [TestCase(int.MaxValue, 65536)]
  public void BatchFor_GivenTheRound_ThenOneUntilTheSingleRoundsAreSpentThenDoubling(int round, int expected)
    => Assert.That(LinearScanAllocator.BatchFor(round), Is.EqualTo(expected));

  [Test]
  public void Some_GivenALimitBelowOne_ThenThrows() {
    var function = Create(1, out _);

    Assert.Multiple(() => {
      Assert.That(() => Spiller.RematerializeSome(function, null, 0), Throws.TypeOf<ArgumentOutOfRangeException>());
      Assert.That(() => Spiller.SpillSome(function, 0), Throws.TypeOf<ArgumentOutOfRangeException>());
      Assert.That(() => Spiller.SplitCrossingSome(function, 0), Throws.TypeOf<ArgumentOutOfRangeException>());
    });
  }

  [TestCase(1, 1)]
  [TestCase(2, 2)]
  [TestCase(3, 3)]
  [TestCase(4, 3)]
  public void RematerializeSome_GivenAConstantAcrossACallInEachOfThreeBlocks_ThenRecomputesUpToTheLimit(
      int limit, int expected) {
    var function = Create(3, out var entry);
    var blocks = Blocks(function, entry, 3);
    for (var value = 0; value < 3; ++value)
      AcrossACall(blocks[value], Define(value, MOpcode.Mov, new MOperand.Immediate(value + 1)), value);

    Assert.That(Spiller.RematerializeSome(function, null, limit), Is.EqualTo(expected));
    Assert.That(function.AllInstructions.Count(IsOriginalDefinition), Is.EqualTo(3 - expected));
  }

  [Test]
  public void RematerializeSome_GivenTwoConstantsInOneBlock_ThenTheSecondWaitsForTheNextRound() {
    var function = Create(2, out var block);
    block.Instructions.Add(Define(0, MOpcode.Mov, new MOperand.Immediate(1)));
    block.Instructions.Add(Define(1, MOpcode.Mov, new MOperand.Immediate(2)));
    block.Instructions.Add(Clobber());
    block.Instructions.Add(Use(0));
    block.Instructions.Add(Use(1));

    Assert.That(Spiller.RematerializeSome(function, null, 4), Is.EqualTo(1));
    Assert.That(Spiller.RematerializeSome(function, null, 4), Is.EqualTo(1));
    Assert.That(Spiller.RematerializeSome(function, null, 4), Is.Zero);
  }

  [Test]
  public void RematerializeSome_GivenTheFirstReadsAVirtualRegister_ThenItIsTheOnlyOne() {
    var function = Create(3, out var entry);
    var blocks = Blocks(function, entry, 2);
    function.StackSlots.Add(2);
    blocks[0].Instructions.Add(Define(0, MOpcode.Mov, new MOperand.StackSlot(0, MRegSize.Word), readsMemory: true));
    AcrossACall(blocks[0], Define(1, MOpcode.Lea, new MOperand.Memory(MReg.Virtual(0), null, 1, 1, MRegSize.Word)), 1);
    blocks[0].Instructions.Add(Use(0));
    AcrossACall(blocks[1], Define(2, MOpcode.Mov, new MOperand.Immediate(7)), 2);

    Assert.That(Spiller.RematerializeSome(function, null, 4), Is.EqualTo(1));
    Assert.That(blocks[1].Instructions[0].Operands[0], Is.EqualTo(new MOperand.Register(MReg.Virtual(2))),
      "the constant of the other block is left for the next round");
  }

  [Test]
  public void RematerializeSome_GivenALaterOneReadsAVirtualRegister_ThenItWaitsForTheNextRound() {
    var function = Create(3, out var entry);
    var blocks = Blocks(function, entry, 2);
    function.StackSlots.Add(2);
    AcrossACall(blocks[0], Define(2, MOpcode.Mov, new MOperand.Immediate(7)), 2);
    blocks[1].Instructions.Add(Define(0, MOpcode.Mov, new MOperand.StackSlot(0, MRegSize.Word), readsMemory: true));
    AcrossACall(blocks[1], Define(1, MOpcode.Lea, new MOperand.Memory(MReg.Virtual(0), null, 1, 1, MRegSize.Word)), 1);
    blocks[1].Instructions.Add(Use(0));

    Assert.That(Spiller.RematerializeSome(function, null, 4), Is.EqualTo(1));
    Assert.That(Spiller.RematerializeSome(function, null, 4), Is.EqualTo(1));
  }

  [TestCase(1, 1)]
  [TestCase(4, 2)]
  public void SpillSome_GivenTwoValuesInSeparateInstructions_ThenSpillsUpToTheLimit(int limit, int expected) {
    var function = Create(2, out var entry);
    var blocks = Blocks(function, entry, 2);
    for (var value = 0; value < 2; ++value)
      AcrossACall(blocks[value], Define(value, MOpcode.Mov, new MOperand.Immediate(value)), value);

    Assert.That(Spiller.SpillSome(function, limit), Is.EqualTo(expected));
    Assert.That(function.StackSlots, Has.Count.EqualTo(expected));
  }

  [Test]
  public void SpillSome_GivenTwoValuesSharingAnInstruction_ThenTheSecondWaitsForTheNextRound() {
    var function = Create(3, out var block);
    block.Instructions.Add(Define(0, MOpcode.Mov, new MOperand.Immediate(1)));
    block.Instructions.Add(Define(1, MOpcode.Mov, new MOperand.Immediate(2)));
    block.Instructions.Add(Clobber());
    block.Instructions.Add(new MInstr(MOpcode.Add,
      [new MOperand.Register(MReg.Virtual(0)), new MOperand.Register(MReg.Virtual(1))],
      new MInstrEffect([0], [0, 1], false, true, false, false)));
    block.Instructions.Add(Use(0));

    Assert.That(Spiller.SpillSome(function, 4), Is.EqualTo(1));
  }

  [Test]
  public void SpillSome_GivenNothingToSpill_ThenAnswersNone() {
    var function = Create(0, out var block);
    block.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));

    Assert.That(Spiller.SpillSome(function, 4), Is.Zero);
  }

  [TestCase(1, 1)]
  [TestCase(2, 2)]
  [TestCase(4, 2)]
  public void SplitCrossingSome_GivenALoadAcrossACallInEachOfTwoBlocks_ThenSplitsUpToTheLimit(int limit, int expected) {
    var function = Create(2, out var entry);
    var blocks = Blocks(function, entry, 2);
    function.StackSlots.Add(2);
    for (var value = 0; value < 2; ++value)
      AcrossACall(blocks[value], Load(value), value);

    Assert.That(Spiller.SplitCrossingSome(function, limit), Is.EqualTo(expected));
    Assert.That(function.StackSlots, Has.Count.EqualTo(1 + expected));
  }

  [Test]
  public void SplitCrossingSome_GivenTwoLoadsInOneBlock_ThenTheSecondWaitsForTheNextRound() {
    var function = Create(2, out var block);
    function.StackSlots.Add(2);
    block.Instructions.Add(Load(0));
    block.Instructions.Add(Load(1));
    block.Instructions.Add(Clobber());
    block.Instructions.Add(Use(0));
    block.Instructions.Add(Use(1));

    Assert.That(Spiller.SplitCrossingSome(function, 4), Is.EqualTo(1));
  }

  [Test]
  public void SplitCrossingSome_GivenALaterValueMovedBefore_ThenItWaitsForTheNextRound() {
    var function = Create(2, out var entry);
    var blocks = Blocks(function, entry, 2);
    function.StackSlots.Add(2);
    for (var value = 0; value < 2; ++value)
      AcrossACall(blocks[value], Load(value), value);
    function.MovedValues.Add(1);

    Assert.That(Spiller.SplitCrossingSome(function, 4), Is.EqualTo(1));
  }

  [TestCase(1, 1)]
  [TestCase(4, 2)]
  public void SplitCrossingSome_GivenAnArgumentAndALoad_ThenSplitsBothUpToTheLimit(int limit, int expected) {
    var function = Create(2, out var entry);
    var blocks = Blocks(function, entry, 2);
    function.StackSlots.Add(2);
    function.ArgumentLoads.Add((0, 0, 0));
    blocks[0].Instructions.Add(Use(0));
    blocks[0].Instructions.Add(Clobber());
    blocks[0].Instructions.Add(Use(0));
    AcrossACall(blocks[1], Load(1), 1);

    Assert.That(Spiller.SplitCrossingSome(function, limit), Is.EqualTo(expected));
  }

  [Test]
  public void SplitCrossingSome_GivenAnArgumentWrittenInTheBody_ThenSplitsOnlyTheLoad() {
    var function = Create(2, out var entry);
    var blocks = Blocks(function, entry, 2);
    function.StackSlots.Add(2);
    function.ArgumentLoads.Add((0, 0, 0));
    blocks[0].Instructions.Add(Use(0));
    blocks[0].Instructions.Add(Clobber());
    blocks[0].Instructions.Add(Use(0));
    blocks[0].Instructions.Add(Define(0, MOpcode.Mov, new MOperand.Immediate(3)));
    blocks[0].Instructions.Add(Use(0));
    AcrossACall(blocks[1], Load(1), 1);

    Assert.That(Spiller.SplitCrossingSome(function, 4), Is.EqualTo(1));
    Assert.That(function.ArgumentLoads, Has.Count.EqualTo(1), "the written argument keeps its load");
  }

  private static bool IsOriginalDefinition(MInstr instruction)
    => instruction is { Opcode: MOpcode.Mov, Operands: [MOperand.Register { Reg: { IsVirtual: true } target }, MOperand.Immediate] }
      && target.VirtualId < 3;

  private static void AcrossACall(MBlock block, MInstr definition, int value) {
    block.Instructions.Add(definition);
    block.Instructions.Add(Clobber());
    block.Instructions.Add(Use(value));
  }

  private static List<MBlock> Blocks(X86MachineFunction function, MBlock entry, int count) {
    var blocks = new List<MBlock> { entry };
    for (var i = 1; i < count; ++i) {
      var block = new MBlock($"b{i}");
      blocks[^1].Successors.Add(block.Label);
      function.Blocks.Add(block);
      blocks.Add(block);
    }
    return blocks;
  }

  private static X86MachineFunction Create(int values, out MBlock block) {
    var function = new X86MachineFunction("F") { VirtualRegisterCount = values };
    block = new MBlock("entry");
    function.Blocks.Add(block);
    return function;
  }

  private static MInstr Load(int id) => Define(id, MOpcode.Mov, new MOperand.StackSlot(0, MRegSize.Word), readsMemory: true);

  private static MInstr Define(int id, MOpcode opcode, MOperand source, bool readsMemory = false) =>
    new(opcode, [new MOperand.Register(MReg.Virtual(id)), source],
      new MInstrEffect([0], [], false, false, readsMemory, false));

  private static MInstr Use(int id) => new(MOpcode.Mov,
    [new MOperand.Register(MReg.Physical_(Reg.AX)), new MOperand.Register(MReg.Virtual(id))],
    new MInstrEffect([0], [1], false, false, false, false));

  private static MInstr Clobber() => new(MOpcode.Call, [new MOperand.LabelRef("rt")], MInstrEffect.None,
    clobbers: [Reg.AX, Reg.BX, Reg.CX, Reg.DX, Reg.SI, Reg.DI]);
}
