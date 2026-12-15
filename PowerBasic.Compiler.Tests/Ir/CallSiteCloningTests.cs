using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class CallSiteCloningTests {

  [TestCase(true)]
  [TestCase(false)]
  public void Range_GivenDifferentSmallArguments_ThenOnlyOwnedCallsShareASpecializedBody(bool ownsAbi) {
    var module = new IrModule("t") { OwnsProcedureAbi = ownsAbi };
    var n = new IrArgument(IrType.I16, 0, "n");
    var callee = module.AddFunction(new IrFunction("small", IrType.I16, [n]));
    var body = callee.CreateBlock("entry");
    var test = body.Append(new IrCmp(IrCmpPred.Slt, n, new IrConstantInt(IrType.I16, 10)));
    body.Append(new IrRet(body.Append(new IrSelect(test, new IrConstantInt(IrType.I16, 1),
      new IrConstantInt(IrType.I16, 2)))));

    var caller = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry = caller.CreateBlock("entry");
    var a = entry.Append(new IrCall(IrType.I16, callee, [new IrConstantInt(IrType.I16, 3)]));
    var b = entry.Append(new IrCall(IrType.I16, callee, [new IrConstantInt(IrType.I16, 4)]));
    var c = entry.Append(new IrCall(IrType.I16, callee, [new IrConstantInt(IrType.I16, 10)]));
    entry.Append(new IrRet());

    Assert.That(CallSiteCloning.Run(module), Is.EqualTo(ownsAbi ? 1 : 0));
    Assert.That(c.Callee, Is.SameAs(callee));
    Assert.That(a.Callee, Is.SameAs(b.Callee));
    Assert.That(a.ArgCount, Is.EqualTo(1));
    if (ownsAbi) {
      Assert.That(a.Callee, Is.Not.SameAs(callee));
      var clone = (IrFunction)a.Callee;
      Assert.That(clone.ClonedFrom, Is.EqualTo(callee.Name));
      Assert.That(clone.AllInstructions.OfType<IrCmp>(), Is.Empty);
      Assert.That(CallSiteCloning.Run(module), Is.Zero);
    } else {
      Assert.That(a.Callee, Is.SameAs(callee));
    }
    foreach (var function in module.Functions)
      Assert.That(IrVerifier.Verify(function), Is.Empty);
  }
}
