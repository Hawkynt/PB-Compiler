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
