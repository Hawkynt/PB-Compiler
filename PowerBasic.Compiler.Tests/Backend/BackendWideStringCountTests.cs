using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// pb36 takes a string count or position (STRING$, SPACE$, LEFT$, RIGHT$, MID$, INSTR) of a type pb35
/// does not have - QWORD and INT128 .. UINT512 - at its own width and saturates it to the INTEGER range
/// instead of keeping its low word. A small value just works; one no string can hold raises Error 15
/// "String too long", the error the runtime gives any count above the $STRING limit; zero and negative
/// values behave as an INTEGER's do. The pb35 types (WORD, LONG, DWORD, QUAD) keep pb35's low word in
/// pb36 too. STRING$'s character code keeps its low byte at any width, as an out-of-range INTEGER code
/// always has.
///
/// <para>
/// The run-time cases are differential: a program reading the wide count must print exactly what the
/// same program prints reading an INTEGER holding the saturated value (the low word, for a pb35
/// type), so the expectation is the
/// established INTEGER behaviour rather than a second copy of the runtime's rules. A few results are
/// pinned literally as well, so the two sides cannot agree on something wrong.
/// </para>
/// </summary>
[TestFixture]
public sealed class BackendWideStringCountTests {

  private static readonly BigInteger Big = BigInteger.Pow(2, 100);

  /// <summary>Each type and the values it reads: small, zero or negative, at the edge, past it, and far past it.</summary>
  private static readonly (string Type, BigInteger[] Values)[] Counts = [
    ("WORD", [3, 0, 32767, 32768, 65535]),
    ("LONG", [3, -1, 32768, 65537, -70000]),
    ("DWORD", [3, 0, 65537, 4294967295]),
    ("QUAD", [3, -5, 65537, BigInteger.Pow(2, 40) + 3, -BigInteger.Pow(2, 40)]),
    ("QWORD", [3, 65537, BigInteger.Pow(2, 63) + 3]),
    ("INT128", [3, -1, 65537, Big + 3, -Big]),
    ("UINT512", [3, 0, 65537, Big + 3, BigInteger.Pow(2, 511) + 3]),
    ("INT512", [6, -2, 65539, -Big + 5]),
  ];

  /// <summary>Every count built-in for each value READ into <c>n</c>; a STRING$ that fails prints E and ERR and goes on.</summary>
  private static string Program(string type, IEnumerable<BigInteger> values) => $"""
    ON ERROR GOTO h
    DIM n AS {type}, t AS STRING, k AS INTEGER
    FOR k = 1 TO {values.Count()}
    READ n
    t = STRING$(n, 66): PRINT "S"; LEN(t);
    t = SPACE$(n): PRINT "P"; LEN(t);
    r1:
    PRINT "L"; LEN(LEFT$("abcdef", n)); LEN(RIGHT$("abcdef", n)); LEN(MID$("abcdef", n)); LEN(MID$("abcdef", 2, n)); INSTR(n, "abcabc", "c")
    NEXT
    END
    h: PRINT "E"; ERR;: RESUME r1
    DATA {string.Join(", ", values.Select(v => v.ToString(CultureInfo.InvariantCulture)))}
    """;

  private static readonly string[] Pb35Types = ["WORD", "LONG", "DWORD", "QUAD"];

  /// <summary>The INTEGER a count of <paramref name="type"/> acts as: saturated for the new types, the low word for pb35's.</summary>
  private static BigInteger AsInteger(string type, BigInteger value) {
    if (!Pb35Types.Contains(type))
      return BigInteger.Clamp(value, short.MinValue, short.MaxValue);
    var low = ((value % 65536) + 65536) % 65536;
    return low >= 32768 ? low - 65536 : low;
  }

  private static byte[] Compile(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return image;
  }

  private static string Run(string source, bool optimize, Dialect dialect = Dialect.Pb36)
    => DosBoxRunner.Normalize(Cpu8086.Run(Compile(source, dialect, optimize), maxSteps: 200_000_000).Output).Trim().Replace("\n", "|");

  private static IEnumerable<TestCaseData> CountCases()
    => from count in Counts
       from optimize in new[] { true, false }
       select new TestCaseData(count.Type, optimize)
         .SetName($"Run_GivenACount_ThenItBehavesAsItsIntegerCount({count.Type},{(optimize ? "optimized" : "unoptimized")})");

  [TestCaseSource(nameof(CountCases))]
  public void Run_GivenACount_ThenItBehavesAsItsIntegerCount(string type, bool optimize) {
    var values = Counts.Single(c => c.Type == type).Values;

    var wide = Run(Program(type, values), optimize);
    var integer = Run(Program("INTEGER", values.Select(v => AsInteger(type, v))), optimize);

    Assert.That(wide, Is.EqualTo(integer));
  }

