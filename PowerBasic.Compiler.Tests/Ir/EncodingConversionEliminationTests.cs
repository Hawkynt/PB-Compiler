using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0301 lossless representation-round-trip elimination.</summary>
[TestFixture]
public sealed class EncodingConversionEliminationTests {

  [TestCase("rt_str_from_i8", 8, true, IrCastOp.SIToFP)]
  [TestCase("rt_str_from_u8", 8, false, IrCastOp.UIToFP)]
  [TestCase("rt_str_from_i16", 16, true, IrCastOp.SIToFP)]
  [TestCase("rt_str_from_u16", 16, false, IrCastOp.UIToFP)]
  [TestCase("rt_str_from_i32", 32, true, IrCastOp.SIToFP)]
  [TestCase("rt_str_from_u32", 32, false, IrCastOp.UIToFP)]
  [TestCase("rt_str_from_i64", 64, true, IrCastOp.SIToFP)]
  [TestCase("rt_str_from_u64", 64, false, IrCastOp.UIToFP)]
  public void IntegerRoundTrip_GivenPrivateFormattedText_WhenFolded_ThenItBecomesTheMatchingNumericConversion(
      string formatterName, int bits, bool signed, IrCastOp expectedConversion) {
    var module = new IrModule("test");
    var integerType = IrType.Integer(bits, signed);
    var value = new IrArgument(integerType, 0, "value");
    var function = module.AddFunction(new IrFunction("f", IrType.F64, [value]));
    var formatter = module.AddFunction(new IrFunction(formatterName, IrType.Ptr,
      [new IrArgument(integerType, 0)]));
    var val = module.AddFunction(new IrFunction("rt_str_val", IrType.F64,
      [new IrArgument(IrType.Ptr, 0)]));
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var text = builder.Call(IrType.Ptr, formatter, value);
    var parsed = builder.Call(IrType.F64, val, text);
    builder.Ret(parsed);

    var changed = StringConstantFold.Run(module);

    Assert.That(changed, Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
    Assert.That(function.AllInstructions.OfType<IrCall>(), Is.Empty);
    var conversion = function.AllInstructions.OfType<IrCast>().Single();
    Assert.That(conversion.Op, Is.EqualTo(expectedConversion));
    Assert.That(conversion.Value, Is.SameAs(value));
    Assert.That(conversion.Type, Is.EqualTo(IrType.F64));
  }

  [Test]
  public void IntegerRoundTrip_GivenFormattedTextWithAnotherReader_WhenFolded_ThenOwnershipPreventsElimination() {
    var module = new IrModule("test");
    var value = new IrArgument(IrType.I32, 0, "value");
    var function = module.AddFunction(new IrFunction("f", IrType.F64, [value]));
    var formatter = module.AddFunction(new IrFunction("rt_str_from_i32", IrType.Ptr,
      [new IrArgument(IrType.I32, 0)]));
    var val = module.AddFunction(new IrFunction("rt_str_val", IrType.F64,
      [new IrArgument(IrType.Ptr, 0)]));
    var observe = module.AddFunction(new IrFunction("observe", IrType.Void,
      [new IrArgument(IrType.Ptr, 0)]));
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var text = builder.Call(IrType.Ptr, formatter, value);
    var parsed = builder.Call(IrType.F64, val, text);
    builder.Call(IrType.Void, observe, text);
    builder.Ret(parsed);

    var changed = StringConstantFold.Run(module);

    Assert.That(changed, Is.Zero);
    Assert.That(function.AllInstructions.OfType<IrCall>().Select(c => ((IrFunction)c.Callee).Name),
      Does.Contain("rt_str_from_i32").And.Contain("rt_str_val"));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void IntegerRoundTrip_GivenFormatterSignednessThatDoesNotMatchItsOperand_WhenFolded_ThenBitsAreNotReinterpreted() {
    var module = new IrModule("test");
    var value = new IrArgument(IrType.I32, 0, "value");
    var function = module.AddFunction(new IrFunction("f", IrType.F64, [value]));
    var formatter = module.AddFunction(new IrFunction("rt_str_from_u32", IrType.Ptr,
      [new IrArgument(IrType.I32, 0)]));
    var val = module.AddFunction(new IrFunction("rt_str_val", IrType.F64,
      [new IrArgument(IrType.Ptr, 0)]));
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var text = builder.Call(IrType.Ptr, formatter, value);
    builder.Ret(builder.Call(IrType.F64, val, text));

    var changed = StringConstantFold.Run(module);

    Assert.That(changed, Is.Zero);
    Assert.That(function.AllInstructions.OfType<IrCast>(), Is.Empty);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void FloatingRoundTrip_GivenValOfFormattedSingle_WhenFolded_ThenPrecisionSensitiveFormattingIsPreserved() {
    var module = new IrModule("test");
    var value = new IrArgument(IrType.F80, 0, "value");
    var function = module.AddFunction(new IrFunction("f", IrType.F64, [value]));
    var formatter = module.AddFunction(new IrFunction("rt_str_from_single", IrType.Ptr,
      [new IrArgument(IrType.F80, 0)]));
    var val = module.AddFunction(new IrFunction("rt_str_val", IrType.F64,
      [new IrArgument(IrType.Ptr, 0)]));
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var text = builder.Call(IrType.Ptr, formatter, value);
    builder.Ret(builder.Call(IrType.F64, val, text));

    var changed = StringConstantFold.Run(module);

    Assert.That(changed, Is.Zero);
    Assert.That(function.AllInstructions.OfType<IrCall>().Select(c => ((IrFunction)c.Callee).Name),
      Does.Contain("rt_str_from_single").And.Contain("rt_str_val"));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void ReverseRoundTrip_GivenStrOfVal_WhenFolded_ThenNormalizedFormattingIsNotReplacedByTheSourceString() {
    var module = new IrModule("test");
    var source = new IrArgument(IrType.Ptr, 0, "source");
    var function = module.AddFunction(new IrFunction("f", IrType.Ptr, [source]));
    var val = module.AddFunction(new IrFunction("rt_str_val", IrType.F64,
      [new IrArgument(IrType.Ptr, 0)]));
    var formatter = module.AddFunction(new IrFunction("rt_str_from_double", IrType.Ptr,
      [new IrArgument(IrType.F80, 0)]));
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var numeric = builder.Call(IrType.F64, val, source);
    var widened = builder.Cast(IrCastOp.FPExt, numeric, IrType.F80);
    builder.Ret(builder.Call(IrType.Ptr, formatter, widened));

    var changed = StringConstantFold.Run(module);

    Assert.That(changed, Is.Zero);
    Assert.That(function.AllInstructions.OfType<IrCall>().Select(c => ((IrFunction)c.Callee).Name),
      Does.Contain("rt_str_val").And.Contain("rt_str_from_double"));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void CharacterRoundTrip_GivenPrivateChr_WhenAscConsumesIt_ThenOnlyTheLowByteRemains() {
    var module = new IrModule("test");
    var code = new IrArgument(IrType.I32, 0, "code");
    var function = module.AddFunction(new IrFunction("f", IrType.I32, [code]));
    var chr = Declare(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var asc = Declare(module, "rt_str_asc", IrType.I32, IrType.Ptr);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    builder.Ret(builder.Call(IrType.I32, asc, builder.Call(IrType.Ptr, chr, code)));

    Assert.That(StringConstantFold.Run(module), Is.EqualTo(1));
    Assert.That(function.AllInstructions.OfType<IrCall>(), Is.Empty);
    var mask = function.AllInstructions.OfType<IrBinary>().Single();
    Assert.That(mask.Op, Is.EqualTo(IrBinaryOp.And));
    Assert.That(mask.GetOperand(0), Is.SameAs(code));
    Assert.That(((IrConstantInt)mask.GetOperand(1)).Value, Is.EqualTo(255));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(0, false)]
  [TestCase(65, false)]
  [TestCase(255, false)]
  [TestCase(0, true)]
  [TestCase(65, true)]
  [TestCase(255, true)]
  public void CharacterRoundTrip_GivenNonEmptyLiteral_WhenChrConsumesAsc_ThenFirstByteIsPreserved(int first,
      bool throughWord) {
    var module = new IrModule("test");
    var function = module.AddFunction(new IrFunction("f", IrType.Ptr, []));
    var literal = Declare(module, "rt_str_const", IrType.Ptr, IrType.Ptr, IrType.I32);
    var chr = Declare(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var asc = Declare(module, "rt_str_asc", IrType.I32, IrType.Ptr);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var source = builder.Call(IrType.Ptr, literal, module.AddStringConstant([(byte)first, 66]),
      new IrConstantInt(IrType.I32, 2));
    IrValue code = builder.Call(IrType.I32, asc, source);
    if (throughWord)
      code = builder.SExt(builder.Trunc(code, IrType.I16), IrType.I32);
    builder.Ret(builder.Call(IrType.Ptr, chr, code));

    Assert.That(StringConstantFold.Run(module), Is.EqualTo(1));
    Assert.That(function.AllInstructions.OfType<IrCast>(), Is.Empty);
    var result = function.AllInstructions.OfType<IrCall>().Single();
    Assert.That(result.Callee, Is.SameAs(literal));
    Assert.That(((IrGlobalVariable)result.GetOperand(1)).Bytes, Is.EqualTo(new byte[] { (byte)first }));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void CharacterRoundTrip_GivenEmptyOrSharedLiteral_WhenFolded_ThenCallsRemain(bool shared) {
    var module = new IrModule("test");
    var function = module.AddFunction(new IrFunction("f", IrType.Ptr, []));
    var literal = Declare(module, "rt_str_const", IrType.Ptr, IrType.Ptr, IrType.I32);
    var chr = Declare(module, "rt_str_chr", IrType.Ptr, IrType.I32);
    var asc = Declare(module, "rt_str_asc", IrType.I32, IrType.Ptr);
    var observe = Declare(module, "observe", IrType.Void, IrType.Ptr);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    byte[] bytes = shared ? [65] : [];
    var source = builder.Call(IrType.Ptr, literal, module.AddStringConstant(bytes),
      new IrConstantInt(IrType.I32, bytes.Length));
    if (shared)
      builder.Call(IrType.Void, observe, source);
    builder.Ret(builder.Call(IrType.Ptr, chr, builder.Call(IrType.I32, asc, source)));

    Assert.That(StringConstantFold.Run(module), Is.Zero);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void AsciizLength_GivenInterveningMutation_WhenFolded_ThenScanStaysAtOriginalLoad() {
    var module = new IrModule("test");
    var address = new IrArgument(IrType.Ptr, 0, "address");
    var function = module.AddFunction(new IrFunction("f", IrType.I32, [address]));
    var load = Declare(module, "rt_asciiz_load", IrType.Ptr, IrType.Ptr, IrType.I32);
    var len = Declare(module, "rt_str_len", IrType.I32, IrType.Ptr);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var text = builder.Call(IrType.Ptr, load, address, new IrConstantInt(IrType.I32, 8));
    var mutation = builder.Store(new IrConstantInt(IrType.I8, 0), address);
    builder.Ret(builder.Call(IrType.I32, len, text));

    Assert.That(StringConstantFold.Run(module), Is.EqualTo(1));
    var scan = function.AllInstructions.OfType<IrCall>().Single();
    Assert.That(((IrFunction)scan.Callee).Name, Is.EqualTo("rt_asciiz_len"));
    Assert.That(function.AllInstructions.First(), Is.SameAs(scan));
    Assert.That(function.AllInstructions.Skip(1).First(), Is.SameAs(mutation));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(true, 8, 8, false, false, true)]
  [TestCase(true, 1, 1, false, false, true)]
  [TestCase(false, 8, 8, false, false, false)]
  [TestCase(true, 8, 4, false, false, false)]
  [TestCase(true, 0, 0, false, false, false)]
  [TestCase(true, 8, 8, true, false, false)]
  [TestCase(true, 8, 8, false, true, false)]
  public void AsciizRoundTrip_GivenStorageAndOwnership_WhenFolded_ThenOnlyProvenSelfCopyIsRemoved(
      bool sameAddress, int loadCapacity, int storeCapacity, bool intervening, bool shared, bool expected) {
    var module = new IrModule("test");
    var address = new IrArgument(IrType.Ptr, 0, "address");
    var other = new IrArgument(IrType.Ptr, 1, "other");
    var function = module.AddFunction(new IrFunction("f", IrType.Void, [address, other]));
    var load = Declare(module, "rt_asciiz_load", IrType.Ptr, IrType.Ptr, IrType.I32);
    var store = Declare(module, "rt_asciiz_store", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr);
    var observe = Declare(module, "observe", IrType.Void, IrType.Ptr);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var text = builder.Call(IrType.Ptr, load, address, new IrConstantInt(IrType.I32, loadCapacity));
    if (intervening)
      builder.Call(IrType.Void, observe, address);
    builder.Call(IrType.Void, store, sameAddress ? address : other,
      new IrConstantInt(IrType.I32, storeCapacity), text);
    if (shared)
      builder.Call(IrType.Void, observe, text);
    builder.Ret();

    Assert.That(StringConstantFold.Run(module), Is.EqualTo(expected ? 1 : 0));
    var names = function.AllInstructions.OfType<IrCall>().Select(c => ((IrFunction)c.Callee).Name);
    if (expected) {
      Assert.That(names, Is.EqualTo(new[] { "rt_asciiz_len" }));
      Assert.That(function.AllInstructions.OfType<IrStore>().Count(), Is.EqualTo(1));
      Assert.That(function.AllInstructions.OfType<IrSelect>().Count(), Is.EqualTo(1));
    } else
      Assert.That(names, Does.Contain("rt_asciiz_load").And.Contain("rt_asciiz_store"));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  private static IrFunction Declare(IrModule module, string name, IrType result, params IrType[] args)
    => module.AddFunction(new IrFunction(name, result, args.Select((type, i) => new IrArgument(type, i)).ToArray()));

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Execute_GivenConversionPairs_WhenOptimized_ThenOutputMatchesFaithful(Dialect dialect) {
    const string source = """
      10 FOR I% = 1 TO 4
      20 READ N%
      30 PRINT ASC(CHR$(N%)); VAL(STR$(N%))
      40 NEXT I%
      50 PRINT CHR$(ASC("ABC"))
      60 END
      70 DATA 0, 65, 128, 255
      """;
    Assert.That(Execute(source, dialect, true), Is.EqualTo(Execute(source, dialect, false)));
  }

  [Test]
  public void Execute_GivenAsciizSelfAssignment_WhenOptimized_ThenOutputMatchesFaithful() {
    const string source = """
      DIM z AS ASCIIZ * 6
      z = "HelloWorld"
      z = z
      PRINT z; LEN(z)
      z = "Hi"
      z = z
      PRINT z; LEN(z)
      z = ""
      z = z
      PRINT LEN(z)
      END
      """;
    Assert.That(Execute(source, Dialect.Pb36, true), Is.EqualTo(Execute(source, Dialect.Pb36, false)));
  }

  private static string Execute(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }
}
