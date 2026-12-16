using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;
using static PowerBasic.Compiler.Tests.Syntax.ParserTestHelper;

namespace PowerBasic.Compiler.Tests.Syntax;

[TestFixture]
public sealed class ParserArenaTests {

  [TestCase("END ARENA")]
  [TestCase("END WITH")]
  [TestCase("END")]
  public void Parse_GivenArenaRegion_WhenParsed_ThenItIsNotFlattened(string terminator) {
    var unit = Parse($"WITH ARENA\n  PRINT 1\n{terminator}\nPRINT 2\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(unit.Statements, Has.Count.EqualTo(2));
      Assert.That(unit.Statements[0], Is.InstanceOf<ArenaStmt>());
      Assert.That(((ArenaStmt)unit.Statements[0]).Body.Single(), Is.InstanceOf<PrintStmt>());
      Assert.That(unit.Statements[1], Is.InstanceOf<PrintStmt>());
    });
  }

  [Test]
  public void Parse_GivenNestedArenaRegions_WhenParsed_ThenBothBoundariesRemain() {
    var unit = Parse("WITH ARENA\nWITH ARENA\nPRINT 1\nEND ARENA\nEND ARENA\n", Dialect.Pb36);
    var nodes = AstWalker.DescendantNodes(unit.Statements).OfType<Statement>().ToArray();
    Assert.That(nodes.OfType<ArenaStmt>().Count(), Is.EqualTo(2));
  }

  [Test]
  public void Parse_GivenArenaBelowPb36_WhenParsed_ThenRejected() {
    Assert.Throws<ParserException>(() => Parse("WITH ARENA\nEND ARENA\n", Dialect.Pb35));
  }

  [TestCase("WITH ARENA\nPRINT 1\n")]
  [TestCase("WITH ARENA\nEND SUB\n")]
  public void Parse_GivenUnclosedArena_WhenParsed_ThenRejected(string source) {
    Assert.Throws<ParserException>(() => Parse(source, Dialect.Pb36));
  }

  [Test]
  public void Parse_GivenParenthesizedArenaSubject_WhenParsed_ThenItIsAnOrdinaryWithBlock() {
    var unit = Parse("WITH (arena)\nPRINT .value\nEND WITH\n", Dialect.Pb36);
    Assert.That(unit.Statements.Single(), Is.InstanceOf<PrintStmt>());
  }

  [Test]
  public void Bind_GivenArenaWithoutRuntimeSupport_WhenBound_ThenDiagnosed() {
    var unit = Parse("WITH ARENA\nPRINT 1\nEND ARENA\n", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(string.Join("; ", model.Errors), Does.Contain("WITH ARENA region allocation"));
  }
}
