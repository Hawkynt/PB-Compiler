using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>Observe read-only record arguments in every dialect that supports TYPE and procedures.</summary>
[TestFixture]
public sealed class ArgumentStructureReductionObservableTests {

  private const string _SOURCE = """
    TYPE Pair
      a AS INTEGER
      b AS INTEGER
    END TYPE
    DECLARE FUNCTION Pick%(p AS Pair)
    DIM r AS Pair
    r.a = 2
    r.b = 7
    PRINT Pick%(r)
    r.b = 11
    PRINT Pick%(r)
    END
    FUNCTION Pick%(p AS Pair)
      Pick% = p.b
    END FUNCTION
    """;

  private static IEnumerable<Dialect> RecordDialects()
    => Enum.GetValues<Dialect>().Where(dialect =>
      DialectFacts.IsAvailable(LanguageFeature.TypeUnion, dialect)
      && DialectFacts.IsAvailable(LanguageFeature.Procedures, dialect));

  [TestCaseSource(nameof(RecordDialects))]
  [Category("Slow")]
  public void Record_GivenChangedFieldBetweenCalls_WhenOptimizedAndUnoptimized_ThenBothPrintTheSnapshot(
      Dialect dialect) {
    foreach (var optimize in new[] { false, true }) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_SOURCE, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, $"bind {dialect}: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, $"codegen {dialect}, optimize={optimize}: " + string.Join("; ", generator.Errors));
      var actual = Cpu8086.Run(image);
      Assert.That((actual.Output, actual.ExitCode), Is.EqualTo((" 7 \r\n 11 \r\n", 0)),
        $"{dialect}, optimize={optimize}");
    }
  }
}
