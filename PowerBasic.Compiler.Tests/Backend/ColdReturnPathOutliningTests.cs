using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class ColdReturnPathOutliningTests {

  [TestCase(true)]
  [TestCase(false)]
  public void Guard_GivenInterleavedExit_WhenOptimized_ThenHotArmFallsThrough(bool explicitJump) {
    var (function, guard, cold, hot) = GuardedReturn(explicitJump);
    var exitInstructions = cold.Instructions.ToArray();
    var bodyInstructions = hot.Instructions.ToArray();

    Optimize(function);

    Assert.Multiple(() => {
      Assert.That(function.Blocks, Is.EqualTo(new[] { guard, hot, cold }));
      Assert.That(guard.Instructions, Has.Count.EqualTo(1));
      Assert.That(guard.Instructions[0].Condition, Is.EqualTo(Condition.NotEqual));
      Assert.That(guard.Instructions[0].Operands, Is.EqualTo(new[] { new MOperand.LabelRef("cold") }));
      Assert.That(guard.Successors, Is.EqualTo(new[] { "hot", "cold" }));
      Assert.That(cold.Instructions, Is.EqualTo(exitInstructions));
      Assert.That(hot.Instructions, Is.EqualTo(bodyInstructions));
    });
    Assert.That(Optimize(function), Is.Zero, "placement must be idempotent");
  }

  [Test]
  public void Guards_GivenTwoEarlyReturns_WhenOptimized_ThenBothExitsFollowTheHotBody() {
    var (function, guard, cold, hot) = GuardedReturn(false);
    var secondGuard = new MBlock("second");
    var secondExit = new MBlock("second.exit");
    secondExit.Instructions.Add(Return());
    secondGuard.Successors.AddRange(["second.exit", "hot"]);
    secondGuard.Instructions.Add(Branch("second.exit", Condition.Equal));
    secondGuard.Instructions.Add(Jump("hot"));
    guard.Successors[0] = "second";
    guard.Instructions[0] = Branch("second", Condition.Equal);
    function.Blocks.InsertRange(2, [secondGuard, secondExit]);

    Optimize(function);

    Assert.Multiple(() => {
      Assert.That(function.Blocks, Is.EqualTo(new[] { guard, secondGuard, hot, cold, secondExit }));
      Assert.That(guard.Instructions.Single().Operands, Is.EqualTo(new[] { new MOperand.LabelRef("cold") }));
      Assert.That(secondGuard.Instructions.Single().Operands,
        Is.EqualTo(new[] { new MOperand.LabelRef("second.exit") }));
      Assert.That(secondGuard.Instructions.Single().Condition, Is.EqualTo(Condition.Equal));
    });
  }

  [TestCase(1UL, 100UL, true)]
  [TestCase(100UL, 1UL, false)]
  [TestCase(0UL, 0UL, false)]
  public void Guard_GivenMeasuredCounts_WhenOptimized_ThenOnlyTheColderReturnMoves(
      ulong coldCount, ulong hotCount, bool moves) {
    var (function, guard, cold, hot) = GuardedReturn(false);
    cold.ExecutionCount = coldCount;
    hot.ExecutionCount = hotCount;

    Optimize(function);

    Assert.That(function.Blocks, Is.EqualTo(moves ? new[] { guard, hot, cold } : new[] { guard, cold, hot }));
  }

  [Test]
  public void Guard_GivenEqualUnprofiledReturns_WhenOptimized_ThenNeitherIsAssumedCold() {
    var (function, guard, cold, hot) = GuardedReturn(false);
    hot.Instructions.RemoveAt(0);

    Optimize(function);

    Assert.That(function.Blocks, Is.EqualTo(new[] { guard, cold, hot }));
  }

  [Test]
  public void Guard_GivenInlineAssembly_WhenOptimized_ThenNoReturnIsMoved() {
    var (function, guard, cold, hot) = GuardedReturn(false);
    hot.Instructions.Insert(0, new MInstr(MOpcode.InlineAsm, [], MInstrEffect.None));

    Optimize(function);

    Assert.That(function.Blocks, Is.EqualTo(new[] { guard, cold, hot }));
  }

  [Test]
  public void Guard_GivenPartialCounts_WhenOptimized_ThenNoColdnessIsInferred() {
    var (function, guard, cold, hot) = GuardedReturn(false);
    hot.ExecutionCount = 100;

    Assert.That(MachineBranchCleanup.OutlineColdReturns(function), Is.Zero);
    Assert.That(function.Blocks, Is.EqualTo(new[] { guard, cold, hot }));
  }

  [Test]
  public void Guard_GivenAnAddressTakenExit_WhenOptimized_ThenItIsNotMoved() {
    var (function, guard, cold, hot) = GuardedReturn(false);
    hot.Instructions.Insert(0, new MInstr(MOpcode.Push, [new MOperand.BlockOffset(cold.Label)], MInstrEffect.None));

    Assert.That(MachineBranchCleanup.OutlineColdReturns(function), Is.Zero);
    Assert.That(function.Blocks, Is.EqualTo(new[] { guard, cold, hot }));
  }

  [Test]
  public void Guard_GivenAnExitWithAnotherPredecessor_WhenOptimized_ThenItIsNotMoved() {
    var (function, guard, cold, hot) = GuardedReturn(false);
    var other = new MBlock("other");
    other.Successors.Add(cold.Label);
    other.Instructions.Add(Jump(cold.Label));
    function.Blocks.Add(other);

    Assert.That(MachineBranchCleanup.OutlineColdReturns(function), Is.Zero);
    Assert.That(function.Blocks, Is.EqualTo(new[] { guard, cold, hot, other }));
  }

  [Test]
  public void Guard_GivenAnImplicitFunctionEnd_WhenOptimized_ThenNoFallthroughIsIntroduced() {
    var (function, guard, cold, hot) = GuardedReturn(false);
    hot.Instructions.RemoveAt(hot.Instructions.Count - 1);

    Assert.That(MachineBranchCleanup.OutlineColdReturns(function), Is.Zero);
    Assert.That(function.Blocks, Is.EqualTo(new[] { guard, cold, hot }));
  }

  [Test]
  public void Guard_GivenUnoptimizedFunction_WhenPostAllocationRuns_ThenLayoutIsUnchanged() {
    var (function, guard, cold, hot) = GuardedReturn(false);

    Assert.That(PostRegisterAllocationPeepholes.Run(function, new Dictionary<int, Reg>()), Is.Zero);
    Assert.That(function.Blocks, Is.EqualTo(new[] { guard, cold, hot }));
  }

  [Test]
  public void Guard_GivenUnprofiledExitWithoutSpeedObjective_WhenOptimized_ThenO0094PlacementStays() {
    var (function, guard, cold, hot) = GuardedReturn(false);
    function.PrefersSpeedLayout = false;

    Optimize(function);

    Assert.That(function.Blocks, Is.EqualTo(new[] { guard, cold, hot }));
  }

  [Test]
  public void Guard_GivenBothExitPaths_WhenExecuted_ThenOutputMatchesUnoptimizedCode() {
    const string source = """
      SUB Work(BYVAL n%) NOINLINE
        IF n% < 0 THEN EXIT SUB
        IF n% = 0 THEN EXIT SUB
        PRINT "body"; n%
      END SUB
      Work -1
      Work 0
      Work 7
      Work 9
      END
      """;

    string Execute(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
        "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty);
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty);
      Assert.That(generator.BackendRoutedNames, Does.Contain("Work"));
      return Cpu8086.Run(image).Output;
    }

    var plain = Execute(false);
    Assert.That(Execute(true), Is.EqualTo(plain));
    Assert.That(plain.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "body", "7", "body", "9" }));
  }

  private static (X86MachineFunction Function, MBlock Guard, MBlock Cold, MBlock Hot) GuardedReturn(
      bool explicitJump) {
    // Unprofiled early returns are O0369's to move only under a SPEED objective.
    var function = new X86MachineFunction("work") { PrefersSpeedLayout = true };
    var guard = new MBlock("guard");
    var cold = new MBlock("cold");
    var hot = new MBlock("hot");
    guard.Successors.AddRange(["hot", "cold"]);
    guard.Instructions.Add(Branch("hot", Condition.Equal));
    if (explicitJump)
      guard.Instructions.Add(Jump("cold"));
    cold.Instructions.Add(Return());
    hot.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("rt_log")], MInstrEffect.None));
    hot.Instructions.Add(Return());
    function.Blocks.AddRange([guard, cold, hot]);
    return (function, guard, cold, hot);
  }

  private static MInstr Branch(string target, Condition condition)
    => new(MOpcode.Jcc, [new MOperand.LabelRef(target)],
      new MInstrEffect([], [], true, false, false, false), condition);

  private static MInstr Jump(string target)
    => new(MOpcode.Jmp, [new MOperand.LabelRef(target)], MInstrEffect.None);

  private static MInstr Return() => new(MOpcode.Ret, [], MInstrEffect.None);

  private static int Optimize(X86MachineFunction function) {
    MachineOptimizationState.Mark(function);
    return PostRegisterAllocationPeepholes.Run(function, new Dictionary<int, Reg>());
  }
}
