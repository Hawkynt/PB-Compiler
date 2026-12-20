using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Tests.Semantics;

/// <summary>
/// pb36 nullable types <c>T?</c>: a synthesized UDT with a <c>Value</c> field of T and an INTEGER
/// <c>HasValue</c> presence flag. <c>x = v</c> sets both; <c>x = NOTHING</c> clears the flag;
/// <c>x ?? d</c> yields the value or the fallback; a nullable auto-unwraps to its <c>.Value</c> in
/// arithmetic and when assigned to a plain target. pb36-only - verified by these binder tests +
/// execution, not the differential oracle (genuine PBC has no <c>?</c> type marker).
/// </summary>
[TestFixture]
public sealed class NullableBinderTests {

  private static SemanticModel Bind(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "t.bas", Dialect.Pb36), "t.bas", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Success, Is.True, string.Join("; ", model.Errors));
    return model;
  }

  [Test]
  public void Bind_GivenNullableVariable_ThenSynthesizesValueAndHasValueFields() {
    var model = Bind("DIM x AS LONG?\n");
    var udt = (UdtType)model.ModuleVariables.Values.Single(v => v.Name.Equals("x", System.StringComparison.OrdinalIgnoreCase)).Type;
    Assert.Multiple(() => {
      Assert.That(model.NullableUnderlying.ContainsKey(udt.Name), Is.True, "the UDT is registered as nullable");
      Assert.That(udt.FindField("Value")!.Type, Is.EqualTo(PbType.Long));
      Assert.That(udt.FindField("HasValue")!.Type, Is.EqualTo(PbType.Integer));
    });
  }

  [Test]
  public void Bind_GivenIdenticalNullables_ThenShareOneUdt() {
    var model = Bind("DIM a AS LONG?\nDIM b AS LONG?\n");
    var a = (UdtType)model.ModuleVariables.Values.Single(v => v.Name.Equals("a", System.StringComparison.OrdinalIgnoreCase)).Type;
    var b = (UdtType)model.ModuleVariables.Values.Single(v => v.Name.Equals("b", System.StringComparison.OrdinalIgnoreCase)).Type;
    Assert.That(a.Name, Is.EqualTo(b.Name));
  }

  [Test]
  public void Bind_GivenValueAssignment_ThenSetsValueAndFlag() {
    var model = Bind("DIM x AS LONG?\nx = 5\n");
    var assign = model.DesugaredStatements.Keys.OfType<AssignStmt>().Single(a => a.Target is NameExpr { Name: "x" } && a.Value is IntegerLiteralExpr);
    var group = (GroupStmt)model.DesugaredStatements[assign];
    Assert.Multiple(() => {
      Assert.That(group.Body.OfType<AssignStmt>().Any(s => s.Target is MemberExpr { Member: "Value" }), Is.True);
      Assert.That(group.Body.OfType<AssignStmt>().Any(s => s.Target is MemberExpr { Member: "HasValue" }), Is.True);
    });
  }

  [Test]
  public void Bind_GivenNothingAssignment_ThenClearsFlag() {
    var model = Bind("DIM x AS LONG?\nx = NOTHING\n");
    var assign = model.DesugaredStatements.Keys.OfType<AssignStmt>().Single(a => a.Value is NothingExpr);
    var clear = (AssignStmt)model.DesugaredStatements[assign];
    Assert.Multiple(() => {
      Assert.That(clear.Target, Is.InstanceOf<MemberExpr>());
      Assert.That(((MemberExpr)clear.Target).Member, Is.EqualTo("HasValue"));
      Assert.That(((IntegerLiteralExpr)clear.Value).Value, Is.EqualTo(0));
    });
  }

  [Test]
  public void Bind_GivenCoalesce_ThenLowersToTernaryOnHasValue() {
    var model = Bind("DIM x AS LONG?\nDIM r&\nr& = x ?? -1\n");
    var co = model.Desugared.Keys.OfType<CoalesceExpr>().Single();
    var ternary = (IfExpr)model.Desugared[co];
    Assert.Multiple(() => {
      Assert.That(((MemberExpr)ternary.Condition).Member, Is.EqualTo("HasValue"));
      Assert.That(((MemberExpr)ternary.WhenTrue).Member, Is.EqualTo("Value"));
    });
  }

  [Test]
  public void Bind_GivenNullableInArithmetic_ThenAutoUnwrapsToValue() {
    var model = Bind("DIM x AS LONG?\nDIM r&\nr& = x + 8\n");
    var add = model.Desugared.Keys.OfType<BinaryExpr>().Single(b => b.Op == BinaryOp.Add);
    var lowered = (BinaryExpr)model.Desugared[add];
    Assert.That(((MemberExpr)lowered.Left).Member, Is.EqualTo("Value"), "the nullable operand reads .Value");
  }

  [Test]
  public void Bind_GivenNullableAssignedToPlain_ThenAutoUnwraps() {
    var model = Bind("DIM x AS LONG?\nDIM p&\np& = x\n");
    var assign = model.DesugaredStatements.Keys.OfType<AssignStmt>().Single(a => a.Target is NameExpr { Name: "p" });
    var unwrap = (AssignStmt)model.DesugaredStatements[assign];
    Assert.That(((MemberExpr)unwrap.Value).Member, Is.EqualTo("Value"));
  }

  [Test]
  public void Bind_GivenAutoUnwrap_ThenEachImplicitValueReadIsCheckedAgainstHasValue() {
    // an empty nullable must not read as a silent 0: every implicit .Value carries its .HasValue test
    var model = Bind("DIM x AS LONG?\nDIM r&\nr& = x + 8\nr& = x\nIF x > 1 THEN r& = 2\n");
    Assert.Multiple(() => {
      Assert.That(model.NullableUnwrapChecks, Has.Count.EqualTo(3), "arithmetic, assignment and comparison");
      Assert.That(model.NullableUnwrapChecks.Keys.Cast<MemberExpr>().All(m => m.Member == "Value"), Is.True);
      Assert.That(model.NullableUnwrapChecks.Values.Cast<MemberExpr>().All(m => m.Member == "HasValue"), Is.True);
    });
  }

  [Test]
  public void Bind_GivenExplicitValueOrCoalesce_ThenNoUnwrapCheck() {
    var model = Bind("DIM x AS LONG?\nDIM r&\nr& = x.Value + 1\nr& = x ?? -1\n");
    Assert.That(model.NullableUnwrapChecks, Is.Empty, "x.Value and ?? are the explicit ways to read an empty nullable");
  }

  [Test]
  public void Bind_GivenSpacedQuestion_ThenAlsoNullable() {
    var model = Bind("DIM x AS LONG ?\n");
    var udt = (UdtType)model.ModuleVariables.Values.Single(v => v.Name.Equals("x", System.StringComparison.OrdinalIgnoreCase)).Type;
    Assert.That(model.NullableUnderlying.ContainsKey(udt.Name), Is.True);
  }

  [Test]
  public void Bind_GivenNullableBelowPb36_ThenRejected() {
    Assert.Throws<ParserException>(() =>
      Parser.Parse(Lexer.Tokenize("DIM x AS LONG ?\n", "t.bas", Dialect.Pb35), "t.bas", Dialect.Pb35));
  }

  [Test]
  public void Lex_GivenGluedDoubleQuestion_ThenWordSuffixNotCoalesce() {
    // n?? glued is the WORD type-suffix, not the coalescing operator (whitespace disambiguates)
    var tokens = Lexer.Tokenize("n??\n", "t.bas", Dialect.Pb36).ToList();
    Assert.That(tokens[0].Suffix, Is.EqualTo(TypeSuffix.Word));
    Assert.That(tokens.Any(t => t.Kind == TokenKind.QuestionQuestion), Is.False);
  }

  [Test]
  public void Lex_GivenSpacedDoubleQuestion_ThenCoalesceOperator() {
    var tokens = Lexer.Tokenize("a ?? b\n", "t.bas", Dialect.Pb36);
    Assert.That(tokens.Any(t => t.Kind == TokenKind.QuestionQuestion), Is.True);
  }

  [TestCase("a??15")]
  [TestCase("a????5")]
  [TestCase("a?? \"x\"")]
  [TestCase("f(1)??5")]
  public void Lex_GivenGluedCoalesce_WhenPb36_ThenDiagnosticAsksForTheSpace(string source) {
    // pb36: '??' coalesces only with whitespace before it; the glued spellings that once did are an error
    var ex = Assert.Throws<LexerException>(() => Lexer.Tokenize(source + "\n", "t.bas", Dialect.Pb36).ToList());
    Assert.That(ex!.Message, Does.EndWith("a '??' glued to a value is the WORD suffix in pb36: put a space before '??' to coalesce, e.g. a ?? 15"));
  }

  [TestCase("w??")]
  [TestCase("w?? + 1")]
  [TestCase("w??(i%)")]
  public void Lex_GivenGluedDoubleQuestion_WhenPb36_ThenWordSuffix(string source) {
    var tokens = Lexer.Tokenize(source + "\n", "t.bas", Dialect.Pb36).ToList();
    Assert.Multiple(() => {
      Assert.That(tokens[0].Suffix, Is.EqualTo(TypeSuffix.Word));
      Assert.That(tokens.Any(t => t.Kind == TokenKind.QuestionQuestion), Is.False);
    });
  }

  [Test]
  public void Lex_GivenSpacedCoalesceAfterSuffix_WhenPb36_ThenSuffixThenOperator() {
    var tokens = Lexer.Tokenize("a?? ?? 5\n", "t.bas", Dialect.Pb36).ToList();
    Assert.Multiple(() => {
      Assert.That(tokens[0].Suffix, Is.EqualTo(TypeSuffix.Word));
      Assert.That(tokens[1].Kind, Is.EqualTo(TokenKind.QuestionQuestion));
    });
  }
}
