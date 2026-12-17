using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Asm;

[TestFixture]
public sealed class O0175SchedulingTests {

  private static TargetCost Speed(CpuTier tier) => new(tier, CostObjective.Speed);

  private static byte[] Emit(TargetCost? cost, bool enabled, params Action<Assembler>[] instructions) {
    var asm = new Assembler { EnableSchedule = enabled, ScheduleCost = cost };
    foreach (var instruction in instructions)
      instruction(asm);
    return asm.ToArray();
  }

  private static byte[] Written(params Action<Assembler>[] instructions) => Emit(null, false, instructions);

  private static void LoadAx(Assembler asm) => asm.Mov(Reg.AX, Mem.Word(Reg.BP, 2));
  private static void LoadDx(Assembler asm) => asm.Mov(Reg.DX, Mem.Word(Reg.BP, 4));
  private static void AddBx(Assembler asm) => asm.Add(Reg.BX, Reg.CX);
  private static void MoveSi(Assembler asm) => asm.Mov(Reg.SI, Reg.CX);
  private static void MoveDi(Assembler asm) => asm.Mov(Reg.DI, Reg.BX);

  [Test]
  public void Schedule_GivenLongerArithmeticChain_ThenItsRootPrecedesAnIndependentLoad() {
    var actual = Emit(Speed(CpuTier.P6), true, LoadAx, AddBx, AddBx, AddBx, AddBx);
    Assert.That(actual, Is.EqualTo(Written(AddBx, LoadAx, AddBx, AddBx, AddBx)));
  }

  [Test]
  public void Schedule_GivenLongLatencyMultiply_ThenIssuesItBeforeAShorterIndependentLoad() {
    static void Multiply(Assembler asm) => asm.Imul(Reg.BX, Reg.CX);
    var actual = Emit(Speed(CpuTier.I80386), true, LoadAx, Multiply, MoveSi);
    Assert.That(actual, Is.EqualTo(Written(Multiply, LoadAx, MoveSi)));
  }

  [TestCase(CpuTier.Pentium)]
  [TestCase(CpuTier.P6)]
  public void Schedule_GivenBusyMemoryResource_ThenIndependentWorkFillsTheAvailablePorts(CpuTier tier) {
    var actual = Emit(Speed(tier), true, LoadAx, LoadDx, MoveSi, MoveDi);
    var expected = tier == CpuTier.Pentium
      ? Written(LoadAx, MoveSi, LoadDx, MoveDi)
      : Written(LoadAx, MoveSi, MoveDi, LoadDx);
    Assert.That(actual, Is.EqualTo(expected));
    Assert.That(Emit(Speed(tier), true, LoadAx, LoadDx, MoveSi, MoveDi), Is.EqualTo(actual),
      "ties must be deterministic");
  }

  [Test]
  public void Schedule_GivenFlexibleIntegerWork_ThenLeavesTheConstrainedPentiumPortAvailable() {
    var actual = Emit(Speed(CpuTier.Pentium), true, LoadAx, AddBx, AddBx, AddBx, AddBx, AddBx);
    Assert.That(actual, Is.EqualTo(Written(AddBx, LoadAx, AddBx, AddBx, AddBx, AddBx)),
      "the first ADD can use the second integer resource, leaving the first available for the load");
  }

  [Test]
  public void Schedule_GivenAddressCalculationAndTwoLoads_ThenAccountsForSharedAddressCapacity() {
    static void Address(Assembler asm) => asm.Lea(Reg.SI, Mem.Word(Reg.BP, 6));
    var actual = Emit(Speed(CpuTier.P6), true, LoadAx, Address, LoadDx, MoveDi);
    Assert.That(actual, Is.EqualTo(Written(LoadAx, MoveDi, LoadDx, Address)),
      "LEA is not a memory dependency, but competes for the modeled address resource");
  }

  [Test]
  public void Schedule_GivenOverlappingStoreAndLoad_ThenNeverSpeculatesAcrossTheStore() {
    static void Store(Assembler asm) => asm.Mov(Mem.Word(Reg.BP, 2), Reg.BX);
    var actual = Emit(Speed(CpuTier.P6), true, Store, LoadAx, AddBx);
    Assert.That(actual, Is.EqualTo(Written(Store, LoadAx, AddBx)));
  }

  [Test]
  public void Schedule_GivenAnInternalLabel_ThenNeverMovesInstructionsAcrossIt() {
    static void Label(Assembler asm) => asm.MarkLabel(asm.DefineLabel());
    var actual = Emit(Speed(CpuTier.P6), true, AddBx, Label, LoadAx, LoadDx);
    Assert.That(actual, Is.EqualTo(Written(AddBx, Label, LoadAx, LoadDx)));
  }

  [Test]
  public void Schedule_GivenDisabledSchedulingOrNonSpeedModel_ThenKeepsTheExistingPolicy() {
    Assert.That(Emit(Speed(CpuTier.P6), false, LoadAx, AddBx, LoadDx),
      Is.EqualTo(Written(LoadAx, AddBx, LoadDx)));
    Assert.That(Emit(new(CpuTier.P6, CostObjective.Size), true, LoadAx, AddBx, LoadDx),
      Is.EqualTo(Emit(null, true, LoadAx, AddBx, LoadDx)));
  }

  [Test]
  public void Schedule_GivenMachineSpeedTarget_ThenAlsoUsesPortAvailability() {
    static MInstr Load(Reg destination, int displacement) => new(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(destination)),
       new MOperand.Memory(MReg.Physical_(Reg.BP), null, 1, displacement, MRegSize.Word)],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: true, WritesMemory: false));
    static MInstr Move(Reg destination, Reg source) => new(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(destination)), new MOperand.Register(MReg.Physical_(source))],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [1], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: false, WritesMemory: false));

    var first = Load(Reg.AX, 2);
    var second = Load(Reg.DX, 4);
    var move = Move(Reg.SI, Reg.CX);
    var function = new X86MachineFunction("schedule");
    var block = new MBlock("entry");
    block.Instructions.AddRange([first, second, move]);
    function.Blocks.Add(block);

    MachineScheduler.Schedule(function, new SelectionTarget(Optimize: true, OptimizeSpeed: true, CpuLevel: 586));
    Assert.That(block.Instructions, Is.EqualTo(new[] { first, move, second }));
  }

  private static IEnumerable<Dialect> Dialects() => Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(Dialects))]
  public void Execute_GivenIndependentArrayChains_ThenBothOptimizerModesPrintTheSameBytes(Dialect dialect) {
    const string source = """
      10 DIM A%(3), B%(3)
      20 FOR I% = 1 TO 3
      30 A%(I%) = I% + 10
      40 B%(I%) = I% + 7
      50 NEXT I%
      60 PRINT A%(1) + B%(3) + A%(3) + B%(1)
      70 END
      """;
    byte[] Compile(bool optimize) {
      var model = Binder.Bind(
        Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty);
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = true };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty);
      return image;
    }

    var baseline = Cpu8086.Run(Compile(false));
    var optimized = Cpu8086.Run(Compile(true));
    Assert.Multiple(() => {
      Assert.That(baseline.ExitCode, Is.Zero);
      Assert.That(optimized.ExitCode, Is.Zero);
      Assert.That(baseline.Output.Trim(), Is.EqualTo("42"));
      Assert.That(optimized.Output, Is.EqualTo(baseline.Output));
    });
  }
}
