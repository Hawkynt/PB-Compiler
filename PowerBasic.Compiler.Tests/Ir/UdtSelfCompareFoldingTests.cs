using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class UdtSelfCompareFoldingTests {

  private const string _RECORD = """
    TYPE Rec
      A AS DOUBLE
      B AS DOUBLE
      C AS DOUBLE
    END TYPE

    """;

  private static IrModule Lower(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35);
    var model = Binder.Bind(unit, Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    return module!;
  }

  private static IEnumerable<IrCall> Comparisons(IrFunction fn)
    => fn.AllInstructions.OfType<IrCall>().Where(call => call.Callee is IrFunction { Name: "rt_mem_compare" });

  [TestCase("=", 65535UL)]
  [TestCase("<>", 0UL)]
  public void Run_GivenSameRecord_WhenOptimized_ThenTruthIsConstant(string op, ulong expected) {
    // Given a record with floating storage and no observed field layout.
    var module = Lower(_RECORD + $"DIM r AS Rec\nx% = (r {op} r)\nPRINT x%\nEND");
    var main = module.Functions.Single(fn => fn.Name == "main");
    Assert.That(Comparisons(main).Count(), Is.EqualTo(1));

    // When the aggregate optimization and normal constant simplification run.
    Assert.That(AggregateBlockScalarization.Run(main), Is.EqualTo(1));
    InstCombine.Run(main);

    // Then no memory comparison or floating comparison remains and BASIC truth is stored.
    Assert.Multiple(() => {
      Assert.That(Comparisons(main), Is.Empty);
      Assert.That(main.AllInstructions.OfType<IrLoad>().Any(load => load.Type == IrType.F64), Is.False);
      Assert.That(main.AllInstructions.OfType<IrStore>().Any(store =>
        store.Value is IrConstantInt c && c.Type == IrType.I16 && c.ZeroExtended == expected), Is.True);
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void Pipeline_GivenSameRecord_WhenOptimizationIsDisabled_ThenCompareRemains() {
    var module = Lower(_RECORD + "DIM r AS Rec\nPRINT (r = r)\nEND");
    IrMiddleEndPipeline.Legalize().RunOnModule(module);
    Assert.That(Comparisons(module.Functions.Single(fn => fn.Name == "main")).Count(), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Pipeline_GivenSameArrayElement_WhenOptimized_ThenCompareDisappears() {
    var module = Lower(_RECORD + "DIM a(0 TO 3) AS Rec\nPRINT (a(2) = a(2))\nEND");
    var pipeline = IrMiddleEndPipeline.Standard();
    pipeline.VerifyEachPass = true;
    pipeline.RunOnModule(module);
    Assert.That(Comparisons(module.Functions.Single(fn => fn.Name == "main")), Is.Empty);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase("DIM a AS Rec, b AS Rec", "a = b")]
  [TestCase("DIM a(0 TO 3) AS Rec", "a(1) = a(2)")]
  public void Pipeline_GivenDistinctRecords_WhenOptimized_ThenCompareRemains(string declaration, string expression) {
    var module = Lower(_RECORD + $"{declaration}\nPRINT ({expression})\nEND");
    IrMiddleEndPipeline.Standard().RunOnModule(module);
    Assert.That(Comparisons(module.Functions.Single(fn => fn.Name == "main")).Count(), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenNestedStringField_WhenOptimized_ThenCompareRemains() {
    var module = Lower("""
      TYPE Inner
        Text AS STRING * 4
      END TYPE
      TYPE Outer
        Item AS Inner
      END TYPE
      DIM r AS Outer
      PRINT (r = r)
      END
      """);
    var main = module.Functions.Single(fn => fn.Name == "main");
    Assert.That(AggregateBlockScalarization.Run(main), Is.Zero);
    Assert.That(Comparisons(main).Count(), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenRepeatedIndexCalls_WhenOptimized_ThenNeitherEvaluationIsRemoved() {
    var module = Lower(_RECORD + """
      DIM a(0 TO 3) AS Rec
      PRINT (a(NextIndex%()) = a(NextIndex%()))
      END
      FUNCTION NextIndex%()
        STATIC n%
        n% = n% + 1
        NextIndex% = n%
      END FUNCTION
      """);
    var main = module.Functions.Single(fn => fn.Name == "main");
    Assert.That(AggregateBlockScalarization.Run(main), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(Comparisons(main).Count(), Is.EqualTo(1));
      Assert.That(main.AllInstructions.OfType<IrCall>().Count(call =>
        call.Callee is IrFunction f && f.Name.Equals("NextIndex", StringComparison.OrdinalIgnoreCase)), Is.EqualTo(2));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }
}
