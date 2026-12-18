using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Value semantics the PB 3.6 showcase depends on, executed on the routed x86-16 path in both
/// optimizer modes: the signedness rule of the <c>&gt;&gt;</c> operator, PB's unscaled
/// <c>ptr + n</c> (the form the back-emitter lowers <c>+*</c> to), and the type a suffixed
/// <c>DIM v# = value</c> declares, and the type a generator local keeps across a YIELD.
/// </summary>
[TestFixture]
public sealed class BackendShiftPointerSemanticsTests {

  private static string Run(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image).Output.Replace("\r\n", "\n").TrimEnd();
  }

  /// <summary>
  /// <c>&gt;&gt;</c> keeps the sign of a SIGNED operand; an unsigned one has no sign, so the shift
  /// fills with zeros - 32768 >> 1 is 16384 for a WORD, not the 49152 an arithmetic shift of its bit
  /// pattern gives.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenRightShiftOfUnsignedValue_ThenZeroFills(bool optimize) {
    const string source = """
      DIM w AS WORD, b AS BYTE, d AS DWORD, n AS INTEGER
      w = 32768: b = 129: d = &H80000000: n = -16
      PRINT w >> 1; b >> 1; d >> 1; n >> 2
      """;
    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo(" 16384  64  1073741824 -4"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenUnscaledPointerArithmetic_ThenStepsBytes(bool optimize) {
    const string source = """
      DIM a(0 TO 3) AS INTEGER
      DIM p AS INTEGER PTR
      DIM k AS INTEGER
      a(1) = 20: a(2) = 30: k = 2
      p = VARPTR32(a(0))
      p = p + k * 2
      PRINT @p;
      p = p - 2
      PRINT @p
      """;
    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo(" 30  20"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenSuffixedDimInitializer_ThenTheSuffixDeclaresTheType(bool optimize) {
    const string source = """
      DIM v# = 1.1
      DIM n% = 3.7
      PRINT v#; n%
      """;
    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo(" 1.10000002384186  4"),
      "v# is a DOUBLE holding the SINGLE literal, exactly as DIM v#: v# = 1.1");
  }

  /// <summary>A generator local persists in its enumerator as the type its DIM declares - a LONG held as SINGLE would lose 16777217.</summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenGeneratorLocalDeclaredLong_ThenItPersistsAsLong(bool optimize) {
    const string source = """
      FUNCTION Big() AS LONG
        DIM v AS LONG
        v = 16777217
        YIELD v
        v = v + 2
        YIELD v
      END FUNCTION
      DIM x AS LONG
      FOR EACH x IN Big()
        PRINT x;
      NEXT
      """;
    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo(" 16777217  16777219"));
  }
}
