using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;
using static PowerBasic.Compiler.Tests.Syntax.ParserTestHelper;

namespace PowerBasic.Compiler.Tests.Syntax;

[TestFixture]
public sealed class ParserArenaTests {

  [Test]
  public void Parse_GivenArenaRegion_WhenParsed_ThenItIsNotFlattened() {
    var unit = Parse("ARENA\n  PRINT 1\nEND ARENA\nPRINT 2\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(unit.Statements, Has.Count.EqualTo(2));
      Assert.That(unit.Statements[0], Is.InstanceOf<ArenaStmt>());
      Assert.That(((ArenaStmt)unit.Statements[0]).Body.Single(), Is.InstanceOf<PrintStmt>());
      Assert.That(unit.Statements[1], Is.InstanceOf<PrintStmt>());
    });
  }

  [Test]
  public void Parse_GivenBareEndInsideArena_WhenParsed_ThenItEndsTheProgram() {
    // only END ARENA closes the region; a bare END is the program-ending statement, as everywhere
    var unit = Parse("ARENA\n  PRINT 1\n  END\n  PRINT 2\nEND ARENA\n", Dialect.Pb36);
    var arena = (ArenaStmt)unit.Statements.Single();
    Assert.That(arena.Body.Select(s => s.GetType()), Is.EqualTo(new[] { typeof(PrintStmt), typeof(EndStmt), typeof(PrintStmt) }));
  }

  [Test]
  public void Parse_GivenNestedArenaRegions_WhenParsed_ThenBothBoundariesRemain() {
    var unit = Parse("ARENA\nARENA\nPRINT 1\nEND ARENA\nEND ARENA\n", Dialect.Pb36);
    var nodes = AstWalker.DescendantNodes(unit.Statements).OfType<Statement>().ToArray();
    Assert.That(nodes.OfType<ArenaStmt>().Count(), Is.EqualTo(2));
  }

  [Test]
  public void Parse_GivenArenaBelowPb36_WhenParsed_ThenNotARegion() {
    // pb35 never had the block: a lone ARENA is an ordinary statement call there
    var unit = Parse("ARENA\n", Dialect.Pb35);
    Assert.That(unit.Statements.Single(), Is.Not.InstanceOf<ArenaStmt>());
  }

  [Test]
  public void Parse_GivenWithArena_WhenPb36_ThenRemovedNamingArenaBlock() {
    var ex = Assert.Throws<ParserException>(() => Parse("WITH ARENA\nPRINT 1\nEND ARENA\n", Dialect.Pb36));
    Assert.That(ex!.Message, Does.Contain("WITH ARENA was removed in pb36: write ARENA ... END ARENA"));
  }

  [TestCase("ARENA\nPRINT 1\n")]
  [TestCase("ARENA\nPRINT 1\nEND\n")]
  [TestCase("ARENA\nEND SUB\n")]
  public void Parse_GivenUnclosedArena_WhenParsed_ThenRejected(string source) {
    Assert.Throws<ParserException>(() => Parse(source, Dialect.Pb36));
  }

  [Test]
  public void Parse_GivenWithBlockOnArenaMember_WhenParsed_ThenItIsAnOrdinaryWithBlock() {
    var unit = Parse("WITH arena.inner\nPRINT .value\nEND WITH\n", Dialect.Pb36);
    Assert.That(unit.Statements.Single(), Is.InstanceOf<PrintStmt>());
  }

  [Test]
  public void Parse_GivenAssignmentToVariableNamedArena_WhenPb36_ThenAssignment() {
    var unit = Parse("ARENA = 5\n", Dialect.Pb36);
    Assert.That(unit.Statements.Single(), Is.InstanceOf<AssignStmt>());
  }
}
