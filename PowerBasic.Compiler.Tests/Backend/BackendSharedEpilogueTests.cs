using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendSharedEpilogueTests {

  private static X86MachineFunction Exits(int count, bool optimize) {
    var function = new X86MachineFunction("exits");
    for (var i = 0; i < count; ++i) {
      var block = new MBlock($"exit{i}");
      block.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
      function.Blocks.Add(block);
    }
    if (optimize)
      MachineOptimizationState.Mark(function);
    return function;
  }

  [TestCase(true, 0, 1, 2)]
  [TestCase(true, 2, 1, 2)]
  [TestCase(false, 0, 3, 0)]
  [TestCase(false, 2, 3, 0)]
  public void Emit_GivenThreeFramedExits_ThenOnlyOptimizedExitsShare(
      bool optimize, int cleanup, int copies, int jumps) {
    var asm = new Assembler();
    MachineEmitter.EmitFunction(asm, Exits(3, optimize), new Dictionary<int, Reg>(), [], cleanup);
    var references = asm.LabelReferences().ToArray();
    var code = asm.ToArray();
    var teardownBytes = cleanup == 0 ? 4 : 6;

    Assert.Multiple(() => {
      Assert.That(references, Has.Length.EqualTo(jumps));
      Assert.That(code, Has.Length.EqualTo(3 + copies * teardownBytes + jumps * 3));
      Assert.That(code[^teardownBytes..].Count(b => b == 0x5D), Is.EqualTo(1));
      Assert.That(references.All(r => r.Target.Position == code.Length - teardownBytes), Is.True,
        "every jump targets the final teardown, not the start of its return-value preparation");
    });
  }

  [TestCase(1, false, 0, 7, 0)]
  [TestCase(3, true, 0, 3, 0)]
  [TestCase(3, true, 2, 7, 2)]
  public void Emit_GivenSmallOrSingleTeardown_ThenOnlyProfitableJumpsAreUsed(
      int exits, bool elideFrame, int cleanup, int length, int jumps) {
    var asm = new Assembler();
    MachineEmitter.EmitFunction(asm, Exits(exits, true), new Dictionary<int, Reg>(), [], cleanup,
      allowFrameElision: elideFrame);

    Assert.That(asm.LabelReferences().Count(), Is.EqualTo(jumps));
    Assert.That(asm.ToArray(), Has.Length.EqualTo(length));
  }

  [Test]
  public void Emit_GivenFramelessReturnsOutOfShortRange_ThenDistantReturnStaysLocal() {
    var function = Exits(3, true);
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX));
    // Keep more than 128 encoded bytes between the first and second teardown.
    for (var i = 0; i < 80; ++i)
      function.Blocks[1].Instructions.Insert(0, new MInstr(MOpcode.Cmp, [ax, new MOperand.Immediate(i)],
        new MInstrEffect([], [0], false, true, false, false)));
    var asm = new Assembler();
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 2, allowFrameElision: true);

    Assert.That(asm.LabelReferences().Count(), Is.EqualTo(1));
    var code = asm.ToArray();
    Assert.That(code[^2], Is.EqualTo(0xEB), "the third return shares the nearby second return");
  }

  [Test]
  public void Emit_GivenReusedReturnInstruction_ThenOnlyLastOccurrenceBindsTheTeardown() {
    var function = Exits(3, true);
    var ret = function.Blocks[0].Instructions[0];
    foreach (var block in function.Blocks)
      block.Instructions[0] = ret;
    var asm = new Assembler();
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 0);

    Assert.That(asm.LabelReferences().Count(), Is.EqualTo(2));
    Assert.That(asm.ToArray(), Has.Length.EqualTo(13));
  }

  [TestCase(0, 0)]
  [TestCase(2, 2)]
  public void Emit_GivenPrefetchBoundSpeed_ThenOnlyLargeTeardownsShare(int cleanup, int jumps) {
    var function = Exits(3, false);
    MachineOptimizationState.Mark(function, preferLocalSmallEpilogues: true);
    var asm = new Assembler();
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], cleanup);

    Assert.That(asm.LabelReferences().Count(), Is.EqualTo(jumps));
    Assert.That(asm.ToArray(), Is.Not.Empty);
  }

  [Test]
  public void Emit_GivenTailTransferAfterOrdinaryReturns_ThenItIsNotTheSharedTarget() {
    var function = Exits(3, true);
    function.Blocks[2].Instructions[0] = new MInstr(MOpcode.Ret,
      [new MOperand.LabelRef("callee"), new MOperand.Immediate(0)], MInstrEffect.None);
    var asm = new Assembler();
    var callee = asm.DefineLabel("callee");
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 0, _ => callee);
    asm.MarkLabel(callee);
    asm.Ret();
    var references = asm.LabelReferences().ToArray();
    var code = asm.ToArray();

    Assert.Multiple(() => {
      Assert.That(references, Has.Length.EqualTo(2));
      Assert.That(references[1].Target, Is.SameAs(callee));
      Assert.That(references[0].Target, Is.Not.SameAs(callee));
      Assert.That(code[references[0].Target.Position + 3], Is.EqualTo(0xC3));
    });
  }

  [Test]
  public void Emit_GivenModuleExitCallback_ThenEveryExitKeepsItsCallback() {
    var asm = new Assembler();
    var calls = 0;
    MachineEmitter.EmitFunction(asm, Exits(3, true), new Dictionary<int, Reg>(), [], 0,
      onReturn: a => { ++calls; a.Ret(); });

    Assert.That(calls, Is.EqualTo(3));
    Assert.That(asm.LabelReferences(), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenDifferentExitValues_ThenResultAndCallerFrameSurvive(bool optimize) {
    var function = Exits(2, optimize);
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX));
    var entry = new MBlock("entry");
    entry.Instructions.Add(new MInstr(MOpcode.Cmp, [ax, new MOperand.Immediate(0)],
      new MInstrEffect([], [0], false, true, false, false)));
    entry.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef("exit1")],
      new MInstrEffect([], [], true, false, false, false), Condition.Equal));
    entry.Successors.AddRange(["exit0", "exit1"]);
    function.Blocks.Insert(0, entry);
    for (var i = 0; i < 2; ++i)
      function.Blocks[i + 1].Instructions.Insert(0, new MInstr(MOpcode.Mov,
        [ax, new MOperand.Immediate(41 + i)], new MInstrEffect([0], [], false, false, false, false)));

    var asm = new Assembler();
    var procedure = asm.DefineLabel("procedure");
    var fail = asm.DefineLabel("fail");
    asm.Mov(Reg.SP, (Imm)0x4000);
    asm.Mov(Reg.BP, (Imm)0x1234);
    for (var input = 0; input < 2; ++input) {
      asm.Mov(Reg.AX, (Imm)input);
      asm.Push(Reg.AX);
      asm.Call(procedure);
      asm.Cmp(Reg.AX, (Imm)(42 - input));
      asm.J(Condition.NotEqual, fail);
      asm.Cmp(Reg.SP, (Imm)0x4000);
      asm.J(Condition.NotEqual, fail);
      asm.Cmp(Reg.BP, (Imm)0x1234);
      asm.J(Condition.NotEqual, fail);
    }
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);
    asm.MarkLabel(procedure);
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 2);

    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenEarlyAndFinalBasicReturns_ThenEveryPathPrintsItsOwnResult(bool optimize) {
    const string source = """
      DECLARE FUNCTION Choose%(BYVAL n%)
      PRINT Choose%(-1); Choose%(0); Choose%(1)
      END
      FUNCTION Choose%(BYVAL n%) NOINLINE
        Choose% = 11
        IF n% < 0 THEN EXIT FUNCTION
        Choose% = 22
        IF n% = 0 THEN EXIT FUNCTION
        Choose% = 33
      END FUNCTION
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36),
      Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("Choose"));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    Assert.That(run.Output, Is.EqualTo(" 11  22  33 \r\n"));
  }
}
