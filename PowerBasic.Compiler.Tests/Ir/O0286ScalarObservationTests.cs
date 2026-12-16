using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class O0286ScalarObservationTests {
  [TestCase("rt_str_len")]
  [TestCase("rt_str_asc")]
  [TestCase("rt_str_free")]
  public void Character_GivenOnlyScalarObservation_WhenOptimized_ThenNoHandleRemains(string observer) {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var resultType = observer == "rt_str_free" ? IrType.Void : IrType.I32;
    var consume = Runtime(module, observer, resultType, IrType.Ptr);
    var code = new IrArgument(IrType.I32, 0, "code");
    var fn = module.AddFunction(new IrFunction("f", resultType, [code]));
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var value = builder.Call(IrType.Ptr, chr, code);
    var observed = builder.Call(resultType, consume, value);
    if (resultType == IrType.Void)
      builder.Ret();
    else
      builder.Ret(observed);

    Assert.That(StringAllocationElimination.Run(module), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrCall>(), Is.Empty);
    if (observer == "rt_str_len")
      Assert.That(((IrRet)fn.Entry!.Terminator!).Value, Is.TypeOf<IrConstantInt>());
    if (observer == "rt_str_len")
      Assert.That(((IrConstantInt)((IrRet)fn.Entry!.Terminator!).Value!).Value, Is.EqualTo(1));
    if (observer == "rt_str_asc") {
      var mask = (IrBinary)((IrRet)fn.Entry!.Terminator!).Value!;
      Assert.That(mask.Op, Is.EqualTo(IrBinaryOp.And));
      Assert.That(mask.GetOperand(0), Is.SameAs(code));
      Assert.That(((IrConstantInt)mask.GetOperand(1)).Value, Is.EqualTo(255));
    }
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(0, true)]
  [TestCase(254, true)]
  [TestCase(255, false)]
  [TestCase(-1, false)]
  public void Concatenation_GivenBoundedFreshPieces_WhenOptimized_ThenOnlyProvenLengthsRemain(int count,
      bool eliminates) {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var space = Runtime(module, "rt_str_space", IrType.Ptr, IrType.I32);
    var upper = Runtime(module, "rt_str_ucase", IrType.Ptr, IrType.Ptr);
    var concat = Runtime(module, "rt_str_concat", IrType.Ptr, IrType.Ptr, IrType.Ptr);
    var len = Runtime(module, "rt_str_len", IrType.I32, IrType.Ptr);
    var code = new IrArgument(IrType.I32, 0);
    var fn = module.AddFunction(new IrFunction("f", IrType.I32, [code]));
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var character = builder.Call(IrType.Ptr, chr, code);
    var spaces = builder.Call(IrType.Ptr, space, IrBuilder.ConstI32(count));
    var joined = builder.Call(IrType.Ptr, concat, character, spaces);
    var mapped = builder.Call(IrType.Ptr, upper, joined);
    builder.Ret(builder.Call(IrType.I32, len, mapped));

    Assert.That(StringAllocationElimination.Run(module), Is.EqualTo(eliminates ? 1 : 0));
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(eliminates ? 0 : 5));
    if (eliminates)
      Assert.That(((IrConstantInt)((IrRet)fn.Entry!.Terminator!).Value!).Value, Is.EqualTo(count + 1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Character_GivenObservableCallOrEscape_WhenOptimized_ThenAllocationStays(bool escape) {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var len = Runtime(module, "rt_str_len", IrType.I32, IrType.Ptr);
    var observe = escape
      ? Runtime(module, "observe", IrType.Void, IrType.Ptr)
      : Runtime(module, "observe", IrType.Void);
    var code = new IrArgument(IrType.I32, 0);
    var fn = module.AddFunction(new IrFunction("f", IrType.I32, [code]));
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var value = builder.Call(IrType.Ptr, chr, code);
    if (escape)
      builder.Call(IrType.Void, observe, value);
    else
      builder.Call(IrType.Void, observe);
    builder.Ret(builder.Call(IrType.I32, len, value));

    Assert.That(StringAllocationElimination.Run(module), Is.Zero);
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(3));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void StandardPipeline_GivenDynamicCharacterObservation_WhenRun_ThenHeapCallsDisappear() {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var asc = Runtime(module, "rt_str_asc", IrType.I32, IrType.Ptr);
    var code = new IrArgument(IrType.I32, 0);
    var fn = module.AddFunction(new IrFunction("f", IrType.I32, [code]));
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    builder.Ret(builder.Call(IrType.I32, asc, builder.Call(IrType.Ptr, chr, code)));

    IrMiddleEndPipeline.Standard().RunOnModule(module);

    Assert.That(fn.AllInstructions.OfType<IrCall>(), Is.Empty);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(127, true)]
  [TestCase(255, false)]
  public void Fill_GivenRangeBoundedDynamicCount_WhenOptimized_ThenSumIsScalar(int mask, bool eliminates) {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var space = Runtime(module, "rt_str_space", IrType.Ptr, IrType.I32);
    var concat = Runtime(module, "rt_str_concat", IrType.Ptr, IrType.Ptr, IrType.Ptr);
    var len = Runtime(module, "rt_str_len", IrType.I32, IrType.Ptr);
    var code = new IrArgument(IrType.I32, 0);
    var fn = module.AddFunction(new IrFunction("f", IrType.I32, [code]));
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var count = builder.And(code, IrBuilder.ConstI32(mask));
    var character = builder.Call(IrType.Ptr, chr, code);
    var spaces = builder.Call(IrType.Ptr, space, count);
    builder.Ret(builder.Call(IrType.I32, len, builder.Call(IrType.Ptr, concat, character, spaces)));

    Assert.That(StringAllocationElimination.Run(module), Is.EqualTo(eliminates ? 1 : 0));
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(eliminates ? 0 : 4));
    if (eliminates) {
      var sum = (IrBinary)((IrRet)fn.Entry!.Terminator!).Value!;
      Assert.That(sum.Op, Is.EqualTo(IrBinaryOp.Add));
      Assert.That(sum.Lhs, Is.SameAs(count));
      Assert.That(((IrConstantInt)sum.Rhs).Value, Is.EqualTo(1));
    }
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void CanonicalAppend_GivenFreshCharacterAndLiteral_WhenOptimized_ThenLengthIsThree() {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var append = Runtime(module, "rt_str_append_lit", IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.I32);
    var len = Runtime(module, "rt_str_len", IrType.I32, IrType.Ptr);
    var literal = module.AddStringConstant(new byte[] { 65, 66 });
    var code = new IrArgument(IrType.I32, 0);
    var fn = module.AddFunction(new IrFunction("f", IrType.I32, [code]));
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var character = builder.Call(IrType.Ptr, chr, code);
    var joined = builder.Call(IrType.Ptr, append, character, literal, IrBuilder.ConstI32(2));
    builder.Ret(builder.Call(IrType.I32, len, joined));

    Assert.That(StringAllocationElimination.Run(module), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrCall>(), Is.Empty);
    Assert.That(((IrConstantInt)((IrRet)fn.Entry!.Terminator!).Value!).Value, Is.EqualTo(3));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase("local", true)]
  [TestCase("escape", false)]
  [TestCase("early-release", false)]
  public void Owner_GivenSeveralScalarReaders_WhenOptimized_ThenEveryUseMustBeProven(string shape,
      bool eliminates) {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var borrowLen = Runtime(module, "rt_str_len_borrow", IrType.I32, IrType.Ptr);
    var dup = Runtime(module, "rt_str_dup", IrType.Ptr, IrType.Ptr);
    var asc = Runtime(module, "rt_str_asc", IrType.I32, IrType.Ptr);
    var free = Runtime(module, "rt_str_free", IrType.Void, IrType.Ptr);
    var observe = Runtime(module, "observe", IrType.Void, IrType.Ptr);
    var code = new IrArgument(IrType.I32, 0);
    var fn = module.AddFunction(new IrFunction("f", IrType.I32, [code]));
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var owner = builder.Call(IrType.Ptr, chr, code);
    var length = builder.Call(IrType.I32, borrowLen, owner);
    var copy = builder.Call(IrType.Ptr, dup, owner);
    if (shape == "early-release")
      builder.Call(IrType.Void, free, owner);
    var character = builder.Call(IrType.I32, asc, copy);
    if (shape == "escape")
      builder.Call(IrType.Void, observe, owner);
    if (shape != "early-release")
      builder.Call(IrType.Void, free, owner);
    builder.Ret(builder.Add(length, character));

    Assert.That(StringAllocationElimination.Run(module), Is.EqualTo(eliminates ? 1 : 0));
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(eliminates ? 0 : shape == "escape" ? 6 : 5));
    if (eliminates) {
      var sum = (IrBinary)((IrRet)fn.Entry!.Terminator!).Value!;
      Assert.That(((IrConstantInt)sum.Lhs).Value, Is.EqualTo(1));
      Assert.That(((IrBinary)sum.Rhs).Op, Is.EqualTo(IrBinaryOp.And));
    }
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(false, true)]
  public void Lifetime_GivenUniqueEdge_WhenOptimized_ThenOnlyProvenPathsEliminate(bool observe, bool fork) {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var asc = Runtime(module, "rt_str_asc", IrType.I32, IrType.Ptr);
    var opaque = Runtime(module, "observe", IrType.Void);
    var code = new IrArgument(IrType.I32, 0);
    var flag = new IrArgument(IrType.I1, 1);
    var fn = module.AddFunction(new IrFunction("f", IrType.I32, [code, flag]));
    var entry = fn.CreateBlock("entry");
    var tail = fn.CreateBlock("tail");
    var builder = new IrBuilder(entry);
    var value = builder.Call(IrType.Ptr, chr, code);
    if (observe)
      builder.Call(IrType.Void, opaque);
    if (fork) {
      var exit = fn.CreateBlock("exit");
      entry.Append(new IrCondBr(flag, tail, exit));
      new IrBuilder(exit).Ret(IrBuilder.ConstI32(0));
    } else
      builder.Br(tail);
    var end = new IrBuilder(tail);
    end.Ret(end.Call(IrType.I32, asc, value));

    var eliminates = !observe && !fork;
    Assert.That(StringAllocationElimination.Run(module), Is.EqualTo(eliminates ? 1 : 0));
    if (eliminates) {
      Assert.That(fn.AllInstructions.OfType<IrCall>(), Is.Empty);
      Assert.That(((IrBinary)((IrRet)tail.Terminator!).Value!).Parent, Is.SameAs(entry));
    }
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase("rt_str_compare")]
  [TestCase("rt_str_compare_eq")]
  public void Compare_GivenFreshCharacters_WhenOptimized_ThenOnlyByteComparisonsRemain(string observer) {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var compare = Runtime(module, observer, IrType.I32, IrType.Ptr, IrType.Ptr);
    var a = new IrArgument(IrType.I32, 0);
    var b = new IrArgument(IrType.I32, 1);
    var fn = module.AddFunction(new IrFunction("f", IrType.I32, [a, b]));
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var left = builder.Call(IrType.Ptr, chr, a);
    var right = builder.Call(IrType.Ptr, chr, b);
    builder.Ret(builder.Call(IrType.I32, compare, left, right));

    Assert.That(StringAllocationElimination.Run(module), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrCall>(), Is.Empty);
    var masks = fn.AllInstructions.OfType<IrBinary>().ToArray();
    Assert.That(masks.Select(x => x.Op), Is.All.EqualTo(IrBinaryOp.And));
    Assert.That(masks.Select(x => ((IrConstantInt)x.Rhs).Value), Is.EqualTo(new[] { 255L, 255L }));
    Assert.That(fn.AllInstructions.OfType<IrCmp>().Select(x => x.Pred),
      Is.EqualTo(observer == "rt_str_compare" ? new[] { IrCmpPred.Eq, IrCmpPred.Ult } : [IrCmpPred.Eq]));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Lifetime_GivenDiamond_WhenOptimized_ThenBothPathsMustBeTransparent(bool observe) {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var asc = Runtime(module, "rt_str_asc", IrType.I32, IrType.Ptr);
    var opaque = Runtime(module, "observe", IrType.Void);
    var code = new IrArgument(IrType.I32, 0);
    var flag = new IrArgument(IrType.I1, 1);
    var fn = module.AddFunction(new IrFunction("f", IrType.I32, [code, flag]));
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var builder = new IrBuilder(entry);
    var value = builder.Call(IrType.Ptr, chr, code);
    builder.CondBr(flag, left, right);
    var arm = new IrBuilder(left);
    if (observe)
      arm.Call(IrType.Void, opaque);
    arm.Br(join);
    new IrBuilder(right).Br(join);
    var end = new IrBuilder(join);
    end.Ret(end.Call(IrType.I32, asc, value));

    Assert.That(StringAllocationElimination.Run(module), Is.EqualTo(observe ? 0 : 1));
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(observe ? 3 : 0));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Owner_GivenExclusiveConsumingArms_WhenOptimized_ThenBothMustBeScalar(bool observe) {
    var module = new IrModule("test");
    var chr = Runtime(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var asc = Runtime(module, "rt_str_asc", IrType.I32, IrType.Ptr);
    var len = Runtime(module, "rt_str_len", IrType.I32, IrType.Ptr);
    var opaque = Runtime(module, "observe", IrType.Void);
    var code = new IrArgument(IrType.I32, 0);
    var flag = new IrArgument(IrType.I1, 1);
    var fn = module.AddFunction(new IrFunction("f", IrType.I32, [code, flag]));
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var builder = new IrBuilder(entry);
    var value = builder.Call(IrType.Ptr, chr, code);
    builder.CondBr(flag, left, right);
    var l = new IrBuilder(left);
    l.Ret(l.Call(IrType.I32, len, value));
    var r = new IrBuilder(right);
    if (observe)
      r.Call(IrType.Void, opaque);
    r.Ret(r.Call(IrType.I32, asc, value));

    Assert.That(StringAllocationElimination.Run(module), Is.EqualTo(observe ? 0 : 1));
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(observe ? 4 : 0));
    if (!observe) {
      Assert.That(((IrConstantInt)((IrRet)left.Terminator!).Value!).Value, Is.EqualTo(1));
      Assert.That(((IrBinary)((IrRet)right.Terminator!).Value!).Parent, Is.SameAs(entry));
    }
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  private static IrFunction Runtime(IrModule module, string name, IrType result, params IrType[] parameters)
    => module.AddFunction(new IrFunction(name, result,
      parameters.Select((type, index) => new IrArgument(type, index)).ToArray()));
}
