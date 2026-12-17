using System.Globalization;
using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class ExecutableLayoutBatteryTests {

  private static readonly string _scenarioPath = Path.GetFullPath(Path.Combine(
    TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "tests", "layout", "LAYOUT.BAS"));

  [TestCase(false)]
  [TestCase(true)]
  public void Layout_GivenSameProfileAndTwoFinalImages_ThenScenarioAssertionsHold(bool optimize) {
    var scenario = ReadScenario(File.ReadAllText(_scenarioPath));
    var (_, baseline) = Compile(scenario.Source, optimize, null);
    var (_, optimized) = Compile(scenario.Source, optimize, scenario.Profile);
    var before = ExecutableLayoutMetrics.Replay(baseline, scenario.Profile, scenario.Startup);
    var after = ExecutableLayoutMetrics.Replay(optimized, scenario.Profile, scenario.Startup);

    TestContext.WriteLine($"{scenario.Name}: {before} -> {after}");
    if (scenario.Trace.Count != 0) {
      var beforeLocality = ExecutableLayoutMetrics.ReplayTrace(baseline, scenario.Trace, 4096, 64, 32, 64);
      var afterLocality = ExecutableLayoutMetrics.ReplayTrace(optimized, scenario.Trace, 4096, 64, 32, 64);
      TestContext.WriteLine($"Estimated locality: {beforeLocality} -> {afterLocality}");
    }
    foreach (var assertion in scenario.Assertions)
      Assert.That(Evaluate(assertion, optimized, scenario.Profile, before, after), Is.True,
        $"{scenario.Name}: {string.Join(" ", assertion)}; before={before}; after={after}");
  }

  [TestCase(false)]
  [TestCase(true)]
  [Category("Slow")]
  public void Execute_GivenProfiledAndUnprofiledExecutable_ThenBothMatchKnownOutput(bool optimize) {
    var scenario = ReadScenario(File.ReadAllText(_scenarioPath));
    var (baseline, _) = Compile(scenario.Source, optimize, null);
    var (optimized, _) = Compile(scenario.Source, optimize, scenario.Profile);
    var expected = DosBoxRunner.Normalize(DosBoxRunner.Run(baseline));
    // DosBoxRunner uses Assume, which NUnit rejects inside Assert.Multiple.
    var actual = DosBoxRunner.Normalize(DosBoxRunner.Run(optimized));

    Assert.Multiple(() => {
      Assert.That(expected, Is.EqualTo(" 42\n"));
      Assert.That(actual, Is.EqualTo(expected));
    });
  }

  [TestCase("' @profile block Work 0 -1")]
  [TestCase("' @assert unknown")]
  [TestCase("' @assert hot-pages-at-most nope")]
  public void ReadScenario_GivenMalformedDirective_ThenFails(string directive) {
    Assert.Throws<InvalidDataException>(() => ReadScenario("' @scenario Broken\n' @assert hot-pages-at-most 2\n" + directive));
  }

  private static (byte[] Executable, LinkedImage Image) Compile(string source, bool optimize, PostLinkProfile? profile) {
    const string name = "LAYOUT.BAS";
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, name, Dialect.Pb36), name, Dialect.Pb36),
      Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, PostLinkProfile = profile };
    var executable = generator.EmitExecutable([DiamondUnit()], []);
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var listing = generator.DescribeImage(includeLayout: true);
    Assert.That(listing.Layout, Is.Not.Null);
    var text = Listing.Render(name, model, listing);
    Assert.That(text, Does.Contain("Blocks").And.Contain("LAYOUTFIXTURE:Work#0"));
    Assert.That(text, Does.Contain(profile == null ? "unknown" : "hot"));
    return (executable, listing.Layout!);
  }

  // XOR AX,AX; JZ hot; MOV AX,7; JMP done; hot: MOV AX,42; done: RET.
  // The chosen input always takes the hot arm. The cold arm remains part of the layout.
  private static PbuFile DiamondUnit() {
    var unit = new PbuFile {
      Name = "LAYOUTFIXTURE",
      Code = [0x31, 0xC0, 0x74, 0x05, 0xB8, 0x07, 0x00, 0xEB, 0x03, 0xB8, 0x2A, 0x00, 0xC3],
    };
    unit.Exports.Add(new("Work", PbuExportKind.Function, 0, 0));
    unit.Fragments.Add(new("Work", 0, 0, 4, 2, PbuFragmentControlKind.Conditional,
      2, 1, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 4, 5, 3, PbuFragmentControlKind.Unconditional, 3, -1, 0, [3]));
    unit.Fragments.Add(new("Work", 2, 9, 3, 3, PbuFragmentControlKind.Unconditional, 3, -1, 0, [3]));
    unit.Fragments.Add(new("Work", 3, 12, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(2, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 9));
    unit.RelativeFixups.Add(new(7, 2, PbuRelativeFixupKind.Jump, 0, 12));
    return unit;
  }

  private sealed record Scenario(string Name, string Source, PostLinkProfile Profile, PostLinkProfile Startup,
    IReadOnlyList<PostLinkBlockId> Trace, IReadOnlyList<string[]> Assertions);

  private static Scenario ReadScenario(string source) {
    string? name = null;
    var profile = new PostLinkProfile();
    var startup = new PostLinkProfile();
    var assertions = new List<string[]>();
    var trace = new List<PostLinkBlockId>();
    foreach (var line in source.Split('\n')) {
      var text = line.Trim();
      if (!text.StartsWith("' @", StringComparison.Ordinal))
        continue;
      var parts = text[3..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
      switch (parts) {
        case ["scenario", var scenario] when name == null:
          name = scenario;
          break;
        case ["profile", "block", var function, var id, var count]:
          profile.AddBlockCount(new(function, ParseId(id)), ParseCount(count));
          break;
        case ["profile", "edge", var function, var from, var to, var count]:
          profile.AddEdgeCount(new(function, ParseId(from)), new(function, ParseId(to)), ParseCount(count));
          break;
        case ["startup", "block", var function, var id, var count]:
          startup.AddBlockCount(new(function, ParseId(id)), ParseCount(count));
          break;
        case ["trace", var function, var id]:
          trace.Add(new(function, ParseId(id)));
          break;
        case ["assert", .. var assertion] when IsValidAssertion(assertion):
          assertions.Add(assertion);
          break;
        default:
          throw new InvalidDataException($"invalid layout directive: {line}");
      }
    }
    if (name == null || assertions.Count == 0)
      throw new InvalidDataException("layout scenario requires a name and assertions");
    return new(name, source, profile, startup, trace, assertions);
  }

  private static int ParseId(string text)
    => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
      ? value : throw new InvalidDataException($"invalid block ID: {text}");

  private static ulong ParseCount(string text)
    => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
      ? value : throw new InvalidDataException($"invalid profile count: {text}");

  private static bool IsValidAssertion(string[] assertion) => assertion switch {
    ["adjacent-functions", _, _] or ["cold-section", _]
      or ["weighted-branch-distance-less-than-unoptimized"] or ["startup-pages-less-than-unoptimized"] => true,
    ["hot-pages-at-most", var count] => int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out _),
    ["weighted-fallthrough-ratio-at-least", var ratio] => TryRatio(ratio, out _),
    _ => false,
  };

  private static bool TryRatio(string text, out decimal ratio)
    => decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out ratio)
      && ratio is >= 0 and <= 1;

  private static bool Evaluate(string[] assertion, LinkedImage image, PostLinkProfile profile,
      ExecutableLayoutMeasurement before, ExecutableLayoutMeasurement after) => assertion switch {
    ["adjacent-functions", var first, var second] => ExecutableLayoutMetrics.AreAdjacent(image, first, second),
    ["cold-section", var function] => ExecutableLayoutMetrics.IsCold(image, profile, function),
    ["hot-pages-at-most", var count] => after.HotPages <= ParseId(count),
    ["weighted-fallthrough-ratio-at-least", var ratio] => TryRatio(ratio, out var limit)
      && after.WeightedFallthroughRatio >= limit,
    ["weighted-branch-distance-less-than-unoptimized"] => after.WeightedBranchDistance < before.WeightedBranchDistance,
    ["startup-pages-less-than-unoptimized"] => after.StartupPages < before.StartupPages,
    _ => throw new InvalidDataException($"unknown assertion: {string.Join(" ", assertion)}"),
  };
}
