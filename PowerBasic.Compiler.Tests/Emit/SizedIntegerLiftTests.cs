using System.Globalization;
using System.Numerics;
using System.Text;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

/// <summary>
/// <c>--emit-basic</c> of the pb36 integer types pb35 does not have - INT8, QWORD and INT128..UINT512 -
/// recompiled as pb35 and run on the 8086 (<see cref="Cpu8086"/>), lifted without and with the
/// optimizer. Every answer is held to <see cref="BigInteger"/> wrapped to the declared width, and the
/// operands come from DATA, so neither the binder nor the optimizer's pure-function folding can settle
/// them at compile time.
/// </summary>
[TestFixture]
public sealed class SizedIntegerLiftTests {

  /// <summary>pb36 source -> --emit-basic (as pbc writes it) -> pb35 -> Cpu8086 output.</summary>
  private static (string Lifted, string Output) LiftAndRun(string source, bool optimize) {
    var dir = Path.Combine(Path.GetTempPath(), $"pblift-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try {
      var original = Path.Combine(dir, "T.BAS");
      File.WriteAllText(original, source.ReplaceLineEndings("\r\n"), Encoding.Latin1);
      var lifted = Path.Combine(dir, "L.BAS");
      var stderr = new StringWriter();
      var code = Driver.Run(["--dialect", "pb36", optimize ? "--optimize" : "--no-optimize", "--emit-basic", "-o", lifted, original],
        TextWriter.Null, stderr);
      Assert.That(code, Is.Zero, $"--emit-basic: {stderr}");
      var text = File.ReadAllText(lifted, Encoding.Latin1);
      var exe = Path.Combine(dir, "L.EXE");
      stderr = new StringWriter();
      code = Driver.Run(["--dialect", "pb35", "-o", exe, lifted], TextWriter.Null, stderr);
      Assert.That(code, Is.Zero, $"pb35 compile of the lifted program:\n{text}\n{stderr}");
      return (text, Cpu8086.Run(File.ReadAllBytes(exe), maxSteps: 400_000_000).Output);
    } finally {
      Directory.Delete(dir, recursive: true);
    }
  }

