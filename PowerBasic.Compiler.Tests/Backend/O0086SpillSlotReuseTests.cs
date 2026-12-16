using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0086SpillSlotReuseTests {

  [TestCase(true, 2)]
  [TestCase(false, 3)]
  public void Emit_GivenDisjointSpills_ThenOnlyOptimizedFrameSharesAWord(bool optimize, int expectedSlots) {
    var (function, block) = Frame(optimize, 2, 2);
    block.Instructions.AddRange([Store(1, 11), Read(1), Store(2, 22), Read(2)]);

    Emit(function);

    Assert.That(function.StackSlots, Has.Count.EqualTo(expectedSlots));
    Assert.That(References(function), Is.EqualTo(optimize ? new[] { 1, 1, 1, 1 } : new[] { 1, 1, 2, 2 }));
    Assert.That(function.StackSlots[0], Is.EqualTo(4), "source storage keeps its original index and size");
  }

  [Test]
  public void Emit_GivenOverlappingSpills_ThenBothCellsSurvive() {
    var (function, block) = Frame(true, 2, 2);
    block.Instructions.AddRange([Store(1, 11), Store(2, 22), Read(1), Read(2)]);

    Emit(function);

    Assert.That(function.StackSlots, Has.Count.EqualTo(3));
    Assert.That(References(function), Is.EqualTo(new[] { 1, 2, 1, 2 }));
  }

  [Test]
  public void Emit_GivenDeadStoreWhileAnotherCellIsLive_ThenItCannotClobberThatCell() {
    var (function, block) = Frame(true, 2, 2);
    block.Instructions.AddRange([Store(1, 11), Store(2, 22), Read(1)]);

    Emit(function);

    // O0065 may delete the dead store outright; any store that survives must use its own cell.
    var live = function.AllInstructions.Single(i => i.Opcode == MOpcode.Push).Operands
      .OfType<MOperand.StackSlot>().Single().Index;
    var dead = function.AllInstructions
      .Where(i => i.Operands is [MOperand.StackSlot, MOperand.Immediate { Value: 22 }])
      .Select(i => ((MOperand.StackSlot)i.Operands[0]).Index);
    Assert.That(dead, Has.None.EqualTo(live));
    Assert.That(function.AllInstructions.Count(i => i.Operands is [MOperand.StackSlot { Index: var index },
      MOperand.Immediate { Value: 11 }] && index == live), Is.EqualTo(1));
  }

  [Test]
  public void Emit_GivenDisjointRangesAcrossBlocks_ThenTheyShare() {
    var (function, entry) = Frame(true, 2, 2);
    var next = new MBlock("next");
    var end = new MBlock("end");
    function.Blocks.AddRange([next, end]);
    entry.Instructions.AddRange([Store(1, 11), Jump("next")]);
    entry.Successors.Add("next");
    next.Instructions.AddRange([Read(1), Store(2, 22), Jump("end")]);
    next.Successors.Add("end");
    end.Instructions.Add(Read(2));

    Emit(function);

    Assert.That(function.StackSlots, Has.Count.EqualTo(2));
    Assert.That(References(function), Is.EqualTo(new[] { 1, 1, 1, 1 }));
  }

  [Test]
  public void Emit_GivenLoopCarriedSpill_ThenLaterStoreCannotOverwriteIt() {
    var (function, entry) = Frame(true, 2, 2);
    var loop = new MBlock("loop");
    function.Blocks.Add(loop);
    entry.Instructions.AddRange([Store(1, 11), Jump("loop")]);
    entry.Successors.Add("loop");
    loop.Instructions.AddRange([Read(1), Store(2, 22), Read(2), Jump("loop")]);
    loop.Successors.Add("loop");

    Emit(function);

    Assert.That(function.StackSlots, Has.Count.EqualTo(3));
  }

  [Test]
  public void Emit_GivenPartialInitialization_ThenEntryLiveCellIsNotRecycled() {
    var (function, block) = Frame(true, 2, 2);
    block.Instructions.AddRange([Store(1, 11), Read(1), Store(2, 22, MRegSize.Byte), Read(2)]);

    Emit(function);

    Assert.That(function.StackSlots, Has.Count.EqualTo(3));
  }

  [Test]
  public void Emit_GivenDifferentCellSizes_ThenWidthsAndStorageArePreserved() {
    var (function, block) = Frame(true, 1, 2);
    block.Instructions.AddRange([Store(1, 11, MRegSize.Byte), Store(2, 22), Read(2)]);

    Emit(function);

    Assert.That(function.StackSlots, Is.EqualTo(new[] { 4, 1, 2 }));
  }

  [Test]
  public void Emit_GivenAddressTakenSpill_ThenFrameIsNotRecolored() {
    var (function, block) = Frame(true, 2, 2);
    block.Instructions.AddRange([Store(1, 11), Read(1), Store(2, 22), Read(2)]);
    block.Instructions.Add(new MInstr(MOpcode.Lea,
      [new MOperand.Register(MReg.Physical_(Reg.BX)), new MOperand.StackSlot(2, MRegSize.Word)],
      new MInstrEffect([0], [], false, false, false, false)));

    Emit(function);

    Assert.That(function.StackSlots, Has.Count.EqualTo(3));
  }

  [TestCase(Reg.BP)]
  [TestCase(Reg.EBP)]
  [TestCase(Reg.SP)]
  [TestCase(Reg.ESP)]
  public void Reuse_GivenRawFrameAddress_ThenLayoutIsUnchanged(Reg frameRegister) {
    var (function, block) = Frame(true, 2, 2);
    block.Instructions.AddRange([Store(1, 11), Read(1), Store(2, 22), Read(2)]);
    block.Instructions.Add(new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(Reg.AX)), new MOperand.Register(MReg.Physical_(frameRegister))],
      new MInstrEffect([0], [1], false, false, false, false)));

    Assert.That(SpillSlotReuse.Run(function), Is.Zero);
    Assert.That(function.StackSlots, Has.Count.EqualTo(3));
  }

  [Test]
  public void Emit_GivenConditionalExitBeforeOverwrite_ThenTakenPathKeepsOriginalValue() {
    var (function, entry) = Frame(true, 2, 2);
    var taken = new MBlock("taken");
    var end = new MBlock("end");
    function.Blocks.AddRange([taken, end]);
    entry.Instructions.AddRange([Store(1, 11), Store(2, 22),
      new MInstr(MOpcode.Jcc, [new MOperand.LabelRef("taken")],
        new MInstrEffect([], [], true, false, false, false), Condition.NotEqual),
      Store(1, 33), Jump("end")]);
    entry.Successors.AddRange(["taken", "end"]);
    taken.Instructions.AddRange([Read(1), Jump("end")]);
    taken.Successors.Add("end");
    end.Instructions.Add(Read(2));

    Emit(function);

    Assert.That(function.StackSlots, Has.Count.EqualTo(3));
  }

  [TestCase(true, 2)]
  [TestCase(false, 3)]
  public void Run_GivenTwoActualSpillsAcrossCalls_ThenCompactedFrameReturnsBothValues(bool optimize,
      int expectedSlots) {
    var (function, block) = Frame(optimize);
    function.VirtualRegisterCount = 2;
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX));
    var first = new MOperand.Register(MReg.Virtual(0));
    var second = new MOperand.Register(MReg.Virtual(1));
    var source = new MOperand.StackSlot(0, MRegSize.Word);
    MInstr Call() => new(MOpcode.Call, [new MOperand.LabelRef("clobber")], MInstrEffect.None,
      clobbers: [Reg.AX, Reg.BX, Reg.CX, Reg.DX, Reg.SI, Reg.DI]);
    block.Instructions.AddRange([
      Move(first, new MOperand.Immediate(11)), Call(), Move(ax, first), Move(source, ax),
      Move(second, new MOperand.Immediate(22)), Call(), Move(ax, second),
      new MInstr(MOpcode.Add, [ax, source], new MInstrEffect([0], [0], false, true, true, false)),
      new MInstr(MOpcode.Ret, [], MInstrEffect.None),
    ]);
    Assert.That(Spiller.SpillOne(function), Is.True);
    Assert.That(Spiller.SpillOne(function), Is.True);
    Assert.That(function.StackSlots, Has.Count.EqualTo(3));

    var asm = new Assembler();
    var callee = asm.DefineLabel("clobber");
    var body = asm.DefineLabel("body");
    var fail = asm.DefineLabel("fail");
    asm.Mov(Reg.SP, (Imm)0x4000);
    asm.Call(body);
    asm.Cmp(Reg.AX, (Imm)33);
    asm.J(Condition.NotEqual, fail);
    asm.Cmp(Reg.SP, (Imm)0x4000);
    asm.J(Condition.NotEqual, fail);
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);
    asm.MarkLabel(callee);
    asm.Mov(Reg.AX, (Imm)0x7FFF);
    asm.Ret();
    asm.MarkLabel(body);
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 0, _ => callee);

    Assert.That(function.StackSlots, Has.Count.EqualTo(expectedSlots));
    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero,
      "both values must survive their own call and the source word must remain separate");
  }

  private static MInstr Move(MOperand destination, MOperand source)
    => new(MOpcode.Mov, [destination, source],
      new MInstrEffect(destination is MOperand.Register ? [0] : [], source is MOperand.Register ? [1] : [],
        false, false, source.IsMemoryAccess(), destination.IsMemoryAccess()));

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenPortableArithmetic_ThenOptimizerModesAgreeByteForByte(Dialect dialect) {
    const string source = """
      10 A% = 0
      20 FOR I% = 1 TO 6
      30 A% = A% + I%
      40 NEXT I%
      50 A% = A% * 2
      60 PRINT A%
      70 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty);
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty);
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      var cpu = Cpu8086.Run(image);
      Assert.That(cpu.ExitCode, Is.Zero);
      return cpu.Output;
    }

    var baseline = Run(false);
    Assert.That(baseline.Trim(), Is.EqualTo("42"));
    Assert.That(Run(true), Is.EqualTo(baseline));
  }

  private static (X86MachineFunction Function, MBlock Block) Frame(bool optimize, params int[] spills) {
    var function = new X86MachineFunction("f");
    var block = new MBlock("entry");
    function.Blocks.Add(block);
    function.StackSlots.Add(4);
    if (optimize)
      Peephole.Run(function);
    function.StackSlots.AddRange(spills);
    return (function, block);
  }

  private static MInstr Store(int index, int value, MRegSize size = MRegSize.Word)
    => new(MOpcode.Mov, [new MOperand.StackSlot(index, size), new MOperand.Immediate(value)],
      new MInstrEffect([], [], false, false, false, true));

  // PUSH reads the spill but cannot be forwarded by the late MOV load/store optimization.
  private static MInstr Read(int index)
    => new(MOpcode.Push, [new MOperand.StackSlot(index, MRegSize.Word)],
      new MInstrEffect([], [], false, false, true, false));

  private static MInstr Jump(string target)
    => new(MOpcode.Jmp, [new MOperand.LabelRef(target)], MInstrEffect.None);

  private static int[] References(X86MachineFunction function)
    => function.AllInstructions.SelectMany(i => i.Operands).OfType<MOperand.StackSlot>()
      .Select(s => s.Index).ToArray();

  private static void Emit(X86MachineFunction function)
    => MachineEmitter.Emit(new Assembler(), function, new Dictionary<int, Reg>());
}
