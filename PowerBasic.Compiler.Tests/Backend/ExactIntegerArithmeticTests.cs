using System.Globalization;
using System.Numerics;
using System.Text;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// pb36 computes integer <c>+ - *</c> and negation exactly, at a width that holds the result, and wraps
/// only at a narrower store. Run on every target - the 8086 (on <see cref="Cpu8086"/>, optimized and
/// not), x86-32, x64 and the 6502 - with every operand READ from DATA, so constant folding cannot
/// answer for the run-time path, and every expected value worked out with <see cref="BigInteger"/>.
/// </summary>
[TestFixture]
public sealed class ExactIntegerArithmeticTests {

  private static readonly string[] Targets = ["8086", "8086-optimized", "x86-32", "x64", "6502"];

  /// <summary>One store: the operand type's name, the store's bits and signedness, the operator and the operands.</summary>
  private static readonly (string Type, int Bits, bool Signed, char Op, long A, long B)[] Stores = [
    ("DWORD", 32, false, '*', 4294967295, 4294967295),
    ("DWORD", 32, false, '*', 0xB5B5B5B5, 0x13131313),
    ("WORD", 16, false, '*', 65535, 65535),
    ("LONG", 32, true, '*', 123456789, 987654321),
    ("LONG", 32, true, '*', -2147483648, -1),
    ("LONG", 32, true, '+', 2147483647, 1),
    ("LONG", 32, true, '-', -2147483648, 1),
    ("DWORD", 32, false, '-', 0, 1),
    ("DWORD", 32, false, '+', 4294967295, 4294967295),
    ("INTEGER", 16, true, '*', 30000, 30000),
    ("INTEGER", 16, true, '+', 32767, 1),
    ("INT8", 8, true, '*', 100, 100),
    ("INT8", 8, true, '-', -128, 1),
    ("BYTE", 8, false, '*', 200, 200),
  ];

  private static BigInteger Wrap(BigInteger value, int bits, bool signed) {
    var modulus = BigInteger.One << bits;
    var low = ((value % modulus) + modulus) % modulus;
    return signed && low >= modulus >> 1 ? low - modulus : low;
  }

