using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;

namespace PowerBasic.Compiler.Tests.Semantics;

[TestFixture]
[NonParallelizable]
public sealed class LazySequenceTests {
  private const string _SOURCE = """
    DIM pulls AS SHARED INTEGER
    DIM maps AS SHARED INTEGER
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
  public void Compile_GivenNestedSequence_WhenEmitted_ThenNoBackendErrors(bool optimize) {
    var model = Bind(_SOURCE + """
      DIM e = TAKE(FILTER(MAP(Numbers(), Twice), Keep), 2)
      FOR EACH n% IN e
        PRINT n%
      NEXT
      PRINT REDUCE(TAKE(Numbers(), 3), AppendDigit, 0&)
      """);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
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

  [TestCase(true)]
  [TestCase(false)]
  [Category("Slow")]
  public void Execute_GivenStoredSource_WhenAdapted_ThenSourceIndependentAndResettable(bool optimize) {
    const string source = """
      FUNCTION Finite(BYVAL n AS INTEGER) AS INTEGER
        FOR i% = 1 TO n
          YIELD i%
        NEXT
      END FUNCTION
      DIM s AS Finite
      s = Finite(3)
      DIM e = TAKE(s, 2)
      FOR EACH n% IN e
        PRINT n%
      NEXT
      e.Reset
      FOR EACH n% IN e
        PRINT n%
      NEXT
      FOR EACH n% IN s
        PRINT n%
      NEXT
      """;
    Assert.That(Run(source, optimize), Is.EqualTo(" 1\n 2\n 1\n 2\n 1\n 2\n 3\n"));
  }

  [Test]
  public void Bind_GivenLegacyDialect_WhenReduced_ThenGateDiagnostic() {
    var model = Bind("PRINT REDUCE(1, F, 0)\n", Dialect.Pb35);
    Assert.That(model.Errors.Any(e => e.Message.Contains("requires PowerBASIC 3.6")), Is.True);
  }

  private const string _NESTED = """
    FUNCTION Finite(BYVAL n AS INTEGER) AS INTEGER
      FOR i% = 1 TO n
        YIELD i%
      NEXT
    END FUNCTION
    FUNCTION Twice(BYVAL n AS INTEGER) AS INTEGER
      Twice = n * 2
    END FUNCTION
    FUNCTION Outer(BYVAL n AS INTEGER) AS INTEGER
      FOR EACH x% IN TAKE(MAP(Finite(5), Twice), n)
        YIELD x%
      NEXT
    END FUNCTION
    FOR EACH x% IN Outer(3)
      PRINT x%
    NEXT
    """;

  [Test]
  public void Bind_GivenYieldingPipeline_WhenBound_ThenAdapterPersistsInOuterEnumerator() {
    var model = Bind(_NESTED);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    Assert.That(model.Udts["Outer"].FindField("$fe1")?.Type, Is.InstanceOf<UdtType>());
  }

  [TestCase(true)]
  [TestCase(false)]
  [Category("Slow")]
  public void Execute_GivenYieldingPipeline_WhenResumed_ThenContinuesWithoutRestart(bool optimize) {
    Assert.That(Run(_NESTED, optimize), Is.EqualTo(" 2\n 4\n 6\n"));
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
