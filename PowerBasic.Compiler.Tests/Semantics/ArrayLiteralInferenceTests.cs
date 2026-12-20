using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Semantics;

/// <summary>
/// pb36 <c>DIM a = { ... }</c> with neither AS nor a suffix: the element type follows the scalar
/// inference rule (<c>DIM x = 42</c> is INTEGER), not the DEF-type default SINGLE. Each value is typed
/// as that scalar would be and the array takes the widest of them by the arithmetic rule.
/// </summary>
[TestFixture]
public sealed class ArrayLiteralInferenceTests {

  private static SemanticModel Bind(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "t.bas", Dialect.Pb36), "t.bas", Dialect.Pb36);
    return Binder.Bind(unit, Dialect.Pb36);
  }

  private static PbType ElementOf(SemanticModel model, string name)
    => ((ArrayType)model.ModuleVariables.Values.Single(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Type).Element;

  private static string Name(PbType t) => t switch {
    ScalarType s => s.Kind.ToString().ToUpperInvariant(),
    StringType => "STRING",
    _ => t.ToString(),
  };

  [TestCase("DIM a = {1, 2, 3}", "INTEGER")]
  [TestCase("DIM a() = {1, 2, 3}", "INTEGER")]
  [TestCase("DIM a = {1 TO 3}", "INTEGER")]
  [TestCase("DIM a = {1, 100000}", "LONG")]
  [TestCase("DIM a = {1.5, 2.5}", "SINGLE")]
  [TestCase("DIM a = {1, 2.5}", "DOUBLE")]
  [TestCase("DIM a = {\"x\", \"y\"}", "STRING")]
  [TestCase("DIM b(2) AS LONG\nDIM a = {..b}", "LONG")]
  public void Bind_GivenUntypedArrayLiteral_ThenElementTypeFollowsTheScalarRule(string source, string expected) {
    var model = Bind(source + "\n");
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    Assert.That(Name(ElementOf(model, "a")), Is.EqualTo(expected));
  }

  [Test]
  public void Bind_GivenDefDblAndUntypedArrayLiteral_ThenStillInferredLikeAScalar() {
    // DIM x = 42 ignores DEFDBL; so does the array literal
    var model = Bind("DEFDBL A-Z\nDIM a = {1, 2}\n");
    Assert.That(Name(ElementOf(model, "a")), Is.EqualTo("INTEGER"));
  }

  [TestCase("DIM a%() = {1, 2}", "INTEGER")]
  [TestCase("DIM a() AS DOUBLE = {1, 2}", "DOUBLE")]
  [TestCase("DIM a!() = {1, 2}", "SINGLE")]
  public void Bind_GivenTypedArrayLiteral_ThenTheDeclaredTypeWins(string source, string expected) {
    var model = Bind(source + "\n");
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    Assert.That(Name(ElementOf(model, "a")), Is.EqualTo(expected));
  }

  [Test]
  public void Bind_GivenStringsMixedWithNumbers_ThenErrorAsksForAType() {
    var model = Bind("DIM a = {\"x\", 1}\n");
    Assert.That(model.Errors.Select(e => e.Message), Has.Some.Contains("mixes strings and numbers: give it a type"));
  }
}
