using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class HotCodeDuplicationTests {

  [Test]
  public void ReturnTail_GivenTwoHotArms_ThenEachReturnsItsOwnValueWithoutTheSharedJump() {
    var (function, left, right, tail, profile) = Diamond();
    Assert.That(HotCodeDuplication.Run(function, profile), Is.EqualTo(1));

    Assert.Multiple(() => {
      Assert.That(function.Blocks, Does.Not.Contain(tail));
      Assert.That(EvaluateReturn(left), Is.EqualTo(12));
      Assert.That(EvaluateReturn(right), Is.EqualTo(22));
      Assert.That(function.AllInstructions.OfType<IrBr>(), Is.Empty);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void Continuation_GivenASuccessorPhi_ThenEachNewEdgeCarriesItsOwnDefinition() {
    var (function, left, right, tail, profile) = Diamond();
    var value = ((IrRet)tail.Terminator!).Value!;
    tail.Terminator!.EraseFromParent();
    var continuation = function.CreateBlock("continuation");
    // Make the old shared tail -> continuation transfer non-adjacent.
    var dead = function.CreateBlock("dead");
    dead.Append(new IrRet(new IrConstantInt(IrType.I16, 0)));
    function.ReorderBlocks([function.Entry!, left, right, tail, dead, continuation]);
    tail.Append(new IrBr(continuation));
    var phi = continuation.AppendPhi(new IrPhi(IrType.I16));
    phi.AddIncoming(value, tail);
    continuation.Append(new IrRet(phi));

    Assert.That(HotCodeDuplication.Run(function, profile), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(phi.IncomingBlocks, Is.EquivalentTo(new[] { left, right }));
      Assert.That(phi.IncomingFrom(left), Is.SameAs(left.Instructions.OfType<IrBinary>().Single()));
      Assert.That(phi.IncomingFrom(right), Is.SameAs(right.Instructions.OfType<IrBinary>().Single()));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(0UL)]
  [TestCase(31UL)]
  [TestCase(99UL)]
  public void ReturnTail_GivenAnUnobservedOrColdArm_ThenNoDuplicationOccurs(ulong count) {
    var (function, _, _, tail, profile) = Diamond(count);
    Assert.That(HotCodeDuplication.Run(function, profile), Is.Zero);
    Assert.That(function.Blocks, Does.Contain(tail));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void ReturnTail_GivenExcessiveGrowth_ThenNoDuplicationOccurs() {
    var (function, _, _, tail, profile) = Diamond();
    var ret = tail.Terminator!;
    for (var i = 0; i < 8; ++i)
      tail.InsertBefore(new IrBinary(IrBinaryOp.Add, new IrConstantInt(IrType.I16, i),
        new IrConstantInt(IrType.I16, 1)), ret);

    Assert.That(HotCodeDuplication.Run(function, profile), Is.Zero);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(true, false)]
  [TestCase(false, true)]
  public void Function_GivenOpaqueControlFlow_ThenNoDuplicationOccurs(bool errorHandler, bool inlineAsm) {
    var (function, _, _, _, profile) = Diamond();
    function.HasErrorHandler = errorHandler;
    function.HasInlineAsm = inlineAsm;
    Assert.That(HotCodeDuplication.Run(function, profile), Is.Zero);
  }

  [TestCase(false, false)]
  [TestCase(true, true)]
  public void Module_GivenNonSpeedOrSizeMode_ThenNoDuplicationOccurs(bool speed, bool size) {
    var (function, _, _, tail, profile) = Diamond();
    var module = new IrModule("test") { Profile = profile };
    module.AddFunction(function);
    Assert.That(HotCodeDuplication.Run(module, speed, size), Is.Zero);
    Assert.That(function.Blocks, Does.Contain(tail));
  }

  [Test]
  public void Module_GivenSpeedAndProfile_ThenTheLatePolicyDuplicates([Values] Dialect dialect) {
    var (function, left, right, tail, profile) = Diamond();
    var module = new IrModule("test", dialect) { Profile = profile };
    module.AddFunction(function);
    Assert.That(HotCodeDuplication.Run(module, true, false), Is.EqualTo(1));
    Assert.That(EvaluateReturn(left), Is.EqualTo(12));
    Assert.That(EvaluateReturn(right), Is.EqualTo(22));
    Assert.That(function.Blocks, Does.Not.Contain(tail));
  }

  [Test]
  public void Continuation_GivenNoWeightedTransferSaving_ThenTheTailStaysShared() {
    var (function, _, _, tail, profile) = Diamond();
    var value = ((IrRet)tail.Terminator!).Value!;
    tail.Terminator!.EraseFromParent();
    var continuation = function.CreateBlock("continuation");
    tail.Append(new IrBr(continuation));
    var phi = continuation.AppendPhi(new IrPhi(IrType.I16));
    phi.AddIncoming(value, tail);
    continuation.Append(new IrRet(phi));

    Assert.That(HotCodeDuplication.Run(function, profile), Is.Zero);
    Assert.That(function.Blocks, Does.Contain(tail));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Continuation_GivenADirectEscapingDefinition_ThenTheTailStaysShared() {
    var (function, _, _, tail, profile) = Diamond();
    var value = ((IrRet)tail.Terminator!).Value!;
    tail.Terminator!.EraseFromParent();
    var dead = function.CreateBlock("dead");
    dead.Append(new IrRet(new IrConstantInt(IrType.I16, 0)));
    var continuation = function.CreateBlock("continuation");
    tail.Append(new IrBr(continuation));
    continuation.Append(new IrRet(value));

    Assert.That(HotCodeDuplication.Run(function, profile), Is.Zero);
    Assert.That(function.Blocks, Does.Contain(tail));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Module_GivenNoProfile_ThenTheTailStaysShared() {
    var (function, _, _, tail, _) = Diamond();
    var module = new IrModule("test");
    module.AddFunction(function);
    Assert.That(HotCodeDuplication.Run(module, true, false), Is.Zero);
    Assert.That(function.Blocks, Does.Contain(tail));
  }

  private static long EvaluateReturn(IrBasicBlock block) {
    var sum = (IrBinary)((IrRet)block.Terminator!).Value!;
    return ((IrConstantInt)sum.Lhs).Value + ((IrConstantInt)sum.Rhs).Value;
  }

  private static (IrFunction Function, IrBasicBlock Left, IrBasicBlock Right, IrBasicBlock Tail,
      IrProfile Profile) Diamond(ulong rightCount = 800) {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var function = new IrFunction("diamond", IrType.I16, [condition]);
    var entry = function.CreateBlock("entry");
    var left = function.CreateBlock("left");
    var right = function.CreateBlock("right");
    var tail = function.CreateBlock("tail");
    entry.Append(new IrCondBr(condition, left, right));
    left.Append(new IrBr(tail));
    right.Append(new IrBr(tail));
    var phi = tail.AppendPhi(new IrPhi(IrType.I16));
    phi.AddIncoming(new IrConstantInt(IrType.I16, 10), left);
    phi.AddIncoming(new IrConstantInt(IrType.I16, 20), right);
    var sum = tail.Append(new IrBinary(IrBinaryOp.Add, phi, new IrConstantInt(IrType.I16, 2)));
    tail.Append(new IrRet(sum));
    var profile = new IrProfile();
    profile.RecordEdge(entry, left, 1000);
    profile.RecordEdge(entry, right, rightCount);
    profile.RecordEdge(left, tail, 1000);
    profile.RecordEdge(right, tail, rightCount);
    return (function, left, right, tail, profile);
  }
}
