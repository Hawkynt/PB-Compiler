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
/// pb36's bit intrinsics (POPCNT, ZEROCNT, LZCNT, TZCNT, LOCNT, TOCNT, PDEP, PEXT, BSWAP, BITREV,
/// SHUFFLE, the sized converters and the MKx$/CVx forms) on every integer type from INT8 to UINT512,
/// on the 8086 (<see cref="Cpu8086"/>, which must execute no post-8086 instruction), x86-32, x64 and
/// the 6502, each with the optimizer off and on, and through <c>--emit-basic</c> recompiled as pb35.
/// Every answer is held to <see cref="BigInteger"/> at the argument's own width; the operands are
/// assembled at run time from DATA words, so nothing is settled at compile time.
/// </summary>
[TestFixture]
public sealed class BitIntrinsicTests {

  internal sealed record IntType(string Name, int Bits, bool Signed) {
    public override string ToString() => this.Name;
  }

  internal static readonly IntType[] Types = [
    new("INT8", 8, true), new("INT16", 16, true), new("INT32", 32, true), new("INT64", 64, true),
    new("INT128", 128, true), new("INT256", 256, true), new("INT512", 512, true),
    new("UINT8", 8, false), new("UINT16", 16, false), new("UINT32", 32, false), new("UINT64", 64, false),
    new("UINT128", 128, false), new("UINT256", 256, false), new("UINT512", 512, false),
  ];

  internal static readonly string[] Targets = [
    "8086", "8086-optimized", "x86-32", "x86-32-optimized", "x64", "x64-optimized", "6502", "6502-optimized",
    "emit-basic", "emit-basic-optimized",
  ];

  // ---- the reference ---------------------------------------------------------------------------

  private static BigInteger Mask(int bits) => (BigInteger.One << bits) - 1;
  private static BigInteger Pattern(BigInteger v, int bits) => v & Mask(bits);

  private static BigInteger Signed(BigInteger pattern, IntType t)
    => t.Signed && pattern >= BigInteger.One << (t.Bits - 1) ? pattern - (BigInteger.One << t.Bits) : pattern;

  private static bool Bit(BigInteger v, int i) => !(v >> i & 1).IsZero;

  internal static int PopCount(BigInteger u, int bits) => Enumerable.Range(0, bits).Count(i => Bit(u, i));

  internal static int Leading(BigInteger u, int bits) {
    var n = 0;
    for (var i = bits - 1; i >= 0 && !Bit(u, i); --i)
      ++n;
    return n;
  }

  internal static int Trailing(BigInteger u, int bits) {
    var n = 0;
    for (var i = 0; i < bits && !Bit(u, i); ++i)
      ++n;
    return n;
  }

  internal static BigInteger Deposit(BigInteger s, BigInteger m, int bits) {
    BigInteger r = 0;
    var j = 0;
    for (var i = 0; i < bits; ++i)
      if (Bit(m, i)) {
        if (Bit(s, j))
          r |= BigInteger.One << i;
        ++j;
      }
    return r;
  }

  internal static BigInteger Extract(BigInteger s, BigInteger m, int bits) {
    BigInteger r = 0;
    var j = 0;
    for (var i = 0; i < bits; ++i)
      if (Bit(m, i)) {
        if (Bit(s, i))
          r |= BigInteger.One << j;
        ++j;
      }
    return r;
  }

  private static int ByteAt(BigInteger u, int i) => (int)(u >> (8 * i) & 0xFF);

  internal static BigInteger ByteSwap(BigInteger u, int bits) {
    BigInteger r = 0;
    for (var i = 0; i < bits / 8; ++i)
      r |= new BigInteger(ByteAt(u, i)) << (8 * (bits / 8 - 1 - i));
    return r;
  }

  internal static BigInteger Reverse(BigInteger u, int bits) {
    BigInteger r = 0;
    for (var i = 0; i < bits; ++i)
      if (Bit(u, i))
        r |= BigInteger.One << (bits - 1 - i);
    return r;
  }

  internal static BigInteger Shuffle(BigInteger u, BigInteger sel, int bits) {
    BigInteger r = 0;
    var bytes = bits / 8;
    for (var i = 0; i < bytes; ++i) {
      var c = ByteAt(sel, i);
      if ((c & 0x80) == 0)
        r |= new BigInteger(ByteAt(u, c & (bytes - 1))) << (8 * i);
    }
    return r;
  }

