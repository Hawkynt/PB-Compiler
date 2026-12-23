using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Runtime;

/// <summary>
/// An x87 inline-assembler line with no floating policy uses the engine the compiler's own DOUBLE
/// arithmetic uses (#950). It used to select the software x87 engine for the rest of the emission,
/// which linked an emulator for one FSTCW and left the control word it read unrelated to the
/// hardware one the earlier code ran on.
/// </summary>
[TestFixture]
public sealed class InlineX87EngineSelectionTests {

  private static byte[] Compile(string source, bool optimize) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35);
    var model = Binder.Bind(unit, Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, Container = DosContainer.Exe };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return image;
  }

  private static string Procedure(string firstLine, string secondLine) => $"""
    DECLARE SUB S()
    CALL S
    END
    SUB S()
      LOCAL cw AS WORD, r AS DOUBLE
      {firstLine}
      {secondLine}
      PRINT cw
    END SUB
    """;

  [TestCase(false, "r = 1 / 3")]
  [TestCase(true, "r = 1 / 3")]
  [TestCase(false, "r = 1")]
  [TestCase(true, "r = 1")]
  public void Compile_GivenOneFstcwBesideDoubleArithmetic_ThenCostsOnlyItsOwnBytes(bool optimize, string arithmetic) {
    var withAsm = Compile(Procedure("! fstcw cw", arithmetic), optimize);
    // The control is an integer line of the same shape, so the procedure is just as opaque to the
    // optimizer and the difference is the floating engine alone.
    var withoutAsm = Compile(Procedure("! mov cw, ax", arithmetic), optimize);

    Assert.That(withAsm.Length - withoutAsm.Length, Is.LessThanOrEqualTo(16),
      $"{withAsm.Length} bytes with the FSTCW, {withoutAsm.Length} without");
  }

  // Rounding control set to "up" moves 1/3 from ...5555h to ...5556h: the control word written by
  // the inline FLDCW is the one the compiled division runs under.
  private const string _DIVIDE = """
    DECLARE FUNCTION DivD#(BYVAL a AS DOUBLE, BYVAL b AS DOUBLE)
    OPEN "Q.BIN" FOR OUTPUT AS #1
    PRINT #1, MKD$(DivD#(1#, 3#));
    CLOSE #1
    END
    FUNCTION DivD#(BYVAL a AS DOUBLE, BYVAL b AS DOUBLE)
      LOCAL saved AS WORD, cw AS WORD, r AS DOUBLE
      ! fstcw saved
      cw = CONTROL
      ! fldcw cw
      r = a / b
      ! fldcw saved
      DivD# = r
    END FUNCTION
    """;

  [TestCase(false, "(saved AND &HF3FF) OR &H800", new byte[] { 0x56, 0x55, 0x55, 0x55, 0x55, 0x55, 0xD5, 0x3F })]
  [TestCase(true, "(saved AND &HF3FF) OR &H800", new byte[] { 0x56, 0x55, 0x55, 0x55, 0x55, 0x55, 0xD5, 0x3F })]
  [TestCase(false, "saved", new byte[] { 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0xD5, 0x3F })]
  [TestCase(true, "saved", new byte[] { 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0xD5, 0x3F })]
  public void Run_GivenAControlWordBracketedDivision_ThenTheQuotientRoundsInThatMode(bool optimize,
      string controlWord, byte[] expected) {
    var image = Compile(_DIVIDE.Replace("CONTROL", controlWord, StringComparison.Ordinal), optimize);

    Assert.That(Cpu8086.Run(image, exactFloatingPoint: true).FileBytes("Q.BIN"), Is.EqualTo(expected));
  }

  [Test]
  public void Compile_GivenX87ErrorPolicyWithoutAnNpx_ThenStillRejectsTheLine() {
    var unit = Parser.Parse(Lexer.Tokenize("$ISA X87 ERROR\n! FLD1\nEND\n", "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    var generator = new CodeGenerator(model) { Container = DosContainer.Exe };
    _ = generator.EmitExecutable();

    Assert.That(generator.Errors.Select(error => error.Message), Has.Some.Contains("ISA policy forbids emulation"));
  }
}
