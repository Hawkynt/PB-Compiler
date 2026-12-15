using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class WeightedCallGraphClusteringTests {

  [TestCase(false)]
  [TestCase(true)]
  public void Link_GivenHotNonAdjacentCallee_ThenMovesWholeProcedureAndRepatchesReferences(bool observed) {
    var unit = BuildUnit();
    var linker = new Linker();
    var profile = new IrProfile();
    profile.AddCallCount("A", 0, 0, "C", 100);
    linker.UseFunctionClustering(observed ? profile : null);

    var linked = linker.Link(unit);

    Assert.Multiple(() => {
      Assert.That(linked.Fragments.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.Function),
        Is.EqualTo(new[] { "A", "C", "B" }));
      Assert.That(linked.ResolvedExports["A"], Is.EqualTo(1));
      Assert.That(linked.ResolvedExports["B"], Is.EqualTo(9));
      Assert.That(linked.ResolvedExports["C"], Is.EqualTo(8));
      Assert.That(linked.Code[..10], Is.EqualTo(new byte[] {
        0xC3, 0xE8, 0x04, 0x00, 0xB8, 0x09, 0x00, 0xC3, 0xC3, 0xC3,
      }));
      Assert.That(linked.Data, Is.EqualTo(new byte[] { 9, 0 }));
      Assert.That(unit.Code[2], Is.EqualTo(5), "the input object must not be modified");
      Assert.That(unit.Data[0], Is.EqualTo(8));
    });
  }

  [Test]
  public void Link_GivenExplicitZeroOrDisabledOptimization_ThenKeepsOriginalOrder() {
    var unit = BuildUnit();
    var baseline = new Linker().Link(unit);
    var profile = new IrProfile();
    profile.AddCallCount("A", 0, 0, "C", 0);
    profile.AddCallCount("B", 0, 0, "C", ulong.MaxValue); // stale pair: no such CALL
    var linker = new Linker();
    linker.UseFunctionClustering(profile);

    var linked = linker.Link(unit);

    Assert.Multiple(() => {
      Assert.That(linked.Code, Is.EqualTo(baseline.Code));
      Assert.That(linked.Data, Is.EqualTo(baseline.Data));
      Assert.That(linked.ResolvedExports["B"], Is.EqualTo(8));
    });
  }

  [Test]
  public void Link_GivenShortCrossProcedureTransfer_ThenKeepsOriginalOrder() {
    var unit = BuildUnit();
    unit.Code = [.. unit.Code, 0xEB, 0xFD]; // opaque short jump back to C
    unit.RelativeFixups.Add(new(10, 2, PbuRelativeFixupKind.Jump, 0, 9));
    var linker = new Linker();
    linker.UseFunctionClustering();

    var linked = linker.Link(unit);

    Assert.That(linked.ResolvedExports["C"], Is.EqualTo(9));
  }

  [Test]
  public void Link_GivenOpaqueGap_ThenDoesNotMoveProceduresAcrossIt() {
    var unit = BuildUnit();
    unit.Code = [.. unit.Code[..9], 0x90, 0xC3];
    unit.Code[2] = 6;
    unit.Exports[2] = unit.Exports[2] with { CodeOffset = 10 };
    unit.Fragments[2] = unit.Fragments[2] with { Offset = 10 };
    unit.RelativeFixups[0] = unit.RelativeFixups[0] with { TargetOffset = 10 };
    var linker = new Linker();
    linker.UseFunctionClustering();

    var linked = linker.Link(unit);

    Assert.That(linked.Code[..11], Is.EqualTo(unit.Code));
  }

  [TestCase(false, "C")]
  [TestCase(true, "D")]
  public void Link_GivenCompetingCallEdges_ThenWeightsAndStableTiesDetermineAdjacency(bool observed, string next) {
    var unit = new PbuFile { Name = "MAIN", Code = [0xE8, 5, 0, 0xE8, 3, 0, 0xC3, 0xC3, 0xC3, 0xC3] };
    unit.Fragments.Add(new("A", 0, 0, 7, 7, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    foreach (var (name, offset) in new[] { ("B", 7u), ("C", 8u), ("D", 9u) })
      unit.Fragments.Add(new(name, 0, offset, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, 8));
    unit.RelativeFixups.Add(new(3, 3, PbuRelativeFixupKind.Call, 0, 9));
    var profile = new IrProfile();
    profile.AddCallCount("A", 0, 0, "C", 10);
    profile.AddCallCount("A", 0, 1, "D", ulong.MaxValue);
    profile.AddCallCount("A", 0, 2, "D", 10);
    var linker = new Linker();
    linker.UseFunctionClustering(observed ? profile : null);

    var linked = linker.Link(unit);

    Assert.That(linked.Fragments.OrderBy(fragment => fragment.Offset).Skip(1).First().Function, Is.EqualTo(next));
  }

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  [NonParallelizable]
  public void Execute_GivenLinkedCallChain_ThenObservableOutputIsUnchanged(Dialect dialect, bool optimize) {
    var unit = new PbuFile {
      Name = "CHAIN",
      Code = [0xE8, 5, 0, 0xC3, 0xB8, 7, 0, 0xC3, 0xB8, 42, 0, 0xC3],
    };
    unit.Exports.Add(new("Work", PbuExportKind.Function, 0, 0));
    foreach (var (name, offset) in new[] { ("Work", 0u), ("Cold", 4u), ("Hot", 8u) })
      unit.Fragments.Add(new(name, 0, offset, 4, 4, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, 8));

    const string source = """
      DECLARE FUNCTION Work%()
      PRINT Work%()
      END
      """;
    var syntax = Parser.Parse(Lexer.Tokenize(source, "MAIN.BAS", dialect), "MAIN.BAS", dialect);
    var model = Binder.Bind(syntax, dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable([unit], []);
    Assert.That(generator.Errors, Is.Empty, "link: " + string.Join("; ", generator.Errors));

    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)), Is.EqualTo(" 42\n"));
  }

  private static PbuFile BuildUnit() {
    var unit = new PbuFile {
      Name = "MAIN",
      Code = [0xC3, 0xE8, 0x05, 0x00, 0xB8, 0x08, 0x00, 0xC3, 0xC3, 0xC3],
      Data = [8, 0],
    };
    unit.Exports.Add(new("A", PbuExportKind.Sub, 0, 1));
    unit.Exports.Add(new("B", PbuExportKind.Sub, 0, 8));
    unit.Exports.Add(new("C", PbuExportKind.Sub, 0, 9));
    unit.Fragments.Add(new("A", 0, 1, 7, 7, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 0, 8, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("C", 0, 9, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 3, PbuRelativeFixupKind.Call, 0, 9));
    unit.Fixups.Add(new(5, PbuFixupKind.NearCode, 0));
    unit.Fixups.Add(new(0, PbuFixupKind.NearCode, 0, InData: true));
    return unit;
  }
}
