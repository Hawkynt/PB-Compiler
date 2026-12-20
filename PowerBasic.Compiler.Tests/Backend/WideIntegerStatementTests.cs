using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// pb36's wide integers (<c>INT128</c> .. <c>UINT512</c>) in the places a value goes besides an
/// operator: SELECT CASE, IF() and IN, BIT, SWAP/INCR/DECR, SHIFT/ROTATE, file I/O, FUNCTION results,
/// FOR, the floating-point conversions. Every program runs on the 8086 (optimized and not), x86-32,
/// x64 and the 6502; the operands come from DATA, so no answer is settled at compile time, and the
/// expected text is worked out with <see cref="BigInteger"/>.
/// </summary>
[TestFixture]
public sealed class WideIntegerStatementTests {

  private static readonly string[] Targets = ["8086", "8086-optimized", "x86-32", "x64", "6502"];

  private static IEnumerable<TestCaseData> Each(string name, params string[] types)
    => from target in Targets
       from type in types
       select new TestCaseData(target, type).SetName($"{name}({target}, {type})");

  private static (int Bits, bool Signed) Shape(string type)
    => (int.Parse(type.TrimStart('U', 'I', 'N', 'T'), CultureInfo.InvariantCulture), !type.StartsWith('U'));

  private static BigInteger Wrap(BigInteger value, string type) {
    var (bits, signed) = Shape(type);
    var modulus = BigInteger.One << bits;
    var u = ((value % modulus) + modulus) % modulus;
    return signed && u >= modulus >> 1 ? u - modulus : u;
  }