  /// <summary>A number as PRINT writes it: a sign or a space, the digits, a space.</summary>
  private static string N(BigInteger v) => (v.Sign < 0 ? "-" : " ") + BigInteger.Abs(v).ToString(CultureInfo.InvariantCulture) + " ";

  // ---- the values --------------------------------------------------------------------------------

  private static readonly int[] SingleBits = [0, 7, 8, 15, 16, 31, 32, 63, 64, 127, 128, 255, 256, 511];

  /// <summary>0, 1, all ones (-1 or the maximum), the minimum's pattern, single bits, three fixed random patterns.</summary>
  internal static List<BigInteger> Values(IntType t, int? limit = null) {
    var values = new List<BigInteger> { 0, 1, Mask(t.Bits), BigInteger.One << (t.Bits - 1) };
    foreach (var bit in SingleBits.Where(b => b < t.Bits))
      values.Add(BigInteger.One << bit);
    var random = new Random(t.Bits * 31 + (t.Signed ? 7 : 0));
    for (var k = 0; k < 3; ++k) {
      var bytes = new byte[t.Bits / 8 + 1];
      random.NextBytes(bytes);
      bytes[^1] = 0;
      values.Add(new BigInteger(bytes));
    }
    var distinct = values.Distinct().ToList();
    return limit is { } n ? distinct.Take(n).ToList() : distinct;
  }

  /// <summary>The second operand of row i (the mask, the selector): another value of the table.</summary>
  private static BigInteger Partner(IReadOnlyList<BigInteger> values, int i) => values[(i * 5 + 3) % values.Count];

  // ---- the program -------------------------------------------------------------------------------

  /// <summary>
  /// One program per type: every row reads a value v and a partner m as 16-bit words (high word first)
  /// into a UINT512, narrows them into the type, and prints every function of them, one per line.
  /// </summary>
  internal static (string Source, string Expected) TableProgram(IntType t, IReadOnlyList<BigInteger> values) {
    var words = Math.Max(1, t.Bits / 16);
    var source = new StringBuilder();
    source.Append($"DIM u AS UINT512, v AS {t.Name}, m AS {t.Name}, n AS INTEGER, i AS INTEGER, k AS INTEGER, w AS LONG\n");
    source.Append("READ n\n");
    source.Append("FOR i = 1 TO n\n");
    source.Append($"  u = 0\n  FOR k = 1 TO {words}\n    READ w\n    u = (u << 16) OR w\n  NEXT\n  v = u\n");
    source.Append($"  u = 0\n  FOR k = 1 TO {words}\n    READ w\n    u = (u << 16) OR w\n  NEXT\n  m = u\n");
    foreach (var f in (string[])["POPCNT(v)", "ZEROCNT(v)", "LZCNT(v)", "TZCNT(v)", "LOCNT(v)", "TOCNT(v)",
                 "PDEP(v, m)", "PEXT(v, m)", "BSWAP(v)", "BITREV(v)", "SHUFFLE(v, m)"])
      source.Append($"  PRINT {f}\n");
    source.Append($"  PRINT LEN(MKBITS$(v)); ASC(MKBITS$(v)); (CVBITS({t.Name}, MKBITS$(v)) = v)\n");
    source.Append("NEXT\n");

    var expected = new StringBuilder();
    var data = new List<string> { values.Count.ToString(CultureInfo.InvariantCulture) };
    var bits = t.Bits;
    for (var i = 0; i < values.Count; ++i) {
      var v = Pattern(values[i], bits);
      var m = Pattern(Partner(values, i), bits);
      foreach (var operand in (BigInteger[])[v, m])
        for (var k = words - 1; k >= 0; --k)
          data.Add(((int)(operand >> (16 * k) & 0xFFFF)).ToString(CultureInfo.InvariantCulture));
      var inverted = v ^ Mask(bits);
      foreach (var count in (int[])[PopCount(v, bits), bits - PopCount(v, bits), Leading(v, bits), Trailing(v, bits),
                   Leading(inverted, bits), Trailing(inverted, bits)])
        expected.Append(N(count)).Append('\n');
      foreach (var pattern in (BigInteger[])[Deposit(v, m, bits), Extract(v, m, bits), ByteSwap(v, bits), Reverse(v, bits),
                   Shuffle(v, m, bits)])
        expected.Append(N(Signed(pattern, t))).Append('\n');
      expected.Append(N(bits / 8)).Append(N(ByteAt(v, 0))).Append("-1\n");
    }
    for (var start = 0; start < data.Count; start += 12)
      source.Append("DATA ").Append(string.Join(", ", data.Skip(start).Take(12))).Append('\n');
    return (source.ToString(), expected.ToString());
  }

