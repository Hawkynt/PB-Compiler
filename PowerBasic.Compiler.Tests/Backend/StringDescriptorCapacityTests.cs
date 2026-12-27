using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #955: the string descriptor table had a fixed 512 entries, so a program could hold at most 511
/// strings at once however short they were. A self-contained program now keeps the table behind its
/// image, sized at link time from the room the 64 KiB segment leaves, so the string count is limited by
/// that room and the string space rather than by a fixed table.
/// </summary>
[TestFixture]
public sealed class StringDescriptorCapacityTests {

  private static void AssertRuns(string source, Dialect dialect, bool optimize, string expected, bool dosBox) {
    var image = IssueProgram.Build(source, dialect, optimize);
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, maxSteps: 400_000_000);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(cpu.Output.Replace("\r", ""), Is.EqualTo(expected));
    if (dosBox)
      Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)), Is.EqualTo(DosBoxRunner.Normalize(expected)));
  }

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Assign_Given701LiveStrings_ThenAllOfThemFit(Dialect dialect, bool optimize) => AssertRuns("""
    DIM a$(0 TO 700)
    FOR i& = 0 TO 700
      a$(i&) = "s" + LTRIM$(STR$(i&))
    NEXT
    PRINT a$(0); " "; a$(511); " "; a$(700)
    """, dialect, optimize, "s0 s511 s700\n", dosBox: true);

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Assign_Given2000LiveStrings_ThenAllOfThemFit(Dialect dialect, bool optimize) => AssertRuns("""
    DIM a$(1 TO 2000)
    FOR i% = 1 TO 2000
      a$(i%) = CHR$(65 + i% MOD 26)
    NEXT
    t& = 0
    FOR i% = 1 TO 2000
      t& = t& + ASC(a$(i%))
    NEXT
    PRINT t&
    """, dialect, optimize, $" {Enumerable.Range(1, 2000).Sum(i => 65 + i % 26)} \n", dosBox: false);

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Assign_GivenMoreStringsThanTheTableHolds_ThenItStopsWithOutOfStringSpace(Dialect dialect, bool optimize) => AssertRuns("""
    DIM a$(1 TO 12000)
    FOR i% = 1 TO 12000
      a$(i%) = "x"
    NEXT
    PRINT "all"
    """, dialect, optimize, "OUT OF STRING SPACE\n", dosBox: false);

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Assign_GivenAStackReservation_ThenTheTableStillHoldsMoreThan511Strings(Dialect dialect, bool optimize) => AssertRuns("""
    $STACK 8192
    DIM a$(0 TO 700)
    FOR i& = 0 TO 700
      a$(i&) = "s" + LTRIM$(STR$(i&))
    NEXT
    PRINT a$(700)
    """, dialect, optimize, "s700\n", dosBox: false);
}
