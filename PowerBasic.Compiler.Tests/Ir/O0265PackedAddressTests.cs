using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class O0265PackedAddressTests {

  private static IrFunction MakeLoop(bool nonlinear, bool shifted, bool outOfBounds) {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void));
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var a = entry.Append(new IrAlloca(IrType.I16) { Count = 512 });
    var b = entry.Append(new IrAlloca(IrType.I16) { Count = 512 });
    var d = entry.Append(new IrAlloca(IrType.I16) { Count = 512 });
    var c = entry.Append(new IrAlloca(IrType.I16) { Count = outOfBounds ? 7 : 512 });
    entry.Append(new IrBr(head));
    var i = head.AppendPhi(new IrPhi(IrType.I16));
    var test = head.Append(new IrCmp(IrCmpPred.Slt, i, new IrConstantInt(IrType.I16, 8)));
    head.Append(new IrCondBr(test, body, exit));

    var builder = new IrBuilder(body);
    IrConstantInt C(int value) => new(IrType.I16, value);
    var index = builder.Mul(i, C(2));
    IrValue aIndex = index;
    if (nonlinear) {
      // The first three iterations all agree with 2*i, but the fourth does not.
      var term = builder.Mul(builder.Mul(i, builder.Sub(i, C(1))), builder.Sub(i, C(2)));
      aIndex = builder.Add(index, term);
    }
    var left = builder.Load(IrType.I16, builder.Gep(a, aIndex));
    var right = builder.Load(IrType.I16, builder.Gep(b, index));
    var addend = builder.Load(IrType.I16, builder.Gep(d, index));
    var result = builder.Add(builder.Mul(left, right), addend);
    var target = shifted ? builder.Gep(a, builder.Add(index, C(2))) : builder.Gep(c, index);
    builder.Store(result, target);
    var next = builder.Add(i, C(1));
    builder.Br(head);
    new IrBuilder(exit).Ret();
    i.AddIncoming(C(0), entry);
    i.AddIncoming(next, body);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return fn;
  }

  [TestCase(false, false, false, 1)]
  [TestCase(true, false, false, 0)]
  [TestCase(false, true, false, 0)]
  [TestCase(false, false, true, 0)]
  public void Run_GivenAddressProgression_ThenOnlyProvenOrderedInBoundsLanesArePacked(
      bool nonlinear, bool shifted, bool outOfBounds, int expected) {
    var fn = MakeLoop(nonlinear, shifted, outOfBounds);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
