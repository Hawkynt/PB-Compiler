using System.Numerics;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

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

  [TestCase(128)]
  [TestCase(256)]
  [TestCase(512)]
  public void Fold_GivenWideOperands_ThenUsesEveryBit(int bits) {
    var type = IrType.Integer(bits);
    var top = BigInteger.One << (bits - 1);
    var mask = (top << 1) - 1;
    IrConstantWideInt W(BigInteger value) => new(type, value);
    BigInteger? Fold(IrBinaryOp op, BigInteger a, BigInteger b)
      => (IrConstFold.TryFold(new IrBinary(op, W(a), W(b))) as IrConstantWideInt)?.BitPattern;
    Assert.Multiple(() => {
      Assert.That(Fold(IrBinaryOp.Add, mask, 1), Is.EqualTo(BigInteger.Zero));
      Assert.That(Fold(IrBinaryOp.Mul, top + 3, 5), Is.EqualTo(top + 15));
      Assert.That(Fold(IrBinaryOp.UDiv, top, 2), Is.EqualTo(top >> 1));
      Assert.That(Fold(IrBinaryOp.SDiv, top, 2), Is.EqualTo(top + (top >> 1)));
      Assert.That(Fold(IrBinaryOp.AShr, top, bits - 1), Is.EqualTo(mask));
      Assert.That(Fold(IrBinaryOp.LShr, top, bits - 1), Is.EqualTo(BigInteger.One));
      Assert.That(Fold(IrBinaryOp.Shl, 1, bits), Is.Null);
      Assert.That(Fold(IrBinaryOp.UDiv, 1, 0), Is.Null);
      Assert.That(Fold(IrBinaryOp.SDiv, top, mask), Is.Null);
      Assert.That((IrConstFold.TryFold(new IrCmp(IrCmpPred.Slt, W(top), W(0))) as IrConstantInt)?.Value, Is.EqualTo(1));
      Assert.That((IrConstFold.TryFold(new IrCmp(IrCmpPred.Ult, W(top), W(0))) as IrConstantInt)?.Value, Is.EqualTo(0));
    });
  }

  [Test]
  public void Fold_GivenWideCasts_ThenRetainsSignAndLowBits() {
    var negative = new IrConstantInt(IrType.I8, -2);
    var signed = IrConstFold.TryFold(new IrCast(IrCastOp.SExt, negative, IrType.I128)) as IrConstantWideInt;
    var unsigned = IrConstFold.TryFold(new IrCast(IrCastOp.ZExt, negative, IrType.U128)) as IrConstantWideInt;
    Assert.Multiple(() => {
      Assert.That(signed?.BitPattern, Is.EqualTo((BigInteger.One << 128) - 2));
      Assert.That(unsigned?.BitPattern, Is.EqualTo(new BigInteger(254)));
      Assert.That((IrConstFold.TryFold(new IrCast(IrCastOp.Trunc,
        new IrConstantWideInt(IrType.I512, (BigInteger.One << 511) + 0xFFFF), IrType.I16)) as IrConstantInt)?.Value,
        Is.EqualTo(-1));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Legalize_GivenExtendedJoinAndSelect_ThenRemovesExtendedOperations(bool vector) {
    var type = vector ? IrType.Vector(IrType.I16, 8) : IrType.I128;
    var module = new IrModule("join");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1), new IrArgument(IrType.Ptr, 2),
       new IrArgument(IrType.I1, 3)]));
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var b = new IrBuilder(entry);
    var a = b.Load(type, fn.Parameters[0]);
    var c = b.Load(type, fn.Parameters[1]);
    b.CondBr(fn.Parameters[3], left, right);
    b.Position(left);
    b.Br(join);
    b.Position(right);
    b.Br(join);
    b.Position(join);
    var p = b.Phi(type);
    p.AddIncoming(a, left);
    p.AddIncoming(c, right);
    b.Store(b.Select(fn.Parameters[3], p, c), fn.Parameters[2]);
    b.Ret();

    Assert.That(IrExtendedLegalization.TryRun(module, out var error), Is.True, error);
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(module), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrPhi>(), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrSelect>().All(i => i.Type == IrType.I16), Is.True);
      Assert.That(fn.AllInstructions.Any(i => i.Type == type || i.Operands.Any(o => o.Type == type)), Is.False);
    });
  }

  [Test]
  public void Legalize_GivenLoopCarriedSwap_ThenStagesPhiInputsBeforePublishingResults() {
    var type = IrType.Vector(IrType.I16, 4);
    var module = new IrModule("swap");
    var fn = module.AddFunction(new IrFunction("f", IrType.Void,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1), new IrArgument(IrType.Ptr, 2),
       new IrArgument(IrType.I1, 3)]));
    var entry = fn.CreateBlock("entry");
    var loop = fn.CreateBlock("loop");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var a = b.Load(type, fn.Parameters[0]);
    var c = b.Load(type, fn.Parameters[1]);
    b.Br(loop);
    b.Position(loop);
    var p = b.Phi(type);
    var q = b.Phi(type);
    p.AddIncoming(a, entry);
    q.AddIncoming(c, entry);
    p.AddIncoming(q, loop);
    q.AddIncoming(p, loop);
    b.CondBr(fn.Parameters[3], loop, exit);
    b.Position(exit);
    b.Store(p, fn.Parameters[2]);
    b.Ret();

    Assert.That(IrExtendedLegalization.TryRun(module, out var error), Is.True, error);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    // One publication and one staging copy per phi, each four words. The buffers must not be shared.
    var stores = loop.Instructions.OfType<IrStore>().ToArray();
    IrValue Base(IrValue value) => value is IrGep gep ? gep.BasePtr : value;
    var published = stores.Take(8).Select(s => Base(s.Pointer)).Distinct().ToArray();
    var staged = stores.Skip(8).Select(s => Base(s.Pointer)).Distinct().ToArray();
    Assert.Multiple(() => {
      Assert.That(stores, Has.Length.EqualTo(16));
      Assert.That(published, Has.Length.EqualTo(2));
      Assert.That(staged, Has.Length.EqualTo(2));
      Assert.That(staged.Intersect(published), Is.Empty);
    });
  }

  [TestCase("INT128", 128, true)]
  [TestCase("UINT256", 256, false)]
  [TestCase("INT512", 512, true)]
  public void Lowering_GivenWideBasicArithmetic_ThenUsesTypedInstructions(string spelling, int bits, bool signed) {
    var source = $"DIM a AS {spelling}, b AS {spelling}\nREAD n&\na = n&\nb = a + 1\na = b * a\nb = a XOR b\nPRINT b\nDATA 7\n";
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty);
    var module = IrLowering.TryLowerModule(model, out var declined);
    Assert.That(module, Is.Not.Null, declined);
    var type = IrType.Integer(bits, signed);
    var ops = module!.Functions.SelectMany(f => f.AllInstructions).OfType<IrBinary>()
      .Where(b => b.Type.Equals(type)).Select(b => b.Op).ToArray();
    Assert.That(ops, Does.Contain(IrBinaryOp.Add).And.Contain(IrBinaryOp.Mul).And.Contain(IrBinaryOp.Xor));
    Assert.That(IrExtendedLegalization.TryRun(module, out var error), Is.True, error);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(module.Functions.SelectMany(f => f.AllInstructions).Any(i => i.Type.Equals(type)), Is.False);
  }

  [TestCase(true, IrBinaryOp.Add)]
  [TestCase(false, IrBinaryOp.UDiv)]
  [TestCase(false, IrBinaryOp.Mul)]
  public void QwordFallback_GivenMemoryBackedQwords_ThenLowersAllFourWords(bool signed, IrBinaryOp op) {
    var module = MemoryBinaryModule(IrType.Integer(64, signed), op);
    Assert.That(IrExtendedLegalization.RunQwordFallbacks(module), Is.EqualTo(1));
    var fn = module.FindFunction("f")!;
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(module), Is.Empty);
      Assert.That(fn.AllInstructions.Any(i => i.Type == IrType.I64 || i.Type == IrType.U64
        || i.Operands.Any(o => o.Type == IrType.I64 || o.Type == IrType.U64)), Is.False);
      Assert.That(fn.AllInstructions.OfType<IrAlloca>().Any(a => a.Allocated == IrType.I16 && a.Count == 4), Is.True);
      Assert.That(InstructionSelector.TrySelect(fn, out var why), Is.Not.Null, why);
    });
  }

  /// <summary>
  /// A QWORD result once declined rather than be truncated; since #932 it lives in an eight-byte cell
  /// like a QUAD and is selected. That it keeps all 64 bits is `BackendQwordTests`' to show.
  /// </summary>
  [Test]
  public void QwordFallback_GivenUnsignedQwordReturn_ThenSelectsItLikeAQuad() {
    // a QWORD result travels as a QUAD's does, FILD into ST(0) and FISTP back out, which carries all
    // eight bytes whatever their sign; BackendQuadQwordTests runs it end to end
    var fn = new IrFunction("f", IrType.U64);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    b.Ret(new IrConstantInt(IrType.U64, -1));
    Assert.That(InstructionSelector.TrySelect(fn, out var reason), Is.Not.Null, reason);
  }
}
