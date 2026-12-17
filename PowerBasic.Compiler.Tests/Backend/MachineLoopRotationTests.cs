using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>The SPEED-only machine rotation that keeps one entry guard and moves later tests to the latch.</summary>
[TestFixture]
public sealed class MachineLoopRotationTests {

  private static readonly MReg _counter = MReg.Virtual(0);

  private static MInstr Compare() => new(MOpcode.Cmp,
    [new MOperand.Register(_counter), new MOperand.Immediate(1000)],
    new MInstrEffect([], [0], false, true, false, false));

  private static MInstr JumpIf(string target) => new(MOpcode.Jcc, [new MOperand.LabelRef(target)],
    new MInstrEffect([], [], true, false, false, false), Condition.Less);

  private static MInstr Jump(string target) => new(MOpcode.Jmp, [new MOperand.LabelRef(target)], MInstrEffect.None);

  private static X86MachineFunction PreTestedLoop() {
    var function = new X86MachineFunction("main") { VirtualRegisterCount = 1 };
    var entry = new MBlock("entry");
    var header = new MBlock("header");
    var body = new MBlock("body");
    var exit = new MBlock("exit");
    entry.Instructions.Add(Jump("header"));
    entry.Successors.Add("header");
    header.Instructions.AddRange([Compare(), JumpIf("body"), Jump("exit")]);
    header.Successors.AddRange(["body", "exit"]);
    body.Instructions.Add(new MInstr(MOpcode.Add,
      [new MOperand.Register(_counter), new MOperand.Immediate(1)],
      new MInstrEffect([0], [0], false, true, false, false)));
    body.Instructions.Add(Jump("header"));
    body.Successors.Add("header");
    exit.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.AddRange([entry, header, body, exit]);
    return function;
  }

  [Test]
  public void Run_GivenNullFunction_ThenThrows()
    => Assert.Throws<ArgumentNullException>(() => MachineLoopRotation.Run(null!));

  [Test]
  public void Run_GivenCanonicalPreTestedLoop_ThenLatchRepeatsTheGuardAndBranchesToTheBody() {
    var function = PreTestedLoop();

    Assert.That(MachineLoopRotation.Run(function), Is.EqualTo(1));

    var body = function.Blocks.Single(block => block.Label == "body");
    Assert.Multiple(() => {
      Assert.That(body.Instructions.Select(instruction => instruction.Opcode).TakeLast(3),
        Is.EqualTo(new[] { MOpcode.Cmp, MOpcode.Jcc, MOpcode.Jmp }));
      Assert.That(body.Successors, Is.EqualTo(new[] { "body", "exit" }));
      Assert.That(((MOperand.LabelRef)body.Instructions[^2].Operands[0]).Name, Is.EqualTo("body"));
      Assert.That(((MOperand.LabelRef)body.Instructions[^1].Operands[0]).Name, Is.EqualTo("exit"));
    });
  }

  [TestCase(false, null, false)]
  [TestCase(true, null, true)]
  [TestCase(false, true, true)]
  [TestCase(true, false, true)]
  [TestCase(null, false, false)]
  public void Run_GivenLoopAlignmentPreferences_ThenRotationAndCloningPreserveEligibleTargets(
      bool? headerPreference, bool? bodyPreference, bool? expected) {
    var function = PreTestedLoop();
    function.Blocks.Single(block => block.Label == "header").LoopAlignmentPreference = headerPreference;
    function.Blocks.Single(block => block.Label == "body").LoopAlignmentPreference = bodyPreference;

    Assert.That(MachineLoopRotation.Run(function), Is.EqualTo(1));
    Assert.That(function.Clone().Blocks.Single(block => block.Label == "body").LoopAlignmentPreference,
      Is.EqualTo(expected));
  }

