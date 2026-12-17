using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>O0339 target hand-off: widest-first IR accesses become legal native machine moves per CPU.</summary>
[TestFixture]
public sealed class O0339MemoryRoutineSpecializationTests {

  [TestCase(CostObjective.Speed, 32, 1)]
  [TestCase(CostObjective.Speed, 33, 0)]
  [TestCase(CostObjective.Size, 16, 1)]
  [TestCase(CostObjective.Size, 17, 0)]
  public void GivenP6ConstantCopy_WhenPriced_ThenRespectsScalarWorkBudget(
      CostObjective objective, int bytes, int expected) {
    var fn = MemcpyFunction(bytes);
    Assert.That(MemoryRoutineSpecialization.Run(fn, new TargetCost(CpuTier.P6, objective)),
      Is.EqualTo(expected));
  }

  [Test]
  public void Schedule_GivenFourByteMemcpyOn386_ThenUsesOneNativeDwordTransfer() {
    var cost = new TargetCost(CpuTier.I80386, CostObjective.Balanced);
    var target = new SelectionTarget(CpuLevel: 386, Optimize: true);
    var fn = MemcpyFunction(4);
    Assert.That(MemoryRoutineSpecialization.Run(fn, cost), Is.EqualTo(1));

    var machine = SelectAndSchedule(fn, target);

    var dwordLoads = machine.AllInstructions.Where(instruction => instruction.Opcode == MOpcode.Mov
      && instruction.Operands is [MOperand.Register { Reg.Size: MRegSize.Dword }, var source]
      && OperandSize(source) == MRegSize.Dword).ToList();
    var dwordStores = machine.AllInstructions.Where(instruction => instruction.Opcode == MOpcode.Mov
      && instruction.Operands is [var destination, MOperand.Register { Reg.Size: MRegSize.Dword }]
      && OperandSize(destination) == MRegSize.Dword).ToList();
    Assert.Multiple(() => {
      Assert.That(dwordLoads, Has.Count.EqualTo(1));
      Assert.That(dwordStores, Has.Count.EqualTo(1));
      Assert.That(machine.AllInstructions.SelectMany(instruction => instruction.Operands)
        .OfType<MOperand.Register>().Count(operand => operand.Reg.IsVirtual && operand.Reg.Size == MRegSize.Dword),
        Is.EqualTo(2), "the same dword virtual appears once at its load and once at its store");
    });

    var allocation = LinearScanAllocator.Allocate(machine, target, out var reason);
    Assert.That(allocation, Is.Not.Null, $"allocation declined: {reason}");
  }

  [Test]
  public void Schedule_GivenEightByteMemcpyOn286_ThenContainsNoDwordOperand() {
    var cost = new TargetCost(CpuTier.I80286, CostObjective.Speed);
    var target = new SelectionTarget(CpuLevel: 286, Optimize: true, OptimizeSpeed: true, Cost: cost);
    var fn = MemcpyFunction(8);
    Assert.That(MemoryRoutineSpecialization.Run(fn, cost), Is.EqualTo(1));

    var machine = SelectAndSchedule(fn, target);

    Assert.That(machine.AllInstructions.SelectMany(instruction => instruction.Operands).Any(IsDwordOperand), Is.False,
      "a target-aware combine must not smuggle a 386 operand-size prefix into a 286 image");
    var allocation = LinearScanAllocator.Allocate(machine, target, out var reason);
    Assert.That(allocation, Is.Not.Null, $"allocation declined: {reason}");
  }

