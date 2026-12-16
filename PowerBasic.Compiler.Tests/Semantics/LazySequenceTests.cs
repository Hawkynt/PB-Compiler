using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;

namespace PowerBasic.Compiler.Tests.Semantics;

[TestFixture]
[NonParallelizable]
public sealed class LazySequenceTests {
  private const string _SOURCE = """
    DIM SHARED pulls AS INTEGER
    DIM SHARED maps AS INTEGER
    FUNCTION NextNumber() AS INTEGER
      pulls = pulls + 1
      NextNumber = pulls
    END FUNCTION
    FUNCTION Numbers() AS INTEGER
      DO
        YIELD NextNumber()
      LOOP
    END FUNCTION
    FUNCTION Twice(BYVAL n AS INTEGER) AS INTEGER
      maps = maps + 1
      Twice = n * 2
    END FUNCTION
    FUNCTION Keep(BYVAL n AS INTEGER) AS INTEGER
      Keep = n MOD 4 = 0
    END FUNCTION
    FUNCTION AppendDigit(BYVAL a AS LONG, BYVAL n AS INTEGER) AS LONG
      AppendDigit = a * 10 + n
    END FUNCTION
    """ + "\n";

  private static SemanticModel Bind(string source, Dialect dialect = Dialect.Pb36) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "TEST.BAS", dialect), "TEST.BAS", dialect);
    return Binder.Bind(unit, dialect);
  }

  private static string Run(string source, bool optimize) {
    var model = Bind(source);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return DosBoxRunner.Normalize(DosBoxRunner.Run(exe));
  }

  [Test]
  public void Bind_GivenNestedSequence_WhenBound_ThenEnumeratorAndFoldAreTyped() {
    var model = Bind(_SOURCE + """
      DIM e = TAKE(FILTER(MAP(Numbers(), Twice), Keep), 2)
      PRINT REDUCE(TAKE(Numbers(), 3), AppendDigit, 0&)
      """);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    Assert.That(model.ModuleVariables["e"].Type, Is.InstanceOf<UdtType>());
  }

  [TestCase(true)]
  [TestCase(false)]
  [Category("Slow")]
  public void Execute_GivenInfiniteSource_WhenTaken_ThenNoEagerOrExtraPulls(bool optimize) {
    Assert.That(Run(_SOURCE + """
      DIM e = TAKE(FILTER(MAP(Numbers(), Twice), Keep), 2)
      PRINT pulls; maps
      FOR EACH n% IN e
        PRINT n%
      NEXT
      PRINT pulls; maps
      """, optimize), Is.EqualTo(" 0  0\n 4\n 8\n 4  4\n"));
  }

  [TestCase(true)]
  [TestCase(false)]
  [Category("Slow")]
  public void Execute_GivenEmptyAndNonemptyTake_WhenReduced_ThenSeedAndLeftFold(bool optimize) {
    Assert.That(Run(_SOURCE + """
      PRINT REDUCE(TAKE(Numbers(), 0), AppendDigit, 7&)
      PRINT REDUCE(TAKE(Numbers(), -1), AppendDigit, 8&)
      PRINT pulls
      PRINT REDUCE(TAKE(Numbers(), 3), AppendDigit, 9&)
      PRINT pulls
      """, optimize), Is.EqualTo(" 7\n 8\n 0\n 9123\n 3\n"));
  }

  [Test]
  public void Bind_GivenInvalidCallback_WhenMapped_ThenDiagnostic() {
    var model = Bind(_SOURCE + "DIM e = MAP(Numbers(), AppendDigit)\n");
    Assert.That(model.Errors.Any(e => e.Message.Contains("MAP")), Is.True);
  }

  [Test]
  public void Bind_GivenUserMapFunction_WhenCalled_ThenOrdinaryFunctionWins() {
    const string source = """
      FUNCTION Map(BYVAL x AS INTEGER) AS INTEGER
        Map = x + 1
      END FUNCTION
      PRINT Map(4)
      """;
    Assert.That(Bind(source, Dialect.Pb35).Errors, Is.Empty);
  }
}
