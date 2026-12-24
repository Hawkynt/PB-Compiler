using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;
using PowerBasic.Compiler.Tests.Syntax;

namespace PowerBasic.Compiler.Tests.Semantics;

/// <summary>
/// #901: Microsoft BASIC creates an array used without DIM on first reference - one dimension per
/// subscript, each from OPTION BASE to 10. PowerBASIC refuses the reference, and a name that is a
/// FUNCTION, a DEF FN or a built-in keeps binding as one.
/// </summary>
[TestFixture]
public sealed class ImplicitArrayBinderTests {

  private static SemanticModel Bind(string source, Dialect dialect) {
    if (dialect.IsGwBasica())
      source = StatementSurface.NumberPhysicalLines(source);
    return Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
  }

  private static SemanticModel BindOk(string source, Dialect dialect) {
    var model = Bind(source, dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return model;
  }

  private static string Run(string source, Dialect dialect, bool optimize) {
    var model = BindOk(source, dialect);
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return string.Join('|', Cpu8086.Run(image).Output
      .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()));
  }

  [TestCase(Dialect.Basica)]
  [TestCase(Dialect.Gw)]
  [TestCase(Dialect.Qb10)]
  [TestCase(Dialect.Qb30)]
  [TestCase(Dialect.Qb45)]
  [TestCase(Dialect.Qbasic)]
  [TestCase(Dialect.Pds71)]
  public void Bind_GivenAnUndeclaredSubscriptedName_WhenMicrosoft_ThenAnArrayOfZeroToTen(Dialect dialect) {
    var model = BindOk("A(3) = 5\nPRINT A(3)\nX = 1", dialect);
    var array = (ArrayType)model.ModuleVariables["A()"].Type;
    Assert.That(array.StaticBounds, Is.EqualTo(new[] { (0, 10) }));
    Assert.That(array.Element, Is.EqualTo(model.ModuleVariables["X"].Type), "the default type, as a scalar gets it");
  }

  [Test]
  public void Bind_GivenTwoSubscripts_WhenMicrosoft_ThenOneZeroToTenDimensionEach() {
    var array = (ArrayType)BindOk("PRINT B%(2, 4)", Dialect.Qb45).ModuleVariables["B%()"].Type;
    Assert.That(array.StaticBounds, Is.EqualTo(new[] { (0, 10), (0, 10) }));
    Assert.That(array.Element, Is.EqualTo(PbType.Integer));
  }

  [Test]
  public void Bind_GivenOptionBaseOne_WhenMicrosoft_ThenTheImplicitArrayStartsAtOne() {
    var array = (ArrayType)BindOk("OPTION BASE 1\nN$(2) = \"x\"", Dialect.Qb45).ModuleVariables["N$()"].Type;
    Assert.That(array.StaticBounds, Is.EqualTo(new[] { (1, 10) }));
    Assert.That(array.Element, Is.EqualTo(PbType.String));
  }

  [Test]
  public void Bind_GivenAnUndeclaredSubscriptedNameInASub_WhenMicrosoft_ThenItIsTheSubsOwn() {
    var model = BindOk("CALL S\nEND\nSUB S\n  L(1) = 2\n  PRINT L(1)\nEND SUB", Dialect.Qb45);
    Assert.That(model.ModuleVariables.ContainsKey("L()"), Is.False);
    Assert.That(model.Procedures["S"].Variables["L()"].Type, Is.InstanceOf<ArrayType>());
  }

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb30)]
  [TestCase(Dialect.Tb11)]
  public void Bind_GivenAnUndeclaredSubscriptedName_WhenPowerBasic_ThenStillUnknown(Dialect dialect)
    => Assert.That(Bind("A(3) = 5\nPRINT A(3)", dialect).Errors.Select(e => e.Message), Has.Some.Contains("unknown array or function A"));

  [TestCase("X = LOOKUP(\"A\")", "LOOKUP")]
  [TestCase("X = FNA(3)", "FNA")]
  public void Bind_GivenAStringSubscriptOrAnUndefinedFnName_WhenMicrosoft_ThenStillUnknown(string source, string name)
    => Assert.That(Bind(source, Dialect.Qb45).Errors.Select(e => e.Message), Has.Some.Contains("unknown array or function " + name));

  [Test]
  public void Bind_GivenAFunctionName_WhenMicrosoft_ThenItStaysACall() {
    var model = BindOk("DECLARE FUNCTION F% (X%)\nPRINT F%(3)\nEND\nFUNCTION F% (X%)\n  F% = X% * 2\nEND FUNCTION", Dialect.Qb45);
    Assert.That(model.ModuleVariables.Keys, Has.None.EndsWith("()"));
    Assert.That(model.CallBindings.Values.Select(p => p.Name), Does.Contain("F"));
  }

  [Test]
  public void Bind_GivenADefFn_WhenGwBasic_ThenItStaysACall()
    => Assert.That(BindOk("DEF FNA(X) = X * 2\nPRINT FNA(3)", Dialect.Gw).ModuleVariables.Keys, Has.None.EndsWith("()"));

  [Test]
  public void Bind_GivenABuiltin_WhenGwBasic_ThenItStaysTheBuiltin() {
    var model = BindOk("PRINT ABS(-3); LEFT$(\"AB\", 1)", Dialect.Gw);
    Assert.That(model.ModuleVariables.Keys, Has.None.EndsWith("()"));
    Assert.That(model.IntrinsicBindings.Values.Select(i => i.Name), Is.SupersetOf(new[] { "ABS", "LEFT$" }));
  }

  /// <summary>A QB 4.0 built-in is a free name before 4.0 (#900), so there it becomes an implicit array.</summary>
  [Test]
  public void Bind_GivenALaterBuiltinsName_WhenQb30_ThenAnImplicitArray()
    => Assert.That(BindOk("UCASE$(1) = \"u\"\nPRINT UCASE$(1)", Dialect.Qb30).ModuleVariables.ContainsKey("UCASE$()"), Is.True);

  [TestCase(Dialect.Gw, false)]
  [TestCase(Dialect.Gw, true)]
  [TestCase(Dialect.Qb30, false)]
  [TestCase(Dialect.Qb45, false)]
  [TestCase(Dialect.Qb45, true)]
  public void Run_GivenImplicitArrays_ThenElementsStoreAndUnsetOnesAreZero(Dialect dialect, bool optimize)
    => Assert.That(Run("A(3) = 5\nA(10) = 7\nB%(2, 10) = 9\nC$(1) = \"Q\"\nPRINT A(3); A(10); A(0); B%(2, 10); B%(10, 2)\nPRINT C$(1); LEN(C$(0))\nEND", dialect, optimize),
      Is.EqualTo("5  7  0  9  0|Q 0"));
}
