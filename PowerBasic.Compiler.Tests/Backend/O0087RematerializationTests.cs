using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0087RematerializationTests {

  [TestCase(false)]
  [TestCase(true)]
  public void Allocate_GivenSymbolicOffsetAcrossCall_ThenRecreatesItWithoutASpill(bool optimize) {
    var function = Create(1, out var block);
    var offset = new MOperand.DataOffset("g.cell", 2);
    block.Instructions.Add(Define(0, MOpcode.Mov, offset));
    block.Instructions.Add(Clobber());
    block.Instructions.Add(Use(0));
    block.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));

    var allocation = LinearScanAllocator.Allocate(function, new SelectionTarget(Optimize: optimize), out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(function.StackSlots, Is.Empty);
    var instructions = function.AllInstructions.ToList();
    Assert.That(instructions[0].Opcode, Is.EqualTo(MOpcode.Call));
    Assert.That(instructions[1].Operands[1], Is.EqualTo(offset));
    Assert.That(allocation!.ContainsKey(0), Is.False);
  }

  [TestCase(false, true)]
  [TestCase(true, false)]
  public void Rematerialize_GivenManyDirectSpillUses_ThenObjectiveDeterminesProfitability(bool size, bool expected) {
    var function = Create(1, out var block);
    block.Instructions.Add(Define(0, MOpcode.Mov, new MOperand.Immediate(1234)));
    block.Instructions.Add(Clobber());
    for (var i = 0; i < 12; ++i)
      block.Instructions.Add(Use(0));

    var moved = Spiller.RematerializeOne(function, TargetCost.For(86, !size, size));

    Assert.That(moved, Is.EqualTo(expected));
    if (!expected)
      Assert.That(Spiller.SpillOne(function), Is.True, "a direct memory spill is legal");
  }

  [TestCase(false, true, true)]
  [TestCase(true, true, false)]
  [TestCase(false, false, false)]
  public void Rematerialize_GivenDependentLea_ThenInputMustRemainLiveAndUnchanged(
      bool rewritten, bool live, bool expected) {
    var function = Create(2, out var block);
    function.StackSlots.Add(2);
    block.Instructions.Add(Define(0, MOpcode.Mov, new MOperand.StackSlot(0, MRegSize.Word), readsMemory: true));
    var definition = Define(1, MOpcode.Lea, new MOperand.Memory(MReg.Virtual(0), null, 1, 1, MRegSize.Word));
    block.Instructions.Add(definition);
    block.Instructions.Add(Clobber());
    if (rewritten)
      block.Instructions.Add(Define(0, MOpcode.Mov, new MOperand.StackSlot(0, MRegSize.Word), readsMemory: true));
    block.Instructions.Add(Use(1));
    if (live)
      block.Instructions.Add(Use(0));

    Assert.That(Spiller.RematerializeOne(function, TargetCost.For(86, true, false)), Is.EqualTo(expected));
    Assert.That(block.Instructions.Contains(definition), Is.EqualTo(!expected));
  }

  [Test]
  public void Rematerialize_GivenInputDiesInPreparationRun_ThenInsertsBeforeThatUse() {
    var function = Create(3, out var block);
    function.StackSlots.Add(2);
    block.Instructions.Add(Define(0, MOpcode.Mov, new MOperand.StackSlot(0, MRegSize.Word), readsMemory: true));
    block.Instructions.Add(Define(1, MOpcode.Lea,
      new MOperand.Memory(MReg.Virtual(0), null, 1, 1, MRegSize.Word)));
    block.Instructions.Add(Clobber());
    var preparation = new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Virtual(2)), new MOperand.Register(MReg.Virtual(0))],
      new MInstrEffect([0], [1], false, false, false, false));
    block.Instructions.Add(preparation);
    block.Instructions.Add(new MInstr(MOpcode.Mov,
      [new MOperand.Memory(MReg.Virtual(1), null, 1, 0, MRegSize.Word), new MOperand.Register(MReg.Virtual(2))],
      new MInstrEffect([], [1], false, false, false, true)));

    Assert.That(Spiller.RematerializeOne(function, TargetCost.For(86, true, false)), Is.True);

    var recipe = block.Instructions.Single(instruction => instruction.Opcode == MOpcode.Lea);
    Assert.That(block.Instructions.IndexOf(recipe), Is.LessThan(block.Instructions.IndexOf(preparation)),
      "the input must still be live when the recipe is actually inserted");
  }

  [Test]
  public void Rematerialize_GivenPhysicalBase_ThenDoesNotCloneAnUntrackedRegister() {
    var function = Create(1, out var block);
    var definition = Define(0, MOpcode.Lea,
      new MOperand.Memory(MReg.Physical_(Reg.BX), null, 1, 1, MRegSize.Word));
    block.Instructions.Add(definition);
    block.Instructions.Add(Clobber());
    block.Instructions.Add(Use(0));

    Assert.That(Spiller.RematerializeOne(function), Is.False);
    Assert.That(block.Instructions[0], Is.SameAs(definition));
  }

  [Test]
  public void Rematerialize_GivenMultipleDefinitions_ThenLeavesTheValueForTheSpiller() {
    var function = Create(1, out var block);
    block.Instructions.Add(Define(0, MOpcode.Mov, new MOperand.Immediate(1)));
    block.Instructions.Add(Clobber());
    block.Instructions.Add(Use(0));
    block.Instructions.Add(Define(0, MOpcode.Mov, new MOperand.Immediate(2)));
    block.Instructions.Add(Use(0));

    Assert.That(Spiller.RematerializeOne(function), Is.False);
  }

  private static X86MachineFunction Create(int values, out MBlock block) {
    var function = new X86MachineFunction("F") { VirtualRegisterCount = values };
    block = new MBlock("entry");
    function.Blocks.Add(block);
    return function;
  }

  private static MInstr Define(int id, MOpcode opcode, MOperand source, bool readsMemory = false) =>
    new(opcode, [new MOperand.Register(MReg.Virtual(id)), source],
      new MInstrEffect([0], [], false, false, readsMemory, false));

  private static MInstr Use(int id) => new(MOpcode.Mov,
    [new MOperand.Register(MReg.Physical_(Reg.AX)), new MOperand.Register(MReg.Virtual(id))],
    new MInstrEffect([0], [1], false, false, false, false));

  private static MInstr Clobber() => new(MOpcode.Call, [new MOperand.LabelRef("rt")], MInstrEffect.None,
    clobbers: [Reg.AX, Reg.BX, Reg.CX, Reg.DX, Reg.SI, Reg.DI]);
}