  // ---- running -----------------------------------------------------------------------------------

  private static string Lines(string text)
    => string.Join("\n", Vice.Normalize(text).Replace("\r\n", "\n").Split('\n').Select(line => line.TrimEnd(' ')).Where(line => line.Length > 0));

  private static string OnThe8086(string source, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var cpu = Cpu8086.Run(image, maxSteps: 2_000_000_000);
    Assert.That(cpu.Post8086Instructions, Is.Zero,
      $"the 8086 image executed an instruction the 8086 does not have, first at {cpu.FirstPost8086Instruction}");
    return cpu.Output;
  }

  /// <summary>A flat target (x86-32, x64, 6502) through the driver, with the optimizer as asked.</summary>
  internal static string OnFlat(string platform, string source, bool optimize, Action<byte[]>? inspect = null) {
    var work = Directory.CreateTempSubdirectory("pbc-bits-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, source);
      var stderr = new StringWriter();
      var code = Driver.Run(["--dialect", "pb36", optimize ? "--optimize" : "--no-optimize", "--platform", platform, path],
        TextWriter.Null, stderr);
      Assert.That(code, Is.Zero, stderr.ToString());
      if (platform == "6502") {
        var result = Cpu6502.RunC64Program(File.ReadAllBytes(Path.ChangeExtension(path, ".PRG")), maxSteps: 3_000_000_000);
        Assert.That(result.Returned, Is.True, "the program returns to BASIC");
        return result.Output;
      }
      var executable = Path.ChangeExtension(path, null);
      inspect?.Invoke(File.ReadAllBytes(executable));
      Assume.That(OperatingSystem.IsLinux(), "the executables are Linux programs");
      using var process = Process.Start(new ProcessStartInfo(executable) {
        RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = work.FullName,
      })!;
      var output = process.StandardOutput.ReadToEnd();
      process.WaitForExit();
      return output;
    } finally {
      work.Delete(recursive: true);
    }
  }

  /// <summary>pb36 source -> --emit-basic -> pb35 -> Cpu8086; the lifted text must have no unsupported marker.</summary>
  internal static string Lifted(string source, bool optimize) {
    var dir = Directory.CreateTempSubdirectory("pbc-bits-lift-");
    try {
      var original = Path.Combine(dir.FullName, "T.BAS");
      File.WriteAllText(original, source.ReplaceLineEndings("\r\n"), Encoding.Latin1);
      var lifted = Path.Combine(dir.FullName, "L.BAS");
      var stderr = new StringWriter();
      var code = Driver.Run(["--dialect", "pb36", optimize ? "--optimize" : "--no-optimize", "--emit-basic", "-o", lifted, original],
        TextWriter.Null, stderr);
      Assert.That(code, Is.Zero, $"--emit-basic: {stderr}");
      var text = File.ReadAllText(lifted, Encoding.Latin1);
      Assert.That(text, Does.Not.Contain("[unsupported"), text);
      var exe = Path.Combine(dir.FullName, "L.EXE");
      stderr = new StringWriter();
      code = Driver.Run(["--dialect", "pb35", "-o", exe, lifted], TextWriter.Null, stderr);
      Assert.That(code, Is.Zero, $"pb35 compile of the lifted program:\n{text}\n{stderr}");
      return Cpu8086.Run(File.ReadAllBytes(exe), maxSteps: 2_000_000_000).Output;
    } finally {
      dir.Delete(recursive: true);
    }
  }

  internal static string RunOn(string target, string source) => target switch {
    "8086" => OnThe8086(source, optimize: false),
    "8086-optimized" => OnThe8086(source, optimize: true),
    "emit-basic" => Lifted(source, optimize: false),
    "emit-basic-optimized" => Lifted(source, optimize: true),
    _ when target.EndsWith("-optimized", StringComparison.Ordinal) => OnFlat(target[..^"-optimized".Length], source, optimize: true),
    _ => OnFlat(target, source, optimize: false),
  };

