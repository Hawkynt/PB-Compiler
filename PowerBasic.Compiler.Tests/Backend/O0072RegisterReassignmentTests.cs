using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0072RegisterReassignmentTests {

  private static readonly SelectionTarget _speed = new(Optimize: true, OptimizeSpeed: true);

  private static MOperand.Register V(int id) => new(MReg.Virtual(id));
  private static MOperand.StackSlot Slot(int index, int disp = 0) => new(index, MRegSize.Word, disp);

  private static X86MachineFunction Chains(MOperand secondSource, bool optimize = true) {
    var function = new X86MachineFunction("chains") { VirtualRegisterCount = 2 };
    function.StackSlots.AddRange([2, 2, 2, 2]);
    var block = new MBlock("entry");
    block.Instructions.AddRange([
      Load(0, Slot(0)), Add(0, 0x1234), Store(1, 0),
      Load(1, secondSource), Add(1, 0x2345), Store(3, 1)
    ]);
    function.Blocks.Add(block);
    if (optimize)
      MachineOptimizationState.Mark(function);
    return function;
  }

  private static MInstr Load(int id, MOperand source) => new(MOpcode.Mov, [V(id), source],
    new MInstrEffect([0], [], false, false, true, false));

  private static MInstr Add(int id, int value) => new(MOpcode.Add, [V(id), new MOperand.Immediate(value)],
    new MInstrEffect([0], [0], false, true, false, false));

  private static MInstr Store(int index, int id) => new(MOpcode.Mov, [Slot(index), V(id)],
    new MInstrEffect([], [1], false, false, false, true));

  [Test]
  public void Schedule_GivenDisjointChains_WhenSpeed_ThenBothLoadsLeadAndAllocationSeparatesValues() {
    var function = Chains(Slot(2));
    var instructions = function.Blocks[0].Instructions;
    var secondLoad = instructions[3];

    MachineScheduler.Schedule(function, _speed);
    Assert.That(instructions[1], Is.SameAs(secondLoad), "the second load crosses the independent first store");

    var allocation = LinearScanAllocator.Allocate(function, _speed, out var reason);
    Assert.That(allocation, Is.Not.Null, reason);
    Assert.That(allocation![0], Is.Not.EqualTo(allocation[1]), "both values are simultaneously live");

    // A non-AX add needs the general register encoding; subsequent fixups follow its actual length.
    var nonAccumulator = allocation[0] == Reg.AX ? 1 : 0;
    var immediate = nonAccumulator == 0 ? 0x1234 : 0x2345;
    var expected = new byte[] { 0x81, (byte)(0xC0 + allocation[nonAccumulator].Index()),
      (byte)(immediate & 0xFF), (byte)(immediate >> 8) };
    var assembler = new Assembler();
    var end = assembler.DefineLabel();
    assembler.Mov(Reg.AX, Imm.OffsetOf(end));
    MachineEmitter.Emit(assembler, function, allocation);
    assembler.MarkLabel(end);
    var bytes = assembler.ToArray();
    Assert.Multiple(() => {
      Assert.That(Enumerable.Range(0, bytes.Length - expected.Length + 1)
        .Any(i => bytes.AsSpan(i, expected.Length).SequenceEqual(expected)), Is.True);
      Assert.That(bytes[1] | bytes[2] << 8, Is.EqualTo(bytes.Length));
    });
  }

  [TestCase(true, false, true)]
  [TestCase(true, true, false)]
  [TestCase(false, false, false)]
  public void Schedule_GivenGlobalCells_ThenOnlyProvenDistinctStorageInterleaves(
      bool hasProof, bool aliases, bool interleaves) {
    var a = new MOperand.DataCell("g.a", 0, MRegSize.Word);
    var x = new MOperand.DataCell("g.x", 0, MRegSize.Word);
    var b = new MOperand.DataCell("g.b", 0, MRegSize.Word);
    var y = new MOperand.DataCell("g.y", 0, MRegSize.Word);
    var function = Chains(b);
    var instructions = function.Blocks[0].Instructions;
    instructions[0] = Load(0, a);
    instructions[2] = new(MOpcode.Mov, [x, V(0)], new MInstrEffect([], [1], false, false, false, true));
    instructions[5] = new(MOpcode.Mov, [y, V(1)], new MInstrEffect([], [1], false, false, false, true));
    var store = instructions[2];
    var load = instructions[3];
    var proof = new Dictionary<string, int> {
      ["g.a"] = 0, ["g.x"] = 1, ["g.b"] = aliases ? 1 : 2, ["g.y"] = 3
    };

    MachineScheduler.Schedule(function, _speed with { IndependentWordCells = hasProof ? proof : null });

    Assert.That(instructions.IndexOf(load) < instructions.IndexOf(store), Is.EqualTo(interleaves));
    if (interleaves) {
      var allocation = LinearScanAllocator.Allocate(function, _speed, out var reason);
      Assert.That(allocation, Is.Not.Null, reason);
      Assert.That(allocation![0], Is.Not.EqualTo(allocation[1]));
    }
  }

  [TestCase(1, 0, TestName = "Schedule_GivenSameSlot_ThenStorePrecedesLoad")]
  [TestCase(2, 2, TestName = "Schedule_GivenAccessOutsideItsSlot_ThenStorePrecedesLoad")]
  public void Schedule_GivenUnprovenFrameIndependence_ThenStorePrecedesLoad(int slot, int disp) {
    AssertStorePrecedesLoad(Chains(Slot(slot, disp)), _speed);
  }

  [Test]
  public void Schedule_GivenIndirectLoad_ThenStorePrecedesLoad()
    => AssertStorePrecedesLoad(Chains(new MOperand.Memory(MReg.Physical_(Reg.BX), null, 1, 0, MRegSize.Word)),
      _speed);

  [TestCase(false, true)]
  [TestCase(true, false)]
  public void Schedule_GivenNonSpeedOrOptimizerOff_ThenStorePrecedesLoad(bool optimize, bool speed)
    => AssertStorePrecedesLoad(Chains(Slot(2), optimize), new(Optimize: optimize, OptimizeSpeed: speed));

  private static void AssertStorePrecedesLoad(X86MachineFunction function, SelectionTarget target) {
    var instructions = function.Blocks[0].Instructions;
    var store = instructions[2];
    var load = instructions[3];
    MachineScheduler.Schedule(function, target);
    Assert.That(instructions.IndexOf(store), Is.LessThan(instructions.IndexOf(load)));
  }

  private static IEnumerable<TestCaseData> DialectsAndModes() {
    foreach (var dialect in Enum.GetValues<Dialect>())
      foreach (var optimize in new[] { false, true })
        yield return new TestCaseData(dialect, optimize);
  }

  [TestCaseSource(nameof(DialectsAndModes))]
  public void Run_GivenTwoIndependentArithmeticStatements_ThenBothResultsArePreserved(Dialect dialect, bool optimize) {
    const string source = """
      10 A% = 7
      20 B% = 11
      30 X% = A% * 3
      40 Y% = B% * 5
      50 PRINT X%
      60 PRINT Y%
      70 END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    var result = Cpu8086.Run(image);
    Assert.Multiple(() => {
      Assert.That(result.ExitCode, Is.Zero);
      Assert.That(result.Output.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "21", "55" }));
    });
  }
}
