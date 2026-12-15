using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class AggregateRawBitFloatingEqualityTests {

  private static IrModule Lower(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35);
    var model = Binder.Bind(unit, Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    return module!;
  }

  [Test]
  public void Run_GivenSingleRecordEquality_WhenScalarized_ThenItComparesRawI32Bits() {
    // Given whole-record byte equality whose complete layout is one IEEE binary32 field.
    var module = Lower("""
      TYPE Sample
        Value AS SINGLE
      END TYPE
      PRINT EqualBits%(1!, 2!)
      END
      FUNCTION EqualBits%(BYVAL x AS SINGLE, BYVAL y AS SINGLE)
        DIM a AS Sample
        DIM b AS Sample
        a.Value = x
        b.Value = y
        IF a = b THEN EqualBits% = 1 ELSE EqualBits% = 0
      END FUNCTION
      """);
    var function = module.Functions.Single(f => f.Name.Equals("EqualBits", StringComparison.OrdinalIgnoreCase));

    // When aggregate block equality is scalarized before the cleanup passes.
    var changes = AggregateBlockScalarization.Run(function);

    // Then the float values are reinterpreted, never numerically compared. This preserves the
    // distinction between +0/-0 and between distinct NaN payloads that rt_mem_compare observed.
    var bitcasts = function.AllInstructions.OfType<IrCast>()
      .Where(cast => cast.Op == IrCastOp.BitCast)
      .ToList();
    Assert.Multiple(() => {
      Assert.That(changes, Is.EqualTo(1));
      Assert.That(function.AllInstructions.OfType<IrCall>()
        .Any(call => call.Callee is IrFunction { Name: "rt_mem_compare" }), Is.False);
      Assert.That(bitcasts, Has.Count.EqualTo(2));
      Assert.That(bitcasts.All(cast => cast.Value.Type == IrType.F32 && cast.Type == IrType.U32), Is.True);
      Assert.That(function.AllInstructions.OfType<IrCmp>()
        .Any(cmp => cmp.Pred == IrCmpPred.Eq && cmp.Lhs.Type == IrType.U32 && cmp.Rhs.Type == IrType.U32), Is.True);
      Assert.That(function.AllInstructions.OfType<IrCmp>()
        .Any(cmp => cmp.Pred is IrCmpPred.Foeq or IrCmpPred.Fone), Is.False);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenDoubleRecordEquality_WhenScalarized_ThenItComparesRawI64Bits() {
    // Given the same byte-equality shape at IEEE binary64 width.
    var module = Lower("""
      TYPE Sample
        Value AS DOUBLE
      END TYPE
      PRINT EqualBits%(1#, 2#)
      END
      FUNCTION EqualBits%(BYVAL x AS DOUBLE, BYVAL y AS DOUBLE)
        DIM a AS Sample
        DIM b AS Sample
        a.Value = x
        b.Value = y
        IF a = b THEN EqualBits% = 1 ELSE EqualBits% = 0
      END FUNCTION
      """);
    var function = module.Functions.Single(f => f.Name.Equals("EqualBits", StringComparison.OrdinalIgnoreCase));

    // When scalarized.
    Assert.That(AggregateBlockScalarization.Run(function), Is.EqualTo(1));

    // Then binary64 is likewise compared as its exact 64-bit representation.
    var bitcasts = function.AllInstructions.OfType<IrCast>()
      .Where(cast => cast.Op == IrCastOp.BitCast)
      .ToList();
    Assert.Multiple(() => {
      Assert.That(bitcasts, Has.Count.EqualTo(2));
      Assert.That(bitcasts.All(cast => cast.Value.Type == IrType.F64 && cast.Type == IrType.U64), Is.True);
      Assert.That(function.AllInstructions.OfType<IrCmp>()
        .Any(cmp => cmp.Pred == IrCmpPred.Eq && cmp.Lhs.Type == IrType.U64 && cmp.Rhs.Type == IrType.U64), Is.True);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(80, false)]
  [TestCase(32, true)]
  [TestCase(64, true)]
  public void Run_GivenWideOrNonIeeeStorage_WhenCompared_ThenEveryStoredByteIsObserved(int bits, bool mbf) {
    var type = IrType.Floating(bits, mbf ? IrFloatFormat.Mbf : IrFloatFormat.Ieee);
    var size = bits / 8;
    var function = new IrFunction("probe", IrType.I1, [new IrArgument(type, 0), new IrArgument(type, 1)]);
    var entry = function.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var left = entry.Append(new IrAlloca(IrType.I8) { Count = size });
    var right = entry.Append(new IrAlloca(IrType.I8) { Count = size });
    builder.Store(function.Parameters[0], left);
    builder.Store(function.Parameters[1], right);
    var compare = new IrFunction("rt_mem_compare", IrType.I16, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1), new IrArgument(IrType.I32, 2),
    ]);
    var result = builder.Call(IrType.I16, compare, left, right, IrBuilder.ConstI32(size));
    builder.Ret(builder.Cmp(IrCmpPred.Ne, result, new IrConstantInt(IrType.I16, 0)));

    Assert.That(AggregateBlockScalarization.Run(function), Is.EqualTo(1));
    var loads = function.AllInstructions.OfType<IrLoad>().ToList();
    Assert.Multiple(() => {
      Assert.That(function.AllInstructions.OfType<IrCall>(), Is.Empty);
      Assert.That(function.AllInstructions.OfType<IrCast>(), Is.Empty);
      Assert.That(loads.All(load => load.Type == IrType.U8), Is.True);
      Assert.That(loads.Where(load => ReferencesBase(load.Pointer, left)).Select(load => Offset(load.Pointer)),
        Is.EqualTo(Enumerable.Range(0, size).Select(i => (long)i)));
      Assert.That(loads.Where(load => ReferencesBase(load.Pointer, right)).Select(load => Offset(load.Pointer)),
        Is.EqualTo(Enumerable.Range(0, size).Select(i => (long)i)));
      Assert.That(function.AllInstructions.OfType<IrCmp>().Count(cmp => cmp.Pred == IrCmpPred.Eq), Is.EqualTo(size));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenExtendedCopy_WhenScalarized_ThenRawSnapshotPrecedesEveryDestinationStore() {
    var function = new IrFunction("probe", IrType.F80, [new IrArgument(IrType.F80, 0)]);
    var entry = function.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var source = entry.Append(new IrAlloca(IrType.I8) { Count = 10 });
    var destination = entry.Append(new IrAlloca(IrType.I8) { Count = 10 });
    builder.Store(function.Parameters[0], source);
    var copy = new IrFunction("llvm.memcpy.p0.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    builder.Call(IrType.Void, copy, destination, source, IrBuilder.ConstI32(10), IrBuilder.ConstBool(false));
    builder.Ret(builder.Load(IrType.F80, destination));

    Assert.That(AggregateBlockScalarization.Run(function), Is.EqualTo(1));
    var instructions = function.AllInstructions.ToList();
    var loads = instructions.OfType<IrLoad>().Where(load => ReferencesBase(load.Pointer, source)).ToList();
    var stores = instructions.OfType<IrStore>().Where(store => ReferencesBase(store.Pointer, destination)).ToList();
    Assert.Multiple(() => {
      Assert.That(instructions.OfType<IrCall>(), Is.Empty);
      Assert.That(loads.All(load => load.Type == IrType.U8), Is.True);
      Assert.That(stores.All(store => store.Value.Type == IrType.U8), Is.True);
      Assert.That(loads.Select(load => Offset(load.Pointer)), Is.EqualTo(Enumerable.Range(0, 10).Select(i => (long)i)));
      Assert.That(stores.Select(store => Offset(store.Pointer)), Is.EqualTo(Enumerable.Range(0, 10).Select(i => (long)i)));
      Assert.That(loads.Max(load => instructions.IndexOf(load)), Is.LessThan(stores.Min(store => instructions.IndexOf(store))));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  private static bool ReferencesBase(IrValue pointer, IrValue expected)
    => ReferenceEquals(pointer, expected) || pointer is IrGep gep && ReferenceEquals(gep.BasePtr, expected);

  private static long Offset(IrValue pointer)
    => pointer is IrGep { ByteOffset: IrConstantInt offset } ? offset.Value : 0;

  [Test]
  public void Pipeline_GivenMixedIntegerAndSingleRecordEquality_WhenOptimized_ThenBackingAndMemCompareDisappear() {
    // Given a complete mixed layout: ordinary integer equality and raw-bit SINGLE equality can be
    // conjoined without changing any byte observable to the original whole-record comparison.
    var module = Lower("""
      TYPE Sample
        Tag AS INTEGER
        Value AS SINGLE
      END TYPE
      PRINT EqualBits%(1%, 1!, 1%, 2!)
      END
      FUNCTION EqualBits%(BYVAL at%, BYVAL av AS SINGLE, BYVAL bt%, BYVAL bv AS SINGLE)
        DIM a AS Sample
        DIM b AS Sample
        a.Tag = at% : a.Value = av
        b.Tag = bt% : b.Value = bv
        IF a = b THEN EqualBits% = 1 ELSE EqualBits% = 0
      END FUNCTION
      """);
    var pipeline = IrMiddleEndPipeline.Standard();
    pipeline.VerifyEachPass = true;
    pipeline.RunOnModule(module);
    var function = module.Functions.Single(f => f.Name.Equals("EqualBits", StringComparison.OrdinalIgnoreCase));

    // Then O0059 feeds ordinary aggregate SROA/mem2reg instead of leaving byte-backed records solely
    // because one independent field happens to be floating-point.
    Assert.Multiple(() => {
      Assert.That(function.AllInstructions.OfType<IrCall>()
        .Any(call => call.Callee is IrFunction { Name: "rt_mem_compare" }), Is.False);
      Assert.That(function.AllInstructions.OfType<IrAlloca>()
        .Any(alloca => alloca.Allocated == IrType.I8 && alloca.Count == 6), Is.False);
      Assert.That(function.AllInstructions.OfType<IrCmp>()
        .Any(cmp => cmp.Pred is IrCmpPred.Foeq or IrCmpPred.Fone), Is.False);
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void CEmitter_GivenRawFloatEqualityBitcasts_ThenItCopiesObjectRepresentations() {
    // Given optimized IR containing the raw f32 -> u32 casts introduced by O0059.
    var module = Lower("""
      TYPE Sample
        Value AS SINGLE
      END TYPE
      PRINT EqualBits%(1!, 2!)
      END
      FUNCTION EqualBits%(BYVAL x AS SINGLE, BYVAL y AS SINGLE)
        DIM a AS Sample
        DIM b AS Sample
        a.Value = x
        b.Value = y
        IF a = b THEN EqualBits% = 1 ELSE EqualBits% = 0
      END FUNCTION
      """);
    var function = module.Functions.Single(f => f.Name.Equals("EqualBits", StringComparison.OrdinalIgnoreCase));
    Assert.That(AggregateBlockScalarization.Run(function), Is.EqualTo(1));

    // When emitted as portable C99, BitCast must not become a numeric C cast. memcpy over an
    // addressable compound literal preserves the exact object representation and obeys aliasing rules.
    var c = CEmitter.Emit(module);

    Assert.Multiple(() => {
      Assert.That(c, Does.Contain("memcpy(&"));
      Assert.That(c, Does.Contain("&(float){ "));
      Assert.That(c, Does.Not.Contain(" = (int32_t)v"));
    });
  }
}
