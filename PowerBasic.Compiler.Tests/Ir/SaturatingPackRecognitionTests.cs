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

  [TestCase(false, 255, "rt_packed8_addsat_unsigned", 255)]
  [TestCase(false, -255, "rt_packed8_subsat_unsigned", 255)]
  [TestCase(true, 127, "rt_packed8_addsat_signed", 127)]
  [TestCase(true, -128, "rt_packed8_addsat_signed", -128)]
  [TestCase(true, -127, "rt_packed8_subsat_signed", 127)]
  [TestCase(true, 128, "rt_packed8_subsat_signed", -128)]
  public void GivenWidenedByteArithmetic_WhenVectorized_ThenSelectsSaturatingOperation(
      bool signed, int addend, string kernel, int bias) {
    var function = Loop(signed, signed ? -128 : 0, signed ? 127 : 255, byteSource: true, addend: addend);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.EqualTo(1));
    var call = function.AllInstructions.OfType<IrCall>().Single();
    Assert.That(call.Callee.Name, Is.EqualTo(kernel));
    Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(bias));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(false, 256)]
  [TestCase(false, -256)]
  [TestCase(true, 129)]
  [TestCase(true, -129)]
  public void GivenUnrepresentableByteBias_WhenVectorized_ThenKeepsLoop(bool signed, int addend) {
    var function = Loop(signed, signed ? -128 : 0, signed ? 127 : 255, byteSource: true, addend: addend);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.Zero);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(false, 40, true, false)]
  [TestCase(false, -40, false, true)]
  [TestCase(true, 40, true, false)]
  [TestCase(true, -40, false, true)]
  public void GivenUnreachableClampArm_WhenRemoved_ThenStillSelectsSaturation(
      bool signed, int addend, bool omitLower, bool omitUpper) {
    var function = Loop(signed, signed ? -128 : 0, signed ? 127 : 255, byteSource: true,
      addend: addend, omitLower: omitLower, omitUpper: omitUpper);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(false, 40, false, true)]
  [TestCase(false, -40, true, false)]
  [TestCase(true, 40, false, true)]
  [TestCase(true, -40, true, false)]
  public void GivenReachableClampArm_WhenMissing_ThenKeepsLoop(
      bool signed, int addend, bool omitLower, bool omitUpper) {
    var function = Loop(signed, signed ? -128 : 0, signed ? 127 : 255, byteSource: true,
      addend: addend, omitLower: omitLower, omitUpper: omitUpper);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.Zero);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(false, "rt_packed16_pack_signed")]
  [TestCase(true, "rt_packed8_subsat_signed")]
  public void GivenExactSingleClamp_WhenVectorized_ThenUsesSignedKernel(bool byteSource, string kernel) {
    var function = Loop(true, -128, 127, byteSource: byteSource, addend: -40, floatLower: -128);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.EqualTo(1));
    Assert.That(function.AllInstructions.OfType<IrCall>().Single().Callee.Name, Is.EqualTo(kernel));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(-127.5)]
  [TestCase(-32769.0)]
  [TestCase(double.NaN)]
  public void GivenInexactSingleClamp_WhenVectorized_ThenKeepsLoop(double bound) {
    var function = Loop(true, -128, 127, floatLower: bound);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.Zero);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  private static IrFunction Loop(bool signed, int lower, int upper, int stride = 1,
      int capacity = 19, bool extraStore = false, bool byteSource = false, int addend = 40,
      bool omitLower = false, bool omitUpper = false, double? floatLower = null) {
    var module = new IrModule("test");
    var function = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = function.CreateBlock("entry");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    var byteType = signed ? IrType.I8 : IrType.U8;
    var sourceType = byteSource ? byteType : IrType.I16;
    var source = entry.Append(new IrAlloca(sourceType) { Count = 19 });
    var destination = entry.Append(new IrAlloca(byteType) { Count = capacity });
    new IrBuilder(entry).Br(header);
    IrConstantInt Word(int value) => new(IrType.I16, value);
    var h = new IrBuilder(header);
    var counter = h.Phi(IrType.I16);
    h.CondBr(h.Cmp(IrCmpPred.Slt, counter, Word(19)), body, exit);

    var b = new IrBuilder(body);
    var offset = b.SExt(counter, IrType.I32);
    var load = b.Load(sourceType, b.Gep(source, b.Mul(offset, IrBuilder.ConstI32(byteSource ? 1 : 2))));
    IrValue widened = byteSource ? b.Cast(signed ? IrCastOp.SExt : IrCastOp.ZExt, load, IrType.I16) : load;
    var raw = b.Add(widened, Word(addend));
    IrValue low = omitLower || floatLower.HasValue ? raw : b.Select(b.Cmp(IrCmpPred.Slt, raw, Word(lower)), Word(lower), raw);
    if (floatLower is { } bound) {
      // The BASIC negative-literal MIN%/MAX% lowering goes through SINGLE.
      // Build the exact SSA form without leaving the unused integer clamp behind.
      var floating = b.Cast(IrCastOp.SIToFP, raw, IrType.F32);
      var constant = new IrConstantFloat(IrType.F32, bound);
      low = b.Cast(IrCastOp.FPToSIRound,
        b.Select(b.Cmp(IrCmpPred.Fole, floating, constant), constant, floating), IrType.I16);
    }
    IrValue high = omitUpper ? low : b.Select(b.Cmp(IrCmpPred.Sgt, low, Word(upper)), Word(upper), low);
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
