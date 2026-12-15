using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class StringAndArrayFactTests {

  [Test]
  public void Length_GivenFilledString_ThenFoldsWithoutDroppingItsConsumption() {
    var module = new IrModule("test");
    var space = module.AddFunction(new IrFunction("rt_str_space", IrType.Ptr,
      [new IrArgument(IrType.I32, 0)]));
    var len = module.AddFunction(new IrFunction("rt_str_len", IrType.I32,
      [new IrArgument(IrType.Ptr, 0)]));
    var function = module.AddFunction(new IrFunction("main", IrType.I32));
    var entry = function.CreateBlock("entry");
    var filled = entry.Append(new IrCall(IrType.Ptr, space, [new IrConstantInt(IrType.I32, 7)]));
    var length = entry.Append(new IrCall(IrType.I32, len, [filled]));
    entry.Append(new IrRet(length));

    StringConstantFold.Run(module);

    Assert.Multiple(() => {
      Assert.That(((IrRet)entry.Terminator!).Value, Is.TypeOf<IrConstantInt>());
      Assert.That(((IrRet)entry.Terminator!).Value is IrConstantInt { Value: 7 }, Is.True);
      Assert.That(entry.Instructions.OfType<IrCall>().Any(c =>
        c.Callee is IrFunction { Name: "rt_str_free" } && ReferenceEquals(c.GetOperand(1), filled)), Is.True);
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void FirstByte_GivenLiteralContainingHighByte_ThenFoldsUnsignedByte() {
    var module = new IrModule("test");
    var literal = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var asc = module.AddFunction(new IrFunction("rt_str_asc", IrType.I32,
      [new IrArgument(IrType.Ptr, 0)]));
    var function = module.AddFunction(new IrFunction("main", IrType.I32));
    var entry = function.CreateBlock("entry");
    var handle = entry.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant([255, 0]), new IrConstantInt(IrType.I32, 2)]));
    var code = entry.Append(new IrCall(IrType.I32, asc, [handle]));
    entry.Append(new IrRet(code));

    StringConstantFold.Run(module);

    Assert.That(((IrRet)entry.Terminator!).Value is IrConstantInt { Value: 255 }, Is.True);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Element_GivenReachingStore_ThenOnlyUnclobberedLoadHasExactValue(bool clobber) {
    var module = new IrModule("test");
    var opaque = module.AddFunction(new IrFunction("opaque", IrType.Void));
    var function = module.AddFunction(new IrFunction("main", IrType.I1));
    var entry = function.CreateBlock("entry");
    var next = function.CreateBlock("next");
    var array = entry.Append(new IrAlloca(IrType.I32) { Count = 4 });
    var element = entry.Append(new IrGep(array, new IrConstantInt(IrType.I32, 2), IrType.I32));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, 17), element));
    entry.Append(new IrBr(next));
    if (clobber)
      next.Append(new IrCall(IrType.Void, opaque, []));
    var load = next.Append(new IrLoad(IrType.I32, element));
    var comparison = next.Append(new IrCmp(IrCmpPred.Eq, load, new IrConstantInt(IrType.I32, 17)));
    next.Append(new IrRet(comparison));

    RangeCheckElim.Run(function);

    Assert.That(((IrRet)next.Terminator!).Value is IrConstantInt { Value: 1 }, Is.EqualTo(!clobber));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }
}