  // ---- the table ---------------------------------------------------------------------------------

  private static IEnumerable<TestCaseData> Sweep()
    => from target in Targets
       from type in Types
       select new TestCaseData(target, type.Name).SetName($"Run_GivenEveryBitIntrinsic_ThenEachAnswerIsBigIntegers({target}, {type.Name})");

  /// <summary>Every function x 14 types x every target x both optimizer modes, on the full value table.</summary>
  [TestCaseSource(nameof(Sweep))]
  [Category("Slow")]
  public void Run_GivenEveryBitIntrinsic_ThenEachAnswerIsBigIntegers(string target, string type) {
    var t = Types.Single(x => x.Name == type);
    var (source, expected) = TableProgram(t, Values(t));
    Assert.That(Lines(RunOn(target, source)), Is.EqualTo(Lines(expected)), source);
  }

  private static IEnumerable<TestCaseData> Representative()
    => from pair in (string[][])[
         ["8086", "INT8"], ["8086-optimized", "UINT64"], ["8086", "INT128"], ["8086-optimized", "UINT16"],
         ["x86-32", "INT64"], ["x86-32-optimized", "UINT32"], ["x64", "INT512"], ["x64-optimized", "INT8"],
         ["6502", "UINT8"], ["6502-optimized", "INT32"], ["6502-optimized", "UINT128"],
         ["emit-basic", "INT8"], ["emit-basic-optimized", "UINT64"], ["emit-basic", "INT128"], ["emit-basic-optimized", "INT32"],
       ]
       select new TestCaseData(pair[0], pair[1]).SetName($"Run_GivenARepresentativeBitIntrinsicTable_ThenEachAnswerIsBigIntegers({pair[0]}, {pair[1]})");

  /// <summary>A representative slice of the sweep - every target, both modes, narrow, 64-bit and wide - on the first values.</summary>
  [TestCaseSource(nameof(Representative))]
  public void Run_GivenARepresentativeBitIntrinsicTable_ThenEachAnswerIsBigIntegers(string target, string type) {
    var t = Types.Single(x => x.Name == type);
    var all = Values(t);
    // 0, 1, all ones, the minimum, and one random pattern
    var values = all.Take(4).Append(all[^1]).ToList();
    var (source, expected) = TableProgram(t, values);
    Assert.That(Lines(RunOn(target, source)), Is.EqualTo(Lines(expected)), source);
  }

  // ---- converters and string forms ---------------------------------------------------------------

  private const string ConversionSource = """
    DIM u AS UINT512, q AS INT64, s AS INT8, r AS DOUBLE, t$, k AS INTEGER, w AS LONG
    u = 0
    FOR k = 1 TO 6
      READ w
      u = (u << 16) OR w
    NEXT
    READ q, s, r
    PRINT CINT8(u); CQWD(u); CINT128(u)
    PRINT CINT256(u); CUINT128(u)
    PRINT CINT512(s); CUINT256(s); CUINT512(q)
    PRINT CINT8(r); CQWD(q); CINT8(q); CINT128(r); CQWD(s)
    PRINT CINT8(2.5); CINT8(-129.5); CQWD(-1)
    t$ = MKQ$(q)
    PRINT LEN(t$); CVQ(t$); CVQ(MKQ$(r))
    t$ = MKQWD$(q)
    PRINT LEN(t$); CVQWD(t$); ASC(t$)
    PRINT CVBITS(INT16, "AB"); CVBITS(UINT32, "A"); CVBITS(INT8, CHR$(200)); CVBITS(UINT128, MKBITS$(u))
    PRINT LEN(MKBITS$(s)); LEN(MKBITS$(u)); LEN(MKBITS$(CINT512(1)))
    DATA 43981, 4660, 65535, 32768, 4097, 33022
    DATA -81985529216486896, -3, -300.5
    """;

