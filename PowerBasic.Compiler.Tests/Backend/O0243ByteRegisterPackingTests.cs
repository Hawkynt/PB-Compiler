using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0243ByteRegisterPackingTests {

  [TestCase(86)]
  [TestCase(386)]
  [TestCase(586)]
  public void Allocate_GivenSixLiveBytes_WhenProfitable_ThenBothHighLanesAvoidSpilling(int cpu) {
    var function = BytePressure(6);
    var allocation = LinearScanAllocator.Allocate(function, new SelectionTarget(Optimize: true, CpuLevel: cpu),
      out var reason, out var rounds);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.Multiple(() => {
      Assert.That(rounds, Is.Zero);
      Assert.That(allocation!.Values, Is.EquivalentTo(new[] { Reg.AX, Reg.CX, Reg.DX, Reg.BX, Reg.DH, Reg.BH }));
    });
  }

  [TestCase(86, false)]
  [TestCase(686, true)]
  public void Allocate_GivenPackingDisabled_ThenNoHighLane(int cpu, bool optimize) {
    var function = BytePressure(6);
    var allocation = LinearScanAllocator.Allocate(function, new SelectionTarget(Optimize: optimize, CpuLevel: cpu),
      out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(allocation!.Values, Has.No.Member(Reg.DH).And.No.Member(Reg.BH));
  }

  [Test]
  public void Allocate_GivenCostModelRejectsPacking_ThenNoHighLane() {
    var function = BytePressure(6);
    var target = new SelectionTarget(Optimize: true, Cost: new TargetCost(CpuTier.P6, CostObjective.Speed));
    var allocation = LinearScanAllocator.Allocate(function, target, out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(allocation!.Values, Has.No.Member(Reg.DH).And.No.Member(Reg.BH));
  }

  [Test]
  public void Allocate_GivenMixedWidthLowLane_ThenOnlyTheOtherRegisterCanPack() {
    var function = BytePressure(5);
    function.Blocks[0].Instructions.Insert(5, new MInstr(MOpcode.Cmp,
      [V(2, MRegSize.Word), new MOperand.Immediate(0)], new MInstrEffect([], [0], false, true, false, false)));

    var allocation = LinearScanAllocator.Allocate(function, new SelectionTarget(Optimize: true), out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(allocation![2], Is.EqualTo(Reg.DX));
    Assert.That(allocation[4], Is.EqualTo(Reg.BH));
  }

  [TestCase(Reg.DX)]
  [TestCase(Reg.BX)]
  public void Allocate_GivenWholeRegisterClobber_ThenNoLiveValueUsesEitherLane(Reg clobber) {
    var function = BytePressure(6);
    function.Blocks[0].Instructions.Insert(6, new MInstr(MOpcode.Call,
      [new MOperand.LabelRef("callee")], MInstrEffect.None, clobbers: [clobber]));

    var allocation = LinearScanAllocator.Allocate(function, new SelectionTarget(Optimize: true), out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    var callIndex = function.AllInstructions.ToList().FindIndex(i => i.Opcode == MOpcode.Call);
    var live = LivenessAnalysis.Analyze(function).LiveAt[callIndex];
    var forbidden = clobber == Reg.DX ? new[] { Reg.DX, Reg.DL, Reg.DH } : new[] { Reg.BX, Reg.BL, Reg.BH };
    Assert.That(live.Select(id => allocation![id]).Intersect(forbidden), Is.Empty);
  }

  [Test]
  public void Allocate_GivenHighLaneStillLive_ThenWholeRegisterCannotBeReused() {
    var function = BytePressure(6);
    var instructions = function.Blocks[0].Instructions;
    // The low DX lane dies at the third store. Keep DH live through a word definition and use.
    instructions.Insert(9, new MInstr(MOpcode.Mov, [V(6, MRegSize.Word), new MOperand.Immediate(1234)],
      new MInstrEffect([0], [], false, false, false, false)));
    instructions.Insert(10, new MInstr(MOpcode.Cmp, [V(6, MRegSize.Word), new MOperand.Immediate(1234)],
      new MInstrEffect([], [0], false, true, false, false), clobbers: [Reg.AX, Reg.CX]));
    function.VirtualRegisterCount = 7;

    var allocation = LinearScanAllocator.Allocate(function, new SelectionTarget(Optimize: true), out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.Multiple(() => {
      Assert.That(allocation![4], Is.EqualTo(Reg.DH));
      Assert.That(allocation[6], Is.AnyOf(Reg.SI, Reg.DI),
        "AX/CX are clobbered and DX/BX still have a live high lane");
    });
  }

  [Test]
  public void Allocate_GivenPinnedWriteAtLastUse_ThenHighLaneAvoidsTheNamedWord() {
    var function = BytePressure(5);
    function.Blocks[0].Instructions[^1] = new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(Reg.DL, MRegSize.Byte)), V(4)],
      new MInstrEffect([0], [1], false, false, false, false));

    var allocation = LinearScanAllocator.Allocate(function, new SelectionTarget(Optimize: true), out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(allocation![2], Is.EqualTo(Reg.DX));
    Assert.That(allocation[4], Is.EqualTo(Reg.BH), "the endpoint names DL and must not claim DX for packing");
  }

  [Test]
  public void Allocate_GivenByteArguments_ThenTheyKeepWholeRegisterSlots() {
    var function = BytePressure(6);
    // Each parameter has an implicit word definition in the prologue, not in the body.
    function.Blocks[0].Instructions.RemoveRange(0, 6);
    for (var id = 0; id < 6; ++id)
      function.ArgumentLoads.Add((id, id, 0));

    var allocation = LinearScanAllocator.Allocate(function, new SelectionTarget(Optimize: true), out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    foreach (var (id, _, _) in function.ArgumentLoads)
      Assert.That(allocation![id], Is.Not.EqualTo(Reg.DH).And.Not.EqualTo(Reg.BH));
  }

  [Test]
  public void Execute_GivenPackedLanes_ThenIndependentByteUpdatesSurviveEmission() {
    var function = BytePressure(6);
    function.Blocks[0].Instructions.Insert(6, Add(2, 1));
    function.Blocks[0].Instructions.Insert(7, Add(4, 2));
    var allocation = LinearScanAllocator.Allocate(function, new SelectionTarget(Optimize: true), out var reason);
    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(allocation!.Values, Has.Member(Reg.DH).And.Member(Reg.BH));

    var asm = new Assembler();
    asm.Mov(Reg.BP, (Imm)0x4000);
    MachineEmitter.Emit(asm, function, allocation!);
    var fail = asm.DefineLabel("fail");
    for (var i = 0; i < 6; ++i) {
      var expected = Value(i) + (i == 2 ? 1 : i == 4 ? 2 : 0);
      asm.Cmp(Mem.Byte(Reg.BP, i), (Imm)expected);
      asm.J(Condition.NotEqual, fail);
    }
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);

    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero);
  }

  private static int Value(int id) => 0x80 + 17 * id;

  private static MOperand.Register V(int id, MRegSize size = MRegSize.Byte) => new(MReg.Virtual(id, size));

  private static MInstr Add(int id, int value)
    => new(MOpcode.Add, [V(id), new MOperand.Immediate(value)],
      new MInstrEffect([0], [0], false, true, false, false));

  private static X86MachineFunction BytePressure(int count) {
    var function = new X86MachineFunction("bytes") { VirtualRegisterCount = count, HasArgumentPlan = true };
    var block = new MBlock("entry");
    function.Blocks.Add(block);
    for (var i = 0; i < count; ++i)
      block.Instructions.Add(new MInstr(MOpcode.Mov, [V(i), new MOperand.Immediate(Value(i))],
        new MInstrEffect([0], [], false, false, false, false)));
    for (var i = 0; i < count; ++i)
      block.Instructions.Add(new MInstr(MOpcode.Mov,
        [new MOperand.Memory(MReg.Physical_(Reg.BP), null, 1, i, MRegSize.Byte), V(i)],
        new MInstrEffect([], [1], false, false, false, true)));
    return function;
  }
}
