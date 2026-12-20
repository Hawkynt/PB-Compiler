using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// Partial application and composition in pb36 are written as capturing lambdas. The former
/// <c>BIND(f, consts...)</c> and <c>COMPOSE(f, g)</c> forms were removed: each now reports the
/// lambda that replaces it, while a user procedure named BIND still wins and older dialects,
/// which never had the forms, keep their ordinary unknown-function error.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class PartialApplicationTests {

  private static SemanticModel Bind(string source, Dialect dialect = Dialect.Pb36) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "t.bas", dialect), "t.bas", dialect);
    return Binder.Bind(unit, dialect);
  }

  private static string Run(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "t.bas", Dialect.Pb36), "t.bas", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return DosBoxRunner.Normalize(DosBoxRunner.Run(exe));
  }

  private const string _PROCS = """
    DECLARE FUNCTION Add(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG
    DECLARE FUNCTION Twice(BYVAL x AS LONG) AS LONG
    DECLARE FUNCTION Inc(BYVAL x AS LONG) AS LONG

    FUNCTION Add(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG
      Add = a + b
    END FUNCTION
    FUNCTION Twice(BYVAL x AS LONG) AS LONG
      Twice = x * 2
    END FUNCTION
    FUNCTION Inc(BYVAL x AS LONG) AS LONG
      Inc = x + 1
    END FUNCTION

    """;

  [Test]
  public void Execute_GivenLambdaInPlaceOfBind_WhenInvoked_ThenRuntimeArgumentIsCaptured() {
    const string source = _PROCS + """
      SUB Demo
        DIM n AS LONG
        n = 5
        DIM add5 AS FUNCTION(LONG) AS LONG
        add5 = FUNCTION(BYVAL x AS LONG) AS LONG => Add(n, x)
        DIM h AS FUNCTION(LONG) AS LONG
        h = FUNCTION(BYVAL x AS LONG) AS LONG => Inc(Twice(x))
        PRINT add5(10); add5(37); h(20)
      END SUB
      Demo
      """;
    Assert.That(Run(source), Is.EqualTo(" 15  42  41\n"));
  }

  [Test]
  public void Bind_GivenBind_WhenBound_ThenRemovedNamingTheLambda() {
    var model = Bind(_PROCS + "DIM add5 AS FUNCTION(LONG) AS LONG\nadd5 = BIND(Add, 5)\n");
    Assert.That(model.Errors.Select(e => e.Message),
      Has.Some.EqualTo("BIND was removed in pb36: write a lambda, FUNCTION(BYVAL x AS LONG) AS LONG => Add(5, x)"));
  }

  [Test]
  public void Bind_GivenCompose_WhenBound_ThenRemovedNamingTheLambda() {
    var model = Bind(_PROCS + "DIM h AS FUNCTION(LONG) AS LONG\nh = COMPOSE(Twice, Inc)\n");
    Assert.That(model.Errors.Select(e => e.Message),
      Has.Some.EqualTo("COMPOSE was removed in pb36: write a lambda, FUNCTION(BYVAL x AS LONG) AS LONG => Inc(Twice(x))"));
  }

  [Test]
  public void Bind_GivenBindUnderPb35_WhenBound_ThenNoPb36Hint() {
    var model = Bind(_PROCS + "d& = BIND(Add, 5)\n", Dialect.Pb35);
    Assert.That(model.Errors.Select(e => e.Message), Has.None.Contains("removed in pb36"));
  }

  [Test]
  public void Bind_GivenUserProcedureNamedBind_WhenCalled_ThenUserWins() {
    var model = Bind("DECLARE FUNCTION BIND(BYVAL x AS LONG) AS LONG\nPRINT BIND(3)\nFUNCTION BIND(BYVAL x AS LONG) AS LONG\n  BIND = x\nEND FUNCTION\n");
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
  }
}
