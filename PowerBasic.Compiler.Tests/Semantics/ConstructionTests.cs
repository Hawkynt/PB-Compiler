using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;
using PowerBasic.Compiler.Tests.CodeGen;

namespace PowerBasic.Compiler.Tests.Semantics;

/// <summary>
/// pb36 construction: <c>DIM p = Type(args)</c> declares <c>p AS Type</c> and runs the constructor
/// (a member SUB named like the TYPE), as <c>p = Type(args)</c> does; <c>USING r = Type(args)</c>
/// mirrors it, and the former <c>USING r AS Type(args)</c> is an error naming the <c>=</c> form.
/// </summary>
[TestFixture]
public sealed class ConstructionTests {

  private const string Pt = """
    TYPE Pt
      x AS LONG
      SUB Pt(BYVAL a AS LONG)
        THIS.x = a
      END SUB
    END TYPE

    """;

  private const string Res = """
    TYPE Res
      H AS INTEGER
      SUB Res(BYVAL h AS INTEGER)
        THIS.H = h
        PRINT "open"; h
      END SUB
      SUB Dispose()
        PRINT "close"; THIS.H
      END SUB
    END TYPE

    """;

  private static SemanticModel Bind(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source.ReplaceLineEndings("\n"), "t.bas", Dialect.Pb36), "t.bas", Dialect.Pb36);
    return Binder.Bind(unit, Dialect.Pb36);
  }

  private static string Run(string source) {
    var model = Bind(source);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return DosBoxRunner.Normalize(DosBoxRunner.Run(exe));
  }

  [Test]
  public void Bind_GivenDimWithConstructorCall_ThenDeclaresTheTypeAndCallsTheConstructor() {
    var model = Bind(Pt + "DIM p = Pt(3)\nPRINT p.x\n");
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var p = model.ModuleVariables.Values.Single(v => v.Name.Equals("p", StringComparison.OrdinalIgnoreCase));
    Assert.Multiple(() => {
      Assert.That(p.Type, Is.InstanceOf<UdtType>().With.Property("Name").EqualTo("Pt").IgnoreCase);
      Assert.That(model.DesugaredStatements.Values.OfType<CallStmt>().Any(c => c.Name.Equals("Pt.Pt", StringComparison.OrdinalIgnoreCase)),
        Is.True, "the DIM initializer runs the constructor");
    });
  }

  [Test]
  public void Bind_GivenDimWithMatchingAsClause_ThenAccepted() {
    var model = Bind(Pt + "DIM p AS Pt = Pt(3)\n");
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
  }

  [Test]
  public void Bind_GivenDimWithOtherAsClause_ThenError() {
    var model = Bind(Pt + "DIM p AS LONG = Pt(3)\n");
    Assert.That(model.Errors.Select(e => e.Message), Has.Some.Contains("constructs a Pt, but p's AS clause names another type"));
  }

  [Test]
  public void Bind_GivenDimOfTypeWithoutConstructor_ThenErrorSuggestsDimAs() {
    var model = Bind("TYPE Q\n  H AS INTEGER\nEND TYPE\nDIM q = Q(1)\n");
    Assert.That(model.Errors.Select(e => e.Message), Has.Some.Contains("TYPE Q has no constructor (a member SUB Q): write DIM q AS Q"));
  }

  [Test]
  public void Parse_GivenUsingAsWithArguments_ThenRemovedNamingTheEqualsForm() {
    var ex = Assert.Throws<ParserException>(() => Bind(Res + "USING r AS Res(42)\n"));
    Assert.That(ex!.Message, Does.Contain("USING r AS Res(...) was removed in pb36: write USING r = Res(...)"));
  }

  [Test]
  public void Execute_GivenDimAndUsingWithConstructor_WhenRun_ThenConstructedAndDisposed() {
    var source = Pt + Res + """
      DIM p = Pt(3)
      PRINT p.x
      SUB Work
        USING r = Res(42)
        PRINT "work"; r.H
      END SUB
      Work
      """;
    Assert.That(Run(source), Is.EqualTo(" 3\nopen 42\nwork 42\nclose 42\n"));
  }
}
