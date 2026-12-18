using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class ProfileWeightedTailMergingTests {

  [Test]
  public void Link_GivenCongruentColdTails_WhenProfiled_ThenLaterTailForwardsToEarlier() {
    var unit = ReturnTails();
    var profile = Profile(1, 0);
    var baseline = new Linker().Link(unit);
    var linked = Link(unit, profile);
    var repeated = Link(unit, profile);
    Assert.Multiple(() => {
      Assert.That(linked.Code, Is.EqualTo(new byte[] {
        0x74, 0x06, 0xB8, 7, 0, 0x90, 0x90, 0xC3, 0xEB, 0xF8,
      }));
      Assert.That(linked.Code.Length, Is.LessThan(baseline.Code.Length));
      Assert.That(linked.Fragments.Single(f => f.BlockId == 2).Successors, Is.EqualTo(new[] { 1 }));
      Assert.That(repeated.Code, Is.EqualTo(linked.Code));
      Assert.That(unit.Code.Length, Is.EqualTo(14));
      Assert.That(unit.Fragments.Single(f => f.BlockId == 2).Successors, Is.Empty);
    });
  }

  [TestCase(2, 1)]
  [TestCase(1, 2)]
  [TestCase(100, 100)]
  [TestCase(null, 0)]
  [TestCase(0, null)]
  public void Link_GivenHotOrUnknownTail_WhenProfiled_ThenCopiesStaySeparate(int? left, int? right) {
    var unit = ReturnTails();
    AssertCopiesSeparate(Link(unit, Profile(left, right)), unit);
  }

  [Test]
  public void Link_GivenAllZeroProfile_WhenLinked_ThenCopiesStaySeparate() {
    var unit = ReturnTails();
    var profile = new PostLinkProfile();
    for (var id = 0; id < 3; ++id)
      profile.AddBlockCount(new("Work", id), 0);
    Assert.That(Link(unit, profile).Code, Is.EqualTo(new Linker().Link(unit).Code));
  }

  [Test]
  public void Link_GivenDifferentRelocations_WhenProfiled_ThenCopiesStaySeparate() {
    var unit = ReturnTails();
    unit.Fixups.Add(new(3, PbuFixupKind.DataOffset, 0));
    Assert.That(Link(unit, Profile(1, 1)).Code, Is.EqualTo(new Linker().Link(unit).Code));
  }

  [Test]
  public void Link_GivenExportIntoDuplicateInterior_WhenProfiled_ThenCopiesStaySeparate() {
    var unit = ReturnTails();
    unit.Exports.Add(new("Interior", PbuExportKind.Sub, 0, 11));
    Assert.That(Link(unit, Profile(1, 1)).Code, Is.EqualTo(new Linker().Link(unit).Code));
  }

  [Test]
  public void Link_GivenCongruentRelativeCalls_WhenProfiled_ThenCallsShareOneTail() {
    var unit = ReturnTails();
    unit.Code = [0x74, 0x06, 0xE8, 9, 0, 0x90, 0x90, 0xC3,
      0xE8, 3, 0, 0x90, 0x90, 0xC3, 0xC3];
    unit.RelativeFixups.Add(new(2, 3, PbuRelativeFixupKind.Call, 0, 14));
    unit.RelativeFixups.Add(new(8, 3, PbuRelativeFixupKind.Call, 0, 14));

    var linked = Link(unit, Profile(1, 1));
    Assert.That(linked.Code, Is.EqualTo(new byte[] {
      0x74, 0x06, 0xE8, 5, 0, 0x90, 0x90, 0xC3, 0xEB, 0xF8, 0xC3, 0,
    }));
  }

  [Test]
  public void Link_GivenSampledMergedImage_WhenRecompiled_ThenSyntheticEdgesAreNotProfiled() {
    var unit = ReturnTails();
    var linked = Link(unit, Profile(1, 1));
    var fragments = linked.Fragments.ToDictionary(fragment => fragment.BlockId);
    var sampled = PostLinkSampleAttribution.Attribute(linked, [
      new(fragments[0].Offset, 100),
      new(fragments[1].Offset, 1),
      new(fragments[2].Offset, 1),
    ]);
    Assert.Multiple(() => {
      Assert.That(sampled.EdgeCounts.ContainsKey(new(new("Work", 2), new("Work", 1))), Is.False);
      Assert.DoesNotThrow(() => Link(unit, sampled));
    });
  }

  [Test]
  public void Link_GivenUnconditionalTailsToSameSuccessor_WhenCold_ThenLaterTailForwards() {
    var unit = ReturnTails();
    unit.Code = [0x74, 0x07, 0xB8, 7, 0, 0x90, 0x90, 0xEB, 5,
      0xB8, 7, 0, 0x90, 0x90, 0xC3];
    unit.Fragments[1] = new("Work", 1, 2, 7, 5, PbuFragmentControlKind.Unconditional, 3, -1, 0, [3]);
    unit.Fragments[2] = new("Work", 2, 9, 5, 5, PbuFragmentControlKind.Unconditional, 3, -1, 0, [3]);
    unit.Fragments.Add(new("Work", 3, 14, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups[0] = new(0, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 9);
    unit.RelativeFixups.Add(new(7, 2, PbuRelativeFixupKind.Jump, 0, 14));

    // Block 3 is equally cold, so O0366 keeps the tails in their original relative order.
    var profile = Profile(1, 1);
    profile.AddBlockCount(new("Work", 3), 1);
    var linked = Link(unit, profile);
    Assert.Multiple(() => {
      Assert.That(linked.Code, Is.EqualTo(new byte[] {
        0x74, 0x07, 0xB8, 7, 0, 0x90, 0x90, 0xEB, 2, 0xEB, 0xF7, 0xC3,
      }));
      Assert.That(linked.Fragments.Single(fragment => fragment.BlockId == 2).Successors, Is.EqualTo(new[] { 1 }));
    });
  }

  [TestCase(0)]
  [TestCase(1)]
  public void Execute_GivenEitherColdArm_WhenMerged_ThenOutputMatchesUnmergedImage(int selector) {
    var main = new PbuFile {
      Name = "CALLER",
      Code = [0xB8, (byte)selector, 0, 0x09, 0xC0, 0xE8, 0, 0,
        0x88, 0xC2, 0x80, 0xC2, 0x30, 0xB4, 2, 0xCD, 0x21, 0xB8, 0, 0x4C, 0xCD, 0x21],
    };
    main.Imports.Add(new("Work", 0));
    main.Fixups.Add(new(6, PbuFixupKind.ImportCall, 0));
    var unit = ReturnTails();
    var baselineLinker = new Linker();
    baselineLinker.AddUnit(unit);
    var optimizedLinker = new Linker();
    optimizedLinker.AddUnit(unit);
    optimizedLinker.UsePostLinkProfile(Profile(1, 1));
    var baseline = baselineLinker.Link(main);
    var optimized = optimizedLinker.Link(main);
    var baselineRun = Run(baseline);
    var optimizedRun = Run(optimized);

    Assert.Multiple(() => {
      Assert.That(optimized.Code.Length, Is.LessThan(baseline.Code.Length));
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(optimizedRun.ExitCode, Is.Zero);
      Assert.That(baselineRun.Output, Is.EqualTo("7"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });

    static Cpu8086 Run(LinkedImage image) {
      var writer = new MzExeWriter(image.Code);
      writer.SetStackAfterImage(256);
      return Cpu8086.Run(writer.ToArray());
    }
  }

  [Test]
  public void Link_GivenDistinctPrefixesAndCongruentCallSuffixes_WhenCold_ThenOnlySuffixIsShared() {
    var unit = ReturnTails();
    unit.Code = [0x74, 9, 0xBB, 1, 0, 0xE8, 12, 0, 0x90, 0x90, 0xC3,
      0xBB, 2, 0, 0xE8, 3, 0, 0x90, 0x90, 0xC3, 0xC3];
    unit.Fragments[1] = new("Work", 1, 2, 9, 9, PbuFragmentControlKind.Preserve, -1, -1, 0, []);
    unit.Fragments[2] = new("Work", 2, 11, 9, 9, PbuFragmentControlKind.Preserve, -1, -1, 0, []);
    unit.RelativeFixups[0] = new(0, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 11);
    unit.RelativeFixups.Add(new(5, 3, PbuRelativeFixupKind.Call, 0, 20));
    unit.RelativeFixups.Add(new(14, 3, PbuRelativeFixupKind.Call, 0, 20));

    var linked = Link(unit, Profile(1, 1));
    Assert.Multiple(() => {
      Assert.That(linked.Code, Is.EqualTo(new byte[] {
        0x74, 9, 0xBB, 1, 0, 0xE8, 8, 0, 0x90, 0x90, 0xC3,
        0xBB, 2, 0, 0xEB, 0xF5, 0xC3, 0,
      }));
      AssertCopiesSeparate(Link(unit, Profile(1, 2)), unit);
      unit.Exports.Add(new("Interior", PbuExportKind.Sub, 0, 14));
      AssertCopiesSeparate(Link(unit, Profile(1, 1)), unit);
    });
  }

  private static IEnumerable<TestCaseData> DialectModes()
    => Enum.GetValues<Dialect>().SelectMany(dialect => new[] { false, true }
      .Select(optimize => new TestCaseData(dialect, optimize)));

  [TestCaseSource(nameof(DialectModes))]
  [Category("Slow")]
  public void Compile_GivenEachDialectAndOptimizerMode_WhenLinkedWithColdTails_ThenOutputMatches(Dialect dialect, bool optimize) {
    const string source = """
      10 A% = 0
      20 FOR I% = 1 TO 6
      30 A% = A% + I%
      40 NEXT I%
      50 A% = A% * 2
      60 PRINT A%
      70 END
      """;
    var baseline = Compile(null);
    var profiled = Compile(Profile(1, 1));
    var baselineRun = Cpu8086.Run(baseline);
    var profiledRun = Cpu8086.Run(profiled);
    Assert.Multiple(() => {
      Assert.That(profiled.Length, Is.LessThan(baseline.Length), "the linked unit must actually shrink");
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(profiledRun.ExitCode, Is.Zero);
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("42"));
      Assert.That(profiledRun.Output, Is.EqualTo(baselineRun.Output));
    });

    byte[] Compile(PostLinkProfile? profile) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, PostLinkProfile = profile };
      var image = generator.EmitExecutable([ReturnTails()], []);
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      return image;
    }
  }

  // Profiled O0366/O0363 placement may still reorder the blocks; separation means no block
  // gained a synthetic forward edge into another copy.
  private static void AssertCopiesSeparate(LinkedImage linked, PbuFile unit) {
    var original = unit.Fragments.ToDictionary(fragment => fragment.BlockId);
    foreach (var fragment in linked.Fragments) {
      Assert.That(fragment.ProfileSuccessors, Is.Null);
      Assert.That(fragment.Successors, Is.EqualTo(original[fragment.BlockId].Successors));
    }
  }

  private static LinkedImage Link(PbuFile unit, PostLinkProfile profile) {
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);
    return linker.Link(unit);
  }

  private static PostLinkProfile Profile(int? left, int? right) {
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), 100);
    if (left is { } first)
      profile.AddBlockCount(new("Work", 1), (ulong)first);
    if (right is { } second)
      profile.AddBlockCount(new("Work", 2), (ulong)second);
    return profile;
  }

  private static PbuFile ReturnTails() {
    var unit = new PbuFile {
      Name = "TAILS",
      Code = [0x74, 0x06, 0xB8, 7, 0, 0x90, 0x90, 0xC3,
        0xB8, 7, 0, 0x90, 0x90, 0xC3],
    };
    unit.Exports.Add(new("Work", PbuExportKind.Sub, 0, 0));
    unit.Fragments.Add(new("Work", 0, 0, 2, 0, PbuFragmentControlKind.Conditional,
      2, 1, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 2, 6, 6, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 2, 8, 6, 6, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(0, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 8));
    return unit;
  }
}
