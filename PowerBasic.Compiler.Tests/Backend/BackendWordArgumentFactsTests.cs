using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A word argument (the count of STRING$, SPACE$, LEFT$, RIGHT$, MID$, a CHR$ code) computed from a
/// LONG or QUAD through an operation only the middle end's value facts bound.
///
/// <para>
/// The lowering hands such an argument over as <c>sext(trunc x)</c>, and the selector takes the word
/// off the extension. Under pb36's exact integer arithmetic <c>65 + i MOD 26</c> is an i32 sum, and
/// <c>knownbits</c> - correctly - removes the <c>sext(trunc)</c> once the facts prove the sum fits
/// sixteen bits. The selector's own word proof did not read <c>srem</c>, so the bare i32 declined and,
/// routing being mandatory, the program did not compile at all under pb36 with the optimizer on. The
/// selector now consults the same facts. Every operand is READ, so no constant folding answers.
/// </para>
/// </summary>
[TestFixture]
public sealed class BackendWordArgumentFactsTests {

  /// <summary>Every word-argument shape, with expected output for <c>i = 12345</c>.</summary>
  private const string Shapes = """
    DIM t AS STRING, u AS STRING, i AS LONG, q AS QUAD
    READ i: q = i
    u = "abcdefghijklmnopqrstuvwxyz"
    t = STRING$(3, 65 + i MOD 26): PRINT t
    t = STRING$(i MOD 7 + 1, 66): PRINT LEN(t)
    t = SPACE$(i MOD 7 + 1): PRINT LEN(t)
    PRINT LEFT$(u, (i AND 7) + 1)
    PRINT RIGHT$(u, i \ 1000 + 2)
    PRINT MID$(u, i MOD 26 + 1, (i AND 3) + 1)
    PRINT MID$(u, i MOD 26 + 1)
    PRINT CHR$(65 + q MOD 26)
    PRINT STRING$(q MOD 5 + 1, "z")
    PRINT CHR$((q AND 31) + 64)
    DATA 12345
    """;

  private const string ShapesExpected = "VVV| 5| 5|ab|mnopqrstuvwxyz|vw|vwxyz|V|z|Y";

  /// <summary>A negative remainder: the sum is still a word, now below the character range of the positive case.</summary>
  private const string Negative = """
    DIM t AS STRING, i AS LONG
    READ i
    t = STRING$(3, 65 + i MOD 26): PRINT t
    PRINT CHR$(90 + i MOD 26)
    PRINT LEN(SPACE$(30 + i MOD 26))
    DATA -12345
    """;

  private const string NegativeExpected = ",,,|E| 9";

  /// <summary>The program of the report, with its LONG READ rather than taken from the command line.</summary>
  private const string Report = """
    DIM t AS STRING
    DIM i AS LONG
    READ i
    t = STRING$(100, 65 + i MOD 26)
    PRINT LEN(t); ASC(t); ASC(RIGHT$(t, 1))
    DATA 7
    """;

  private const string ReportExpected = "100  72  72";

  private static byte[] Compile(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return image;
  }

  private static string Flat(string output) => DosBoxRunner.Normalize(output).Trim().Replace("\n", "|");

  private static IEnumerable<TestCaseData> Cases() {
    foreach (var (name, source, expected) in new[] {
        ("Shapes", Shapes, ShapesExpected), ("Negative", Negative, NegativeExpected), ("Report", Report, ReportExpected) })
      foreach (var dialect in new[] { Dialect.Pb36, Dialect.Pb35 })
        foreach (var optimize in new[] { true, false })
          yield return new TestCaseData(source, dialect, optimize, expected)
            .SetName($"Run_GivenAWordArgumentBoundOnlyByValueFacts_ThenItCompilesAndRuns({name},{dialect},{(optimize ? "optimized" : "unoptimized")})");
  }

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenAWordArgumentBoundOnlyByValueFacts_ThenItCompilesAndRuns(
      string source, Dialect dialect, bool optimize, string expected) {
    var image = Compile(source, dialect, optimize);

    Assert.That(Flat(Cpu8086.Run(image, maxSteps: 100_000_000).Output), Is.EqualTo(expected));
  }

  [Test]
  public void DosBox_GivenTheWordArgumentShapesUnderPb36Optimized_ThenEachPrintsItsValue() {
    var image = Compile(Shapes, Dialect.Pb36, optimize: true);

    Assert.That(Flat(DosBoxRunner.Run(image)), Is.EqualTo(ShapesExpected));
  }

  /// <summary><c>rt_str_string(100, 65 + (x MOD k))</c> over a LONG argument x: the shape knownbits leaves behind.</summary>
  private static IrFunction StringOfRemainderPlus65(long divisor) {
    var x = new IrArgument(IrType.I32, 0);
    var fn = new IrFunction("F", IrType.Void, [x]);
    var entry = fn.CreateBlock("entry");
    var rem = entry.Append(new IrBinary(IrBinaryOp.SRem, x, new IrConstantInt(IrType.I32, divisor)));
    var sum = entry.Append(new IrBinary(IrBinaryOp.Add, new IrConstantInt(IrType.I32, 65), rem));
    var fill = new IrFunction("rt_str_string", IrType.Ptr, [new IrArgument(IrType.I32, 0), new IrArgument(IrType.I32, 1)]);
    entry.Append(new IrCall(IrType.Ptr, fill, [new IrConstantInt(IrType.I32, 100), sum]));
    entry.Append(new IrRet());
    return fn;
  }

  /// <summary><c>65 + x MOD 26</c> is in [40, 90]: the facts prove a word, so the selector takes one.</summary>
  [Test]
  public void TrySelect_GivenARemainderTheFactsBoundToAWord_ThenTheWordArgumentIsTaken() {
    var m = InstructionSelector.TrySelect(StringOfRemainderPlus65(26), out var reason);

    Assert.That(m, Is.Not.Null, $"declined: {reason}");
  }

  /// <summary><c>65 + x MOD 100000</c> reaches 100064: no word holds it, so the argument still declines.</summary>
  [Test]
  public void TrySelect_GivenARemainderTooWideForAWord_ThenTheWordArgumentDeclines() {
    var m = InstructionSelector.TrySelect(StringOfRemainderPlus65(100000), out var reason);

    Assert.That(m, Is.Null);
    Assert.That(reason, Does.Contain("rt_str_string takes a 32-bit value in a word register"));
  }
}
