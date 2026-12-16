using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class IrBasicWriterMbfTests {

  private static void AssertConstantRoundTrips(IrConstantFloat constant, byte[] expected, bool optimize)
    => AssertConstantRoundTrips(constant, expected, optimize, Dialect.Pb35);

  private static void AssertConstantRoundTrips(
      IrConstantFloat constant, byte[] expected, bool optimize, Dialect compat) {
    var function = new IrFunction("ExactValue", constant.Type);
    var entry = function.CreateBlock("entry");
    entry.Append(new IrRet(constant));
    AssertFunctionRoundTrips("ExactValue", IrBasicWriter.Write(function), expected, optimize, compat);
  }

  /// <summary>Compiles a rendered EXT function and checks the ten bytes of what it returns.</summary>
  private static void AssertFunctionRoundTrips(
      string name, string rendered, byte[] expected, bool optimize, Dialect compat = Dialect.Pb35) {
    var source = $"""
      $COMPAT {compat.CanonicalName()}
      DIM y AS EXT
      y = {name}():p%=VARPTR(y)
      OPEN "EXACT.TXT" FOR OUTPUT AS #1
      FOR i%=0 TO 9:PRINT #1,PEEK(p%+i%);:NEXT i%:PRINT #1,
      CLOSE #1
      END
      {rendered}
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35),
      Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(image, exactFloatingPoint: true).FileContent("EXACT.TXT"),
      Is.EqualTo(string.Concat(expected.Select(value => $" {value} ")) + "\r\n"
        + (compat.HasMbfStorage() ? "\u001a" : "")), rendered);
  }

  [TestCase(0x4000, 0x9999999999999A00UL, false)]
  [TestCase(0x4000, 0x9999999999999A00UL, true)]
  [TestCase(0x3FFF, 0x8000000000000100UL, false)]
  [TestCase(0x3FFF, 0x8000000000000100UL, true)]
  [TestCase(0xBFFF, 0x8000000000000100UL, false)]
  [TestCase(0xBFFF, 0x8000000000000100UL, true)]
  [TestCase(0x0000, 0x0000000000000001UL, false)]
  [TestCase(0x0000, 0x0000000000000001UL, true)]
  [TestCase(0x0001, 0x8000000000000000UL, false)]
  [TestCase(0x0001, 0x8000000000000000UL, true)]
  [TestCase(0x7FFE, 0xFFFFFFFFFFFFFFFFUL, false)]
  [TestCase(0x7FFE, 0xFFFFFFFFFFFFFFFFUL, true)]
  [TestCase(0x3BFF, 0x8000000000000001UL, false)]
  [TestCase(0x3BFF, 0x8000000000000001UL, true)]
  [TestCase(0x43FF, 0x8000000000000001UL, false)]
  [TestCase(0x43FF, 0x8000000000000001UL, true)]
  [TestCase(0x8000, 0x0000000000000000UL, false)]
  [TestCase(0x8000, 0x0000000000000000UL, true)]
  public void Write_GivenAFiniteExtendedConstant_ThenPreservesEveryBit(
      int exponent, ulong significand, bool optimize) {
    var constant = IrConstantFloat.FromFloat80Bits((ushort)exponent, significand);
    var expected = BitConverter.GetBytes(significand).Concat(BitConverter.GetBytes((ushort)exponent)).ToArray();
    AssertConstantRoundTrips(constant, expected, optimize);
  }

  /// <summary>
  /// The MBF single guard stores an EXT, then clears its low dword and masks byte 4 of the significand
  /// - accesses to the variable's BYTES at other widths. Rendering those as the variable itself zeroed
  /// the whole EXT (and named byte 4 as an element of an array that did not exist); they are written
  /// through VARSEG/VARPTR, a byte at a time with PEEK and POKE, which leaves exactly the guard's bits.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Write_GivenBytesOfAnExtendedSlotRewritten_ThenOnlyThoseBytesChange(bool optimize) {
    const ulong significand = 0xAAAAAAAAAAAAAAABUL;
    var function = new IrFunction("Guarded", IrType.F80);
    var entry = function.CreateBlock("entry");
    var slot = entry.Append(new IrAlloca(IrType.F80) { Name = "guard" });
    entry.Append(new IrStore(IrConstantFloat.FromFloat80Bits(0x3FFD, significand), slot));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, 0), slot));
    var byte4 = entry.Append(new IrGep(slot, new IrConstantInt(IrType.I16, 4), IrType.I8));
    var read = entry.Append(new IrLoad(IrType.I8, byte4));
    var masked = entry.Append(new IrBinary(IrBinaryOp.And, read, new IrConstantInt(IrType.I8, 0xE0)));
    entry.Append(new IrStore(masked, byte4));
    entry.Append(new IrRet(entry.Append(new IrLoad(IrType.F80, slot))));

    var rendered = IrBasicWriter.Write(function);
    Assert.That(rendered, Does.Contain("POKE VARPTR(").And.Contain("PEEK(VARPTR(").And.Not.Contain("(0 TO 0)"));
    var expected = BitConverter.GetBytes(significand & ~((1UL << 37) - 1))
      .Concat(BitConverter.GetBytes((ushort)0x3FFD)).ToArray();
    AssertFunctionRoundTrips("Guarded", rendered, expected, optimize);
  }

  /// <summary>
  /// A LONG written into an EXT variable's bytes and read back whole, and its high word read back
  /// signed: the byte split and reassembly have to be exact for negative values too.
  /// </summary>
  [TestCase(-123456789, false)]
  [TestCase(-123456789, true)]
  [TestCase(int.MaxValue, false)]
  [TestCase(int.MinValue, true)]
  [TestCase(-1, false)]
  public void Write_GivenALongThroughTheBytesOfAVariable_ThenItComesBackExactly(int value, bool optimize) {
    static IrFunction Through(string name, IrType result, long offset) {
      var x = new IrArgument(IrType.I32, 0, "x");
      var function = new IrFunction(name, result, [x]);
      var entry = function.CreateBlock("entry");
      var slot = entry.Append(new IrAlloca(IrType.F80) { Name = "bytes" });
      entry.Append(new IrStore(x, slot));
      IrValue at = offset == 0 ? slot : entry.Append(new IrGep(slot, new IrConstantInt(IrType.I16, offset), IrType.I8));
      entry.Append(new IrRet(entry.Append(new IrLoad(result, at))));
      return function;
    }
    var rendered = IrBasicWriter.Write(Through("WholeLong", IrType.I32, 0))
      + "\n" + IrBasicWriter.Write(Through("HighWord", IrType.I16, 2));
    var source = $"""
      OPEN "OUT.TXT" FOR OUTPUT AS #1
      PRINT #1, WholeLong({value}&); HighWord({value}&)
      CLOSE #1
      END
      {rendered}
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35),
      Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors) + "\n" + rendered);
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var expected = $"{(value < 0 ? "" : " ")}{value} {((short)(value >> 16) < 0 ? "" : " ")}{(short)(value >> 16)} \r\n";
    Assert.That(Cpu8086.Run(image).FileContent("OUT.TXT"), Is.EqualTo(expected), rendered);
  }

  /// <summary>A function that sets DEF SEG itself is refused: restoring the default would clobber it.</summary>
  [Test]
  public void Write_GivenBytesOfASlotInAFunctionThatSetsDefSeg_ThenDeclines() {
    var function = new IrFunction("Segmented", IrType.Void);
    var entry = function.CreateBlock("entry");
    var cell = new IrGlobalVariable("rt_defseg", IrType.I16);
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, 0x40), cell));
    var slot = entry.Append(new IrAlloca(IrType.F80));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, 0), slot));
    entry.Append(new IrRet(null));
    Assert.That(() => IrBasicWriter.Write(function),
      Throws.TypeOf<IrBasicWriterException>().With.Message.Contains("DEF SEG"));
  }

  [TestCase(32, false)]
  [TestCase(32, true)]
  [TestCase(64, false)]
  [TestCase(64, true)]
  public void Write_GivenIeeeNegativeZero_ThenPreservesItsSignWhenWidened(int bits, bool optimize) {
    var constant = new IrConstantFloat(bits == 32 ? IrType.F32 : IrType.F64, -0.0);
    AssertConstantRoundTrips(constant, [0, 0, 0, 0, 0, 0, 0, 0, 0, 128], optimize);
  }

  [TestCase(Dialect.Gw, false)]
  [TestCase(Dialect.Gw, true)]
  [TestCase(Dialect.Basica, false)]
  [TestCase(Dialect.Basica, true)]
  [TestCase(Dialect.Qb10, false)]
  [TestCase(Dialect.Qb10, true)]
  [TestCase(Dialect.Qb20, false)]
  [TestCase(Dialect.Qb20, true)]
  [TestCase(Dialect.Qb30, false)]
  [TestCase(Dialect.Qb30, true)]
  public void Write_GivenNegativeZeroWithMbfCompatibility_ThenDoesNotDecodeItAsAnMbfNumber(
      Dialect compat, bool optimize) {
    var constant = IrConstantFloat.FromFloat80Bits(0x8000, 0);
    AssertConstantRoundTrips(constant, [0, 0, 0, 0, 0, 0, 0, 0, 0, 128], optimize, compat);
  }

  [TestCase(0x7FFF, 0x8000000000000000UL)]
  [TestCase(0x7FFF, 0xC000000000000001UL)]
  [TestCase(0x0001, 0x0000000000000001UL)]
  public void Write_GivenANonFiniteOrNonCanonicalExtendedConstant_ThenDeclinesExplicitly(
      int exponent, ulong significand) {
    var function = new IrFunction("ExactValue", IrType.F80);
    function.CreateBlock("entry").Append(new IrRet(IrConstantFloat.FromFloat80Bits((ushort)exponent, significand)));
    Assert.Throws<IrBasicWriterException>(() => IrBasicWriter.Write(function));
  }

  [TestCase("0##", "0##")]
  [TestCase("1##+2##^(-24)", "1##+2##^(-23)")]
  [TestCase("-1##-2##^(-24)", "-1##-2##^(-23)")]
  [TestCase("1##+3##*2##^(-24)", "1##+2##^(-22)")]
  [TestCase("1##+2##^(-24)-2##^(-55)", "1##")]
  [TestCase("1##+2##^(-24)+2##^(-55)", "1##+2##^(-23)")]
  [TestCase("2##-2##^(-24)", "2##")]
  [TestCase("2##^(-128)+2##^(-152)", "2##^(-128)+2##^(-151)")]
  [TestCase("2##^126+2##^102", "2##^126+2##^103")]
  public void Write_GivenMbfSingleConversion_ThenRenderedArithmeticKeepsItsPrecisionRule(
      string input, string expected) {
    var parameter = new IrArgument(IrType.F80, 0);
    var runtime = new IrFunction("rt_mbf32_narrow", IrType.F80, [new IrArgument(IrType.F80, 0)]);
    var function = new IrFunction("Narrow", IrType.F80, [parameter]);
    var entry = function.CreateBlock("entry");
    var rounded = entry.Append(new IrCall(IrType.F80, runtime, [parameter]));
    entry.Append(new IrRet(rounded));
    var rendered = IrBasicWriter.Write(function);
    var source = $"""
      DIM x AS EXT
      DIM y AS EXT
      x = {input}
      y = Narrow(x)
      IF y = ({expected}) THEN PRINT "exact" ELSE PRINT "wrong"
      END
      {rendered}
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35),
      Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(image, exactFloatingPoint: true).Output.Trim(), Is.EqualTo("exact"), rendered);
  }
}
