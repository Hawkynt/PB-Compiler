using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0274ProfileGuidedCodeLayoutTests {

  [Test]
  public void Select_GivenHotDiamond_ThenMachineOrderFollowsProfileWithoutChangingTransfers() {
    var (function, profile) = Diamond();
    var target = new SelectionTarget(Optimize: true);
    var baseline = InstructionSelector.TrySelect(function, target)!;
    function.Module!.Profile = profile;

    var selected = InstructionSelector.TrySelect(function, target)!;

    Assert.Multiple(() => {
      Assert.That(baseline.Blocks.Select(block => block.Label),
        Is.Not.EqualTo(new[] { "entry", "hot", "join", "cold" }));
      Assert.That(selected.Blocks.Select(block => block.Label),
        Is.EqualTo(new[] { "entry", "hot", "join", "cold" }));
      foreach (var block in baseline.Blocks) {
        var actual = selected.Blocks.Single(candidate => candidate.Label == block.Label);
        Assert.That(actual.Successors, Is.EqualTo(block.Successors), block.Label);
        Assert.That(actual.Instructions.Where(instruction => instruction.Opcode is not (MOpcode.Jmp or MOpcode.Jcc))
            .Select(instruction => instruction.Opcode),
          Is.EqualTo(block.Instructions.Where(instruction => instruction.Opcode is not (MOpcode.Jmp or MOpcode.Jcc))
            .Select(instruction => instruction.Opcode)), block.Label);
      }
      var branch = selected.Blocks[0].Instructions[^1];
      Assert.That(branch.Opcode, Is.EqualTo(MOpcode.Jcc));
      Assert.That(branch.Condition, Is.EqualTo(Condition.Equal));
      Assert.That(((MOperand.LabelRef)branch.Operands[0]).Name, Is.EqualTo("cold"));
      Assert.That(selected.Blocks[1].Instructions.Any(instruction => instruction.Opcode == MOpcode.Jmp), Is.False);
    });
  }

  [TestCase("missing")]
  [TestCase("zero")]
  [TestCase("stale")]
  [TestCase("disabled")]
  [TestCase("opaque")]
  public void Select_GivenNoUsableProfile_ThenNormalMachineOrderIsPreserved(string scenario) {
    var (function, profile) = Diamond();
    var target = new SelectionTarget(Optimize: scenario != "disabled");
    function.HasErrorHandler = scenario == "opaque";
    var baseline = InstructionSelector.TrySelect(function, target)!;
    if (scenario is "zero" or "stale") {
      profile = new IrProfile();
      profile.AddEdgeCount(function.Name, 0, scenario == "stale" ? 999 : 2,
        scenario == "stale" ? 1000UL : 0UL);
    }
    function.Module!.Profile = scenario == "missing" ? null : profile;

    var selected = InstructionSelector.TrySelect(function, target)!;

    Assert.That(selected.Blocks.Select(block => block.Label),
      Is.EqualTo(baseline.Blocks.Select(block => block.Label)));
  }

  [Test]
  public void Select_GivenHotBlockWithMaterializedComparison_ThenSyntheticBlocksMoveTogether() {
    var (function, profile) = Diamond(splitHotBlock: true);
    var target = new SelectionTarget(Optimize: true);
    var baseline = InstructionSelector.TrySelect(function, target)!;
    var hotGroup = baseline.Blocks.Where(block => block.Label.StartsWith("hot", StringComparison.Ordinal))
      .Select(block => block.Label).ToArray();
    Assert.That(hotGroup, Has.Length.EqualTo(3), "comparison must actually split the machine block");
    function.Module!.Profile = profile;

    var selected = InstructionSelector.TrySelect(function, target)!;

    Assert.That(selected.Blocks.Select(block => block.Label),
      Is.EqualTo(new[] { "entry" }.Concat(hotGroup).Concat(new[] { "join", "cold" })));
  }

  [Test]
  public void Layout_GivenStableProfileAndRemovedEdge_ThenOnlyCurrentEdgesAffectIrOrder() {
    var (function, profile) = Diamond();
    profile.AddEdgeCount(function.Name, 0, 999, ulong.MaxValue);
    var module = function.Module!;
    Assert.That(ProfileGuidedCodeLayout.Run(module), Is.Zero);
    module.Profile = profile;

    Assert.That(ProfileGuidedCodeLayout.Run(module), Is.GreaterThan(0));
    Assert.Multiple(() => {
      Assert.That(function.Blocks.Select(block => block.Label),
        Is.EqualTo(new[] { "entry", "hot", "join", "cold" }));
      Assert.That(ProfileGuidedCodeLayout.Run(module), Is.Zero, "repeated layout is deterministic");
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  private static (IrFunction Function, IrProfile Profile) Diamond(bool splitHotBlock = false) {
    var module = new IrModule("layout");
    var argument = new IrArgument(IrType.I16, 0);
    var function = module.AddFunction(new IrFunction("work", IrType.I16, [argument]));
    var entry = function.CreateBlock("entry");
    var cold = function.CreateBlock("cold");
    var hot = function.CreateBlock("hot");
    var join = function.CreateBlock("join");
    var compare = entry.Append(new IrCmp(IrCmpPred.Ne, argument, new IrConstantInt(IrType.I16, 0)));
    entry.Append(new IrCondBr(compare, hot, cold));
    cold.Append(new IrBr(join));
    IrValue hotValue = new IrConstantInt(IrType.I16, 42);
    if (splitHotBlock) {
      var materialized = hot.Append(new IrCmp(IrCmpPred.Slt, argument, new IrConstantInt(IrType.I16, 5)));
      hotValue = hot.Append(new IrCast(IrCastOp.SExt, materialized, IrType.I16));
    }
    hot.Append(new IrBr(join));
    var phi = join.AppendPhi(new IrPhi(IrType.I16));
    phi.AddIncoming(new IrConstantInt(IrType.I16, 41), cold);
    phi.AddIncoming(hotValue, hot);
    join.Append(new IrRet(phi));
    var profile = new IrProfile();
    profile.RecordEdge(entry, hot, 1000);
    profile.RecordEdge(hot, join, 1000);
    profile.RecordEdge(entry, cold, 1);
    profile.RecordEdge(cold, join, 1);
    return (function, profile);
  }

  private static IEnumerable<TestCaseData> DialectModes()
    => Enum.GetValues<Dialect>().SelectMany(dialect => new[] { false, true }
      .Select(optimize => new TestCaseData(dialect, optimize)));

  [TestCaseSource(nameof(DialectModes))]
  public void Execute_GivenProfileForCurrentCfg_ThenOutputMatchesUnprofiledProgram(Dialect dialect, bool optimize) {
    const string source = """
      10 READ A%
      20 IF A% = 1 THEN 50
      30 PRINT 99
      40 GOTO 60
      50 PRINT 42
      60 END
      70 DATA 1
      """;
    SemanticModel Bind() => Binder.Bind(
      Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);

    var baseline = new CodeGenerator(Bind()) { Optimize = optimize };
    var original = baseline.EmitExecutable();
    Assert.That(baseline.Errors, Is.Empty, string.Join("; ", baseline.Errors));
    var profile = new IrProfile();
    var module = baseline.BackendModuleForTesting!;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration))
      foreach (var block in function.Blocks)
        foreach (var successor in block.Successors)
          profile.RecordEdge(block, successor, ReferenceEquals(successor, block.Successors.First()) ? 1000UL : 1UL);

    var generator = new CodeGenerator(Bind()) { Optimize = optimize, LayoutProfile = profile };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));

    var expected = Cpu8086.Run(original);
    var actual = Cpu8086.Run(image);
    Assert.Multiple(() => {
      Assert.That(expected.Output.Trim(), Is.EqualTo("42"));
      Assert.That(actual.Output, Is.EqualTo(expected.Output));
      Assert.That(actual.ExitCode, Is.EqualTo(expected.ExitCode));
      if (!optimize)
        Assert.That(image, Is.EqualTo(original), "disabled optimization must ignore layout profiles");
    });
  }
}
