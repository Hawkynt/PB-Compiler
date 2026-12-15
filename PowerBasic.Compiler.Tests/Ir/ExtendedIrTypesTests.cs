using System.Numerics;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ExtendedIrTypesTests {

  [TestCase(64, 4)]
  [TestCase(128, 8)]
  [TestCase(256, 16)]
  [TestCase(512, 32)]
  public void Vector_GivenPackedWords_ThenRetainsShape(int bits, int lanes) {
    var vector = IrType.Vector(IrType.I16, lanes);
    Assert.Multiple(() => {
      Assert.That(vector.IsVector, Is.True);
      Assert.That(vector.IsInteger, Is.False);
      Assert.That(vector.Bits, Is.EqualTo(bits));
      Assert.That(vector.LaneType, Is.EqualTo(IrType.I16));
      Assert.That(vector.LaneCount, Is.EqualTo(lanes));
      Assert.That(vector.ToString(), Is.EqualTo($"<{lanes} x i16>"));
      Assert.That(vector.SameStorage(IrType.Vector(IrType.U16, lanes)), Is.True);
      Assert.That(vector.SameStorage(IrType.Vector(IrType.I8, lanes * 2)), Is.False);
      Assert.That(vector.SameStorage(IrType.Integer(bits)), Is.False);
    });
  }

  [Test]
  public void Vector_GivenInvalidShape_ThenRejectsIt() {
    Assert.Multiple(() => {
      Assert.Throws<ArgumentOutOfRangeException>(() => IrType.Vector(IrType.I16, 0));
      Assert.Throws<ArgumentOutOfRangeException>(() => IrType.Vector(IrType.I16, 3));
      Assert.Throws<ArgumentOutOfRangeException>(() => IrType.Vector(IrType.I64, int.MaxValue));
      Assert.Throws<ArgumentException>(() => IrType.Vector(IrType.Mbf32, 4));
      Assert.Throws<ArgumentException>(() => IrType.Vector(IrType.Ptr, 4));
      Assert.Throws<ArgumentException>(() => IrType.Vector(IrType.Vector(IrType.I16, 4), 2));
    });
  }

  [TestCase(128)]
  [TestCase(256)]
  [TestCase(512)]
  public void WideConstant_GivenHighBits_ThenRoundTripPreservesAllBits(int bits) {
    var type = IrType.Integer(bits, signed: false);
    var pattern = (BigInteger.One << (bits - 1)) + 42;
    var constant = new IrConstantWideInt(type, pattern);
    var module = new IrModule("wide");
    var function = new IrFunction("f", type, []);
    module.AddFunction(function);
    new IrBuilder(function.CreateBlock("entry")).Ret(constant);
    var read = IrUnitFile.Read(IrUnitFile.Write(module));
    Assert.Multiple(() => {
      Assert.That(constant.BitPattern, Is.EqualTo(pattern));
      Assert.That(new IrConstantWideInt(type, -1).BitPattern, Is.EqualTo((BigInteger.One << bits) - 1));
      Assert.That(new IrConstantWideInt(type, BigInteger.One << bits).BitPattern, Is.Zero);
      Assert.That(IrVerifier.Verify(read), Is.Empty);
      Assert.That(IrPrinter.Print(read), Is.EqualTo(IrPrinter.Print(module)));
      Assert.That(LlvmEmitter.Emit(read), Does.Contain($"ret i{bits} {pattern}"));
    });
  }

  private static IrModule BinaryModule(IrType left, IrType right, IrBinaryOp op) {
    var module = new IrModule("packed");
    var fn = new IrFunction("f", left, [new IrArgument(left, 0), new IrArgument(right, 1)]);
    module.AddFunction(fn);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    b.Ret(b.Binary(op, fn.Parameters[0], fn.Parameters[1]));
    return module;
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Binary_GivenCompatibleVectors_ThenVerifiesAndEmitsLaneOperation(bool floating) {
    var type = IrType.Vector(floating ? IrType.F32 : IrType.I16, floating ? 4 : 8);
    var module = BinaryModule(type, type, floating ? IrBinaryOp.FAdd : IrBinaryOp.Add);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var copy = IrUnitFile.Read(IrUnitFile.Write(module));
    Assert.That(IrPrinter.Print(copy), Is.EqualTo(IrPrinter.Print(module)));
    IrMiddleEndPipeline.Standard().RunOnModule(copy);
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(copy), Is.Empty);
      Assert.That(LlvmEmitter.Emit(copy), Does.Contain(floating ? "fadd <4 x float>" : "add <8 x i16>"));
      Assert.That(InstructionSelector.TrySelect(copy.Functions.Single(), out var why), Is.Null);
      Assert.That(why, Does.Contain("vector"));
      Assert.That(CEmitter.TryEmit(copy, out var cWhy), Is.Null);
      Assert.That(cWhy, Does.Contain("vector"));
    });
  }

  [Test]
  public void Binary_GivenWrongShapeOrOpcode_ThenVerifierRejectsIt() {
    var words = IrType.Vector(IrType.I16, 8);
    var bytes = IrType.Vector(IrType.I8, 16);
    var floats = IrType.Vector(IrType.F32, 4);
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(BinaryModule(words, bytes, IrBinaryOp.Add)), Has.Some.Contains("disagree"));
      Assert.That(IrVerifier.Verify(BinaryModule(words, words, IrBinaryOp.FAdd)), Has.Some.Contains("float op"));
      Assert.That(IrVerifier.Verify(BinaryModule(floats, floats, IrBinaryOp.Add)), Has.Some.Contains("integer op"));
    });
  }
}