  /// <summary>The literal anchor of the differential: 3 is three characters, 65537 and 2^100 are Error 15, -2^100 is empty.</summary>
  [TestCase(true)]
  [TestCase(false)]
  public void Run_GivenUint512AndInt128Counts_ThenSmallWorksAndHugeRaisesStringTooLong(bool optimize) {
    Assert.That(Run(Program("UINT512", [3, 65537, Big]), optimize),
      Is.EqualTo("S 3 P 3 L 3  3  4  3  3|E 15 L 6  6  0  5  0|E 15 L 6  6  0  5  0"));
    Assert.That(Run(Program("INT128", [-Big, 0]), optimize),
      Is.EqualTo("S 0 P 0 L 0  0  6  0  3|S 0 P 0 L 0  0  6  0  3"));
  }

  /// <summary>Constant wide counts saturate at compile time exactly as the run-time path does; LONG constants keep pb35's low word.</summary>
  [TestCase(true)]
  [TestCase(false)]
  public void Run_GivenConstantCounts_ThenTheyFoldToTheSaturatedCount(bool optimize) {
    const string source = """
      ON ERROR GOTO h
      DIM t AS STRING
      t = STRING$(3, 65): PRINT LEN(t)
      t = STRING$(1606938044258990275541962092341162602522202993782792835301376, 65): PRINT LEN(t)
      t = STRING$(-1267650600228229401496703205376, 65): PRINT LEN(t)
      t = STRING$(65537, 65): PRINT LEN(t)
      PRINT LEFT$("abc", 1267650600228229401496703205376); "|"; MID$("abcdef", 2, 70000); "|"; INSTR(1267650600228229401496703205376, "abc", "c")
      END
      h: PRINT "E"; ERR: RESUME NEXT
      """;

    // RESUME NEXT continues on the same line, so each failed STRING$ is followed by the old length
    // (65537 and 70000 are LONGs: 1 and 4464, as in pb35)
    Assert.That(Run(source, optimize), Is.EqualTo("3|E 15| 3| 0| 1|abc|bcdef| 0"));
  }

  /// <summary>STRING$'s code keeps its low byte at every width, as a LONG code does: 300 is 44, -1 is 255.</summary>
  [TestCase(true)]
  [TestCase(false)]
  public void Run_GivenAWideCharacterCode_ThenItsLowByteIsTheCharacter(bool optimize) {
    string Source(string type) => $"""
      DIM c AS {type}, k AS INTEGER
      FOR k = 1 TO 4: READ c: PRINT ASC(STRING$(2, c)); : NEXT
      DATA 66, 300, -1, 1267650600228229401496703205442
      """;

    Assert.That(Run(Source("INT128"), optimize), Is.EqualTo("66  44  255  66"));
    Assert.That(Run(Source("INT512"), optimize), Is.EqualTo(Run(Source("INT128"), optimize)));
  }

  /// <summary>A count of a type pb35 has keeps its low word in pb35 and in pb36 alike: 70000 is 4464.</summary>
  [TestCase("WORD", Dialect.Pb36), TestCase("LONG", Dialect.Pb36), TestCase("DWORD", Dialect.Pb36), TestCase("QUAD", Dialect.Pb36)]
  [TestCase("LONG", Dialect.Pb35), TestCase("DWORD", Dialect.Pb35), TestCase("QUAD", Dialect.Pb35)]
  public void Run_GivenAPb35TypeCount_ThenItKeepsItsLowWord(string type, Dialect dialect) {
    var source = $"DIM n AS {type}\nREAD n\nPRINT LEN(SPACE$(n))\nDATA {(type == "WORD" ? 40000 : 70000)}\n";

    Assert.That(Run(source, optimize: true, dialect), Is.EqualTo(type == "WORD" ? "0" : "4464"));
    Assert.That(Run(source, optimize: false, dialect), Is.EqualTo(type == "WORD" ? "0" : "4464"));
  }

  /// <summary>The whole count program over a pb35 type prints in pb36 exactly what it prints in pb35.</summary>
  [TestCase("WORD"), TestCase("LONG"), TestCase("DWORD"), TestCase("QUAD")]
  public void Run_GivenAPb35TypeCountProgram_ThenPb36PrintsWhatPb35Prints(string type) {
    var source = Program(type, Counts.Single(c => c.Type == type).Values);

    Assert.That(Run(source, optimize: true), Is.EqualTo(Run(source, optimize: true, Dialect.Pb35)));
    Assert.That(Run(source, optimize: false), Is.EqualTo(Run(source, optimize: false, Dialect.Pb35)));
  }

