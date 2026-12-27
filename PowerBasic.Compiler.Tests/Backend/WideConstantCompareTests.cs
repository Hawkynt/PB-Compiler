using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A 32-bit comparison whose left operand is no register pair - two constants the unoptimized build
/// does not fold, a constant against a variable, a shared variable in memory - materialized as a
/// truth value (#967). The expected output is what the program prints compiled by the genuine
/// PBC 3.50 and run under DOSBox (its PRINT sent to a file, which is the only change).
/// </summary>
[TestFixture]
public sealed class WideConstantCompareTests {

  private const string Program = """
    DECLARE FUNCTION F&(BYVAL t AS LONG)
    DIM g AS SHARED LONG
    FUNCTION F&(BYVAL t AS LONG)
      r& = 0
      IF NOT 0 AND NOT -1 THEN r& = r& + 1
      IF NOT 0 AND -1 THEN r& = r& + 2
      IF 70000 > 5& THEN r& = r& + 4
      IF -70000 > 5& THEN r& = r& + 8
      IF g > t THEN r& = r& + 16
      IF g = t - 1 THEN r& = r& + 32
      k% = (70000 = 70000)
      F& = r& * 100 + k%
    END FUNCTION
    g = 70000
    PRINT F&(7); F&(70001)
    """;

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, true)]
  public void Compare_GivenAnOperandThatIsNoRegister_WhenRouted_ThenItPrintsWhatPbc350sBuildPrints(Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(Program, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));

    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That((fault, cpu.Output.Replace("\r\n", "\n").TrimEnd('\n')), Is.EqualTo(((Cpu8086Exception?)null, " 2199  3799 ")));
  }

  /// <summary>
  /// A procedure that does not route for a reason of its own, sharing a dynamic array with ones that
  /// would: the second routing gives the array to the direct emitter, and everything else declines as
  /// a consequence. The cause is reported first, with its own reason and the number of errors that
  /// follow from it (#967).
  /// </summary>
  [Test]
  public void Decline_GivenItSplitsASharedArray_ThenTheCauseIsReportedFirst() {
    const string source = """
      DECLARE SUB Bad()
      DECLARE SUB Grow()
      DECLARE FUNCTION Top&()
      DIM a(0) AS SHARED LONG
      SUB Bad()
        a(0) = 1
        ! DAA
      END SUB
      SUB Grow()
        REDIM a(0 TO 9)
      END SUB
      FUNCTION Top&()
        Top& = UBOUND(a)
      END FUNCTION
      Grow
      Bad
      PRINT Top&
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35), Dialect.Pb35);
    var generator = new CodeGenerator(model);
    _ = generator.EmitExecutable();
    var messages = generator.Errors.Select(error => error.Message).ToList();
    Assert.That(messages, Has.Count.EqualTo(4), string.Join("\n", messages));
    Assert.That(messages[0], Does.StartWith("routing is mandatory and 'Bad' was not taken by the x86-16 back end: ").And.Contain("inline asm").IgnoreCase.And.EndWith(" - 3 further errors follow from this"));
    Assert.That(messages.Skip(1), Has.All.Not.Contain("'Bad'"));
  }

}
