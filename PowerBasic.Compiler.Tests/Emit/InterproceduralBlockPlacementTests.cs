using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class InterproceduralBlockPlacementTests {

  [Test]
  public void Link_GivenTwoSampledProcedures_ThenHotBlocksShareOneRegionAndTargetsMove() {
    var unit = BuildUnit();
    var image = Link(unit, Profile());

    Assert.Multiple(() => {
      Assert.That(image.Fragments.Select(fragment => (fragment.Function, fragment.BlockId)),
        Is.EqualTo(new[] { ("A", 0), ("A", 2), ("B", 0), ("B", 2), ("A", 1), ("B", 1) }));
      Assert.That(image.Code, Is.EqualTo(new byte[] {
        0xE8, 3, 0, 0x75, 5, 0xC3, 0x90, 0x75, 3, 0xC3, 0x90, 0xC3, 0x90, 0xC3,
      }));
      Assert.That(image.ResolvedExports["A"], Is.Zero);
      Assert.That(image.ResolvedExports["B"], Is.EqualTo(6));
      Assert.That(image.ResolvedExports["ColdA"], Is.EqualTo(10));
      Assert.That(image.Data, Is.EqualTo(new byte[] { 10, 0 }));
      Assert.That(unit.Code[1], Is.EqualTo(5), "the input remains reusable");
    });

    var sampled = PostLinkSampleAttribution.Attribute(image, [new(10, 7), new(6, 9)]);
    Assert.That(sampled.BlockCounts[new("A", 1)], Is.EqualTo(7));
    Assert.That(sampled.BlockCounts[new("B", 0)], Is.EqualTo(9));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Link_GivenNoUsableProfileOrOpaqueGap_ThenOrderIsUnchanged(bool gap) {
    var unit = BuildUnit(gap);
    var baseline = Link(unit, null);
    // Keep the cold blocks above O0366's 1% split threshold so only O0363 is under test.
    var image = Link(unit, gap ? Profile(coldCount: 2) : new PostLinkProfile());

    Assert.That(image.Code, Is.EqualTo(baseline.Code));
    Assert.That(image.Fragments, Is.EqualTo(baseline.Fragments));
  }

  [Test]
  public void Link_GivenAnUnsampledProcedure_ThenItIsNotReordered() {
    var unit = BuildUnit();
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("A", 0), 100);
    profile.AddBlockCount(new("A", 2), 100);

    Assert.That(Link(unit, profile).Code, Is.EqualTo(Link(unit, null).Code));
  }

  [Test]
  public void Link_GivenIdenticalLocalIdsInDifferentProcedures_ThenNoCrossProcedureFallthroughIsCreated() {
    var unit = new PbuFile { Name = "MAIN", Code = [0x90, 0xEB, 0xFD, 0xC3, 0xC3] };
    unit.Fragments.Add(new("A", 0, 0, 3, 1, PbuFragmentControlKind.Unconditional, 0, -1, 0, [0]));
    unit.Fragments.Add(new("A", 1, 3, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 0, 4, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 2, PbuRelativeFixupKind.Jump, 0, 0));
    var image = Link(unit, Profile());

    Assert.Multiple(() => {
      Assert.That(image.Fragments.Select(fragment => (fragment.Function, fragment.BlockId)),
        Is.EqualTo(new[] { ("A", 0), ("B", 0), ("A", 1) }));
      Assert.That(image.Code[..3], Is.EqualTo(new byte[] { 0x90, 0xEB, 0xFD }));
    });
  }

  [Test]
  public void Link_GivenAnUnreachableRetainedShortBranch_ThenKeepsTheSafeLayout() {
    var unit = BuildUnit();
    // An opaque prefix jumps to A's cold block. The large hot B tail would
    // place that target beyond the signed-byte range of the retained jump.
    unit.Code = [0xEB, 5, .. unit.Code[..^1], .. Enumerable.Repeat((byte)0x90, 200), 0xC3];
    for (var i = 0; i < unit.Fragments.Count; ++i) {
      var fragment = unit.Fragments[i];
      var growth = fragment.Function == "B" && fragment.BlockId == 2 ? 200u : 0u;
      unit.Fragments[i] = fragment with {
        Offset = fragment.Offset + 2, Length = fragment.Length + growth, BodyLength = fragment.BodyLength + growth,
      };
    }
    for (var i = 0; i < unit.RelativeFixups.Count; ++i) {
      var fixup = unit.RelativeFixups[i];
      unit.RelativeFixups[i] = fixup with {
        InstructionOffset = fixup.InstructionOffset + 2, TargetOffset = fixup.TargetOffset + 2,
      };
    }
    for (var i = 0; i < unit.Exports.Count; ++i)
      unit.Exports[i] = unit.Exports[i] with { CodeOffset = unit.Exports[i].CodeOffset + 2 };
    unit.Data[0] = 7;
    unit.RelativeFixups.Add(new(0, 2, PbuRelativeFixupKind.Jump, 0, 7));

    var baseline = Link(unit, null);
    var optimized = Link(unit, Profile());

    Assert.That(optimized.Code, Is.EqualTo(baseline.Code));
    Assert.That(optimized.Fragments, Is.EqualTo(baseline.Fragments));
  }

  [TestCase(false, "AB")]
  [TestCase(true, "ab")]
  public void Run_GivenBothBranchOutcomes_ThenObservableOutputMatchesUnprofiledLink(bool cold, string expected) {
    var unit = BuildOutputUnit(cold);

    var baseline = Link(unit, null);
    var optimized = Link(unit, Profile());
    Assert.That(optimized.Fragments.Select(fragment => (fragment.Function, fragment.BlockId)),
      Is.EqualTo(new[] { ("A", 0), ("A", 2), ("B", 0), ("B", 2), ("A", 1), ("B", 1) }));

    var before = Cpu8086.Run(Executable(baseline));
    var after = Cpu8086.Run(Executable(optimized));
    Assert.Multiple(() => {
      Assert.That(before.ExitCode, Is.Zero);
      Assert.That(after.ExitCode, Is.Zero);
      Assert.That(before.Output, Is.EqualTo(expected));
      Assert.That(after.Output, Is.EqualTo(before.Output));
    });
  }

  [Test]
  public void Listing_GivenNoncontiguousProcedures_ThenShowsEveryFinalBlockRange() {
    const string source = "END";
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36),
      Dialect.Pb36);
    var unit = BuildUnit();
    var image = Link(unit, Profile());
    var info = new CodeGenerator.ListingInfo(image.Code.Length, image.Data.Length, 0,
      PbuCpuFlags.None, [], [], []) { Fragments = image.Fragments };

    var listing = Listing.Render("T.BAS", model, info);

    Assert.Multiple(() => {
      Assert.That(listing, Does.Contain("Basic blocks"));
      Assert.That(listing, Does.Contain("0006  0003  MAIN:B#0"));
      Assert.That(listing, Does.Contain("000A  0002  MAIN:A#1"));
      Assert.That(listing.IndexOf("MAIN:B#0", StringComparison.Ordinal),
        Is.LessThan(listing.IndexOf("MAIN:A#1", StringComparison.Ordinal)));
    });
  }

  private static IEnumerable<TestCaseData> DialectModes() {
    foreach (var dialect in Enum.GetValues<Dialect>())
      foreach (var optimize in new[] { false, true })
        yield return new TestCaseData(dialect, optimize);
  }

  [TestCaseSource(nameof(DialectModes))]
  [Category("Slow")]
  public void Run_GivenAnyDialectAndOptimizerMode_ThenProfiledLinkMatchesBaseline(Dialect dialect, bool optimize) {
    var hasProcedures = DialectFacts.IsAvailable(LanguageFeature.Procedures, dialect);
    var source = hasProcedures
      ? "DECLARE SUB A()\nDECLARE SUB B()\nCALL A\nCALL B\nPRINT 42\nEND"
      : "10 PRINT 42\n20 END";

    CodeGenerator Compile(PostLinkProfile? profile) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      return new CodeGenerator(model) { Optimize = optimize, PostLinkProfile = profile };
    }

    var baseline = Compile(null);
    var optimized = Compile(Profile());
    var before = baseline.EmitExecutable([BuildOutputUnit(false)], []);
    var after = optimized.EmitExecutable([BuildOutputUnit(false)], []);
    Assert.That(baseline.Errors, Is.Empty, string.Join("; ", baseline.Errors));
    Assert.That(optimized.Errors, Is.Empty, string.Join("; ", optimized.Errors));

    var baselineRun = Cpu8086.Run(before);
    var optimizedRun = Cpu8086.Run(after);
    Assert.Multiple(() => {
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(optimizedRun.ExitCode, Is.Zero);
      Assert.That(baselineRun.Output, Does.Contain("42"));
      if (hasProcedures)
        Assert.That(baselineRun.Output, Does.StartWith("AB"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
      Assert.That(optimized.DescribeImage().Fragments.Where(fragment => fragment.Unit == "OUTPUT")
        .Select(fragment => (fragment.Function, fragment.BlockId)),
        Is.EqualTo(new[] { ("A", 0), ("A", 2), ("B", 0), ("B", 2), ("A", 1), ("B", 1) }));
    });
  }

  private static PbuFile BuildOutputUnit(bool cold) {
    var unit = new PbuFile { Name = "OUTPUT" };
    var code = new List<byte> { 0xE8, 8, 0, 0xE8, 24, 0, 0xB8, 0, 0x4C, 0xCD, 0x21 };
    foreach (var function in new[] { "A", "B" }) {
      var start = (uint)code.Count;
      // XOR AX,AX; INC AX (cold) or NOP (hot); JZ hot; each tail prints a character and returns.
      code.AddRange([0x31, 0xC0, cold ? (byte)0x40 : (byte)0x90, 0x74, 7]);
      code.AddRange([0xB2, (byte)char.ToLowerInvariant(function[0]), 0xB4, 2, 0xCD, 0x21, 0xC3]);
      code.AddRange([0xB2, (byte)function[0], 0xB4, 2, 0xCD, 0x21, 0xC3]);
      unit.Exports.Add(new(function, PbuExportKind.Sub, 0, start));
      unit.Fragments.Add(new(function, 0, start, 5, 3, PbuFragmentControlKind.Conditional, 2, 1, 4, [1, 2]));
      unit.Fragments.Add(new(function, 1, start + 5, 7, 7, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
      unit.Fragments.Add(new(function, 2, start + 12, 7, 7, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
      unit.RelativeFixups.Add(new(start + 3, 2, PbuRelativeFixupKind.Conditional, 4, start + 12));
    }
    unit.Code = code.ToArray();
    unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, 11));
    unit.RelativeFixups.Add(new(3, 3, PbuRelativeFixupKind.Call, 0, 30));
    return unit;
  }

  private static byte[] Executable(LinkedImage image) {
    var writer = new MzExeWriter(image.Code);
    writer.SetStackAfterImage(1024);
    return writer.ToArray();
  }

  [Test]
  public void Link_GivenGrowthBeyondTheSingleSegmentLimit_ThenKeepsTheSafeLayout() {
    var unit = new PbuFile { Name = "MAIN", Code = [0x90, 0xC3, 0xC3, 0xC3, 0xC3], Data = new byte[65530] };
    unit.Fragments.Add(new("A", 0, 0, 1, 1, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("A", 1, 1, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("A", 2, 2, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 0, 3, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 1, 4, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));

    var baseline = Link(unit, null);
    var optimized = Link(unit, Profile());

    Assert.That(baseline.Code.Length + baseline.Data.Length, Is.EqualTo(65536));
    Assert.That(optimized.Code, Is.EqualTo(baseline.Code));
    Assert.That(optimized.Fragments, Is.EqualTo(baseline.Fragments));
  }

  private static LinkedImage Link(PbuFile unit, PostLinkProfile? profile) {
    var linker = new Linker();
    if (profile is not null)
      linker.UsePostLinkProfile(profile);
    return linker.Link(unit);
  }

  private static PostLinkProfile Profile(ulong coldCount = 1) {
    var profile = new PostLinkProfile();
    foreach (var function in new[] { "A", "B" }) {
      profile.AddBlockCount(new(function, 0), 100);
      profile.AddBlockCount(new(function, 1), coldCount);
      profile.AddBlockCount(new(function, 2), 100);
    }
    return profile;
  }

  private static PbuFile BuildUnit(bool gap = false) {
    var unit = new PbuFile { Name = "MAIN", Data = [5, 0] };
    var b = gap ? 9u : 8u;
    unit.Code = [
      0xE8, (byte)(b - 3), 0, 0x74, 2, 0x90, 0xC3, 0xC3,
      .. (gap ? new byte[] { 0xCC } : Array.Empty<byte>()),
      0x90, 0x74, 2, 0x90, 0xC3, 0xC3,
    ];
    unit.Exports.Add(new("A", PbuExportKind.Sub, 0, 0));
    unit.Exports.Add(new("B", PbuExportKind.Sub, 0, b));
    unit.Exports.Add(new("ColdA", PbuExportKind.Sub, 0, 5));
    unit.Fixups.Add(new(0, PbuFixupKind.NearCode, 0, InData: true));
    unit.Fragments.Add(new("A", 0, 0, 5, 3, PbuFragmentControlKind.Conditional, 2, 1, 4, [1, 2]));
    unit.Fragments.Add(new("A", 1, 5, 2, 2, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("A", 2, 7, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 0, b, 3, 1, PbuFragmentControlKind.Conditional, 2, 1, 4, [1, 2]));
    unit.Fragments.Add(new("B", 1, b + 3, 2, 2, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("B", 2, b + 5, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, b));
    unit.RelativeFixups.Add(new(3, 2, PbuRelativeFixupKind.Conditional, 4, 7));
    unit.RelativeFixups.Add(new(b + 1, 2, PbuRelativeFixupKind.Conditional, 4, b + 5));
    return unit;
  }
}
