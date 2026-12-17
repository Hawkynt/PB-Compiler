using PowerBasic.Compiler.Backend.X86Native;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>O0151: only proven, independent byte-indexed dword lookups qualify for a guarded gather.</summary>
[TestFixture]
public sealed class GatherSelectionTests {

  private static IrModule Loop(int trip, int tableCount = 256, bool signed = false, bool alias = false,
      bool speed = true) {
    var module = new IrModule("gather") { OwnsGlobalStorageLayout = true };
    var fn = module.AddFunction(new IrFunction("main", IrType.Void, []));
    var indices = module.AddGlobal(new IrGlobalVariable("indices", signed ? IrType.I8 : IrType.U8) { Count = trip });
    var table = module.AddGlobal(new IrGlobalVariable("table", IrType.I32) { Count = tableCount });
    var output = alias ? table : module.AddGlobal(new IrGlobalVariable("output", IrType.I32) { Count = trip });
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));
    var b = new IrBuilder(entry);
    b.Br(header);
    b.Position(header);
    var counter = b.Phi(IrType.I16);
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    b.CondBr(b.Cmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, trip)), body, exit);
    b.Position(body);
    var i = b.SExt(counter, IrType.I32);
    var index = b.Load(indices.ValueType, b.Gep(indices, i));
    var extended = signed ? b.SExt(index, IrType.I32) : b.ZExt(index, IrType.I32);
    var value = b.Load(IrType.I32, b.Gep(table, b.Shl(extended, IrBuilder.ConstI32(2))));
    b.Store(value, b.Gep(output, b.Mul(i, IrBuilder.ConstI32(4))));
    var next = b.Add(counter, new IrConstantInt(IrType.I16, 1));
    counter.AddIncoming(next, body);
    b.Br(header);
    b.Position(exit);
    b.Store(b.SExt(counter, IrType.I32), module.AddGlobal(new IrGlobalVariable("final", IrType.I32)));
    b.Ret();
    if (speed)
      new IrPassManager { OptimizeForSpeed = true }.RunOnModule(module);
    return module;
  }

  [Test]
  public void Select_GivenProvenLookupAndSpeed_ThenReplacesLoopAndPreservesCounter() {
    var module = Loop(259);
    var fn = module.FindFunction("main")!;
    Assert.That(PackedLoopVectorization.RunGather(fn), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(fn.AllInstructions.OfType<IrCall>().Single().Args.ElementAt(3),
        Is.TypeOf<IrConstantInt>().With.Property("Value").EqualTo(259L));
      Assert.That(((IrCast)fn.AllInstructions.OfType<IrStore>().Single().Value).Value,
        Is.TypeOf<IrConstantInt>().With.Property("Value").EqualTo(259L));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [TestCase(255, 256, false, false, true)]
  [TestCase(259, 255, false, false, true)]
  [TestCase(259, 256, true, false, true)]
  [TestCase(259, 259, false, true, true)]
  [TestCase(259, 256, false, false, false)]
  public void Select_GivenIneligibleLookup_ThenKeepsScalar(int trip, int tableCount, bool signed,
      bool alias, bool speed) {
    var module = Loop(trip, tableCount, signed, alias, speed);
    var fn = module.FindFunction("main")!;
    Assert.That(PackedLoopVectorization.RunGather(fn), Is.Zero);
    Assert.That(fn.Blocks, Has.Count.EqualTo(4));
  }

  [Test]
  public void Emit_GivenGatherKernel_ThenEncodesAvx2AndOsStateGuard() {
    var module = Loop(259);
    Assert.That(PackedLoopVectorization.RunGather(module.FindFunction("main")!), Is.EqualTo(1));
    var program = X86NativeCompiler.TryCompile(module, X86Machine.Amd64, out var declined);
    Assert.That(program, Is.Not.Null, declined);
    var code = Convert.ToHexString(program!.Assembler.Text.ToArray());
    Assert.Multiple(() => {
      Assert.That(code, Does.Contain("C4E27D310E"), "VPMOVZXBD ymm1, [rsi]");
      Assert.That(code, Does.Contain("C4E26D90048B"), "VPGATHERDD ymm0, [rbx+ymm1*4], ymm2");
      Assert.That(code, Does.Contain("C5ED76D2"), "VPCMPEQD restores all mask bits");
      Assert.That(code, Does.Contain("C5FE7F07"), "VMOVDQU [rdi], ymm0");
      Assert.That(code, Does.Contain("0FA2"), "CPUID");
      Assert.That(code, Does.Contain("0F01D0"), "XGETBV");
    });
  }

  [Test]
  public void Execute_GivenRepeatedBoundaryIndicesAndTail_ThenMatchesScalar() {
    // A reverse-order producer and a second observable read prevent temporary-array fusion
    // from replacing the index load with its producer expression before gather selection.
    const string source = """
      $OPTIMIZE SPEED
      DIM i%, src(0 TO 258) AS BYTE, pal&(0 TO 255), dst&(0 TO 258)
      FOR i% = 0 TO 255
        pal&(i%) = CLNG(i%) * 100003 - 5000000
      NEXT
      FOR i% = 0 TO 258
        src(258 - i%) = (i% * 17) MOD 256
      NEXT
      FOR i% = 0 TO 258
        dst&(i%) = pal&(src(i%))
      NEXT
      PRINT i%
      FOR i% = 0 TO 258
        PRINT src(i%); dst&(i%)
      NEXT
      PRINT i%
      END
      """;
    var scalar = source.Replace("$OPTIMIZE SPEED", "$OPTIMIZE OFF", StringComparison.Ordinal);
    var actual = FlatTargets.RunOn("x64", source, image =>
      Assert.That(image.AsSpan().IndexOf(Convert.FromHexString("C4E26D90048B")), Is.GreaterThanOrEqualTo(0),
        "source selects VPGATHERDD"));
    var expected = FlatTargets.RunOn("x64", scalar, image =>
      Assert.That(image.AsSpan().IndexOf(Convert.FromHexString("C4E26D90048B")), Is.EqualTo(-1), "OFF remains scalar"));
    Assert.That(actual, Is.EqualTo(expected));
  }
}
