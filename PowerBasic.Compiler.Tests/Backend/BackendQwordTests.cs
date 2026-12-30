using System.Text;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// QWORD, pb36's unsigned 64-bit integer, through the x86-16 back end (#932), and the exact PRINT of
/// a QUAD that comes with it. Every program runs on the in-process CPU with exact 80-bit x87
/// arithmetic, with the optimizer off and on, and prints its answers in full: a QWORD prints all
/// twenty digits, so the low bits are visible in the output itself.
/// </summary>
[TestFixture]
public sealed class BackendQwordTests {

  /// <summary>The boundaries: zero, one, both sides of 2^31, 2^32, 2^53 and 2^63, and 2^64-1.</summary>
  private static readonly ulong[] _values = [
    0, 1, 2147483647, 2147483648, 2147483649, 4294967295, 4294967296, 4294967297,
    9007199254740991, 9007199254740992, 9007199254740993,
    9223372036854775807, 9223372036854775808, 18446744073709551615,
  ];

  private static string Run(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image, exactFloatingPoint: true).Output.Trim().Replace("\r\n", "|");
  }

  /// <summary>How PRINT renders a number: a sign position, the digits, one trailing space.</summary>
  private static string Printed(ulong value) => " " + value + " ";

  private static string Printed(long value) => (value < 0 ? "" : " ") + value + " ";

  private static string Truth(bool value) => value ? "-1 " : " 0 ";

  private static IEnumerable<TestCaseData> Operators() {
    (string Op, Func<ulong, ulong, string?> Expected)[] operators = [
      ("+", (a, b) => Printed(unchecked(a + b))),
      ("-", (a, b) => Printed(unchecked(a - b))),
      ("*", (a, b) => Printed(unchecked(a * b))),
      ("\\", (a, b) => b == 0 ? null : Printed(a / b)),
      ("MOD", (a, b) => b == 0 ? null : Printed(a % b)),
      ("AND", (a, b) => Printed(a & b)),
      ("OR", (a, b) => Printed(a | b)),
      ("XOR", (a, b) => Printed(a ^ b)),
      ("<", (a, b) => Truth(a < b)),
      ("<=", (a, b) => Truth(a <= b)),
      (">", (a, b) => Truth(a > b)),
      (">=", (a, b) => Truth(a >= b)),
      ("=", (a, b) => Truth(a == b)),
      ("<>", (a, b) => Truth(a != b)),
    ];
    foreach (var (op, expected) in operators) {
      var source = new StringBuilder($"""
        DECLARE SUB T(BYVAL a AS QWORD, BYVAL b AS QWORD)
        SUB T(BYVAL a AS QWORD, BYVAL b AS QWORD) NOINLINE
          PRINT a {op} b
        END SUB

        """);
      var lines = new List<string>();
      foreach (var a in _values)
        foreach (var b in _values)
          if (expected(a, b) is { } line) {
            source.AppendLine($"T {a}, {b}");
            lines.Add(line);
          }
      foreach (var optimize in new[] { false, true })
        yield return new TestCaseData(source.ToString(), optimize, string.Join("|", lines).Trim())
          .SetName($"Operator({op}, optimize={optimize})");
    }
  }

  [TestCaseSource(nameof(Operators))]
  public void Operator_GivenQwordBoundaries_ThenAgreesWithUInt64(string source, bool optimize, string expected)
    => Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo(expected.Trim()));

  private static IEnumerable<TestCaseData> Shapes() {
    (string Name, string Source, string Expected)[] shapes = [
      ("CarriedRoundALoop", """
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
        PRINT Mix(18446744073709551615, 3)
        """, " 2166297286488789719"),
      ("ChosenByAComparison", """
        DECLARE FUNCTION Big(BYVAL x AS QWORD, BYVAL y AS QWORD) AS QWORD
        FUNCTION Big(BYVAL x AS QWORD, BYVAL y AS QWORD) AS QWORD
          IF x > y THEN Big = x ELSE Big = y
        END FUNCTION
        PRINT Big(18446744073709551615, 1); Big(1, 9223372036854775808); Big(0, 0)
        """, " 18446744073709551615  9223372036854775808  0"),
      ("PassedByReference", """
        DECLARE SUB Bump(q AS QWORD)
        SUB Bump(q AS QWORD)
          q = q + 1
        END SUB
        DIM q AS QWORD
        q = 18446744073709551615 : Bump q : PRINT q
        q = 18446744073709551614 : Bump q : PRINT q
        """, " 0 | 18446744073709551615"),
      ("StoredInArraysAndRecords", """
        TYPE Rec
          a AS QWORD
          b AS QUAD
        END TYPE
        DIM arr(3) AS QWORD, r AS Rec
        arr(2) = 18446744073709551613 : arr(3) = arr(2) + 1 : PRINT arr(2); arr(3)
        r.a = 18446744073709551612 : r.b = -9223372036854775807 : PRINT r.a; r.b
        """, " 18446744073709551613  18446744073709551614 | 18446744073709551612 -9223372036854775807"),
      ("ConvertedBetweenIntegers", """
        DIM q AS QWORD, d AS QUAD, l AS LONG, w AS DWORD, i AS INTEGER
        w = 4294967295 : q = w : PRINT q
        i = -1 : q = i : PRINT q
        d = -2 : q = d : PRINT q
        q = 18446744073709551615 : d = q : PRINT d
        q = 12345678901234567890 : l = q : PRINT l
        """, " 4294967295 | 18446744073709551615 | 18446744073709551614 |-1 |-350287150"),
      ("ConvertedThroughFloats", """
        DIM q AS QWORD, e AS EXT, f AS DOUBLE
        q = 18446744073709551615 : e = q : q = 0 : q = e : PRINT q
        q = 9223372036854775809 : e = q : q = 0 : q = e : PRINT q
        e = 18446744073709549568## : q = e : PRINT q
        f = 1.5E19# : q = f : PRINT q
        f = 2.5# : q = f : PRINT q
        q = 9007199254740993 : f = q : PRINT f
        """, " 18446744073709551615 | 9223372036854775809 | 18446744073709549568 | 15000000000000000000 | 2 | 9.00719925474099E+15"),
      ("WrittenAndReadAsText", """
        DIM q AS QWORD
        q = VAL("18446744073709551615") : PRINT q
        PRINT STR$(q - 1); "|"; STR$(NOT q)
        """, " 18446744073709551615 | 18446744073709551614| 0"),
      ("ComparedAgainstSignedValues", """
        DIM q AS QWORD
        q = 18446744073709551615
        PRINT q > 1; q < 1; q = 18446744073709551615; q > -2
        """, "-1  0 -1 -1"),
      ("QuadPrintedInFull", """
        DIM d AS QUAD
        d = 9223372036854775807 : PRINT d
        d = -9223372036854775807 - 1 : PRINT d; STR$(d)
        """, " 9223372036854775807 |-9223372036854775808 -9223372036854775808"),
    ];
    foreach (var (name, source, expected) in shapes)
      foreach (var optimize in new[] { false, true })
        yield return new TestCaseData(source, optimize, expected).SetName($"{name}(optimize={optimize})");
  }

  [TestCaseSource(nameof(Shapes))]
  public void Program_GivenQwordShape_ThenPrintsExactValues(string source, bool optimize, string expected)
    => Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo(expected.Trim()));

  [TestCase(false)]
  [TestCase(true)]
  public void Divide_GivenZeroQwordDivisor_ThenRaisesError11(bool optimize) {
    const string source = """
      DIM q AS QWORD, z AS QWORD
      ON ERROR GOTO Trap
      q = 18446744073709551615
      PRINT q \ z
      END
      Trap:
      PRINT "error"; ERR
      END
      """;
    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo("error 11"));
  }

  [Test]
  public void Print_GivenQuadInPb35_ThenKeepsTheVintageFifteenDigits()
    => Assert.That(Run("DIM d AS QUAD\nd = 9223372036854775807\nPRINT d\n", Dialect.Pb35, optimize: false),
      Is.EqualTo("9.22337203685478E+18"));

  [Test]
  public void Declare_GivenQwordInPb35_ThenIsASourceError()
    => Assert.Throws<ParserException>(() =>
      Parser.Parse(Lexer.Tokenize("DIM q AS QWORD\n", "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35));

  /// <summary>
  /// A logical operator with a negated literal on one side. PB negates in floating point, so `-1` is a
  /// SINGLE, and a floating operand used to make the operator work on a LONG - cutting the QUAD to
  /// its low half. Genuine PBC 3.50 works on all 64 bits; this is its output, captured in DOSBox.
  /// </summary>
  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Logical_GivenQuadAndANegatedLiteral_ThenWorksOnAllSixtyFourBits(Dialect dialect, bool optimize) {
    const string source = """
      DECLARE FUNCTION N&&(BYVAL k AS LONG)
      FUNCTION N&&(BYVAL k AS LONG)
        DIM q AS QUAD
        q = 1203490891
        N&& = q * 65536 * 65536 + k
      END FUNCTION
      DIM q AS QUAD, r AS QUAD
      q = N&&(12345)
      r = q XOR (-1): PRINT "x-1"; r + q
      r = q XOR -1: PRINT "x-1b"; r + q
      r = q AND (-1): PRINT "a-1"; r - q
      r = q OR (-2): PRINT "o-2"; r
      r = q XOR 5: PRINT "x5"; r - q
      r = (-1) XOR q: PRINT "lx"; r + q
      r = q XOR (-70000): PRINT "x-70000"; (r XOR (-70000)) - q
      r = q EQV (-1): PRINT "eqv"; r - q
      r = q IMP 0: PRINT "imp"; r + q
      """;
    Assert.That(Run(source, dialect, optimize), Is.EqualTo("x-1-1 |x-1b-1 |a-1 0 |o-2-1 |x5 3 |lx-1 |x-70000 0 |eqv 0 |imp-1"));
  }

  /// <summary>
  /// A same-width bit cast of a DWORD, `BitCast u32 -> i32`, which KnownBitsSimplify leaves when it
  /// keeps a result's type. The selector copied only the 8- and 16-bit ones, so this CRC-16 declined
  /// (#940). The answer is CRC-16/CCITT-FALSE of "123456789", 0x29B1.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void BitCast_GivenADwordOfTheSameWidth_ThenCopiesTheBits(bool optimize) {
    const string source = """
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
    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo("10673"));
  }

  /// <summary>
  /// `sitofp` reads its source signed whatever the source's type: a pass that drops the bit cast of a
  /// DWORD to a LONG leaves `sitofp` of a u32, which the selector read unsigned (#942).
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void IntToFloat_GivenALongMadeFromADword_ThenReadsItSigned(bool optimize) {
    const string source = """
      DECLARE FUNCTION Wrap&(BYVAL x AS EXT)
      FUNCTION Wrap&(BYVAL x AS EXT)
        LOCAL d AS DWORD, r AS LONG
        d = x
        r = d
        Wrap& = r
      END FUNCTION
      DECLARE FUNCTION S#(BYVAL a AS LONG)
      FUNCTION S#(BYVAL a AS LONG)
        S# = Wrap&(a + 3) * 0.5#
      END FUNCTION
      DECLARE FUNCTION N&(BYVAL k AS LONG)
      FUNCTION N&(BYVAL k AS LONG)
        N& = k
      END FUNCTION
      PRINT S#(N&(-2147483647) - 1); S#(N&(2147483644)); CDBL(Wrap&(N&(-5)))
      """;
    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo("-1073741822.5  1073741823.5 -5"));
  }

  /// <summary>
  /// The middle end bounds `sitofp` of a u32 by the DWORD range it was given, [0, 2^32-1], while the
  /// conversion reads the bits signed: the lower bound of a range check after it was proved false and
  /// the check dropped, so a difference below -2^31 passed as -2147483648 instead of raising error 6
  /// (#944). The in-range call keeps its value.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void RangeCheck_GivenALongMadeFromADword_ThenKeepsItsLowerBound(bool optimize) {
    const string source = """
      DECLARE FUNCTION Wrap&(BYVAL x AS EXT)
      DECLARE FUNCTION Chk&(BYVAL x AS EXT)
      DECLARE FUNCTION U&(BYVAL a AS LONG, BYVAL b AS LONG)
      FUNCTION Wrap&(BYVAL x AS EXT)
        LOCAL d AS DWORD, r AS LONG
        d = x
        r = d
        Wrap& = r
      END FUNCTION
      FUNCTION Chk&(BYVAL x AS EXT)
        IF x < (-2147483648#) OR x > 2147483647# THEN ERROR 6
        Chk& = x
      END FUNCTION
      FUNCTION U&(BYVAL a AS LONG, BYVAL b AS LONG)
        U& = Chk&(Wrap&(a + b) - b)
      END FUNCTION
      ON ERROR GOTO T
      PRINT U&(5, 3)
      PRINT U&(2147483646, 1073741824)
      Again:
      PRINT U&(-2147483647, 1)
      END
      T:
      PRINT "trap"; ERR
      RESUME Again
      """;
    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo("5 |trap 6 |-2147483647"));
  }

  /// <summary>
  /// A BYTE or INT8 straight into a QUAD or QWORD: the selector had arms from a word and from a dword
  /// and declined from a byte, so the procedure was not routed (#945). 200 has the top bit set, so a
  /// sign-extension of the BYTE would show.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Widen_GivenAByteIntoASixtyFourBitValue_ThenExtendsIt(bool optimize) {
    const string source = """
      DECLARE FUNCTION Q&&(BYVAL b AS BYTE)
      DECLARE FUNCTION W(BYVAL b AS BYTE) AS QWORD
      DECLARE FUNCTION S&&(BYVAL b AS INT8)
      FUNCTION Q&&(BYVAL b AS BYTE)
        LOCAL q AS QUAD
        q = b
        Q&& = q * 3
      END FUNCTION
      FUNCTION W(BYVAL b AS BYTE) AS QWORD
        LOCAL q AS QWORD
        q = b
        W = q - 201
      END FUNCTION
      FUNCTION S&&(BYVAL b AS INT8)
        LOCAL q AS QUAD
        q = b
        S&& = q * 3
      END FUNCTION
      DIM x AS BYTE, y AS INT8
      x = 200: y = -100
      PRINT Q&&(x); W(x); S&&(y); Q&&(0); S&&(127)
      """;
    Assert.That(Run(source, Dialect.Pb36, optimize), Is.EqualTo("600  18446744073709551615 -300  0  381"));
  }
}
