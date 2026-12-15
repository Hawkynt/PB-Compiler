using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class WorkingSetMinimizationTests {

  [Test]
  public void Measure_GivenRepeatedAndBoundaryCrossingBlocks_ThenCountsDistinctPagesAndDosProxies() {
    LinkedFragment[] fragments = [
      new("U", "Work", 0, 0, 3, [1]),
      new("U", "Work", 1, 3, 2, [2]),
      new("U", "Work", 2, 8, 4, []),
      new("U", "Work", 3, 12, 0, []),
      new("U", "Work", 4, 20, 4, []),
    ];
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), 2);
    profile.AddBlockCount(new("Work", 1), 3);
    profile.AddBlockCount(new("Work", 3), 9);
    profile.AddBlockCount(new("Work", 4), 0);
    profile.AddEdgeCount(new("Work", 0), new("Work", 1), 2);
    profile.AddEdgeCount(new("Work", 1), new("Work", 2), 7);

    var metrics = PostLinkWorkingSet.Measure(fragments, profile, 4);

    Assert.Multiple(() => {
      Assert.That(metrics.PagesTouched, Is.EqualTo(3UL));
      Assert.That(metrics.FetchedCodeBytes, Is.EqualTo((UInt128)12));
      Assert.That(metrics.TakenTransfers, Is.EqualTo((UInt128)7));
    });
  }

  [Test]
  public void Measure_GivenEmptyProfileOrInvalidPageSize_ThenReturnsZeroOrRejects() {
    LinkedFragment[] fragments = [new("U", "Work", 0, 0, 1, [])];
    var profile = new PostLinkProfile();

    Assert.That(PostLinkWorkingSet.Measure(fragments, profile, 1).PagesTouched, Is.Zero);
    Assert.Throws<ArgumentOutOfRangeException>(() => PostLinkWorkingSet.Measure(fragments, profile, 0));
  }

  [Test]
  public void Measure_GivenWideRangeAndCounts_ThenDoesNotWrapOrEnumerateIndividualPages() {
    LinkedFragment[] fragments = [new("U", "Work", 0, 1, uint.MaxValue, [])];
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), ulong.MaxValue);

    var metrics = PostLinkWorkingSet.Measure(fragments, profile, 1);

    Assert.Multiple(() => {
      Assert.That(metrics.PagesTouched, Is.EqualTo((ulong)uint.MaxValue));
      Assert.That(metrics.FetchedCodeBytes, Is.EqualTo((UInt128)uint.MaxValue * ulong.MaxValue));
    });
  }

  [Test]
  public void Measure_GivenSmallerScatteredImage_ThenPrefersPageLocalityOverSize() {
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), 1);
    profile.AddBlockCount(new("Work", 1), 1);
    LinkedFragment[] scattered = [
      new("U", "Work", 0, 0, 1, []),
      new("U", "Work", 1, 4096, 1, []),
    ];
    LinkedFragment[] packed = [
      new("U", "Work", 0, 0, 2, []),
      new("U", "Work", 1, 2, 2, []),
      new("U", "Work", 2, 8192, 1, []), // larger image, unobserved cold code
    ];

    Assert.That(PostLinkWorkingSet.Measure(packed, profile).PagesTouched,
      Is.LessThan(PostLinkWorkingSet.Measure(scattered, profile).PagesTouched));
  }

  [TestCase(2)]
  [TestCase(4094)]
  public void Link_GivenColdCodeBetweenObservedBlocks_ThenPacksAtActualLinkedBase(int mainLength) {
    var unit = ScatteredUnit(4096);
    var baseline = Link(unit, mainLength, null);
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), 20);
    profile.AddBlockCount(new("Work", 2), 20);

    var packed = Link(unit, mainLength, profile);

    Assert.Multiple(() => {
      Assert.That(PostLinkWorkingSet.Measure(baseline.Fragments, profile).PagesTouched, Is.GreaterThan(1UL));
      Assert.That(PostLinkWorkingSet.Measure(packed.Fragments, profile).PagesTouched, Is.EqualTo(1UL));
      Assert.That(packed.Fragments.Select(fragment => fragment.BlockId), Is.EqualTo(new[] { 0, 2, 1 }));
      Assert.That(packed.ResolvedExports["Work"], Is.EqualTo((uint)mainLength));
      Assert.That(packed.Code[mainLength..(mainLength + 2)], Is.EqualTo(new byte[] { 0x90, 0xC3 }));
      var cold = packed.Fragments.Single(fragment => fragment.BlockId == 1);
      Assert.That(packed.Code.AsSpan((int)cold.Offset, (int)cold.Length).ToArray(),
        Is.EqualTo(unit.Code.AsSpan(4, 4096).ToArray()));
    });
  }

  [Test]
  public void Link_GivenNoPageGain_ThenKeepsOriginalBytes() {
    var unit = ScatteredUnit(8);
    var baseline = Link(unit, 2, null);
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), 20);
    profile.AddBlockCount(new("Work", 2), 20);

    Assert.That(Link(unit, 2, profile).Code, Is.EqualTo(baseline.Code));
  }

  [Test]
  public void Link_GivenPackingShiftsFollowingObservedUnitAcrossBoundary_ThenRejectsEqualPageCandidate() {
    var unit = ScatteredUnit(4090);
    var tail = new PbuFile { Name = "TAIL", Code = [0x90, 0x90, 0x90, 0xC3] };
    tail.Fragments.Add(new("Tail", 0, 0, 4, 4, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), 20);
    profile.AddBlockCount(new("Work", 2), 20);
    profile.AddBlockCount(new("Tail", 0), 20);
    var linker = new Linker();
    linker.AddUnit(unit);
    linker.AddUnit(tail);
    var main = new PbuFile { Name = "MAIN", Code = [0xC3, 0x90] };
    var baseline = linker.Link(main);
    linker.UsePostLinkProfile(profile);

    var candidate = linker.Link(main);

    Assert.Multiple(() => {
      Assert.That(PostLinkWorkingSet.Measure(baseline.Fragments, profile).PagesTouched, Is.EqualTo(2UL));
      Assert.That(candidate.Code, Is.EqualTo(baseline.Code));
      Assert.That(candidate.Fragments.Single(fragment => fragment.Function == "Tail").Offset, Is.EqualTo(4098u));
    });
  }

  [Test]
  public void Execute_GivenProfiledNearCallAcrossColdRegion_ThenOutputMatchesUnprofiledExecutable() {
    var unit = ScatteredUnit(4096);
    unit.Code[0] = 0x42; // INC DX: observable effect of the entry block.
    var main = new PbuFile {
      Name = "MAIN",
      Code = [
        0xBA, 0x41, 0x00, // MOV DX,'A'
        0xE8, 0, 0,       // CALL Work (linker fixup)
        0xB4, 0x02, 0xCD, 0x21, // DOS character output
        0xB8, 0, 0x4C, 0xCD, 0x21, // terminate successfully
      ],
    };
    main.Imports.Add(new("Work", 0));
    main.Fixups.Add(new(4, PbuFixupKind.ImportCall, 0));
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), 1);
    profile.AddBlockCount(new("Work", 2), 1);
    var linker = new Linker();
    linker.AddUnit(unit);
    var baseline = linker.Link(main);
    linker.UsePostLinkProfile(profile);
    var packed = linker.Link(main);

    var reference = Execute(baseline);
    var optimized = Execute(packed);
    Assert.Multiple(() => {
      Assert.That(reference.Output, Is.EqualTo("B"));
      Assert.That(optimized.Output, Is.EqualTo(reference.Output));
      Assert.That(optimized.ExitCode, Is.EqualTo(reference.ExitCode).And.EqualTo(0));
      Assert.That(PostLinkWorkingSet.Measure(packed.Fragments, profile).PagesTouched,
        Is.LessThan(PostLinkWorkingSet.Measure(baseline.Fragments, profile).PagesTouched));
    });
  }

  private static Cpu8086 Execute(LinkedImage image) {
    var writer = new MzExeWriter([.. image.Code, .. image.Data]);
    writer.AddRelocations(image.SegmentRelocationSites);
    writer.SetStackAfterImage(256);
    return Cpu8086.Run(writer.ToArray());
  }

  private static LinkedImage Link(PbuFile unit, int mainLength, PostLinkProfile? profile) {
    var linker = new Linker();
    linker.AddUnit(unit);
    if (profile is not null)
      linker.UsePostLinkProfile(profile);
    return linker.Link(new PbuFile { Name = "MAIN", Code = new byte[mainLength] });
  }

  private static PbuFile ScatteredUnit(int coldLength) {
    var unit = new PbuFile { Name = "UNIT", Code = new byte[coldLength + 5] };
    Array.Fill(unit.Code, (byte)0x90);
    unit.Code[1] = 0xE9;
    unit.Code[2] = (byte)coldLength;
    unit.Code[3] = (byte)(coldLength >> 8);
    unit.Code[^2] = 0xC3;
    unit.Code[^1] = 0xC3;
    unit.Exports.Add(new("Work", PbuExportKind.Sub, 0, 0));
    unit.Fragments.Add(new("Work", 0, 0, 4, 1, PbuFragmentControlKind.Unconditional, 2, -1, 0, [2]));
    unit.Fragments.Add(new("Work", 1, 4, (uint)coldLength, (uint)coldLength,
      PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Work", 2, (uint)(coldLength + 4), 1, 1,
      PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(1, 3, PbuRelativeFixupKind.Jump, 0, (uint)(coldLength + 4)));
    return unit;
  }
}