  private static string ConversionExpected() {
    BigInteger u = 0;
    foreach (var w in (int[])[43981, 4660, 65535, 32768, 4097, 33022])
      u = u << 16 | w;
    BigInteger q = -81985529216486896, s = -3;
    static BigInteger W(BigInteger v, int bits, bool signed) => Signed(Pattern(v, bits), new IntType("", bits, signed));
    var e = new StringBuilder();
    e.Append(N(W(u, 8, true))).Append(N(W(u, 64, false))).Append(N(W(u, 128, true))).Append('\n');
    e.Append(N(W(u, 256, true))).Append(N(W(u, 128, false))).Append('\n');
    e.Append(N(W(s, 512, true))).Append(N(W(s, 256, false))).Append(N(W(q, 512, false))).Append('\n');
    // -300.5 rounds half to even to -300, which wraps to the INT8 -44
    e.Append(N(W(-300, 8, true))).Append(N(W(q, 64, false))).Append(N(W(q, 8, true))).Append(N(-300)).Append(N(W(s, 64, false))).Append('\n');
    e.Append(N(2)).Append(N(W(-130, 8, true))).Append(N(W(-1, 64, false))).Append('\n');
    e.Append(N(8)).Append(N(q)).Append(N(-300)).Append('\n');
    e.Append(N(8)).Append(N(W(q, 64, false))).Append(N(ByteAt(Pattern(q, 64), 0))).Append('\n');
    e.Append(N('A' + 'B' * 256)).Append(N('A')).Append(N(200 - 256)).Append(N(W(u, 128, false))).Append('\n');
    e.Append(N(1)).Append(N(64)).Append(N(64)).Append('\n');
    return e.ToString();
  }

  [TestCase("8086")]
  [TestCase("8086-optimized")]
  [TestCase("x86-32")]
  [TestCase("x64-optimized")]
  [TestCase("6502")]
  [TestCase("6502-optimized")]
  [TestCase("emit-basic")]
  [TestCase("emit-basic-optimized")]
  public void Run_GivenTheSizedConvertersAndStringForms_ThenTheyWrapAndRoundTrip(string target)
    => Assert.That(Lines(RunOn(target, ConversionSource)), Is.EqualTo(Lines(ConversionExpected())));

  // ---- native instructions on x86-32 and x64 ------------------------------------------------------

  private static int Count(byte[] image, Func<byte[], int, bool> at) {
    var n = 0;
    for (var i = 0; i + 4 < image.Length; ++i)
      if (at(image, i))
        ++n;
    return n;
  }

  private static bool Popcnt(byte[] b, int i) => b[i] == 0xF3 && (b[i + 1] == 0x0F && b[i + 2] == 0xB8 || b[i + 1] == 0x48 && b[i + 2] == 0x0F && b[i + 3] == 0xB8);
  private static bool Lzcnt(byte[] b, int i) => b[i] == 0xF3 && (b[i + 1] == 0x0F && b[i + 2] == 0xBD || b[i + 1] == 0x48 && b[i + 2] == 0x0F && b[i + 3] == 0xBD);
  private static bool ParallelBits(byte[] b, int i) => b[i] == 0xC4 && b[i + 1] == 0xE2 && b[i + 3] == 0xF5;

  /// <summary>
  /// With $CPU granting POPCNT, BMI1 and BMI2, the counts, PDEP and PEXT of a 32- or 64-bit value are the
  /// instructions themselves - and answer exactly what the portable helpers answer. Without the
  /// feature, or with $ISA ... EMULATE, not one of those encodings is in the image.
  /// </summary>
  [TestCase("x64", "INT64", "$CPU P6 POPCNT BMI BMI2", true)]
  [TestCase("x86-32", "UINT32", "$CPU P6 POPCNT BMI BMI2", true)]
  [TestCase("x64", "UINT32", "", false)]
  [TestCase("x64", "INT64", "$CPU P6 POPCNT BMI BMI2\n$ISA POPCNT EMULATE\n$ISA BMI EMULATE\n$ISA BMI2 EMULATE", false)]
  public void Native_GivenTheCpuFeatures_ThenTheInstructionsAreUsedOnlyWhenGranted(string platform, string type, string directives, bool native) {
    var t = Types.Single(x => x.Name == type);
    var (source, expected) = TableProgram(t, Values(t, limit: 8));
    source = directives + "\n" + source;
    byte[]? image = null;
    var output = OnFlat(platform, source, optimize: true, bytes => image = bytes);
    Assert.That(Lines(output), Is.EqualTo(Lines(expected)));
    Assert.That(image, Is.Not.Null);
    var counts = (Count(image!, Popcnt), Count(image!, Lzcnt), Count(image!, ParallelBits));
    if (native)
      Assert.That(new[] { counts.Item1, counts.Item2, counts.Item3 }, Has.All.GreaterThan(0), $"POPCNT, LZCNT, PDEP/PEXT: {counts}");
    else
      Assert.That(counts, Is.EqualTo((0, 0, 0)));
  }

