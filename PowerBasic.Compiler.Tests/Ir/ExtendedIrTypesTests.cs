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
      Assert.That(new IrConstantWideInt(type, BigInteger.One << bits).BitPattern, Is.EqualTo(BigInteger.Zero));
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

  [TestCase(64)]
  [TestCase(128)]
  [TestCase(256)]
  [TestCase(512)]
  public void Legalize_GivenPackedWordMemoryOperation_ThenScalarTargetCanSelectIt(int bits) {
    var vector = IrType.Vector(IrType.I16, bits / 16);
    var module = MemoryBinaryModule(vector, IrBinaryOp.Add);
    Assert.That(IrExtendedLegalization.TryRun(module, out var error), Is.True, error);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var function = module.FindFunction("f")!;
    Assert.Multiple(() => {
      Assert.That(function.AllInstructions.OfType<IrBinary>().Count(b => b.Op == IrBinaryOp.Add),
        Is.EqualTo(vector.LaneCount));
      Assert.That(function.AllInstructions.Any(i => i.Type.IsVector || i.Operands.Any(o => o.Type.IsVector)), Is.False);
      Assert.That(InstructionSelector.TrySelect(function, out var why), Is.Not.Null, why);
    });
  }

  [Test]
  public void Legalize_GivenWideMemoryArithmetic_ThenReusesPortableWordHelper() {
    var module = MemoryBinaryModule(IrType.I256, IrBinaryOp.Mul);
    Assert.That(IrExtendedLegalization.TryRun(module, out var error), Is.True, error);
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(module), Is.Empty);
      Assert.That(module.FindFunction("pb_wide_mul"), Is.Not.Null);
      Assert.That(module.FindFunction("f")!.AllInstructions.OfType<IrCall>().Select(c => c.Callee),
        Does.Contain(module.FindFunction("pb_wide_mul")));
    });
  }

  [Test]
  public void Legalize_GivenExtendedAbi_ThenDeclinesWithoutMutatingModule() {
    var vector = IrType.Vector(IrType.I16, 8);
    var module = BinaryModule(vector, vector, IrBinaryOp.Add);
    var before = IrPrinter.Print(module);
    Assert.Multiple(() => {
      Assert.That(IrExtendedLegalization.TryRun(module, out var error), Is.False);
      Assert.That(error, Does.Contain("signature"));
      Assert.That(IrPrinter.Print(module), Is.EqualTo(before));
    });
  }

  [Test]
  public void Legalize_GivenPackedTarget_ThenReusesDosKernel() {
    var module = MemoryBinaryModule(IrType.Vector(IrType.I16, 16), IrBinaryOp.Xor);
    Assert.That(IrExtendedLegalization.TryRun(module, out var error, packedVectorBytes: 16), Is.True, error);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(module.FindFunction("f")!.AllInstructions.OfType<IrCall>().Single().Callee,
      Is.SameAs(module.FindFunction("rt_packed16_xor")));
  }

  private static IrModule MemoryBinaryModule(IrType type, IrBinaryOp op) {
    var module = new IrModule("memory");
    var function = new IrFunction("f", IrType.Void,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1), new IrArgument(IrType.Ptr, 2)]);
    module.AddFunction(function);
    var b = new IrBuilder(function.CreateBlock("entry"));
    var left = b.Load(type, function.Parameters[0]);
    var right = b.Load(type, function.Parameters[1]);
    b.Store(b.Binary(op, left, right), function.Parameters[2]);
    b.Ret();
    return module;
  }
}
