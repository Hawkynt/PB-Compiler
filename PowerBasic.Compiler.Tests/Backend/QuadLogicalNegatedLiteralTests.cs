using System.Text;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A logical operator (<c>AND OR XOR EQV IMP</c>) with a QUAD on one side and a negated literal on the
/// other (#939). PB negates in floating point, so <c>-1</c> is a SINGLE, and a floating operand made the
/// binder type the operator LONG - which cut the QUAD to its low half. Genuine PBC 3.50 works on all
/// 64 bits.
///
/// <para>
/// The oracle program is the issue's, verbatim; its three lines are what genuine PBC 3.50 wrote in
/// DOSBox. The sweep compares each operator against the same operator over a QUAD variable holding the
/// literal, which is the integer-by-integer path that was already right: the QUAD's high half is
/// non-zero, so a 32-bit operator differs from it.
/// </para>
/// </summary>
[TestFixture]
public sealed class QuadLogicalNegatedLiteralTests {

  private static byte[] Compile(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return image;
  }

  // The issue's program, verbatim. Genuine PBC 3.50 in DOSBox wrote the three lines of _ORACLE.
  private const string _ISSUE = """
    DIM q AS QUAD, r AS QUAD
    OPEN "RESULT.TXT" FOR OUTPUT AS #1
    q = 1203490891
    q = q * 65536 * 65536 + 12345
    r = q XOR (-1): PRINT #1, "x-1"; r + q
    r = q AND (-1): PRINT #1, "a-1"; r - q
    r = (-1) XOR q: PRINT #1, "lx"; r + q
    CLOSE #1
    """;

  private const string _ORACLE = "x-1-1 \r\na-1 0 \r\nlx-1 \r\n";

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Run_GivenTheIssueProgram_ThenMatchesGenuinePbc(Dialect dialect, bool optimize) {
    var image = Compile(_ISSUE, dialect, optimize);

    Assert.That(Cpu8086.Run(image, exactFloatingPoint: true).FileContent("RESULT.TXT"), Is.EqualTo(_ORACLE));
  }

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb36, true)]
  public void DosBox_GivenTheIssueProgram_ThenMatchesGenuinePbc(Dialect dialect, bool optimize) {
    var image = Compile(_ISSUE, dialect, optimize);

    Assert.That(DosBoxRunner.RunWithFiles(image, ["RESULT.TXT"]).Files.GetValueOrDefault("RESULT.TXT"), Is.EqualTo(_ORACLE));
  }

  private static readonly string[] _operators = ["XOR", "AND", "OR", "EQV", "IMP"];

  // -1, -2 and -70000 are the issue's; -32768 is the INTEGER boundary and -32769 just past it. 5 is a
  // positive literal, an integer already, so that class was right before the fix and must stay so.
  private static readonly string[] _literals = ["(-1)", "(-2)", "(-70000)", "(-32768)", "(-32769)", "-1", "5"];

  /// <summary>
  /// Every operator with each literal on either side, against the same operator over a QUAD variable
  /// <c>m</c> holding the literal, and over a LONG variable <c>l</c> holding it (already right: a LONG
  /// widens to the QUAD). A SINGLE variable <c>f</c> is the floating operand that is not a literal: pb36's
  /// exact arithmetic types <c>-1</c> as an INTEGER, so on pb36 the SINGLE is the case that was cut.
  /// A line names each disagreeing case; a correct program prints only <c>done</c>.
  /// The QUAD comes from a function so the optimizer cannot fold the operator away.
  /// </summary>
  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Run_GivenEachOperatorAndANegatedLiteral_ThenWorksOnAllSixtyFourBits(Dialect dialect, bool optimize) {
    // one program per operator: all five in one unoptimized image come near the 64 KiB segment
    var disagreements = new List<string>();
    foreach (var op in _operators) {
      var source = new StringBuilder("""
        DECLARE FUNCTION N&&(BYVAL k AS LONG)
        FUNCTION N&&(BYVAL k AS LONG)
          DIM t AS QUAD
          t = 1203490891
          N&& = t * 65536 * 65536 + k
        END FUNCTION
        DIM q AS QUAD, m AS QUAD, l AS LONG, f AS SINGLE
        q = N&&(12345)

        """);
      foreach (var literal in _literals) {
        source.Append($"m = {literal}: l = {literal}: f = {literal}\n");
        source.Append($"IF (q {op} {literal}) <> (q {op} m) THEN PRINT \"q {op} {literal}\"\n");
        source.Append($"IF ({literal} {op} q) <> (m {op} q) THEN PRINT \"{literal} {op} q\"\n");
        source.Append($"IF (q {op} l) <> (q {op} m) THEN PRINT \"q {op} long {literal}\"\n");
        source.Append($"IF (f {op} q) <> (m {op} q) THEN PRINT \"single {literal} {op} q\"\n");
      }
      source.Append("PRINT \"done\"\n");
      var output = DosBoxRunner.Normalize(Cpu8086.Run(Compile(source.ToString(), dialect, optimize), exactFloatingPoint: true).Output).Trim();
      disagreements.AddRange(output.Split('\n').Where(line => line != "done"));
      Assert.That(output, Does.EndWith("done"), op);
    }

    Assert.That(disagreements, Is.Empty);
  }

  /// <summary>
  /// The values themselves, so the sweep's reference path is pinned too. The QUAD's high half is
  /// 1203490891 and its low half 12345; each line is small only when the high half took part.
  /// <c>(-70000) IMP q</c> is <c>69999 OR q</c>, so <c>r - q</c> is <c>69999 AND NOT 12345</c> = 65862.
  /// </summary>
  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Run_GivenANegatedLiteral_ThenTheHighHalfTakesPart(Dialect dialect, bool optimize) {
    const string source = """
      DECLARE FUNCTION N&&(BYVAL k AS LONG)
      FUNCTION N&&(BYVAL k AS LONG)
        DIM t AS QUAD
        t = 1203490891
        N&& = t * 65536 * 65536 + k
      END FUNCTION
      DIM q AS QUAD, r AS QUAD
      q = N&&(12345)
      r = q OR (-2): PRINT r
      r = q EQV (-1): PRINT r - q
      r = (-1) IMP q: PRINT r - q
      r = (-70000) IMP q: PRINT r - q
      r = (-32769) AND q: PRINT r - q
      r = q XOR (-32768): PRINT r XOR q
      """;

    var output = DosBoxRunner.Normalize(Cpu8086.Run(Compile(source, dialect, optimize), exactFloatingPoint: true).Output).Trim();

    Assert.That(output.Replace("\n", "|"), Is.EqualTo("-1| 0| 0| 65862| 0|-32768"));
  }
}
