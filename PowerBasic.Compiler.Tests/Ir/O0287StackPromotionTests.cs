using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>Regression tests for O0287's bounded dynamic-string stack promotion.</summary>
[TestFixture]
public sealed class O0287StackPromotionTests {

  [Test]
  public void Run_GivenChrPlusLiteralPrinted_WhenBoundedAndNonEscaping_ThenTheStringHeapDisappears() {
    var module = new IrModule("test");
    var chr = Declare(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var append = Declare(module, "rt_str_append_lit", IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.I32);
    var print = Declare(module, "rt_print_strvar", IrType.Void, IrType.Ptr);
    var suffix = module.AddStringConstant([(byte)':']);
    var code = new IrArgument(IrType.I32, 0, "code");
    var function = module.AddFunction(new IrFunction("f", IrType.Void, [code]));
    var entry = function.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var first = builder.Call(IrType.Ptr, chr, code);
    var text = builder.Call(IrType.Ptr, append, first, suffix, IrBuilder.ConstI32(1));
    builder.Call(IrType.Void, print, text);
    builder.Ret();

    var changed = StringStackPromotion.Run(module);

    Assert.That(changed, Is.EqualTo(1));
    var frame = entry.Instructions.OfType<IrAlloca>().Single();
    Assert.Multiple(() => {
      Assert.That(frame.Allocated, Is.EqualTo(IrType.I8));
      Assert.That(frame.Count, Is.EqualTo(2));
      Assert.That(Callees(function), Does.Not.Contain("rt_str_chr"));
      Assert.That(Callees(function), Does.Not.Contain("rt_str_append_lit"));
      Assert.That(Callees(function), Does.Not.Contain("rt_print_strvar"));
      Assert.That(Callees(function), Does.Contain("rt_print_str"));
      Assert.That(Callees(function).Count(name => name == "llvm.memcpy.p0.p0.i32"), Is.EqualTo(2),
        "literal -> SS frame, then SS frame -> DS raw-print staging buffer");
      Assert.That(module.FindGlobal(".o0287.printbuf")?.Count, Is.EqualTo(StringStackPromotion.MaxStackBytes));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenTheHandleHasASecondUser_WhenRun_ThenItDeclinesRatherThanChangingRepresentation() {
    var module = new IrModule("test");
    var chr = Declare(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var length = Declare(module, "rt_str_len", IrType.I32, IrType.Ptr);
    var print = Declare(module, "rt_print_strvar", IrType.Void, IrType.Ptr);
    var code = new IrArgument(IrType.I32, 0, "code");
    var function = module.AddFunction(new IrFunction("f", IrType.I32, [code]));
    var entry = function.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var text = builder.Call(IrType.Ptr, chr, code);
    var observedLength = builder.Call(IrType.I32, length, text);
    builder.Call(IrType.Void, print, text);
    builder.Ret(observedLength);

    Assert.That(StringStackPromotion.Run(module), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(Callees(function), Does.Contain("rt_str_chr"));
      Assert.That(Callees(function), Does.Contain("rt_print_strvar"));
      Assert.That(entry.Instructions.OfType<IrAlloca>(), Is.Empty);
      Assert.That(module.FindGlobal(".o0287.printbuf"), Is.Null);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenAProducerTreeLargerThanTheStackCap_WhenRun_ThenItStaysOnTheStringHeap() {
    var module = new IrModule("test");
    var constant = Declare(module, "rt_str_const", IrType.Ptr, IrType.Ptr, IrType.I32);
    var chr = Declare(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var concat = Declare(module, "rt_str_concat", IrType.Ptr, IrType.Ptr, IrType.Ptr);
    var print = Declare(module, "rt_print_strvar", IrType.Void, IrType.Ptr);
    var literal = module.AddStringConstant(Enumerable.Repeat((byte)'x', StringStackPromotion.MaxStackBytes).ToArray());
    var function = module.AddFunction(new IrFunction("f", IrType.Void));
    var entry = function.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var left = builder.Call(IrType.Ptr, constant, literal, IrBuilder.ConstI32(StringStackPromotion.MaxStackBytes));
    var right = builder.Call(IrType.Ptr, chr, IrBuilder.ConstI32('!'));
    var text = builder.Call(IrType.Ptr, concat, left, right);
    builder.Call(IrType.Void, print, text);
    builder.Ret();

    Assert.That(StringStackPromotion.Run(module), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(Callees(function), Does.Contain("rt_str_concat"));
      Assert.That(entry.Instructions.OfType<IrAlloca>(), Is.Empty);
      Assert.That(module.FindGlobal(".o0287.printbuf"), Is.Null);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenAFilePrint_WhenPromoted_ThenTheFileNumberIsPreservedOnTheRawPrint() {
    var module = new IrModule("test");
    var chr = Declare(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var print = Declare(module, "rt_fprint_strvar", IrType.Void, IrType.I32, IrType.Ptr);
    var file = new IrArgument(IrType.I32, 0, "file");
    var code = new IrArgument(IrType.I32, 1, "code");
    var function = module.AddFunction(new IrFunction("f", IrType.Void, [file, code]));
    var entry = function.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var text = builder.Call(IrType.Ptr, chr, code);
    builder.Call(IrType.Void, print, file, text);
    builder.Ret();

    Assert.That(StringStackPromotion.Run(module), Is.EqualTo(1));
    var raw = function.AllInstructions.OfType<IrCall>()
      .Single(call => call.Callee is IrFunction { Name: "rt_fprint_str" });
    Assert.Multiple(() => {
      Assert.That(raw.GetOperand(1), Is.SameAs(file));
      Assert.That(raw.GetOperand(2), Is.SameAs(module.FindGlobal(".o0287.printbuf")));
      Assert.That(((IrConstantInt)raw.GetOperand(3)).Value, Is.EqualTo(1));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(false, false)]
  [TestCase(false, true)]
  [TestCase(true, false)]
  [TestCase(true, true)]
  public void Run_GivenBoundedSignedStr_WhenPrinted_ThenItUsesTheFrameAndActualLength(bool local, bool file) {
    var module = new IrModule("test");
    var format = Declare(module, "rt_str_from_i32", IrType.Ptr, IrType.I32);
    var duplicate = Declare(module, "rt_str_dup", IrType.Ptr, IrType.Ptr);
    var free = Declare(module, "rt_str_free", IrType.Void, IrType.Ptr);
    var print = file
      ? Declare(module, "rt_fprint_strvar", IrType.Void, IrType.I32, IrType.Ptr)
      : Declare(module, "rt_print_strvar", IrType.Void, IrType.Ptr);
    var value = new IrArgument(IrType.I32, 0, "value");
    var function = module.AddFunction(new IrFunction("f", IrType.Void, [value]));
    var entry = function.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var text = builder.Call(IrType.Ptr, format, value);
    var observed = local ? builder.Call(IrType.Ptr, duplicate, text) : text;
    if (file)
      builder.Call(IrType.Void, print, IrBuilder.ConstI32(1), observed);
    else
      builder.Call(IrType.Void, print, observed);
    if (local)
      builder.Call(IrType.Void, free, text);
    builder.Ret();

    Assert.That(StringStackPromotion.Run(module), Is.EqualTo(1));
    var frame = entry.Instructions.OfType<IrAlloca>().Single();
    var calls = entry.Instructions.OfType<IrCall>().ToList();
    var formatted = calls.Single(call => call.Callee is IrFunction { Name: "rt_str_i32_frame" });
    var raw = calls.Single(call => call.Callee is IrFunction fn
      && fn.Name == (file ? "rt_fprint_frame_str" : "rt_print_frame_str"));
    Assert.Multiple(() => {
      Assert.That(frame.Count, Is.EqualTo(12));
      Assert.That(formatted.GetOperand(1), Is.SameAs(value));
      Assert.That(formatted.GetOperand(2), Is.SameAs(frame));
      Assert.That(raw.GetOperand(file ? 2 : 1), Is.SameAs(frame));
      Assert.That(raw.GetOperand(file ? 3 : 2), Is.SameAs(formatted));
      if (file)
        Assert.That(((IrConstantInt)raw.GetOperand(1)).Value, Is.EqualTo(1));
      Assert.That(Callees(function), Does.Not.Contain("rt_str_from_i32"));
      Assert.That(Callees(function), Does.Not.Contain("rt_str_dup"));
      Assert.That(Callees(function), Does.Not.Contain("rt_str_free"));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
      Assert.That(StringStackPromotion.Run(module), Is.Zero, "idempotent");
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenAnEscapingOrUnsupportedTargetStr_WhenRun_ThenTheHandleRemains(bool portable) {
    var module = new IrModule("test");
    var format = Declare(module, "rt_str_from_i16", IrType.Ptr, IrType.I16);
    var print = Declare(module, "rt_print_strvar", IrType.Void, IrType.Ptr);
    var unknown = Declare(module, "observe", IrType.Void, IrType.Ptr);
    var value = new IrArgument(IrType.I16, 0, "value");
    var function = module.AddFunction(new IrFunction("f", IrType.Void, [value]));
    var entry = function.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var text = builder.Call(IrType.Ptr, format, value);
    if (!portable)
      builder.Call(IrType.Void, unknown, text);
    builder.Call(IrType.Void, print, text);
    builder.Ret();

    Assert.That(StringStackPromotion.Run(module, allowNumeric: !portable), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(Callees(function), Does.Contain("rt_str_from_i16"));
      Assert.That(entry.Instructions.OfType<IrAlloca>(), Is.Empty);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void NativePipeline_GivenPrivateLocalStr_WhenCompiled_ThenOnlyOptimizedIrUsesAFrame(bool optimize) {
    var unit = Parser.Parse(Lexer.Tokenize("""
      DECLARE SUB FormatValue(BYVAL n&)
      INPUT v&
      CALL FormatValue(v&)
      END
      SUB FormatValue(BYVAL n&) NOINLINE
        LOCAL t$
        t$ = STR$(n&)
        PRINT t$
        PRINT t$
      END SUB
      """, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, why);

    IrMiddleEndPipeline.RunNativeModule(module!, optimize);

    var calls = Callees(module!.FindFunction("FormatValue")!);
    Assert.Multiple(() => {
      Assert.That(calls.Count(name => name == "rt_str_i32_frame"), Is.EqualTo(optimize ? 1 : 0));
      Assert.That(calls.Count(name => name == "rt_print_frame_str"), Is.EqualTo(optimize ? 2 : 0));
      Assert.That(calls.Count(name => name == "rt_str_from_i32"), Is.EqualTo(optimize ? 0 : 1));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [TestCase("diamond", true)]
  [TestCase("loop", true)]
  [TestCase("missing-release", false)]
  [TestCase("live-backedge", false)]
  [TestCase("released-read", false)]
  public void Run_GivenNumericLifetimeAcrossBlocks_WhenOwnershipIsProven_ThenPromotes(
      string shape, bool expected) {
    var module = new IrModule("test");
    var format = Declare(module, "rt_str_from_i32", IrType.Ptr, IrType.I32);
    var duplicate = Declare(module, "rt_str_dup", IrType.Ptr, IrType.Ptr);
    var free = Declare(module, "rt_str_free", IrType.Void, IrType.Ptr);
    var print = Declare(module, "rt_print_strvar", IrType.Void, IrType.Ptr);
    var value = new IrArgument(IrType.I32, 0, "value");
    var condition = new IrArgument(IrType.I1, 1, "condition");
    var function = module.AddFunction(new IrFunction("f", IrType.Void, [value, condition]));
    var entry = function.CreateBlock("entry");
    var produce = function.CreateBlock("produce");
    var left = function.CreateBlock("left");
    var right = function.CreateBlock("right");
    entry.Append(new IrBr(produce));
    var text = produce.Append(new IrCall(IrType.Ptr, format, [value]));
    produce.Append(new IrCondBr(condition, left, right));

    void PrintCopy(IrBasicBlock block) {
      var copy = block.Append(new IrCall(IrType.Ptr, duplicate, [text]));
      block.Append(new IrCall(IrType.Void, print, [copy]));
    }

    if (shape == "released-read")
      left.Append(new IrCall(IrType.Void, free, [text]));
    PrintCopy(left);
    switch (shape) {
      case "loop":
        left.Append(new IrCondBr(condition, left, right));
        break;
      case "live-backedge":
        left.Append(new IrBr(produce));
        break;
      default:
        if (shape != "released-read")
          left.Append(new IrCall(IrType.Void, free, [text]));
        left.Append(new IrRet());
        break;
    }
    if (shape != "missing-release")
      right.Append(new IrCall(IrType.Void, free, [text]));
    right.Append(new IrRet());

    Assert.That(IrVerifier.Verify(function), Is.Empty);
    Assert.That(StringStackPromotion.Run(module), Is.EqualTo(expected ? 1 : 0));
    Assert.Multiple(() => {
      Assert.That(entry.Instructions.OfType<IrAlloca>().Count(), Is.EqualTo(expected ? 1 : 0));
      Assert.That(Callees(function).Contains("rt_str_from_i32"), Is.EqualTo(!expected));
      Assert.That(Callees(function).Contains("rt_str_free"), Is.EqualTo(!expected));
      Assert.That(Callees(function).Contains("rt_print_frame_str"), Is.EqualTo(expected));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase("concat", true)]
  [TestCase("left", true)]
  [TestCase("right", true)]
  [TestCase("mid", true)]
  [TestCase("mid2", true)]
  [TestCase("oversize", false)]
  [TestCase("escape", false)]
  public void Run_GivenBoundedVariableLengthTree_WhenPrinted_ThenItUsesRawBytes(string shape, bool expected) {
    var module = new IrModule("test");
    var format = Declare(module, "rt_str_from_i32", IrType.Ptr, IrType.I32);
    var literal = Declare(module, "rt_str_const", IrType.Ptr, IrType.Ptr, IrType.I32);
    var concat = Declare(module, "rt_str_concat", IrType.Ptr, IrType.Ptr, IrType.Ptr);
    var print = Declare(module, "rt_print_strvar", IrType.Void, IrType.Ptr);
    var value = new IrArgument(IrType.I32, 0, "value");
    var count = new IrArgument(IrType.I16, 1, "count");
    var function = module.AddFunction(new IrFunction("f", IrType.Void, [value, count]));
    var entry = function.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var number = builder.Call(IrType.Ptr, format, value);
    IrValue root;
    if (shape is "concat" or "oversize" or "escape") {
      var bytes = module.AddStringConstant(Enumerable.Repeat((byte)'x', shape == "oversize" ? 64 : 1).ToArray());
      var suffix = builder.Call(IrType.Ptr, literal, bytes, IrBuilder.ConstI32(shape == "oversize" ? 64 : 1));
      root = builder.Call(IrType.Ptr, concat, number, suffix);
    } else {
      var slice = shape == "mid"
        ? Declare(module, "rt_str_mid", IrType.Ptr, IrType.Ptr, IrType.I16, IrType.I16)
        : Declare(module, "rt_str_" + shape, IrType.Ptr, IrType.Ptr, IrType.I16);
      root = shape == "mid"
        ? builder.Call(IrType.Ptr, slice, number, new IrConstantInt(IrType.I16, 2), count)
        : builder.Call(IrType.Ptr, slice, number, count);
    }
    if (shape == "escape")
      builder.Call(IrType.Void, Declare(module, "observe", IrType.Void, IrType.Ptr), root);
    builder.Call(IrType.Void, print, root);
    builder.Ret();

    Assert.That(StringStackPromotion.Run(module), Is.EqualTo(expected ? 1 : 0));
    Assert.Multiple(() => {
      Assert.That(Callees(function).Contains("rt_str_from_i32"), Is.EqualTo(!expected));
      Assert.That(Callees(function).Contains("rt_print_frame_str"), Is.EqualTo(expected));
      Assert.That(entry.Instructions.OfType<IrAlloca>().All(slot => slot.Count <= 64), Is.True);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
      Assert.That(StringStackPromotion.Run(module), Is.Zero);
    });
  }

  private static IReadOnlyList<string> Callees(IrFunction function)
    => function.AllInstructions.OfType<IrCall>()
      .Select(call => (call.Callee as IrFunction)?.Name ?? string.Empty)
      .ToList();

  private static IrFunction Declare(IrModule module, string name, IrType result, params IrType[] parameters)
    => module.AddFunction(new IrFunction(name, result,
      parameters.Select((type, index) => new IrArgument(type, index))));
}
