using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Semantics;

/// <summary>
/// pb36 named delegates are type aliases, <c>TYPE Name AS FUNCTION(...) AS T</c> / <c>AS SUB(...)</c>.
/// A procedure name is no longer a delegate type (only a generator's name is a type: its
/// enumerator), and a capturing lambda may not be stored where only its code pointer fits.
/// </summary>
[TestFixture]
public sealed class DelegateTypeTests {

  private static SemanticModel Bind(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "t.bas", Dialect.Pb36), "t.bas", Dialect.Pb36);
    return Binder.Bind(unit, Dialect.Pb36);
  }

  private static IEnumerable<string> Errors(string source) => Bind(source).Errors.Select(e => e.Message);

  [Test]
  public void Bind_GivenFunctionDelegateAlias_ThenVariableIsATypedDelegate() {
    var model = Bind("TYPE Cmp AS FUNCTION(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG\nDIM c AS Cmp\n");
    Assert.That(model.Errors, Is.Empty);
    var type = model.ModuleVariables.Values.Single(v => v.Name == "c").Type;
    Assert.That(type, Is.EqualTo(new ProcPtrType([PbType.Long, PbType.Long], PbType.Long)));
  }

  [Test]
  public void Bind_GivenSubDelegateAliasWithBareTypes_ThenAccepted() {
    Assert.That(Errors("TYPE Act AS SUB(LONG, INTEGER)\nDIM a AS Act\n"), Is.Empty);
  }

  [Test]
  public void Parse_GivenByRefDelegateParameter_ThenRejected() {
    var ex = Assert.Throws<ParserException>(() => Bind("TYPE Act AS SUB(BYREF x AS LONG)\n"));
    Assert.That(ex!.Message, Does.Contain("a delegate passes every argument BYVAL: drop BYREF"));
  }

  [Test]
  public void Bind_GivenProcedureNameAsType_ThenErrorSpellsTheAlias() {
    var errors = Errors("DECLARE FUNCTION Plain(BYVAL n AS INTEGER) AS LONG\nDIM p AS Plain\n" +
      "FUNCTION Plain(BYVAL n AS INTEGER) AS LONG\n  Plain = n\nEND FUNCTION\n");
    Assert.That(errors, Has.Some.EqualTo(
      "Plain is a procedure, not a type: declare a delegate type with TYPE <Name> AS FUNCTION(BYVAL n AS INTEGER) AS LONG"));
  }

  [Test]
  public void Bind_GivenSubNameAsEventDelegate_ThenErrorSpellsTheSubAlias() {
    var errors = Errors("DECLARE SUB ClickProc(BYVAL x AS LONG)\nEVENT OnClick AS ClickProc\n");
    Assert.That(errors, Has.Some.EqualTo(
      "ClickProc is a procedure, not a type: declare a delegate type with TYPE <Name> AS SUB(BYVAL x AS LONG)"));
  }

  private const string _ticks = "FUNCTION Ticks() AS LONG\n  Ticks = 7\nEND FUNCTION\nSUB Log1(BYVAL x AS LONG)\nEND SUB\nDIM d AS DWORD\n";

  [TestCase("d += Ticks", "'+=' takes a bare procedure name only on an EVENT, and 'd' is not one: write Ticks() to use its result, or CODEPTR32(Ticks) for its address")]
  [TestCase("d -= Log1", "'-=' takes a bare procedure name only on an EVENT, and 'd' is not one: write CODEPTR32(Log1) for its address")]
  public void Bind_GivenProcedureNameInArithmeticCompound_ThenErrorNamesTheIntent(string statement, string message) {
    Assert.That(Errors(_ticks + statement + "\n"), Has.Some.EqualTo(message));
  }

  [TestCase("d += Ticks()")]
  [TestCase("d += CODEPTR32(Log1)")]
  [TestCase("d = d + Ticks")]
  [TestCase("DIM k AS DWORD\nk = 1\nd += k")]
  public void Bind_GivenCompoundWithAValue_ThenAccepted(string statement) {
    Assert.That(Errors(_ticks + statement + "\n"), Is.Empty);
  }

  [Test]
  public void Bind_GivenEventCompoundWithProcedureName_ThenSubscribes() {
    Assert.That(Errors("TYPE Act AS SUB(BYVAL x AS LONG)\nEVENT OnTick AS Act\nSUB Log1(BYVAL x AS LONG)\nEND SUB\nOnTick += Log1\nOnTick -= Log1\n"), Is.Empty);
  }

  [Test]
  public void Bind_GivenFunctionDelegateAsEventType_ThenErrorNeedsSub() {
    var errors = Errors("TYPE F AS FUNCTION(LONG) AS LONG\nEVENT E AS F\n");
    Assert.That(errors, Has.Some.StartsWith("EVENT E needs a SUB delegate type"));
  }

  [Test]
  public void Bind_GivenGeneratorNameAsType_ThenStillItsEnumerator() {
    var model = Bind("FUNCTION Gen() AS INTEGER\n  YIELD 1\nEND FUNCTION\nDIM g AS Gen\n");
    Assert.That(model.Errors, Is.Empty);
    Assert.That(model.ModuleVariables.Values.Single(v => v.Name == "g").Type, Is.InstanceOf<UdtType>());
  }

  private const string _capture = """
    SUB Demo
      DIM k AS LONG
      k = 5
      {0}
    END SUB
    Demo
    """;

  [Test]
  public void Bind_GivenCapturingLambdaIntoDword_ThenError() {
    var errors = Errors(string.Format(_capture, "DIM d AS DWORD\n  d = FUNCTION(BYVAL x AS LONG) AS LONG = x + k"));
    Assert.That(errors, Has.Some.StartsWith("a capturing lambda cannot be stored in a DWORD: it would lose its captured variables"));
  }

  [Test]
  public void Bind_GivenNonCapturingLambdaIntoDword_ThenAccepted() {
    Assert.That(Errors(string.Format(_capture, "DIM d AS DWORD\n  d = FUNCTION(BYVAL x AS LONG) AS LONG = x + 1")), Is.Empty);
  }

  [Test]
  public void Bind_GivenCapturingLambdaIntoDelegate_ThenAccepted() {
    Assert.That(Errors(string.Format(_capture, "DIM f AS FUNCTION(LONG) AS LONG\n  f = FUNCTION(BYVAL x AS LONG) AS LONG = x + k")), Is.Empty);
  }

  [Test]
  public void Bind_GivenCapturingLambdaToDwordParameter_ThenErrorNamesTheParameter() {
    var errors = Errors("DECLARE SUB Take(BYVAL p AS DWORD)\n" + string.Format(_capture, "Take FUNCTION(BYVAL x AS LONG) AS LONG = x + k") + "\n" +
      "SUB Take(BYVAL p AS DWORD)\nEND SUB\n");
    Assert.That(errors, Has.Some.StartsWith("a capturing lambda cannot be stored in the DWORD parameter p of Take"));
  }
}
