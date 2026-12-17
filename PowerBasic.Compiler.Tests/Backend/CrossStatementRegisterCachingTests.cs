using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class CrossStatementRegisterCachingTests {
  private static readonly SelectionTarget _speed = new(Optimize: true, OptimizeSpeed: true);

  [TestCase(true, true, 3, 1)]
  [TestCase(true, true, 2, 2)]
  [TestCase(false, true, 3, 3)]
  [TestCase(true, false, 3, 3)]
  public void Allocate_GivenRepeatedReads_WhenProfitableSpeed_ThenOneMemoryLoad(
      bool optimize, bool speed, int reads, int expected) {
    var function = new X86MachineFunction("F");
    var block = new MBlock("entry");
    function.Blocks.Add(block);
    var cell = new MOperand.DataCell("g.w%", 0, MRegSize.Word);
    AppendReads(function, block, cell, reads);

    var allocation = LinearScanAllocator.Allocate(function, new SelectionTarget(Optimize: optimize, OptimizeSpeed: speed));

    Assert.That(allocation, Is.Not.Null);
    Assert.That(CountLoads(function, cell), Is.EqualTo(expected));
    if (expected == 1) {
      var load = function.AllInstructions.Single(i => IsLoad(i, cell));
      var resident = ((MOperand.Register)load.Operands[0]).Reg.VirtualId;
      Assert.That(allocation![resident], Is.AnyOf(Reg.SI, Reg.DI));
      Assert.That(function.AllInstructions.Count(i => i.Effect.WritesMemory), Is.EqualTo(reads));
    }
  }

  [TestCase("call")]
  [TestCase("alias")]
  [TestCase("partial")]
  [TestCase("indirect")]
  [TestCase("block")]
  public void Allocate_GivenBarrierBetweenReads_ThenNoCacheCrossesIt(string barrier) {
    var function = new X86MachineFunction("F");
    var block = new MBlock("entry");
    function.Blocks.Add(block);
    var cell = new MOperand.StackSlot(0, MRegSize.Word);
    function.StackSlots.Add(2);
    AppendReads(function, block, cell, 2);
    switch (barrier) {
      case "call":
        block.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("opaque")], MInstrEffect.None));
        break;
      case "alias":
        block.Instructions.Add(Store(cell, new MOperand.Immediate(9)));
        break;
      case "partial":
        block.Instructions.Add(Store(cell with { Size = MRegSize.Byte, Disp = 1 }, new MOperand.Immediate(9)));
        break;
      case "indirect":
        block.Instructions.Add(Store(new MOperand.Memory(MReg.Physical_(Reg.BX), null, 1, 0, MRegSize.Word),
          new MOperand.Immediate(9)));
        break;
      case "block":
        block.Successors.Add("next");
        block.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef("next")], MInstrEffect.None));
        block = new MBlock("next");
        function.Blocks.Add(block);
        break;
    }
    AppendReads(function, block, cell, 2);

    Assert.That(LinearScanAllocator.Allocate(function, _speed), Is.Not.Null);
    Assert.That(CountLoads(function, cell), Is.EqualTo(4));
  }

  [Test]
  public void Allocate_GivenThreeReadsOnEachSideOfWrite_ThenEachRegionLoadsItsOwnValue() {
    var function = new X86MachineFunction("F");
    var block = new MBlock("entry");
    function.Blocks.Add(block);
    var cell = new MOperand.StackSlot(0, MRegSize.Word);
    function.StackSlots.Add(2);
    AppendReads(function, block, cell, 3);
    block.Instructions.Add(Store(cell, new MOperand.Immediate(9)));
    AppendReads(function, block, cell, 3);

    Assert.That(LinearScanAllocator.Allocate(function, _speed), Is.Not.Null);
    Assert.That(CountLoads(function, cell), Is.EqualTo(2));
    Assert.That(function.AllInstructions.Count(i => i.Effect.WritesMemory), Is.EqualTo(7));
  }

  [TestCase("g.W")]
  [TestCase("g.w%")]
  [TestCase("g.wE")]
  public void Allocate_GivenPossiblyEquivalentGlobalName_ThenTheWriteEndsTheRun(string writtenName) {
    var function = new X86MachineFunction("F");
    var block = new MBlock("entry");
    function.Blocks.Add(block);
    var cell = new MOperand.DataCell("g.w", 0, MRegSize.Word);
    AppendReads(function, block, cell, 2);
    block.Instructions.Add(Store(new MOperand.DataCell(writtenName, 0, MRegSize.Word), new MOperand.Immediate(9)));
    AppendReads(function, block, cell, 2);

    Assert.That(LinearScanAllocator.Allocate(function, _speed), Is.Not.Null);
    Assert.That(CountLoads(function, cell), Is.EqualTo(4));
  }

  [Test]
  public void Allocate_GivenFullRegisterPressure_ThenTheOriginalAllocationRemainsAvailable() {
    var function = new X86MachineFunction("F");
    var block = new MBlock("entry");
    function.Blocks.Add(block);
    var cell = new MOperand.StackSlot(0, MRegSize.Word);
    function.StackSlots.Add(2);
    var held = new List<MOperand.Register>();
    for (var i = 0; i < 5; ++i) {
      var register = new MOperand.Register(MReg.Virtual(function.VirtualRegisterCount++));
      held.Add(register);
      block.Instructions.Add(new MInstr(MOpcode.Mov, [register, new MOperand.Immediate(i)],
        new MInstrEffect([0], [], false, false, false, false)));
    }
    AppendReads(function, block, cell, 3);
    foreach (var register in held) {
      var slot = new MOperand.StackSlot(function.StackSlots.Count, MRegSize.Word);
      function.StackSlots.Add(2);
      block.Instructions.Add(Store(slot, register));
    }
    var slotsBefore = function.StackSlots.Count;

    Assert.That(LinearScanAllocator.Allocate(function, _speed), Is.Not.Null);
    Assert.That(CountLoads(function, cell), Is.EqualTo(3), "the extra interval must not force a spill");
    Assert.That(function.StackSlots.Count, Is.EqualTo(slotsBefore));
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Execute_GivenRepeatedScalarReadsAndWrites_ThenBothOptimizerModesAgree(Dialect dialect) {
    const string source = """
      10 FOR W% = 1 TO 3
      20 A% = W% + 1
      30 B% = W% * 2
      40 C% = W% - 3
      50 PRINT A%; B%; C%
      60 NEXT W%
      70 A% = W% + 1
      80 W% = 7
      90 B% = W% * 2
      100 C% = W% - 3
      110 PRINT A%; B%; C%
      120 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = true };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var faithful = Run(false);
    var optimized = Run(true);

    Assert.That(optimized, Is.EqualTo(faithful));
    var numbers = optimized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    Assert.That(numbers, Is.EqualTo(new[] { "2", "2", "-2", "3", "4", "-1", "4", "6", "0", "5", "14", "4" }));
  }

  private static void AppendReads(X86MachineFunction function, MBlock block, MOperand cell, int count) {
    for (var i = 0; i < count; ++i) {
      var result = new MOperand.Register(MReg.Virtual(function.VirtualRegisterCount++));
      block.Instructions.Add(new MInstr(MOpcode.Mov, [result, cell],
        new MInstrEffect([0], [], false, false, true, false)));
      block.Instructions.Add(new MInstr(MOpcode.Add, [result, new MOperand.Immediate(i + 1)],
        new MInstrEffect([0], [0], false, true, false, false)));
      MOperand destination;
      if (cell is MOperand.StackSlot) {
        destination = new MOperand.StackSlot(function.StackSlots.Count, MRegSize.Word);
        function.StackSlots.Add(2);
      } else {
        destination = new MOperand.DataCell("g.result" + result.Reg.VirtualId, 0, MRegSize.Word);
      }
      block.Instructions.Add(Store(destination, result));
    }
  }

  private static MInstr Store(MOperand cell, MOperand value) =>
    new(MOpcode.Mov, [cell, value], new MInstrEffect([], value is MOperand.Register ? [1] : [], false, false, false, true));

  private static bool IsLoad(MInstr instruction, MOperand cell) =>
    instruction.Opcode == MOpcode.Mov && instruction.Effect.ReadsMemory
    && instruction.Operands.Count == 2 && Equals(instruction.Operands[1], cell);

  private static int CountLoads(X86MachineFunction function, MOperand cell) =>
    function.AllInstructions.Count(i => IsLoad(i, cell));
}
