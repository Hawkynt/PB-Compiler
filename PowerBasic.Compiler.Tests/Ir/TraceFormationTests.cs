using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class TraceFormationTests {

  [TestCase(false)]
  [TestCase(true)]
  public void Diamond_GivenDistinctPhiInputs_ThenEachArmUsesItsOwnTail(bool continuationPhi) {
    var (fn, left, right, join, exit) = Diamond(continuationPhi);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(TraceFormation.Run(fn, 4), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(join.Parent, Is.Null);
      Assert.That(left.Instructions.OfType<IrBinary>().Count(), Is.EqualTo(2));
      Assert.That(right.Instructions.OfType<IrBinary>().Count(), Is.EqualTo(2));
      Assert.That(left.Instructions.OfType<IrBinary>().Last().Lhs, Is.SameAs(left.Instructions[0]));
      Assert.That(right.Instructions.OfType<IrBinary>().Last().Lhs, Is.SameAs(right.Instructions[0]));
      var phi = exit.Phis.Single();
      Assert.That(phi.IncomingFrom(left), Is.SameAs(left.Instructions.OfType<IrBinary>().Last()));
      Assert.That(phi.IncomingFrom(right), Is.SameAs(right.Instructions.OfType<IrBinary>().Last()));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(TraceFormation.Run(fn, 4), Is.Zero);
    });
  }

  [TestCase(0, false)]
  [TestCase(1, false)]
  [TestCase(4, true)]
  public void Diamond_GivenInsufficientBudgetOrOpaqueControlFlow_ThenUnchanged(int budget, bool opaque) {
    var (fn, _, _, join, _) = Diamond(false);
    fn.HasInlineAsm = opaque;

    Assert.That(TraceFormation.Run(fn, budget), Is.Zero);
    Assert.That(join.Parent, Is.SameAs(fn));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(CpuTier.I8086, 2)]
  [TestCase(CpuTier.I80386, 4)]
  [TestCase(CpuTier.P6, 6)]
  public void Cost_GivenATarget_ThenOnlySpeedAllowsBoundedGrowth(CpuTier tier, int budget) {
    Assert.Multiple(() => {
      Assert.That(new TargetCost(tier, CostObjective.Speed).MaxTraceDuplicationInstructions, Is.EqualTo(budget));
      Assert.That(new TargetCost(tier, CostObjective.Size).MaxTraceDuplicationInstructions, Is.Zero);
      Assert.That(new TargetCost(tier, CostObjective.Balanced).MaxTraceDuplicationInstructions, Is.Zero);
    });
  }

  [Test]
  public void Diamond_GivenAnErrorHandlerOrSourceEmptyJoin_ThenUnchanged() {
    var (fn, _, _, join, _) = Diamond(false);
    fn.HasErrorHandler = true;
    Assert.That(TraceFormation.Run(fn, 4), Is.Zero);
    fn.HasErrorHandler = false;
    join.IsSourceEmptyLoopHeader = true;
    Assert.That(TraceFormation.Run(fn, 4), Is.Zero);
    Assert.That(join.Parent, Is.SameAs(fn));
  }

  [Test]
  public void Pipeline_GivenOptimizationObjectives_ThenOnlySpeedAllowsDuplication() {
    Assert.Multiple(() => {
      Assert.That(IrMiddleEndPipeline.Standard(optimizeForSpeed: true).PassPlan.Any(p => p.Name == "trace"), Is.True);
      Assert.That(IrMiddleEndPipeline.Standard(optimizeForSpeed: true, optimizeForSize: true)
        .PassPlan.Any(p => p.Name == "trace"), Is.False);
      Assert.That(IrMiddleEndPipeline.Standard().PassPlan.Any(p => p.Name == "trace"), Is.False);
      Assert.That(IrMiddleEndPipeline.Legalize().PassPlan.Any(p => p.Name == "trace"), Is.False);
    });
  }

  private static (IrFunction Function, IrBasicBlock Left, IrBasicBlock Right, IrBasicBlock Join, IrBasicBlock Exit)
      Diamond(bool continuationPhi) {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var x = new IrArgument(IrType.I16, 1, "x");
    var fn = new IrFunction("f", IrType.I16, [condition, x]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var exit = fn.CreateBlock("exit");
    var one = new IrConstantInt(IrType.I16, 1);
    entry.Append(new IrCondBr(condition, left, right));
    var l = left.Append(new IrBinary(IrBinaryOp.Add, x, one));
    left.Append(new IrBr(join));
    var r = right.Append(new IrBinary(IrBinaryOp.Sub, x, one));
    right.Append(new IrBr(join));
    var input = join.AppendPhi(new IrPhi(IrType.I16));
    input.AddIncoming(l, left);
    input.AddIncoming(r, right);
    var result = join.Append(new IrBinary(IrBinaryOp.And, input, new IrConstantInt(IrType.I16, 32767)));
    join.Append(new IrBr(exit));
    if (continuationPhi) {
      var phi = exit.AppendPhi(new IrPhi(IrType.I16));
      phi.AddIncoming(result, join);
      exit.Append(new IrRet(phi));
    } else
      exit.Append(new IrRet(result));
    return (fn, left, right, join, exit);
  }
}
