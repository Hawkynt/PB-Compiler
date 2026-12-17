using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class PostLinkLayoutTests {

  [Test]
  public void Rewrite_GivenHotDiamondOrder_ThenControlIsRebuiltForNewFallthroughs() {
    var unit = DiamondUnit();
    var layouts = new Dictionary<string, IReadOnlyList<int>> { ["Work"] = [0, 2, 1, 3] };

    var rewritten = PostLinkLayoutRewriter.Rewrite(unit, layouts);

    Assert.Multiple(() => {
      Assert.That(rewritten.Code, Is.EqualTo(new byte[] { 0x90, 0x75, 0x03, 0x92, 0xEB, 0x01, 0x91, 0xC3 }));
      Assert.That(rewritten.Fragments.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId),
        Is.EqualTo(new[] { 0, 2, 1, 3 }));
      Assert.That(rewritten.RelativeFixups.OrderBy(fixup => fixup.InstructionOffset), Is.EqualTo(new[] {
        new PbuRelativeFixup(1, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.NotEqual, 6),
        new PbuRelativeFixup(4, 2, PbuRelativeFixupKind.Jump, 0, 7),
      }));
    });
  }

  [Test]
  public void Rewrite_GivenMovedAbsoluteCodeTarget_ThenExportAndNearCodeFixupAreRemapped() {
    var unit = new PbuFile { Name = "ABS" };
    unit.Code = [0xB8, 0x04, 0x00, 0x91, 0xC3];
    unit.Exports.Add(new("Entry", PbuExportKind.Sub, 0, 0));
    unit.Exports.Add(new("Target", PbuExportKind.Sub, 0, 4));
    unit.Fixups.Add(new(1, PbuFixupKind.NearCode, 0));
    unit.Fragments.Add(new("Entry", 0, 0, 3, 3, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("Entry", 1, 3, 1, 1, PbuFragmentControlKind.Unconditional, 2, -1, 0, [2]));
    unit.Fragments.Add(new("Entry", 2, 4, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));

    var rewritten = PostLinkLayoutRewriter.Rewrite(unit,
      new Dictionary<string, IReadOnlyList<int>> { ["Entry"] = [0, 2, 1] });

    Assert.Multiple(() => {
      Assert.That(rewritten.Exports.Single(export => export.Name == "Target").CodeOffset, Is.EqualTo(5));
      Assert.That(rewritten.Code[1] | rewritten.Code[2] << 8, Is.EqualTo(5));
      Assert.That(rewritten.Fixups.Single().Offset, Is.EqualTo(1));
      Assert.That(rewritten.Fragments.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId),
        Is.EqualTo(new[] { 0, 2, 1 }));
    });
  }

  [Test]
  public void Rewrite_GivenFarConditionalOn8086_ThenLongPairIsMaterialized() {
    var unit = FarConditionalUnit(needs386: false);

    var rewritten = PostLinkLayoutRewriter.Rewrite(unit,
      new Dictionary<string, IReadOnlyList<int>> { ["Far"] = [0, 2, 3, 1] });

    Assert.Multiple(() => {
      Assert.That(rewritten.Code[..6], Is.EqualTo(new byte[] { 0x90, 0x75, 0x03, 0xE9, 0xC9, 0x00 }));
      Assert.That(rewritten.Fragments.Single(fragment => fragment.BlockId == 0).Length, Is.EqualTo(6));
      Assert.That(rewritten.RelativeFixups.Single(),
        Is.EqualTo(new PbuRelativeFixup(1, 5, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 207)));
    });
  }

  [Test]
  public void Rewrite_GivenFarConditionalOn386_ThenNearJccIsMaterialized() {
    var unit = FarConditionalUnit(needs386: true);

    var rewritten = PostLinkLayoutRewriter.Rewrite(unit,
      new Dictionary<string, IReadOnlyList<int>> { ["Far"] = [0, 2, 3, 1] });

    Assert.Multiple(() => {
      Assert.That(rewritten.Code[..5], Is.EqualTo(new byte[] { 0x90, 0x0F, 0x84, 0xC9, 0x00 }));
      Assert.That(rewritten.Fragments.Single(fragment => fragment.BlockId == 0).Length, Is.EqualTo(5));
      Assert.That(rewritten.RelativeFixups.Single(),
        Is.EqualTo(new PbuRelativeFixup(1, 4, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 206)));
    });
  }

  [Test]
  public void Link_GivenSampledBaselineProfile_ThenFinalExecutableUsesHotBlockOrder() {
    var baselineLinker = new Linker();
    baselineLinker.AddUnit(DiamondUnit());
    var baseline = baselineLinker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });
    var baselineFragments = baseline.Fragments.Where(fragment => fragment.Function == "Work")
      .ToDictionary(fragment => fragment.BlockId);
    var profile = PostLinkSampleAttribution.Attribute(baseline, [
      new(baselineFragments[0].Offset, 101),
      new(baselineFragments[1].Offset, 1),
      new(baselineFragments[2].Offset, 100),
      new(baselineFragments[3].Offset, 101),
    ]);

    var optimizedLinker = new Linker();
    optimizedLinker.AddUnit(DiamondUnit());
    optimizedLinker.UsePostLinkProfile(profile);
    var optimized = optimizedLinker.Link(new PbuFile { Name = "MAIN", Code = [0x90, 0x90, 0xC3] });

    Assert.Multiple(() => {
      Assert.That(profile.BlockCounts[new("Work", 2)], Is.EqualTo(100));
      Assert.That(profile.EdgeCounts[new(new("Work", 0), new("Work", 2))], Is.EqualTo(100));
      Assert.That(optimized.Fragments.Where(fragment => fragment.Function == "Work")
          .OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId),
        Is.EqualTo(new[] { 0, 2, 3, 1 }));
      Assert.That(optimized.ResolvedExports["Work"], Is.EqualTo(4));
      Assert.That(optimized.WeightedFallThrough.Single().SelectedWeight, Is.EqualTo((UInt128)200));
      Assert.That(optimized.WeightedFallThrough.Single().TotalWeight, Is.EqualTo((UInt128)202));
      Assert.That(optimizedLinker.ProfileMatchReport!.MatchedBlocks, Is.EqualTo(4));
      Assert.That(optimizedLinker.ProfileMatchReport!.DiscardedEdges, Is.Zero);
    });
  }

  [Test]
  public void Link_GivenSampledProfileFromChangedProcedure_ThenStaleEdgesAreDiscarded() {
    var baseline = new Linker().Link(DiamondUnit());
    var profile = PostLinkSampleAttribution.Attribute(baseline, [
      new(baseline.Fragments.Single(fragment => fragment.BlockId == 0).Offset, 100),
      new(baseline.Fragments.Single(fragment => fragment.BlockId == 2).Offset, 100),
    ]);
    var changed = new PbuFile { Name = "DIAMOND", Code = [0x90, 0xC3] };
    changed.Fragments.Add(new("Work", 0, 0, 1, 1, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    changed.Fragments.Add(new("Work", 1, 1, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);

    var linked = linker.Link(changed);

    Assert.Multiple(() => {
      Assert.That(linked.Code, Is.EqualTo(changed.Code));
      Assert.That(linker.ProfileMatchReport!.DiscardedBlocks, Is.EqualTo(profile.BlockCounts.Count));
      Assert.That(linker.ProfileMatchReport!.DiscardedEdges, Is.EqualTo(profile.EdgeCounts.Count));
      Assert.That(linker.ProfileMatchReport!.UnprofiledBlocks, Is.EqualTo(2));
    });
  }

  [Test]
  public void Link_GivenSameCfgButChangedBody_ThenOldHeatIsNotReused() {
    var baseline = new Linker().Link(DiamondUnit());
    var profile = PostLinkSampleAttribution.Attribute(baseline, [
      new(baseline.Fragments.Single(fragment => fragment.BlockId == 0).Offset, 100),
      new(baseline.Fragments.Single(fragment => fragment.BlockId == 2).Offset, 100),
    ]);
    var changed = DiamondUnit();
    changed.Code[6] = 0x93;
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);

    var linked = linker.Link(changed);

    Assert.Multiple(() => {
      Assert.That(linked.Code, Is.EqualTo(changed.Code));
      Assert.That(linker.ProfileMatchReport!.MatchedBlocks, Is.Zero);
      Assert.That(linker.ProfileMatchReport!.DiscardedBlocks, Is.EqualTo(2));
    });
  }

  [Test]
  public void Link_GivenStaleSampledEdge_ThenFailsClosed() {
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 99), 10);
    var linker = new Linker();
    linker.AddUnit(DiamondUnit());
    linker.UsePostLinkProfile(profile);

    var error = Assert.Throws<LinkException>(() => linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] }));

    Assert.That(error!.Message, Does.Contain("stale post-link profile edge"));
  }

  [Test]
  public void Attribute_GivenSampleOutsideCode_ThenRejectsMalformedProfileInput() {
    var image = new Linker().Link(new PbuFile { Name = "MAIN", Code = [0xC3] });

    Assert.Throws<ArgumentOutOfRangeException>(() =>
      PostLinkSampleAttribution.Attribute(image, [new((uint)image.Code.Length, 1)]));
  }

  [Test]
  public void Capture_GivenDosSegmentSamples_ThenOnlyProgramObservationsDriveRelinking() {
    var baseline = new Linker().Link(DiamondUnit());
    var fingerprint = DosSampleCapture.Fingerprint(baseline);
    var records = string.Join("\n", Enumerable.Repeat("1234 0006", 100));
    var capture = DosSampleCapture.Read(new StringReader(
      $"PBCSAMPLE1 {fingerprint}\nBASE 1234\n1234 0000\n1234 0003\n{records}\n4321 0003\n1234 FFFF\n"));

    var profile = capture.Attribute(baseline);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);
    var optimized = linker.Link(DiamondUnit());

    Assert.Multiple(() => {
      Assert.That(profile.BlockCounts[new("Work", 2)], Is.EqualTo(100));
      Assert.That(profile.BlockCounts[new("Work", 1)], Is.EqualTo(1));
      Assert.That(optimized.Fragments.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId),
        Is.EqualTo(new[] { 0, 2, 1, 3 }).Or.EqualTo(new[] { 0, 2, 3, 1 }));
    });
  }

  [Test]
  public void Capture_GivenDifferentBaseline_ThenRejectsBeforeAttribution() {
    var baseline = new Linker().Link(DiamondUnit());
    var capture = DosSampleCapture.Read(new StringReader(
      $"PBCSAMPLE1 {DosSampleCapture.Fingerprint(baseline)}\nBASE 1234\n1234 0000\n"));
    var different = new Linker().Link(new PbuFile { Name = "MAIN", Code = [0xC3] });

    Assert.Throws<InvalidDataException>(() => capture.Attribute(different));
  }

  [TestCase("BASE 1234\n1234 10000")]
  [TestCase("BASE 1234\n1234")]
  [TestCase("BASE ZZZZ")]
  [TestCase("")]
  public void Capture_GivenMalformedRecords_ThenRejects(string records) {
    var header = $"PBCSAMPLE1 {new string('0', 64)}\n";
    Assert.Throws<InvalidDataException>(() => DosSampleCapture.Read(new StringReader(header + records)));
  }

  [Test]
  public void Capture_GivenEmptySamples_ThenRetainsOriginalLayout() {
    var baseline = new Linker().Link(DiamondUnit());
    var capture = DosSampleCapture.Read(new StringReader(
      $"PBCSAMPLE1 {DosSampleCapture.Fingerprint(baseline)}\nBASE 1234\n"));
    var linker = new Linker();
    linker.UsePostLinkProfile(capture.Attribute(baseline));
    Assert.That(linker.Link(DiamondUnit()).Code, Is.EqualTo(baseline.Code));
  }

  [Test]
  public void Capture_GivenNativeBinarySamples_ThenAttributesLittleEndianInstructionPointers() {
    var baseline = new Linker().Link(DiamondUnit());
    var capture = BinaryCapture(baseline, 4, [6, 0, 6, 0]);
    var profile = DosSampleCapture.Read(capture).Attribute(baseline);
    Assert.That(profile.BlockCounts[new("Work", 2)], Is.EqualTo(2));
  }

  [TestCase(3, 3)]
  [TestCase(8194, 0)]
  [TestCase(4, 2)]
  [TestCase(2, 4)]
  public void Capture_GivenInvalidNativeLength_ThenRejects(int declared, int actual) {
    var baseline = new Linker().Link(DiamondUnit());
    using var capture = BinaryCapture(baseline, (ushort)declared, new byte[actual]);
    Assert.Throws<InvalidDataException>(() => DosSampleCapture.Read(capture));
  }

  private static MemoryStream BinaryCapture(LinkedImage baseline, ushort byteCount, byte[] payload) {
    var stream = new MemoryStream();
    using (var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true)) {
      writer.Write("PBCSMP2\0"u8);
      writer.Write(Convert.FromHexString(DosSampleCapture.Fingerprint(baseline)));
      writer.Write((ushort)0x1234);
      writer.Write(byteCount);
      writer.Write(payload);
    }
    stream.Position = 0;
    return stream;
  }

  [Test]
  public void Plan_GivenCompetingChains_ThenMaximumWeightBeatsGreedy() {
    var unit = new PbuFile { Name = "CHAINS", Code = new byte[4] };
    unit.Fragments.Add(new("Work", 0, 0, 1, 1, PbuFragmentControlKind.Conditional, 1, 2, 4, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 1, 1, 1, PbuFragmentControlKind.Conditional, 2, 3, 4, [2, 3]));
    unit.Fragments.Add(new("Work", 2, 2, 1, 1, PbuFragmentControlKind.Conditional, 1, 3, 4, [1, 3]));
    unit.Fragments.Add(new("Work", 3, 3, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), 1);
    profile.AddEdgeCount(new("Work", 0), new("Work", 2), 9);
    profile.AddEdgeCount(new("Work", 1), new("Work", 2), 10);
    profile.AddEdgeCount(new("Work", 1), new("Work", 3), 9);
    profile.AddEdgeCount(new("Work", 2), new("Work", 1), 2);
    profile.AddEdgeCount(new("Work", 2), new("Work", 3), 1);

    var order = PostLinkLayoutPlanner.Plan(unit, profile, out var statistics);
    var score = statistics.Single();

    Assert.Multiple(() => {
      Assert.That(order["Work"], Is.EqualTo(new[] { 0, 2, 1, 3 }));
      Assert.That(score.OriginalWeight, Is.EqualTo((UInt128)12));
      Assert.That(score.SelectedWeight, Is.EqualTo((UInt128)20));
      Assert.That(score.TotalWeight, Is.EqualTo((UInt128)32));
      Assert.That(score.SelectedRatio, Is.EqualTo(20d / 32));
      Assert.That(score.OriginalRatio, Is.EqualTo(12d / 32));
    });
  }

  [Test]
  public void Plan_GivenCountsBeyondUInt64Sum_ThenStrictImprovementIsNotLost() {
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), 1);
    profile.AddEdgeCount(new("Work", 0), new("Work", 2), ulong.MaxValue);
    profile.AddEdgeCount(new("Work", 2), new("Work", 3), ulong.MaxValue);

    var order = PostLinkLayoutPlanner.Plan(DiamondUnit(), profile, out var statistics);
    var score = statistics.Single();

    Assert.Multiple(() => {
      Assert.That(order["Work"], Is.EqualTo(new[] { 0, 2, 3, 1 }));
      Assert.That(score.OriginalWeight, Is.EqualTo((UInt128)ulong.MaxValue + 1));
      Assert.That(score.SelectedWeight, Is.EqualTo((UInt128)ulong.MaxValue * 2));
      Assert.That(score.TotalWeight, Is.EqualTo((UInt128)ulong.MaxValue * 2 + 1));
    });
  }

  [TestCase(0UL)]
  [TestCase(10UL)]
  public void Plan_GivenNoImprovement_ThenPreservesLayoutAndReportsScore(ulong count) {
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), count);
    profile.AddEdgeCount(new("Work", 0), new("Work", 2), count);

    var order = PostLinkLayoutPlanner.Plan(DiamondUnit(), profile, out var statistics);

    Assert.Multiple(() => {
      // Fall-through cannot improve; O0381 may still swap the arms to shorten the taken branch.
      if (count == 0)
        Assert.That(order, Is.Empty);
      else
        Assert.That(order["Work"], Is.EqualTo(new[] { 0, 2, 1, 3 }));
      Assert.That(statistics.Single().SelectedWeight, Is.EqualTo((UInt128)count));
      Assert.That(statistics.Single().SelectedRatio, Is.EqualTo(count == 0 ? 0d : 0.5d));
    });
  }

  [TestCase(12)]
  [TestCase(13)]
  public void Plan_GivenReverseChain_ThenEntryStaysFirstAndAllEdgesBecomeAdjacent(int count) {
    var unit = new PbuFile { Name = "CHAIN", Code = new byte[count] };
    var profile = new PostLinkProfile();
    for (var block = 0; block < count; ++block) {
      var next = block == 0 ? count - 1 : block - 1;
      unit.Fragments.Add(block == 1
        ? new("Work", block, (uint)block, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, [])
        : new("Work", block, (uint)block, 1, 1, PbuFragmentControlKind.Unconditional, next, -1, 0, [next]));
      if (block != 1)
        profile.AddEdgeCount(new("Work", block), new("Work", next), 1);
    }

    var order = PostLinkLayoutPlanner.Plan(unit, profile, out var statistics);

    Assert.Multiple(() => {
      Assert.That(order["Work"], Is.EqualTo(new[] { 0 }.Concat(Enumerable.Range(1, count - 1).Reverse())));
      Assert.That(statistics.Single().SelectedRatio, Is.EqualTo(1d));
    });
  }

  [Test]
  public void Plan_GivenPreservedDispatch_ThenItsEdgesCannotEarnFallThroughWeight() {
    var unit = new PbuFile { Name = "SWITCH", Code = new byte[4] };
    unit.Fragments.Add(new("Work", 0, 0, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, [1, 2, 3]));
    unit.Fragments.Add(new("Work", 1, 1, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 2, 2, 1, 1, PbuFragmentControlKind.Unconditional, 3, -1, 0, [3]));
    unit.Fragments.Add(new("Work", 3, 3, 1, 1, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    var profile = new PostLinkProfile();
    profile.AddEdgeCount(new("Work", 0), new("Work", 2), 100);
    profile.AddEdgeCount(new("Work", 2), new("Work", 3), 10);

    var order = PostLinkLayoutPlanner.Plan(unit, profile, out var statistics);
    var score = statistics.Single();

    Assert.Multiple(() => {
      Assert.That(order, Is.Empty);
      Assert.That(score.TotalWeight, Is.EqualTo((UInt128)110));
      Assert.That(score.OriginalWeight, Is.EqualTo((UInt128)10));
      Assert.That(score.SelectedWeight, Is.EqualTo((UInt128)10));
      Assert.That(score.SelectedRatio, Is.EqualTo(10d / 110));
    });
  }

  [Test]
  public void Link_GivenInterleavedStartupAndSteadyState_ThenStartupBlocksAreAdjacentToEntry() {
    var profile = new PostLinkProfile();
    profile.AddPhaseBlockCount(new("Work", 0), PostLinkPhase.Startup, 1);
    profile.AddPhaseBlockCount(new("Work", 2), PostLinkPhase.Startup, 1);
    profile.AddPhaseBlockCount(new("Work", 1), PostLinkPhase.SteadyState, 100);
    profile.AddPhaseBlockCount(new("Work", 3), PostLinkPhase.SteadyState, 100);

    var linker = new Linker();
    linker.AddUnit(DiamondUnit());
    linker.UsePostLinkProfile(profile);
    var linked = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });

    Assert.Multiple(() => {
      Assert.That(linked.Fragments.Where(fragment => fragment.Function == "Work")
          .OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId),
        Is.EqualTo(new[] { 0, 2, 1, 3 }));
      Assert.That(linked.ResolvedExports["Work"], Is.EqualTo(2));
      Assert.That(linked.Code[2..10],
        Is.EqualTo(new byte[] { 0x90, 0x75, 0x03, 0x92, 0xEB, 0x01, 0x91, 0xC3 }));
    });
  }

  [TestCase(0UL, 0UL)]
  [TestCase(1UL, 1UL)]
  public void Plan_GivenNoPhaseDistinction_ThenOriginalLayoutRemains(ulong steady, ulong shared) {
    var profile = new PostLinkProfile();
    profile.AddPhaseBlockCount(new("Work", 2), PostLinkPhase.Startup, 1);
    profile.AddPhaseBlockCount(new("Work", 1), PostLinkPhase.SteadyState, steady);
    profile.AddPhaseBlockCount(new("Work", 2), PostLinkPhase.SteadyState, shared);

    Assert.That(PostLinkLayoutPlanner.Plan(DiamondUnit(), profile), Is.Empty);
  }

  [Test]
  public void Plan_GivenUnknownBlocksAndSharedEntry_ThenOnlyObservedStartupBlocksMove() {
    var profile = new PostLinkProfile();
    profile.AddPhaseBlockCount(new("Work", 0), PostLinkPhase.Startup, 1);
    profile.AddPhaseBlockCount(new("Work", 0), PostLinkPhase.SteadyState, 10);
    profile.AddPhaseBlockCount(new("Work", 2), PostLinkPhase.Startup, 1);
    profile.AddPhaseBlockCount(new("Work", 3), PostLinkPhase.Startup, 0);

    Assert.That(PostLinkLayoutPlanner.Plan(DiamondUnit(), profile)["Work"],
      Is.EqualTo(new[] { 0, 2, 1, 3 }));
  }

  [Test]
  public void Attribute_GivenPhaseSeparatedSamples_ThenPhaseAndAggregateCountsAreRetained() {
    var linker = new Linker();
    linker.AddUnit(DiamondUnit());
    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });
    var blocks = image.Fragments.ToDictionary(fragment => fragment.BlockId);
    var profile = PostLinkSampleAttribution.AttributePhases(image,
      [new(blocks[0].Offset, 1), new(blocks[2].Offset, 1)],
      [new(blocks[0].Offset, 100), new(blocks[1].Offset, 100), new(blocks[3].Offset, 100)]);

    Assert.Multiple(() => {
      Assert.That(profile.StartupBlockCounts[new("Work", 2)], Is.EqualTo(1));
      Assert.That(profile.SteadyStateBlockCounts[new("Work", 1)], Is.EqualTo(100));
      Assert.That(profile.BlockCounts[new("Work", 0)], Is.EqualTo(101));
      Assert.That(profile.EdgeCounts[new(new("Work", 0), new("Work", 2))], Is.EqualTo(1));
      Assert.That(PostLinkLayoutPlanner.Plan(DiamondUnit(), profile)["Work"].Take(2),
        Is.EqualTo(new[] { 0, 2 }));
      Assert.Throws<ArgumentOutOfRangeException>(() => PostLinkSampleAttribution.AttributePhases(
        image, [], [new((uint)image.Code.Length)]));
    });
  }

  [Test]
  public void Plan_GivenStalePhaseBlock_ThenRejectsTheProfile() {
    var profile = new PostLinkProfile();
    profile.AddPhaseBlockCount(new("Work", 99), PostLinkPhase.Startup, 1);
    Assert.That(() => PostLinkLayoutPlanner.Plan(DiamondUnit(), profile),
      Throws.TypeOf<LinkException>().With.Message.Contains("stale post-link phase block"));
  }

  [TestCase(0, "A")]
  [TestCase(1, "B")]
  public void Run_GivenReorderedStartupDiamond_ThenBothPathsPrintTheSameBytes(int input, string expected) {
    // AL selects either arm. Each arm writes a different character through the shared DOS exit tail.
    var unit = new PbuFile {
      Name = "MAIN",
      Code = [0xB0, (byte)input, 0x3C, 0x00, 0x74, 0x04, 0xB2, 0x42, 0xEB, 0x02,
        0xB2, 0x41, 0xB4, 0x02, 0xCD, 0x21, 0xB8, 0x00, 0x4C, 0xCD, 0x21],
    };
    unit.Fragments.Add(new("main", 0, 0, 6, 4, PbuFragmentControlKind.Conditional,
      2, 1, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("main", 1, 6, 4, 2, PbuFragmentControlKind.Unconditional, 3, -1, 0, [3]));
    unit.Fragments.Add(new("main", 2, 10, 2, 2, PbuFragmentControlKind.Unconditional, 3, -1, 0, [3]));
    unit.Fragments.Add(new("main", 3, 12, 9, 9, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(4, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 10));
    unit.RelativeFixups.Add(new(8, 2, PbuRelativeFixupKind.Jump, 0, 12));

    var profile = new PostLinkProfile();
    profile.AddPhaseBlockCount(new("main", 0), PostLinkPhase.Startup, 1);
    profile.AddPhaseBlockCount(new("main", 2), PostLinkPhase.Startup, 1);
    profile.AddPhaseBlockCount(new("main", 1), PostLinkPhase.SteadyState, 100);
    profile.AddPhaseBlockCount(new("main", 3), PostLinkPhase.SteadyState, 100);

    var baseline = new Linker().Link(unit);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);
    var clustered = linker.Link(unit);

    var referenceRun = Cpu8086.Run(ToExecutable(baseline));
    var clusteredRun = Cpu8086.Run(ToExecutable(clustered));
    Assert.Multiple(() => {
      Assert.That(clustered.Fragments.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId),
        Is.EqualTo(new[] { 0, 2, 1, 3 }));
      Assert.That(referenceRun.ExitCode, Is.Zero);
      Assert.That(clusteredRun.ExitCode, Is.Zero);
      Assert.That(referenceRun.Output, Is.EqualTo(expected));
      Assert.That(clusteredRun.Output, Is.EqualTo(referenceRun.Output));
    });
  }

  [Test]
  public void Link_GivenAdjacentReturningStartupFunctions_ThenTheirCallsAndExportsMoveTogether() {
    var unit = PhaseFunctions();
    var baseline = new Linker().Link(unit);
    var linker = new Linker();
    linker.UsePostLinkProfile(FunctionPhaseProfile());
    var clustered = linker.Link(unit);

    var baselineRun = Cpu8086.Run(ToExecutable(baseline));
    var clusteredRun = Cpu8086.Run(ToExecutable(clustered));
    Assert.Multiple(() => {
      Assert.That(clustered.Fragments.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.Function),
        Is.EqualTo(new[] { "First", "Last", "Hot" }));
      Assert.That(clustered.ResolvedExports["First"], Is.EqualTo(14));
      Assert.That(clustered.ResolvedExports["Last"], Is.EqualTo(21));
      Assert.That(clustered.ResolvedExports["Hot"], Is.EqualTo(28));
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(clusteredRun.ExitCode, Is.Zero);
      Assert.That(baselineRun.Output, Is.EqualTo("ABH"));
      Assert.That(clusteredRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCase("gap")]
  [TestCase("short")]
  [TestCase("fallthrough")]
  public void Link_GivenUnsafeFunctionBoundary_ThenWholeFunctionOrderIsUnchanged(string barrier) {
    var unit = PhaseFunctions(barrier);
    var linker = new Linker();
    linker.UsePostLinkProfile(FunctionPhaseProfile());

    var clustered = linker.Link(unit);
    var baseline = new Linker().Link(unit);
    Assert.Multiple(() => {
      Assert.That(clustered.Code, Is.EqualTo(baseline.Code));
      Assert.That(clustered.Fragments.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.Function),
        Is.EqualTo(new[] { "First", "Hot", "Last" }));
    });
  }


  private static IEnumerable<TestCaseData> DialectModes() {
    foreach (var dialect in Enum.GetValues<Dialect>())
      foreach (var optimize in new[] { false, true })
        yield return new TestCaseData(dialect, optimize);
  }

  [TestCaseSource(nameof(DialectModes))]
  [Category("Slow")]
  public void Run_GivenLinkedPhaseProfileInEveryDialect_ThenObservableOutputIsUnchanged(Dialect dialect, bool optimize) {
    // Same portable integer program as the backend dialect differential gate.
    const string source = """
      10 A% = 0
      20 FOR I% = 1 TO 6
      30 A% = A% + I%
      40 NEXT I%
      50 A% = A% * 2
      60 PRINT A%
      70 END
      """;

    byte[] Compile(PostLinkProfile? profile) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, PostLinkProfile = profile };
      var image = generator.EmitExecutable([PhaseFunctions()], []);
      Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
      return image;
    }

    var baseline = Compile(null);
    var clustered = Compile(FunctionPhaseProfile());
    var baselineRun = Cpu8086.Run(baseline);
    var clusteredRun = Cpu8086.Run(clustered);
    Assert.Multiple(() => {
      Assert.That(clustered, Is.Not.EqualTo(baseline), "phase profile must change the linked image");
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(clusteredRun.ExitCode, Is.Zero);
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("42"));
      Assert.That(clusteredRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  private static PostLinkProfile FunctionPhaseProfile() {
    var profile = new PostLinkProfile();
    profile.AddPhaseBlockCount(new("First", 0), PostLinkPhase.Startup, 1);
    profile.AddPhaseBlockCount(new("Hot", 0), PostLinkPhase.SteadyState, 100);
    profile.AddPhaseBlockCount(new("Last", 0), PostLinkPhase.Startup, 1);
    return profile;
  }

  private static PbuFile PhaseFunctions(string barrier = "") {
    var unit = new PbuFile { Name = "MAIN" };
    // Opaque entry calls A, B and H, then exits. All three leaf functions return independently.
    var code = new List<byte> { 0xE8, 11, 0, 0xE8, 22, 0, 0xE8, 12, 0, 0xB8, 0, 0x4C, 0xCD, 0x21 };
    foreach (var (name, value) in new[] { ("First", 'A'), ("Hot", 'H'), ("Last", 'B') }) {
      if (barrier == "gap" && name == "Last") {
        code.Add(0x90);
        ++code[4];
      }
      var start = (uint)code.Count;
      code.AddRange([0xB2, (byte)value, 0xB4, 0x02, 0xCD, 0x21,
        barrier == "fallthrough" && name == "Hot" ? (byte)0x90 : (byte)0xC3]);
      unit.Fragments.Add(new(name, 0, start, 7, 7, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
      unit.Exports.Add(new(name, PbuExportKind.Sub, 0, start));
    }
    var last = unit.Exports.Single(export => export.Name == "Last").CodeOffset;
    if (barrier == "short") {
      code[0] = 0xEB;
      code[1] = (byte)(last - 2);
      unit.RelativeFixups.Add(new(0, 2, PbuRelativeFixupKind.Jump, 0, last));
    } else
      unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, 14));
    unit.RelativeFixups.Add(new(3, 3, PbuRelativeFixupKind.Call, 0, last));
    unit.RelativeFixups.Add(new(6, 3, PbuRelativeFixupKind.Call, 0, 21));
    unit.Code = code.ToArray();
    return unit;
  }

  private static byte[] ToExecutable(LinkedImage image) {
    var writer = new MzExeWriter([.. image.Code, .. image.Data]);
    writer.SetStackAfterImage(256);
    writer.AddRelocations(image.SegmentRelocationSites);
    return writer.ToArray();
  }

  private static PbuFile DiamondUnit() {
    var unit = new PbuFile { Name = "DIAMOND" };
    unit.Code = [0x90, 0x74, 0x03, 0x91, 0xEB, 0x01, 0x92, 0xC3];
    unit.Exports.Add(new("Work", PbuExportKind.Sub, 0, 0));
    unit.Fragments.Add(new("Work", 0, 0, 3, 1, PbuFragmentControlKind.Conditional,
      2, 1, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 3, 3, 1, PbuFragmentControlKind.Unconditional,
      3, -1, 0, [3]));
    unit.Fragments.Add(new("Work", 2, 6, 1, 1, PbuFragmentControlKind.Unconditional,
      3, -1, 0, [3]));
    unit.Fragments.Add(new("Work", 3, 7, 1, 1, PbuFragmentControlKind.Preserve,
      -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 6));
    unit.RelativeFixups.Add(new(4, 2, PbuRelativeFixupKind.Jump, 0, 7));
    return unit;
  }

  private static PbuFile FarConditionalUnit(bool needs386) {
    var unit = new PbuFile {
      Name = "FAR",
      CpuFlags = needs386 ? PbuCpuFlags.Needs386 : PbuCpuFlags.None,
      Code = new byte[205],
    };
    unit.Code[0] = 0x90;
    unit.Code[3] = 0xC3;
    Array.Fill(unit.Code, (byte)0x90, 4, 200);
    unit.Code[204] = 0xC3;
    unit.Exports.Add(new("Far", PbuExportKind.Sub, 0, 0));
    unit.Fragments.Add(new("Far", 0, 0, 3, 1, PbuFragmentControlKind.Conditional,
      1, 2, (byte)Condition.Equal, [1, 2]));
    unit.Fragments.Add(new("Far", 1, 3, 1, 1, PbuFragmentControlKind.Preserve,
      -1, -1, 0, []));
    unit.Fragments.Add(new("Far", 2, 4, 200, 200, PbuFragmentControlKind.Preserve,
      -1, -1, 0, []));
    unit.Fragments.Add(new("Far", 3, 204, 1, 1, PbuFragmentControlKind.Preserve,
      -1, -1, 0, []));
    return unit;
  }
}