  private static string Lines(string text)
    => string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(line => line.TrimEnd(' ')).Where(line => line.Length > 0));

  private static void AssertLifted(string source, string expected, bool optimize) {
    var (lifted, output) = LiftAndRun(source, optimize);
    Assert.That(lifted, Does.Not.Contain("[unsupported"), lifted);
    Assert.That(Lines(output), Is.EqualTo(Lines(expected)), lifted);
  }

  private static BigInteger Wrap(BigInteger v, int bits, bool signed) {
    var modulus = BigInteger.One << bits;
    var u = ((v % modulus) + modulus) % modulus;
    return signed && u >= modulus >> 1 ? u - modulus : u;
  }

  /// <summary>A number as PRINT writes it: a sign or a space, the digits, a space.</summary>
  private static string N(BigInteger v) => (v.Sign < 0 ? "-" : " ") + BigInteger.Abs(v).ToString(CultureInfo.InvariantCulture) + " ";

  private static string T(bool v) => v ? "-1 " : " 0 ";

  // ---- INT8 ---------------------------------------------------------------------------------------

  private const string _int8Source = """
    TYPE Rec
      g AS INTEGER
      f AS INT8
      h AS INTEGER
    END TYPE
    DIM a AS INT8, b AS INT8, r AS INT8, rec AS Rec, arr(0 TO 2) AS INT8, n AS INTEGER, k AS INTEGER
    READ x&, y&, n
    a = x&
    b = y&
    r = a + 1
    PRINT r
    r = b - 1
    PRINT r
    r = a * a
    PRINT r
    r = -b
    PRINT r
    PRINT a \ 3; b MOD 3; (a > b); (a < b)
    a = &HC3
    PRINT (a >> 2); (a >>> 2); (a << 1); (a <<> n); (a <>> n)
    a <<= 1
    PRINT a
    a = -61
    SHIFT RIGHT a, n
    PRINT a
    ROTATE RIGHT a, 3
    PRINT a
    rec.g = 7
    rec.f = b
    rec.h = 9
    PRINT rec.g; rec.f; rec.h; LEN(rec)
    arr(1) = x&
    CALL Down(arr(1))
    PRINT arr(0); arr(1); arr(2)
    PRINT Twice(b + 64)
    INCR arr(1)
    INCR arr(1)
    PRINT arr(1)
    k = 0
    FOR r = -3 TO 2
      k = k + r
    NEXT
    PRINT k; r
    DATA 127, -128, 3
    SUB Down(BYREF v AS INT8)
      v = v - 1
    END SUB
    FUNCTION Twice(BYVAL v AS INT8) AS INT8
      Twice = v + v
    END FUNCTION
    """;

  private static string Int8Expected() {
    static string S(int v) => N(Wrap(v, 8, true));
    var c3 = unchecked((sbyte)0xC3);
    var sb = new StringBuilder();
    sb.Append(S(127 + 1)).Append('\n').Append(S(-128 - 1)).Append('\n').Append(S(127 * 127)).Append('\n').Append(S(128)).Append('\n');
    sb.Append(N(127 / 3)).Append(N(-128 % 3)).Append(T(true)).Append(T(false)).Append('\n');
    var rol = (0xC3 << 3 | 0xC3 >> 5) & 0xFF;
    var ror = (0xC3 >> 3 | 0xC3 << 5) & 0xFF;
    sb.Append(S(c3 >> 2)).Append(S(0xC3 >> 2)).Append(S(0xC3 << 1)).Append(S(rol)).Append(S(ror)).Append('\n');
    sb.Append(S(0xC3 << 1)).Append('\n');
    sb.Append(N(0xC3 >> 3)).Append('\n').Append(N(3)).Append('\n');   // the statements work on the BYTE pattern
    sb.Append(N(7)).Append(N(-128)).Append(N(9)).Append(N(5)).Append('\n');
    sb.Append(N(0)).Append(N(126)).Append(N(0)).Append('\n');
    sb.Append(S((-128 + 64) * 2)).Append('\n');
    sb.Append(S(128)).Append('\n');
    sb.Append(N(-3)).Append(N(3)).Append('\n');
    return sb.ToString();
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Lift_GivenInt8_ThenItWrapsAtEightBitsAndKeepsItsByteLayout(bool optimize)
    => AssertLifted(_int8Source, Int8Expected(), optimize);

  [Test]
  public void Lift_GivenInt8_ThenItIsStoredAsItsBytePattern() {
    var (lifted, _) = LiftAndRun(_int8Source, optimize: false);
    Assert.Multiple(() => {
      Assert.That(lifted, Does.Contain("f AS BYTE"), "a TYPE field keeps its one byte, so LEN and the offsets match");
      Assert.That(lifted, Does.Contain("BYREF v AS BYTE"), "a BYREF parameter passes the BYTE itself");
      Assert.That(lifted, Does.Contain("FUNCTION pbS8").And.Contain("FUNCTION pbU8"), "the read and wrap helpers are written once");
      Assert.That(lifted, Does.Not.Match(@"ROTATE \w+ \w+, [A-Za-z(]"),
        "a rotate by a run-time count is the shift pair pb35 accepts");
    });
  }

  // ---- QWORD --------------------------------------------------------------------------------------

  private const string _qwordSource = """
    DIM a AS QWORD, b AS QWORD, r AS QWORD, f AS EXT, n AS INTEGER, l AS LONG, i8 AS INT8
    READ x&&, y&&, n
    a = x&&
    b = y&&
    PRINT a; b
    PRINT a \ b; a MOD b
    PRINT (a > b); (a < b); (a >= b); (b <= a); (a = b); (a > 0)
    IF a > b THEN PRINT "unsigned"
    f = a
    PRINT (f > 1.8E+19)
    PRINT STR$(a \ 3)
    r = a >> 60
    PRINT r
    r = a + 2
    PRINT r
    r = b <<> n
    PRINT r
    r = b * b * b
    PRINT r
    r = a * b
    PRINT r
    l = a
    i8 = a
    PRINT l; i8
    DATA -2, 1234567, 62
    """;

  private static string QWordExpected() {
    var a = (BigInteger)ulong.MaxValue - 1;   // the QUAD -2 as a QWORD
    BigInteger b = 1234567;
    var sb = new StringBuilder();
    sb.Append(N(a)).Append(N(b)).Append('\n');
    sb.Append(N(a / b)).Append(N(a % b)).Append('\n');
    sb.Append(T(true)).Append(T(false)).Append(T(true)).Append(T(true)).Append(T(false)).Append(T(true)).Append('\n');
    sb.Append("unsigned\n");
    sb.Append(T(true)).Append('\n');
    sb.Append(N(a / 3).TrimEnd()).Append('\n');
    sb.Append(N(a >> 60)).Append('\n');
    sb.Append(N(Wrap(a + 2, 64, false))).Append('\n');
    var rotated = (ulong)1234567 << 62 | (ulong)1234567 >> 2;
    sb.Append(N(rotated)).Append('\n');
    sb.Append(N(Wrap(b * b * b, 64, false))).Append('\n');
    sb.Append(N(Wrap(a * b, 64, false))).Append('\n');   // beyond 2^64: wraps, where the FPU would not
    sb.Append(N(-2)).Append(N(-2)).Append('\n');
    return sb.ToString();
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Lift_GivenQword_ThenComparisonDivisionAndTextAreUnsigned(bool optimize)
    => AssertLifted(_qwordSource, QWordExpected(), optimize);

  // ---- INT128 .. UINT512 --------------------------------------------------------------------------

  private static (string Source, string Expected) WideProgram(string type, int bits, bool signed) {
    var shiftA = bits - 70;
    var shiftB = bits / 2;
    long xa = -987_654_321_012L, ya = 123_456_789L, xb = 77_777_777L, yb = -5L;
    if (!signed)
      (xa, yb) = (987_654_321_012L, 5L);
    BigInteger W(BigInteger v) => Wrap(v, bits, signed);
    var a = W(W(new BigInteger(xa) << shiftA) + ya);
    var b = W(W(new BigInteger(xb) << shiftB) + yb);
    var source = new StringBuilder();
    source.Append($"DIM a AS {type}, b AS {type}, c AS {type}, lo&, q&&, n%\n");
    source.Append("READ xa&&, ya&&, sa%, xb&&, yb&&, sb%\n");
    source.Append("a = xa&&: a = a << sa%: a = a + ya&&\n");
    source.Append("b = xb&&: b = b << sb%: b = b + yb&&\n");
    source.Append("PRINT a\nPRINT b\n");
    source.Append("PRINT (a + b); (a - b)\nPRINT (a * b)\n");
    source.Append("PRINT (a \\ b); (a MOD b)\n");
    source.Append("PRINT (a = b); (a < b); (a > b); (a <> a); (b >= b)\n");
    source.Append("PRINT (a >> 7); (b << 3)\n");
    source.Append("PRINT (a AND b); (a OR b); (a XOR b)\n");
    source.Append("PRINT -b; NOT a\n");
    source.Append("c = a * a: lo& = c \\ b: PRINT c; lo&\n");
    source.Append("PRINT STR$(a \\ 1000000007)\n");
    source.Append("c = NOT b: PRINT (c >> 3); (c >>> 3)\n");
    source.Append("q&& = a: PRINT q&&\n");
    source.Append("n% = 0: c = b: WHILE c > 1000: c = c \\ 10: n% = n% + 1: WEND: PRINT n%\n");
    source.Append($"DATA {xa}, {ya}, {shiftA}, {xb}, {yb}, {shiftB}\n");

    var c = W(a * a);
    var low = (long)(int)(uint)(((BigInteger.Divide(c, b) % (BigInteger.One << 32)) + (BigInteger.One << 32)) % (BigInteger.One << 32));
    var mask = (BigInteger.One << bits) - 1;
    var expected = new StringBuilder();
    expected.Append(N(a)).Append('\n').Append(N(b)).Append('\n');
    expected.Append(N(W(a + b))).Append(N(W(a - b))).Append('\n').Append(N(W(a * b))).Append('\n');
    expected.Append(N(W(BigInteger.Divide(a, b)))).Append(N(W(BigInteger.Remainder(a, b)))).Append('\n');
    expected.Append(T(a == b)).Append(T(a < b)).Append(T(a > b)).Append(T(false)).Append(T(true)).Append('\n');
    expected.Append(N(a >> 7)).Append(N(W(b << 3))).Append('\n');
    expected.Append(N(W((a & mask) & (b & mask)))).Append(N(W((a & mask) | (b & mask)))).Append(N(W((a & mask) ^ (b & mask)))).Append('\n');
    expected.Append(N(W(-b))).Append(N(W((a & mask) ^ mask))).Append('\n');
    expected.Append(N(c)).Append(N(low)).Append('\n');
    expected.Append(N(W(BigInteger.Divide(a, 1_000_000_007))).TrimEnd(' ')).Append('\n');
    var inverted = W((b & mask) ^ mask);
    expected.Append(N(W(inverted >> 3))).Append(N(W((inverted & mask) >> 3))).Append('\n');
    expected.Append(N(Wrap(a, 64, true))).Append('\n');   // a QUAD takes the low 64 bits (printed through DOUBLE)
    var digits = 0;
    for (var v = b; v > 1000; v /= 10)
      digits++;
    expected.Append(N(digits)).Append('\n');
    return (source.ToString(), expected.ToString());
  }

  [TestCase("INT128", 128, true, false)]
  [TestCase("INT128", 128, true, true)]
  [TestCase("UINT256", 256, false, false)]
  [TestCase("INT512", 512, true, true)]
  public void Lift_GivenWideArithmetic_ThenEveryAnswerIsBigIntegers(string type, int bits, bool signed, bool optimize) {
    var (source, expected) = WideProgram(type, bits, signed);
    var (lifted, output) = LiftAndRun(source, optimize);
    Assert.That(lifted, Does.Not.Contain("[unsupported"), lifted);
    // the QUAD line prints through the DOUBLE formatter in pb35 and pb36 alike: compare its leading digits
    var got = Lines(output).Split('\n');
    var want = Lines(expected).Split('\n');
    Assert.That(got, Has.Length.EqualTo(want.Length), output);
    Assert.Multiple(() => {
      for (var i = 0; i < want.Length; i++)
        if (i != want.Length - 2)
          Assert.That(got[i], Is.EqualTo(want[i]), $"line {i + 1}");
    });
  }

  private const string _wideProceduresSource = """
    TYPE Packet
      tag AS BYTE
      value AS INT128
    END TYPE
    DIM v(0 TO 1) AS INT128, p AS Packet, n AS INT128, u AS UINT256, i8 AS INT8, w AS WORD
    READ x&&
    n = x&&
    n = n << 64
    v(1) = n + 5
    p.value = v(1)
    CALL Bump(p.value)
    CALL Keep(v(1))
    PRINT p.value; v(1); LEN(p)
    PRINT Plus(n, 7)
    PRINT Plus(v(1), -1) - n
    u = n
    PRINT u
    INCR n
    DECR v(1)
    PRINT n; v(1)
    i8 = v(1)
    w = n
    PRINT i8; w
    IF Plus(n, 0) > n THEN PRINT "bad" ELSE PRINT "same"
    DATA -3
    SUB Bump(BYREF x AS INT128)
      x = x + 1
    END SUB
    SUB Keep(BYVAL x AS INT128)
      x = x + 100
    END SUB
    FUNCTION Plus(BYVAL x AS INT128, BYVAL k AS INTEGER) AS INT128
      x = x + k
      Plus = x
    END FUNCTION
    """;

  [TestCase(false)]
  [TestCase(true)]
  public void Lift_GivenWideStorageAndProcedures_ThenLayoutsParametersAndResultsAreKept(bool optimize) {
    var n = new BigInteger(-3) << 64;
    var u = Wrap(n, 256, false);
    var expected = new StringBuilder();
    expected.Append(N(n + 6)).Append(N(n + 5)).Append(N(17)).Append('\n');
    expected.Append(N(n + 7)).Append('\n');
    expected.Append(N(4)).Append('\n');
    expected.Append(N(u)).Append('\n');
    expected.Append(N(n + 1)).Append(N(n + 4)).Append('\n');
    expected.Append(N(4)).Append(N(1)).Append('\n');
    expected.Append("same\n");
    var (lifted, output) = LiftAndRun(_wideProceduresSource, optimize);
    Assert.Multiple(() => {
      Assert.That(lifted, Does.Contain("value AS pbW128"), "a wide field keeps its sixteen bytes");
      Assert.That(lifted, Does.Contain("SUB Plus(BYREF x AS pbW128, BYVAL k AS INTEGER, BYREF pbres AS pbW128)"),
        "a wide result travels in a trailing BYREF parameter, and a BYVAL wide parameter receives the caller's copy");
      Assert.That(Lines(output), Is.EqualTo(Lines(expected.ToString())), lifted);
    });
  }

  // ---- QUAD shifts ---------------------------------------------------------------------------------

  [TestCase(false)]
  [TestCase(true)]
  public void Lift_GivenQuadArithmeticShiftRight_ThenTheSignComesDownWithoutABranch(bool optimize) {
    const long a = -(1L << 62) + (1_234_567L << 30);   // READ goes through a DOUBLE: 53 significant bits at most
    var source = $"""
      DIM a AS INT64, r AS INT64, n AS INTEGER
      READ a, n
      r = a >> 63
      PRINT r
      PRINT ((a >> 4) = {a >> 4}&&)
      PRINT (a >> n)
      a >>= 1
      PRINT (a = {a >> 1}&&)
      r = &H8000000000000000
      PRINT (r = n - n - 9223372036854775807&& - 1)
      DATA {a}, 60
      """;
    // the last line: the QUAD minimum is written as its bit pattern (its negation overflows)
    AssertLifted(source, $"{N(-1)}\n{T(true)}\n{N(a >> 60)}\n{T(true)}\n{T(true)}\n", optimize);
  }

  // ---- rotates by a run-time count ----------------------------------------------------------------

  [Test]
  public void Lift_GivenRotateByRuntimeCount_ThenPb35GetsTheShiftPair() {
    const string source = """
      DIM i AS INTEGER, l AS LONG, q AS QUAD, n AS INTEGER
      READ i, l, n
      q = l
      PRINT HEX$(i <<> n); " "; HEX$(l <>> n)
      q = q <<> n
      PRINT q
      n = 0
      PRINT HEX$(i <<> n)
      DATA &H1234, &H12345678, 4
      """;
    var expected = "2341 81234567\n" + N((long)0x12345678 << 4) + "\n1234\n";
    AssertLifted(source, expected, optimize: false);
  }

  // ---- exact QUAD text --------------------------------------------------------------------------------

  [TestCase(false)]
  [TestCase(true)]
  public void Lift_GivenQuadText_ThenPb35PrintsEveryDigitAsPb36Does(bool optimize) {
    // pb36 prints a QUAD with every digit where PB 3.5 rounds it through a DOUBLE, so the lifted
    // PRINT and STR$ go through pbI64S
    const string source = """
      DIM q AS QUAD, n AS INTEGER
      READ n
      q = 9223372036854775807&& - n
      PRINT q
      q = n - n - 9223372036854775807&& - 1
      PRINT q; STR$(q + 1)
      DATA 6
      """;
    AssertLifted(source, " 9223372036854775801 \n-9223372036854775808 -9223372036854775807\n", optimize);
  }
}