  [Test]
  public void Schedule_GivenFourByteConstantMemsetOn386Balanced_ThenUsesOneDwordImmediateStore() {
    var cost = new TargetCost(CpuTier.I80386, CostObjective.Balanced);
    var target = new SelectionTarget(CpuLevel: 386, Optimize: true);
    var fn = MemsetFunction(4, 0x5a);
    Assert.That(MemoryRoutineSpecialization.Run(fn, cost), Is.EqualTo(1));

    var machine = SelectAndSchedule(fn, target);

    var store = machine.AllInstructions.SingleOrDefault(instruction => instruction.Opcode == MOpcode.Mov
      && instruction.Operands is [var destination, MOperand.Immediate { Value: 0x5a5a5a5a }]
      && OperandSize(destination) == MRegSize.Dword);
    Assert.That(store, Is.Not.Null,
      "DWORD legality belongs to the 386 target, not to the selector's separate SPEED residency policy");
  }

  [Test]
  public void MachineCombiner_GivenAWordPairWithAnotherUse_ThenDoesNotWidenTheCopy() {
    var low = MReg.Virtual(0);
    var high = MReg.Virtual(1);
    var extra = MReg.Virtual(2);
    var function = new X86MachineFunction("shared") { VirtualRegisterCount = 3 };
    var block = new MBlock("entry");
    var sourceLow = new MOperand.DataCell("source", 0, MRegSize.Word);
    var sourceHigh = new MOperand.DataCell("source", 2, MRegSize.Word);
    var targetLow = new MOperand.DataCell("target", 0, MRegSize.Word);
    var targetHigh = new MOperand.DataCell("target", 2, MRegSize.Word);
    block.Instructions.Add(Move(new MOperand.Register(low), sourceLow, write: true, read: false));
    block.Instructions.Add(Move(new MOperand.Register(high), sourceHigh, write: true, read: false));
    block.Instructions.Add(Move(targetLow, new MOperand.Register(low), write: false, read: true));
    block.Instructions.Add(Move(targetHigh, new MOperand.Register(high), write: false, read: true));
    block.Instructions.Add(Move(new MOperand.Register(extra), new MOperand.Register(low), write: true, read: true));
    function.Blocks.Add(block);

    Assert.That(MachineCombiner.Run(function, new SelectionTarget(CpuLevel: 386, Optimize: true)), Is.Zero);
    Assert.That(function.AllInstructions.SelectMany(instruction => instruction.Operands).Any(IsDwordOperand), Is.False,
      "the widening is only valid for the private load-to-store transfer value");
  }

  [TestCase(CpuTier.I8086, 86, 8, 4)]
  [TestCase(CpuTier.I80286, 286, 10, 5)]
  [TestCase(CpuTier.I80386, 386, 20, 5)]
  [TestCase(CpuTier.I80486, 486, 28, 7)]
  [TestCase(CpuTier.P6, 686, 36, 9)]
  public void Select_GivenWholeUnitCopyAboveScalarBudget_ThenPassesAUnitCount(
      CpuTier tier, int cpu, int bytes, int units) {
    var fn = MemcpyFunction(bytes);
    var cost = new TargetCost(tier, CostObjective.Speed);
    Assert.That(MemoryRoutineSpecialization.Run(fn, cost), Is.Zero);
    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: true, Cost: cost, CpuLevel: cpu);

