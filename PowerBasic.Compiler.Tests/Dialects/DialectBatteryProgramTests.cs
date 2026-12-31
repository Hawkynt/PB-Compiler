using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Dialects;

/// <summary>
/// What the wider dialect batteries (#601: <c>FAM*.BAS</c>, <c>MS*.BAS</c> and <c>MBFSWAP.BAS</c> in <c>tests/diff</c>)
/// turned up, held to the answers GW-BASIC gives: arrays, <c>DATA</c> and the error model of a dialect, built
/// directly and through the PB 3.5 source the program is turned back into.
/// </summary>
[TestFixture]
public sealed class DialectBatteryProgramTests {

  private static readonly string[] _early = ["gw", "basica", "qb10", "qb20", "qb30"];
  private static readonly string[] _microsoft = [.. _early, "qbasic", "qb40", "qb45", "pds70", "pds71"];
  private static readonly string[] _all = [.. _microsoft, "tb10", "tb11", "pb21", "pb30", "pb35", "pb36"];
  private static readonly string[] _modes = ["--no-optimize", "--optimize", "round trip"];

  private static IEnumerable<object[]> In(string[] dialects)
    => from dialect in dialects from mode in _modes select new object[] { dialect, mode };

  private static IEnumerable<object[]> Early => In(_early);
  private static IEnumerable<object[]> Microsoft => In(_microsoft);
  private static IEnumerable<object[]> All => In(_all);

  private static void Compile(params string[] args) {
    var errors = new StringWriter();
    Assert.That(Driver.Run(args, TextWriter.Null, errors), Is.Zero, errors.ToString());
  }

  private static string Run(string source, string dialect, string mode) {
    var work = Directory.CreateTempSubdirectory("pbc-family-");
    try {
      string At(string name) => Path.Combine(work.FullName, name);
      File.WriteAllText(At("T.BAS"), source);
      if (mode == "round trip") {
        Compile("--dialect", dialect, "--emit-basic", At("T.BAS"), "-O", At("RT.BAS"));
        Compile("--dialect", "pb35", "--optimize", At("RT.BAS"), "-O", At("T.EXE"));
      } else
        Compile([.. (string[])["--dialect", dialect], .. mode == "-OZF" ? (string[])["--optimize", mode] : [mode], At("T.BAS"), "-O", At("T.EXE")]);
      return Cpu8086.Run(File.ReadAllBytes(At("T.EXE")), exactFloatingPoint: true).Output.Trim().Replace("\r\n", "|");
    } finally {
      work.Delete(recursive: true);
    }
  }

  [TestCaseSource(nameof(All))]
  public void Read_GivenAQuotedItem_ThenItsBlanksAndItsCommaBelongToIt(string dialect, string mode)
    => Assert.That(Run("""
      10 FOR I% = 1 TO 4
      20 READ A$
      30 PRINT "["; A$; "]"
      40 NEXT I%
      50 DATA "  one, two  " , "a:b", " ", last
      60 END
      """, dialect, mode), Is.EqualTo("[  one, two  ]|[a:b]|[ ]|[last]"));

  [TestCaseSource(nameof(All))]
  public void Read_GivenAnUnquotedItem_ThenOnlyTheBlanksAroundItGo(string dialect, string mode)
    => Assert.That(Run("""
      10 READ A$, B$, C$
      20 PRINT "["; A$; "]["; B$; "]["; C$; "]"
      30 DATA   two   words  , a - b , 12abc
      40 END
      """, dialect, mode), Is.EqualTo("[two   words][a - b][12abc]"));

  [TestCaseSource(nameof(Microsoft))]
  public void Data_GivenAColonOutsideQuotes_ThenTheRestOfTheLineRuns(string dialect, string mode)
    => Assert.That(Run("""
      10 DATA 4, five: X% = 6
      20 READ A%, B$
      30 PRINT A%; B$; X%
      40 END
      """, dialect, mode), Is.EqualTo("4 five 6"));

  [TestCaseSource(nameof(Microsoft))]
  public void Erl_GivenAHandlerWithLineNumbers_ThenItIsTheLineOfTheError(string dialect, string mode)
    => Assert.That(Run("""
      10 ON ERROR GOTO 100
      20 PRINT "go"
      30 ERROR 70
      40 ERROR 71
      50 END
      100 X% = ERL
      110 PRINT ERR; X%; ERL
      120 RESUME NEXT
      """, dialect, mode), Is.EqualTo("go| 70  30  30 | 71  40  40"));

  /// <summary>
  /// Under register pressure an element address was computed in AX between the address of a Microsoft Binary Format
  /// cell and the conversion called with it, so the term <c>J% / 2</c> was the last <c>K% / 4</c>.
  /// </summary>
  [TestCaseSource(nameof(EarlySpeed))]
  public void Store_GivenAnArrayOfFloatsFilledInANest_ThenEveryTermIsItsOwn(string dialect, string mode)
    => Assert.That(Run(_NEST, dialect, mode), Is.EqualTo("0  .25  .5  1  3.5"));

  private static IEnumerable<object[]> EarlySpeed => [.. Early, .. _early.Select(dialect => new object[] { dialect, "-OZF" })];

  // the empty loops are what makes the counters compete for registers
  private const string _NEST = """
    30 FOR I% = 0 TO 3
    40 FOR J% = 0 TO 4
    60 NEXT J%
    70 NEXT I%
    80 FOR J% = 4 TO 0 STEP -1
    100 NEXT J%
    120 FOR I% = 0 TO 2
    130 FOR J% = 0 TO 2
    140 FOR K% = 0 TO 2
    150 B!(I%, J%, K%) = I% + J% / 2 + K% / 4
    160 NEXT K%
    170 NEXT J%
    180 NEXT I%
    190 PRINT B!(0, 0, 0); B!(0, 0, 1); B!(0, 1, 0); B!(1, 0, 0); B!(2, 2, 2)
    210 FOR I% = 0 TO 10
    230 NEXT I%
    290 FOR I% = 1 TO 12
    310 NEXT I%
    330 FOR I% = 0 TO 5
    350 NEXT I%
    360 FOR I% = 0 TO 4
    370 FOR J% = I% + 1 TO 5
    390 NEXT J%
    400 NEXT I%
    410 FOR I% = 0 TO 5
    430 NEXT I%
    440 END
    """;

  [TestCaseSource(nameof(Early))]
  public void Swap_GivenFloatsInMicrosoftBinaryFormat_ThenTheyChangePlaces(string dialect, string mode)
    => Assert.That(Run("""
      10 DIM D#(3), S!(3)
      20 D#(1) = 1.5: D#(2) = -3: S!(1) = .25: S!(2) = 7
      30 SWAP D#(1), D#(2)
      40 SWAP S!(1), S!(2)
      50 A# = 5: B# = 6: E! = 7: F! = 8
      60 SWAP A#, B#: SWAP E!, F!: SWAP A#, A#
      70 PRINT D#(1); D#(2); S!(1); S!(2); A#; B#; E!; F!
      80 END
      """, dialect, mode), Is.EqualTo("-3  1.5  7  .25  6  5  8  7"));
}
