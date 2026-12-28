using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #960: <c>EXIT IF</c> parsed, but lowering searched only the loop stack, which never held an
/// IF, so every <c>EXIT IF</c> failed with "outside a matching loop". It leaves the innermost block IF;
/// a single-line IF is a statement, not a block, so an <c>EXIT IF</c> in one leaves the block around it.
/// </summary>
[TestFixture]
public sealed class ExitIfTests {

  private const string _ISSUE = """
    n = 3
    IF n = 3 THEN
      PRINT "in if";
      EXIT IF
      PRINT "never";
    END IF
    PRINT "after"
    """;

  private const string _ARMS = """
    DECLARE SUB T(BYVAL n AS INTEGER)
    SUB T(BYVAL n AS INTEGER)
      IF n = 1 THEN
        PRINT "a";
        IF n > 0 THEN EXIT IF
        PRINT "x";
      ELSEIF n = 2 THEN
        PRINT "b";
        EXIT IF
        PRINT "x";
      ELSE
        PRINT "c";
        IF n = 3 THEN
          PRINT "d";
          EXIT IF
          PRINT "x";
        END IF
        PRINT "e";
      END IF
      PRINT "|";
    END SUB
    T 1
    T 2
    T 3
    PRINT
    """;

  private const string _LOOPS = """
    FOR i = 1 TO 3
      IF i = 2 THEN
        PRINT "skip";
        ITERATE
      END IF
      PRINT i;
    NEXT
    k = 0
    DO
      k = k + 1
      IF k = 2 THEN
        EXIT DO
      END IF
    LOOP
    PRINT k;
    IF k = 2 THEN
      FOR j = 1 TO 5
        IF j = 2 THEN EXIT IF
        PRINT "j"; j;
      NEXT
      PRINT "never";
    END IF
    PRINT "end"
    """;

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Compile_GivenTheIssueProgram_ThenExitIfLeavesTheBlock(Dialect dialect, bool optimize)
    => AssertRuns(_ISSUE, dialect, optimize, "in ifafter\n");

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Compile_GivenExitIfInEveryArm_ThenTheInnermostBlockIsLeft(Dialect dialect, bool optimize)
    => AssertRuns(_ARMS, dialect, optimize, "a|b|cde|\n");

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Compile_GivenLoopsAroundAndInsideABlockIf_ThenLoopExitsStepOverIt(Dialect dialect, bool optimize)
    => AssertRuns(_LOOPS, dialect, optimize, " 1 skip 3  2 j 1 end\n");

  [TestCase("EXIT IF", Dialect.Pb35)]
  [TestCase("x = 1\nIF x THEN EXIT IF", Dialect.Pb35)]
  [TestCase("x = 1\nIF x THEN EXIT IF", Dialect.Pb36)]
  public void Parse_GivenExitIfOutsideABlockIf_ThenRefused(string source, Dialect dialect) {
    var e = Assert.Throws<ParserException>(() => Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect));
    Assert.That(e!.Message, Does.Contain("EXIT IF outside a block IF"));
  }

  private static void AssertRuns(string source, Dialect dialect, bool optimize, string expected) {
    var image = IssueProgram.Build(source, dialect, optimize);
    Assert.That(Cpu8086.Run(image).Output.Replace("\r", ""), Is.EqualTo(expected));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)), Is.EqualTo(DosBoxRunner.Normalize(expected)));
  }
}
