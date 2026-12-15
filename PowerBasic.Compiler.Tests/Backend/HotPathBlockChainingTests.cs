using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class HotPathBlockChainingTests {
  [Test]
  public void Diamond_GivenHotTakenEdge_WhenChained_ThenInvertedBranchAndDisplacedFallthroughPreserveTargets() {
    var function = new X86MachineFunction("diamond");
    var entry = Block("entry", ["hot", "cold"],
      new MInstr(MOpcode.Jcc, [new MOperand.LabelRef("hot")],
        new MInstrEffect([], [], true, false, false, false), Condition.Equal));
    var cold = Block("cold", ["join"]);
    var join = Block("join", [], new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    var hot = Block("hot", ["join"], Jump("join"));
    function.Blocks.AddRange([entry, cold, join, hot]);
    var counts = new Dictionary<(string Source, string Target), ulong> {
      [("entry", "hot")] = 100, [("entry", "cold")] = 1,
      [("hot", "join")] = 100, [("cold", "join")] = 1,
    };

    Assert.That(HotPathBlockChaining.Run(function, counts), Is.GreaterThan(0));
    Assert.Multiple(() => {
      Assert.That(function.Blocks.Select(b => b.Label), Is.EqualTo(new[] { "entry", "hot", "join", "cold" }));
      Assert.That(entry.Instructions.Single().Condition, Is.EqualTo(Condition.NotEqual));
      Assert.That(entry.Instructions.Single().Operands, Is.EqualTo(new[] { new MOperand.LabelRef("cold") }));
      Assert.That(hot.Instructions, Is.Empty);
      Assert.That(cold.Instructions.Single().Operands, Is.EqualTo(new[] { new MOperand.LabelRef("join") }));
      Assert.That(entry.Successors, Is.EqualTo(new[] { "hot", "cold" }));
      Assert.That(HotPathBlockChaining.Run(function, counts), Is.Zero);
    });
  }

  [Test]
  public void Loop_GivenNoProfile_WhenChained_ThenLoopContinuationPrecedesExit() {
    var function = new X86MachineFunction("loop");
    var entry = Block("entry", ["header"], Jump("header"));
    var exit = Block("exit", [], new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    var header = Block("header", ["body", "exit"],
      new MInstr(MOpcode.Jcc, [new MOperand.LabelRef("body")],
        new MInstrEffect([], [], true, false, false, false), Condition.Equal), Jump("exit"));
    var body = Block("body", ["header"], Jump("header"));
    var dead = Block("dead", [], new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.AddRange([entry, exit, header, body, dead]);

    Assert.That(HotPathBlockChaining.Run(function), Is.GreaterThan(0));
    Assert.Multiple(() => {
      Assert.That(function.Blocks.Select(b => b.Label), Is.EqualTo(new[] { "entry", "header", "body", "exit", "dead" }));
      Assert.That(entry.Instructions, Is.Empty);
      Assert.That(header.Instructions.Single().Condition, Is.EqualTo(Condition.NotEqual));
      Assert.That(body.Instructions.Single().Operands, Is.EqualTo(new[] { new MOperand.LabelRef("header") }));
    });
  }

  [TestCase(MOpcode.InlineAsm)]
  [TestCase(MOpcode.JmpIndirect)]
  [TestCase(MOpcode.JmpIndexed)]
  public void Function_GivenOpaqueTransfer_WhenChained_ThenLayoutIsUnchanged(MOpcode opcode) {
    var function = new X86MachineFunction("opaque");
    var entry = Block("entry", ["hot"], new MInstr(opcode, [], MInstrEffect.None), Jump("hot"));
    var cold = Block("cold", [], new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    var hot = Block("hot", [], new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.AddRange([entry, cold, hot]);

    Assert.That(HotPathBlockChaining.Run(function), Is.Zero);
    Assert.That(function.Blocks, Is.EqualTo(new[] { entry, cold, hot }));
  }

  [Test]
  public void Function_GivenOpenEndedLastBlock_WhenChained_ThenLayoutIsUnchanged() {
    var function = new X86MachineFunction("open");
    var entry = Block("entry", ["last"], Jump("last"));
    var middle = Block("middle", [], new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    var last = Block("last", []);
    function.Blocks.AddRange([entry, middle, last]);

    Assert.That(HotPathBlockChaining.Run(function), Is.Zero);
    Assert.That(function.Blocks, Is.EqualTo(new[] { entry, middle, last }));
  }

  [TestCase(Dialect.Tb10)]
  [TestCase(Dialect.Tb11)]
  [TestCase(Dialect.Pb21)]
  [TestCase(Dialect.Pb30)]
  [TestCase(Dialect.Pb32)]
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  [TestCase(Dialect.Qb10)]
  [TestCase(Dialect.Qb45)]
  [TestCase(Dialect.Pds70)]
  [TestCase(Dialect.Pds71)]
  public void Program_GivenLoopAndConditional_WhenOptimized_ThenOutputMatchesUnoptimizedOracle(Dialect dialect) {
    const string source = """
      FOR I% = 1 TO 5
        IF I% = 3 THEN
          PRINT "cold"
        ELSE
          PRINT "hot"
        END IF
      NEXT I%
      END
      """;
    string Execute(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty);
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty);
      return Cpu8086.Run(image).Output;
    }

    var expected = Execute(false);
    Assert.That(expected.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "hot", "hot", "cold", "hot", "hot" }));
    Assert.That(Execute(true), Is.EqualTo(expected));
  }

  private static MBlock Block(string label, string[] successors, params MInstr[] instructions) {
    var block = new MBlock(label);
    block.Successors.AddRange(successors);
    block.Instructions.AddRange(instructions);
    return block;
  }

  private static MInstr Jump(string target)
    => new(MOpcode.Jmp, [new MOperand.LabelRef(target)], MInstrEffect.None);
}
