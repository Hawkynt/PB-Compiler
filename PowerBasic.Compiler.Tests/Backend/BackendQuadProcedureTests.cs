using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// QUAD values in procedures and in control flow, which the x86-16 back end used to refuse (#923,
/// #930): a QUAD narrowed to a LONG, a QUAD that meets from two paths, a comparison widened to a QUAD,
/// the PRINT of a QUAD computed at run time, and a BYVAL QUAD parameter stored unchanged.
///
/// <para>
/// Each program prints the eight bytes of its results through <c>PEEK</c> rather than through
/// <c>PRINT</c>, whose 15-digit formatter (QUIRKS.md) would hide the low bits. It runs on the
/// in-process CPU with exact 80-bit x87 arithmetic, once per dialect and once with the optimizer on.
/// </para>
/// </summary>
[TestFixture]
public sealed class BackendQuadProcedureTests {

  /// <summary>Prints the eight bytes of a QUAD, most significant first.</summary>
  private const string _dump = """
    DECLARE SUB DumpQ(BYVAL q AS QUAD)
    SUB DumpQ(BYVAL q AS QUAD)
      LOCAL c AS QUAD, s AS STRING, i AS INTEGER
      c = q
      DEF SEG = VARSEG(c)
      s = ""
      FOR i = 7 TO 0 STEP -1
        s = s + RIGHT$("0" + HEX$(PEEK(VARPTR(c) + i)), 2)
      NEXT i
      DEF SEG
      PRINT s
    END SUB

    """;

  private static readonly Dialect[] _dialects = [Dialect.Pb35, Dialect.Pb36];

