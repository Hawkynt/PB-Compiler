using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BranchProbabilityPlacementTests {

  [Test]
  public void Infer_GivenNaturalLoop_ThenContinuationIsMoreLikelyThanExit() {
    var condition = new IrArgument(IrType.I1, 0, "again");
    var function = new IrFunction("loop", IrType.Void, [condition]);
    var entry = function.CreateBlock("entry");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    entry.Append(new IrBr(header));
    header.Append(new IrCondBr(condition, body, exit));
    body.Append(new IrBr(header));
    exit.Append(new IrRet());

    var probabilities = IrBranchProbabilities.Infer(function);
    Assert.Multiple(() => {
      Assert.That(probabilities[(header, body)], Is.EqualTo(0.9).Within(1e-12));
      Assert.That(probabilities[(header, exit)], Is.EqualTo(0.1).Within(1e-12));
      Assert.That(probabilities[(body, header)], Is.EqualTo(1));
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Infer_GivenEarlyReturnOrUnreachableArm_ThenContinuationIsPreferred(bool isReturn) {
    var (function, entry, cold, hot, _) = Guard(isReturn);
    var probabilities = IrBranchProbabilities.Infer(function);
    Assert.Multiple(() => {
      Assert.That(probabilities[(entry, hot)], Is.EqualTo(isReturn ? 0.8 : 0.99).Within(1e-12));
      Assert.That(probabilities[(entry, cold)] + probabilities[(entry, hot)], Is.EqualTo(1).Within(1e-12));
    });
  }

  [Test]
  public void Infer_GivenTwoOrdinaryArms_ThenNeitherIsPreferred() {
    var (function, entry, cold, hot, end) = Guard(true);
    cold.Terminator!.EraseFromParent();
    cold.Append(new IrBr(end));
    var probabilities = IrBranchProbabilities.Infer(function);
    Assert.That(probabilities[(entry, hot)], Is.EqualTo(0.5));
    Assert.That(probabilities[(entry, cold)], Is.EqualTo(0.5));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Select_GivenSpeedGuard_ThenHotTraceFallsThroughForEitherPolarity(bool hotIsTrue) {
    var (function, entry, cold, hot, end) = Guard(true, hotIsTrue);
    var machine = InstructionSelector.TrySelect(function, new SelectionTarget(Optimize: true, OptimizeSpeed: true));
    Assert.That(machine, Is.Not.Null);
    var blocks = machine!.Blocks;
    var branch = blocks[0].Instructions.Last();
    Assert.Multiple(() => {
      Assert.That(blocks.Select(block => block.Label), Is.EqualTo(new[] { "entry", "hot", "end", "cold" }));
      Assert.That(branch.Opcode, Is.EqualTo(MOpcode.Jcc));
      Assert.That(branch.Condition, Is.EqualTo(hotIsTrue ? Condition.Equal : Condition.NotEqual));
      Assert.That(branch.Operands, Is.EqualTo(new MOperand[] { new MOperand.LabelRef("cold") }));
      Assert.That(blocks[0].Successors, Is.EquivalentTo(new[] { "hot", "cold" }));
      Assert.That(function.Blocks, Is.EqualTo(new[] { entry, cold, hot, end }));
    });
  }

  [TestCase(false, false)]
  [TestCase(true, false)]
  public void Select_GivenNonSpeedObjective_ThenExistingOrderIsUnchanged(bool optimize, bool speed) {
    var (function, _, _, _, _) = Guard(true);
    var machine = InstructionSelector.TrySelect(function, new SelectionTarget(Optimize: optimize, OptimizeSpeed: speed));
    Assert.That(machine, Is.Not.Null);
    Assert.That(machine!.Blocks.Select(block => block.Label), Is.EqualTo(new[] { "entry", "cold", "hot", "end" }));
  }

  [Test]
  public void Select_GivenOpaqueControlFlow_ThenLayoutIsUnchanged() {
    var (function, _, _, _, _) = Guard(true);
    function.HasErrorHandler = true;
    var machine = InstructionSelector.TrySelect(function, new SelectionTarget(Optimize: true, OptimizeSpeed: true));
    Assert.That(machine, Is.Not.Null);
    Assert.That(machine!.Blocks.Select(block => block.Label), Is.EqualTo(new[] { "entry", "cold", "hot", "end" }));
  }

  private static (IrFunction Function, IrBasicBlock Entry, IrBasicBlock Cold, IrBasicBlock Hot, IrBasicBlock End)
      Guard(bool isReturn, bool hotIsTrue = true) {
    var condition = new IrArgument(IrType.I1, 0, "ok");
    var function = new IrFunction("guard", IrType.Void, [condition]);
    var entry = function.CreateBlock("entry");
    var cold = function.CreateBlock("cold");
    var hot = function.CreateBlock("hot");
    var end = function.CreateBlock("end");
    entry.Append(hotIsTrue ? new IrCondBr(condition, hot, cold) : new IrCondBr(condition, cold, hot));
    if (isReturn)
      cold.Append(new IrRet());
    else
      cold.Append(new IrUnreachable());
    hot.Append(new IrBr(end));
    end.Append(new IrRet());
    return (function, entry, cold, hot, end);
  }
}
