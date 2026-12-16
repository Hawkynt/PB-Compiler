using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// O0058's 386-only whole-register representation for LONG/DWORD values. The public stack ABI remains
/// two words; only an optimized SPEED selection may keep an incoming 32-bit value whole in MIR and
/// carry that representation through a loop recurrence.
/// </summary>
[TestFixture]
public sealed class O0058RegisterAllocationTests {

  private static readonly SelectionTarget _speed386 = new(CpuLevel: 386, Optimize: true, OptimizeSpeed: true);

  [Test]
  public void Select_GivenLongParameter_When386Speed_ThenLoadsOneDwordVirtualRegister() {
    var fn = IdentityFunction();

    var machine = InstructionSelector.TrySelect(fn, out var reason, _speed386);

    Assert.That(machine, Is.Not.Null, $"selection declined: {reason}");
    var incoming = machine!.ArgumentLoads.Where(load => load.ArgumentIndex == 0).ToList();
    Assert.That(incoming, Has.Count.EqualTo(1), "O0058 keeps the incoming LONG whole under 386 SPEED");
    var virtualId = incoming[0].VirtualId;
    Assert.That(machine.AllInstructions
      .SelectMany(instruction => instruction.Operands)
      .OfType<MOperand.Register>()
      .Any(operand => operand.Reg.IsVirtual && operand.Reg.VirtualId == virtualId
        && operand.Reg.Size == MRegSize.Dword), Is.True,
      "the one prologue load must feed a dword vreg, not the low half of a hidden pair");
  }

  [TestCase(86, true, true, TestName = "Select_Given8086SpeedLongParameter_ThenKeepsWordPair")]
  [TestCase(386, false, true, TestName = "Select_Given386OptimizeOffLongParameter_ThenKeepsWordPair")]
  [TestCase(386, true, false, TestName = "Select_Given386WithoutSpeedLongParameter_ThenKeepsWordPair")]
  public void Select_GivenTargetOutside386Speed_WhenLongParameter_ThenKeepsTwoWordLoads(
      int cpu, bool optimize, bool optimizeSpeed) {
    var fn = IdentityFunction();
    var target = new SelectionTarget(CpuLevel: cpu, Optimize: optimize, OptimizeSpeed: optimizeSpeed);

    var machine = InstructionSelector.TrySelect(fn, out var reason, target);

    Assert.That(machine, Is.Not.Null, $"selection declined: {reason}");
    var incoming = machine!.ArgumentLoads.Where(load => load.ArgumentIndex == 0).ToList();
    Assert.That(incoming, Has.Count.EqualTo(2));
    Assert.That(incoming.Select(load => load.ByteDelta), Is.EquivalentTo(new[] { 0, 2 }));
    Assert.That(machine.AllInstructions
      .SelectMany(instruction => instruction.Operands)
      .OfType<MOperand.Register>()
      .Any(operand => operand.Reg.IsVirtual && incoming.Any(load => load.VirtualId == operand.Reg.VirtualId)
        && operand.Reg.Size == MRegSize.Dword), Is.False);
  }

  [Test]
  public void Select_GivenLongRecurrenceUsingLongParameter_When386Speed_ThenArgumentRemainsNativeLeaf() {
    var step = new IrArgument(IrType.I32, 0);
    var fn = new IrFunction("F", IrType.I32, [step]);
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");

    new IrBuilder(entry).Br(head);
    var loop = new IrBuilder(head);
    var accumulator = loop.Phi(IrType.I32);
    loop.CondBr(loop.Cmp(IrCmpPred.Slt, accumulator, IrBuilder.ConstI32(4)), body, exit);

    var latch = new IrBuilder(body);
    var next = latch.Add(accumulator, step);
    latch.Br(head);
    accumulator.AddIncoming(IrBuilder.ConstI32(0), entry);
    accumulator.AddIncoming(next, body);
    new IrBuilder(exit).Ret(accumulator);

    var machine = InstructionSelector.TrySelect(fn, out var reason, _speed386);

    Assert.That(machine, Is.Not.Null, $"selection declined: {reason}");
    var argument = machine!.ArgumentLoads.Single(load => load.ArgumentIndex == 0);
    var add = machine.AllInstructions.Single(instruction => instruction.Opcode == MOpcode.Add
      && instruction.Operands[0] is MOperand.Register { Reg.Size: MRegSize.Dword });
    Assert.Multiple(() => {
      Assert.That(add.Operands[1] is MOperand.Register { Reg: var register }
        && register.IsVirtual && register.VirtualId == argument.VirtualId && register.Size == MRegSize.Dword,
        Is.True, "the parameter is a native dword leaf of the recurrence rather than forcing ADD/ADC pairs");
      Assert.That(machine.AllInstructions.Any(instruction => instruction.Opcode == MOpcode.Adc), Is.False);
      Assert.That(machine.AllInstructions.Any(instruction => instruction.Operands
        .OfType<MOperand.Register>()
        .Any(operand => operand.Reg.IsVirtual && operand.Reg.Size == MRegSize.Dword)), Is.True);
    });

    MachineScheduler.Schedule(machine);
    var allocation = LinearScanAllocator.Allocate(machine, _speed386, out var allocationReason);
    Assert.That(allocation, Is.Not.Null, $"allocation declined: {allocationReason}");
  }

