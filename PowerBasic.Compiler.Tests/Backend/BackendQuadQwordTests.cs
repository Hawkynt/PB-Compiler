using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// 64-bit integers on the x86-16 back end, run on <see cref="Cpu8086"/>: QUADs that meet at a phi, are
/// narrowed, widened from a truth value or stored straight from a BYVAL parameter (#923, #930), and the
/// unsigned QWORD - printed, divided, compared and converted across its whole 0..2^64-1 range. Every
/// program runs with the optimizer off and on, since the optimizer folds most of these shapes away.
/// </summary>
[TestFixture]
public sealed class BackendQuadQwordTests {

  private static string Run(string source, Dialect dialect, bool optimize, Func<Cpu8086, string>? read = null) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var cpu = Cpu8086.Run(image, exactFloatingPoint: true);
    return read?.Invoke(cpu) ?? DosBoxRunner.Normalize(cpu.Output).Trim();
  }

  private static string Lines(string text) => DosBoxRunner.Normalize(text.ReplaceLineEndings("\n")).Trim();

  // ---- #923: QUAD shapes a procedure produces once the optimizer is off ---------------------------

  [TestCase(false)]
  [TestCase(true)]
  public void Pb35_GivenAQuadTruncatedToALong_ThenTheLowWordsAreTheResult(bool optimize) {
    const string source = """
      DECLARE FUNCTION Hi&(BYVAL q AS QUAD)
      FUNCTION Hi&(BYVAL q AS QUAD)
        Hi& = q \ 4294967296&&
      END FUNCTION
      PRINT Hi&(8589934592&&); Hi&(-8589934592&&)
      """;

    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo("2 -2"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Pb35_GivenAQuadChangedUnderAnIf_ThenThePhiCarriesBothValues(bool optimize) {
    const string source = """
      DECLARE FUNCTION Up&&(BYVAL q AS QUAD, BYVAL n AS LONG)
      FUNCTION Up&&(BYVAL q AS QUAD, BYVAL n AS LONG)
        IF n > 0 THEN q = q + 1
        Up&& = q
      END FUNCTION
      DIM r AS QUAD
      r = Up&&(5, 1)
      PRINT r; Up&&(5, 0)
      """;

    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo("6  5"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Pb35_GivenAQuadParameterPrinted_ThenItReachesTheFormatterWhole(bool optimize) {
    const string source = """
      DECLARE SUB Show(BYVAL x AS QUAD)
      DECLARE FUNCTION Twice&&(BYVAL x AS QUAD)
      SUB Show(BYVAL x AS QUAD)
        PRINT x
      END SUB
      FUNCTION Twice&&(BYVAL x AS QUAD)
        PRINT x; STR$(x)
        Twice&& = x + x
      END FUNCTION
      Show 1234567890123&&
      PRINT Twice&&(-77)
      """;

    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo(Lines("1234567890123\n-77 -77\n-154")));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Pb35_GivenAComparisonAddedToAQuad_ThenTheTruthValueWidensToMinusOne(bool optimize) {
    const string source = """
      DECLARE FUNCTION Floor&&(BYVAL q AS QUAD, BYVAL x AS QUAD)
      FUNCTION Floor&&(BYVAL q AS QUAD, BYVAL x AS QUAD)
        LOCAL h AS QUAD
        h = 10
        h = h + (q < x)
        Floor&& = h
      END FUNCTION
      PRINT Floor&&(1, 2); Floor&&(3, 2)
      """;

    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo("9  10"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Pb35_GivenAQuadChangedUnderAnIfInTheMainProgram_ThenItPrints(bool optimize) {
    const string source = """
      DIM q AS QUAD
      n& = 1
      q = 5
      IF n& > 0 THEN q = q + 1
      PRINT q
      """;

    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo("6"));
  }

  /// <summary>The issue's second repro: a QUAD that meets from a loop, in both dialects.</summary>
  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void GivenAQuadAssignedInALoop_ThenTheLoopPhiCarriesIt(Dialect dialect, bool optimize) {
    const string source = """
      DECLARE FUNCTION Join&&(BYVAL h AS DWORD, BYVAL l AS DWORD)
      DECLARE FUNCTION Sum&&(BYVAL n AS LONG)
      FUNCTION Join&&(BYVAL h AS DWORD, BYVAL l AS DWORD)
        LOCAL e AS EXT, q AS QUAD
        e = h * 4294967296## + l
        q = e
        Join&& = q
      END FUNCTION
      FUNCTION Sum&&(BYVAL n AS LONG)
        LOCAL s AS QUAD, i AS LONG
        s = Join&&(0, 0)
        FOR i = 1 TO n
          s = Join&&(0, i)
        NEXT
        Sum&& = s
      END FUNCTION
      k& = 10
      PRINT Sum&&(k&)
      PRINT Sum&&(k& + 1)
      """;

    Assert.That(Run(source, dialect, optimize), Is.EqualTo(Lines(" 10\n 11")));
  }

  /// <summary>Two QUADs swapped round a loop: every edge copy reads the values from before the edge.</summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Pb35_GivenQuadsExchangedInALoop_ThenTheEdgeCopyIsParallel(bool optimize) {
    const string source = """
      DECLARE FUNCTION Fib&&(BYVAL n AS LONG)
      FUNCTION Fib&&(BYVAL n AS LONG)
        LOCAL a AS QUAD, b AS QUAD, t AS QUAD, i AS LONG
        a = 1 : b = 2
        FOR i = 1 TO n
          t = a : a = b : b = t + a
        NEXT
        Fib&& = a * 1000 + b
      END FUNCTION
      k& = 5
      PRINT Fib&&(k&)
      """;

    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo("13021"));
  }

  // ---- #930: a BYVAL QUAD parameter whose first use is a store ------------------------------------

  [TestCase(false)]
  [TestCase(true)]
  public void Pb35_GivenAByvalQuadStoredToAShared_ThenTheParameterGetsItsCell(bool optimize) {
    const string source = """
      DIM g AS SHARED QUAD
      DECLARE SUB F(BYVAL v AS QUAD)
      SUB F(BYVAL v AS QUAD)
        g = v
      END SUB
      CALL F(-5)
      PRINT g
      """;

    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo("-5"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Pb35_GivenAByvalQuadStoredToAnArrayParameter_ThenEveryFormStores(bool optimize) {
    const string source = """
      DECLARE SUB F(d() AS QUAD, BYVAL v AS QUAD)
      DECLARE SUB G(d() AS QUAD, BYVAL v AS QUAD)
      DECLARE SUB H(d() AS QUAD, BYVAL v AS QUAD)
      SUB F(d() AS QUAD, BYVAL v AS QUAD)
        d(0) = v
      END SUB
      SUB G(d() AS QUAD, BYVAL v AS QUAD)
        LOCAL t AS EXT
        t = v
        d(1) = t
      END SUB
      SUB H(d() AS QUAD, BYVAL v AS QUAD)
        d(2) = v + 0
      END SUB
      DIM a(2) AS QUAD
      CALL F(a(), -5)
      CALL G(a(), 8589934593&&)
      CALL H(a(), -4294967297&&)
      PRINT a(0); a(1); a(2)
      """;

    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo("-5  8589934593 -4294967297"));
  }

  // ---- QWORD -------------------------------------------------------------------------------------

  /// <summary>
  /// Values at and above 2^63, where a signed reading goes wrong: printed in full, divided and reduced
  /// unsigned, compared unsigned (including against a literal and across the 32-bit boundary, where a
  /// comparison truncated to its low halves answers the other way), and added, subtracted and
  /// multiplied modulo 2^64 - with run-time operands whose SIGNED sum or product leaves the QUAD
  /// range, which is where an x87 FILD/FISTP would store the integer indefinite.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenAQwordParameterAndResult_ThenAllEightBytesCrossTheCall(bool optimize) {
    const string source = """
      FUNCTION Big(BYVAL a AS QWORD) AS QWORD
        Big = a + 18446744073709551000
      END FUNCTION
      DIM r AS QWORD, z AS LONG
      z = LEN(COMMAND$)
      r = Big(z + 15)
      PRINT r
      PRINT Big(z + 615)
      IF Big(z) > 9223372036854775808 THEN PRINT "big" ELSE PRINT "small"
      """;

    Assert.That(Run(source, Dialect.Pb36, optimize),
      Is.EqualTo(Lines("18446744073709551015\n 18446744073709551615\nbig")));
  }

  internal const string QwordProgram = """
    DIM q AS QWORD, z AS LONG, r AS QWORD, t AS QWORD, m AS QWORD
    z = LEN(COMMAND$)
    q = 18446744073709551615
    q = q + z
    PRINT q
    PRINT STR$(q)
    r = q \ 3
    PRINT r
    r = q MOD 10
    PRINT r
    r = 9223372036854775807
    r = r + z
    r = r + 2
    PRINT r
    IF q > r THEN PRINT "gt" ELSE PRINT "le"
    IF r > 5 THEN PRINT "gt5" ELSE PRINT "le5"
    IF r < q THEN PRINT "lt" ELSE PRINT "ge"
    t = 4294967296
    t = t + z
    IF t > 4294967297 THEN PRINT "wrong" ELSE PRINT "low halves"
    t = r \ 2
    PRINT t
    t = r * 2 + 1
    PRINT t
    t = r - 3
    PRINT t
    t = q - r
    PRINT t
    t = 0
    t = t + z
    PRINT t; STR$(t)
    m = z + 1
    t = 9223372036854775807
    t = t * m + 2
    PRINT t
    m = z + 3
    t = 3074457345618258603
    t = t * m
    PRINT t
    """;

  internal const string QwordExpected = """
     18446744073709551615
     18446744073709551615
     6148914691236517205
     5
     9223372036854775809
    gt
    gt5
    lt
    low halves
     4611686018427387904
     3
     9223372036854775806
     9223372036854775806
     0  0
     9223372036854775809
     9223372036854775809
    """;

  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenQwordsAboveTwoTo63_ThenTheyComputeAndPrintUnsigned(bool optimize)
    => Assert.That(Run(QwordProgram, Dialect.Pb36, optimize), Is.EqualTo(Lines(QwordExpected)));

  /// <summary>Into and out of a float: FILD reads signed, FISTP stores signed, and both are corrected.</summary>
  internal const string QwordFloatProgram = """
    DIM q AS QWORD, e AS EXT, z AS LONG
    z = LEN(COMMAND$)
    q = 18446744073709551615
    q = q - z
    e = q
    PRINT e
    q = e - 1
    PRINT q
    q = e / 4
    PRINT q
    """;

  internal const string QwordFloatExpected = """
     1.84467440737096E+19
     18446744073709551614
     4611686018427387904
    """;

  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenAQwordThroughAFloat_ThenItKeepsItsUnsignedValue(bool optimize)
    => Assert.That(Run(QwordFloatProgram, Dialect.Pb36, optimize), Is.EqualTo(Lines(QwordFloatExpected)));

  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenQwordUdtFieldsAndArguments_ThenTheyLoadAndPass(bool optimize) {
    const string source = """
      TYPE T
        a AS QWORD
        b AS QUAD
      END TYPE
      DECLARE FUNCTION Half(BYVAL v AS QWORD) AS QWORD
      DECLARE SUB Bump(x AS QWORD)
      FUNCTION Half(BYVAL v AS QWORD) AS QWORD
        Half = v \ 2
      END FUNCTION
      SUB Bump(x AS QWORD)
        x = x + 1
      END SUB
      DIM t AS T, z AS LONG, a(1) AS QWORD
      z = LEN(COMMAND$)
      t.a = 18446744073709551615
      t.a = t.a - z
      t.b = -7 + z
      a(0) = Half(t.a)
      Bump a(0)
      PRINT t.a; t.b; a(0)
      """;

    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo("18446744073709551615 -7  9223372036854775808"));
  }

  [Test]
  public void Pb36_GivenAQwordPrintedToAFile_ThenTheFileHoldsEveryDigit() {
    const string source = """
      DIM q AS QWORD, z AS LONG
      z = LEN(COMMAND$)
      q = 18446744073709551615
      q = q - z
      OPEN "R.TXT" FOR OUTPUT AS #1
      PRINT #1, q
      CLOSE #1
      """;

    Assert.That(Run(source, Dialect.Pb36, optimize: true, cpu => cpu.FileContent("R.TXT")),
      Is.EqualTo(" 18446744073709551615 \r\n"));
  }

  // ---- INT8 --------------------------------------------------------------------------------------

  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenAnInt8_ThenItPrintsSigned(bool optimize) {
    const string source = """
      DIM b AS INT8, c AS INT8, z AS LONG
      z = LEN(COMMAND$)
      b = -128 + z
      c = b + 1
      PRINT b; c; STR$(b)
      b = 127 - z
      PRINT b
      """;

    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo(Lines("-128 -127 -128\n 127")));
  }

  // ---- a delegate a FUNCTION returns ----------------------------------------------------------

  /// <summary>
  /// The returned delegate lives in the caller's frame; copying it into a variable has to read it
  /// from there (SS), which the memcpy staging could not derive for a call result.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenAReturnedDelegateAssignedToAModuleVariable_ThenItIsCallable(bool optimize) {
    const string source = """
      TYPE Op AS FUNCTION(BYVAL a AS LONG) AS LONG
      FUNCTION MakeAdder(BYVAL n AS LONG) AS Op
        MakeAdder = FUNCTION(BYVAL x AS LONG) AS LONG = x + n
      END FUNCTION
      DIM f AS Op, g AS Op
      f = MakeAdder(10)
      g = MakeAdder(100)
      PRINT f(1); g(2)
      """;

    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo("11  102"));
  }

  // ---- the issue reproductions, verbatim ---------------------------------------------------------

  /// <summary>#932: the issue's QWORD program compiles for x86-16 and every value is exact.</summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenTheQwordProgramOfIssue932_ThenItCompilesAndEveryValueIsExact(bool optimize) {
    const string source = """
      DECLARE FUNCTION Mix(BYVAL a AS QWORD, BYVAL n AS LONG) AS QWORD
      FUNCTION Mix(BYVAL a AS QWORD, BYVAL n AS LONG) AS QWORD
        LOCAL i AS LONG, h AS QWORD
        h = 14695981039346656037
        FOR i = 1 TO n
          h = h XOR a
          h = h * 1099511628211
          IF h > a THEN a = a + 1 ELSE a = a - 1
        NEXT i
        Mix = h
      END FUNCTION
      DIM q AS QWORD
      q = 18446744073709551615
      PRINT q
      PRINT q \ 3; q MOD 7
      PRINT Mix(q, 3)
      PRINT STR$(q - 1)
      """;
    var lines = Lines(Run(source, Dialect.Pb36, optimize)).Split('\n').Select(l => string.Join(" ", l.Split(' ', StringSplitOptions.RemoveEmptyEntries))).ToArray();
    Assert.That(lines, Is.EqualTo(new[] { "18446744073709551615", "6148914691236517205 1", "2166297286488789719", "18446744073709551614" }));
  }

  /// <summary>#945: a BYTE or INT8 assigned straight to a QUAD or QWORD no longer declines its procedure.</summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenTheByteToQuadFunctionOfIssue945_ThenItCompilesAndWidens(bool optimize) {
    const string source = """
      FUNCTION Q&&(BYVAL b AS BYTE)
        LOCAL q AS QUAD
        q = b
        Q&& = q * 3
      END FUNCTION
      FUNCTION S&&(BYVAL b AS INT8)
        LOCAL q AS QUAD
        q = b
        S&& = q * 3
      END FUNCTION
      FUNCTION U(BYVAL b AS BYTE) AS QWORD
        LOCAL q AS QWORD
        q = b
        U = q
      END FUNCTION
      PRINT Q&&(200); Q&&(0); Q&&(127); S&&(-100); U(200)
      """;
    var line = string.Join(" ", Lines(Run(source, Dialect.Pb36, optimize)).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    Assert.That(line, Is.EqualTo("600 0 381 -300 200"));
  }

  // ---- #940: a same-width DWORD/QWORD bit cast, and a 64-bit parameter of a generated clone -------

  /// <summary>
  /// The reduced CRC-16 driver of #940. KnownBitsSimplify kept a result's type here with a same-width
  /// bit cast, <c>BitCast u32 -&gt; i32</c>, and the selector copied only the 8- and 16-bit ones, so the
  /// optimized build declined <c>Compute</c>. Today's pipeline no longer leaves that cast in this
  /// program, so <see cref="X86SameWidthBitCastTests"/> pins the selection; this keeps the driver's
  /// value. CRC-16/CCITT-FALSE of "123456789" is the published check value 0x29B1 = 10673.
  /// </summary>
  private const string _crc16 = """
    DECLARE FUNCTION Compute??(data_() AS BYTE)
    DECLARE FUNCTION PlyWrapU16??(BYVAL x AS EXT)
    FUNCTION Compute??(data_() AS BYTE)
      LOCAL crc AS WORD, i AS LONG, bit_ AS LONG, tmp AS LONG, tmp2 AS LONG, tmp3 AS LONG, tmp4 AS LONG
      crc = 65535
      i = 0
      DO WHILE i < UBOUND(data_) + 1
        tmp2 = CLNG(crc)
        tmp = CLNG(data_(i))
        SHIFT LEFT tmp, 8
        crc = PlyWrapU16??(tmp2 XOR CLNG(PlyWrapU16??(tmp)))
        bit_ = 0
        DO WHILE bit_ < 8
          IF (CLNG(crc) AND 32768) <> 0 THEN
            tmp3 = CLNG(crc)
            SHIFT LEFT tmp3, 1
            crc = PlyWrapU16??(tmp3 XOR 4129)
          ELSE
            tmp4 = CLNG(crc)
            SHIFT LEFT tmp4, 1
            crc = PlyWrapU16??(tmp4)
          END IF
          bit_ = bit_ + 1
        LOOP
        i = i + 1
      LOOP
      Compute?? = crc
    END FUNCTION
    FUNCTION PlyWrapU16??(BYVAL x AS EXT)
      LOCAL d AS DWORD
      d = x
      PlyWrapU16?? = d AND &HFFFF&
    END FUNCTION
    DIM b() AS BYTE, i AS LONG, s AS STRING
    s = "123456789"
    REDIM b(0 TO LEN(s) - 1) AS BYTE
    FOR i = 1 TO LEN(s)
      b(i - 1) = ASC(MID$(s, i, 1))
    NEXT i
    PRINT Compute??(b())
    """;

  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenADwordBitCastOfTheSameWidth_ThenTheCrcIsThePublishedValue(bool optimize)
    => Assert.That(Run(_crc16, Dialect.Pb36, optimize), Is.EqualTo("10673"));

  /// <summary>
  /// A procedure with a QUAD (or QWORD) parameter, called with the same constant divisor from two
  /// sites, so partial evaluation (O0164) leaves a residual clone <c>Digits$o0164$partial1</c> that
  /// takes only the 64-bit value. A clone has no ProcedureSymbol, so its frame comes from
  /// <c>X86CallAbi.TryDefinitionStackLayout</c>, which had no 64-bit stack slot: the clone declined, and
  /// <c>main</c> with it. The SELECT gives the clone enough body that the inliner keeps it a call; the
  /// POKEs keep the values from the optimizer. Digit sums: 2^40+7 is 59 (13 digits), 2^63-1 is 88 (19),
  /// and 2^40+7 is 8 in base 16 (11 digits), 2^40+8 is 9 in base 32 (9 digits).
  /// </summary>
  private static string Clone(string type, string print = "PRINT") => $$"""
    DECLARE FUNCTION Digits&(BYVAL q AS {{type}}, BYVAL base_ AS LONG)
    FUNCTION Digits&(BYVAL q AS {{type}}, BYVAL base_ AS LONG)
      LOCAL s AS LONG, n AS LONG
      DO WHILE q > 0
        s = s + (q MOD base_)
        q = q \ base_
        n = n + 1
      LOOP
      SELECT CASE n
    {{string.Join("\n", Enumerable.Range(1, 40).Select(n => $"    CASE {n}: {print} \"d{n}\";"))}}
        CASE ELSE: {{print}} "many";
      END SELECT
      Digits& = s
    END FUNCTION
    DIM a AS {{type}}, b AS {{type}}, i AS LONG
    a = 0: b = 0
    DEF SEG = VARSEG(a)
    POKE VARPTR(a), 7: POKE VARPTR(a) + 5, 1
    POKE VARPTR(b) + 7, 127
    FOR i = 0 TO 6: POKE VARPTR(b) + i, 255: NEXT i
    DEF SEG
    OPEN "RESULT.TXT" FOR OUTPUT AS #1
    FOR i = 1 TO 2
      {{print}} Digits&(a, 10); Digits&(b, 10); Digits&(a, i * 16)
      a = a + 1
    NEXT i
    CLOSE #1
    """;

  private static byte[] CompileClone(string source, bool optimize, bool isClone = true) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    if (optimize && isClone)
      Assert.That(generator.BackendModuleForTesting!.Functions.Select(f => f.Name), Has.Some.Contains("$o0164$partial"),
        "the shape under test is the clone");
    return image;
  }

  [TestCase("QUAD", false)]
  [TestCase("QUAD", true)]
  [TestCase("QWORD", false)]
  [TestCase("QWORD", true)]
  public void Pb36_GivenA64BitParameterOfAPartialEvaluationClone_ThenTheCloneIsRouted(string type, bool optimize) {
    var output = DosBoxRunner.Normalize(Cpu8086.Run(CompileClone(Clone(type), optimize), exactFloatingPoint: true).Output).Trim();

    Assert.That(output, Is.EqualTo("d13 59 d19 88 d11 8\nd13 60 d19 88 d9 9"));
  }

  /// <summary>
  /// The clone driver under real DOS. A QUAD moves through <c>FILD</c>/<c>FISTP qword</c>, exact on an
  /// x87 (sixty-four mantissa bits) but not on a double-only FPU: classic DOSBox rounds 2^63 - 1 to
  /// 2^63 and stores the integer indefinite, so the digit loop never runs (<c>many 0</c>).
  /// </summary>
  [Test]
  public void DosBox_GivenTheBitCastAndCloneDrivers_ThenTheyGiveTheSameValues() {
    FpuAssume.RequireExtendedPrecision();
    var clone = CompileClone(Clone("QUAD", "PRINT #1,"), optimize: true);
    const string digits = "d13 59 d19 88 d11 8 \r\nd13 60 d19 88 d9 9 \r\n";

    // DOSBoxRunner may Assume (skip) when no DOSBox is configured, which a multiple-assert block forbids
    var cloneFile = DosBoxRunner.RunWithFiles(clone, ["RESULT.TXT"]).Files.GetValueOrDefault("RESULT.TXT");

    Assert.That(cloneFile, Is.EqualTo(digits));
  }

  /// <summary>The DWORD bit-cast driver under real DOS: no 64-bit value, so any FPU gives the published CRC.</summary>
  [Test]
  public void DosBox_GivenTheBitCastDriver_ThenTheCrcIsThePublishedValue() {
    var crc = CompileClone(_crc16.Replace("PRINT Compute??(b())", "OPEN \"RESULT.TXT\" FOR OUTPUT AS #1: PRINT #1, Compute??(b()): CLOSE #1"),
      optimize: true, isClone: false);
    var crcFile = DosBoxRunner.RunWithFiles(crc, ["RESULT.TXT"]).Files.GetValueOrDefault("RESULT.TXT");

    Assert.That(crcFile, Is.EqualTo(" 10673 \r\n"));
  }
}
