using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0332 — range-aware compile-time lookup-table generation.</summary>
[TestFixture]
public sealed class LookupTableGenerationTests {

  [Test]
  public void PureByteFunction_GivenOneDynamicAndOneConstantCall_ThenItDoesNotSpendAFullTable() {
    var module = new IrModule("test");
    var transform = AddByteTransform(module, "transform");

    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", IrType.U8, [input]));
    var entry = caller.AddBlock(new IrBasicBlock("entry"));
    var dynamicCall = entry.Append(new IrCall(IrType.U8, transform, [input]));
    var constantCall = entry.Append(new IrCall(IrType.U8, transform, [new IrConstantInt(IrType.U8, 7)]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.Xor, dynamicCall, constantCall))));

    Assert.That(LookupTableGeneration.Run(module), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(module.Globals.Any(global => global.Name.StartsWith(".lut.transform", StringComparison.Ordinal)), Is.False);
      Assert.That(caller.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(2));
      Assert.That(IrVerifier.Verify(caller), Is.Empty);
    });
  }

  [Test]
  public void PureWordFunction_GivenRepeatedCallsInAProvenSixteenValueRange_ThenItBuildsOnlyThatRange() {
    var module = new IrModule("test");
    var transform = AddWordTransform(module, "wordTransform");

    var input = new IrArgument(IrType.U16, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", IrType.U8, [input]));
    var entry = caller.AddBlock(new IrBasicBlock("entry"));
    var masked = entry.Append(new IrBinary(IrBinaryOp.And, input, new IrConstantInt(IrType.U16, 15)));
    var bounded = entry.Append(new IrBinary(IrBinaryOp.Add, masked, new IrConstantInt(IrType.U16, 10)));
    var first = entry.Append(new IrCall(IrType.U8, transform, [bounded]));
    var second = entry.Append(new IrCall(IrType.U8, transform, [bounded]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.Xor, first, second))));

    Assert.That(LookupTableGeneration.Run(module), Is.EqualTo(1));
    var table = module.Globals.Single(global => global.Name.StartsWith(".lut.wordTransform.", StringComparison.Ordinal));
    Assert.Multiple(() => {
      Assert.That(table.Count, Is.EqualTo(16));
      Assert.That(table.Bytes, Has.Length.EqualTo(16));
      Assert.That(table.Bytes![0], Is.EqualTo(WordTransform(10)));
      Assert.That(table.Bytes[15], Is.EqualTo(WordTransform(25)));
      Assert.That(caller.AllInstructions.OfType<IrCall>(), Is.Empty);
      Assert.That(caller.AllInstructions.OfType<IrLoad>().Count(), Is.EqualTo(2));
      Assert.That(caller.AllInstructions.OfType<IrBinary>().Count(binary =>
        binary.Op == IrBinaryOp.Sub && binary.Rhs is IrConstantInt { Value: 10 }), Is.EqualTo(2));
      Assert.That(IrVerifier.Verify(caller), Is.Empty);
    });
  }

  [Test]
  public void PureByteFunction_GivenAConditionalAndPhi_ThenTheEvaluatorFollowsTheExecutedPath() {
    var module = new IrModule("test");
    var x = new IrArgument(IrType.U8, 0, "x");
    var transform = module.AddFunction(new IrFunction("branching", IrType.U8, [x]));
    var entry = transform.AddBlock(new IrBasicBlock("entry"));
    var low = transform.AddBlock(new IrBasicBlock("low"));
    var high = transform.AddBlock(new IrBasicBlock("high"));
    var exit = transform.AddBlock(new IrBasicBlock("exit"));

    var isLow = entry.Append(new IrCmp(IrCmpPred.Ult, x, new IrConstantInt(IrType.U8, 128)));
    entry.Append(new IrCondBr(isLow, low, high));
    var lowValue = low.Append(new IrBinary(IrBinaryOp.Add, x, new IrConstantInt(IrType.U8, 1)));
    low.Append(new IrBr(exit));
    var highValue = high.Append(new IrBinary(IrBinaryOp.Sub, x, new IrConstantInt(IrType.U8, 1)));
    high.Append(new IrBr(exit));

    var merged = exit.Append(new IrPhi(IrType.U8));
    merged.AddIncoming(lowValue, low);
    merged.AddIncoming(highValue, high);
    IrValue value = exit.Append(new IrBinary(IrBinaryOp.Xor, merged, new IrConstantInt(IrType.U8, 0x5a)));
    value = exit.Append(new IrBinary(IrBinaryOp.Mul, value, new IrConstantInt(IrType.U8, 3)));
    value = exit.Append(new IrBinary(IrBinaryOp.Add, value, new IrConstantInt(IrType.U8, 7)));
    value = exit.Append(new IrBinary(IrBinaryOp.Xor, value, new IrConstantInt(IrType.U8, 0xa5)));
    exit.Append(new IrRet(value));

    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", IrType.U8, [input]));
    var callBlock = caller.AddBlock(new IrBasicBlock("entry"));
    var first = callBlock.Append(new IrCall(IrType.U8, transform, [input]));
    var second = callBlock.Append(new IrCall(IrType.U8, transform, [input]));
    callBlock.Append(new IrRet(callBlock.Append(new IrBinary(IrBinaryOp.Xor, first, second))));

    Assert.That(LookupTableGeneration.Run(module), Is.EqualTo(1));
    var table = module.FindGlobal(".lut.branching");
    Assert.That(table, Is.Not.Null);
    Assert.Multiple(() => {
      Assert.That(table!.Bytes![0], Is.EqualTo(BranchTransform(0)));
      Assert.That(table.Bytes[127], Is.EqualTo(BranchTransform(127)));
      Assert.That(table.Bytes[128], Is.EqualTo(BranchTransform(128)));
      Assert.That(table.Bytes[255], Is.EqualTo(BranchTransform(255)));
      Assert.That(caller.AllInstructions.OfType<IrCall>(), Is.Empty);
      Assert.That(IrVerifier.Verify(transform), Is.Empty);
      Assert.That(IrVerifier.Verify(caller), Is.Empty);
    });
  }

  [Test]
  public void PureByteFunction_GivenADivisionThatTrapsForOneInput_ThenItKeepsTheRuntimeCalls() {
    var module = new IrModule("test");
    var x = new IrArgument(IrType.U8, 0, "x");
    var transform = module.AddFunction(new IrFunction("mayTrap", IrType.U8, [x]));
    var body = transform.AddBlock(new IrBasicBlock("entry"));
    var divisor = body.Append(new IrBinary(IrBinaryOp.And, x, new IrConstantInt(IrType.U8, 1)));
    IrValue value = x;
    for (var i = 0; i < 4; ++i)
      value = body.Append(new IrBinary(IrBinaryOp.Xor, value, new IrConstantInt(IrType.U8, 0)));
    value = body.Append(new IrBinary(IrBinaryOp.UDiv, value, divisor));
    body.Append(new IrRet(value));

    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", IrType.U8, [input]));
    var entry = caller.AddBlock(new IrBasicBlock("entry"));
    var first = entry.Append(new IrCall(IrType.U8, transform, [input]));
    var second = entry.Append(new IrCall(IrType.U8, transform, [input]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.Xor, first, second))));

    Assert.That(LookupTableGeneration.Run(module), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(module.FindGlobal(".lut.mayTrap"), Is.Null);
      Assert.That(caller.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(2));
      Assert.That(IrVerifier.Verify(caller), Is.Empty);
    });
  }

  [TestCase("pure")]
  [TestCase("trap")]
  [TestCase("noinline")]
  [TestCase("recursive")]
  [TestCase("external")]
  public void ComposedFunction_GivenAReachableCallee_ThenOnlyTotalPureCallsBecomeATable(string kind) {
    var module = new IrModule("test");
    var a = new IrArgument(IrType.U8, 0, "a");
    var b = new IrArgument(IrType.U8, 1, "b");
    var helper = module.AddFunction(new IrFunction("helper", IrType.U8, [a, b]) {
      NoInline = kind == "noinline",
    });
    if (kind != "external") {
      var body = helper.AddBlock(new IrBasicBlock("entry"));
      IrValue value = kind switch {
        "trap" => body.Append(new IrBinary(IrBinaryOp.UDiv, b, a)),
        "recursive" => body.Append(new IrCall(IrType.U8, helper, [a, b])),
        _ => body.Append(new IrBinary(IrBinaryOp.Mul, a, b)),
      };
      body.Append(new IrRet(value));
    }

    var x = new IrArgument(IrType.U8, 0, "x");
    var transform = module.AddFunction(new IrFunction("composed", IrType.U8, [x]));
    var entry = transform.AddBlock(new IrBasicBlock("entry"));
    IrValue result = entry.Append(new IrCall(IrType.U8, helper, [x, new IrConstantInt(IrType.U8, 7)]));
    for (var i = 1; i <= 5; ++i)
      result = entry.Append(new IrBinary(IrBinaryOp.Add, result, new IrConstantInt(IrType.U8, i)));
    entry.Append(new IrRet(result));

    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", IrType.U8, [input]));
    var calls = caller.AddBlock(new IrBasicBlock("entry"));
    var first = calls.Append(new IrCall(IrType.U8, transform, [input]));
    var second = calls.Append(new IrCall(IrType.U8, transform, [input]));
    calls.Append(new IrRet(calls.Append(new IrBinary(IrBinaryOp.Add, first, second))));

    var isPure = kind == "pure";
    Assert.That(LookupTableGeneration.Run(module), Is.EqualTo(isPure ? 1 : 0));
    var table = module.FindGlobal(".lut.composed");
    if (isPure)
      Assert.That(table!.Bytes, Is.EqualTo(Enumerable.Range(0, 256).Select(i => unchecked((byte)(i * 7 + 15)))));
    else
      Assert.That(table, Is.Null);
    Assert.Multiple(() => {
      Assert.That(caller.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(isPure ? 0 : 2));
      Assert.That(IrVerifier.Verify(caller), Is.Empty);
    });
  }

  [TestCase(CpuTier.I8086, CostObjective.Speed, false)]
  [TestCase(CpuTier.P6, CostObjective.Speed, true)]
  [TestCase(CpuTier.P6, CostObjective.Size, false)]
  public void ByteFunction_GivenTargetCostPolicy_ThenOnlyProfitableTablesAreEmitted(
      CpuTier tier, CostObjective objective, bool expected) {
    var module = new IrModule("test");
    var transform = AddByteTransform(module, "transform");
    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", IrType.U8, [input]));
    var entry = caller.AddBlock(new IrBasicBlock("entry"));
    var first = entry.Append(new IrCall(IrType.U8, transform, [input]));
    var second = entry.Append(new IrCall(IrType.U8, transform, [input]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.Add, first, second))));

    Assert.That(LookupTableGeneration.Run(module, new TargetCost(tier, objective)), Is.EqualTo(expected ? 1 : 0));
    Assert.Multiple(() => {
      Assert.That(module.FindGlobal(".lut.transform") is not null, Is.EqualTo(expected));
      Assert.That(caller.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(expected ? 0 : 2));
      Assert.That(IrVerifier.Verify(caller), Is.Empty);
    });
  }

  [TestCase(16, true)]
  [TestCase(32, false)]
  [TestCase(64, true)]
  [TestCase(64, false)]
  public void WideIntegerFunction_GivenAByteDomain_ThenItPreservesEveryResultBit(int bits, bool signed) {
    var module = new IrModule("test");
    var type = IrType.Integer(bits, signed);
    var x = new IrArgument(IrType.U8, 0, "x");
    var transform = module.AddFunction(new IrFunction("wide", type, [x]));
    var body = transform.AddBlock(new IrBasicBlock("entry"));
    var high = 1L << (bits - 1);
    IrValue value = body.Append(new IrCast(IrCastOp.ZExt, x, type));
    value = body.Append(new IrBinary(IrBinaryOp.Mul, value, new IrConstantInt(type, 257)));
    value = body.Append(new IrBinary(IrBinaryOp.Xor, value, new IrConstantInt(type, high)));
    for (var i = 1; i <= 3; ++i)
      value = body.Append(new IrBinary(IrBinaryOp.Add, value, new IrConstantInt(type, i)));
    body.Append(new IrRet(value));

    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", type, [input]));
    var entry = caller.AddBlock(new IrBasicBlock("entry"));
    var first = entry.Append(new IrCall(type, transform, [input]));
    var second = entry.Append(new IrCall(type, transform, [input]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.Add, first, second))));

    Assert.That(LookupTableGeneration.Run(module), Is.EqualTo(1));
    var table = module.FindGlobal(".lut.wide")!;
    var expected = Enumerable.Range(0, 256).Select(i =>
      unchecked((long)new IrConstantInt(type, unchecked((i * 257L ^ high) + 6)).ZeroExtended)).ToArray();
    var serialized = IrUnitFile.Read(IrUnitFile.Write(module)).FindGlobal(table.Name)!;
    var linked = IrModuleLinker.Link(module, []).FindGlobal(table.Name)!;
    Assert.Multiple(() => {
      Assert.That(table.IntegerValues, Is.EqualTo(expected));
      Assert.That(table.Bytes, Is.Null);
      Assert.That(table.Count, Is.EqualTo(256));
      Assert.That(table.ValueType, Is.EqualTo(type));
      Assert.That(serialized.IntegerValues, Is.EqualTo(expected));
      Assert.That(linked.IntegerValues, Is.EqualTo(expected));
      Assert.That(table.GetIntegerInitializerLittleEndian(), Has.Length.EqualTo(256 * (bits / 8)));
      Assert.That(table.GetIntegerInitializerLittleEndian()[bits / 8 - 1], Is.EqualTo(128));
      Assert.That(caller.AllInstructions.OfType<IrGep>().All(gep => gep.ElementType == type), Is.True);
      Assert.That(caller.AllInstructions.OfType<IrLoad>().Count(), Is.EqualTo(2));
      Assert.That(LlvmEmitter.Emit(module), Does.Contain($"private constant [256 x i{bits}]"));
      Assert.That(CEmitter.Emit(module), Does.Contain($"static const int{bits}_t _lut_wide[256]"));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void TypedInitializer_GivenWrongCount_ThenVerificationRejectsIt() {
    var module = new IrModule("test");
    module.AddGlobal(new IrGlobalVariable("bad", IrType.U16) {
      IntegerValues = [1, 2], Count = 1, IsZeroInitialized = false,
    });
    Assert.That(IrVerifier.Verify(module), Is.Not.Empty);
  }

  [TestCase(32, false, true, true)]
  [TestCase(64, true, true, true)]
  [TestCase(64, false, false, true)]
  [TestCase(64, false, true, false)]
  public void FloatingFunction_GivenIntegerBackedInput_ThenOnlyExactEnabledTablesAreGenerated(
      int bits, bool floatParameter, bool enabled, bool exact) {
    var module = new IrModule("test");
    var type = bits == 32 ? IrType.F32 : IrType.F64;
    var parameterType = floatParameter ? type : IrType.U8;
    var x = new IrArgument(parameterType, 0, "x");
    var transform = module.AddFunction(new IrFunction("floating", type, [x]));
    var body = transform.CreateBlock("entry");
    IrValue value = floatParameter ? x : body.Append(new IrCast(IrCastOp.UIToFP, x, type));
    value = body.Append(new IrBinary(IrBinaryOp.FAdd, value, new IrConstantFloat(type, 1)));
    value = body.Append(new IrBinary(IrBinaryOp.FMul, value, new IrConstantFloat(type, 4)));
    value = body.Append(new IrBinary(IrBinaryOp.FDiv, value, new IrConstantFloat(type, exact ? 2 : 3)));
    for (var i = 0; i < 3; ++i)
      value = body.Append(new IrBinary(IrBinaryOp.FAdd, value, new IrConstantFloat(type, 1)));
    body.Append(new IrRet(value));

    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", type, [input]));
    var entry = caller.CreateBlock("entry");
    IrValue argument = floatParameter ? entry.Append(new IrCast(IrCastOp.UIToFP, input, type)) : input;
    var first = entry.Append(new IrCall(type, transform, [argument]));
    var second = entry.Append(new IrCall(type, transform, [argument]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.FAdd, first, second))));

    var expected = enabled && exact;
    Assert.That(LookupTableGeneration.Run(module, null, enabled), Is.EqualTo(expected ? 1 : 0));
    var table = module.Globals.SingleOrDefault(global => global.Name.StartsWith(".lut.floating", StringComparison.Ordinal));
    if (expected) {
      Assert.That(table!.FloatingValues, Is.EqualTo(Enumerable.Range(0, 256).Select(i => (double)(2 * i + 5))));
      Assert.That(LlvmEmitter.Emit(module), Does.Contain("private constant [256 x"));
      Assert.That(CEmitter.Emit(module), Does.Contain("static const " + (bits == 32 ? "float" : "double")));
    } else
      Assert.That(table, Is.Null);
    Assert.Multiple(() => {
      Assert.That(caller.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(expected ? 0 : 2));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [TestCase(32, false, false)]
  [TestCase(32, true, false)]
  [TestCase(64, false, false)]
  [TestCase(64, true, false)]
  [TestCase(64, true, true)]
  public void FloatingFunction_GivenRoundedIeeePolicy_ThenEveryStoredBitMatchesDeclaredWidth(
      int bits, bool rounded, bool fault) {
    var module = new IrModule("test");
    var type = bits == 32 ? IrType.F32 : IrType.F64;
    var x = new IrArgument(IrType.U8, 0, "x");
    var fn = module.AddFunction(new IrFunction("rounded", type, [x]));
    var body = fn.CreateBlock("entry");
    IrValue v = body.Append(new IrCast(IrCastOp.UIToFP, x, type));
    v = body.Append(new IrBinary(IrBinaryOp.FAdd, v, new IrConstantFloat(type, 1)));
    v = body.Append(new IrBinary(IrBinaryOp.FDiv, v, new IrConstantFloat(type, fault ? 0 : 3)));
    for (var i = 0; i < 4; ++i)
      v = body.Append(new IrBinary(IrBinaryOp.FAdd, v, new IrConstantFloat(type, 0.125)));
    body.Append(new IrRet(v));
    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", type, [input]));
    var entry = caller.CreateBlock("entry");
    var first = entry.Append(new IrCall(type, fn, [input]));
    var second = entry.Append(new IrCall(type, fn, [input]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.FAdd, first, second))));

    var expected = rounded && !fault;
    Assert.That(LookupTableGeneration.Run(module, null, true, rounded), Is.EqualTo(expected ? 1 : 0));
    if (expected) {
      var table = module.FindGlobal(".lut.rounded")!;
      var oracle = Enumerable.Range(0, 256).Select(i => {
        if (bits == 32) {
          var single = (i + 1f) / 3f;
          for (var j = 0; j < 4; ++j)
            single += 0.125f;
          return BitConverter.DoubleToInt64Bits(single);
        }
        var number = (i + 1d) / 3d;
        for (var j = 0; j < 4; ++j)
          number += 0.125d;
        return BitConverter.DoubleToInt64Bits(number);
      });
      Assert.That(table.FloatingValues!.Select(BitConverter.DoubleToInt64Bits), Is.EqualTo(oracle));
    }
    Assert.That(caller.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(expected ? 0 : 2));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false, false, false)]
  [TestCase(true, false, false)]
  [TestCase(false, true, false)]
  [TestCase(false, true, true)]
  public void ExtendedFunction_GivenAValueBeyondBinary64_ThenRawBitsSurviveTypedStorage(
      bool llvmPolicy, bool nativePolicy, bool unknownEnvironment) {
    var module = new IrModule("test");
    var x = new IrArgument(IrType.U8, 0, "x");
    var fn = module.AddFunction(new IrFunction("extended", IrType.F80, [x]));
    var body = fn.CreateBlock("entry");
    IrValue v = body.Append(new IrCast(IrCastOp.UIToFP, x, IrType.F80));
    // 1 + (x + 1) * 2^-63 uses the extra significand bits of binary80.
    v = body.Append(new IrBinary(IrBinaryOp.FAdd, v, new IrConstantFloat(IrType.F80, 1)));
    v = body.Append(new IrBinary(IrBinaryOp.FMul, v, new IrConstantFloat(IrType.F80, Math.ScaleB(1, -63))));
    v = body.Append(new IrBinary(IrBinaryOp.FAdd, v, new IrConstantFloat(IrType.F80, 1)));
    for (var i = 0; i < 3; ++i)
      v = body.Append(new IrBinary(IrBinaryOp.FMul, v, new IrConstantFloat(IrType.F80, 1)));
    body.Append(new IrRet(v));

    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", IrType.F80, [input]));
    var entry = caller.CreateBlock("entry");
    var first = entry.Append(new IrCall(IrType.F80, fn, [input]));
    var second = entry.Append(new IrCall(IrType.F80, fn, [input]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.FAdd, first, second))));

    if (unknownEnvironment) {
      var opaque = module.AddFunction(new IrFunction("opaque", IrType.Void) { HasInlineAsm = true });
      opaque.CreateBlock("entry").Append(new IrRet());
    }
    var expectedGeneration = llvmPolicy || nativePolicy && !unknownEnvironment;
    Assert.That(LookupTableGeneration.Run(module, null, true, llvmPolicy, nativePolicy),
      Is.EqualTo(expectedGeneration ? 1 : 0));
    if (!expectedGeneration)
      return;
    var table = module.FindGlobal(".lut.extended")!;
    var expected = Enumerable.Range(1, 256).Select(i => new IrFloat80(0x3fff, 0x8000000000000000UL + (ulong)i));
    var restored = IrUnitFile.Read(IrUnitFile.Write(module)).FindGlobal(table.Name)!;
    var linked = IrModuleLinker.Link(module, []).FindGlobal(table.Name)!;
    Assert.Multiple(() => {
      Assert.That(table.ExtendedValues, Is.EqualTo(expected));
      Assert.That(restored.ExtendedValues, Is.EqualTo(table.ExtendedValues));
      Assert.That(linked.ExtendedValues, Is.EqualTo(table.ExtendedValues));
      Assert.That(LlvmEmitter.Emit(module), Does.Contain("x86_fp80 0xK3FFF8000000000000001").IgnoreCase);
      Assert.That(IrVerifier.Verify(module), Is.Empty);
      Assert.That(caller.AllInstructions.OfType<IrCall>(), Is.Empty);
    });
  }

  [TestCase(IrCastOp.FPToSI, false, false)]
  [TestCase(IrCastOp.FPToSI, true, false)]
  [TestCase(IrCastOp.FPToSIRound, true, false)]
  [TestCase(IrCastOp.FPToUI, true, false)]
  [TestCase(IrCastOp.FPToUIRound, true, false)]
  [TestCase(IrCastOp.FPToSIRound, true, true)]
  public void RoundedConversion_GivenHalfIntegers_ThenTheDestinationRoundingAndBoundsAreHonored(
      IrCastOp op, bool rounded, bool fault) {
    var module = new IrModule("test");
    var unsigned = op is IrCastOp.FPToUI or IrCastOp.FPToUIRound;
    var type = unsigned ? IrType.U16 : IrType.I16;
    var x = new IrArgument(IrType.U8, 0, "x");
    var fn = module.AddFunction(new IrFunction("convert", type, [x]));
    var body = fn.CreateBlock("entry");
    IrValue v = body.Append(new IrCast(IrCastOp.UIToFP, x, IrType.F64));
    var offset = fault ? 32768.5 : unsigned ? 0.5 : -127.5;
    v = body.Append(new IrBinary(IrBinaryOp.FAdd, v, new IrConstantFloat(IrType.F64, offset)));
    for (var i = 0; i < 4; ++i)
      v = body.Append(new IrBinary(IrBinaryOp.FMul, v, new IrConstantFloat(IrType.F64, 1)));
    body.Append(new IrRet(body.Append(new IrCast(op, v, type))));
    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", type, [input]));
    var entry = caller.CreateBlock("entry");
    var first = entry.Append(new IrCall(type, fn, [input]));
    var second = entry.Append(new IrCall(type, fn, [input]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.Add, first, second))));

    var expected = rounded && !fault;
    Assert.That(LookupTableGeneration.Run(module, null, true, rounded), Is.EqualTo(expected ? 1 : 0));
    if (expected) {
      var oracle = Enumerable.Range(0, 256).Select(i => {
        var number = i + offset;
        var integer = op is IrCastOp.FPToSIRound or IrCastOp.FPToUIRound
          ? Math.Round(number, MidpointRounding.ToEven) : Math.Truncate(number);
        return (long)unchecked((ushort)(long)integer);
      });
      Assert.That(module.FindGlobal(".lut.convert")!.IntegerValues, Is.EqualTo(oracle));
    }
    Assert.That(caller.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(expected ? 0 : 2));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase("equivalent", true)]
  [TestCase("different", false)]
  [TestCase("independent", false)]
  public void FloatingInput_GivenBoundedExpressions_ThenOnlyEquivalentDomainsShareATable(string kind, bool expected) {
    var module = new IrModule("test");
    var x = new IrArgument(IrType.F64, 0, "x");
    var fn = module.AddFunction(new IrFunction("affine", IrType.F64, [x]));
    var body = fn.CreateBlock("entry");
    IrValue v = x;
    for (var i = 0; i < 6; ++i)
      v = body.Append(new IrBinary(IrBinaryOp.FAdd, v, new IrConstantFloat(IrType.F64, 1)));
    body.Append(new IrRet(v));
    var input = new IrArgument(IrType.U8, 0, "input");
    var other = new IrArgument(IrType.U8, 1, "other");
    var caller = module.AddFunction(new IrFunction("caller", IrType.F64, [input, other]));
    var entry = caller.CreateBlock("entry");
    var cast = entry.Append(new IrCast(IrCastOp.UIToFP, input, IrType.F64));
    var shifted = entry.Append(new IrBinary(IrBinaryOp.FAdd, cast, new IrConstantFloat(IrType.F64, 1)));
    var scaled = entry.Append(new IrBinary(IrBinaryOp.FMul, shifted, new IrConstantFloat(IrType.F64, 0.5)));
    var left = entry.Append(new IrBinary(IrBinaryOp.FAdd, scaled, new IrConstantFloat(IrType.F64, 1)));
    var right = entry.Append(new IrBinary(IrBinaryOp.FAdd,
      kind == "independent" ? entry.Append(new IrCast(IrCastOp.UIToFP, other, IrType.F64)) : scaled,
      kind == "independent" ? scaled : new IrConstantFloat(IrType.F64, kind == "different" ? 2 : 1)));
    var first = entry.Append(new IrCall(IrType.F64, fn, [left]));
    var second = entry.Append(new IrCall(IrType.F64, fn, [right]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.FAdd, first, second))));

    Assert.That(LookupTableGeneration.Run(module, null, true, true), Is.EqualTo(expected ? 1 : 0));
    if (expected)
      Assert.That(module.Globals.Single(g => g.Name.StartsWith(".lut.affine", StringComparison.Ordinal)).FloatingValues,
        Is.EqualTo(Enumerable.Range(0, 256).Select(i => i * 0.5 + 7.5)));
    Assert.That(caller.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(expected ? 0 : 2));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(32, true, false, false)]
  [TestCase(64, true, false, false)]
  [TestCase(32, false, false, false)]
  [TestCase(32, true, true, false)]
  [TestCase(64, true, false, true)]
  public void MbfScratch_GivenPrivatePrecisionBoundary_ThenTableMatchesMbfRounding(
      int bits, bool native, bool uninitialized, bool overflow) {
    var module = new IrModule("test");
    var storage = bits == 32 ? IrType.Mbf32 : IrType.Mbf64;
    var precision = bits == 32 ? 24 : 56;
    var x = new IrArgument(IrType.U8, 0, "x");
    var fn = module.AddFunction(new IrFunction("mbf", IrType.F80, [x]));
    var body = fn.CreateBlock("entry");
    var slot = body.Append(new IrAlloca(storage));
    IrValue v = body.Append(new IrCast(IrCastOp.UIToFP, x, IrType.F80));
    v = body.Append(new IrBinary(IrBinaryOp.FAdd, v, new IrConstantFloat(IrType.F80, 1)));
    v = body.Append(new IrBinary(IrBinaryOp.FMul, v, new IrConstantFloat(IrType.F80, Math.ScaleB(1, -precision))));
    v = body.Append(new IrBinary(IrBinaryOp.FAdd, v, new IrConstantFloat(IrType.F80, 1)));
    if (overflow)
      v = body.Append(new IrBinary(IrBinaryOp.FMul, v, new IrConstantFloat(IrType.F80, Math.ScaleB(1, 127))));
    if (!uninitialized)
      body.Append(new IrStore(body.Append(new IrCast(IrCastOp.FPToMbf, v, storage)), slot));
    var decoded = body.Append(new IrCast(IrCastOp.MbfToFP, body.Append(new IrLoad(storage, slot)), IrType.F80));
    body.Append(new IrRet(decoded));
    var input = new IrArgument(IrType.U8, 0, "input");
    var caller = module.AddFunction(new IrFunction("caller", IrType.F80, [input]));
    var entry = caller.CreateBlock("entry");
    var first = entry.Append(new IrCall(IrType.F80, fn, [input]));
    var second = entry.Append(new IrCall(IrType.F80, fn, [input]));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.FAdd, first, second))));

    var expected = native && !uninitialized && !overflow;
    Assert.That(LookupTableGeneration.Run(module, null, true, false, native), Is.EqualTo(expected ? 1 : 0));
    if (expected) {
      var oracle = Enumerable.Range(1, 256).Select(i => new IrFloat80(0x3fff,
        0x8000000000000000UL + ((ulong)Math.Round(i / 2.0, MidpointRounding.ToEven) << (64 - precision))));
      Assert.That(module.FindGlobal(".lut.mbf")!.ExtendedValues, Is.EqualTo(oracle));
    }
    Assert.That(caller.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(expected ? 0 : 2));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  private static IrFunction AddByteTransform(IrModule module, string name) {
    var x = new IrArgument(IrType.U8, 0, "x");
    var transform = module.AddFunction(new IrFunction(name, IrType.U8, [x]));
    var body = transform.AddBlock(new IrBasicBlock("entry"));
    IrValue value = body.Append(new IrBinary(IrBinaryOp.Mul, x, new IrConstantInt(IrType.U8, 3)));
    value = body.Append(new IrBinary(IrBinaryOp.Add, value, new IrConstantInt(IrType.U8, 5)));
    value = body.Append(new IrBinary(IrBinaryOp.Xor, value, new IrConstantInt(IrType.U8, 0x33)));
    value = body.Append(new IrBinary(IrBinaryOp.Mul, value, new IrConstantInt(IrType.U8, 7)));
    value = body.Append(new IrBinary(IrBinaryOp.Add, value, new IrConstantInt(IrType.U8, 9)));
    value = body.Append(new IrBinary(IrBinaryOp.Xor, value, new IrConstantInt(IrType.U8, 0x55)));
    body.Append(new IrRet(value));
    return transform;
  }

  private static IrFunction AddWordTransform(IrModule module, string name) {
    var x = new IrArgument(IrType.U16, 0, "x");
    var transform = module.AddFunction(new IrFunction(name, IrType.U8, [x]));
    var body = transform.AddBlock(new IrBasicBlock("entry"));
    IrValue value = body.Append(new IrBinary(IrBinaryOp.Mul, x, new IrConstantInt(IrType.U16, 3)));
    value = body.Append(new IrBinary(IrBinaryOp.Add, value, new IrConstantInt(IrType.U16, 5)));
    value = body.Append(new IrBinary(IrBinaryOp.Xor, value, new IrConstantInt(IrType.U16, 0x33)));
    value = body.Append(new IrBinary(IrBinaryOp.Mul, value, new IrConstantInt(IrType.U16, 7)));
    value = body.Append(new IrBinary(IrBinaryOp.Add, value, new IrConstantInt(IrType.U16, 9)));
    value = body.Append(new IrBinary(IrBinaryOp.Xor, value, new IrConstantInt(IrType.U16, 0x55)));
    value = body.Append(new IrCast(IrCastOp.Trunc, value, IrType.U8));
    body.Append(new IrRet(value));
    return transform;
  }

  private static byte WordTransform(ushort input) {
    var value = unchecked((ushort)(input * 3));
    value = unchecked((ushort)(value + 5));
    value ^= 0x33;
    value = unchecked((ushort)(value * 7));
    value = unchecked((ushort)(value + 9));
    value ^= 0x55;
    return unchecked((byte)value);
  }

  private static byte BranchTransform(byte input) {
    var value = input < 128 ? unchecked((byte)(input + 1)) : unchecked((byte)(input - 1));
    value ^= 0x5a;
    value = unchecked((byte)(value * 3));
    value = unchecked((byte)(value + 7));
    value ^= 0xa5;
    return value;
  }
}
