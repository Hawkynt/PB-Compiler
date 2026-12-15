using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class IpRangePropTests {

  private static IrConstantInt Const(long value) => new(IrType.I16, value);

  private static (IrModule Module, IrFunction Callee, IrFunction Main, IrRet Result) Program() {
    var module = new IrModule("ranges");
    var parameter = new IrArgument(IrType.I16, 0, "n");
    var callee = module.AddFunction(new IrFunction("bounded", IrType.I1, [parameter]));
    var body = callee.AddBlock(new IrBasicBlock("entry"));
    var result = body.Append(new IrRet(body.Append(new IrCmp(IrCmpPred.Slt, parameter, Const(10)))));
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    main.AddBlock(new IrBasicBlock("entry")).Append(new IrRet());
    return (module, callee, main, result);
  }

  private static void Call(IrFunction caller, IrFunction callee, IrValue argument)
    => caller.Entry!.InsertBefore(new IrCall(callee.ReturnType, callee, [argument]), caller.Entry.Terminator!);

  [TestCase(9, true)]
  [TestCase(10, false)]
  public void Bounds_GivenDistinctArguments_WhenJoined_ThenOnlyProvenComparisonFolds(int last, bool folds) {
    var (module, callee, main, result) = Program();
    Call(main, callee, Const(0));
    Call(main, callee, Const(last));

    IpRangeProp.Run(module);

    if (folds)
      Assert.That(result.Value, Is.InstanceOf<IrConstantInt>());
    else
      Assert.That(result.Value, Is.InstanceOf<IrCmp>());
  }

  [Test]
  public void Chain_GivenBoundedCallerArguments_ThenTheRangeReachesTheLeaf() {
    var (module, callee, main, result) = Program();
    var argument = new IrArgument(IrType.I16, 0, "x");
    var wrapper = module.AddFunction(new IrFunction("wrapper", IrType.Void, [argument]));
    var body = wrapper.AddBlock(new IrBasicBlock("entry"));
    var masked = body.Append(new IrBinary(IrBinaryOp.Add, argument, Const(1)));
    body.Append(new IrCall(IrType.I1, callee, [masked]));
    body.Append(new IrRet());
    Call(main, wrapper, Const(2));
    Call(main, wrapper, Const(8));

    Assert.That(IpRangeProp.Run(module), Is.GreaterThan(0));
    Assert.That(result.Value, Is.InstanceOf<IrConstantInt>());
    Assert.That(((IrConstantInt)result.Value!).Value, Is.EqualTo(1));
  }

  [Test]
  public void Call_GivenMaskedUnknown_ThenItsNonConstantRangeIsUsed() {
    var (module, callee, main, result) = Program();
    var unknown = main.AddParameter(new IrArgument(IrType.I16, 0, "unknown"));
    var masked = main.Entry!.InsertBefore(new IrBinary(IrBinaryOp.And, unknown, Const(7)), main.Entry.Terminator!);
    Call(main, callee, masked);

    IpRangeProp.Run(module);

    Assert.That(result.Value, Is.InstanceOf<IrConstantInt>());
    Assert.That(((IrConstantInt)result.Value!).Value, Is.EqualTo(1));
  }

  [TestCase("unknown")]
  [TestCase("escape")]
  [TestCase("export")]
  [TestCase("handler")]
  [TestCase("recursive")]
  public void Ownership_GivenAnUnboundedOrUnseenCall_ThenTheComparisonRemains(string reason) {
    var (module, callee, main, result) = Program();
    Call(main, callee, Const(2));
    Call(main, callee, Const(8));
    switch (reason) {
      case "unknown":
        Call(main, callee, main.AddParameter(new IrArgument(IrType.I16, 0, "unknown")));
        break;
      case "escape":
        var sink = module.AddFunction(new IrFunction("sink", IrType.Void, [new IrArgument(IrType.Ptr, 0)]));
        Call(main, sink, callee);
        break;
      case "export":
        callee.MayGainCallers = true;
        break;
      case "handler":
        callee.HasErrorHandler = true;
        break;
      case "recursive":
        var next = callee.Entry!.InsertBefore(
          new IrBinary(IrBinaryOp.Add, callee.Parameters[0], Const(1)), result);
        Call(callee, callee, next);
        break;
    }

    IpRangeProp.Run(module);

    Assert.That(result.Value, Is.InstanceOf<IrCmp>());
  }

  [Test]
  public void Recursion_GivenEveryBackEdgeIsBounded_ThenTheComparisonFolds() {
    var (module, callee, main, result) = Program();
    Call(main, callee, Const(2));
    var masked = callee.Entry!.InsertBefore(
      new IrBinary(IrBinaryOp.And, callee.Parameters[0], Const(7)), result);
    Call(callee, callee, masked);

    IpRangeProp.Run(module);

    Assert.That(result.Value, Is.InstanceOf<IrConstantInt>());
  }
}
