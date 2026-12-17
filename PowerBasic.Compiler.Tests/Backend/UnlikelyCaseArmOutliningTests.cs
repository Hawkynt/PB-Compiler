using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>O0368 — cold switch regions are moved without changing the dispatch.</summary>
[TestFixture]
public sealed class UnlikelyCaseArmOutliningTests {

  [Test]
  public void Select_GivenTerminalArm_WhenSpeed_ThenMovesItBeyondHotArmsAndKeepsTable() {
    var (function, dispatch, cold, join) = Build(terminal: true);
    var baseline = InstructionSelector.TrySelect(function, new SelectionTarget(Optimize: true));
    var speed = InstructionSelector.TrySelect(function, out var reason,
      new SelectionTarget(Optimize: true, OptimizeSpeed: true));

    Assert.That(baseline, Is.Not.Null);
    Assert.That(speed, Is.Not.Null, reason);
    Assert.Multiple(() => {
      Assert.That(baseline!.Blocks.FindIndex(block => block.Label == cold.Label),
        Is.LessThan(baseline.Blocks.FindIndex(block => block.Label == join.Label)));
      Assert.That(speed!.Blocks[^1].Label, Is.EqualTo(cold.Label));
      var tables = speed.AllInstructions.SelectMany(instruction => instruction.Operands)
        .OfType<MOperand.BlockAddressTable>().ToArray();
      Assert.That(tables, Has.Length.EqualTo(1));
      Assert.That(tables[0].Blocks, Is.EqualTo(dispatch.Cases.Select(item => item.Target.Label)));
      Assert.That(dispatch.TargetFor(4), Is.SameAs(cold));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(0UL, true)]
  [TestCase(10UL, true)]
  [TestCase(11UL, false)]
  [TestCase(100UL, false)]
  public void Classify_GivenCompleteProfile_ThenOnlyRareRegionMoves(ulong count, bool expected) {
    var (function, dispatch, cold, _) = Build(terminal: false);
    var profile = new IrProfile();
    foreach (var target in dispatch.Successors.Distinct())
      profile.RecordEdge(function.Entry!, target, ReferenceEquals(target, cold) ? count : 100);

    Assert.That(UnlikelyCaseArmOutlining.FindColdBlocks(function, profile).Contains(cold),
      Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Select_GivenProfiledRejoiningArm_ThenMovesItWithoutChangingPhiInputs() {
    var (function, dispatch, cold, join) = Build(terminal: false);
    var profile = new IrProfile();
    foreach (var target in dispatch.Successors.Distinct())
      profile.RecordEdge(function.Entry!, target, ReferenceEquals(target, cold) ? 1UL : 100UL);
    var phi = join.Phis.Single();
    var incoming = phi.IncomingBlocks.ToArray();
    var machine = InstructionSelector.TrySelect(function, out var reason,
      new SelectionTarget(Optimize: true, OptimizeSpeed: true) { CaseArmProfile = profile });

    Assert.That(machine, Is.Not.Null, reason);
    Assert.Multiple(() => {
      Assert.That(machine!.Blocks[^1].Label, Is.EqualTo(cold.Label));
      Assert.That(phi.IncomingBlocks, Is.EqualTo(incoming));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(false, true)]
  public void Classify_GivenMissingProfileOrOpaqueControl_ThenDoesNotMove(bool error, bool asm) {
    var (function, dispatch, cold, _) = Build(terminal: false);
    function.HasErrorHandler = error;
    function.HasInlineAsm = asm;
    var profile = new IrProfile();
    profile.RecordEdge(function.Entry!, cold, 1);
    profile.RecordEdge(function.Entry!, dispatch.DefaultTarget, 100);

    Assert.That(UnlikelyCaseArmOutlining.FindColdBlocks(function, profile), Is.Empty);
  }

  [Test]
  public void Classify_GivenColdArmSharedWithAnotherCase_ThenLeavesItInPlace() {
    var (function, dispatch, cold, join) = Build(terminal: true);
    var other = dispatch.Cases[0].Target;
    other.Terminator!.EraseFromParent();
    other.Append(new IrCondBr(new IrConstantInt(IrType.I1, 1), cold, join));

    Assert.That(IrVerifier.Verify(function), Is.Empty);
    Assert.That(UnlikelyCaseArmOutlining.FindColdBlocks(function), Does.Not.Contain(cold));
  }

  [Test]
  public void Classify_GivenTerminalArmWithOwnedContinuation_ThenMovesEntireRegion() {
    var (function, _, cold, _) = Build(terminal: true);
    var tail = function.CreateBlock("cold.tail");
    cold.Terminator!.EraseFromParent();
    cold.Append(new IrBr(tail));
    tail.Append(new IrRet(new IrConstantInt(IrType.I16, 99)));

    Assert.That(UnlikelyCaseArmOutlining.FindColdBlocks(function), Is.EquivalentTo(new[] { cold, tail }));
  }

  [TestCase(false, false)]
  [TestCase(true, true)]
  public void Select_GivenTerminalArm_WhenNotSpeed_ThenKeepsOriginalOrder(bool optimize, bool size) {
    var (function, _, cold, join) = Build(terminal: true);
    var machine = InstructionSelector.TrySelect(function, out var reason,
      new SelectionTarget(Optimize: optimize, OptimizeSize: size));

    Assert.That(machine, Is.Not.Null, reason);
    Assert.That(machine!.Blocks.FindIndex(block => block.Label == cold.Label),
      Is.LessThan(machine.Blocks.FindIndex(block => block.Label == join.Label)));
  }

  [TestCase(0UL, true)]
  [TestCase(100UL, false)]
  public void Classify_GivenTerminalArm_WhenProfileIsAllZeroOrHot_ThenUsesCorrectEvidence(
      ulong count, bool expected) {
    var (function, dispatch, cold, _) = Build(terminal: true);
    var profile = new IrProfile();
    foreach (var target in dispatch.Successors.Distinct())
      profile.RecordEdge(function.Entry!, target, count);

    Assert.That(UnlikelyCaseArmOutlining.FindColdBlocks(function, profile).Contains(cold),
      Is.EqualTo(expected));
  }

  [Test]
  public void PlaceJumpTargets_GivenColdArmAndSharedHotContinuation_ThenKeepsPartitions() {
    var function = new X86MachineFunction("dispatch");
    var entry = new MBlock("entry");
    var join = new MBlock("join");
    var hot = new MBlock("hot");
    var cold = new MBlock("cold") { IsColdCaseArm = true };
    entry.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef("cold")], MInstrEffect.None));
    entry.Successors.Add("cold");
    cold.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef("join")], MInstrEffect.None));
    cold.Successors.Add("join");
    join.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    hot.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.AddRange([entry, join, hot, cold]);

    Assert.That(MachineBranchCleanup.PlaceJumpTargets(function), Is.Zero);
    Assert.That(function.Blocks, Is.EqualTo(new[] { entry, join, hot, cold }));
  }

