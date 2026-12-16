using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0113LoopBoundsTests {

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  [TestCase(386, true, true, true)]
  [TestCase(86, true, true, false)]
  [TestCase(386, false, true, false)]
  [TestCase(386, true, false, false)]
  public void Select_GivenScalarLongBoundAndStep_WhenTargetAllowsDwords_ThenUseOneLoadEach(
      int cpu, bool optimize, bool speed, bool native) {
    var fn = BoundLoop(IrType.I32);
    var target = new SelectionTarget(CpuLevel: cpu, Optimize: optimize, OptimizeSpeed: speed);
    var machine = InstructionSelector.TrySelect(fn, out var reason, target);
    Assert.That(machine, Is.Not.Null, reason);

    var entry = machine!.Blocks.Single(block => block.Label == "entry");
    foreach (var name in new[] { "g.limit", "g.step" }) {
      var reads = entry.Instructions.Where(instruction => instruction.Opcode == MOpcode.Mov
        && instruction.Operands is [MOperand.Register, MOperand.DataCell cell] && cell.Name == name).ToArray();
      Assert.That(reads, Has.Length.EqualTo(native ? 1 : 2), name);
      Assert.That(reads.Select(instruction => ((MOperand.DataCell)instruction.Operands[1]).Size),
        Is.All.EqualTo(native ? MRegSize.Dword : MRegSize.Word), name);
    }

    if (!native)
      return;
    Assert.That(machine.AllInstructions.Any(instruction => IsRegisterOperation(instruction, MOpcode.Cmp, MRegSize.Dword)),
      Is.True, "the loop compares whole registers, not the words of a repeatedly bridged counter");
    Assert.That(machine.AllInstructions.Any(instruction => IsRegisterOperation(instruction, MOpcode.Add, MRegSize.Dword)),
      Is.True, "the captured runtime step stays whole");
    Assert.That(machine.AllInstructions.Any(instruction => instruction.Opcode == MOpcode.Adc), Is.False);
    AssertResident(machine, target, MRegSize.Dword);
  }

  [Test]
  public void Allocate_GivenIntegerBoundAndStep_WhenRegistersAreAvailable_ThenKeepBothAcrossTheLoop() {
    var target = new SelectionTarget(CpuLevel: 86, Optimize: true, OptimizeSpeed: true);
    var machine = InstructionSelector.TrySelect(BoundLoop(IrType.I16), out var reason, target);
    Assert.That(machine, Is.Not.Null, reason);
    AssertResident(machine!, target, MRegSize.Word);
  }

  [TestCaseSource(nameof(_dialects))]
  public void Execute_GivenMutableBoundAndStep_WhenCompilingEitherMode_ThenUseTheEntryValues(Dialect dialect) {
    const string source = """
      10 N% = 7
      20 D% = 2
      30 S% = 0
      40 FOR I% = 1 TO N% STEP D%
      50 S% = S% + I%
      60 N% = 1
      70 D% = 1
      80 NEXT I%
      90 PRINT S%
      100 PRINT I%
      110 N% = 1
      120 D% = -2
      130 S% = 0
      140 FOR I% = 7 TO N% STEP D%
      150 S% = S% + I%
      160 N% = 7
      170 D% = -1
      180 NEXT I%
      190 PRINT S%
      200 PRINT I%
      210 FOR I% = 8 TO N%
      220 PRINT 999
      230 NEXT I%
      240 PRINT I%
      250 END
      """;
    foreach (var optimize in new[] { false, true }) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero, $"optimize={optimize}");
      Assert.That(run.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "16", "9", "16", "-1", "8" }), $"optimize={optimize}");
    }
  }

  private static bool IsRegisterOperation(MInstr instruction, MOpcode opcode, MRegSize size)
    => instruction.Opcode == opcode
      && instruction.Operands is [MOperand.Register left, MOperand.Register right]
      && left.Reg.Size == size && right.Reg.Size == size;

  private static void AssertResident(X86MachineFunction machine, SelectionTarget target, MRegSize size) {
    MachineScheduler.Schedule(machine);
    var allocation = LinearScanAllocator.Allocate(machine, target, out var reason);
    Assert.That(allocation, Is.Not.Null, reason);
    foreach (var name in new[] { "g.limit", "g.step" }) {
      var read = machine.AllInstructions.Single(instruction => instruction.Opcode == MOpcode.Mov
        && instruction.Operands is [MOperand.Register, MOperand.DataCell cell] && cell.Name == name);
      var register = ((MOperand.Register)read.Operands[0]).Reg;
      Assert.That(register.Size, Is.EqualTo(size));
      Assert.That(allocation!.ContainsKey(register.VirtualId), Is.True);
      Assert.That(LivenessAnalysis.LoopCarried(machine), Does.Contain(register.VirtualId),
        name + " is live across the loop rather than reloaded on each iteration");
    }
    Assert.That(machine.AllInstructions.Any(instruction => IsRegisterOperation(instruction, MOpcode.Cmp, size)),
      Is.True);
    Assert.That(machine.AllInstructions.Any(instruction => IsRegisterOperation(instruction, MOpcode.Add, size)),
      Is.True);
  }

  private static IrFunction BoundLoop(IrType type) {
    var fn = new IrFunction("F", IrType.Void, []);
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");

    var setup = new IrBuilder(entry);
    var bound = setup.Load(type, new IrGlobalVariable("g.limit", type));
    var step = setup.Load(type, new IrGlobalVariable("g.step", type));
    setup.Br(head);

    var loop = new IrBuilder(head);
    var counter = loop.Phi(type);
    loop.CondBr(loop.Cmp(IrCmpPred.Sle, counter, bound), body, exit);

    var latch = new IrBuilder(body);
    var next = latch.Add(counter, step);
    latch.Br(head);
    counter.AddIncoming(IrBuilder.ConstInt(type, 1), entry);
    counter.AddIncoming(next, body);
    new IrBuilder(exit).Ret();
    return fn;
  }
}
