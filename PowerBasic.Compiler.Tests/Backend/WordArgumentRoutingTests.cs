using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A string position or count computed from a LONG under pb36 (#1000). IrLowering widens it from a
/// word, <c>knownbits</c> used to drop that widening whenever its facts proved it lossless, and a later
/// pass that narrowed the loop's bound to a signed word compare left the counter's range unbounded -
/// so the x86-16 selector could no longer prove the bare 32-bit value fits its register, and the
/// procedure was not routed. The widening of a value handed only to run-time routines now stays.
/// </summary>
[TestFixture]
public sealed class WordArgumentRoutingTests {

  /// <summary>A loop over a string whose counter is also an address offset, as Polypiler's drivers copy bytes into a LONG.</summary>
  private static string Program(string statement) => $$"""
    DECLARE SUB P()
    SUB P()
      LOCAL k AS LONG, b AS STRING, a AS LONG
      b = "ABCD"
      DEF SEG = VARSEG(a)
      FOR k = 0 TO LEN(b) - 1
        POKE VARPTR(a) + k, 65 + k
        {{statement}}
      NEXT k
      DEF SEG
      PRINT a
    END SUB
    CALL P
    """;

  private static string Run(string source, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image).Output;
  }

  [TestCase("PRINT ASC(MID$(b, k + 1, 1));", TestName = "ASC of a one-character MID$")]
  [TestCase("PRINT ASC(MID$(b, k, 1));", TestName = "ASC of MID$ from position 0, which reads 0")]
  [TestCase("PRINT ASC(MID$(b, k + 2, 1));", TestName = "ASC of MID$ one past the end, which reads 0")]
  [TestCase("PRINT INSTR(k + 1, b, \"C\");", TestName = "INSTR from a computed start")]
  [TestCase("PRINT STRING$(k + 1, 66);", TestName = "STRING$ of a computed count")]
  [TestCase("PRINT SPACE$(k + 1); \"|\";", TestName = "SPACE$ of a computed count")]
  [TestCase("PRINT MID$(b, k + 1, 2);", TestName = "MID$ of a computed start")]
  public void Pb36_GivenALongPositionAlsoUsedAsAnAddress_ThenRoutesAndPrintsWhatPb35Prints(string statement) {
    var source = Program(statement);
    Assert.That(Run(source, Dialect.Pb36), Is.EqualTo(Run(source, Dialect.Pb35)));
  }

  [Test]
  public void Pb36_GivenAnIntegerPosition_ThenPrintsWhatPb35Prints() {
    var source = Program("PRINT ASC(MID$(b, CINT(k) + 1, 1));");
    Assert.That(Run(source, Dialect.Pb36), Is.EqualTo(Run(source, Dialect.Pb35)));
  }

  [Test]
  public void Pb36_GivenTheCopyOfPolypilersDriver_ThenTheBytesLandInTheLong() {
    var output = Run("""
      DECLARE SUB P()
      SUB P()
        LOCAL k AS LONG, b AS STRING, a AS LONG
        b = CHR$(1) + CHR$(2) + CHR$(0) + CHR$(0)
        DEF SEG = VARSEG(a)
        FOR k = 0 TO LEN(b) - 1
          POKE VARPTR(a) + k, ASC(MID$(b, k + 1, 1))
        NEXT k
        DEF SEG
        PRINT a
      END SUB
      CALL P
      """, Dialect.Pb36);
    Assert.That(output.Trim(), Is.EqualTo("513"));
  }

  [Test]
  public void Pb36_GivenAQuadPosition_ThenPrintsWhatPb35Prints() {
    var source = Program("LOCAL q AS QUAD\n    q = k + 1\n    PRINT ASC(MID$(b, q, 1));");
    Assert.That(Run(source, Dialect.Pb36), Is.EqualTo(Run(source, Dialect.Pb35)));
  }

  /// <summary>The last positions of the longest string (32 750 bytes) and the one just past it.</summary>
  [TestCase(32748, TestName = "Positions 32749 and 32750, the last characters of the longest string")]
  [TestCase(32749, TestName = "Positions 32750 and 32751, the last character and one past it")]
  public void Pb36_GivenAPositionAtTheLongestString_ThenPrintsWhatPb35Prints(int first) {
    var source = $$"""
      DECLARE SUB P()
      SUB P()
        LOCAL k AS LONG, b AS STRING, a AS LONG
        b = SPACE$(32748) + "YZ"
        DEF SEG = VARSEG(a)
        FOR k = {{first}} TO {{first + 1}}
          POKE VARPTR(a) + k - {{first}}, 65
          PRINT ASC(MID$(b, k + 1, 1));
        NEXT k
        DEF SEG
        PRINT a
      END SUB
      CALL P
      """;
    var pb35 = Run(source, Dialect.Pb35);
    Assert.That(Run(source, Dialect.Pb36), Is.EqualTo(pb35));
    Assert.That(pb35, Does.Contain("90"), "position 32750 reads Z");
  }

  [Test]
  public void Pb36_GivenAPositionNoRangeBounds_ThenStillRoutesAndPrintsWhatPb35Prints() {
    var source = """
      DECLARE SUB P()
      SUB P()
        LOCAL k AS LONG, b AS STRING, a AS LONG
        b = "ABCD"
        DEF SEG = VARSEG(a)
        FOR k = VAL("2") TO VAL("70000") STEP 69998
          POKE VARPTR(a), 65
          PRINT ASC(MID$(b, k, 1));
        NEXT k
        DEF SEG
        PRINT a
      END SUB
      CALL P
      """;
    Assert.That(Run(source, Dialect.Pb36), Is.EqualTo(Run(source, Dialect.Pb35)));
  }
}
