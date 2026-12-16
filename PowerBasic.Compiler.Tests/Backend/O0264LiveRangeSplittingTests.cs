using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0264LiveRangeSplittingTests {

  private static readonly SelectionTarget _target = new(Optimize: true, OptimizeSpeed: true, CpuLevel: 386);

  [TestCase(MOpcode.Call, MRegSize.Word, 2)]
  [TestCase(MOpcode.CallFar, MRegSize.Dword, 4)]
  public void Allocate_GivenRepeatedUsesAcrossCall_ThenOneSaveAndOneReload(
      MOpcode call, MRegSize size, int bytes) {
    var function = CreateFunction(call, size, bytes);
    var allocation = LinearScanAllocator.Allocate(function, _target, out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    var instructions = function.Blocks[0].Instructions;
    var at = instructions.FindIndex(i => i.Opcode == call);
    var before = instructions.Take(at).ToList();
    var after = instructions.Skip(at + 1).ToList();
    Assert.That(function.StackSlots, Is.EqualTo(new[] { bytes, bytes, bytes, bytes }));
    Assert.That(before.Count(i => IsStore(i, 3)), Is.EqualTo(1));
    Assert.That(after.Count(i => IsLoad(i, 3)), Is.EqualTo(1));
    var resident = ((MOperand.Register)after.Single(i => IsLoad(i, 3)).Operands[0]).Reg;
    Assert.That(after.Where(i => IsStore(i, 1) || IsStore(i, 2))
      .Select(i => ((MOperand.Register)i.Operands[1]).Reg), Is.EqualTo(new[] { resident, resident }));
    Assert.That(resident.Size, Is.EqualTo(size));
    Assert.That(allocation!.ContainsKey(resident.VirtualId), Is.True);
  }

  [TestCase(286, true)]
  [TestCase(386, false)]
  public void Allocate_GivenTargetOutsideOptimization_ThenUsesExistingSpiller(int cpu, bool optimize) {
    var function = CreateFunction(MOpcode.Call, MRegSize.Word, 2);
    var allocation = LinearScanAllocator.Allocate(function,
      new SelectionTarget(Optimize: optimize, OptimizeSpeed: true, CpuLevel: cpu), out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    AssertExistingSpillShape(function);
  }

  [Test]
  public void Allocate_GivenLoopCarriedValue_ThenUsesOneCellAtBackEdgeAndCall() {
    var value = MReg.Virtual(0);
    var function = new X86MachineFunction("Loop") { VirtualRegisterCount = 1 };
    function.StackSlots.AddRange([2, 2, 2]);
    var entry = new MBlock("entry");
    entry.Instructions.Add(Load(value, 0));
    entry.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef("loop")], MInstrEffect.None));
    entry.Successors.Add("loop");
    var loop = new MBlock("loop");
    loop.Instructions.Add(Update(value));
    loop.Instructions.Add(Call(MOpcode.Call));
    loop.Instructions.Add(Store(1, value));
    loop.Instructions.Add(Store(2, value));
    loop.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef("loop")], MInstrEffect.None));
    loop.Successors.Add("loop");
    function.Blocks.AddRange([entry, loop]);

    var allocation = LinearScanAllocator.Allocate(function, _target, out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(function.StackSlots, Is.EqualTo(new[] { 2, 2, 2, 2 }));
    Assert.That(function.Blocks[0].Instructions.Count(i => IsStore(i, 3)), Is.EqualTo(1));
    Assert.That(function.Blocks[1].Instructions.Count(i => IsStore(i, 3)), Is.EqualTo(1));
    Assert.That(function.Blocks[1].Instructions.Count(i => IsLoad(i, 3)), Is.EqualTo(2));
  }

  [Test]
  public void Allocate_GivenValueDeadAtCall_ThenDoesNotCreateSpillCell() {
    var function = CreateFunction(MOpcode.Call, MRegSize.Word, 2);
    var instructions = function.Blocks[0].Instructions;
    var call = instructions[2];
    instructions.RemoveAt(2);
    instructions.Insert(instructions.Count - 1, call);

    var allocation = LinearScanAllocator.Allocate(function, _target, out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(function.StackSlots, Has.Count.EqualTo(3));
  }

  [Test]
  public void Allocate_GivenErrorHandler_ThenRetainsExistingSpillingPolicy() {
    var function = CreateFunction(MOpcode.Call, MRegSize.Word, 2);
    function.HasOpaqueControlFlow = true;

    var allocation = LinearScanAllocator.Allocate(function, _target, out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(function.HasOpaqueControlFlow, Is.True);
    AssertExistingSpillShape(function);
  }

  [Test]
  public void Allocate_GivenTwoCallsWithoutInterveningWrite_ThenDoesNotSaveAgain() {
    var function = CreateFunction(MOpcode.Call, MRegSize.Word, 2);
    function.Blocks[0].Instructions.Insert(4, Call(MOpcode.Call));

    var allocation = LinearScanAllocator.Allocate(function, _target, out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(function.AllInstructions.Count(i => IsStore(i, 3)), Is.EqualTo(1));
    Assert.That(function.AllInstructions.Count(i => IsLoad(i, 3)), Is.EqualTo(2));
  }

  [Test]
  public void Allocate_GivenImmutableArgumentAcrossCall_ThenReusesItsIncomingCell() {
    var value = MReg.Virtual(0);
    var function = new X86MachineFunction("F") { VirtualRegisterCount = 1, HasArgumentPlan = true };
    function.ArgumentLoads.Add((0, 0, 0));
    function.StackSlots.AddRange([2, 2]);
    var block = new MBlock("entry");
    block.Instructions.AddRange([
      Store(0, value), Call(MOpcode.Call), Store(0, value), Store(1, value),
      new MInstr(MOpcode.Ret, [], MInstrEffect.None),
    ]);
    function.Blocks.Add(block);

    var allocation = LinearScanAllocator.Allocate(function, _target, out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(function.ArgumentLoads, Is.Empty);
    Assert.That(function.StackSlots, Is.EqualTo(new[] { 2, 2 }));
    Assert.That(function.AllInstructions.Count(i => i.Opcode == MOpcode.Mov
      && i.Operands[1] is MOperand.ParamCell), Is.EqualTo(2));
  }

  [TestCase(Dialect.Pb30)]
  [TestCase(Dialect.Pb32)]
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  [Category("Slow")]
  public void Execute_GivenLoopWithCalls_WhenOptimizedAndFaithful_ThenIdenticalOutput(Dialect dialect) {
    const string source = """
      $CPU 80386
      DIM i%, acc&
      FOR i% = 1 TO 5
        acc& = acc& + i%
        PRINT i%; acc&
        PRINT acc&; i%
      NEXT i%
      PRINT acc&
      END
      """;
    var faithful = DosBoxRunner.Run(Compile(source, dialect, false));
    var optimized = DosBoxRunner.Run(Compile(source, dialect, true));
    Assert.That(optimized, Is.EqualTo(faithful));
  }

  private static byte[] Compile(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return image;
  }

  private static void AssertExistingSpillShape(X86MachineFunction function) {
    var instructions = function.Blocks[0].Instructions;
    var at = instructions.FindIndex(i => i.Opcode == MOpcode.Call);
    var before = instructions.Take(at).ToList();
    var after = instructions.Skip(at + 1).ToList();
    Assert.That(function.StackSlots, Is.EqualTo(new[] { 2, 2, 2, 2 }));
    // The existing spiller saves each definition, including the read-modify-write ADD,
    // which must reload the previous definition before it can update the spill cell.
    Assert.That(before.Count(i => IsStore(i, 3)), Is.EqualTo(2));
    Assert.That(before.Count(i => IsLoad(i, 3)), Is.EqualTo(1));
    Assert.That(after.Count(i => IsLoad(i, 3)), Is.EqualTo(2));
    var reloads = after.Where(i => IsLoad(i, 3))
      .Select(i => ((MOperand.Register)i.Operands[0]).Reg).ToArray();
    Assert.That(reloads.Select(r => r.VirtualId), Is.Unique);
    Assert.That(after.Where(i => IsStore(i, 1) || IsStore(i, 2))
      .Select(i => ((MOperand.Register)i.Operands[1]).Reg), Is.EqualTo(reloads));
  }

  private static X86MachineFunction CreateFunction(MOpcode call, MRegSize size, int bytes) {
    var value = MReg.Virtual(0, size);
    var function = new X86MachineFunction("F") { VirtualRegisterCount = 1 };
    function.StackSlots.AddRange([bytes, bytes, bytes]);
    var block = new MBlock("entry");
    block.Instructions.AddRange([
      Load(value, 0), Update(value), Call(call), Store(1, value), Store(2, value),
      new MInstr(MOpcode.Ret, [], MInstrEffect.None),
    ]);
    function.Blocks.Add(block);
    return function;
  }

  private static MInstr Load(MReg value, int slot) => new(MOpcode.Mov,
    [new MOperand.Register(value), new MOperand.StackSlot(slot, value.Size)],
    new MInstrEffect([0], [], false, false, true, false));

  private static MInstr Store(int slot, MReg value) => new(MOpcode.Mov,
    [new MOperand.StackSlot(slot, value.Size), new MOperand.Register(value)],
    new MInstrEffect([], [1], false, false, false, true));

  private static MInstr Update(MReg value) => new(MOpcode.Add,
    [new MOperand.Register(value), new MOperand.Immediate(1)],
    new MInstrEffect([0], [0], false, true, false, false));

  private static MInstr Call(MOpcode opcode) => new(opcode,
    [opcode == MOpcode.Call ? new MOperand.LabelRef("rt") : new MOperand.StackSlot(0, MRegSize.Dword)],
    MInstrEffect.None, clobbers: [Reg.AX, Reg.BX, Reg.CX, Reg.DX, Reg.SI, Reg.DI]);

  private static bool IsStore(MInstr instruction, int slot)
    => instruction.Opcode == MOpcode.Mov && instruction.Operands[0] is MOperand.StackSlot s && s.Index == slot;

  private static bool IsLoad(MInstr instruction, int slot)
    => instruction.Opcode == MOpcode.Mov && instruction.Operands[1] is MOperand.StackSlot s && s.Index == slot;
}