  private static IEnumerable<Dialect> _SelectDialects => Enum.GetValues<Dialect>()
    .Where(dialect => DialectFacts.IsAvailable(LanguageFeature.SelectCase, dialect));

  [TestCaseSource(nameof(_SelectDialects))]
  [Category("Slow")]
  public void Execute_GivenEarlyEndInCase_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      FOR i% = 1 TO 6
        READ key%
        SELECT CASE key%
        CASE 1
          PRINT "one"
        CASE 2
          PRINT "two"
        CASE 3
          PRINT "three"
        CASE 4
          PRINT "four"
        CASE 5
          PRINT "cold"
          END
        CASE ELSE
          PRINT "default"
        END SELECT
        PRINT "continue"
      NEXT i%
      PRINT "unreached"
      DATA 0, 1, 2, 3, 4, 5
      END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty);
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty);
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }

    var baseline = Run(false);
    var speed = Run(true);
    Assert.Multiple(() => {
      Assert.That(speed, Is.EqualTo(baseline));
      Assert.That(speed.Trim().Replace("\r\n", "|"), Is.EqualTo(
        "default|continue|one|continue|two|continue|three|continue|four|continue|cold"));
    });
  }

  private static (IrFunction Function, IrSwitch Dispatch, IrBasicBlock Cold, IrBasicBlock Join)
      Build(bool terminal) {
    var selector = new IrArgument(IrType.I16, 0, "key");
    var function = new IrFunction("Dispatch", IrType.I16, [selector]);
    var entry = function.CreateBlock("entry");
    var fallback = function.CreateBlock("default");
    var join = function.CreateBlock("join");
    var phi = join.AppendPhi(new IrPhi(IrType.I16));
    join.Append(new IrRet(phi));
    var dispatch = entry.Append(new IrSwitch(selector, fallback));
    fallback.Append(new IrBr(join));
    phi.AddIncoming(new IrConstantInt(IrType.I16, 0), fallback);
    IrBasicBlock cold = fallback;
    for (var value = 1; value <= 4; ++value) {
      var arm = function.CreateBlock($"arm{value}");
      dispatch.AddCase(value, arm);
      if (value == 4)
        cold = arm;
      if (value == 4 && terminal)
        arm.Append(new IrRet(new IrConstantInt(IrType.I16, 99)));
      else {
        arm.Append(new IrBr(join));
        phi.AddIncoming(new IrConstantInt(IrType.I16, value), arm);
      }
    }
    Assert.That(IrVerifier.Verify(function), Is.Empty);
    return (function, dispatch, cold, join);
  }
}
