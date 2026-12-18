using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class RuntimeHelperClusteringTests {

  [Test]
  public void Order_GivenSeparatedRelatedSections_ThenTheyBecomeNeighborsWithoutChangingMembership() {
    var analysis = new RuntimeTrimmer.Analysis([
      new("strings", new HashSet<string> { "free", "cell" }),
      new("unrelated", new HashSet<string>()),
      new("release", new HashSet<string> { "allocate" }),
      new("unused", new HashSet<string> { "allocate" }),
      new("data", new HashSet<string> { "allocate" }),
    ], new Dictionary<string, string> {
      ["allocate"] = "strings", ["free"] = "release", ["cell"] = "data",
    }, new HashSet<string>());

    var order = analysis.OrderProcedures(["strings", "unrelated", "release"]);

    Assert.That(order, Is.EqualTo(new[] { "strings", "release", "unrelated" }));
  }

  [Test]
  public void Order_GivenNoAffinityOrAlreadyAdjacent_ThenOriginalOrderIsRetained() {
    var analysis = new RuntimeTrimmer.Analysis([
      new("a", new HashSet<string> { "b_label" }),
      new("b", new HashSet<string>()),
      new("c", new HashSet<string>()),
    ], new Dictionary<string, string> { ["b_label"] = "b" }, new HashSet<string>());

    Assert.Multiple(() => {
      Assert.That(analysis.OrderProcedures([]), Is.Empty);
      Assert.That(analysis.OrderProcedures(["c"]), Is.EqualTo(new[] { "c" }));
      Assert.That(analysis.OrderProcedures(["c", "a", "b"]), Is.EqualTo(new[] { "c", "a", "b" }));
      Assert.That(analysis.OrderProcedures(["b", "c"]), Is.EqualTo(new[] { "b", "c" }));
    });
  }

  [Test]
  public void Emit_GivenFullProcedureGraph_ThenAllLabelsSurviveClusteredEmission() {
    var baseline = new Assembler();
    var faithful = new DosRuntime { EnableTargetOptimizations = true };
    faithful.EmitEntry(baseline, baseline.DefineLabel());
    faithful.EmitProcedures(baseline);

    var clustered = new Assembler();
    var runtime = new DosRuntime { EnableTargetOptimizations = true };
    runtime.EmitEntry(clustered, clustered.DefineLabel());
    runtime.BindDeferred(clustered);
    var original = runtime.ProcedureSections().Select(section => section.Name).ToArray();
    var order = RuntimeTrimmer.Instance.OrderProcedures(original);
    runtime.EmitOrderedProcedures(clustered, order);

    Assert.Multiple(() => {
      Assert.That(order, Is.EquivalentTo(original));
      Assert.That(order, Is.Not.EqualTo(original), "the real graph must yield a different placement");
      Assert.That(clustered.KnownNamedLabels.Where(label => label.IsBound).Select(label => label.Name),
        Is.EquivalentTo(baseline.KnownNamedLabels.Where(label => label.IsBound).Select(label => label.Name)));
    });
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenStringAndArrayHelpers_ThenBothModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(3)
      20 A$ = ""
      30 FOR I% = 1 TO 2
      40 A$ = A$ + CHR$(64 + I%)
      50 A%(I%) = 20 + I%
      60 NEXT I%
      70 PRINT A$
      80 PRINT A%(1) + A%(1)
      90 END
      """;

    var baseline = Cpu8086.Run(Compile(source, dialect, false));
    var optimized = Cpu8086.Run(Compile(source, dialect, true));

    Assert.Multiple(() => {
      Assert.That(baseline.ExitCode, Is.Zero);
      Assert.That(optimized.ExitCode, Is.Zero);
      Assert.That(baseline.Output, Does.Contain("AB"));
      Assert.That(baseline.Output, Does.Contain("42"));
      Assert.That(optimized.Output, Is.EqualTo(baseline.Output));
    });
  }

  private static byte[] Compile(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return image;
  }
}
