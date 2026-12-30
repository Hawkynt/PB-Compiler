using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #1000: a string position held in a LONG that is a loop counter and an address offset too. The
/// middle end proved the position fits a word and dropped the narrowing, a later pass turned the counter
/// into an unsigned word, and the x86-16 selector could no longer prove it, so the build failed. Every
/// program prints what its pb35 build prints.
/// </summary>
[TestFixture]
public sealed class StringPositionRoutingTests {

  private static readonly (string Name, string Source, string Expected, bool Pb35)[] _PROGRAMS = [
    ("the issue's program", """
      DECLARE SUB P()
      SUB P()
        LOCAL k AS LONG, b AS STRING, a AS LONG
        b = "ABCD"
        DEF SEG = VARSEG(a)
        FOR k = 0 TO LEN(b) - 1
          POKE VARPTR(a) + k, ASC(MID$(b, k + 1, 1))
        NEXT k
        DEF SEG
        PRINT a
      END SUB
      CALL P
      """, " 1145258561 \n", true),
    ("a string from a file of unknown length", """
      DECLARE SUB P(b AS STRING)
      SUB P(b AS STRING)
        LOCAL k AS LONG, a AS LONG
        DEF SEG = VARSEG(a)
        FOR k = 0 TO LEN(b) - 1
          POKE VARPTR(a) + k, ASC(MID$(b, k + 1, 1))
        NEXT k
        DEF SEG
        PRINT a
      END SUB
      DIM s AS STRING, i AS INTEGER
      FOR i = 65 TO 68
        s = s + CHR$(i)
      NEXT
      CALL P(s)
      """, " 1145258561 \n", true),
    ("an INTEGER index", """
      DIM k AS INTEGER, b AS STRING, a AS LONG
      b = "ABCD"
      DEF SEG = VARSEG(a)
      FOR k = 0 TO LEN(b) - 1
        POKE VARPTR(a) + k, ASC(MID$(b, k + 1, 1))
      NEXT
      DEF SEG
      PRINT a
      """, " 1145258561 \n", true),
    ("only the position", """
      DIM k AS LONG, b AS STRING
      b = "ABCD"
      FOR k = 0 TO LEN(b) - 1
        PRINT ASC(MID$(b, k + 1, 1));
      NEXT
      """, " 65  66  67  68 ", true),
    ("the other string functions", """
      DIM k AS LONG, b AS STRING, a AS LONG
      b = "ABCD"
      FOR k = 0 TO LEN(b) - 1
        a = VARPTR(b) + k
        PRINT LEFT$(b, k + 1); RIGHT$(b, k + 1); MID$(b, k + 1, k + 1); INSTR(k + 1, b, "C"); LEN(SPACE$(k + 1)); STRING$(k + 1, "x")
      NEXT
      """, "ADA 3  1 x\nABCDBC 3  2 xx\nABCBCDCD 3  3 xxx\nABCDABCDD 0  4 xxxx\n", true),
    ("the last position of the longest string", """
      DIM k AS LONG, b AS STRING
      b = STRING$(32749, "x") + "y"
      FOR k = 32748 TO 32749
        PRINT ASC(MID$(b, k + 1, 1));
      NEXT
      k = 0
      PRINT ASC(MID$(b, k + 1, 1)); ASC(MID$(b, k + 32750, 1))
      """, " 120  121  120  121 \n", true),
    ("a QWORD index", """
      DIM k AS QWORD, b AS STRING
      b = "ABCD"
      FOR k = 0 TO LEN(b) - 1
        PRINT ASC(MID$(b, k + 1, 1));
      NEXT
      """, " 65  66  67  68 ", false),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from program in _PROGRAMS
       from dialect in program.Pb35 ? new[] { Dialect.Pb35, Dialect.Pb36 } : [Dialect.Pb36]
       from optimize in new[] { false, true }
       select new TestCaseData(program.Source, program.Expected, dialect, optimize)
         .SetName($"Build_GivenALongStringPosition_ThenTheProcedureIsRouted({program.Name}, {dialect}, {optimize})");

  [TestCaseSource(nameof(Cases))]
  public void Build_GivenALongStringPosition_ThenTheProcedureIsRouted(string source, string expected, Dialect dialect, bool optimize) {
    var cpu = Cpu8086.Run(IssueProgram.Build(source, dialect, optimize), new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(cpu.Output.Replace("\r\n", "\n"), Is.EqualTo(expected));
  }
}