  [Test]
  public void Select_GivenNativeLongParameterConsumedByPairAbi_When386Speed_ThenBridgesLosslesslyThroughDwordCell() {
    var fn = IdentityFunction();

    var machine = InstructionSelector.TrySelect(fn, out var reason, _speed386);

    Assert.That(machine, Is.Not.Null, $"selection declined: {reason}");
    var incoming = machine!.ArgumentLoads.Single(load => load.ArgumentIndex == 0);
    Assert.That(machine.StackSlots, Does.Contain(4), "the pair-only return ABI needs one four-byte bridge cell");
    Assert.That(machine.AllInstructions.Any(instruction => instruction.Opcode == MOpcode.Mov
      && instruction.Operands[0] is MOperand.StackSlot { Size: MRegSize.Dword }
      && instruction.Operands[1] is MOperand.Register { Reg: var source }
      && source.IsVirtual && source.VirtualId == incoming.VirtualId && source.Size == MRegSize.Dword), Is.True,
      "the whole parameter is stored before its low/high words are consumed by DX:AX return staging");
  }

  [TestCase(386, true, true, true)]
  [TestCase(486, true, true, true)]
  [TestCase(86, true, true, false)]
  [TestCase(386, false, true, false)]
  [TestCase(386, true, false, false)]
  public void Select_GivenTwoLongArrayRecurrences_WhenTargetSelected_ThenUsesExpectedWidth(
      int cpu, bool optimize, bool speed, bool native) {
    var fn = new IrFunction("F", IrType.I32, []);
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var array = new IrGlobalVariable("g.a", IrType.I32) { Count = 4 };
    new IrBuilder(entry).Br(head);
    var loop = new IrBuilder(head);
    var counter = loop.Phi(IrType.I16);
    var sum = loop.Phi(IrType.I32);
    var xor = loop.Phi(IrType.I32);
    loop.CondBr(loop.Cmp(IrCmpPred.Slt, counter, IrBuilder.ConstInt(IrType.I16, 4)), body, exit);
    var latch = new IrBuilder(body);
    var element = latch.Load(IrType.I32, latch.Gep(array, counter, IrType.I32));
    var nextSum = latch.Add(sum, element);
    var nextXor = latch.Xor(xor, element);
    var nextCounter = latch.Add(counter, IrBuilder.ConstInt(IrType.I16, 1));
    latch.Br(head);
    counter.AddIncoming(IrBuilder.ConstInt(IrType.I16, 0), entry);
    counter.AddIncoming(nextCounter, body);
    sum.AddIncoming(IrBuilder.ConstI32(0), entry);
    sum.AddIncoming(nextSum, body);
    xor.AddIncoming(IrBuilder.ConstI32(0), entry);
    xor.AddIncoming(nextXor, body);
    var finish = new IrBuilder(exit);
    finish.Ret(finish.Add(sum, xor));

    var target = new SelectionTarget(CpuLevel: cpu, Optimize: optimize, OptimizeSpeed: speed);
    var machine = InstructionSelector.TrySelect(fn, out var reason, target);

    Assert.That(machine, Is.Not.Null, $"selection declined: {reason}");
    var instructions = machine!.AllInstructions.ToList();
    Assert.Multiple(() => {
      Assert.That(instructions.Any(instruction => instruction.Opcode == MOpcode.Mov
        && instruction.Operands is [MOperand.Register { Reg.Size: MRegSize.Dword }, MOperand.Memory]),
        Is.EqualTo(native), "the array element is captured at its load");
      Assert.That(instructions.Any(instruction => instruction.Opcode == MOpcode.Xor
        && instruction.Operands[0] is MOperand.Register { Reg.Size: MRegSize.Dword }),
        Is.EqualTo(native));
      Assert.That(instructions.Any(instruction => instruction.Opcode == MOpcode.Adc),
        Is.EqualTo(!native));
    });

    MachineScheduler.Schedule(machine);
    var allocation = LinearScanAllocator.Allocate(machine, target, out var allocationReason);
    Assert.That(allocation, Is.Not.Null, $"allocation declined: {allocationReason}");
  }

