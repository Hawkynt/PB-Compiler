using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Semantics;

/// <summary>
/// <c>$SEGMENT</c> as PBC 3.50 reads it (#891), each case probed against it: a bare <c>$SEGMENT</c>
/// between procedures or between main-level statements starts a new code segment, also twice in a row
/// and as the last line; an argument after it is "Error 434: End-of-line expected", a string name
/// included; inside a SUB or FUNCTION it is "Error 476: Block/scanned statements not allowed here".
/// </summary>
[TestFixture]
public sealed class SegmentMetaTests {

  private static IReadOnlyList<string> Errors(string source, Dialect dialect = Dialect.Pb35) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    return [.. Binder.Bind(unit, dialect).Errors.Select(e => e.Message)];
  }

  [TestCase("DECLARE SUB S1 ()\nCALL S1\nEND\n$SEGMENT\nSUB S1\n  PRINT 1\nEND SUB\n")]
  [TestCase("$SEGMENT\n$SEGMENT\nPRINT 1\n$SEGMENT\nEND\n")]
  [TestCase("PRINT 1\nEND\n$SEGMENT\n")]
  public void BareSegment_BetweenProceduresOrStatements_IsAccepted(string source)
    => Assert.That(Errors(source), Is.Empty);

  [Test]
  public void EveryProcedure_LivesInTheSegmentTheSegmentsBeforeItOpen() {
    const string source = "DECLARE SUB A ()\nCALL A\nEND\nSUB A\nEND SUB\n$SEGMENT\nSUB B\nEND SUB\nFUNCTION C%\nEND FUNCTION\n$SEGMENT\n$SEGMENT\nSUB D\nEND SUB\n";
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35);
    var model = Binder.Bind(unit, Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty);
    Assert.That(new[] { "A", "B", "C", "D" }.Select(name => model.Procedures[name].CodeSegment), Is.EqualTo(new[] { 0, 1, 1, 3 }));
  }

  [TestCase("$SEGMENT \"MYSEG\"\nEND\n")]
  [TestCase("$SEGMENT 2\nEND\n")]
  public void SegmentWithAnArgument_IsRefused(string source) {
    var exception = Assert.Throws<ParserException>(() => Errors(source));
    Assert.That(exception!.Message, Does.Contain("$SEGMENT takes no argument"));
  }

  [TestCase("SUB")]
  [TestCase("FUNCTION")]
  public void SegmentInsideAProcedure_IsRefused(string kind) {
    var name = kind == "SUB" ? "S1" : "F1%";
    var source = $"END\n{kind} {name}\n$SEGMENT\n  PRINT 1\nEND {kind}\n";
    Assert.That(Errors(source), Has.Some.Contains("$SEGMENT is not allowed inside SUB/FUNCTION"));
  }

}