  private static string Run(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image, exactFloatingPoint: true).Output.Trim().Replace("\r\n", "|");
  }

  private static IEnumerable<TestCaseData> Variants(string name, string source, string expected) {
    foreach (var dialect in _dialects)
      foreach (var optimize in new[] { false, true })
        yield return new TestCaseData(source, dialect, optimize, expected).SetName($"{name}({dialect}, optimize={optimize})");
  }

  private static IEnumerable<TestCaseData> Cases() {
    foreach (var data in Variants("TruncatedToALong", """
        DECLARE FUNCTION Hi&(BYVAL q AS QUAD)
        DECLARE FUNCTION Lo%(BYVAL q AS QUAD)
        FUNCTION Hi&(BYVAL q AS QUAD)
          Hi& = q \ 4294967296&&
        END FUNCTION
        FUNCTION Lo%(BYVAL q AS QUAD)
          LOCAL w AS WORD
          w = q AND 65535&&
          Lo% = w
        END FUNCTION
        PRINT Hi&(8589934592&&); Hi&(-4294967296&&); Lo%(65537&&)
        """, "2 -1  1"))
      yield return data;
    foreach (var data in Variants("ChangedUnderAnIf", _dump + """
        DECLARE FUNCTION Up&&(BYVAL q AS QUAD, BYVAL n AS LONG)
        FUNCTION Up&&(BYVAL q AS QUAD, BYVAL n AS LONG)
          IF n > 0 THEN q = q + 1
          Up&& = q
        END FUNCTION
        DumpQ Up&&(9223372036854775806&&, 1)
        DumpQ Up&&(-9223372036854775807&& - 1, 0)
        """, "7FFFFFFFFFFFFFFF|8000000000000000"))
      yield return data;
    foreach (var data in Variants("CarriedRoundALoop", _dump + """
        DECLARE FUNCTION Sum&&(BYVAL n AS LONG)
        FUNCTION Sum&&(BYVAL n AS LONG)
          LOCAL s AS QUAD, a AS QUAD, b AS QUAD, t AS QUAD, i AS LONG
          a = 4294967295&&
          b = 9007199254740993&&
          FOR i = 1 TO n
            t = a
            a = b
            b = t
            s = s + 1
          NEXT i
          Sum&& = a * 1000 + s
        END FUNCTION
        DumpQ Sum&&(3)
        DumpQ Sum&&(4)
        """, "7D000000000003EB|000003E7FFFFFC1C"))
      yield return data;
    foreach (var data in Variants("TruthWidened", _dump + """
        DECLARE FUNCTION F&&(BYVAL q AS QUAD, BYVAL x AS QUAD)
        FUNCTION F&&(BYVAL q AS QUAD, BYVAL x AS QUAD)
          LOCAL h AS QUAD
          h = 4294967296&&
          h = h + (q < x)
          F&& = h
        END FUNCTION
        DumpQ F&&(1, 2)
        DumpQ F&&(2, 1)
        """, "00000000FFFFFFFF|0000000100000000"))
      yield return data;
    foreach (var data in Variants("PrintedAfterABranch", """
        DIM q AS QUAD, n AS LONG
        n = 1
        q = 5
        IF n > 0 THEN q = q + 1
        PRINT q
        """, "6"))
      yield return data;
    foreach (var data in Variants("ParameterStoredUnchanged", _dump + """
        DIM g AS SHARED QUAD
        DIM d(1) AS SHARED QUAD
        DECLARE SUB F(BYVAL v AS QUAD)
        DECLARE SUB Fill(a() AS QUAD, BYVAL v AS QUAD)
        SUB F(BYVAL v AS QUAD)
          g = v
        END SUB
        SUB Fill(a() AS QUAD, BYVAL v AS QUAD)
          a(1) = v
        END SUB
        CALL F(-5)
        CALL Fill(d(), 9223372036854775807&&)
        DumpQ g
        DumpQ d(1)
        """, "FFFFFFFFFFFFFFFB|7FFFFFFFFFFFFFFF"))
      yield return data;
    foreach (var data in Variants("ConvertedThroughAnExtExactly", _dump + """
        DIM q AS QUAD, e AS EXT, r AS QUAD
        q = 9007199254740993&&
        q = q + 2
        e = q
        r = e
        DumpQ r
        q = -9223372036854775807&& - 1
        e = q
        r = e
        DumpQ r
        """, "0020000000000003|8000000000000000"))
      yield return data;
  }

  [TestCaseSource(nameof(Cases))]
  public void Quad_GivenAProgram_WhenRun_ThenItPrintsTheExactBits(string source, Dialect dialect, bool optimize, string expected)
    => Assert.That(Run(source, dialect, optimize), Is.EqualTo(expected));

  /// <summary>The boundaries every operator is tried on: zero, one, both 32-bit edges, both 53-bit edges and both 64-bit ones.</summary>
  private static readonly long[] _boundaries = [
    0, 1, -1, int.MaxValue, (long)int.MaxValue + 2, uint.MaxValue, (long)uint.MaxValue + 2, -(long)uint.MaxValue - 2,
    (1L << 53) - 1, (1L << 53) + 1, -(1L << 53) - 1, long.MaxValue, long.MinValue,
  ];

  /// <summary>A QUAD literal for any value, the smallest one spelled as an expression because its magnitude is no QUAD.</summary>
  private static string Literal(long value) => value == long.MinValue ? "(-9223372036854775807&& - 1)" : $"{value}&&";

  /// <summary>
  /// The program for one operator: the boundaries go into an array through a loop, and a procedure
  /// that takes two QUADs by value prints the result of every pair the language defines - a sum, a
  /// difference or a product inside the QUAD range, a quotient or a remainder by anything but zero.
  /// </summary>
  private static (string Source, string Expected) OperatorProgram(string op) {
    var source = new System.Text.StringBuilder(_dump);
    source.AppendLine("DECLARE SUB Op(BYVAL a AS QUAD, BYVAL b AS QUAD)");
    source.AppendLine("SUB Op(BYVAL a AS QUAD, BYVAL b AS QUAD)");
    source.AppendLine(op switch {
      "<" or "=" or ">" => $"  IF a {op} b THEN PRINT \"T\" ELSE PRINT \"F\"",
      _ => $"  DumpQ a {op} b",
    });
    source.AppendLine("END SUB");
    source.AppendLine($"DIM v({_boundaries.Length - 1}) AS QUAD");
    for (var index = 0; index < _boundaries.Length; ++index)
      source.AppendLine($"v({index}) = {Literal(_boundaries[index])}");
    var expected = new List<string>();
    for (var i = 0; i < _boundaries.Length; ++i)
      for (var j = 0; j < _boundaries.Length; ++j) {
        Int128 a = _boundaries[i], b = _boundaries[j];
        Int128? result = op switch {
          "+" => a + b,
          "-" => a - b,
          "*" => a * b,
          "\\" when b != 0 => a / b,
          "MOD" when b != 0 => a % b,
          "AND" => a & b,
          "OR" => a | b,
          "XOR" => a ^ b,
          _ => null,
        };
        if (op is "<" or "=" or ">") {
          expected.Add(op switch { "<" => a < b, "=" => a == b, _ => a > b } ? "T" : "F");
          source.AppendLine($"Op v({i}), v({j})");
          continue;
        }
        if (result is not { } value || value < long.MinValue || value > long.MaxValue)
          continue;
        expected.Add(((long)value).ToString("X16"));
        source.AppendLine($"Op v({i}), v({j})");
      }
    return (source.ToString(), string.Join("|", expected));
  }

  private static IEnumerable<TestCaseData> Operators() {
    foreach (var op in new[] { "+", "-", "*", "\\", "MOD", "AND", "OR", "XOR", "<", "=", ">" }) {
      var (source, expected) = OperatorProgram(op);
      foreach (var data in Variants($"Operator {op}", source, expected))
        yield return data;
    }
  }

  [TestCaseSource(nameof(Operators))]
  public void Quad_GivenEveryBoundaryPair_WhenAnOperatorIsApplied_ThenTheBitsAreExact(string source, Dialect dialect, bool optimize, string expected)
    => Assert.That(Run(source, dialect, optimize), Is.EqualTo(expected));
}
