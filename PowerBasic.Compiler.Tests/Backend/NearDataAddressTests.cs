namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// PEEK and POKE at a VARPTR reach the variable itself, on every target and with the optimizer on and
/// off: the module's variables, shared and static ones, a procedure's locals and its caller's through
/// a BYREF parameter. DEF SEG elsewhere still names other memory.
/// </summary>
[TestFixture]
public sealed class NearDataAddressTests {

  private static readonly (string Name, string Source, string Expected)[] _programs = [
    ("module", """
      DIM a(3) AS INTEGER
      x% = 513: a(2) = 772
      PRINT PEEK(VARPTR(x%)); PEEK(VARPTR(x%) + 1); PEEK(VARPTR(a(2)))
      POKE VARPTR(x%), 7
      PRINT x%
      x% = 9
      PRINT PEEK(VARPTR(x%))
      """, " 1  2  4\n 519\n 9"),
    ("shared", """
      DIM g AS SHARED LONG
      g = 67305985
      Show
      PRINT g
      SUB Show
        STATIC s%
        s% = s% + 300
        PRINT PEEK(VARPTR(g) + 2); PEEK(VARPTR(s%))
        POKE VARPTR(g) + 3, 0
      END SUB
      """, " 3  44\n 197121"),
    ("locals", """
      v% = 258
      Inner v%, 3
      PRINT v%
      SUB Inner(p%, BYVAL depth%)
        LOCAL q%
        q% = depth% * 257
        IF depth% > 1 THEN Inner p%, depth% - 1
        POKE VARPTR(q%), PEEK(VARPTR(q%)) + 10
        PRINT q%; PEEK(VARPTR(p%) + 1)
        POKE VARPTR(p%), depth%
      END SUB
      """, " 267  1\n 524  1\n 781  1\n 259"),
    ("segments", """
      x% = 5
      DEF SEG = VARSEG(x%)
      PRINT PEEK(VARPTR(x%))
      DEF SEG = &H50
      POKE VARPTR(x%), 77
      PRINT x%; PEEK(VARPTR(x%))
      DEF SEG
      PRINT PEEK(VARPTR(x%))
      """, " 5\n 5  77\n 5"),
    ("handler", """
      ON ERROR GOTO Trap
      FOR i% = 1 TO 3
        Raise i%
      NEXT
      PRINT PEEK(VARPTR(i%))
      END
      Trap:
      PRINT "e";
      RESUME NEXT
      SUB Raise(BYVAL n%)
        LOCAL b%
        b% = n%
        PRINT PEEK(VARPTR(b%));
        ERROR 5
      END SUB
      """, " 1 e 2 e 3 e 4"),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from platform in FlatTargets.Platforms
       from program in _programs
       from optimize in (bool[])[true, false]
       select new TestCaseData(platform, program.Source, program.Expected, optimize)
         .SetName($"Peek_GivenAVarPtr_ThenReadsTheVariable({platform}, {program.Name}, {(optimize ? "optimized" : "faithful")})");

  [TestCaseSource(nameof(Cases))]
  public void Peek_GivenAVarPtr_ThenReadsTheVariable(string platform, string source, string expected, bool optimize)
    => Assert.That(Lines(FlatTargets.Run(platform, (optimize ? "" : "$OPTIMIZE OFF\n") + source)), Is.EqualTo(Lines(expected)));

  /// <summary>The printed lines without the blank PRINT leaves after a number and without the target's line ending.</summary>
  private static string[] Lines(string output)
    => output.TrimEnd().Split('\n').Select(line => line.Trim()).ToArray();
}
