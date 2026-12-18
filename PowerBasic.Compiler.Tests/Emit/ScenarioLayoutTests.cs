using System.Text;
using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class ScenarioLayoutTests {

  [Test]
  public void Link_GivenConflictingWorkloads_ThenWeightSelectsLayoutAndReportsRegression() {
    var linker = new Linker();
    linker.UseScenarioLayout(Profiles(1, 3), 4);
    var image = linker.Link(BranchUnit());

    Assert.Multiple(() => {
      Assert.That(image.Fragments.Select(fragment => fragment.BlockId), Is.EqualTo(new[] { 0, 2, 1 }));
      Assert.That(image.Code[..5], Is.EqualTo(new byte[] { 0x90, 0x75, 0x01, 0xC3, 0xC3 }));
      Assert.That(image.ResolvedExports["Work"], Is.Zero);
      Assert.That(image.ScenarioLayout!.BeforeCost, Is.EqualTo(7));
      Assert.That(image.ScenarioLayout.AfterCost, Is.EqualTo(5));
      Assert.That(image.ScenarioLayout.Scenarios, Is.EqualTo(new[] {
        new ScenarioLayoutResult("batch", 3, 2, 1),
        new ScenarioLayoutResult("interactive", 1, 1, 2),
      }));
    });
  }

  [TestCase(3u, 1u)]
  [TestCase(1u, 1u)]
  public void Link_GivenNoStrictImprovement_ThenRetainsOriginalBytes(uint first, uint second) {
    var baseline = new Linker().Link(BranchUnit());
    var linker = new Linker();
    linker.UseScenarioLayout(Profiles(first, second), 4);
    var image = linker.Link(BranchUnit());

    Assert.Multiple(() => {
      Assert.That(image.Code, Is.EqualTo(baseline.Code));
      Assert.That(image.ScenarioLayout!.AfterCost, Is.EqualTo(image.ScenarioLayout.BeforeCost));
    });
  }

  [Test]
  public void Link_GivenSpanningFragmentAndSharedPage_ThenCountsDistinctPagesAtAlignedUnitBase() {
    var unit = BranchUnit();
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), ulong.MaxValue);
    profile.AddBlockCount(new("Work", 1), 1);
    profile.AddBlockCount(new("Unknown", 42), 1);
    var linker = new Linker();
    linker.AddUnit(unit);
    linker.UseScenarioLayout(new([new("single", 1, profile)]), 4);
    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });

    Assert.Multiple(() => {
      Assert.That(image.Fragments.First().Offset, Is.EqualTo(2));
      Assert.That(image.ScenarioLayout!.Scenarios.Single().BeforePages, Is.EqualTo(2));
      Assert.That(image.ScenarioLayout.AfterCost, Is.EqualTo(2));
    });
  }

  [Test]
  public void SaveLoad_GivenNamedProfiles_ThenWeightsAndCountersRoundTripDeterministically() {
    var profile = Profiles(1, uint.MaxValue);
    using var first = new MemoryStream();
    profile.Save(first);
    first.Position = 0;
    var loaded = ScenarioLayoutProfile.Load(first);
    using var second = new MemoryStream();
    loaded.Save(second);

    Assert.Multiple(() => {
      Assert.That(second.ToArray(), Is.EqualTo(first.ToArray()));
      Assert.That(loaded.Scenarios.Select(scenario => scenario.Name), Is.EqualTo(new[] { "batch", "interactive" }));
      Assert.That(loaded.Scenarios[0].Weight, Is.EqualTo(uint.MaxValue));
      Assert.That(loaded.Scenarios[0].Profile.BlockCounts[new("Work", 2)], Is.EqualTo(1));
      Assert.That(loaded.Scenarios[0].Profile.EdgeCounts[new(new("Work", 0), new("Work", 2))], Is.EqualTo(1));
    });
  }

  [Test]
  public void Construct_GivenInvalidScenario_ThenRejectsInput() {
    var profile = new PostLinkProfile();
    Assert.Multiple(() => {
      Assert.Throws<ArgumentException>(() => new ScenarioLayoutProfile([new("same", 1, profile),
        new("same", 2, profile)]));
      Assert.Throws<ArgumentOutOfRangeException>(() => new ScenarioLayoutProfile([new("zero", 0, profile)]));
      Assert.Throws<ArgumentOutOfRangeException>(() => new Linker().UseScenarioLayout(Profiles(1, 1), 0));
    });
  }

  [TestCase("{\"format\":\"pb-layout-scenarios\",\"version\":2,\"scenarios\":[]}")]
  [TestCase("{\"format\":\"pb-layout-scenarios\",\"version\":1,\"scenarios\":[{\"name\":\"bad\",\"weight\":0}]}")]
  [TestCase("{")]
  public void Load_GivenMalformedContainer_ThenRejectsInput(string json) {
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
    Assert.Throws<InvalidDataException>(() => ScenarioLayoutProfile.Load(stream));
  }

  [TestCase(0, 2)]
  [TestCase(1, 1)]
  public void Execute_GivenReorderedConditional_ThenBothPathsReturnTheirOriginalExitCode(int input, int expected) {
    // AL selects which arm exits the program; the physical fallthrough must change, not the result.
    var unit = new PbuFile {
      Name = "MAIN",
      Code = [0xB0, (byte)input, 0x3C, 0, 0x74, 5, 0xB8, 1, 0x4C, 0xCD, 0x21,
        0xB8, 2, 0x4C, 0xCD, 0x21],
    };
    unit.Fragments.Add(new("Work", 0, 0, 6, 4, PbuFragmentControlKind.Conditional,
      2, 1, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 6, 5, 5, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 2, 11, 5, 5, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(4, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 11));

    var baseline = new Linker().Link(unit);
    var interactive = PostLinkSampleAttribution.Attribute(baseline, [new(0), new(6)]);
    var batch = PostLinkSampleAttribution.Attribute(baseline, [new(0), new(11)]);
    var linker = new Linker();
    linker.UseScenarioLayout(new([new("interactive", 1, interactive), new("batch", 3, batch)]), 11);
    var optimized = linker.Link(unit);

    var before = new MzExeWriter(baseline.Code);
    var after = new MzExeWriter(optimized.Code);
    before.SetStackAfterImage(256);
    after.SetStackAfterImage(256);
    var baselineRun = Cpu8086.Run(before.ToArray());
    var optimizedRun = Cpu8086.Run(after.ToArray());

    Assert.Multiple(() => {
      Assert.That(optimized.Fragments.Select(fragment => fragment.BlockId), Is.EqualTo(new[] { 0, 2, 1 }));
      Assert.That(optimized.ScenarioLayout!.AfterCost, Is.LessThan(optimized.ScenarioLayout.BeforeCost));
      Assert.That(baselineRun.ExitCode, Is.EqualTo(expected));
      Assert.That(optimizedRun.ExitCode, Is.EqualTo(baselineRun.ExitCode));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  private static IEnumerable<TestCaseData> DialectModes() {
    foreach (var dialect in Enum.GetValues<Dialect>()) {
      yield return new(dialect, false);
      yield return new(dialect, true);
    }
  }

  [TestCaseSource(nameof(DialectModes))]
  [Category("Slow")]
  public void Execute_GivenLinkedScenarioLayout_ThenPortableOutputIsUnchanged(Dialect dialect, bool optimize) {
    const string source = """
      10 A% = 0
      20 FOR I% = 1 TO 6
      30 A% = A% + I%
      40 NEXT I%
      50 PRINT A% * 2
      60 END
      """;
    CodeGenerator Generator() {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      return new(model) { Optimize = optimize };
    }

    var baseline = Generator();
    var weighted = Generator();
    weighted.LayoutScenarios = Profiles(1, 3);
    weighted.ScenarioPageSize = 4;
    var baselineImage = baseline.EmitExecutable([WideBranchUnit()], []);
    var weightedImage = weighted.EmitExecutable([WideBranchUnit()], []);
    Assert.That(baseline.Errors, Is.Empty, "baseline: " + string.Join("; ", baseline.Errors));
    Assert.That(weighted.Errors, Is.Empty, "weighted: " + string.Join("; ", weighted.Errors));
    Assert.That(weighted.LastScenarioLayout!.AfterCost, Is.LessThan(weighted.LastScenarioLayout.BeforeCost));

    var before = Cpu8086.Run(baselineImage);
    var after = Cpu8086.Run(weightedImage);
    Assert.Multiple(() => {
      Assert.That(before.ExitCode, Is.Zero);
      Assert.That(after.ExitCode, Is.Zero);
      Assert.That(before.Output.Trim(), Is.EqualTo("42"));
      Assert.That(after.Output, Is.EqualTo(before.Output));
    });
  }

  private static PbuFile WideBranchUnit() {
    var unit = new PbuFile {
      Name = "WORK",
      Code = [0x90, 0x74, 9, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0xC3, 0xC3],
    };
    unit.Exports.Add(new("Work", PbuExportKind.Sub, 0, 0));
    unit.Fragments.Add(new("Work", 0, 0, 3, 1, PbuFragmentControlKind.Conditional,
      2, 1, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 3, 9, 9, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 2, 12, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 12));
    return unit;
  }

  private static ScenarioLayoutProfile Profiles(uint first, uint second) {
    var baseline = new Linker().Link(BranchUnit());
    var interactive = PostLinkSampleAttribution.Attribute(baseline, [new(0), new(3)]);
    var batch = PostLinkSampleAttribution.Attribute(baseline, [new(0), new(4)]);
    return new([new("interactive", first, interactive), new("batch", second, batch)]);
  }

  private static PbuFile BranchUnit() {
    var unit = new PbuFile { Name = "WORK", Code = [0x90, 0x74, 0x01, 0xC3, 0xC3] };
    unit.Exports.Add(new("Work", PbuExportKind.Sub, 0, 0));
    unit.Fragments.Add(new("Work", 0, 0, 3, 1, PbuFragmentControlKind.Conditional,
      2, 1, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 3, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 2, 4, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 4));
    return unit;
  }
}
