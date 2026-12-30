namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A range the optimizer turned into a switch - <c>x &gt;= 1 AND x &lt;= 256</c>, <c>CASE 10 TO 90</c> - is
/// one range test on the flat targets, not a comparison per value, and takes the same values as before.
/// </summary>
[TestFixture]
public sealed class FlatTargetSwitchRangeTests {

  private static readonly (string Name, string Source, string Expected)[] _programs = [
    ("if", """
      DIM p(9) AS INTEGER
      p(0) = -32768: p(1) = -1: p(2) = 0: p(3) = 1: p(4) = 2: p(5) = 255: p(6) = 256: p(7) = 257: p(8) = 32767: p(9) = 100
      FOR i% = 0 TO 9
        IF p(i%) >= 1 AND p(i%) <= 256 THEN PRINT "y"; ELSE PRINT "n";
      NEXT
      """, "nnnyyyynny"),
    ("signed", """
      DIM p(8) AS INTEGER
      p(0) = -32768: p(1) = -101: p(2) = -100: p(3) = -1: p(4) = 0: p(5) = 100: p(6) = 101: p(7) = 32767: p(8) = 256
      FOR i% = 0 TO 8
        IF p(i%) >= -100 AND p(i%) <= 100 THEN PRINT "y"; ELSE PRINT "n";
      NEXT
      """, "nnyyyynnn"),
    ("limits", """
      DIM p(5) AS INTEGER
      p(0) = -32768: p(1) = -32700: p(2) = -32699: p(3) = 32699: p(4) = 32700: p(5) = 32767
      FOR i% = 0 TO 5
        SELECT CASE p(i%)
          CASE -32768 TO -32700: r% = 1
          CASE 32700 TO 32767: r% = 2
          CASE ELSE: r% = 3
        END SELECT
        PRINT r%;
      NEXT
      """, "1  1  3  3  2  2"),
    ("arms", """
      DIM p(9) AS INTEGER
      p(0) = 4: p(1) = 5: p(2) = 90: p(3) = 91: p(4) = 40: p(5) = 41: p(6) = 200: p(7) = 201: p(8) = 7: p(9) = 256 + 40
      FOR i% = 0 TO 9
        SELECT CASE p(i%)
          CASE 40: r% = r% + 1
          CASE 5 TO 90: r% = r% * 2
          CASE 7, 200: r% = r% + 100
          CASE ELSE: r% = r% + 3
        END SELECT
        PRINT r%;
      NEXT
      """, "3  6  12  15  16  32  132  135  270  273"),
    ("widths", """
      DIM b(3) AS BYTE, l(4) AS LONG
      b(0) = 0: b(1) = 200: b(2) = 255: b(3) = 199
      l(0) = 65546: l(1) = 10: l(2) = 60: l(3) = 61: l(4) = -10
      FOR i% = 0 TO 3
        SELECT CASE b(i%)
          CASE 200 TO 255: PRINT "y";
          CASE ELSE: PRINT "n";
        END SELECT
      NEXT
      FOR i% = 0 TO 4
        SELECT CASE l(i%)
          CASE 10 TO 60: PRINT "y";
          CASE ELSE: PRINT "n";
        END SELECT
      NEXT
      """, "nyynnyynn"),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from platform in FlatTargets.Platforms
       from program in _programs
       from optimize in (bool[])[true, false]
       select new TestCaseData(platform, program.Source, program.Expected, optimize)
         .SetName($"Run_GivenARangeOfCases_ThenItTakesExactlyItsValues({platform}, {program.Name}, {(optimize ? "optimized" : "faithful")})");

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenARangeOfCases_ThenItTakesExactlyItsValues(string platform, string source, string expected, bool optimize)
    => Assert.That(FlatTargets.Run(platform, (optimize ? "" : "$OPTIMIZE OFF\n") + source).Trim(), Is.EqualTo(expected));

  /// <summary>256 comparisons took 6 KB of a C64's memory, in every program with a TAB.</summary>
  [TestCase("PRINT TAB(10); \"x\"", 2600)]
  [TestCase("INPUT x%\nIF x% >= 1 AND x% <= 256 THEN PRINT \"y\"", 17000)]
  public void Compile_GivenARangeOf256Values_ThenTheC64ProgramStaysSmall(string source, int most) {
    var work = Directory.CreateTempSubdirectory("pbc-flat-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, source);
      Assert.That(PowerBasic.Compiler.Cli.Driver.Run(["--dialect", "pb36", "--platform", "6502", path], TextWriter.Null, TextWriter.Null), Is.Zero);
      Assert.That(new FileInfo(Path.ChangeExtension(path, ".PRG")).Length, Is.LessThan(most));
    } finally {
      work.Delete(recursive: true);
    }
  }
}
