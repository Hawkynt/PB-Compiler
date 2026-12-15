using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class SaturatingPackRecognitionTests {

  [TestCase(false, 0, 255, "rt_packed16_pack_unsigned")]
  [TestCase(true, -128, 127, "rt_packed16_pack_signed")]
  public void GivenExactBounds_WhenVectorized_ThenSelectsMatchingKernelAndPreservesCounter(
      bool signed, int lower, int upper, string kernel) {
    var function = Loop(signed, lower, upper);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.EqualTo(1));
    var call = function.AllInstructions.OfType<IrCall>().Single();
    Assert.Multiple(() => {
      Assert.That(call.Callee.Name, Is.EqualTo(kernel));
      Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(40));
      Assert.That(((IrConstantInt)call.Args.ElementAt(3)).Value, Is.EqualTo(19));
      Assert.That(IrPrinter.Print(function), Does.Contain("ret i16 19"));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(false, 0, 254, 1, 19, false)]
  [TestCase(false, 1, 255, 1, 19, false)]
  [TestCase(true, -127, 127, 1, 19, false)]
  [TestCase(false, 0, 255, 2, 19, false)]
  [TestCase(false, 0, 255, 1, 18, false)]
  [TestCase(false, 0, 255, 1, 19, true)]
  public void GivenWrongBoundsStrideSizeOrExtraStore_WhenVectorized_ThenKeepsLoop(
      bool signed, int lower, int upper, int stride, int capacity, bool extraStore) {
    var function = Loop(signed, lower, upper, stride, capacity, extraStore);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.Zero);
    Assert.That(function.AllInstructions.OfType<IrCall>(), Is.Empty);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  private static IrFunction Loop(bool signed, int lower, int upper, int stride = 1,
      int capacity = 19, bool extraStore = false) {
    var module = new IrModule("test");
    var function = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = function.CreateBlock("entry");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    var byteType = signed ? IrType.I8 : IrType.U8;
    var source = entry.Append(new IrAlloca(IrType.I16) { Count = 19 });
    var destination = entry.Append(new IrAlloca(byteType) { Count = capacity });
    new IrBuilder(entry).Br(header);
    IrConstantInt Word(int value) => new(IrType.I16, value);
    var h = new IrBuilder(header);
    var counter = h.Phi(IrType.I16);
    h.CondBr(h.Cmp(IrCmpPred.Slt, counter, Word(19)), body, exit);

    var b = new IrBuilder(body);
    var offset = b.SExt(counter, IrType.I32);
    var load = b.Load(IrType.I16, b.Gep(source, b.Mul(offset, IrBuilder.ConstI32(2))));
    var raw = b.Add(load, Word(40));
    var low = b.Select(b.Cmp(IrCmpPred.Slt, raw, Word(lower)), Word(lower), raw);
    var high = b.Select(b.Cmp(IrCmpPred.Sgt, low, Word(upper)), Word(upper), low);
    var destinationPointer = b.Gep(destination, b.Mul(offset, IrBuilder.ConstI32(stride)));
    b.Store(b.Trunc(high, byteType), destinationPointer);
    if (extraStore)
      b.Store(load, source);
    var next = b.Add(counter, Word(1));
    b.Br(header);
    counter.AddIncoming(Word(0), entry);
    counter.AddIncoming(next, body);
    new IrBuilder(exit).Ret(counter);
    return function;
  }
}