  /// <summary>A number as PRINT writes it: a sign or a blank, the digits, and a blank.</summary>
  private static string N(BigInteger value)
    => (value.Sign < 0 ? "-" : " ") + BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture) + " ";

  private static string D(BigInteger value) => value.ToString(CultureInfo.InvariantCulture);

  /// <summary>Compiles for one target and runs the program, with an empty disk for its files.</summary>
  private static string Run(string target, string source) {
    if (target.StartsWith("8086", StringComparison.Ordinal)) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = target.EndsWith("optimized", StringComparison.Ordinal) };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, maxSteps: 400_000_000);
      Assert.That(fault, Is.Null, cpu.Output);
      return cpu.Output;
    }
    var work = Directory.CreateTempSubdirectory("pbc-wide-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, source);
      var stderr = new StringWriter();
      var code = Driver.Run(["--dialect", "pb36", "--platform", target, path], TextWriter.Null, stderr);
      Assert.That(code, Is.Zero, stderr.ToString());
      if (target == "6502") {
        var result = Cpu6502.RunC64Program(File.ReadAllBytes(Path.ChangeExtension(path, ".PRG")), maxSteps: 300_000_000, disk: new());
        Assert.That(result.Returned, Is.True, "the program returns to BASIC: " + result.Output);
        return result.Output;
      }
      Assume.That(OperatingSystem.IsLinux(), "the executables are Linux programs");
      using var process = Process.Start(new ProcessStartInfo(Path.ChangeExtension(path, null)) {
        RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = work.FullName,
      })!;
      var output = process.StandardOutput.ReadToEnd();
      process.WaitForExit();
      return output;
    } finally {
      work.Delete(recursive: true);
    }
  }

  private static string Lines(string text)
    => string.Join("\n", Vice.Normalize(text).Replace("\r\n", "\n").Split('\n').Select(line => line.TrimEnd(' ')).Where(line => line.Length > 0));

  private static void Expect(string target, string source, string expected)
    => Assert.That(Lines(Run(target, source)), Is.EqualTo(Lines(expected)));

  /// <summary>
  /// A construct the binder of this branch still refuses for a wide operand: the test stands aside
  /// with the binder's reason until the binder accepts it, and holds the lowering to BigInteger then.
  /// </summary>
  private static void RequireBinderSupport(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    if (model.Errors.Count > 0)
      Assert.Ignore("the binder does not accept this wide-integer form yet: " + string.Join("; ", model.Errors.Take(2)));
  }

  /// <summary>Operands near the top of the type: x * 2^(bits - 70) + y, from DATA.</summary>
  private static (BigInteger A, BigInteger B, string Data, string Setup) Operands(string type) {
    var (bits, signed) = Shape(type);
    long xa = signed ? -987_654_321_012L : 987_654_321_012L, ya = 123_456_789L, xb = 77_777_777L, yb = signed ? -5L : 5L;
    var a = Wrap(Wrap(new BigInteger(xa) << (bits - 70), type) + ya, type);
    var b = Wrap(Wrap(new BigInteger(xb) << (bits / 2), type) + yb, type);
    var setup = $"DIM a AS {type}, b AS {type}, c AS {type}\n"
      + "READ xa&&, ya&&, sa%, xb&&, yb&&, sb%\n"
      + "a = xa&&: a = a << sa%: a = a + ya&&\n"
      + "b = xb&&: b = b << sb%: b = b + yb&&\n";
    return (a, b, $"DATA {xa}, {ya}, {bits - 70}, {xb}, {yb}, {bits / 2}\n", setup);
  }

  // --- SELECT CASE, IF(), IN -----------------------------------------------------------------------

  private static IEnumerable<TestCaseData> SelectCases()
    => Each("Run_GivenAWideSelectSubject_ThenTheMatchingArmRuns", "INT128", "UINT256", "INT512");

  [TestCaseSource(nameof(SelectCases))]
  public void Run_GivenAWideSelectSubject_ThenTheMatchingArmRuns(string target, string type) {
    var (a, b, data, setup) = Operands(type);
    var source = new StringBuilder(setup);
    source.Append("FOR k% = 1 TO 4\n");
    source.Append(" SELECT CASE k%\n CASE 1: c = a\n CASE 2: c = b\n CASE 3: c = a + 1\n CASE ELSE: c = b - 1\n END SELECT\n");
    source.Append(" SELECT CASE c\n");
    source.Append(" CASE b - 1: PRINT \"below b\"\n");
    source.Append(" CASE a: PRINT \"a\"\n");
    source.Append(" CASE b, 7: PRINT \"b\"\n");
    source.Append(" CASE a + 1 TO a + 2: PRINT \"just above a\"\n");
    source.Append(" CASE ELSE: PRINT \"other\"\n");
    source.Append(" END SELECT\n");
    source.Append("NEXT\n");
    // IF() takes only the arm it needs, IN tests the range at the wide width
    source.Append("PRINT IF(a < b, a, b); IF(a > b, a, b)\n");
    source.Append("PRINT (a IN a TO b); (b IN a - 1 TO a); (a + 1 IN a TO a + 1)\n");
    source.Append(data);
    var (lo, hi) = a < b ? (a, b) : (b, a);
    var inRange = lo == a;
    var expected = "a\nb\njust above a\nbelow b\n"
      + N(lo) + N(hi) + "\n"
      + (inRange ? "-1 " : " 0 ") + (b >= a - 1 && b <= a ? "-1 " : " 0 ") + "-1\n";
    Expect(target, source.ToString(), expected);
  }

  private static IEnumerable<TestCaseData> QuadCaseTargets()
    => from target in Targets select new TestCaseData(target).SetName($"Run_GivenAQuadSubjectAndAWideCaseValue_ThenTheyCompareAtTheWideWidth({target})");

  [TestCaseSource(nameof(QuadCaseTargets))]
  public void Run_GivenAQuadSubjectAndAWideCaseValue_ThenTheyCompareAtTheWideWidth(string target) {
    // 9223372036854775808 is past QUAD's range, so the literal is an INT128 and the native subject is
    // extended to meet it
    const string source = """
      READ q&&
      SELECT CASE q&&
      CASE 9223372036854775808: PRINT "too big"
      CASE -9223372036854775807 TO -1: PRINT "negative"
      CASE ELSE: PRINT "other"
      END SELECT
      DATA -5
      """;
    Expect(target, source, "negative\n");
  }

  // --- BIT, SWAP, INCR/DECR, SHIFT/ROTATE statements -----------------------------------------------

  private static IEnumerable<TestCaseData> PlaceCases()
    => Each("Run_GivenWidePlaces_ThenBitSwapIncrDecrAndShiftsKeepEveryWord", "INT128", "UINT256", "INT512");

  [TestCaseSource(nameof(PlaceCases))]
  public void Run_GivenWidePlaces_ThenBitSwapIncrDecrAndShiftsKeepEveryWord(string target, string type) {
    var (bits, signed) = Shape(type);
    var (a, b, data, setup) = Operands(type);
    var source = new StringBuilder(setup);
    source.Append($"DIM v(1 TO 2) AS {type}\n");
    source.Append($"n% = {bits - 1}: m% = {bits}\n");
    source.Append("PRINT BIT(a, 0); BIT(a, n%); BIT(b, 1); BIT(b, m%); BIT(a + 1, 0)\n");
    source.Append("v(1) = a: v(2) = b\nSWAP v(1), v(2)\nPRINT v(1)\nPRINT v(2)\n");
    source.Append("SWAP a, b\nPRINT a\nPRINT b\nSWAP a, b\n");
    source.Append("c = a: INCR c: PRINT c\n");
    source.Append("c = a: DECR c, b: PRINT c\n");
    source.Append("INCR v(2), 3: PRINT v(2)\n");
    source.Append("c = -1: INCR c: PRINT c\n");
    source.Append("c = a: SHIFT LEFT c, 5: PRINT c\n");
    source.Append("c = a: SHIFT RIGHT c, 5: PRINT c\n");
    source.Append("c = a: ROTATE LEFT c, 7: PRINT c\n");
    source.Append("c = a: ROTATE RIGHT c, 7: PRINT c\n");
    source.Append(data);

    var mask = (BigInteger.One << bits) - 1;
    BigInteger U(BigInteger v) => v & mask;
    int Bit(BigInteger v, int n) => n < bits && !(U(v) >> n & 1).IsZero ? 1 : 0;
    var expected = new StringBuilder();
    expected.Append($" {Bit(a, 0)}  {Bit(a, bits - 1)}  {Bit(b, 1)}  {Bit(b, bits)}  {Bit(a + 1, 0)}\n");
    expected.Append(N(b)).Append('\n').Append(N(a)).Append('\n');
    expected.Append(N(b)).Append('\n').Append(N(a)).Append('\n');
    expected.Append(N(Wrap(a + 1, type))).Append('\n');
    expected.Append(N(Wrap(a - b, type))).Append('\n');
    expected.Append(N(Wrap(a + 3, type))).Append('\n');
    expected.Append(N(Wrap(signed ? 0 : 0, type))).Append('\n');
    expected.Append(N(Wrap(a << 5, type))).Append('\n');
    expected.Append(N(Wrap(U(a) >> 5, type))).Append('\n');
    expected.Append(N(Wrap((U(a) << 7 | U(a) >> (bits - 7)) & mask, type))).Append('\n');
    expected.Append(N(Wrap((U(a) >> 7 | U(a) << (bits - 7)) & mask, type))).Append('\n');
    Expect(target, source.ToString(), expected.ToString());
  }

  // --- FUNCTION results -----------------------------------------------------------------------------

  private static IEnumerable<TestCaseData> FunctionCases()
    => Each("Run_GivenWideFunctionResults_ThenTheyComposeInExpressions", "INT128", "INT512");

  [TestCaseSource(nameof(FunctionCases))]
  public void Run_GivenWideFunctionResults_ThenTheyComposeInExpressions(string target, string type) {
    var (a, b, data, setup) = Operands(type);
    var source = new StringBuilder(setup);
    source.Append("PRINT Twice(a) + 1\n");
    source.Append("PRINT Twice(Twice(b)) - Twice(a)\n");
    source.Append("IF Twice(a) > a THEN PRINT \"bigger\" ELSE PRINT \"not bigger\"\n");
    // the result cell is the caller's own, so a BYREF argument that is also the destination is not
    // overwritten while the function still reads it
    source.Append("a = Bump(a)\nPRINT a\n");
    source.Append("CALL Twice(b)\nPRINT Seven + b\n");
    source.Append(data);
    source.Append($"FUNCTION Twice(BYVAL x AS {type}) AS {type}\n  FUNCTION = x + x\nEND FUNCTION\n");
    source.Append($"FUNCTION Bump(x AS {type}) AS {type}\n  FUNCTION = x + 1\n  FUNCTION = FUNCTION + x\nEND FUNCTION\n");
    source.Append($"FUNCTION Seven AS {type}\n  Seven = 7\nEND FUNCTION\n");
    var expected = N(Wrap(2 * a + 1, type)) + "\n" + N(Wrap(4 * b - 2 * a, type)) + "\n"
      + (Wrap(2 * a, type) > a ? "bigger" : "not bigger") + "\n"
      + N(Wrap(2 * a + 1, type)) + "\n" + N(Wrap(b + 7, type)) + "\n";
    Expect(target, source.ToString(), expected);
  }

  // --- files -----------------------------------------------------------------------------------------

  private static IEnumerable<TestCaseData> FileCases()
    => Each("Run_GivenWideValuesInFiles_ThenTheyReadBackAsWritten", "INT128", "UINT256", "INT512");

  [TestCaseSource(nameof(FileCases))]
  public void Run_GivenWideValuesInFiles_ThenTheyReadBackAsWritten(string target, string type) {
    var (bits, _) = Shape(type);
    var (a, b, data, setup) = Operands(type);
    var text = new StringBuilder($"DIM r AS {type}, s AS {type}\n");
    text.Append("OPEN \"W.TXT\" FOR OUTPUT AS #1\nPRINT #1, a\nWRITE #1, b, a\nCLOSE #1\n");
    text.Append("OPEN \"W.TXT\" FOR INPUT AS #1\nLINE INPUT #1, t$\nLINE INPUT #1, u$\nCLOSE #1\n");
    text.Append("PRINT LTRIM$(RTRIM$(t$))\nPRINT u$\n");
    text.Append("OPEN \"W.TXT\" FOR INPUT AS #1\nINPUT #1, r\nINPUT #1, s\nCLOSE #1\n");
    text.Append("PRINT r\nPRINT s\n");
    var binary = new StringBuilder($"DIM r AS {type}, s AS {type}\n");
    binary.Append("OPEN \"W.BIN\" FOR BINARY AS #2\nPUT #2, , b\nPUT #2, , a\nPRINT LOF(2)\nCLOSE #2\n");
    binary.Append("OPEN \"W.BIN\" FOR BINARY AS #2\nGET #2, 1, s\nGET #2, , r\nCLOSE #2\n");
    binary.Append("PRINT s\nPRINT r\n");
    var textExpected = D(a) + "\n" + D(b) + "," + D(a) + "\n" + N(a) + "\n" + N(b) + "\n";
    var binaryExpected = $" {bits / 4} \n" + N(b) + "\n" + N(a) + "\n";
    // the C64's text-file runtime (LINE INPUT, LTRIM$, INPUT #) and READ's floating runtime already
    // take most of its memory, so there the two halves run as programs of their own
    if (target == "6502") {
      Expect(target, setup + text + data, textExpected);
      Expect(target, setup + binary + data, binaryExpected);
    } else
      Expect(target, setup + text + binary.ToString().Substring(binary.ToString().IndexOf('\n') + 1) + data, textExpected + binaryExpected);
  }

  private static IEnumerable<TestCaseData> ReadCases()
    => Each("Run_GivenWideDataItems_ThenReadParsesEveryDigit", "INT128", "UINT256", "INT512");

  /// <summary>READ and VAL into a wide variable parse the digits exactly, sign included.</summary>
  [TestCaseSource(nameof(ReadCases))]
  public void Run_GivenWideDataItems_ThenReadParsesEveryDigit(string target, string type) {
    var (bits, signed) = Shape(type);
    var big = (BigInteger.One << (bits - 3)) + 12345;
    var small = signed ? -(big / 7) : big / 7;
    var source = $"DIM p AS {type}, q AS {type}\nREAD p, q\nPRINT p\nPRINT q\nPRINT p + q\n"
      + "t$ = STR$(q)\np = VAL(t$)\nPRINT p\n"   // VAL into a wide place keeps every digit, too
      + $"DATA {D(big)}\nDATA {D(small)}\nEND\n";
    Expect(target, source, N(big) + "\n" + N(small) + "\n" + N(Wrap(big + small, type)) + "\n" + N(small) + "\n");
  }

  // --- R12: temporaries are reused --------------------------------------------------------------------

  /// <summary>
  /// The cells a wide statement takes are free again after it: five statements and forty need the
  /// same frame cells, so a long INT512 program has the frame of its biggest statement.
  /// </summary>
  [Test]
  public void Lower_GivenMoreWideStatements_ThenTheTemporaryCellsStayTheSame() {
    static int TemporaryWords(int statements) {
      var source = new StringBuilder("DIM a AS INT512, b AS INT512, c AS INT512\nREAD a, b\n");
      for (var k = 0; k < statements; ++k)
        source.Append($"c = (a + {k}) * (b - a) \\ (a MOD 7 + 1): PRINT c\n");
      source.Append("DATA 5, 9\nEND\n");
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source.ToString(), "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var module = IrLowering.TryLowerModule(model, out var why);
      Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
      var main = module!.Functions.First(f => f.Name.Equals("main", StringComparison.OrdinalIgnoreCase));
      return main.AllInstructions.OfType<IrAlloca>().Where(a => a.Name == "wide.t").Sum(a => a.Count);
    }

    var few = TemporaryWords(5);
    Assert.That(few, Is.GreaterThan(0), "the statements go through temporary cells at all");
    Assert.That(TemporaryWords(40), Is.EqualTo(few));
  }

  /// <summary>
  /// Twenty-odd INT512 operations in one unoptimized program, each through cells of its own, asked
  /// the 8086 for a frame larger than the DOS stack, which then ran over the program's string
  /// constants: the tags came out as NUL bytes. The cells are reused now, and no <c>$STACK</c> is needed.
  /// </summary>
  [TestCase("8086")]
  [TestCase("8086-optimized")]
  [TestCase("6502")]
  public void Run_GivenManyInt512Operations_ThenTheFrameFitsAndEveryTagSurvives(string target) {
    var (a, b, data, setup) = Operands("INT512");
    var source = new StringBuilder(setup).Append("m% = -3\n");
    var expected = new StringBuilder();
    var operations = new (string Text, Func<BigInteger, BigInteger, BigInteger> Value)[] {
      ("a + b", (x, y) => x + y), ("a - b", (x, y) => x - y), ("b - a", (x, y) => y - x), ("a * b", (x, y) => x * y),
      ("a \\ b", BigInteger.Divide), ("a MOD b", BigInteger.Remainder), ("-a", (x, _) => -x), ("a * 3 + b", (x, y) => x * 3 + y),
      ("(a + b) * (a - b)", (x, y) => (x + y) * (x - y)), ("a \\ 7", (x, _) => BigInteger.Divide(x, 7)),
      ("b * b * b", (_, y) => y * y * y), ("a + 1", (x, _) => x + 1), ("a - 1", (x, _) => x - 1),
      ("(a AND b) + (a OR b)", (x, y) => x + y), ("a XOR a", (_, _) => 0), ("b << 100", (_, y) => y << 100),
      ("a >> 100", (x, _) => x >> 100), ("b \\ m%", (_, y) => BigInteger.Divide(y, -3)), ("a MOD 1000000007", (x, _) => BigInteger.Remainder(x, 1_000_000_007)),
      ("a * b - b * a", (_, _) => 0), ("b + b + b + b", (_, y) => 4 * y), ("NOT b", (_, y) => -y - 1),
    };
    for (var k = 0; k < operations.Length; ++k) {
      source.Append($"c = {operations[k].Text}: PRINT \"op{k}:\"; c\n");
      expected.Append($"op{k}:").Append(N(Wrap(operations[k].Value(a, b), "INT512"))).Append('\n');
    }
    source.Append(data);
    Expect(target, source.ToString(), expected.ToString());
  }

  // --- R13: the 6502 holds an INT512 program ---------------------------------------------------------

  /// <summary>
  /// A program using every wide operation at INT256 and INT512 with many constants fits the C64's
  /// BASIC memory: a constant is a run of data words copied in by one call, not a store per word.
  /// </summary>
  [TestCase("INT256")]
  [TestCase("INT512")]
  [TestCase("UINT512")]
  public void Run_GivenAConstantHeavyWideProgramOnThe6502_ThenItFitsBelowC000(string type) {
    var (bits, _) = Shape(type);
    var source = new StringBuilder($"DIM a AS {type}, e AS {type}\n");
    var expected = new StringBuilder();
    for (var k = 0; k < 40; ++k) {
      var value = Wrap((BigInteger.One << (bits - 3 - k)) * 7 + k * 1_000_003 - (k % 2 == 0 ? BigInteger.Zero : BigInteger.One << (bits / 2)), type);
      var text = value.Sign < 0 ? $"({D(value)})" : D(value);
      source.Append($"a = {text}: e = a + {k}: IF e - {k} = {text} THEN PRINT \"ok{k}\" ELSE PRINT \"bad{k}\"\n");
      expected.Append($"ok{k}\n");
    }
    Expect("6502", source.ToString(), expected.ToString());
  }

  // --- forms the binder of this branch still refuses (WP-A) ------------------------------------------

  private static IEnumerable<TestCaseData> OperatorCases()
    => Each("Run_GivenWideEqvImpRotateOperators_ThenTheyMatchBigIntegers", "INT128", "UINT256", "INT512");

  [TestCaseSource(nameof(OperatorCases))]
  public void Run_GivenWideEqvImpRotateOperators_ThenTheyMatchBigIntegers(string target, string type) {
    var (bits, _) = Shape(type);
    var (a, b, data, setup) = Operands(type);
    var source = setup + "n% = 5: m% = -3\n"
      + "PRINT (a EQV b)\nPRINT (a IMP b)\n"
      + "PRINT (a <<> 9)\nPRINT (a <>> 9)\nPRINT (b <<> n%)\nPRINT (b <>> m%)\nPRINT (a <<> 0)\n" + data;
    RequireBinderSupport(source);
    var mask = (BigInteger.One << bits) - 1;
    BigInteger U(BigInteger v) => v & mask;
    BigInteger Rol(BigInteger v, int n) { n = ((n % bits) + bits) % bits; return (U(v) << n | U(v) >> (bits - n)) & mask; }
    var expected = N(Wrap(U(a) ^ U(b) ^ mask, type)) + "\n" + N(Wrap((U(a) ^ mask) | U(b), type)) + "\n"
      + N(Wrap(Rol(a, 9), type)) + "\n" + N(Wrap(Rol(a, -9), type)) + "\n"
      + N(Wrap(Rol(b, 5), type)) + "\n" + N(Wrap(Rol(b, 3), type)) + "\n" + N(a) + "\n";
    Expect(target, source, expected);
  }

  private static IEnumerable<TestCaseData> BitStatementCases()
    => Each("Run_GivenWideBitStatements_ThenOneBitChanges", "INT128", "UINT256", "INT512");

  [TestCaseSource(nameof(BitStatementCases))]
  public void Run_GivenWideBitStatements_ThenOneBitChanges(string target, string type) {
    var (bits, _) = Shape(type);
    var (a, _, data, setup) = Operands(type);
    var source = setup + $"n% = {bits - 1}: m% = {bits}\n"
      + "c = a: BIT SET c, 70: PRINT c\nc = a: BIT RESET c, n%: PRINT c\nc = a: BIT TOGGLE c, 0: PRINT c\n"
      + "c = a: BIT SET c, m%: PRINT c\n" + data;
    RequireBinderSupport(source);
    var mask = (BigInteger.One << bits) - 1;
    var u = a & mask;
    var expected = N(Wrap(u | BigInteger.One << 70, type)) + "\n" + N(Wrap(u & ~(BigInteger.One << (bits - 1)) & mask, type)) + "\n"
      + N(Wrap(u ^ 1, type)) + "\n" + N(a) + "\n";
    Expect(target, source, expected);
  }

  private static IEnumerable<TestCaseData> ForCases()
    => Each("Run_GivenAWideForCounter_ThenItCountsToTheEdgeOfTheType", "INT128", "UINT256", "INT512");

  [TestCaseSource(nameof(ForCases))]
  public void Run_GivenAWideForCounter_ThenItCountsToTheEdgeOfTheType(string target, string type) {
    var (bits, signed) = Shape(type);
    var max = signed ? (BigInteger.One << (bits - 1)) - 1 : (BigInteger.One << bits) - 1;
    var min = signed ? -(BigInteger.One << (bits - 1)) : BigInteger.Zero;
    var (a, _, data, setup) = Operands(type);
    var source = setup + $"DIM i AS {type}, top AS {type}, bottom AS {type}\n"
      + $"top = {D(max)}: bottom = {(min.Sign < 0 ? $"({D(min)})" : D(min))}\n"
      + "k% = 0: FOR i = top - 2 TO top: INCR k%: NEXT: PRINT k%\n"
      + "k% = 0: FOR i = bottom + 2 TO bottom STEP -1: INCR k%: NEXT: PRINT k%\n"
      + "FOR i = a TO a + 10 STEP 4: PRINT i - a;: NEXT: PRINT\n"
      + "PRINT i - a\n"
      + "k% = 0: FOR i = a TO a - 1: INCR k%: NEXT: PRINT k%\n" + data;
    RequireBinderSupport(source);
    Expect(target, source, " 3 \n 3 \n 0  4  8 \n 12 \n 0 \n");
  }

  private static IEnumerable<TestCaseData> FloatCases()
    => Each("Run_GivenWideAndFloatingValues_ThenTheyConvertBothWays", "INT128", "UINT256", "INT512");

  [TestCaseSource(nameof(FloatCases))]
  public void Run_GivenWideAndFloatingValues_ThenTheyConvertBothWays(string target, string type) {
    var (_, signed) = Shape(type);
    // products and sums of powers of two are exact in a DOUBLE: x# = 2^100 + 2^60, y# = 2^50 + 1.5
    var source = $"DIM a AS {type}, c AS {type}, d AS DOUBLE\n"
      + "READ p#\nx# = p# * p# * p# * p# * p# + p# * p# * p#\ny# = p# * p# * 1024 + 1.5\n"
      + "a = x#: PRINT a\nc = y#: PRINT c\nc = 2.5#: PRINT c\nc = 3.5#: PRINT c\n"
      + "d = a: PRINT (d = x#); (a / 4 = x# / 4); (CDBL(a) * 2 = x# * 2)\n"
      + (signed ? "c = -y#: PRINT c\nd = c: PRINT (d = -y# - 0.5)\n" : "")
      + "DATA 1048576\n";
    RequireBinderSupport(source);
    var x = BigInteger.Pow(2, 100) + BigInteger.Pow(2, 60);
    var y = BigInteger.Pow(2, 50) + 2;   // 2^50 + 1.5 rounds to the even neighbour
    var expected = N(x) + "\n" + N(y) + "\n 2 \n 4 \n-1 -1 -1\n"
      + (signed ? N(-y) + "\n-1\n" : "");
    Expect(target, source, expected);
  }
}