  [Test]
  public void DosBox_GivenAUint512Count_ThenSmallWorksAndHugeRaisesStringTooLong() {
    var image = Compile(Program("UINT512", [3, 65537]), Dialect.Pb36, optimize: true);

    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)).Trim().Replace("\n", "|"),
      Is.EqualTo("S 3 P 3 L 3  3  4  3  3|E 15 L 6  6  0  5  0"));
  }

  // --- narrowing: a count the compiler proves small keeps no check ---------------------------------

  /// <summary>The count of a proven-small shape, each computed from a READ value or a loop.</summary>
  private static string Narrowable(string type, string shape) => shape switch {
    "FOR" => $"DIM n AS {type}, t AS STRING\nFOR n = 1 TO 10\nt = STRING$(n, 65): PRINT LEN(t);\nNEXT\n",
    _ => $"DIM n AS {type}, x AS {type}, b AS BYTE, t AS STRING\nREAD x, b\n" + shape switch {
      "AND" => "n = x AND 255",
      "MOD" => "n = x MOD 100",
      "BYTE" => "n = b",
      "DIRECT" => "n = 0",
      _ => "n = x",
    } + (shape == "DIRECT"
      ? "\nt = STRING$(x AND 255, 65): PRINT LEN(t);\nPRINT LEN(SPACE$(x MOD 100)); LEFT$(\"abcdef\", x AND 3)\n"
      : "\nt = STRING$(n, 65): PRINT LEN(t);\nPRINT LEFT$(\"abcdef\", n)\n") + "DATA 12345, 200\n",
  };

  private static string OptimizedMain(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    // the production x86-16 middle end, as CodeGenerator runs it
    IrMiddleEndPipeline.RunNativeModule(module!, optimize: true, minimumIntegerStorageBits: 16,
      recoverIntegerArithmetic: true, pointerBits: 16, legalizeQwords: true, enableWordFill: true);
    return IrPrinter.Print(module!.FindFunction("main")!);
  }

  /// <summary>What the saturation leaves in IR: a compare against the INTEGER range, or the wide helper.</summary>
  private static readonly Regex Saturation = new(@"icmp \w+ \w+ %[\w.]+, (32767|-32768)\b|pb_wide_count");

  [TestCase("QWORD", "AND"), TestCase("QWORD", "MOD"), TestCase("QWORD", "BYTE"), TestCase("QWORD", "FOR")]
  [TestCase("UINT512", "DIRECT"), TestCase("INT128", "DIRECT"), TestCase("QWORD", "DIRECT")]
  public void Optimize_GivenACountProvenSmall_ThenNoSaturationIsLeft(string type, string shape) {
    var main = OptimizedMain(Narrowable(type, shape));

    Assert.That(Saturation.IsMatch(main), Is.False, main);
  }

  [TestCase("QWORD"), TestCase("UINT512"), TestCase("INT128")]
  public void Optimize_GivenAnUnprovenCount_ThenTheSaturationStays(string type) {
    var main = OptimizedMain(Narrowable(type, "UNPROVEN"));

    Assert.That(Saturation.IsMatch(main), Is.True, main);
  }

  /// <summary>A pb35 type is never saturated, so not even an unproven count of one carries a check.</summary>
  [TestCase("WORD"), TestCase("LONG"), TestCase("DWORD"), TestCase("QUAD")]
  public void Optimize_GivenAnUnprovenPb35TypeCount_ThenThereIsNoSaturation(string type) {
    var main = OptimizedMain(Narrowable(type, "UNPROVEN"));

    Assert.That(Saturation.IsMatch(main), Is.False, main);
  }

  private static IEnumerable<TestCaseData> NarrowedRuns()
    => from type in new[] { "LONG", "QWORD", "UINT512" }
       from shape in new[] { "AND", "MOD", "BYTE", "FOR", "DIRECT", "UNPROVEN" }
       select new TestCaseData(type, shape)
         .SetName($"Run_GivenANarrowableCount_ThenBothBuildsPrintItsValue({type},{shape})");

  /// <summary>12345 AND 255 = 57, 12345 MOD 100 = 45, the BYTE 200, a loop to 10, 12345 itself past every string.</summary>
  [TestCaseSource(nameof(NarrowedRuns))]
  public void Run_GivenANarrowableCount_ThenBothBuildsPrintItsValue(string type, string shape) {
    var source = "ON ERROR GOTO h\n" + Narrowable(type, shape) + "END\nh: PRINT \"E\"; ERR: RESUME NEXT\n";
    var expected = shape switch {
      "AND" => "57 abcdef",
      "MOD" => "45 abcdef",
      "BYTE" => "200 abcdef",
      "FOR" => "1  2  3  4  5  6  7  8  9  10",
      "DIRECT" => "57  45 a",
      _ => "12345 abcdef",
    };

    Assert.That(Run(source, optimize: true), Is.EqualTo(expected));
    Assert.That(Run(source, optimize: false), Is.EqualTo(expected));
  }
}
