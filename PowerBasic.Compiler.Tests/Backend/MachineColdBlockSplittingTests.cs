using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>O0105: the cold arm leaves the hot instruction stream without changing the CFG.</summary>
[TestFixture]
public sealed class MachineColdBlockSplittingTests {

  private static MInstr Jump(string target)
    => new(MOpcode.Jmp, [new MOperand.LabelRef(target)], MInstrEffect.None);

  private static MInstr Branch(string target)
    => new(MOpcode.Jcc, [new MOperand.LabelRef(target)],
      new MInstrEffect([], [], true, false, false, false), Condition.Less);

  private static MInstr Call(string target)
    => new(MOpcode.Call, [new MOperand.LabelRef(target)], MInstrEffect.None);

  private static MInstr Return() => new(MOpcode.Ret, [], MInstrEffect.None);

  private static (X86MachineFunction Function, MBlock Guard, MBlock Cold, MBlock Hot, MBlock Exit)
      Diamond(bool implicitCold = false, string diagnostic = "rt_print_str") {
    var function = new X86MachineFunction("work");
    var guard = new MBlock("guard");
    var cold = new MBlock("cold");
    var hot = new MBlock("hot");
    var exit = new MBlock("exit");
    guard.Instructions.Add(Branch(implicitCold ? "hot" : "cold"));
    if (!implicitCold)
      guard.Instructions.Add(Jump("hot"));
    guard.Successors.AddRange(["cold", "hot"]);
    cold.Instructions.AddRange([Call(diagnostic), Jump("exit")]);
    cold.Successors.Add("exit");
    hot.Instructions.Add(Call("work_body"));
    hot.Instructions.Add(Jump("exit"));
    hot.Successors.Add("exit");
    exit.Instructions.Add(Return());
    function.Blocks.AddRange([guard, cold, hot, exit]);
    return (function, guard, cold, hot, exit);
  }

  [TestCase("rt_print_str")]
  [TestCase("rt_raise")]
  [TestCase("rt_exit")]
  public void Run_GivenExplicitDiagnosticArm_ThenMovesItBehindTheHotBody(string diagnostic) {
    var (function, guard, cold, hot, exit) = Diamond(diagnostic: diagnostic);
    var instructions = cold.Instructions.ToArray();
    var edges = function.Blocks.ToDictionary(b => b.Label, b => b.Successors.ToArray());

    Assert.That(MachineBranchCleanup.SplitColdBlocks(function), Is.EqualTo(1));
    MachineBranchCleanup.StraightenBranches(function);

    Assert.Multiple(() => {
      Assert.That(function.Blocks, Is.EqualTo(new[] { guard, hot, exit, cold }));
      Assert.That(cold.Instructions, Is.EqualTo(instructions));
      Assert.That(guard.Instructions, Has.Count.EqualTo(1));
      Assert.That(guard.Instructions[0].Operands, Is.EqualTo(new[] { new MOperand.LabelRef("cold") }));
      foreach (var block in function.Blocks)
        Assert.That(block.Successors, Is.EqualTo(edges[block.Label]));
      Assert.That(MachineBranchCleanup.SplitColdBlocks(function), Is.Zero);
    });
  }

  [Test]
  public void Run_GivenImplicitColdFallthrough_ThenInvertsTheGuard() {
    var (function, guard, cold, hot, exit) = Diamond(implicitCold: true);
    Assert.That(MachineBranchCleanup.SplitColdBlocks(function), Is.EqualTo(1));

    Assert.Multiple(() => {
      Assert.That(function.Blocks, Is.EqualTo(new[] { guard, hot, exit, cold }));
      Assert.That(guard.Instructions.Single().Condition, Is.EqualTo((Condition)((byte)Condition.Less ^ 1)));
      Assert.That(guard.Instructions.Single().Operands, Is.EqualTo(new[] { new MOperand.LabelRef("cold") }));
    });
  }

