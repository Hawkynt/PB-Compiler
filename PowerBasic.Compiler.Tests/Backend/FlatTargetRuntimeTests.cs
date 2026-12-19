using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Portable-runtime entries whose answers are the DOS runtime's by definition - RND's sequence,
/// ROUND, how an EXT prints, TAB and INPUT in a file - on x86-32, x64, the 6502 and DOS, each held
/// to DOS's output (<see cref="FlatTargets"/>).
/// </summary>
[TestFixture]
public sealed class FlatTargetRuntimeTests {

  private static readonly (string Name, string Source, string Expected)[] _programs = [
    ("rnd-sequence", """
      FOR i% = 1 TO 4
        PRINT RND
      NEXT
      RANDOMIZE 7
      PRINT RND; RND(1, 6); RND(1, 6); RND(-3, 3)
      """, " .08938599\n .8693542\n .36026\n .1998291\n .5970459  2  2  1"),
    ("round-and-ext", """
      DIM e AS EXT
      e = 2 / 3
      PRINT e; ROUND(2.5, 0); ROUND(-2.5, 0); ROUND(1.2345, 2)
      """, " .666666666666667  3 -3  1.23"),
    ("quotient-and-remainder", """
      FOR i% = 1 TO 4
        READ n&, d&
        q& = n& \ d&
        PRINT "q";
        r& = n& MOD d&
        PRINT q&; r&
      NEXT
      DATA 17, 5, -17, 5, 17, -5, -2147483647, -1
      """, "q 3  2\nq-3 -2\nq-3  2\nq 2147483647  0"),
    ("empty-string-identities", """
      READ t$
      u$ = t$ + ""
      v$ = "" + t$
      w$ = SPACE$(0) + STRING$(0, 65)
      PRINT u$; v$; LEN(w$); "|"; w$; "|"
      FOR i% = 1 TO 300
        u$ = u$ + ""
      NEXT
      PRINT u$
      DATA abc
      """, "abcabc 0 ||\nabc"),
    ("known-bits", """
      FOR i% = 1 TO 3
        READ n%
        PRINT (n% * 4) AND 3; (n% AND 7) AND 15; (n% AND 7) MOD 16; (n% * 3) AND 1;
        IF (n% AND 12) = 5 THEN PRINT "never";
        IF (n% AND 12) = 4 THEN PRINT "four";
        PRINT
      NEXT
      DATA 13, -6, 4
      """, " 0  5  5  1\n 0  2  2  0\n 0  4  4  0 four"),
    ("file-ext-tab-input", """
      DIM e AS EXT, n%
      e = 1 / 7
      OPEN "T.TXT" FOR OUTPUT AS #1
      PRINT #1, "a"; TAB(6); "b"; e
      PRINT #1, "c"; SPC(3); "d"
      PRINT #1, "word,"; 42
      CLOSE #1
      OPEN "T.TXT" FOR INPUT AS #1
      LINE INPUT #1, s$
      LINE INPUT #1, t$
      INPUT #1, w$, n%
      CLOSE #1
      KILL "T.TXT"
      PRINT s$
      PRINT t$
      PRINT w$; n% + 1
      """, "a    b .142857142857143\nc   d\nword 43"),
    // $STRING 8 caps a string at 8174 bytes; one more is error 15, built or appended (DIFF20)
    ("string-length-limit", """
      $STRING 8
      ON ERROR GOTO TrapBig
      ok$ = STRING$(8174, "x")
      PRINT LEN(ok$)
      big$ = STRING$(8175, "x")
      AfterBig:
      PRINT e%; LEN(big$)
      e% = 0
      ON ERROR GOTO TrapAppend
      ok$ = ok$ + "y"
      AfterAppend:
      PRINT e%; LEN(ok$)
      END
      TrapBig:
      e% = ERR
      RESUME AfterBig
      TrapAppend:
      e% = ERR
      RESUME AfterAppend
      """, " 8174\n 15  0\n 15  8174"),
    // SCREEN 0 asks for the text mode a program already has, which changes nothing; the cursor stays
    // where LOCATE put it (CONSET, DEFSEG)
    ("screen-text-mode", """
      LOCATE 3, 2
      SCREEN 0
      r% = CSRLIN
      SCREEN 0, 0
      PRINT r%; CSRLIN
      """, " 3  3"),
    // ABS of an EXTENDED clears its sign, a negative zero's included (EXTABS)
    ("ext-abs", """
      DIM x AS EXT, y AS EXT
      x = -1.25##
      PRINT ABS(x); ABS(x) + ABS(x)
      x = 0##
      POKE VARPTR(x) + 9, 128
      y = ABS(x)
      PRINT PEEK(VARPTR(y) + 9)
      """, " 1.25  2.5\n 0"),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from platform in FlatTargets.Platforms
       from program in _programs
       select new TestCaseData(platform, program.Name).SetName($"Run_GivenARuntimeEntry_ThenItMatchesDos({platform}, {program.Name})");

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenARuntimeEntry_ThenItMatchesDos(string platform, string name) {
    if (platform == "dos" && name == "round-and-ext")
      FpuAssume.RequireExtendedPrecision();

    var (_, source, expected) = _programs.Single(program => program.Name == name);

    Assert.That(Vice.Normalize(FlatTargets.Run(platform, source)), Is.EqualTo(expected));
  }
}
