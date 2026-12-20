using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Tests.Semantics;

/// <summary>
/// The types pb36 gives integer arithmetic (the <c>ExactIntegerArithmetic</c> gate), the wide-integer
/// operators the binder accepts, and wide equates - with pb35 pinned to PB's float promotion.
/// </summary>
[TestFixture]
public sealed class ExactIntegerBinderTests {

  private const string _DECLARATIONS = """
    DIM sa AS INT8, ba AS BYTE, ia AS INTEGER, ib AS INTEGER, wa AS WORD, la AS LONG, lb AS LONG
    DIM da AS DWORD, db AS DWORD, qa AS QUAD, c AS INTEGER, p AS LONG PTR
    DIM w AS INT128, v AS INT256, u AS UINT512, f AS DOUBLE, s AS SINGLE, e AS EXT, x AS DOUBLE
    """;

  private static SemanticModel Bind(string source, Dialect dialect) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    return Binder.Bind(unit, dialect);
  }

  /// <summary>The type of the right-hand side of the last statement, <c>PRINT expression</c> or <c>x = expression</c>.</summary>
  private static PbType TypeOfLast(string statement, Dialect dialect = Dialect.Pb36) {
    var declarations = dialect == Dialect.Pb36 ? _DECLARATIONS : "DIM ia AS INTEGER, ib AS INTEGER, la AS LONG, lb AS LONG, c AS INTEGER, x AS DOUBLE";
    var model = Bind(declarations + "\n" + statement + "\n", dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var value = model.MainBody[^1] switch {
      AssignStmt assign => assign.Value,
      var other => throw new AssertionException($"unexpected statement {other.GetType().Name}"),
    };
    return model.TypeOf(value);
  }

  [TestCase("x = ia + ib", "Long")]
  [TestCase("x = ia * ib", "Long")]
  [TestCase("x = la + lb", "Quad")]
  [TestCase("x = la * lb", "Quad")]
  [TestCase("x = la - 1", "Quad")]
  [TestCase("x = ia + 1", "Long")]
  [TestCase("x = sa * sa", "Integer")]
  [TestCase("x = ba + 1", "Integer")]
  [TestCase("x = ba * ba", "Long")]
  [TestCase("x = wa * wa", "Quad")]
  [TestCase("x = da + 1", "Quad")]
  [TestCase("x = da - db", "Quad")]
  [TestCase("x = da * db", "QWord")]
  [TestCase("x = 32767 + 1", "Long")]
  [TestCase("x = 2 * 3", "Integer")]
  [TestCase("x = -1", "Integer")]
  [TestCase("x = -32768", "Integer")]
  [TestCase("x = -2147483648", "Long")]
  [TestCase("x = -ia", "Long")]
  [TestCase("x = -la", "Quad")]
  [TestCase("x = -sa", "Integer")]
  [TestCase("x = -9223372036854775808", "Quad")]
  [TestCase("x = IF(c, 1, -1)", "Integer")]
  [TestCase("x = qa + la", "Quad")]
  public void Bind_GivenPb36IntegerArithmetic_ThenItIsTypedToHoldTheExactResult(string statement, string kind) {
    Assert.That(((ScalarType)TypeOfLast(statement)).Kind.ToString(), Is.EqualTo(kind));
  }

  [TestCase("x = ia + ib", "Single")]
  [TestCase("x = la * lb", "Double")]
  [TestCase("x = -1", "Single")]
  [TestCase("x = -ia", "Single")]
  public void Bind_GivenPb35IntegerArithmetic_ThenPbFloatPromotionIsUnchanged(string statement, string kind) {
    Assert.That(((ScalarType)TypeOfLast(statement, Dialect.Pb35)).Kind.ToString(), Is.EqualTo(kind));
  }

  [TestCase("x = la * lb", "Double")]
  [TestCase("x = IF(c, 1, -1)", "Double")]
  public void Bind_GivenPb36UnderCompatPb35_ThenPbFloatPromotionReturns(string statement, string kind) {
    Assert.That(((ScalarType)TypeOfLast("$COMPAT pb35\n" + statement)).Kind.ToString(), Is.EqualTo(kind));
  }

  [Test]
  public void Bind_GivenCheckedArithmeticInPb36_ThenTheOverflowTrapKeepsTheOperandType() {
    var model = Bind("$ERROR OVERFLOW ON\nDIM la AS LONG, lb AS LONG, x AS LONG\nx = la + lb\n", Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    Assert.That(model.TypeOf(((AssignStmt)model.MainBody[^1]).Value), Is.EqualTo(PbType.Long));
  }

  [Test]
  public void Bind_GivenPb36QuadMinimumLiteral_ThenItIsDesugaredToTheQuadConstant() {
    var model = Bind("DIM q AS QUAD\nq = -9223372036854775808\n", Dialect.Pb36);
    var value = ((AssignStmt)model.MainBody[^1]).Value;
    Assert.That(model.Desugared[value], Is.EqualTo(new IntegerLiteralExpr(value.Position, long.MinValue, TypeSuffix.Quad)));
  }
}
