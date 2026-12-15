using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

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

  private static IrModule Lower(string source, Dialect dialect = Dialect.Pb35) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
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
    var compare = Comparisons(main).Single();
    var truth = compare.Users.OfType<IrCmp>().Single().Users.OfType<IrCast>().Single();
    var assignment = truth.Users.OfType<IrStore>().Single();

    // When the aggregate optimization and normal constant simplification run.
    Assert.That(AggregateBlockScalarization.Run(main), Is.EqualTo(1));
    InstCombine.Run(main);

    // Then no memory comparison or floating comparison remains and BASIC truth is stored.
    Assert.Multiple(() => {
      Assert.That(Comparisons(main), Is.Empty);
      Assert.That(main.AllInstructions.OfType<IrLoad>().Any(load => load.Type == IrType.F64), Is.False);
      Assert.That(assignment.Value is IrConstantInt c && c.Type == IrType.I16 && c.ZeroExtended == expected,
        Is.True, "the original result assignment must receive the folded truth");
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

  [Test]
  public void Run_GivenSameNestedByRefRecord_WhenOptimized_ThenCompareDisappears() {
    var module = Lower(_RECORD + """
      TYPE Outer
        Tag AS INTEGER
        Item AS Rec
      END TYPE
      DIM r AS Outer
      PRINT Probe%(r)
      END
      FUNCTION Probe%(p AS Outer)
        Probe% = p.Item = p.Item
      END FUNCTION
      """);
    var probe = module.Functions.Single(fn => fn.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    Assert.That(Comparisons(probe).Count(), Is.EqualTo(1));
    Assert.That(AggregateBlockScalarization.Run(probe), Is.EqualTo(1));
    Assert.That(Comparisons(probe), Is.Empty);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenCheckedArrayElement_WhenCompareFolds_ThenBoundsChecksAreNotRemovedByTheFold() {
    var module = Lower("$ERROR BOUNDS ON\n" + _RECORD + """
      DIM a(0 TO 3) AS Rec
      PRINT (a(2) = a(2))
      END
      """, Dialect.Pb36);
    var main = module.Functions.Single(fn => fn.Name == "main");
    InstCombine.Run(main); // expose the identical constant byte offsets
    var checks = main.AllInstructions.OfType<IrCall>()
      .Where(call => call.Callee is IrFunction { Name: "rt_error" }).ToList();
    Assert.That(checks, Has.Count.EqualTo(2));

    Assert.That(AggregateBlockScalarization.Run(main), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(Comparisons(main), Is.Empty);
      Assert.That(main.AllInstructions.OfType<IrCall>(), Does.Contain(checks[0]).And.Contain(checks[1]));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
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

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenNumericSelfComparison_ThenBothOptimizerModesPrintBasicTruth(bool optimize) {
    const string source = """
      TYPE Pair
        A AS INTEGER
        B AS LONG
      END TYPE
      DIM r AS Pair
      r.A = 1
      r.B = 70000
      PRINT r = r
      PRINT r <> r
      END
      """;
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35);
    var model = Binder.Bind(unit, Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    Assert.That(Cpu8086.Run(image).Output, Is.EqualTo("-1 \r\n 0 \r\n"));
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
