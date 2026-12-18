using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0246MoveEliminationTests {

  [TestCase(86)]
  [TestCase(286)]
  [TestCase(386)]
  [TestCase(486)]
  [TestCase(586)]
  [TestCase(686)]
  public void Cost_GivenCpuFloor_ThenRenameEliminationIsNotAssumed(int cpu) {
    var cost = TargetCost.For(cpu, true, false);
    Assert.That(cost.HasRegisterMoveElimination, Is.False);
    Assert.That(cost.CanEliminateRegisterMove(32), Is.False);
  }

  [TestCase(8, false)]
  [TestCase(16, false)]
  [TestCase(32, true)]
  public void Cost_GivenExplicitTuning_ThenOnlySupportedGprWidthQualifies(int bits, bool expected) {
    var cost = new TargetCost(CpuTier.P6, CostObjective.Speed) { HasRegisterMoveElimination = true };
    Assert.That(cost.CanEliminateRegisterMove(bits), Is.EqualTo(expected));
  }

  // A copy after the accumulator operations lets the producer stay in AX/EAX while the
  // consumer crosses an AX clobber. Coalescing forces both halves out of the accumulator.
  [TestCase(86, MRegSize.Word, 1, true, false, false)]
  [TestCase(86, MRegSize.Word, 3, true, false, true)]
  [TestCase(86, MRegSize.Word, 3, false, false, false)]
  [TestCase(86, MRegSize.Word, 5, false, false, true)]
  [TestCase(686, MRegSize.Dword, 4, false, false, false)]
  [TestCase(686, MRegSize.Dword, 4, false, true, true)]
  [TestCase(686, MRegSize.Word, 3, false, true, false)]
  public void Allocate_GivenAccumulatorTradeoff_ThenRetainsOnlyProfitableCopy(
      int cpu, MRegSize size, int operations, bool preferSize, bool rename, bool retain) {
    var function = AccumulatorTradeoff(size, operations);
    var cost = new TargetCost(cpu == 86 ? CpuTier.I8086 : CpuTier.P6,
      preferSize ? CostObjective.Size : CostObjective.Speed) { HasRegisterMoveElimination = rename };
    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: !preferSize, OptimizeSize: preferSize,
      Cost: cost, CpuLevel: cpu);

    var allocation = LinearScanAllocator.Allocate(function, target, out var reason);

    Assert.That(allocation, Is.Not.Null, reason);
    var copies = function.AllInstructions.Count(i => i.Opcode == MOpcode.Mov
      && i.Operands is [MOperand.Register, MOperand.Register]);
    Assert.That(copies, Is.EqualTo(retain ? 1 : 0));
    if (retain) {
      Assert.That(allocation![0], Is.EqualTo(size == MRegSize.Dword ? Reg.EAX : Reg.AX));
      Assert.That(allocation[1], Is.Not.EqualTo(allocation[0]));
    }
  }

  [Test]
  public void Allocate_GivenOptimizationDisabled_ThenKeepsOriginalCopy() {
    var function = AccumulatorTradeoff(MRegSize.Word, 1);
    var allocation = LinearScanAllocator.Allocate(function, SelectionTarget.Baseline);
    Assert.That(allocation, Is.Not.Null);
    Assert.That(function.AllInstructions.Count(i => i.Opcode == MOpcode.Mov
      && i.Operands is [MOperand.Register, MOperand.Register]), Is.EqualTo(1));
  }

  private static X86MachineFunction AccumulatorTradeoff(MRegSize size, int operations) {
    var function = new X86MachineFunction("tradeoff") { VirtualRegisterCount = 2 };
    var block = new MBlock("entry");
    var producer = new MOperand.Register(MReg.Virtual(0, size));
    var consumer = new MOperand.Register(MReg.Virtual(1, size));
    block.Instructions.Add(new MInstr(MOpcode.Mov, [producer, new MOperand.Immediate(1)],
      new MInstrEffect([0], [], false, false, false, false)));
    for (var i = 0; i < operations; ++i)
      block.Instructions.Add(new MInstr(MOpcode.Add, [producer, new MOperand.Immediate(256)],
        new MInstrEffect([0], [0], false, true, false, false)));
    block.Instructions.Add(new MInstr(MOpcode.Mov, [consumer, producer],
      new MInstrEffect([0], [1], false, false, false, false)));
    block.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("rt")], MInstrEffect.None,
      clobbers: [Reg.AX]));
    block.Instructions.Add(new MInstr(MOpcode.Mov,
      [new MOperand.Memory(MReg.Physical_(Reg.BP), null, 1, 4, size), consumer],
      new MInstrEffect([], [1], false, false, false, true)));
    function.Blocks.Add(block);
    return function;
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenEveryDialect_ThenBothModesPrintIdenticalBytes(Dialect dialect) {
    const string source = """
      10 A% = 0
      20 FOR I% = 1 TO 6
      30 A% = A% + I%
      40 NEXT I%
      50 A% = A% + 256
      60 A% = A% - 235
      70 PRINT A%
      80 END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty);
    var baseline = new CodeGenerator(model) { Optimize = false };
    var optimized = new CodeGenerator(model) { Optimize = true };
    var baselineImage = baseline.EmitExecutable();
    var optimizedImage = optimized.EmitExecutable();
    Assert.That(baseline.Errors, Is.Empty);
    Assert.That(optimized.Errors, Is.Empty);
    var expected = Cpu8086.Run(baselineImage);
    var actual = Cpu8086.Run(optimizedImage);
    Assert.Multiple(() => {
      Assert.That(expected.ExitCode, Is.Zero);
      Assert.That(actual.ExitCode, Is.Zero);
      Assert.That(expected.Output.Trim(), Is.EqualTo("42"));
      Assert.That(actual.Output, Is.EqualTo(expected.Output));
    });
  }
}
