using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class CountdownLoopTests {

  private static IrFunction CreateLoop(int start, int limit, int step, bool readsCounter = false,
      bool earlyExit = false, bool runtimeLimit = false, bool steppedAddress = false) {
    var sink = new IrArgument(IrType.Ptr, 0, "sink");
    var bound = new IrArgument(IrType.I16, 1, "bound");
    var fn = new IrFunction("f", IrType.Void, [sink, bound]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(step < 0 ? IrCmpPred.Sge : IrCmpPred.Sle, counter,
      runtimeLimit ? bound : new IrConstantInt(IrType.I16, limit)));
    header.Append(new IrCondBr(test, body, exit));
    var pointer = steppedAddress ? header.AppendPhi(new IrPhi(IrType.Ptr)) : null;
    body.Append(new IrStore(readsCounter ? counter : new IrConstantInt(IrType.I16, 7),
      pointer is null ? sink : pointer));
    if (earlyExit) {
      var stop = body.Append(new IrCmp(IrCmpPred.Eq, bound, new IrConstantInt(IrType.I16, 0)));
      body.Append(new IrCondBr(stop, exit, latch));
    } else
      body.Append(new IrBr(latch));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, step)));
    if (pointer is not null) {
      var nextPointer = latch.Append(new IrGep(pointer, new IrConstantInt(IrType.I16, 2)));
      pointer.AddIncoming(sink, entry);
      pointer.AddIncoming(nextPointer, latch);
    }
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, start), entry);
    counter.AddIncoming(next, latch);
    exit.Append(new IrStore(counter, sink));
    exit.Append(new IrRet());
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return fn;
  }

  private static X86MachineFunction Select(IrFunction fn, bool optimize = true) {
    var machine = InstructionSelector.TrySelect(fn, out var error, new SelectionTarget(Optimize: optimize));
    Assert.That(machine, Is.Not.Null, error);
    return machine!;
  }

  private static bool HasCountdown(X86MachineFunction machine) {
    foreach (var block in machine.Blocks)
      for (var i = 1; i < block.Instructions.Count; ++i)
        if (block.Instructions[i - 1].Opcode == MOpcode.Dec
            && block.Instructions[i] is { Opcode: MOpcode.Jcc, Condition: Condition.NotZero })
          return true;
    return false;
  }

  [TestCase(1, 100, 1, 100, 101)]
  [TestCase(8, 2, -3, 3, -1)]
  [TestCase(-10, 10, 3, 7, 11)]
  [TestCase(1, 1, 1, 1, 2)]
  [TestCase(-32768, 32766, 1, 65535, 32767)]
  public void Select_GivenFixedUnobservedCounter_ThenCountsDownAndRestoresFinalValue(
      int start, int limit, int step, int trips, int final) {
    var machine = Select(CreateLoop(start, limit, step));
    var latch = machine.Blocks.Single(block => block.Label == "latch");
    var decrement = latch.Instructions.Single(instruction => instruction.Opcode == MOpcode.Dec);
    var counter = (MOperand.Register)decrement.Operands[0];
    Assert.Multiple(() => {
      Assert.That(HasCountdown(machine), Is.True);
      Assert.That(machine.AllInstructions.Any(instruction => instruction.Opcode is MOpcode.Cmp or MOpcode.Test),
        Is.False, "no limit test");
      Assert.That(latch.Successors, Is.EqualTo(new[] { "body", "exit" }));
      Assert.That(machine.Blocks.Single(block => block.Label == "entry").Instructions.Any(instruction =>
        instruction.Opcode == MOpcode.Mov && instruction.Operands is [MOperand.Register destination,
          MOperand.Immediate value] && destination == counter && unchecked((ushort)value.Value) == trips), Is.True);
      Assert.That(machine.Blocks.Single(block => block.Label == "exit").Instructions.Any(instruction =>
        instruction.Opcode == MOpcode.Mov && instruction.Operands is [MOperand.Register destination,
          MOperand.Immediate value] && destination == counter && unchecked((short)value.Value) == final), Is.True);
    });
  }

  [TestCase(5, 1, 1)]
  [TestCase(1, 32767, 1)]
  [TestCase(-1, -32768, -1)]
  [TestCase(1, 10, 0)]
  public void Select_GivenZeroOrUnprovenTripCount_ThenDeclines(int start, int limit, int step)
    => Assert.That(HasCountdown(Select(CreateLoop(start, limit, step))), Is.False);

  [Test]
  public void Select_GivenCounterObservationOrEarlyExitOrRuntimeBoundOrFaithfulMode_ThenDeclines() {
    Assert.Multiple(() => {
      Assert.That(HasCountdown(Select(CreateLoop(1, 100, 1, readsCounter: true))), Is.False);
      Assert.That(HasCountdown(Select(CreateLoop(1, 100, 1, earlyExit: true))), Is.False);
      Assert.That(HasCountdown(Select(CreateLoop(1, 100, 1, runtimeLimit: true))), Is.False);
      Assert.That(HasCountdown(Select(CreateLoop(1, 100, 1), optimize: false)), Is.False);
    });
  }

  [Test]
  public void Select_GivenSteppedElementPointer_ThenPreservesAddressInduction() {
    var machine = Select(CreateLoop(1, 100, 1, steppedAddress: true));
    Assert.Multiple(() => {
      Assert.That(HasCountdown(machine), Is.False);
      Assert.That(machine.AllInstructions.Any(instruction => instruction.Opcode is MOpcode.Cmp or MOpcode.Test),
        Is.True, "the loop retains its bound test");
    });
  }

  private static readonly Dialect[] _compilingDialects = [
    Dialect.Tb10, Dialect.Tb11, Dialect.Pb21, Dialect.Pb30, Dialect.Pb32, Dialect.Pb35, Dialect.Pb36,
    Dialect.Qb10, Dialect.Qb45, Dialect.Pds70, Dialect.Pds71,
  ];

  private const string _SOURCE = """
    FOR I% = 1 TO 5 STEP 2
      PRINT "A";
    NEXT I%
    PRINT I%
    FOR I% = 8 TO 2 STEP -3
      PRINT "B";
    NEXT I%
    PRINT I%
    FOR I% = 5 TO 1
      PRINT "BAD"
    NEXT I%
    PRINT I%
    END
    """;

  private static string Run(Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_SOURCE, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    return run.Output;
  }

  [TestCaseSource(nameof(_compilingDialects))]
  public void Run_GivenFixedTripLoops_WhenCompiledBothWays_ThenOutputIsIdentical(Dialect dialect) {
    var faithful = Run(dialect, false);
    Assert.That(Run(dialect, true), Is.EqualTo(faithful));
    var lines = faithful.Trim().Split('\n').Select(line => line.Trim().Replace(" ", "")).ToArray();
    Assert.That(lines, Is.EqualTo(new[] { "AAA7", "BBB-1", "5" }));
  }
}