  private static string N(BigInteger value)
    => (value.Sign < 0 ? "-" : " ") + BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture);

  /// <summary>
  /// Each store READs its operands straight into its own type and prints what it stored - through a
  /// LONG for the 8- and 16-bit types, whose PRINT is not what is under test here.
  /// </summary>
  private static (string Source, string Expected) WrappingStores() {
    var source = new StringBuilder("DIM show AS LONG, t AS INTEGER\n");
    var expected = new StringBuilder();
    var data = new List<string>();
    for (var k = 0; k < Stores.Length; ++k) {
      var (type, bits, signed, op, a, b) = Stores[k];
      source.Append($"DIM a{k} AS {type}, b{k} AS {type}, r{k} AS {type}\n");
      // an INT8 is READ through an INTEGER: the 8086 has no float-to-INT8 conversion yet (WP-G)
      source.Append(type == "INT8"
        ? $"READ t: a{k} = t: READ t: b{k} = t: "
        : $"READ a{k}, b{k}: ");
      source.Append(bits <= 16
        ? $"r{k} = a{k} {op} b{k}: show = r{k}: PRINT show\n"
        : $"r{k} = a{k} {op} b{k}: PRINT r{k}\n");
      data.Add($"{a}, {b}");
      BigInteger exact = op switch { '*' => (BigInteger)a * b, '+' => (BigInteger)a + b, _ => (BigInteger)a - b };
      expected.Append(N(Wrap(exact, bits, signed))).Append('\n');
    }
    source.Append($"DATA {string.Join(", ", data)}\n");
    return (source.ToString(), expected.ToString());
  }

  private static string OnThe8086(string source, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image, maxSteps: 100_000_000).Output;
  }

  private static string RunOn(string target, string source) => target switch {
    "8086" => OnThe8086(source, optimize: false),
    "8086-optimized" => OnThe8086(source, optimize: true),
    _ => FlatTargets.Run(target, source),
  };

  private static string Lines(string text)
    => string.Join("\n", Vice.Normalize(text).Replace("\r\n", "\n").Split('\n').Select(line => line.TrimEnd(' ')).Where(line => line.Length > 0));

  [TestCaseSource(nameof(Targets))]
  public void Run_GivenIntegerArithmeticStoredNarrower_ThenTheStoreWrapsTheExactResult(string target) {
    var (source, expected) = WrappingStores();
    Assert.That(Lines(RunOn(target, source)), Is.EqualTo(Lines(expected)));
  }

  [TestCaseSource(nameof(Targets))]
  public void Run_GivenIntegerArithmeticUsedUnstored_ThenItShowsTheExactResult(string target) {
    // PB's "PRINT a& + b& shows the whole sum" survives - as an integer now, with no float on the way
    const string source = """
      DIM la AS LONG, lb AS LONG, ia AS INTEGER, ib AS INTEGER, w AS WORD
      READ la, lb
      PRINT la + lb
      READ ia, ib
      PRINT ia * ib
      READ w
      PRINT w * w - 65536 * 65535
      READ la
      PRINT -la
      READ ia
      PRINT -ia
      DATA 2147483000, 1000, 30000, -30000, 65535, -2147483648, -32768
      """;
    var expected = string.Join("\n",
      N(2147484000), N(-900000000), N((BigInteger)65535 * 65535 - (BigInteger)65536 * 65535), N(2147483648), N(32768));
    Assert.That(Lines(RunOn(target, source)), Is.EqualTo(Lines(expected)));
  }

  // not on the 8086 yet: a QUAD phi/select is part of the pending x86-16 64-bit legalization
  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Run_GivenQuadMinimumLiteral_ThenItComparesAndSelectsAsAQuad(string target) {
    const string source = """
      DIM q AS QUAD, n AS INTEGER, k AS INTEGER
      FOR n = 1 TO 2
        ' DATA goes through a float, which cannot carry the minimum's neighbours: build it from a QUAD literal
        READ k
        q = k: IF n = 1 THEN q = -9223372036854775807 - k
        IF q = -9223372036854775808 THEN PRINT "min" ELSE PRINT "other"
        SELECT CASE q
          CASE -9223372036854775808: PRINT "case min"
          CASE ELSE: PRINT "case other"
        END SELECT
      NEXT
      DATA 1, 1
      """;
    var output = RunOn(target, source);
    Assert.That(Lines(output), Is.EqualTo("min\ncase min\nother\ncase other"));
  }

  /// <summary>
  /// A negative INTEGER constant filled through a loop and printed back: the optimizer forwards the
  /// stored constant to the print, whose bit pattern (i16 65531) must still read as -5.
  /// </summary>
  [TestCaseSource(nameof(Targets))]
  public void Run_GivenNegativeIntegerConstantFilledByALoop_ThenItPrintsSigned(string target) {
    const string source = """
      DIM a(0 TO 8) AS INTEGER, b(0 TO 8) AS INTEGER
      FOR i% = 0 TO 8
        a(i%) = -5
      NEXT
      FOR i% = 0 TO 8
        b(i%) = &HFFFB
      NEXT
      PRINT a(3)
      PRINT b(4)
      """;
    Assert.That(Lines(RunOn(target, source)), Is.EqualTo(Lines("-5\n-5")));
  }

  [TestCaseSource(nameof(Targets))]
  public void Run_GivenEquatesBeyondQuad_ThenEveryBitArrives(string target) {
    const string source = """
      %BIG = 170141183460469231731687303715884105727
      %NEG = -9223372036854775808 * 4
      DIM r AS INT128, s AS INT256
      r = %BIG
      PRINT r
      s = %NEG
      PRINT s
      PRINT %BIG
      """;
    var expected = string.Join("\n", N((BigInteger.One << 127) - 1), N(-(BigInteger.One << 65)), N((BigInteger.One << 127) - 1));
    Assert.That(Lines(RunOn(target, source)), Is.EqualTo(Lines(expected)));
  }

  /// <summary>
  /// Wide-integer constructs the binder accepts whose lowering is a separate piece of work: until it
  /// exists each one must end in a diagnostic, never in an exception out of the compiler.
  /// </summary>
  [TestCase("w = a EQV a")]
  [TestCase("w = a IMP a")]
  [TestCase("w = a <<> 3")]
  [TestCase("w = a <>> n")]
  [TestCase("f = a / a")]
  [TestCase("f = a ^ 2")]
  [TestCase("f = a + 1.5")]
  [TestCase("w = f")]
  [TestCase("FOR w = 1 TO 3: NEXT")]
  [TestCase("BIT SET w, 100")]
  [TestCase("BIT TOGGLE q, 63")]
  public void Compile_GivenWideConstructAcceptedByTheBinder_ThenItCompilesOrReportsADiagnostic(string statement) {
    var source = "DIM a AS INT128, w AS INT128, f AS DOUBLE, q AS QUAD, n AS INTEGER\n" + statement + "\n";
    foreach (var platform in (string[])["x86-16", "x64", "6502"]) {
      var work = Directory.CreateTempSubdirectory("pbc-exact-");
      try {
        var path = Path.Combine(work.FullName, "PROG.BAS");
        File.WriteAllText(path, source);
        var stderr = new StringWriter();
        var code = Driver.Run(["--dialect", "pb36", "--platform", platform, path], TextWriter.Null, stderr);
        var text = stderr.ToString();
        Assert.That(text, Does.Not.Contain("Exception").And.Not.Contain("   at "), platform);
        if (code != 0)
          Assert.That(text, Does.Contain("error"), platform);
      } finally {
        work.Delete(recursive: true);
      }
    }
  }
}
