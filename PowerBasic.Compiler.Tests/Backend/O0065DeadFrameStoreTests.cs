using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0065DeadFrameStoreTests {

  private static readonly IReadOnlyDictionary<int, Reg> _ALLOCATION = new Dictionary<int, Reg> {
    [0] = Reg.AX, [1] = Reg.BX,
  };

  private static MOperand.Register V(int id, MRegSize size = MRegSize.Word) => new(MReg.Virtual(id, size));

  private static MInstr Store(MOperand.StackSlot slot, MOperand source) => new(MOpcode.Mov, [slot, source],
    new MInstrEffect([], source is MOperand.Register ? [1] : [], false, false, false, true));

  private static MInstr Load(MOperand.StackSlot slot, int destination = 1) => new(MOpcode.Mov,
    [V(destination, slot.Size), slot], new MInstrEffect([0], [], false, false, true, false));

  private static (X86MachineFunction Function, MBlock Entry, MOperand.StackSlot Spill) SpillFunction(
      bool optimized = true) {
    var function = new X86MachineFunction("f") { VirtualRegisterCount = 2 };
    var entry = new MBlock("entry");
    function.Blocks.Add(entry);
    function.StackSlots.Add(2); // selector-owned
    if (optimized)
      Peephole.Run(function);
    function.StackSlots.Add(4); // allocator-owned
    return (function, entry, new MOperand.StackSlot(1, MRegSize.Word));
  }

  private static MBlock Successor(X86MachineFunction function, MBlock entry) {
    var next = new MBlock("next");
    entry.Successors.Add(next.Label);
    entry.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(next.Label)], MInstrEffect.None));
    function.Blocks.Add(next);
    return next;
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenLastReloadForwards_ThenOnlyRegisterOrImmediateMoveRemains(bool immediate) {
    var (function, entry, spill) = SpillFunction();
    MOperand source = immediate ? new MOperand.Immediate(42) : V(0);
    entry.Instructions.AddRange([Store(spill, source), Load(spill)]);

    Assert.That(LateLoadStoreOptimization.Run(function, _ALLOCATION), Is.EqualTo(2));
    var move = entry.Instructions.Single();
    Assert.That(move.Effect.ReadsMemory, Is.False);
    Assert.That(move.Operands[1], Is.EqualTo(immediate ? source : new MOperand.Register(MReg.Physical_(Reg.AX))));
    Assert.That(function.StackSlots, Is.EqualTo(new[] { 2, 4 }));
    Assert.That(LateLoadStoreOptimization.Run(function, _ALLOCATION), Is.Zero);
  }

  [Test]
  public void Run_GivenUnreadSpillAcrossCallAndBackEdge_ThenStoreDisappears() {
    var (function, entry, spill) = SpillFunction();
    var store = Store(spill, V(0));
    entry.Instructions.Add(store);
    var next = Successor(function, entry);
    next.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("rt_x")],
      new MInstrEffect([], [], false, true, true, true)));
    next.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(entry.Label)], MInstrEffect.None));
    next.Successors.Add(entry.Label);

    Assert.That(LateLoadStoreOptimization.Run(function, _ALLOCATION), Is.EqualTo(1));
    Assert.That(entry.Instructions, Does.Not.Contain(store));
    Assert.That(next.Instructions, Has.Count.EqualTo(2));
  }

  [TestCase(0, 0)]
  [TestCase(1, 0)]
  [TestCase(2, 1)]
  public void Run_GivenSuccessorReadsWord_ThenOnlyOverlappingStoreIsKept(int displacement, int removed) {
    var (function, entry, spill) = SpillFunction();
    var store = Store(spill, V(0));
    entry.Instructions.Add(store);
    var next = Successor(function, entry);
    var load = Load(spill with { Disp = displacement });
    next.Instructions.Add(load);

    Assert.That(LateLoadStoreOptimization.Run(function, _ALLOCATION), Is.EqualTo(removed));
    Assert.That(entry.Instructions.Contains(store), Is.EqualTo(removed == 0));
    Assert.That(next.Instructions.Single(), Is.SameAs(load));
  }

  [TestCase(MOpcode.Push)]
  [TestCase(MOpcode.Add)]
  [TestCase(MOpcode.Lea)]
  public void Run_GivenOtherSlotObservation_ThenStoreIsKept(MOpcode opcode) {
    var (function, entry, spill) = SpillFunction();
    var store = Store(spill, V(0));
    entry.Instructions.Add(store);
    var next = Successor(function, entry);
    next.Instructions.Add(opcode switch {
      MOpcode.Push => new MInstr(opcode, [spill], new MInstrEffect([], [], false, false, true, true)),
      MOpcode.Add => new MInstr(opcode, [spill, new MOperand.Immediate(1)],
        new MInstrEffect([], [], false, true, true, true)),
      _ => new MInstr(opcode, [V(1), spill with { Disp = 2 }],
        new MInstrEffect([0], [], false, false, false, false)),
    });

    Assert.That(LateLoadStoreOptimization.Run(function, _ALLOCATION), Is.Zero);
    Assert.That(entry.Instructions, Does.Contain(store));
  }

  [TestCase("inline assembly")]
  [TestCase("indirect memory")]
  [TestCase("frame register")]
  [TestCase("out of bounds")]
  public void Run_GivenOpaqueFrameObservation_ThenStoreIsKept(string observer) {
    var (function, entry, spill) = SpillFunction();
    var store = Store(spill, V(0));
    entry.Instructions.Add(store);
    var next = Successor(function, entry);
    next.Instructions.Add(observer switch {
      "inline assembly" => new MInstr(MOpcode.InlineAsm, [], MInstrEffect.None),
      "indirect memory" => new MInstr(MOpcode.Mov,
        [V(1), new MOperand.Memory(MReg.Physical_(Reg.BX), null, 1, 0, MRegSize.Word)],
        new MInstrEffect([0], [], false, false, true, false)),
      "frame register" => new MInstr(MOpcode.Mov, [V(1), new MOperand.Register(MReg.Physical_(Reg.BP))],
        new MInstrEffect([0], [1], false, false, false, false)),
      _ => Load(new MOperand.StackSlot(0, MRegSize.Word, -2)),
    });

    Assert.That(LateLoadStoreOptimization.Run(function, _ALLOCATION), Is.Zero);
    Assert.That(entry.Instructions, Does.Contain(store));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenSelectorStorageOrUnoptimizedFunction_ThenOnlyPrivateOptimizedStoreCanDisappear(
      bool optimized) {
    var (function, entry, spill) = SpillFunction(optimized);
    var sourceStore = Store(new MOperand.StackSlot(0, MRegSize.Word), V(0));
    var spillStore = Store(spill, V(0));
    entry.Instructions.AddRange([sourceStore, spillStore]);

    Assert.That(LateLoadStoreOptimization.Run(function, _ALLOCATION), Is.EqualTo(optimized ? 1 : 0));
    Assert.That(entry.Instructions, Does.Contain(sourceStore));
    Assert.That(entry.Instructions.Contains(spillStore), Is.EqualTo(!optimized));
  }
}
