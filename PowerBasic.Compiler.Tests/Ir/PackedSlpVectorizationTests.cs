using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PackedSlpVectorizationTests {
  private static IrFunction Create(int lanes = 4, int shift = 0, bool inPlace = false,
      bool barrier = false, bool mixed = false, bool gap = false, bool observe = false,
      IrBinaryOp op = IrBinaryOp.Add) {
    var module = new IrModule("slp");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void));
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var a = module.AddGlobal(new IrGlobalVariable("a", IrType.I8) { Count = 128 });
    var b = module.AddGlobal(new IrGlobalVariable("b", IrType.I8) { Count = 128 });
    var c = inPlace ? a : module.AddGlobal(new IrGlobalVariable("c", IrType.I8) { Count = 128 });
    IrValue At(IrValue root, int offset)
      => offset == 0 ? root : builder.Gep(root, new IrConstantInt(IrType.I32, offset));
    for (var i = 0; i < lanes; ++i) {
      var offset = i * (gap ? 4 : 2);
      var left = builder.Load(IrType.I16, At(a, offset));
      var right = builder.Load(IrType.I16, At(b, offset));
      var value = builder.Binary(mixed && i == 2 ? IrBinaryOp.Xor : op, left, right);
      builder.Store(value, At(c, offset + shift));
      if (i == 1 && barrier)
        builder.Call(IrType.Void, module.AddFunction(new IrFunction("opaque", IrType.Void)));
      if (i == 1 && observe)
        builder.Store(value, At(b, 100));
    }
    builder.Ret();
    return fn;
  }

  [TestCase(8, 4)]
  [TestCase(16, 8)]
  [TestCase(32, 16)]
  [TestCase(64, 32)]
  public void Run_GivenFullWidthAdjacentWordExpressions_ThenReplacesThemWithOneKernel(int width, int lanes) {
    var fn = Create(lanes);
    Assert.That(PackedSlpVectorization.Run(fn, width), Is.EqualTo(1));
    var call = fn.AllInstructions.OfType<IrCall>().Single();
    Assert.Multiple(() => {
      Assert.That(fn.Module!.FindFunction("rt_packed16_add"), Is.Not.Null);
      Assert.That(call.Operands.OfType<IrConstantInt>().Single().Value, Is.EqualTo(lanes));
      Assert.That(fn.AllInstructions.OfType<IrStore>(), Is.Empty);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(IrBinaryOp.Add, "add")]
  [TestCase(IrBinaryOp.Sub, "sub")]
  [TestCase(IrBinaryOp.And, "and")]
  [TestCase(IrBinaryOp.Or, "or")]
  [TestCase(IrBinaryOp.Xor, "xor")]
  [TestCase(IrBinaryOp.Mul, "mul")]
  public void Run_GivenExactInPlaceInput_ThenUsesTheCorrespondingWrapKernel(IrBinaryOp op, string suffix) {
    var fn = Create(inPlace: true, op: op);
    Assert.That(PackedSlpVectorization.Run(fn, 8), Is.EqualTo(1));
    Assert.That(fn.Module!.FindFunction("rt_packed16_" + suffix), Is.Not.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_GivenUnsafeOrIncompletePacks_ThenKeepsScalarStores() {
    foreach (var fn in new[] {
      Create(lanes: 3), Create(inPlace: true, shift: 2), Create(inPlace: true, shift: 1),
      Create(barrier: true), Create(mixed: true), Create(gap: true), Create(observe: true),
      Create(op: IrBinaryOp.SDiv),
    }) {
      var stores = fn.AllInstructions.OfType<IrStore>().ToArray();
      Assert.That(PackedSlpVectorization.Run(fn, 8), Is.Zero);
      Assert.That(fn.AllInstructions.OfType<IrStore>(), Is.EqualTo(stores));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    }
    Assert.That(PackedSlpVectorization.Run(Create(), 0), Is.Zero);
  }
}
