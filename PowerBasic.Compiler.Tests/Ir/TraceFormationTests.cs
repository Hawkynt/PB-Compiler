using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Profiling;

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

  [Test]
  public void Join_GivenThreeIncomingTracesAndTwoExits_ThenEverySuccessorPhiIsRepaired() {
    var c = new IrArgument(IrType.I1, 0, "c");
    var d = new IrArgument(IrType.I1, 1, "d");
    var fn = new IrFunction("f", IrType.I16, [c, d]);
    var entry = fn.CreateBlock("entry");
    var dispatch = fn.CreateBlock("dispatch");
    var arms = new[] { fn.CreateBlock("a"), fn.CreateBlock("b"), fn.CreateBlock("c") };
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    entry.Append(new IrCondBr(c, arms[0], dispatch));
    dispatch.Append(new IrCondBr(d, arms[1], arms[2]));
    var input = join.AppendPhi(new IrPhi(IrType.I16));
    for (var i = 0; i < arms.Length; ++i) {
      arms[i].Append(new IrBr(join));
      input.AddIncoming(new IrConstantInt(IrType.I16, i), arms[i]);
    }
    var cmp = join.Append(new IrCmp(IrCmpPred.Eq, input, new IrConstantInt(IrType.I16, 0)));
    join.Append(new IrCondBr(cmp, yes, no));
    foreach (var exit in new[] { yes, no }) {
      var phi = exit.AppendPhi(new IrPhi(IrType.I16));
      phi.AddIncoming(input, join);
      exit.Append(new IrRet(phi));
    }

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(TraceFormation.Run(fn, 1), Is.Zero, "two extra copies exceed the budget");
    Assert.That(TraceFormation.Run(fn, 2), Is.EqualTo(1));
    Assert.That(join.Parent, Is.Null);
    for (var i = 0; i < arms.Length; ++i) {
      Assert.That(arms[i].Terminator, Is.TypeOf<IrCondBr>());
      foreach (var exit in new[] { yes, no })
        Assert.That(((IrConstantInt)exit.Phis.Single().IncomingFrom(arms[i])!).Value, Is.EqualTo(i));
    }
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Join_GivenAConditionalIncomingEdge_ThenOnlyThatEdgeExecutesItsCopy() {
    var c = new IrArgument(IrType.I1, 0, "c");
    var d = new IrArgument(IrType.I1, 1, "d");
    var fn = new IrFunction("f", IrType.I16, [c, d]);
    var entry = fn.CreateBlock("entry");
    var direct = fn.CreateBlock("direct");
    var conditional = fn.CreateBlock("conditional");
    var join = fn.CreateBlock("join");
    var bypass = fn.CreateBlock("bypass");
    entry.Append(new IrCondBr(c, direct, conditional));
    direct.Append(new IrBr(join));
    conditional.Append(new IrCondBr(d, join, bypass));
    var input = join.AppendPhi(new IrPhi(IrType.I16));
    input.AddIncoming(new IrConstantInt(IrType.I16, 10), direct);
    input.AddIncoming(new IrConstantInt(IrType.I16, 20), conditional);
    var result = join.Append(new IrBinary(IrBinaryOp.Add, input, new IrConstantInt(IrType.I16, 1)));
    join.Append(new IrRet(result));
    bypass.Append(new IrRet(new IrConstantInt(IrType.I16, 30)));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(TraceFormation.Run(fn, 1), Is.EqualTo(1));
    var branch = (IrCondBr)conditional.Terminator!;
    Assert.Multiple(() => {
      Assert.That(join.Parent, Is.Null);
      Assert.That(branch.IfFalse, Is.SameAs(bypass));
      Assert.That(branch.IfTrue.Predecessors, Is.EqualTo(new[] { conditional }));
      Assert.That(((IrConstantInt)branch.IfTrue.Instructions.OfType<IrBinary>().Single().Lhs).Value,
        Is.EqualTo(20));
      Assert.That(((IrConstantInt)direct.Instructions.OfType<IrBinary>().Single().Lhs).Value, Is.EqualTo(10));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Selection_GivenMeasuredIncomingEdges_ThenTheHotterJoinIsDuplicatedFirst() {
    var c = new IrArgument(IrType.I1, 0, "c");
    var fn = new IrFunction("f", IrType.I16, [c]);
    var entry = fn.CreateBlock("entry");
    var cold = fn.CreateBlock("cold");
    var hot = fn.CreateBlock("hot");
    entry.Append(new IrCondBr(c, cold, hot));
    var profile = new IrProfile();

    IrBasicBlock AddDiamond(IrBasicBlock guard, ulong count) {
      var left = fn.CreateBlock(guard.Label + ".left");
      var right = fn.CreateBlock(guard.Label + ".right");
      var join = fn.CreateBlock(guard.Label + ".join");
      guard.Append(new IrCondBr(c, left, right));
      left.Append(new IrBr(join));
      right.Append(new IrBr(join));
      var phi = join.AppendPhi(new IrPhi(IrType.I16));
      phi.AddIncoming(new IrConstantInt(IrType.I16, 1), left);
      phi.AddIncoming(new IrConstantInt(IrType.I16, 2), right);
      var result = join.Append(new IrBinary(IrBinaryOp.Add, phi, new IrConstantInt(IrType.I16, 3)));
      join.Append(new IrRet(result));
      profile.RecordEdge(left, join, count);
      profile.RecordEdge(right, join, count);
      return join;
    }

    var coldJoin = AddDiamond(cold, 1);
    var hotJoin = AddDiamond(hot, 100);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var module = new IrModule("profiled") { Profile = profile };
    module.AddFunction(fn);
    Assert.That(TraceFormation.Run(fn, 1), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(coldJoin.Parent, Is.SameAs(fn));
      Assert.That(hotJoin.Parent, Is.Null);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Trace_GivenRepeatedWorkInEachArm_ThenGvnCanEliminateBothTailCopies() {
    var c = new IrArgument(IrType.I1, 0, "c");
    var x = new IrArgument(IrType.I16, 1, "x");
    var fn = new IrFunction("f", IrType.I16, [c, x]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    entry.Append(new IrCondBr(c, left, right));
    var l = left.Append(new IrBinary(IrBinaryOp.Mul, x, x));
    left.Append(new IrBr(join));
    var r = right.Append(new IrBinary(IrBinaryOp.Mul, x, x));
    right.Append(new IrBr(join));
    var phi = join.AppendPhi(new IrPhi(IrType.I16));
    phi.AddIncoming(l, left);
    phi.AddIncoming(r, right);
    var duplicate = join.Append(new IrBinary(IrBinaryOp.Mul, x, x));
    join.Append(new IrRet(join.Append(new IrBinary(IrBinaryOp.Add, phi, duplicate))));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(Gvn.Run(fn), Is.Zero, "neither arm dominates the join");
    Assert.That(TraceFormation.Run(fn, 2), Is.EqualTo(1));
    Assert.That(Gvn.Run(fn), Is.EqualTo(2), "each arm now dominates its own tail");
    Assert.Multiple(() => {
      Assert.That(left.Instructions.OfType<IrBinary>().Count(), Is.EqualTo(2));
      Assert.That(right.Instructions.OfType<IrBinary>().Count(), Is.EqualTo(2));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Join_GivenOnlyConditionalIncomingEdges_ThenNoJumpSavingIsPossible() {
    var c = new IrArgument(IrType.I1, 0, "c");
    var d = new IrArgument(IrType.I1, 1, "d");
    var fn = new IrFunction("f", IrType.I16, [c, d]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var bypass = fn.CreateBlock("bypass");
    entry.Append(new IrCondBr(c, left, right));
    left.Append(new IrCondBr(d, join, bypass));
    right.Append(new IrCondBr(d, bypass, join));
    var phi = join.AppendPhi(new IrPhi(IrType.I16));
    phi.AddIncoming(new IrConstantInt(IrType.I16, 1), left);
    phi.AddIncoming(new IrConstantInt(IrType.I16, 2), right);
    join.Append(new IrRet(join.Append(new IrBinary(IrBinaryOp.Add, phi, new IrConstantInt(IrType.I16, 1)))));
    bypass.Append(new IrRet(new IrConstantInt(IrType.I16, 0)));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(TraceFormation.Run(fn, 6), Is.Zero);
    Assert.That(join.Parent, Is.SameAs(fn));
  }

  [Test]
  public void Join_GivenAnAddressTakenTail_ThenItsIdentityIsPreserved() {
    var (fn, _, _, join, _) = Diamond(false);
    var entry = fn.Entry!;
    entry.InsertBefore(new IrCast(IrCastOp.PtrToInt, new IrBlockAddress(join), IrType.I32), entry.Terminator!);

    Assert.That(TraceFormation.Run(fn, 4), Is.Zero);
    Assert.That(join.Parent, Is.SameAs(fn));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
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