  [Test]
  public void Run_GivenMultiCompareGuard_ThenCompleteOrderedGuardIsRepeated() {
    var function = PreTestedLoop();
    var header = function.Blocks.Single(block => block.Label == "header");
    var body = function.Blocks.Single(block => block.Label == "body");
    header.Instructions.Insert(1, JumpIf("exit"));

    Assert.That(MachineLoopRotation.Run(function), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(body.Instructions.TakeLast(header.Instructions.Count).Select(i => i.Opcode),
        Is.EqualTo(header.Instructions.Select(i => i.Opcode)));
      Assert.That(body.Instructions.TakeLast(header.Instructions.Count).Select(i => i.Operands),
        Is.EqualTo(header.Instructions.Select(i => i.Operands)));
      Assert.That(body.Successors, Is.EqualTo(header.Successors));
      Assert.That(header.Instructions.Count, Is.EqualTo(4));
    });
    Assert.That(MachineLoopRotation.Run(function), Is.Zero);
  }

  [Test]
  public void Run_GivenASecondGuardBlock_ThenItsEdgesAreCloned() {
    var function = PreTestedLoop();
    var header = function.Blocks.Single(block => block.Label == "header");
    var body = function.Blocks.Single(block => block.Label == "body");
    var check = new MBlock("check");
    check.Instructions.AddRange([Compare(), JumpIf("body"), Jump("exit")]);
    check.Successors.AddRange(["body", "exit"]);
    header.Instructions[1] = JumpIf("check");
    header.Successors[0] = "check";
    function.Blocks.Add(check);

    Assert.That(MachineLoopRotation.Run(function), Is.EqualTo(1));
    var clonedCheck = function.Blocks.Single(block => block.Label != "check"
      && block.Label.StartsWith("check.rotated", StringComparison.Ordinal));
    Assert.Multiple(() => {
      Assert.That(header.Successors, Is.EqualTo(new[] { "check", "exit" }));
      Assert.That(body.Successors, Is.EqualTo(new[] { clonedCheck.Label, "exit" }));
      Assert.That(clonedCheck.Successors, Is.EqualTo(check.Successors));
      Assert.That(clonedCheck.Instructions.Select(i => i.Opcode), Is.EqualTo(check.Instructions.Select(i => i.Opcode)));
    });
  }

  [Test]
  public void Run_GivenBalancedX87Compare_ThenTheCompleteTestIsRepeated() {
    var function = PreTestedLoop();
    var header = function.Blocks.Single(block => block.Label == "header");
    var body = function.Blocks.Single(block => block.Label == "body");
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX));
    var cell = new MOperand.StackSlot(0, MRegSize.Qword);
    header.Instructions.RemoveAt(0);
    header.Instructions.InsertRange(0, [
      new MInstr(MOpcode.Fld, [cell], MInstrEffect.None),
      new MInstr(MOpcode.Fcomp, [cell], MInstrEffect.None),
      new MInstr(MOpcode.FstswAx, [ax], MInstrEffect.None, clobbers: [Reg.AX]),
      new MInstr(MOpcode.Sahf, [ax], MInstrEffect.None),
    ]);

    Assert.That(MachineLoopRotation.Run(function), Is.EqualTo(1));
    Assert.That(body.Instructions.TakeLast(header.Instructions.Count).Select(i => i.Opcode),
      Is.EqualTo(header.Instructions.Select(i => i.Opcode)));
    Assert.That(body.Instructions[^4].Clobbers, Is.EqualTo(new[] { Reg.AX }));
  }

  [Test]
  public void Run_GivenAHeaderThatComputesItsCondition_ThenItStaysUnrotated() {
    var function = PreTestedLoop();
    var header = function.Blocks.Single(block => block.Label == "header");
    header.Instructions.Insert(0, new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Virtual(1)), new MOperand.Register(_counter)],
      new MInstrEffect([0], [1], false, false, false, false)));

    Assert.That(MachineLoopRotation.Run(function), Is.Zero);
    Assert.That(function.Blocks.Single(block => block.Label == "body").Successors, Is.EqualTo(new[] { "header" }));
  }

  [Test]
  public void Run_GivenOpaqueInlineAssembly_ThenItStaysUnrotated() {
    var function = PreTestedLoop();
    var body = function.Blocks.Single(block => block.Label == "body");
    body.Instructions.Insert(0, new MInstr(MOpcode.InlineAsm, [], MInstrEffect.None));

    Assert.That(MachineLoopRotation.Run(function), Is.Zero);
    Assert.That(body.Successors, Is.EqualTo(new[] { "header" }));
  }

  [Test]
  public void Run_GivenTwoBackEdges_ThenItStaysUnrotated() {
    var function = PreTestedLoop();
    var secondLatch = new MBlock("second.latch");
    secondLatch.Instructions.Add(Jump("header"));
    secondLatch.Successors.Add("header");
    function.Blocks.Add(secondLatch);

    Assert.That(MachineLoopRotation.Run(function), Is.Zero);
  }
}