  [TestCase("ordinary")]
  [TestCase("ambiguous")]
  [TestCase("fallthrough")]
  [TestCase("opaque")]
  [TestCase("multiple-predecessors")]
  public void Run_GivenUnprovenColdLayout_ThenLeavesItAlone(string reason) {
    var (function, _, cold, hot, exit) = Diamond(diagnostic: reason == "ordinary" ? "user_print" : "rt_print_str");
    switch (reason) {
      case "ambiguous": hot.Instructions.Insert(0, Call("rt_print_i16")); break;
      case "fallthrough": cold.Instructions.RemoveAt(1); break;
      case "opaque": hot.Instructions.Insert(0, new MInstr(MOpcode.InlineAsm, [], MInstrEffect.None)); break;
      case "multiple-predecessors":
        exit.Instructions.Clear();
        exit.Instructions.Add(Jump("cold"));
        exit.Successors.Add("cold");
        break;
    }
    var order = function.Blocks.ToArray();
    Assert.That(MachineBranchCleanup.SplitColdBlocks(function), Is.Zero);
    Assert.That(function.Blocks, Is.EqualTo(order));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void LateCleanup_GivenDiagnosticArm_ThenOnlyOptimizedPipelineSplitsIt(bool optimize) {
    var (function, guard, cold, hot, exit) = Diamond(implicitCold: true);
    if (optimize)
      MachineOptimizationState.Mark(function);
    PostRegisterAllocationPeepholes.Run(function, new Dictionary<int, Reg>());
    Assert.That(function.Blocks, Is.EqualTo(optimize
      ? new[] { guard, hot, exit, cold } : new[] { guard, cold, hot, exit }));
    if (optimize) {
      PostRegisterAllocationPeepholes.Run(function, new Dictionary<int, Reg>());
      Assert.That(function.Blocks, Is.EqualTo(new[] { guard, hot, exit, cold }));
    }
  }

  [TestCase(-1, false, 0, 7)]
  [TestCase(1, false, 0, 9)]
  [TestCase(-1, false, 60, 7)]
  [TestCase(1, false, 60, 9)]
  [TestCase(-1, true, 60, 7)]
  [TestCase(1, true, 60, 9)]
  public void Emit_GivenSplitColdArm_ThenRelaxationAndBothBranchOutcomesAreCorrect(
      int input, bool allow386, int padding, int expected) {
    var (function, guard, cold, hot, _) = Diamond();
    guard.Instructions.Insert(0, new MInstr(MOpcode.Cmp,
      [new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word)), new MOperand.Immediate(0)],
      new MInstrEffect([], [0], false, true, false, false)));
    for (var i = 0; i < padding; ++i)
      hot.Instructions.Insert(0, new MInstr(MOpcode.Mov,
        [new MOperand.Register(MReg.Physical_(Reg.BX, MRegSize.Word)), new MOperand.Immediate(i)],
        new MInstrEffect([0], [], false, false, false, false)));

