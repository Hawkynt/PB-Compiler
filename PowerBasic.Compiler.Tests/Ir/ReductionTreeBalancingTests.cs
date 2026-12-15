using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ReductionTreeBalancingTests {

  private static readonly TargetCost _speed = new(CpuTier.Pentium, CostObjective.Speed);

  [TestCase(IrBinaryOp.Add, 4, 2)]
  [TestCase(IrBinaryOp.Add, 5, 3)]
  [TestCase(IrBinaryOp.Add, 8, 3)]
  [TestCase(IrBinaryOp.Mul, 8, 3)]
  [TestCase(IrBinaryOp.Add, 16, 4)]
  public void Chain_GivenSerialIntegerOperations_ThenDepthFallsWithoutLosingLeaves(
      IrBinaryOp op, int count, int depth) {
    var (fn, root) = Chain(IrType.I16, op, count);
    var ret = fn.AllInstructions.OfType<IrRet>().Single();
    Assert.That(Depth(root, op), Is.EqualTo(count - 1));

    Assert.That(ReductionTreeBalancing.Run(fn, _speed), Is.EqualTo(1));
    var balanced = ret.GetOperand(0);
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(Depth(balanced, op), Is.EqualTo(depth));
      Assert.That(Leaves(balanced, op), Is.EqualTo(fn.Parameters));
      Assert.That(fn.AllInstructions.OfType<IrBinary>().Count(), Is.EqualTo(count - 1));
      Assert.That(ReductionTreeBalancing.Run(fn, _speed), Is.Zero);
    });
  }

  [TestCase(CpuTier.I8086, CostObjective.Speed)]
  [TestCase(CpuTier.I80386, CostObjective.Speed)]
  [TestCase(CpuTier.I80486, CostObjective.Speed)]
  [TestCase(CpuTier.Pentium, CostObjective.Size)]
  [TestCase(CpuTier.Pentium, CostObjective.Balanced)]
  public void Chain_GivenIneligibleTarget_ThenOriginalTreeSurvives(CpuTier tier, CostObjective objective) {
    var (fn, root) = Chain(IrType.I16, IrBinaryOp.Add, 8);
    Assert.That(ReductionTreeBalancing.Run(fn, new TargetCost(tier, objective)), Is.Zero);
    Assert.That(root.Parent, Is.Not.Null);
  }

  [Test]
  public void Chain_GivenFloatingPoint_ThenOriginalTreeSurvives() {
    var (fn, root) = Chain(IrType.F64, IrBinaryOp.FAdd, 8);
    Assert.That(ReductionTreeBalancing.Run(fn, _speed), Is.Zero);
    Assert.That(root.Parent, Is.Not.Null);
  }

  [Test]
  public void Chain_GivenErrorHandler_ThenOriginalTreeSurvives() {
    var (fn, root) = Chain(IrType.I16, IrBinaryOp.Add, 8);
    fn.HasErrorHandler = true;
    Assert.That(ReductionTreeBalancing.Run(fn, _speed), Is.Zero);
    Assert.That(root.Parent, Is.Not.Null);
  }

  [TestCase(3)]
  [TestCase(17)]
  public void Chain_GivenOutsideLeafBudget_ThenOriginalTreeSurvives(int count) {
    var (fn, root) = Chain(IrType.I16, IrBinaryOp.Add, count);
    Assert.That(ReductionTreeBalancing.Run(fn, _speed), Is.Zero);
    Assert.That(root.Parent, Is.Not.Null);
  }

  [Test]
  public void Chain_GivenSharedIntermediate_ThenItsIdentitySurvives() {
    var (fn, root) = Chain(IrType.I16, IrBinaryOp.Add, 8);
    var shared = (IrBinary)root.Lhs;
    var ret = fn.AllInstructions.OfType<IrRet>().Single();
    ret.SetOperand(0, root.Parent!.InsertBefore(new IrBinary(IrBinaryOp.Sub, root, shared), ret));
    ReductionTreeBalancing.Run(fn, _speed);
    Assert.That(shared.Parent, Is.Not.Null);
    Assert.That(shared.Users.Count, Is.GreaterThanOrEqualTo(2));
  }

  [TestCase(true, true, CpuTier.Pentium, 3)]
  [TestCase(false, true, CpuTier.Pentium, 7)]
  [TestCase(true, false, CpuTier.Pentium, 7)]
  [TestCase(true, true, CpuTier.I8086, 7)]
  public void Pipeline_GivenNativeTargetAndObjective_ThenOnlyEligibleChainsBalance(
      bool optimize, bool speed, CpuTier tier, int expectedDepth) {
    var (fn, _) = Chain(IrType.I32, IrBinaryOp.Add, 8);
    var module = new IrModule("reduction");
    module.AddFunction(fn);
    var cost = new TargetCost(tier, speed ? CostObjective.Speed : CostObjective.Balanced);

    IrMiddleEndPipeline.RunNativeModule(module, optimize, optimizeForSpeed: speed,
      minimumIntegerStorageBits: 32, targetCost: cost);

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(Depth(fn.AllInstructions.OfType<IrRet>().Single().GetOperand(0), IrBinaryOp.Add),
      Is.EqualTo(expectedDepth));
  }

  [Test]
  public void Chain_GivenPromotionBoundary_ThenTheNarrowTreeIsNotAbsorbed() {
    var (fn, narrow) = Chain(IrType.I16, IrBinaryOp.Add, 3);
    var ret = fn.AllInstructions.OfType<IrRet>().Single();
    var block = narrow.Parent!;
    var wide = block.InsertBefore(new IrCast(IrCastOp.SExt, narrow, IrType.I32), ret);
    var sum = block.InsertBefore(new IrBinary(IrBinaryOp.Add, wide, new IrConstantInt(IrType.I32, 1)), ret);
    var truncated = block.InsertBefore(new IrCast(IrCastOp.Trunc, sum, IrType.I16), ret);
    ret.SetOperand(0, truncated);

    Assert.That(ReductionTreeBalancing.Run(fn, _speed), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(IrBinaryOp.Add)]
  [TestCase(IrBinaryOp.Mul)]
  public void Chain_GivenWrappingOperands_ThenBalancedResultMatchesSerialOracle(IrBinaryOp op) {
    var (fn, root) = Chain(IrType.I16, op, 8);
    short[] values = [32767, 2, -32768, 3, 5, -7, 11, 13];
    var expected = Evaluate(root, values);
    Assert.That(ReductionTreeBalancing.Run(fn, _speed), Is.EqualTo(1));
    Assert.That(Evaluate(fn.AllInstructions.OfType<IrRet>().Single().GetOperand(0), values),
      Is.EqualTo(expected));
  }

  [Test]
  public void Chain_GivenExplicitErrorPath_ThenOriginalTreeSurvives() {
    var (fn, root) = Chain(IrType.I16, IrBinaryOp.Add, 8);
    var error = new IrFunction("rt_error", IrType.Void, [new IrArgument(IrType.I32, 0)]);
    var ret = fn.AllInstructions.OfType<IrRet>().Single();
    root.Parent!.InsertBefore(new IrCall(IrType.Void, error, [new IrConstantInt(IrType.I32, 6)]), ret);
    Assert.That(ReductionTreeBalancing.Run(fn, _speed), Is.Zero);
  }

  private static short Evaluate(IrValue value, short[] inputs) {
    if (value is IrArgument arg)
      return inputs[arg.Index];
    var binary = (IrBinary)value;
    var left = Evaluate(binary.Lhs, inputs);
    var right = Evaluate(binary.Rhs, inputs);
    return unchecked((short)(binary.Op == IrBinaryOp.Add ? left + right : left * right));
  }

  private static (IrFunction Fn, IrBinary Root) Chain(IrType type, IrBinaryOp op, int count) {
    var args = Enumerable.Range(0, count).Select(i => new IrArgument(type, i)).ToArray();
    var fn = new IrFunction("f", type, args);
    var block = fn.CreateBlock("entry");
    IrValue value = args[0];
    foreach (var arg in args.Skip(1))
      value = block.Append(new IrBinary(op, value, arg));
    block.Append(new IrRet(value));
    return (fn, (IrBinary)value);
  }

  private static int Depth(IrValue value, IrBinaryOp op)
    => value is IrBinary binary && binary.Op == op
      ? 1 + Math.Max(Depth(binary.Lhs, op), Depth(binary.Rhs, op))
      : 0;

  private static IEnumerable<IrValue> Leaves(IrValue value, IrBinaryOp op)
    => value is IrBinary binary && binary.Op == op
      ? Leaves(binary.Lhs, op).Concat(Leaves(binary.Rhs, op))
      : [value];
}
