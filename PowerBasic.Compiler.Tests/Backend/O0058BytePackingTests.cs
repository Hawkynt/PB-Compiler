using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0058BytePackingTests {

  // The lane packing itself is O0243's allocator path; its gate is the target cost model
  // (SubRegisterPackingProfitable: every tier before the P6, under the optimizer).
  [TestCase(386, true, true, true)]
  [TestCase(486, true, true, true)]
  [TestCase(86, true, true, true)]
  [TestCase(386, false, true, false)]
  [TestCase(386, true, false, true)]
  [TestCase(586, true, true, true)]
  [TestCase(686, true, true, false)]
  public void Allocate_GivenSixOverlappingByteValues_WhenTargetSelected_ThenPackingFollowsTargetCost(
      int cpu, bool optimize, bool speed, bool packed) {
    var function = BytePressure(Enumerable.Repeat(MRegSize.Byte, 6).ToArray());
    var target = new SelectionTarget(CpuLevel: cpu, Optimize: optimize, OptimizeSpeed: speed);

    var allocation = LinearScanAllocator.Allocate(function, target, out var reason, out var rounds, moveBudget: 1);

    if (!packed) {
      Assert.That(allocation, Is.Null, "six byte ranges do not fit four slots without packing or spilling");
      return;
    }
    Assert.That(allocation, Is.Not.Null, reason);
    Assert.Multiple(() => {
      Assert.That(rounds, Is.Zero);
      Assert.That(allocation!.Values, Is.EquivalentTo(new[] { Reg.AX, Reg.CX, Reg.DX, Reg.BX, Reg.DH, Reg.BH }));
    });
  }

  [TestCase(MRegSize.Word, Reg.DX)]
  [TestCase(MRegSize.Dword, Reg.EDX)]
  public void Allocate_GivenWideDxValue_WhenBytePressure_ThenOnlyBxMayPack(MRegSize width, Reg expected) {
    var function = BytePressure([MRegSize.Byte, MRegSize.Byte, width, MRegSize.Byte, MRegSize.Byte]);
    var target = new SelectionTarget(CpuLevel: 386, Optimize: true, OptimizeSpeed: true);

    var allocation = LinearScanAllocator.Allocate(function, target, out var reason, out var rounds, moveBudget: 1);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.Multiple(() => {
      Assert.That(rounds, Is.Zero);
      Assert.That(allocation![2], Is.EqualTo(expected));
      Assert.That(allocation[4], Is.EqualTo(Reg.BH));
      Assert.That(allocation.Values, Does.Not.Contain(Reg.DH));
    });
  }

  [Test]
  public void Allocate_GivenPinnedDxWrite_WhenBytesLiveAcrossIt_ThenDxHalvesAreUnavailable() {
    var function = BytePressure(Enumerable.Repeat(MRegSize.Byte, 4).ToArray());
    function.Blocks[0].Instructions.Insert(4, new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(Reg.DX)), new MOperand.Immediate(0)],
      new MInstrEffect([0], [], false, false, false, false)));
    var target = new SelectionTarget(CpuLevel: 486, Optimize: true, OptimizeSpeed: true);

    var allocation = LinearScanAllocator.Allocate(function, target, out var reason, out var rounds, moveBudget: 1);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.Multiple(() => {
      Assert.That(rounds, Is.Zero);
      Assert.That(allocation!.Values, Is.EquivalentTo(new[] { Reg.AX, Reg.CX, Reg.BX, Reg.BH }));
    });
  }

  private static X86MachineFunction BytePressure(MRegSize[] sizes) {
    var function = new X86MachineFunction("F") {
      HasArgumentPlan = true,
      VirtualRegisterCount = sizes.Length,
    };
    var block = new MBlock("entry");
    function.Blocks.Add(block);
    for (var i = 0; i < sizes.Length; ++i) {
      var size = sizes[i];
      function.StackSlots.Add(size == MRegSize.Dword ? 4 : size == MRegSize.Word ? 2 : 1);
      block.Instructions.Add(new MInstr(MOpcode.Mov,
        [new MOperand.Register(MReg.Virtual(i, size)), new MOperand.Immediate(i + 1)],
        new MInstrEffect([0], [], false, false, false, false)));
    }
    for (var i = 0; i < sizes.Length; ++i)
      block.Instructions.Add(new MInstr(MOpcode.Mov,
        [new MOperand.StackSlot(i, sizes[i]), new MOperand.Register(MReg.Virtual(i, sizes[i]))],
        new MInstrEffect([], [1], false, false, false, true)));
    block.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    return function;
  }
}
