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
      Assert.That(((IrRet)fn.Entry!.Terminator!).Value, Is.EqualTo(IrBuilder.ConstI32(1)));
    if (observer == "rt_str_asc") {
      var mask = (IrBinary)((IrRet)fn.Entry!.Terminator!).Value!;
      Assert.That(mask.Op, Is.EqualTo(IrBinaryOp.And));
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
      Assert.That(((IrRet)fn.Entry!.Terminator!).Value, Is.EqualTo(IrBuilder.ConstI32(count + 1)));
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

  private static IrFunction Runtime(IrModule module, string name, IrType result, params IrType[] parameters)
    => module.AddFunction(new IrFunction(name, result,
      parameters.Select((type, index) => new IrArgument(type, index)).ToArray()));
}