  [Test]
  public void Native_GivenIsaErrorOnATargetWithoutTheFeature_ThenTheBuildIsRefused() {
    var work = Directory.CreateTempSubdirectory("pbc-bits-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, "$ISA POPCNT ERROR\nDIM d AS LONG\nREAD d\nPRINT POPCNT(d)\nDATA 7\n");
      var stderr = new StringWriter();
      var code = Driver.Run(["--dialect", "pb36", "--platform", "x64", path], TextWriter.Null, stderr);
      Assert.That(code, Is.Not.Zero);
      Assert.That(stderr.ToString(), Does.Contain("POPCNT"));
    } finally {
      work.Delete(recursive: true);
    }
  }

  // ---- the gate, and the names a program may already use -----------------------------------------

  private static IReadOnlyList<string> BindErrors(string source, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    return model.Errors.Select(e => e.ToString()).ToList();
  }

  [TestCase("PRINT POPCNT(x&)")]
  [TestCase("PRINT PDEP(x&, 3)")]
  [TestCase("PRINT CINT8(x&)")]
  [TestCase("PRINT MKQWD$(x&)")]
  [TestCase("PRINT CVBITS(INT8, \"A\")")]
  public void Pb35_GivenABitIntrinsic_ThenTheErrorNamesThePb36Gate(string line) {
    var errors = BindErrors(line, Dialect.Pb35);
    Assert.That(errors, Has.Some.Contains("bit intrinsics").And.Contains("requires PowerBASIC 3.6"));
  }

  [TestCase("PRINT POPCNT(1.5)", "POPCNT expects an integer argument")]
  [TestCase("PRINT PDEP(\"a\", 3)", "PDEP expects an integer argument")]
  [TestCase("PRINT CVBITS(SINGLE, \"A\")", "CVBITS expects an integer type name")]
  [TestCase("PRINT CVQ(5)", "CVQ expects a string argument")]
  public void Pb36_GivenAnArgumentWithNoWidth_ThenItIsACompileError(string line, string message)
    => Assert.That(BindErrors(line, Dialect.Pb36), Has.Some.Contains(message));

  private const string UserProcedures = """
    FUNCTION POPCNT(BYVAL x AS LONG) AS LONG
      POPCNT = x * 10
    END FUNCTION
    FUNCTION MKQWD$(BYVAL x AS INTEGER)
      MKQWD$ = "mine"
    END FUNCTION
    SUB BSWAP(BYVAL x AS INTEGER)
      PRINT "swap"; x
    END SUB
    PRINT POPCNT(7); MKQWD$(1)
    CALL BSWAP(3)
    """;

  private const string MicrosoftUserProcedures = """
    PRINT POPCNT&(7); MKQ$(1)
    CALL BSWAP(3)
    END
    FUNCTION POPCNT& (x AS LONG)
      POPCNT& = x * 10
    END FUNCTION
    FUNCTION MKQ$ (x AS INTEGER)
      MKQ$ = "mine"
    END FUNCTION
    SUB BSWAP (x AS INTEGER)
      PRINT "swap"; x
    END SUB
    """;

  /// <summary>A program's own FUNCTION or SUB with an intrinsic's name keeps its meaning in every dialect.</summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  [TestCase(Dialect.Pb32)]
  [TestCase(Dialect.Qb45)]
  public void GivenAUserProcedureNamedLikeABitIntrinsic_ThenTheProcedureIsCalled(Dialect dialect) {
    var source = dialect.Family() == DialectFamily.Microsoft ? MicrosoftUserProcedures : UserProcedures;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    Assert.That(model.IntrinsicBindings.Values.Select(i => i.Name), Has.None.Matches<string>(Intrinsics.IsBitIntrinsic));
    if (dialect is Dialect.Pb35 or Dialect.Pb36) {
      var generator = new CodeGenerator(model) { Optimize = dialect == Dialect.Pb36 };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(Lines(Cpu8086.Run(image).Output), Is.EqualTo(" 70 mine\nswap 3"));
    }
  }
}
