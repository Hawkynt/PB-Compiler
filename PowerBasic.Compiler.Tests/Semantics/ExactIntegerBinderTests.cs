using System.Numerics;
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
  [TestCase("x = ia * 1234 - 32000", "Long")]
  [TestCase("x = -ia + 1", "Long")]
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

  /// <summary>Where the value is converted straight away - a store, a parameter, a subscript, an address - the arithmetic takes that width.</summary>
  [TestCase("c = la + lb", "Integer")]
  [TestCase("x = PEEK(la + ia)", "Long")]
  [TestCase("x = LEN(MID$(\"abc\", la + 1))", "Long")]
  [TestCase("x = LEN(CHR$(ia + 65))", "Integer")]
  public void Bind_GivenPb36ArithmeticConvertedImmediately_ThenItIsComputedAtTheTargetWidth(string statement, string kind) {
    var model = Bind(_DECLARATIONS + "\n" + statement + "\n", Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var value = ((AssignStmt)model.MainBody[^1]).Value;
    // the arithmetic is the last argument of the innermost call
    var arithmetic = value;
    while (arithmetic is CallOrIndexExpr { Arguments: [.., var last] })
      arithmetic = last;
    Assert.That(((ScalarType)model.TypeOf(arithmetic)).Kind.ToString(), Is.EqualTo(kind));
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

  [TestCase("w = w EQV w", "INT128")]
  [TestCase("w = w IMP v", "INT256")]
  [TestCase("w = w <<> 3", "INT128")]
  [TestCase("w = w <>> c", "INT128")]
  [TestCase("w = w <<> v", "INT256")]
  [TestCase("w = u XOR w", "UINT512")]
  public void Bind_GivenWideBitwiseAndRotate_ThenTheyTakeTheWiderType(string statement, string type) {
    var wide = (WideIntType)TypeOfLast(statement);
    Assert.That((wide.Signed ? "INT" : "UINT") + wide.ByteSize * 8, Is.EqualTo(type));
  }

  [TestCase("f = w / v", "Ext")]
  [TestCase("f = w ^ 3", "Ext")]
  [TestCase("f = w / s", "Ext")]
  [TestCase("f = w + 1.5", "Ext")]
  [TestCase("f = w MOD 2.5", "Ext")]
  [TestCase("f = e * w", "Ext")]
  [TestCase("c = w < f", "Integer")]
  public void Bind_GivenWideWithFloatingOperator_ThenTheResultIsFloatingPoint(string statement, string kind) {
    Assert.That(((ScalarType)TypeOfLast(statement)).Kind.ToString(), Is.EqualTo(kind));
  }

  [TestCase("FOR w = 1 TO 10: NEXT")]
  [TestCase("BIT SET w, 100")]
  [TestCase("BIT TOGGLE qa, 63")]
  [TestCase("BIT RESET u, 511")]
  public void Bind_GivenWideOr64BitCounterOrBitTarget_ThenItIsAccepted(string statement) {
    var model = Bind(_DECLARATIONS + "\n" + statement + "\n", Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
  }

  [TestCase("%E = 170141183460469231731687303715884105727", "170141183460469231731687303715884105727", "INT128")]
  [TestCase("%E = 9223372036854775807 + 1", "9223372036854775808", "INT128")]
  [TestCase("%E = 4294967296 * 4294967296 * 4294967296", "79228162514264337593543950336", "INT128")]
  [TestCase("%E = -170141183460469231731687303715884105728 - 1", "-170141183460469231731687303715884105729", "INT256")]
  [TestCase("%E = 18446744073709551616 \\ 4294967296", "4294967296", "Quad")]
  public void Bind_GivenPb36EquateBeyondQuad_ThenItIsTheExactWideConstant(string equate, string value, string type) {
    var model = Bind(equate + "\nDIM r AS INT512\nr = %E\n", Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    Assert.That(model.Equates["E"].AsExactInteger, Is.EqualTo(BigInteger.Parse(value)));
    var bound = model.TypeOf(((AssignStmt)model.MainBody[^1]).Value);
    var name = bound switch {
      WideIntType wide => (wide.Signed ? "INT" : "UINT") + wide.ByteSize * 8,
      ScalarType scalar => scalar.Kind.ToString(),
      _ => bound.ToString(),
    };
    Assert.That(name, Is.EqualTo(type));
  }

  [Test]
  public void Bind_GivenEquatePastUint512_ThenItIsRefused() {
    var model = Bind("%E = 6703903964971298549787012499102923063739682910296196688861780721860882015036773488400937149083451713845015929093243025426876941405973284973216824503042048 * 4\n", Dialect.Pb36);
    Assert.That(model.Errors.Any(e => e.Message.Contains("exceeds 512 bits")), Is.True, string.Join("; ", model.Errors));
  }

  [Test]
  public void Bind_GivenPb35EquateOverflow_ThenItStillWrapsAtSixtyFourBits() {
    var model = Bind("%E = 4294967296 * 4294967296\n", Dialect.Pb35);
    Assert.That(model.Equates["E"], Is.EqualTo(ConstantValue.Of(0L)));
  }
}
