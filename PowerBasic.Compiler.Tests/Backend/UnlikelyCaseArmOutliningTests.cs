using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Profiling;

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
    var (function, dispatch, cold, _) = Build(terminal: true);
    var other = dispatch.Cases[0].Target;
    other.Terminator!.EraseFromParent();
    other.Append(new IrBr(cold));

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
