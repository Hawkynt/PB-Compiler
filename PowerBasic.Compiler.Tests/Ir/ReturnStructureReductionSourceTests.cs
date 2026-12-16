using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ReturnStructureReductionSourceTests {

  private const string _RECORD = """
    TYPE Pair
      first AS LONG
      second AS LONG
    END TYPE
    FUNCTION MakePair(BYVAL n AS LONG) AS Pair
      MakePair.first = n
      MakePair.second = n + 1
      EXIT FUNCTION
    END FUNCTION
    DIM p AS Pair
    p = MakePair(41)
    PRINT p.first
    END
    """;

  private const string _TUPLE = """
    FUNCTION MakePair(BYVAL n AS LONG) AS (LONG, LONG)
      MakePair.Item1 = n
      MakePair.Item2 = n + 1
    END FUNCTION
    DIM p AS (LONG, LONG)
    p = MakePair(41)
    PRINT p.Item1
    END
    """;

  [TestCase(_RECORD)]
  [TestCase(_TUPLE)]
  public void GivenOneObservedField_WhenLoweredAndReduced_ThenOnlyThatStoreRemains(string source) {
    var module = IrLowering.TryLowerModule(Bind(source), out var why);
    Assert.That(module, Is.Not.Null, why);
    module!.OwnsProcedureAbi = true;
    var make = module.Functions.Single(f => f.Name.Equals("MakePair", StringComparison.OrdinalIgnoreCase));
    Assert.Multiple(() => {
      Assert.That(make.IsDeclaration, Is.False);
      Assert.That(make.ReturnType, Is.EqualTo(IrType.Void));
      Assert.That(make.Parameters[^1].Name, Is.EqualTo("$sret"));
      Assert.That(make.Parameters[^1].Type, Is.EqualTo(IrType.Ptr));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });

    Assert.That(ReturnStructureReduction.Run(module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(_RECORD)]
  [TestCase(_TUPLE)]
  public void GivenStructureReturn_WhenCompiledInEitherMode_ThenOutputMatches(string source) {
    var expected = Run(source, optimize: false);
    Assert.That(expected.Trim(), Is.EqualTo("41"));
    Assert.That(Run(source, optimize: true), Is.EqualTo(expected));
  }

  [Test]
  public void GivenTupleDestructuring_WhenCompiledInEitherMode_ThenBothFieldsSurvive() {
    const string source = """
      FUNCTION MakePair(BYVAL n AS LONG) AS (LONG, LONG)
        MakePair.Item1 = n
        MakePair.Item2 = n + 1
      END FUNCTION
      DIM x AS LONG, y AS LONG
      x, y = MakePair(41)
      PRINT x + y
      END
      """;
    var expected = Run(source, optimize: false);
    Assert.That(expected.Trim(), Is.EqualTo("83"));
    Assert.That(Run(source, optimize: true), Is.EqualTo(expected));
  }

  private static SemanticModel Bind(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return model;
  }

  private static string Run(string source, bool optimize) {
    var generator = new CodeGenerator(Bind(source)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image).Output;
  }
}