  [Test]
  public void Select_GivenNativeArgumentEnteringPairPhi_ThenBridgeIsInPredecessor() {
    var argument = new IrArgument(IrType.I32, 0);
    var flag = new IrArgument(IrType.I16, 1);
    var fn = new IrFunction("F", IrType.I32, [argument, flag]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var branch = new IrBuilder(entry);
    branch.CondBr(branch.Cmp(IrCmpPred.Eq, flag, IrBuilder.ConstInt(IrType.I16, 0)), left, right);
    new IrBuilder(left).Br(join);
    new IrBuilder(right).Br(join);
    var finish = new IrBuilder(join);
    var phi = finish.Phi(IrType.I32);
    phi.AddIncoming(argument, left);
    phi.AddIncoming(IrBuilder.ConstI32(0), right);
    finish.Ret(phi);

    var machine = InstructionSelector.TrySelect(fn, out var reason, _speed386);

    Assert.That(machine, Is.Not.Null, $"selection declined: {reason}");
    var predecessor = machine!.Blocks.Single(block => block.Label == "left");
    var instructions = predecessor.Instructions;
    var bridge = instructions.FindIndex(instruction => instruction.Opcode == MOpcode.Mov
      && instruction.Operands[0] is MOperand.StackSlot { Size: MRegSize.Dword });
    Assert.That(bridge, Is.GreaterThanOrEqualTo(0));
    var end = instructions.FindIndex(instruction => instruction.IsTerminator);
    // Selection's branch cleanup may turn the jump into a fallthrough.
    if (end < 0) {
      Assert.That(machine.Blocks[machine.Blocks.IndexOf(predecessor) + 1].Label, Is.EqualTo("join"));
      end = instructions.Count;
    }
    Assert.That(predecessor.Successors, Does.Contain("join"));
    Assert.That(bridge + 2, Is.LessThan(end), "both word reloads must precede the outgoing edge");
    var cell = (MOperand.StackSlot)instructions[bridge].Operands[0];
    Assert.That(instructions.Skip(bridge + 1).Take(end - bridge - 1)
      .Where(instruction => instruction.Opcode == MOpcode.Mov
        && instruction.Operands[1] is MOperand.StackSlot source && source.Index == cell.Index)
      .Select(instruction => ((MOperand.StackSlot)instruction.Operands[1]).Disp),
      Is.EquivalentTo(new[] { 0, 2 }));
  }

  [TestCase(true, false)]
  [TestCase(false, true)]
  public void Select_GivenOpaqueControlFlow_When386Speed_ThenRetainsPairRepresentation(
      bool hasErrorHandler, bool hasInlineAsm) {
    var fn = IdentityFunction();
    fn.HasErrorHandler = hasErrorHandler;
    fn.HasInlineAsm = hasInlineAsm;

    var machine = InstructionSelector.TrySelect(fn, out var reason, _speed386);

    Assert.That(machine, Is.Not.Null, reason);
    Assert.That(machine!.ArgumentLoads, Has.Count.EqualTo(2));
  }

  [Test]
  public void Select_GivenUnknownPointerLoad_When386Speed_ThenRecurrenceRemainsPair() {
    var pointer = new IrArgument(IrType.Ptr, 0);
    var fn = new IrFunction("F", IrType.I32, [pointer]);
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    new IrBuilder(entry).Br(head);
    var loop = new IrBuilder(head);
    var sum = loop.Phi(IrType.I32);
    loop.CondBr(loop.Cmp(IrCmpPred.Slt, sum, IrBuilder.ConstI32(4)), body, exit);
    var latch = new IrBuilder(body);
    var element = latch.Load(IrType.I32, latch.Gep(pointer, IrBuilder.ConstI32(0)));
    var next = latch.Add(sum, element);
    latch.Br(head);
    sum.AddIncoming(IrBuilder.ConstI32(0), entry);
    sum.AddIncoming(next, body);
    new IrBuilder(exit).Ret(sum);

    var machine = InstructionSelector.TrySelect(fn, out var reason, _speed386);

    Assert.That(machine, Is.Not.Null, reason);
    Assert.That(machine!.AllInstructions.Any(instruction => instruction.Opcode == MOpcode.Adc), Is.True);
    Assert.That(machine.AllInstructions.SelectMany(instruction => instruction.Operands)
      .OfType<MOperand.Register>().Any(operand => operand.Reg.Size == MRegSize.Dword), Is.False);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Select_GivenNativeLongOffset_WhenAddressingNearArray_ThenUsesWordAddress(bool typedIndex) {
    var offset = new IrArgument(IrType.I32, 0);
    var fn = new IrFunction("F", IrType.I16, [offset]);
    var entry = new IrBuilder(fn.CreateBlock("entry"));
    var array = new IrGlobalVariable("g.a", IrType.I16) { Count = 16 };
    var address = typedIndex
      ? entry.Gep(array, offset, IrType.I16)
      : entry.Gep(array, offset);
    entry.Ret(entry.Load(IrType.I16, address));

    var machine = InstructionSelector.TrySelect(fn, out var reason, _speed386);

    Assert.That(machine, Is.Not.Null, reason);
    var instructions = machine!.AllInstructions.ToList();
    Assert.That(instructions.Where(instruction => instruction.Opcode is MOpcode.Mov or MOpcode.Add
        && instruction.Operands is [MOperand.Register { Reg.Size: MRegSize.Word }, MOperand.Register])
      .All(instruction => ((MOperand.Register)instruction.Operands[1]).Reg.Size == MRegSize.Word), Is.True,
      "16-bit near address arithmetic consumes only the low word of a native LONG");
    MachineScheduler.Schedule(machine);
    Assert.That(LinearScanAllocator.Allocate(machine, _speed386, out reason), Is.Not.Null, reason);
  }

  [Test]
  public void Select_GivenSteppedArrayPointer_When386Speed_ThenRecurrenceStaysNative() {
    var fn = new IrFunction("F", IrType.I32, []);
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var array = new IrGlobalVariable("g.a", IrType.I32) { Count = 4 };
    var start = new IrBuilder(entry);
    var first = start.Gep(array, IrBuilder.ConstInt(IrType.I16, 0));
    start.Br(head);
    var loop = new IrBuilder(head);
    var address = loop.Phi(IrType.Ptr);
    var sum = loop.Phi(IrType.I32);
    loop.CondBr(loop.Cmp(IrCmpPred.Slt, sum, IrBuilder.ConstI32(4)), body, exit);
    var latch = new IrBuilder(body);
    var element = latch.Load(IrType.I32, address);
    var next = latch.Add(sum, element);
    var nextAddress = latch.Gep(address, IrBuilder.ConstInt(IrType.I16, 4));
    latch.Br(head);
    sum.AddIncoming(IrBuilder.ConstI32(0), entry);
    sum.AddIncoming(next, body);
    address.AddIncoming(first, entry);
    address.AddIncoming(nextAddress, body);
    new IrBuilder(exit).Ret(sum);

    var machine = InstructionSelector.TrySelect(fn, out var reason, _speed386);

    Assert.That(machine, Is.Not.Null, reason);
    var instructions = machine!.AllInstructions.ToList();
    var trace = string.Join(Environment.NewLine, instructions);
    // Peephole can fold the single-use load into ADD dword, [pointer]. Both encodings
    // read the element once at full width; requiring MOV would reject the better one.
    Assert.Multiple(() => {
      Assert.That(instructions.Count(instruction => instruction.Opcode is MOpcode.Mov or MOpcode.Add
        && instruction.Operands is [MOperand.Register { Reg.Size: MRegSize.Dword },
          MOperand.Memory { Size: MRegSize.Dword }]), Is.EqualTo(1), trace);
      Assert.That(instructions.Any(instruction => instruction.Opcode == MOpcode.Add
        && instruction.Operands[0] is MOperand.Register { Reg.Size: MRegSize.Dword }), Is.True, trace);
      Assert.That(instructions.Any(instruction => instruction.Opcode == MOpcode.Adc), Is.False, trace);
    });
    MachineScheduler.Schedule(machine);
    Assert.That(LinearScanAllocator.Allocate(machine, _speed386, out reason), Is.Not.Null, reason);
  }

  private static IrFunction IdentityFunction() {
    var argument = new IrArgument(IrType.I32, 0);
    var fn = new IrFunction("F", IrType.I32, [argument]);
    var entry = fn.CreateBlock("entry");
    new IrBuilder(entry).Ret(argument);
    return fn;
  }
}
