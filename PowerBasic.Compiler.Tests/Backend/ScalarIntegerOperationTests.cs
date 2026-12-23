using System.Diagnostics;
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
/// pb36's scalar integers, INT8 .. UINT64, in the operations whose answer used to depend on the
/// target or on a detour through a narrower or floating type: shifts and rotates by a run-time count,
/// FOR loops ending at the range edge, HEX$/OCT$/BIN$ at the value's own width, PRINT USING, BIT on
/// 64 bits, and the exact text of a 64-bit value in both directions. Every program runs on the 8086
/// (optimized and not), x86-32, x64 and the 6502; operands come from DATA, so nothing is settled at
/// compile time, and expected text is worked out with <see cref="BigInteger"/>.
/// </summary>
[TestFixture]
public sealed class ScalarIntegerOperationTests {

  private static readonly string[] Targets = ["8086", "8086-optimized", "x86-32", "x64", "6502"];

  private static readonly string[] Types = ["INT8", "INT16", "INT32", "INT64", "UINT8", "UINT16", "UINT32", "UINT64"];

  private static IEnumerable<TestCaseData> Each(string name, params string[] types)
    => from target in Targets
       from type in types
       select new TestCaseData(target, type).SetName($"{name}({target}, {type})");

  private static IEnumerable<TestCaseData> EachTarget(string name)
    => Targets.Select(target => new TestCaseData(target).SetName($"{name}({target})"));

  private static (int Bits, bool Signed) Shape(string type)
    => (int.Parse(type.TrimStart('U', 'I', 'N', 'T'), CultureInfo.InvariantCulture), !type.StartsWith('U'));

  private static BigInteger Wrap(BigInteger value, string type) {
    var (bits, signed) = Shape(type);
    var modulus = BigInteger.One << bits;
    var u = ((value % modulus) + modulus) % modulus;
    return signed && u >= modulus >> 1 ? u - modulus : u;
  }

  private static BigInteger Pattern(BigInteger value, string type) => ((value % (BigInteger.One << Shape(type).Bits)) + (BigInteger.One << Shape(type).Bits)) % (BigInteger.One << Shape(type).Bits);

  private static BigInteger Min(string type) => Shape(type).Signed ? -(BigInteger.One << (Shape(type).Bits - 1)) : BigInteger.Zero;

  private static BigInteger Max(string type) => Shape(type).Signed ? (BigInteger.One << (Shape(type).Bits - 1)) - 1 : (BigInteger.One << Shape(type).Bits) - 1;

