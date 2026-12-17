using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class SwarSearchTests {
  private const string _SEARCH = """
    DIM h$, n$, p%, i%
    FOR i% = 1 TO 8
      READ h$, n$, p%
      PRINT INSTR(p%, h$, n$); INSTR(p%, h$, "x")
    NEXT i%
    h$ = CHR$(128) + CHR$(0) + CHR$(1) + CHR$(255)
    n$ = CHR$(0)
    PRINT INSTR(h$, n$)
    END
    DATA "xxy","x",1, "ax","x",1, "abx","x",1, "abc","x",1
    DATA "xx","x",2, "xx","x",3, "axaxab","xab",1, "","x",1
    """;

  private const string _BOUNDED = """
    DIM h$, z AS ASCIIZ * 6
    DIM a(1 TO 5) AS BYTE, p%
    h$ = "   x "
    PRINT "["; LTRIM$(h$); "]"
    h$ = "    "
    PRINT "["; LTRIM$(h$); "]"
    h$ = " x"
    PRINT "["; LTRIM$(h$); "]"
    z = "abcde"
    PRINT LEN(z)
    z = "ab"
    PRINT LEN(z)
    z = ""
    PRINT LEN(z)
    a(1) = 1 : a(2) = 200 : a(3) = 201 : a(4) = 200 : a(5) = 255
    ARRAY SCAN a(1), = 200, TO p%
    PRINT p%
    ARRAY SCAN a(3) FOR 3, = 200, TO p%
    PRINT p%
    ARRAY SCAN a(1), = 255, TO p%
    PRINT p%
    ARRAY SCAN a(1), = 0, TO p%
    PRINT p%
    ARRAY SCAN a(1), > 200, TO p%
    PRINT p%
    END
    """;

  private static byte[] Compile(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return image;
  }

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Search_GivenLaneTailAndFalseCandidateCases_ThenFirstMatchIsUnchanged(Dialect dialect) {
    var scalar = Cpu8086.Run(Compile(_SEARCH, dialect, false)).Output;
    var optimized = Cpu8086.Run(Compile(_SEARCH, dialect, true)).Output;
    Assert.That(optimized, Is.EqualTo(scalar));
    Assert.That(optimized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "1", "1", "2", "2", "3", "3", "0", "0", "2", "2", "0", "0", "4", "2", "0", "0", "2" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void BoundedScans_GivenOddEvenAndEmptyInputs_ThenReturnExactResults(bool optimize) {
    var result = Cpu8086.Run(Compile(_BOUNDED, Dialect.Pb35, optimize)).Output;
    Assert.That(result.Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0),
      Is.EqualTo(new[] { "[x ]", "[]", "[x]", "5", "2", "0", "2", "2", "5", "0", "3" }));
  }

  [Test]
  public void Search_WhenOptimized_ThenEmitsThePackedZeroPredicate() {
    var asm = new Assembler();
    asm.Mov(Reg.DI, Reg.BX);
    asm.Sub(Reg.BX, 0x0101);
    asm.Not(Reg.DI);
    asm.And(Reg.BX, Reg.DI);
    asm.Test(Reg.BX, (Imm)0x8080);
    var predicate = asm.ToArray();
    Assert.That(Compile(_SEARCH, Dialect.Pb35, true).AsSpan().IndexOf(predicate), Is.GreaterThanOrEqualTo(0));
    Assert.That(Compile(_SEARCH, Dialect.Pb35, false).AsSpan().IndexOf(predicate), Is.EqualTo(-1));
  }
}