    Assert.That(MachineBranchCleanup.SplitColdBlocks(function), Is.EqualTo(1));
    MachineBranchCleanup.StraightenBranches(function);
    var asm = new Assembler { EnableJumpRelaxation = true, Allow386Jcc = allow386 };
    var work = asm.DefineLabel("work");
    var diagnostic = asm.DefineLabel("rt_print_str");
    var normal = asm.DefineLabel("work_body");
    asm.Mov(Reg.SP, (Imm)0x4000);
    asm.Mov(Reg.AX, (Imm)input);
    asm.Call(work);
    asm.Mov(Reg.AH, (Imm)0x4C);
    asm.Int(0x21);
    asm.MarkLabel(work);
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 0,
      name => name == "rt_print_str" ? diagnostic : normal);
    asm.MarkLabel(diagnostic);
    asm.Mov(Reg.AX, (Imm)7);
    asm.Ret();
    asm.MarkLabel(normal);
    asm.Mov(Reg.AX, (Imm)9);
    asm.Ret();

    var image = asm.ToPostLinkRelocatable();
    var coldOffset = image.AllBoundLabels.Single(label => label.Name == cold.Label).Offset;
    var branch = image.RelativeFixups.Single(fixup => fixup.Kind == AsmRelativeFixupKind.Conditional);
    Assert.Multiple(() => {
      Assert.That(branch.TargetOffset, Is.EqualTo(coldOffset));
      Assert.That(branch.EncodedLength, Is.EqualTo(padding == 0 ? 2 : allow386 ? 4 : 5));
      Assert.That(branch.Condition, Is.EqualTo((byte)Condition.Less));
      Assert.That(Cpu8086.Run(image.Image).ExitCode, Is.EqualTo(expected));
    });
  }

  [Test]
  public void Execute_GivenDiagnosticLoopExit_ThenAllObjectivesPreserveOutput([Values] Dialect dialect) {
    // Line-numbered common subset, including the interpreter dialects.
    const string source = """
      10 S%=0
      20 FOR I%=1 TO 4
      30 IF I%=3 THEN GOTO 70
      40 S%=S%+I%
      50 GOTO 90
      70 PRINT "COLD"
      80 GOTO 100
      90 NEXT I%
      100 PRINT S%
      110 END
      """;

    (string Output, int ExitCode) Observe(bool optimize, bool speed, bool size) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, $"{dialect} bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = speed, OptimizeSize = size };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, $"{dialect} codegen: " + string.Join("; ", generator.Errors));
      var cpu = Cpu8086.Run(image);
      return (cpu.Output, cpu.ExitCode);
    }

    var baseline = Observe(false, false, false);
    Assert.Multiple(() => {
      Assert.That(baseline.ExitCode, Is.Zero);
      Assert.That(baseline.Output.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "COLD", "3" }));
      Assert.That(Observe(true, false, false), Is.EqualTo(baseline));
      Assert.That(Observe(true, true, false), Is.EqualTo(baseline));
      Assert.That(Observe(true, false, true), Is.EqualTo(baseline));
    });
  }

  [Test]
  public void Run_GivenAnExclusiveDiagnosticChain_ThenMovesBothBlocksButNotTheirJoin() {
    var (function, guard, cold, hot, exit) = Diamond(implicitCold: true);
    var detail = new MBlock("detail");
    detail.Instructions.AddRange(cold.Instructions);
    detail.Successors.Add("exit");
    cold.Instructions.Clear();
    cold.Instructions.Add(Jump(detail.Label));
    cold.Successors.Clear();
    cold.Successors.Add(detail.Label);
    function.Blocks.Insert(2, detail);

    Assert.That(MachineBranchCleanup.SplitColdBlocks(function), Is.EqualTo(2));
    Assert.Multiple(() => {
      Assert.That(function.Blocks, Is.EqualTo(new[] { guard, hot, exit, cold, detail }));
      Assert.That(guard.Instructions.Single().Operands, Is.EqualTo(new[] { new MOperand.LabelRef("cold") }));
      Assert.That(cold.Successors, Is.EqualTo(new[] { "detail" }));
      Assert.That(detail.Successors, Is.EqualTo(new[] { "exit" }));
    });
  }

  [TestCase(0.01, 0.99, 1)]
  [TestCase(0.2, 0.8, 1)]
  [TestCase(0.21, 0.79, 0)]
  [TestCase(0.5, 0.5, 0)]
  [TestCase(double.NaN, 0.8, 0)]
  public void Run_GivenEdgeProbabilities_ThenOnlyStronglyBiasedArmsMove(
      double coldProbability, double hotProbability, int expected) {
    var (function, guard, cold, hot, exit) = Diamond(diagnostic: "ordinary_work");
    var probabilities = new Dictionary<(string Source, string Target), double> {
      [(guard.Label, cold.Label)] = coldProbability,
      [(guard.Label, hot.Label)] = hotProbability,
    };
    Assert.That(MachineBranchCleanup.SplitColdBlocks(function, probabilities), Is.EqualTo(expected));
    Assert.That(function.Blocks, Is.EqualTo(expected == 1
      ? new[] { guard, hot, exit, cold } : new[] { guard, cold, hot, exit }));
  }

  [Test]
  public void Run_GivenAnIncompleteProbabilityMap_ThenDoesNotInventTheMissingEdge() {
    var (function, guard, cold, _, _) = Diamond();
    var probabilities = new Dictionary<(string Source, string Target), double> {
      [(guard.Label, cold.Label)] = 0.01,
    };
    Assert.That(MachineBranchCleanup.SplitColdBlocks(function, probabilities), Is.Zero);
  }

  [Test]
  public void Run_GivenBranchingColdRegion_ThenMovesInternalJoinButNotSharedJoin() {
    var (function, guard, cold, hot, exit) = Diamond();
    var left = new MBlock("left");
    var right = new MBlock("right");
    var join = new MBlock("cold.join");
    cold.Instructions.RemoveAt(1);
    cold.Instructions.AddRange([Branch(left.Label), Jump(right.Label)]);
    cold.Successors.Clear();
    cold.Successors.AddRange([left.Label, right.Label]);
    foreach (var arm in new[] { left, right }) {
      arm.Instructions.AddRange([Call("detail"), Jump(join.Label)]);
      arm.Successors.Add(join.Label);
    }
    join.Instructions.Add(Jump(exit.Label));
    join.Successors.Add(exit.Label);
    function.Blocks.InsertRange(2, [left, right, join]);

    Assert.That(MachineBranchCleanup.SplitColdBlocks(function), Is.EqualTo(4));
    Assert.That(function.Blocks, Is.EqualTo(new[] { guard, hot, exit, cold, left, right, join }));
  }

  [TestCase(true, false)]
  [TestCase(false, false)]
  [TestCase(true, true)]
  public void Select_GivenEarlyReturn_ThenOnlyOptimizedTransparentFunctionsCarryColdEstimates(
      bool optimize, bool opaque) {
    var condition = new IrArgument(IrType.I1, 0, "ok");
    var function = new IrFunction("work", IrType.Void, [condition]) { HasErrorHandler = opaque };
    var entry = function.CreateBlock("entry");
    var cold = function.CreateBlock("cold");
    var hot = function.CreateBlock("hot");
    var end = function.CreateBlock("end");
    entry.Append(new IrCondBr(condition, hot, cold));
    cold.Append(new IrRet());
    hot.Append(new IrBr(end));
    end.Append(new IrRet());

    var machine = InstructionSelector.TrySelect(function, new SelectionTarget(Optimize: optimize));
    Assert.That(machine, Is.Not.Null);
    var estimates = machine!.LayoutEdgeProbabilities;
    if (optimize && !opaque) {
      Assert.That(estimates, Is.Not.Null);
      Assert.That(estimates![("entry", "cold")], Is.EqualTo(0.2).Within(1e-12));
      MachineBranchCleanup.Run(machine);
      Assert.That(machine.Blocks[^1].Label, Is.EqualTo("cold"));
      Assert.That(machine.Blocks[^1].IsCold, Is.True);
      MachineBranchCleanup.Run(machine);
      Assert.That(machine.Blocks[^1].Label, Is.EqualTo("cold"));
    } else
      Assert.That(estimates, Is.Null.Or.Empty);
  }
}
