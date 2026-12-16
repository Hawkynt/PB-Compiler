using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>Integer switch selection for ON ... GOTO and the IR's GOSUB return dispatch.</summary>
[TestFixture]
public sealed class BackendSwitchTests {

  private const string _onGotoProgram = """
    SUB Dispatch(BYVAL selector%) NOINLINE
      ON selector% GOTO one, two, three
      PRINT "default"
      EXIT SUB
      one: PRINT "one" : EXIT SUB
      two: PRINT "two" : EXIT SUB
      three: PRINT "three" : EXIT SUB
    END SUB

    SUB DispatchLong(BYVAL selector&) NOINLINE
      ON selector& GOTO longOne, longTwo
      PRINT "longDefault"
      EXIT SUB
      longOne: PRINT "longOne" : EXIT SUB
      longTwo: PRINT "longTwo" : EXIT SUB
    END SUB

    Dispatch -1
    Dispatch 0
    Dispatch 1
    Dispatch 2
    Dispatch 3
    Dispatch 4
    DispatchLong -1
    DispatchLong 0
    DispatchLong 1
    DispatchLong 2
    DispatchLong 3
    DispatchLong 65537
    """;

  private static SemanticModel Bind(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  [Test]
  public void Select_GivenWordSwitchWithPhiTargets_ThenEmitsEveryCaseAndItsEdgeCopies() {
    var selector = new IrArgument(IrType.I16, 0, "selector");
    var fn = new IrFunction("Dispatch", IrType.I16, [selector]);
    var entry = fn.CreateBlock("entry");
    var @default = fn.CreateBlock("default");
    var one = fn.CreateBlock("one");
    var two = fn.CreateBlock("two");
    var defaultValue = @default.AppendPhi(new IrPhi(IrType.I16));
    defaultValue.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    new IrBuilder(@default).Ret(defaultValue);
    var oneValue = one.AppendPhi(new IrPhi(IrType.I16));
    oneValue.AddIncoming(new IrConstantInt(IrType.I16, 11), entry);
    new IrBuilder(one).Ret(oneValue);
    var twoValue = two.AppendPhi(new IrPhi(IrType.I16));
    twoValue.AddIncoming(new IrConstantInt(IrType.I16, 22), entry);
    new IrBuilder(two).Ret(twoValue);
    var sw = new IrSwitch(selector, @default);
    sw.AddCase(1, one);
    sw.AddCase(2, two);
    entry.Append(sw);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    var machine = InstructionSelector.TrySelect(fn, out var reason);

    Assert.That(machine, Is.Not.Null, $"switch declined: {reason}");
    MachineScheduler.Schedule(machine!);
    var allocation = LinearScanAllocator.Allocate(machine!, out var allocationReason);
    Assert.That(allocation, Is.Not.Null, $"allocation declined: {allocationReason}");
    var dispatch = machine!.Blocks.First(block => block.Label == "entry");
    var branchAt = dispatch.Instructions.FindIndex(instruction => instruction.Opcode == MOpcode.Jcc);
    Assert.That(dispatch.Instructions.Take(branchAt)
      .Count(instruction => instruction.Opcode == MOpcode.Mov), Is.EqualTo(3),
      "every successor phi value must be copied before the first branch");
    Assert.That(dispatch.Instructions.Skip(branchAt).Select(instruction => instruction.Opcode),
      Is.EqualTo(new[] { MOpcode.Jcc, MOpcode.Jmp }));
    Assert.That(machine.Blocks.SelectMany(block => block.Successors),
      Is.SupersetOf(new[] { "one", "two", "default" }));
    Assert.That(machine.Blocks.Where(block => block.Instructions.Any(i => i.Opcode == MOpcode.Cmp))
      .All(HasOnePinnedDecision), Is.True, "the scheduler requires one trailing branch decision per block");

    static bool HasOnePinnedDecision(MBlock block) => block.Instructions.Count(i => i.Opcode == MOpcode.Cmp) == 1
      && block.Instructions.TakeLast(2).Select(i => i.Opcode).SequenceEqual([MOpcode.Jcc, MOpcode.Jmp]);
  }

  [Test]
  public void Select_GivenDwordSwitch_ThenComparesHighGroupsAndLowCaseValues() {
    var selector = new IrArgument(IrType.I32, 0, "selector");
    var fn = new IrFunction("Dispatch32", IrType.Void, [selector]);
    var entry = fn.CreateBlock("entry");
    var @default = fn.CreateBlock("default");
    var minusOne = fn.CreateBlock("minusOne");
    var one = fn.CreateBlock("one");
    var highOne = fn.CreateBlock("highOne");
    new IrBuilder(@default).Ret();
    new IrBuilder(minusOne).Ret();
    new IrBuilder(one).Ret();
    new IrBuilder(highOne).Ret();
    var sw = new IrSwitch(selector, @default);
    sw.AddCase(-1, minusOne);
    sw.AddCase(1, one);
    sw.AddCase(0x0001_0002, highOne);
    entry.Append(sw);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    var machine = InstructionSelector.TrySelect(fn, out var reason);

    Assert.That(machine, Is.Not.Null, $"wide switch declined: {reason}");
    MachineScheduler.Schedule(machine!);
    var allocation = LinearScanAllocator.Allocate(machine!, out var allocationReason);
    Assert.That(allocation, Is.Not.Null, $"allocation declined: {allocationReason}");
    var decisions = machine!.Blocks.Where(block => block.Instructions.Any(i => i.Opcode == MOpcode.Cmp)).ToList();
    Assert.That(decisions.Sum(block => block.Instructions.Count(i => i.Opcode == MOpcode.Cmp)), Is.EqualTo(6),
      "three high-word groups and their three low-word cases each need one compare");
    Assert.That(decisions.All(block => block.Instructions.Count(i => i.Opcode == MOpcode.Cmp) == 1
      && block.Instructions.TakeLast(2).Select(i => i.Opcode).SequenceEqual([MOpcode.Jcc, MOpcode.Jmp])),
      Is.True, "every decision must end its own scheduler-safe machine block");
    Assert.That(machine.Blocks.SelectMany(block => block.Successors),
      Is.SupersetOf(new[] { "minusOne", "one", "highOne", "default" }));
  }

  [Test]
  public void Select_GivenUnsignedCaseSpelling_ThenMatchesTheSameSignedWordPattern() {
    var selector = new IrArgument(IrType.I16, 0, "selector");
    var fn = new IrFunction("DispatchPattern", IrType.Void, [selector]);
    var entry = fn.CreateBlock("entry");
    var @default = fn.CreateBlock("default");
    var matched = fn.CreateBlock("matched");
    new IrBuilder(@default).Ret();
    new IrBuilder(matched).Ret();
    var sw = new IrSwitch(selector, @default);
    sw.AddCase(ushort.MaxValue, matched);
    entry.Append(sw);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    var machine = InstructionSelector.TrySelect(fn, out var reason);

    Assert.That(machine, Is.Not.Null, $"bit-pattern switch declined: {reason}");
    MachineScheduler.Schedule(machine!);
    Assert.That(LinearScanAllocator.Allocate(machine!, out var allocationReason), Is.Not.Null,
      $"allocation declined: {allocationReason}");
    Assert.That(machine!.AllInstructions.SelectMany(instruction => instruction.Operands)
      .OfType<MOperand.Immediate>().Select(immediate => unchecked((ushort)immediate.Value)),
      Does.Contain(ushort.MaxValue));
  }

  [Test]
  public void Select_GivenDenseWordTable_ThenIndexedJumpUsesAn8086AddressRegister() {
    var selector = new IrArgument(IrType.I16, 0, "selector");
    var fn = new IrFunction("DispatchTable", IrType.Void, [selector]);
    var entry = fn.CreateBlock("entry");
    var @default = fn.CreateBlock("default");
    new IrBuilder(@default).Ret();
    var sw = new IrSwitch(selector, @default);
    for (var value = 0; value < 8; ++value) {
      var target = fn.CreateBlock($"case{value}");
      new IrBuilder(target).Ret();
      sw.AddCase(value, target);
    }
    entry.Append(sw);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    var machine = InstructionSelector.TrySelect(fn, out var reason,
      new SelectionTarget(Optimize: true, OptimizeSpeed: true));

    Assert.That(machine, Is.Not.Null, $"table switch declined: {reason}");
    var block = machine!.Blocks.Single(candidate =>
      candidate.Instructions.Any(instruction => instruction.Opcode == MOpcode.JmpIndexed));
    var at = block.Instructions.FindIndex(instruction => instruction.Opcode == MOpcode.JmpIndexed);
    var indexed = block.Instructions[at];
    Assert.Multiple(() => {
      Assert.That(indexed.Operands[0],
        Is.EqualTo(new MOperand.Register(MReg.Physical_(Reg.BX))),
        "JmpIndexed becomes a memory-indirect JMP on x86-16, so its table base must be BX");
      Assert.That(at, Is.GreaterThan(0));
      Assert.That(block.Instructions[at - 1].Opcode, Is.EqualTo(MOpcode.Mov));
      Assert.That(block.Instructions[at - 1].Operands,
        Is.EqualTo(new MOperand[] {
          new MOperand.Register(MReg.Physical_(Reg.BX)),
          new MOperand.Register(MReg.Physical_(Reg.AX)),
        }),
        "the normalized AX index must cross explicitly into the address-capable BX register");
    });
  }

  [Test]
  public void Select_GivenEightSparseWordCasesForSpeed_ThenBuildsABalancedDecisionTree() {
    var selector = new IrArgument(IrType.I16, 0, "selector");
    var fn = new IrFunction("DispatchTree", IrType.Void, [selector]);
    var entry = fn.CreateBlock("entry");
    var @default = fn.CreateBlock("default");
    new IrBuilder(@default).Ret();
    var sw = new IrSwitch(selector, @default);
    foreach (var value in new[] { 1, 100, 200, 300, 400, 500, 556, 600 }) {
      var target = fn.CreateBlock($"case{value}");
      new IrBuilder(target).Ret();
      sw.AddCase(value, target);
    }
    entry.Append(sw);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    var machine = InstructionSelector.TrySelect(fn, out var reason,
      new SelectionTarget(Optimize: true, OptimizeSpeed: true));

    Assert.That(machine, Is.Not.Null, $"tree switch declined: {reason}");
    var root = machine!.Blocks.Single(block => block.Label == "entry");
    Assert.Multiple(() => {
      Assert.That(root.Instructions.Where(instruction => instruction.Opcode == MOpcode.Jcc)
        .Select(instruction => instruction.Condition),
        Is.EqualTo(new[] { Condition.Equal, Condition.Greater }),
        "the root first handles equality, then divides the remaining values around its median");
      Assert.That(machine.Blocks.Count(block => block.Instructions.Any(
          instruction => instruction.Opcode == MOpcode.Cmp)),
        Is.EqualTo(8), "each case value is one decision-tree node");
    });
  }


  [TestCase(86, 16, false)]
  [TestCase(86, 17, true)]
  [TestCase(186, 16, false)]
  [TestCase(286, 8, false)]
  [TestCase(286, 9, true)]
  [TestCase(386, 9, true)]
  [TestCase(486, 9, true)]
  [TestCase(586, 16, false)]
  [TestCase(686, 17, true)]
  public void Select_GivenSparseSwitchWithDenseWindow_WhenSpeed_ThenPricesTheCluster(
      int cpu, int count, bool expectedTable) {
    var selector = new IrArgument(IrType.I16, 0, "selector");
    var fn = new IrFunction("Cluster", IrType.Void, [selector]);
    var entry = fn.CreateBlock("entry");
    var fallback = fn.CreateBlock("fallback");
    new IrBuilder(fallback).Ret();
    var sw = new IrSwitch(selector, fallback);
    // 0 and 1024 collide under every supported hash mask; the complete span is too wide.
    foreach (var value in Enumerable.Range(0, count).Append(1024)) {
      var target = fn.CreateBlock($"case{value}");
      new IrBuilder(target).Ret();
      sw.AddCase(value, target);
    }
    entry.Append(sw);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    var machine = InstructionSelector.TrySelect(fn, out var reason,
      new SelectionTarget(Optimize: true, OptimizeSpeed: true, CpuLevel: cpu));

    Assert.That(machine, Is.Not.Null, reason);
    var tables = machine!.AllInstructions.Where(i => i.Opcode == MOpcode.JmpIndexed).ToList();
    Assert.That(tables, Has.Count.EqualTo(expectedTable ? 1 : 0));
    if (expectedTable) {
      var table = tables.Single().Operands.OfType<MOperand.BlockAddressTable>().Single();
      Assert.That(table.Blocks, Is.EqualTo(Enumerable.Range(0, count).Select(i => $"case{i}")));
      Assert.That(machine.Blocks.SelectMany(block => block.Successors), Does.Contain("case1024"));
    }
    MachineScheduler.Schedule(machine);
    Assert.That(LinearScanAllocator.Allocate(machine, out var allocationReason), Is.Not.Null, allocationReason);
  }

  [Test]
  public void Select_GivenFourSparseWordCasesForSpeed_ThenKeepsTheEqualityChain() {
    var selector = new IrArgument(IrType.I16, 0, "selector");
    var fn = new IrFunction("DispatchChain", IrType.Void, [selector]);
    var entry = fn.CreateBlock("entry");
    var @default = fn.CreateBlock("default");
    new IrBuilder(@default).Ret();
    var sw = new IrSwitch(selector, @default);
    foreach (var value in new[] { 1, 100, 200, 300 }) {
      var target = fn.CreateBlock($"case{value}");
      new IrBuilder(target).Ret();
      sw.AddCase(value, target);
    }
    entry.Append(sw);

    var machine = InstructionSelector.TrySelect(fn,
      new SelectionTarget(Optimize: true, OptimizeSpeed: true));

    Assert.That(machine, Is.Not.Null);
    var decisions = machine!.AllInstructions.Where(instruction => instruction.Opcode == MOpcode.Jcc)
      .Select(instruction => instruction.Condition!.Value).ToList();
    Assert.Multiple(() => {
      Assert.That(decisions, Has.Count.EqualTo(4));
      Assert.That(decisions.Distinct(),
        Is.SubsetOf(new[] { Condition.Equal, Condition.NotEqual }),
        "a short chain needs equality decisions only, allowing layout to invert fallthroughs");
      Assert.That(machine.Blocks.Count(block => block.Instructions.Any(
          instruction => instruction.Opcode == MOpcode.Cmp)),
        Is.EqualTo(4));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenOnGotoBoundaries_ThenTheRoutedEmitterTakesFallthroughAndEveryArm(bool optimize) {
    var generator = new CodeGenerator(Bind(_onGotoProgram)) {
      Optimize = optimize,
    };

    var cpu = Cpu8086.Run(generator.EmitExecutable());

    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("Dispatch"),
      "the ON GOTO procedure must be taken by the back end");
    Assert.That(generator.BackendRoutedNames, Does.Contain("DispatchLong"),
      "the LONG-source ON GOTO procedure must be taken by the back end");
    Assert.That(cpu.Output.Trim().Replace("\r\n", "|"),
      Is.EqualTo("default|default|one|two|three|default|" +
        "longDefault|longDefault|longOne|longTwo|longDefault|longOne"));
  }
}
