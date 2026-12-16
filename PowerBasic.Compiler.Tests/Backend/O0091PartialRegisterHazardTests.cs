using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0091PartialRegisterHazardTests {

  [TestCase(86, true, true, false)]
  [TestCase(286, true, true, false)]
  [TestCase(386, true, true, false)]
  [TestCase(486, true, true, false)]
  [TestCase(586, false, true, false)]
  [TestCase(586, true, false, false)]
  [TestCase(586, true, true, true)]
  [TestCase(686, true, true, true)]
  public void Select_GivenDynamicByte_WhenTargetChanges_ThenOnlyLaterSpeedUsesExtension(
      int cpu, bool optimize, bool speed, bool expected) {
    var target = new SelectionTarget(CpuLevel: cpu, Optimize: optimize, OptimizeSpeed: speed);
    var machine = Select(IrCastOp.ZExt, IrType.U8, IrType.U16, target);

    Assert.That(machine.AllInstructions.Any(i => i.Opcode == MOpcode.Movzx), Is.EqualTo(expected));
  }

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(false, true)]
  [TestCase(true, true)]
  public void Select_GivenByteCast_WhenP6Speed_ThenDefinesWiderRegisterWithoutReadingIt(bool signed, bool dword) {
    var target = new SelectionTarget(CpuLevel: 686, Optimize: true, OptimizeSpeed: true);
    var machine = Select(signed ? IrCastOp.SExt : IrCastOp.ZExt,
      signed ? IrType.I8 : IrType.U8, dword ? IrType.I32 : IrType.I16, target);

    var extension = machine.AllInstructions.Single(i => i.Opcode == (signed ? MOpcode.Movsx : MOpcode.Movzx));
    Assert.Multiple(() => {
      Assert.That(extension.Operands[0], Is.InstanceOf<MOperand.Register>());
      Assert.That(((MOperand.Register)extension.Operands[0]).Reg.Size,
        Is.EqualTo(dword ? MRegSize.Dword : MRegSize.Word));
      Assert.That(((MOperand.Register)extension.Operands[1]).Reg.Size, Is.EqualTo(MRegSize.Byte));
      Assert.That(extension.Effect.ReadRegs, Is.EqualTo(new[] { 1 }));
      Assert.That(extension.Effect.WrittenRegs, Is.EqualTo(new[] { 0 }));
      Assert.That(extension.Effect.WritesFlags, Is.False);
    });

    MachineScheduler.Schedule(machine);
    var allocation = LinearScanAllocator.Allocate(machine, target, out var reason);
    Assert.That(allocation, Is.Not.Null, reason);
    var asm = new Assembler();
    MachineEmitter.Emit(asm, machine, allocation!);
    Assert.That(asm.ToArray(), Is.Not.Empty);
  }

  [TestCase(false, false, 0xB6)]
  [TestCase(true, false, 0xBE)]
  [TestCase(false, true, 0xB6)]
  [TestCase(true, true, 0xBE)]
  public void Emit_GivenByteSourceAndWideDestination_ThenUsesExactExtensionEncoding(
      bool signed, bool dword, int opcode) {
    var function = new X86MachineFunction("f");
    var block = new MBlock("entry");
    function.Blocks.Add(block);
    var destination = new MOperand.Register(MReg.Physical_(dword ? Reg.EAX : Reg.AX,
      dword ? MRegSize.Dword : MRegSize.Word));
    var source = new MOperand.Register(MReg.Physical_(Reg.CL, MRegSize.Byte));
    block.Instructions.Add(new MInstr(signed ? MOpcode.Movsx : MOpcode.Movzx, [destination, source],
      new MInstrEffect([0], [1], false, false, false, false)));
    var asm = new Assembler();

    MachineEmitter.Emit(asm, function, new Dictionary<int, Reg>());

    byte[] expected = dword ? [0x66, 0x0F, (byte)opcode, 0xC1] : [0x0F, (byte)opcode, 0xC1];
    Assert.That(asm.ToArray(), Is.EqualTo(expected));
  }

  [TestCase(MOpcode.Movzx)]
  [TestCase(MOpcode.Movsx)]
  public void Peephole_GivenSingleUseByteLoad_ThenExtensionReadsMemoryDirectly(MOpcode opcode) {
    var function = new X86MachineFunction("f") { VirtualRegisterCount = 1 };
    var block = new MBlock("entry");
    function.Blocks.Add(block);
    var narrow = new MOperand.Register(MReg.Virtual(0, MRegSize.Byte));
    var wide = new MOperand.Register(MReg.Physical_(Reg.AX));
    var cell = new MOperand.StackSlot(0, MRegSize.Byte);
    function.StackSlots.Add(2);
    block.Instructions.Add(new MInstr(MOpcode.Mov, [narrow, cell],
      new MInstrEffect([0], [], false, false, true, false)));
    block.Instructions.Add(new MInstr(opcode, [wide, narrow],
      new MInstrEffect([0], [1], false, false, false, false)));

    Peephole.Run(function);

    var extension = block.Instructions.Single();
    Assert.Multiple(() => {
      Assert.That(extension.Opcode, Is.EqualTo(opcode));
      Assert.That(extension.Operands[1], Is.EqualTo(cell));
      Assert.That(extension.Effect.ReadRegs, Is.Empty);
      Assert.That(extension.Effect.ReadsMemory, Is.True);
      Assert.That(extension.Effect.WritesFlags, Is.False);
    });
  }

  private static X86MachineFunction Select(IrCastOp op, IrType source, IrType destination, SelectionTarget target) {
    var argument = new IrArgument(source, 0);
    var function = new IrFunction("f", destination, [argument]);
    var block = function.CreateBlock("entry");
    var builder = new IrBuilder(block);
    builder.Ret(builder.Cast(op, argument, destination));
    var machine = InstructionSelector.TrySelect(function, out var reason, target);
    Assert.That(machine, Is.Not.Null, reason);
    return machine!;
  }
}