    AssertRuntimeCount(fn, target, "rt_memcpy_units", units);
  }

  [TestCase(CpuTier.I8086, 86, 10, 5)]
  [TestCase(CpuTier.I80386, 386, 36, 9)]
  [TestCase(CpuTier.P6, 686, 68, 17)]
  public void Select_GivenWholeUnitFillAboveScalarBudget_ThenPassesAUnitCount(
      CpuTier tier, int cpu, int bytes, int units) {
    var fn = MemsetFunction(bytes, 0xd7);
    var cost = new TargetCost(tier, CostObjective.Speed);
    Assert.That(MemoryRoutineSpecialization.Run(fn, cost), Is.Zero);
    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: true, Cost: cost, CpuLevel: cpu);

    AssertRuntimeCount(fn, target, "rt_memset_units", units);
  }

  [TestCase(16, true, CostObjective.Speed, false)]
  [TestCase(17, true, CostObjective.Speed, false)]
  [TestCase(132, true, CostObjective.Speed, false)]
  [TestCase(20, false, CostObjective.Speed, false)]
  [TestCase(20, true, CostObjective.Size, false)]
  [TestCase(20, true, CostObjective.Speed, true)]
  public void Select_GivenCopyOutsideTheWholeUnitPolicy_ThenKeepsTheByteCount(
      int bytes, bool optimize, CostObjective objective, bool isVolatile) {
    var fn = MemcpyFunction(bytes, isVolatile);
    var cost = new TargetCost(CpuTier.I80386, objective);
    var target = new SelectionTarget(Optimize: optimize, OptimizeSpeed: objective == CostObjective.Speed,
      OptimizeSize: objective == CostObjective.Size, Cost: cost, CpuLevel: 386);

    AssertRuntimeCount(fn, target, "rt_memcpy", bytes);
  }

  [Test]
  public void LateSpecialization_GivenAnUnobservedLocalAggregateCopy_ThenScalarReplacementWins() {
    var fn = MemcpyFunction(20);
    var cost = new TargetCost(CpuTier.I80386, CostObjective.Speed);

    MemoryRoutineSpecialization.RunLate(fn, cost);

    Assert.That(fn.AllInstructions.OfType<IrCall>(), Is.Empty);
    Assert.That(fn.AllInstructions.OfType<IrStore>(), Is.Empty);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(86, 2)]
  [TestCase(386, 4)]
  public void Execute_GivenCountedCopyAndFill_ThenOnlyTheRequestedBytesChange(int cpu, int width) {
    var asm = new Assembler();
    var runtime = new DosRuntime {
      EnableTargetOptimizations = true,
      Target = new RuntimeTarget(cpu, cpu == 386 ? RuntimeCpuFeatures.GeneralPurpose32 : RuntimeCpuFeatures.None),
    };
    const int source = 0x4001;
    const int destination = 0x4101;
    const int fill = 0x4201;
    const int bytes = 12;
    const int marker = 0x69;
    for (var i = -1; i <= bytes; ++i) {
      asm.Mov(Mem.Byte(source + i), (Imm)(i + 17));
      asm.Mov(Mem.Byte(destination + i), (Imm)marker);
      asm.Mov(Mem.Byte(fill + i), (Imm)marker);
    }
    asm.Mov(Reg.AX, (Imm)0x0200);
    asm.Mov(Reg.ES, Reg.AX);
    asm.Mov(Reg.BX, Reg.DS);
    asm.Mov(Reg.DX, Reg.DS);
    asm.Mov(Reg.SI, (Imm)source);
    asm.Mov(Reg.DI, (Imm)destination);
    asm.Mov(Reg.CX, (Imm)(bytes / width));
    asm.Call(asm.Lbl("rt_memcpy_units"));
    asm.Mov(Reg.BX, Reg.DS);
    asm.Mov(Reg.DI, (Imm)fill);
    asm.Mov(Reg.AX, (Imm)0x12d7);
    asm.Mov(Reg.CX, (Imm)(bytes / width));
    asm.Call(asm.Lbl("rt_memset_units"));
    var fail = asm.DefineLabel();
    asm.Mov(Reg.AX, Reg.ES);
    asm.Cmp(Reg.AX, (Imm)0x0200);
    asm.J(Condition.NotEqual, fail);
    asm.Mov(Reg.AX, Reg.DS);
    asm.Cmp(Reg.AX, (Imm)0x0100);
    asm.J(Condition.NotEqual, fail);
    asm.Mov(Reg.AX, (Imm)0x4c00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4c01);
    asm.Int(0x21);

    runtime.EmitProcedures(asm, section => section == "memory_units");
    var execution = Cpu8086.Run(asm.ToArray());
    Assert.Multiple(() => {
      Assert.That(execution.ExitCode, Is.Zero, "both segment registers must survive");
      Assert.That(Enumerable.Range(-1, bytes + 2).Select(i => execution.MemoryAt(0x0100, destination + i)),
        Is.EqualTo(new byte[] { marker, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, marker }));
      Assert.That(Enumerable.Range(-1, bytes + 2).Select(i => execution.MemoryAt(0x0100, fill + i)),
        Is.EqualTo(new byte[] { marker, 0xd7, 0xd7, 0xd7, 0xd7, 0xd7, 0xd7, 0xd7, 0xd7, 0xd7, 0xd7, 0xd7, 0xd7, marker }));
    });
  }

  private static void AssertRuntimeCount(IrFunction fn, SelectionTarget target, string label, int count) {
    var machine = InstructionSelector.TrySelect(fn, out var reason, target);
    Assert.That(machine, Is.Not.Null, reason);
    var instructions = machine!.AllInstructions.ToList();
    Assert.That(instructions, Has.Some.Matches<MInstr>(instruction => instruction.Opcode == MOpcode.Call
      && instruction.Operands is [MOperand.LabelRef reference] && reference.Name == label));
    Assert.That(instructions, Has.Some.Matches<MInstr>(instruction => instruction.Opcode == MOpcode.Mov
      && instruction.Operands is [MOperand.Register register, MOperand.Immediate immediate]
      && register.Reg == MReg.Physical_(Reg.CX, MRegSize.Word) && immediate.Value == count));
  }

  private static X86MachineFunction SelectAndSchedule(IrFunction fn, SelectionTarget target) {
    var machine = InstructionSelector.TrySelect(fn, out var reason, target);
    Assert.That(machine, Is.Not.Null, $"selection declined: {reason}");
    MachineScheduler.Schedule(machine!, target);
    return machine!;
  }

  private static IrFunction MemcpyFunction(int size, bool isVolatile = false) {
    var memcpy = new IrFunction("llvm.memcpy.p0.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    var fn = new IrFunction("copy", IrType.Void);
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var source = entry.Append(new IrAlloca(IrType.I8) { Count = size });
    var target = entry.Append(new IrAlloca(IrType.I8) { Count = size });
    entry.Append(new IrCall(IrType.Void, memcpy, [target, source,
      new IrConstantInt(IrType.I32, size), new IrConstantInt(IrType.I1, isVolatile ? 1 : 0)]));
    entry.Append(new IrRet());
    return fn;
  }

  private static IrFunction MemsetFunction(int size, byte fill) {
    var memset = new IrFunction("llvm.memset.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I8, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    var fn = new IrFunction("fill", IrType.Void);
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var target = entry.Append(new IrAlloca(IrType.I8) { Count = size });
    entry.Append(new IrCall(IrType.Void, memset, [target, new IrConstantInt(IrType.I8, fill),
      new IrConstantInt(IrType.I32, size), new IrConstantInt(IrType.I1, 0)]));
    entry.Append(new IrRet());
    return fn;
  }

  private static MInstr Move(MOperand destination, MOperand source, bool write, bool read)
    => new(MOpcode.Mov, [destination, source], new MInstrEffect(
      WrittenRegs: write && destination is MOperand.Register ? [0] : [],
      ReadRegs: read && source is MOperand.Register ? [1] : [],
      ReadsFlags: false, WritesFlags: false,
      ReadsMemory: source.IsMemoryAccess(), WritesMemory: destination.IsMemoryAccess()));

  private static bool IsDwordOperand(MOperand operand) => operand switch {
    MOperand.Register { Reg.Size: MRegSize.Dword } => true,
    _ => OperandSize(operand) == MRegSize.Dword,
  };

  private static MRegSize? OperandSize(MOperand operand) => operand switch {
    MOperand.Memory memory => memory.Size,
    MOperand.StackSlot stack => stack.Size,
    MOperand.DataCell data => data.Size,
    MOperand.ParamCell parameter => parameter.Size,
    _ => null,
  };
}