  /// <summary>A number as PRINT writes it: a sign or a blank, the digits, and a blank.</summary>
  private static string N(BigInteger value)
    => (value.Sign < 0 ? "-" : " ") + BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture) + " ";

  private static string D(BigInteger value) => value.ToString(CultureInfo.InvariantCulture);

  /// <summary>
  /// The statements that put a DATA item into <c>name</c> of <paramref name="type"/>: a 64-bit target
  /// reads its digits exactly, a narrower one through a LONG (whose READ every target has).
  /// </summary>
  private static string ReadInto(string name, string type)
    => Shape(type).Bits == 64 ? $"READ {name}\n" : $"READ rd&: {name} = rd&\n";

  private static string Data(BigInteger value, string type)
    => Shape(type).Bits == 64 || value >= int.MinValue && value <= uint.MaxValue
      ? D(Shape(type).Bits == 64 ? value : value > int.MaxValue ? value - (BigInteger.One << 32) : value)
      : throw new ArgumentOutOfRangeException(nameof(value));

  /// <summary>Compiles for one target and runs the program, with an empty disk for its files.</summary>
  internal static string Run(string target, string source, Dialect dialect = Dialect.Pb36) {
    if (target.StartsWith("8086", StringComparison.Ordinal)) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = target.EndsWith("optimized", StringComparison.Ordinal) };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, maxSteps: 400_000_000);
      Assert.That(fault, Is.Null, cpu.Output);
      return cpu.Output;
    }
    var work = Directory.CreateTempSubdirectory("pbc-scalar-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, source);
      var stderr = new StringWriter();
      var code = Driver.Run(["--dialect", dialect == Dialect.Pb36 ? "pb36" : "pb35", "--platform", target, path], TextWriter.Null, stderr);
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
    => string.Join("\n", Vice.Normalize(text).ReplaceLineEndings("\n").Split('\n').Select(line => line.TrimEnd(' ')).Where(line => line.Length > 0));

  private static void Expect(string target, string source, string expected)
    => Assert.That(Lines(Run(target, source)), Is.EqualTo(Lines(expected)));

  // --- shifts and rotates by a run-time count ----------------------------------------------------

  private static readonly long[] _counts = [0, 1, 3, -1, 100];

  private static string ShiftProgram(string type, out string expected) {
    var (bits, signed) = Shape(type);
    var value = Wrap(BigInteger.Parse("B5C3A79E1D2F4E6B", NumberStyles.HexNumber), type);
    var counts = _counts.Concat([bits - 1, bits, bits + 1]).ToArray();
    var source = new StringBuilder($"DIM a AS {type}, r AS {type}, n AS INTEGER, k AS INTEGER\n");
    source.Append(ReadInto("a", type));
    source.Append($"FOR k = 1 TO {counts.Length}\n  READ n\n");
    source.Append("  r = a << n: PRINT r;: r = a >> n: PRINT r;: r = a >>> n: PRINT r;\n");
    source.Append("  r = a <<> n: PRINT r;: r = a <>> n: PRINT r;\n");
    source.Append("  r = a: SHIFT LEFT r, n: PRINT r;: r = a: SHIFT RIGHT r, n: PRINT r;\n");
    source.Append("  r = a: ROTATE LEFT r, n: PRINT r;: r = a: ROTATE RIGHT r, n: PRINT r\n");
    source.Append("NEXT\nEND\n");
    source.Append($"DATA {Data(value, type)}\nDATA {string.Join(", ", counts)}\n");

    var pattern = Pattern(value, type);
    var all = (BigInteger.One << bits) - 1;
    var lines = new StringBuilder();
    foreach (var n in counts) {
      var inRange = n >= 0 && n < bits;
      var left = inRange ? Wrap(pattern << (int)n, type) : BigInteger.Zero;
      var logical = inRange ? Wrap(pattern >> (int)n, type) : BigInteger.Zero;
      var arithmetic = signed ? (inRange ? value >> (int)n : (value.Sign < 0 ? -1 : 0)) : logical;
      var turn = (int)(((n % bits) + bits) % bits);
      var rotateLeft = Wrap(((pattern << turn) | (pattern >> (bits - turn))) & all, type);
      var rotateRight = Wrap(((pattern >> turn) | (pattern << (bits - turn))) & all, type);
      lines.Append(N(left) + N(arithmetic) + N(logical) + N(rotateLeft) + N(rotateRight)
        + N(left) + N(logical) + N(rotateLeft) + N(rotateRight) + "\n");
    }
    expected = lines.ToString();
    return source.ToString();
  }

  private static IEnumerable<TestCaseData> ShiftCases() => Each("Run_GivenARunTimeShiftCount_ThenEveryCountIsDefined", "INT16", "UINT64");

  private static IEnumerable<TestCaseData> ShiftSweep() => Each("Run_GivenARunTimeShiftCountOfEveryType_ThenEveryCountIsDefined", Types);

  /// <summary>
  /// A count of W or more shifts every bit out (0, or the sign fill for an arithmetic right shift),
  /// a negative count is out of range the same way, and a rotate turns by the count modulo W - the
  /// operators and the SHIFT/ROTATE statements alike.
  /// </summary>
  [TestCaseSource(nameof(ShiftCases))]
  public void Run_GivenARunTimeShiftCount_ThenEveryCountIsDefined(string target, string type) {
    var source = ShiftProgram(type, out var expected);
    Expect(target, source, expected);
  }

  [Category("Slow")]
  [TestCaseSource(nameof(ShiftSweep))]
  public void Run_GivenARunTimeShiftCountOfEveryType_ThenEveryCountIsDefined(string target, string type) {
    var source = ShiftProgram(type, out var expected);
    Expect(target, source, expected);
  }

  // --- FOR at the range edges ---------------------------------------------------------------------

  private static string ForProgram(string type, out string expected) {
    var signed = Shape(type).Signed;
    var source = new StringBuilder($"DIM i AS {type}, lo AS {type}, hi AS {type}, k AS INTEGER, st AS INTEGER\n");
    source.Append(ReadInto("lo", type)).Append(ReadInto("hi", type));
    // up to the maximum, down to the minimum, two at a time over the top
    source.Append("k = 0: FOR i = lo TO hi: k = k + 1: IF k > 10 THEN EXIT FOR\nNEXT: PRINT k;\n");
    source.Append(ReadInto("lo", type)).Append(ReadInto("hi", type));
    source.Append("k = 0: FOR i = hi TO lo STEP -1: k = k + 1: IF k > 10 THEN EXIT FOR\nNEXT: PRINT k;\n");
    source.Append(ReadInto("lo", type)).Append(ReadInto("hi", type));
    source.Append("k = 0: FOR i = lo TO hi STEP 2: k = k + 1: IF k > 10 THEN EXIT FOR\nNEXT: PRINT k;\n");
    // a counter that counts down to zero, by a constant and by a run-time STEP, and one going up
    source.Append("k = 0: FOR i = 2 TO 0 STEP -1: k = k + 1: IF k > 10 THEN EXIT FOR\nNEXT: PRINT k;\n");
    source.Append("READ st: k = 0: FOR i = 2 TO 0 STEP st: k = k + 1: IF k > 10 THEN EXIT FOR\nNEXT: PRINT k;\n");
    source.Append("READ st: k = 0: FOR i = 0 TO 5 STEP st: k = k + 1: IF k > 10 THEN EXIT FOR\nNEXT: PRINT k;\n");
    // the counter after an ordinary loop is one step past the limit, as it always was
    source.Append("FOR i = 1 TO 5: NEXT: PRINT i\nEND\n");
    var (max, min) = (Max(type), Min(type));
    source.Append($"DATA {Data(max - 2, type)}, {Data(max, type)}\n");
    source.Append($"DATA {Data(min, type)}, {Data(min + 2, type)}\n");
    source.Append($"DATA {Data(max - 3, type)}, {Data(max, type)}\n");
    source.Append("DATA -1, 2\n");
    expected = " 3  3  2  3  3  3  6 \n";
    _ = signed;
    return source.ToString();
  }

  private static IEnumerable<TestCaseData> ForCases() => Each("Run_GivenAForLoopAtTheRangeEdge_ThenItEndsThere", "INT8", "UINT16", "INT64");

  private static IEnumerable<TestCaseData> ForSweep() => Each("Run_GivenAForLoopAtTheRangeEdgeOfEveryType_ThenItEndsThere", Types);

  /// <summary>
  /// FOR max-2 TO max runs three times instead of wrapping to the minimum forever; so does
  /// min+2 TO min STEP -1, and max-3 TO max STEP 2 runs twice. An unsigned counter with STEP -1
  /// counts down (it ran zero times), a run-time STEP over one works in both directions, and the
  /// counter after FOR 1 TO 5 is 6.
  /// </summary>
  [TestCaseSource(nameof(ForCases))]
  public void Run_GivenAForLoopAtTheRangeEdge_ThenItEndsThere(string target, string type) {
    var source = ForProgram(type, out var expected);
    Expect(target, source, expected);
  }

  [Category("Slow")]
  [TestCaseSource(nameof(ForSweep))]
  public void Run_GivenAForLoopAtTheRangeEdgeOfEveryType_ThenItEndsThere(string target, string type) {
    var source = ForProgram(type, out var expected);
    Expect(target, source, expected);
  }

  private static IEnumerable<TestCaseData> NestedForCases()
    => from target in Targets
       from depth in new[] { 2, 3 }
       select new TestCaseData(target, depth).SetName($"Run_GivenNestedForLoopsToRunTimeLimits_ThenEachEndsAtItsEdge({target}, {depth})");

  /// <summary>
  /// Nested FOR loops to run-time limits, any of which may sit at INTEGER's top: every loop has a
  /// range-end copy, and an outer loop's copy holds the inner loop's copy too. Each loop runs twice,
  /// to its limit, whichever of them is at 32767.
  /// </summary>
  [TestCaseSource(nameof(NestedForCases))]
  public void Run_GivenNestedForLoopsToRunTimeLimits_ThenEachEndsAtItsEdge(string target, int depth) {
    long[][] sets = depth == 2
      ? [[32767, 5], [5, 32767], [32767, 32767], [7, 9]]
      : [[32767, 5, 5], [5, 32767, 5], [5, 5, 32767], [32767, 32767, 32767], [7, 8, 9]];
    var names = new[] { "i", "j", "k" }.Take(depth).ToArray();
    var limits = new[] { "a", "b", "d" }.Take(depth).ToArray();
    var source = new StringBuilder("DIM i AS INTEGER, j AS INTEGER, k AS INTEGER, a AS INTEGER, b AS INTEGER, d AS INTEGER\n");
    source.Append("DIM t AS INTEGER, c AS LONG, s AS LONG\n");
    source.Append($"FOR t = 1 TO {sets.Length}\n");
    source.Append($"  READ {string.Join(", ", limits)}\n  c = 0: s = 0\n");
    for (var level = 0; level < depth; ++level)
      source.Append($"  FOR {names[level]} = {limits[level]} - 1 TO {limits[level]}\n");
    source.Append($"    c = c + 1: s = s + {string.Join(" + ", names)}\n");
    for (var level = depth - 1; level >= 0; --level)
      source.Append($"  NEXT {names[level]}\n");
    source.Append("  PRINT c; s\nNEXT t\nEND\n");
    foreach (var set in sets)
      source.Append($"DATA {string.Join(", ", set)}\n");

    var trips = 1L << depth;   // two passes per level
    var expected = string.Concat(sets.Select(set =>
      N(trips) + N(set.Sum(limit => trips / 2 * (2 * limit - 1))) + "\n"));
    Expect(target, source.ToString(), expected);
  }

  /// <summary>pb35 keeps PBC 3.5's loop: a BYTE counter to 255 wraps, as the genuine compiler's does.</summary>
  [Test]
  public void Run_GivenAPb35ByteLoopToItsMaximum_ThenItStillWraps() {
    const string source = "DIM b AS BYTE, k AS INTEGER\nk = 0\nFOR b = 254 TO 255\nk = k + 1\nIF k > 5 THEN EXIT FOR\nNEXT\nPRINT k\nEND\n";
    Assert.That(Lines(Run("8086", source, Dialect.Pb35)), Is.EqualTo(" 6"));
  }

  // --- HEX$ / OCT$ / BIN$ at the value's own width -------------------------------------------------

  private static string Radix(BigInteger pattern, int bitsPerDigit) {
    if (pattern.IsZero)
      return "0";
    var text = new StringBuilder();
    var mask = (1 << bitsPerDigit) - 1;
    for (var v = pattern; !v.IsZero; v >>= bitsPerDigit)
      text.Insert(0, "0123456789ABCDEF"[(int)(v & mask)]);
    return text.ToString();
  }

  private static string RadixProgram(string type, out string expected) {
    var bits = Shape(type).Bits;
    BigInteger[] values = [Wrap(-1, type), Wrap(Min(type), type), Wrap(BigInteger.Parse("0B5C3A79E1D2F4E6B", NumberStyles.HexNumber), type), 5];
    var source = new StringBuilder($"DIM a AS {type}\n");
    var lines = new StringBuilder();
    foreach (var value in values) {
      source.Append(ReadInto("a", type)).Append("PRINT HEX$(a); \" \"; OCT$(a); \" \"; BIN$(a); \" \"; HEX$(a, 4)\n");
      var pattern = Pattern(value, type);
      // a 32-bit value keeps PB 3.5's text: one whose top 17 bits are all set shows its low 16
      if (bits == 32 && pattern >> 15 == 0x1FFFF)
        pattern &= 0xFFFF;
      var hex = Radix(pattern, 4);
      lines.Append($"{hex} {Radix(pattern, 3)} {Radix(pattern, 1)} {hex.PadLeft(4, '0')}\n");
    }
    source.Append("END\nDATA ").Append(string.Join(", ", values.Select(v => Data(v, type)))).Append('\n');
    expected = lines.ToString();
    return source.ToString();
  }

  private static IEnumerable<TestCaseData> RadixCases() => Each("Run_GivenHexOctBinOfAValue_ThenTheDigitsAreItsOwnWidth", "INT8", "INT32", "UINT32", "INT64", "UINT64");

  private static IEnumerable<TestCaseData> RadixSweep() => Each("Run_GivenHexOctBinOfEveryType_ThenTheDigitsAreItsOwnWidth", Types);

  /// <summary>
  /// The two's-complement pattern of the value's own W bits: an INT8 -1 is FF (not FFFF), a QUAD keeps
  /// its top half, and a QWORD shows all 64 bits. A LONG or DWORD keeps PB 3.5's text, so -1 is FFFF.
  /// </summary>
  [TestCaseSource(nameof(RadixCases))]
  public void Run_GivenHexOctBinOfAValue_ThenTheDigitsAreItsOwnWidth(string target, string type) {
    var source = RadixProgram(type, out var expected);
    Expect(target, source, expected);
  }

  [Category("Slow")]
  [TestCaseSource(nameof(RadixSweep))]
  public void Run_GivenHexOctBinOfEveryType_ThenTheDigitsAreItsOwnWidth(string target, string type) {
    var source = RadixProgram(type, out var expected);
    Expect(target, source, expected);
  }

  private static IEnumerable<TestCaseData> WideRadixCases() => EachTarget("Run_GivenHexOfAWideValue_ThenEveryWordShows");

  /// <summary>A wide value is no longer declined: HEX$ of INT128 -1 is 32 F's and OCT$ of 2^100 a 2 and 33 zeros.</summary>
  [TestCaseSource(nameof(WideRadixCases))]
  public void Run_GivenHexOfAWideValue_ThenEveryWordShows(string target) {
    const string source = "DIM w AS INT128, u AS UINT256\nREAD w, u\nPRINT HEX$(w)\nPRINT OCT$(u)\nPRINT BIN$(u >> 99, 8)\nEND\nDATA -1, 1267650600228229401496703205376\n";
    Expect(target, source, new string('F', 32) + "\n2" + new string('0', 33) + "\n00000010\n");
  }

  // --- PRINT USING -----------------------------------------------------------------------------------

  /// <summary>The runtime's numeric field: right-aligned in the mask's width, a minus sign, commas, the decimals.</summary>
  private static string Using(string mask, BigInteger value) {
    var width = mask.Length;
    var group = mask.Contains(',');
    var point = mask.IndexOf('.');
    var decimals = point < 0 ? 0 : mask.Length - point - 1;
    var digits = D(BigInteger.Abs(value));
    if (group)
      for (var at = digits.Length - 3; at > 0; at -= 3)
        digits = digits.Insert(at, ",");
    var text = (value.Sign < 0 ? "-" : "") + digits + (decimals > 0 ? "." + new string('0', decimals) : "");
    return text.PadLeft(width);
  }

  private static IEnumerable<TestCaseData> UsingCases() => EachTarget("Run_GivenPrintUsingOfLargeIntegers_ThenEveryDigitShows");

  /// <summary>
  /// A DWORD of 2^32-1 (it printed -1), the QUAD extremes and a QWORD of 2^64-1 (they printed 0)
  /// and an INT128 render every digit, with commas and decimals as the mask asks.
  /// </summary>
  [TestCaseSource(nameof(UsingCases))]
  public void Run_GivenPrintUsingOfLargeIntegers_ThenEveryDigitShows(string target) {
    const string wideMask = "##########################";
    const string groupMask = "###,###,###,###,###,###,###.##";
    var (dword, qmin, qmax, qword) = (BigInteger.Parse("4294967295"), -(BigInteger.One << 63), (BigInteger.One << 63) - 1, (BigInteger.One << 64) - 1);
    var int128 = -(BigInteger.One << 100) + 7;
    var source = $"""
      DIM d AS DWORD, q AS QUAD, r AS QUAD, u AS QWORD, w AS INT128, m AS STRING
      READ rd&: d = rd&: READ q, r, u, w
      PRINT USING "{wideMask}"; d
      PRINT USING "{wideMask}"; q
      PRINT USING "{groupMask}"; r
      PRINT USING "{wideMask}"; u
      PRINT USING "{groupMask}"; d
      PRINT USING "##################################"; w
      m = "{wideMask}"
      PRINT USING m; u
      END
      DATA -1, {D(qmin)}, {D(qmax)}, {D(qword)}, {D(int128)}
      """;
    var expected = string.Join("\n", Using(wideMask, dword), Using(wideMask, qmin), Using(groupMask, qmax),
      Using(wideMask, qword), Using(groupMask, dword), Using("##################################", int128), Using(wideMask, qword)) + "\n";
    Assert.That(Run(target, source).Replace("\r\n", "\n").Split('\n').Select(line => Vice.Normalize(line).TrimEnd()).Where(line => line.Length > 0),
      Is.EqualTo(expected.Split('\n').Where(line => line.Length > 0).Select(line => line.TrimEnd())));
  }

  // --- BIT on 64 bits ---------------------------------------------------------------------------------

  private static IEnumerable<TestCaseData> BitCases() => Each("Run_GivenBitOfA64BitValue_ThenBit63IsReachable", "INT64", "UINT64");

  /// <summary>BIT() reads bits 32..63 (it read the LONG the value was cut to) and BIT SET/RESET/TOGGLE write them (they were refused).</summary>
  [TestCaseSource(nameof(BitCases))]
  public void Run_GivenBitOfA64BitValue_ThenBit63IsReachable(string target, string type) {
    var value = Wrap(BigInteger.Parse("0B5C3A79E1D2F4E6B", NumberStyles.HexNumber), type);
    var source = $"""
      DIM q AS {type}, n AS INTEGER
      READ q
      FOR n = 60 TO 64: PRINT BIT(q, n);: NEXT: PRINT BIT(q, 0); BIT(q, 33); BIT(q, -1)
      READ n: BIT TOGGLE q, n: PRINT q
      READ n: BIT RESET q, n: PRINT q
      READ n: BIT SET q, n: PRINT q
      READ n: BIT SET q, n: PRINT q
      END
      DATA {D(value)}, 63, 0, 40, 64
      """;
    var pattern = Pattern(value, type);
    var bits = new StringBuilder();
    foreach (var n in new[] { 60, 61, 62, 63, 64 })
      bits.Append(N(n < 64 ? (pattern >> n) & 1 : 0));
    bits.Append(N(pattern & 1)).Append(N((pattern >> 33) & 1)).Append(N(0)).Append('\n');
    var toggled = pattern ^ (BigInteger.One << 63);
    var reset = toggled & ~BigInteger.One;
    var set = reset | (BigInteger.One << 40);
    bits.Append(N(Wrap(toggled, type))).Append('\n').Append(N(Wrap(reset, type))).Append('\n')
      .Append(N(Wrap(set, type))).Append('\n').Append(N(Wrap(set, type))).Append('\n');
    Expect(target, source, bits.ToString());
  }

  // --- exact 64-bit text ------------------------------------------------------------------------------

  private static IEnumerable<TestCaseData> TextCases() => EachTarget("Run_GivenQuadAndQwordText_ThenEveryDigitRoundTrips");

  /// <summary>
  /// PRINT, STR$, WRITE and PRINT # of the QUAD extremes write all 19 digits (they wrote
  /// 9.22337203685478E+18), INPUT # reads back what was written, and VAL into a 64-bit target keeps
  /// every digit, reads an &amp;H pattern, and still rounds a real number.
  /// </summary>
  [TestCaseSource(nameof(TextCases))]
  public void Run_GivenQuadAndQwordText_ThenEveryDigitRoundTrips(string target) {
    var (qmin, qmax, qword) = (-(BigInteger.One << 63), (BigInteger.One << 63) - 1, (BigInteger.One << 64) - 2);
    var source = $"""
      DIM q AS QUAD, r AS QUAD, u AS QWORD, v AS QWORD, s AS STRING
      READ q, r, u
      PRINT q; r; u
      PRINT STR$(q); STR$(r)
      WRITE q, u
      OPEN "N.TXT" FOR OUTPUT AS #1
      PRINT #1, r
      WRITE #1, q, u
      CLOSE #1
      OPEN "N.TXT" FOR INPUT AS #1
      INPUT #1, q
      INPUT #1, r, v
      CLOSE #1
      PRINT q; r; v
      s = STR$(u - 1): v = VAL(s): PRINT v
      s = "&HFFFFFFFFFFFFFFFE": q = VAL(s): PRINT q
      s = "  -1234567890123456789xyz": q = VAL(s): PRINT q
      s = "2.5E3": q = VAL(s): PRINT q
      END
      DATA {D(qmin)}, {D(qmax)}, {D(qword)}
      """;
    var expected = $"""
      {N(qmin)}{N(qmax)}{N(qword)}
      {D(qmin)} {D(qmax)}
      {D(qmin)},{D(qword)}
      {N(qmax)}{N(qmin)}{N(qword)}
      {N(qword - 1)}
      -2
      -1234567890123456789
       2500
      """;
    Expect(target, source, expected);
  }

  /// <summary>pb35 keeps PBC 3.5's QUAD text: the DOUBLE formatter's fifteen digits and exponent.</summary>
  [Test]
  public void Run_GivenAPb35QuadPrint_ThenItKeepsTheDoubleFormatter() {
    const string source = "DIM q AS QUAD\nq = 9223372036854775807&&\nPRINT q\nEND\n";
    Assert.That(Lines(Run("x86-32", source, Dialect.Pb35)), Is.EqualTo(" 9.22337203685478E+18"));
  }
}
