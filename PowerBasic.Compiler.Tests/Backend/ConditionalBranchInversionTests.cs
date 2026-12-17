using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class ConditionalBranchInversionTests {

  private static MInstr Jump(string target) => new(MOpcode.Jmp, [new MOperand.LabelRef(target)], MInstrEffect.None);

  private static MInstr Ret() => new(MOpcode.Ret, [], MInstrEffect.None);

  private static MInstr Set(int value) => new(MOpcode.Mov,
    [new MOperand.Register(MReg.Physical_(Reg.AX)), new MOperand.Immediate(value)],
    new MInstrEffect([0], [], false, false, false, false));

  private static X86MachineFunction Diamond(bool returns = false, int firstSize = 4, int secondSize = 1,
      Condition condition = Condition.NotEqual) {
    var function = new X86MachineFunction("test");
    var entry = new MBlock("entry");
    var first = new MBlock("first");
    var second = new MBlock("second");
    var join = new MBlock("join");
    entry.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(second.Label)],
      new MInstrEffect([], [], true, false, false, false), condition, [Reg.CX]));
    entry.Successors.AddRange([first.Label, second.Label]);
    for (var i = 0; i < firstSize; ++i)
      first.Instructions.Add(Set(10 + i));
    first.Instructions.Add(Jump(join.Label));
    first.Successors.Add(join.Label);
    for (var i = 0; i < secondSize; ++i)
      second.Instructions.Add(Set(20 + i));
    if (returns)
      second.Instructions.Add(Ret());
    else
      second.Successors.Add(join.Label);
    join.Instructions.Add(Ret());
    function.Blocks.AddRange([entry, first, second, join]);
    return function;
  }

  private static void AssertInverted(X86MachineFunction function, Condition expected) {
    Assert.That(function.Blocks.Select(block => block.Label), Is.EqualTo(new[] { "entry", "second", "first", "join" }));
    var branch = function.Blocks[0].Instructions[^1];
    Assert.Multiple(() => {
      Assert.That(branch.Condition, Is.EqualTo(expected));
      Assert.That(branch.Operands, Is.EqualTo(new MOperand[] { new MOperand.LabelRef("first") }));
      Assert.That(branch.Effect.ReadsFlags, Is.True);
      Assert.That(branch.Clobbers, Is.EqualTo(new[] { Reg.CX }));
      Assert.That(function.Blocks[0].Successors, Is.EquivalentTo(new[] { "first", "second" }));
      Assert.That(function.Blocks[2].Successors, Is.EqualTo(new[] { "join" }));
      Assert.That(function.Blocks[2].Instructions.Any(i => i.Opcode == MOpcode.Jmp), Is.False);
    });
  }

  [Test]
  public void Run_GivenShorterReturningArm_WhenOptimized_ThenInvertsAndRemovesClosingJump() {
    var function = Diamond(returns: true);
    var first = function.Blocks[1].Instructions.SkipLast(1).ToArray();
    var second = function.Blocks[2].Instructions.ToArray();

    MachineBranchCleanup.Run(function);

    AssertInverted(function, Condition.Equal);
    Assert.That(function.Blocks[2].Instructions, Is.EqualTo(first));
    Assert.That(function.Blocks[1].Instructions, Is.EqualTo(second));
    Assert.That(function.AllInstructions.Any(i => i.Opcode == MOpcode.Jmp), Is.False);
  }

  [Test]
  public void Run_GivenShorterReturningArm_WhenSpeedObjective_ThenO0369OutlinesItInstead() {
    var function = Diamond(returns: true);
    function.PrefersSpeedLayout = true;

    MachineBranchCleanup.Run(function);

    Assert.That(function.Blocks.Select(block => block.Label), Is.EqualTo(new[] { "entry", "first", "join", "second" }));
    Assert.That(MachineBranchCleanup.Run(function), Is.Zero, "the SPEED placement is stable");
  }

  [Test]
  public void Run_GivenShorterConvergingArm_WhenOptimized_ThenMovesRatherThanDeletesClosingJump() {
    var function = Diamond();
    MachineBranchCleanup.Run(function);

    AssertInverted(function, Condition.Equal);
    Assert.That(function.Blocks[1].Instructions[^1].Operands,
      Is.EqualTo(new MOperand[] { new MOperand.LabelRef("join") }));
    Assert.That(function.AllInstructions.Count(i => i.Opcode == MOpcode.Jmp), Is.EqualTo(1));
    Assert.That(MachineBranchCleanup.Run(function), Is.Zero, "repeated late cleanup must not swap back");
  }

  [Test]
  public void Run_GivenExplicitEdges_WhenOptimized_ThenInvertsWithoutAddingAnotherJump() {
    var function = Diamond();
    function.Blocks[0].Instructions.Add(Jump("first"));
    function.Blocks[2].Instructions.Add(Jump("join"));
    MachineBranchCleanup.Run(function);
    AssertInverted(function, Condition.Equal);
    Assert.That(function.AllInstructions.Count(i => i.Opcode == MOpcode.Jmp), Is.EqualTo(1));
  }

  [Test]
  public void Emit_GivenReturningArm_WhenInverted_ThenTheShortEncodingAndDestinationAreCorrect() {
    static byte[] Emit(X86MachineFunction function) {
      var assembler = new Assembler { EnableJumpRelaxation = true };
      MachineEmitter.Emit(assembler, function, new Dictionary<int, Reg>());
      return assembler.ToArray();
    }

    var function = Diamond(returns: true);
    var before = Emit(function);
    MachineBranchCleanup.Run(function);
    var after = Emit(function);

    Assert.That(after.Length, Is.EqualTo(before.Length - 2), "one short JMP disappeared");
    Assert.That(after[0], Is.EqualTo(0x74), "JE, the complement of JNE");
    var target = 2 + (sbyte)after[1];
    Assert.That(after[target..(target + 3)], Is.EqualTo(new byte[] { 0xB8, 10, 0 }),
      "the taken edge still enters the original first arm");
    Assert.That(after[2..6], Is.EqualTo(new byte[] { 0xB8, 20, 0, 0xC3 }),
      "fallthrough enters the returning second arm");
  }

  [Test]
  public void Run_GivenEveryX86Condition_WhenInverted_ThenComplementsTheEncoding() {
    for (var cc = 0; cc < 16; ++cc) {
      var function = Diamond(condition: (Condition)cc);
      MachineBranchCleanup.Run(function);
      AssertInverted(function, (Condition)(cc ^ 1));
    }
  }

  [TestCase(1, 100, true)]
  [TestCase(100, 1, false)]
  public void Run_GivenMeasuredArmCounts_WhenOptimized_ThenProfileTakesPrecedence(
      int firstCount, int secondCount, bool expectedInversion) {
    var function = Diamond(firstSize: expectedInversion ? 1 : 4, secondSize: expectedInversion ? 4 : 1);
    function.Blocks[1].ExecutionCount = (ulong)firstCount;
    function.Blocks[2].ExecutionCount = (ulong)secondCount;
    MachineBranchCleanup.Run(function);
    Assert.That(function.Blocks[0].Instructions[^1].Condition,
      Is.EqualTo(expectedInversion ? Condition.Equal : Condition.NotEqual));
  }

  [TestCase(2, 2)]
  [TestCase(1, 2)]
  public void Run_GivenNoSizeImprovement_WhenOptimized_ThenKeepsTheLayout(int first, int second) {
    var function = Diamond(firstSize: first, secondSize: second);
    MachineBranchCleanup.Run(function);
    Assert.That(function.Blocks[0].Instructions[^1].Condition, Is.EqualTo(Condition.NotEqual));
  }

  [TestCase("shared")]
  [TestCase("address")]
  [TestCase("inline")]
  [TestCase("wrong-successor")]
  public void Run_GivenUnprovedArmLayout_WhenOptimized_ThenDoesNotInvert(string reason) {
    var function = Diamond();
    var extra = new MBlock("extra");
    switch (reason) {
      case "shared":
        extra.Instructions.Add(Jump("second"));
        extra.Successors.Add("second");
        break;
      case "address":
        extra.Instructions.Add(new MInstr(MOpcode.Mov,
          [new MOperand.Register(MReg.Physical_(Reg.AX)), new MOperand.BlockOffset("second")], MInstrEffect.None));
        break;
      case "inline":
        extra.Instructions.Add(new MInstr(MOpcode.InlineAsm, [], MInstrEffect.None));
        break;
      case "wrong-successor":
        function.Blocks[2].Successors.Clear();
        break;
    }
    extra.Instructions.Add(Ret());
    function.Blocks.Add(extra);
    MachineBranchCleanup.Run(function);
    Assert.That(function.Blocks[0].Instructions[^1].Condition, Is.EqualTo(Condition.NotEqual));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void PostAllocation_GivenOptimizerGate_WhenRun_ThenOnlyOptimizedLayoutChanges(bool optimize) {
    var function = Diamond();
    // The post-allocation pass can also remove overwritten immediate moves; use measured counts
    // to isolate the layout decision from that earlier optimization.
    function.Blocks[1].ExecutionCount = 1;
    function.Blocks[2].ExecutionCount = 10;
    if (optimize)
      MachineOptimizationState.Mark(function);
    PostRegisterAllocationPeepholes.Run(function, new Dictionary<int, Reg>());
    Assert.That(function.Blocks[0].Instructions[^1].Condition,
      Is.EqualTo(optimize ? Condition.Equal : Condition.NotEqual));
  }
}
