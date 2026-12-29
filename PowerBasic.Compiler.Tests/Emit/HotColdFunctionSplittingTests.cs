using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class HotColdFunctionSplittingTests {

  [TestCase(false, 1)]
  [TestCase(false, 200)]
  [TestCase(true, 200)]
  public void Link_GivenColdArm_ThenSeparatesItWithoutChangingTheFrameOrTargets(bool needs386, int otherSize) {
    var unit = FrameUnit(needs386, otherSize);
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), 100);
    profile.AddBlockCount(new("Work", 1), 1);
    profile.AddBlockCount(new("Work", 2), 100);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);

    var image = linker.Link(unit);
    var work = image.Fragments.Where(fragment => fragment.Function == "Work")
      .ToDictionary(fragment => fragment.BlockId);
    var other = image.Fragments.Single(fragment => fragment.Function == "Other");
    var entry = (int)work[0].Offset;
    var epilogue = (int)work[2].Offset;
    var cold = (int)work[1].Offset;
    var branch = entry + 6;

    Assert.Multiple(() => {
      Assert.That(image.Fragments.Select(fragment => (fragment.Function, fragment.BlockId)),
        Is.EqualTo(new[] { ("Work", 0), ("Work", 2), ("Other", 0), ("Work", 1) }));
      Assert.That(image.ResolvedExports["Work"], Is.EqualTo(entry));
      Assert.That(image.ResolvedExports["Other"], Is.EqualTo(other.Offset));
      Assert.That(image.ResolvedExports.Count, Is.EqualTo(2));
      Assert.That(image.Code[entry..branch], Is.EqualTo(new byte[] { 0x55, 0x8B, 0xEC, 0x83, 0xF8, 0 }));
      Assert.That(image.Code[epilogue..(epilogue + 2)], Is.EqualTo(new byte[] { 0x5D, 0xC3 }));
      Assert.That(image.Code[cold..(cold + 3)], Is.EqualTo(new byte[] { 0x8B, 0x46, 0x04 }));
      Assert.That(image.Code[(int)other.Offset..cold], Is.EqualTo(unit.Code[13..]));
      Assert.That(work[0].Successors, Is.EqualTo(new[] { 1, 2 }));
      Assert.That(work[1].Successors, Is.EqualTo(new[] { 2 }));
    });

    if (otherSize == 1) {
      Assert.That(image.Code[branch], Is.EqualTo(0x74));
      Assert.That(branch + 2 + unchecked((sbyte)image.Code[branch + 1]), Is.EqualTo(cold));
      Assert.That(image.Code[cold + 3], Is.EqualTo(0xEB));
      Assert.That(cold + 5 + unchecked((sbyte)image.Code[cold + 4]), Is.EqualTo(epilogue));
    } else {
      if (needs386) {
        Assert.That(image.Code[branch..(branch + 2)], Is.EqualTo(new byte[] { 0x0F, 0x84 }));
        Assert.That(branch + 4 + ReadDisplacement(image.Code, branch + 2), Is.EqualTo(cold));
      } else {
        Assert.That(image.Code[branch..(branch + 3)], Is.EqualTo(new byte[] { 0x75, 0x03, 0xE9 }));
        Assert.That(branch + 5 + ReadDisplacement(image.Code, branch + 3), Is.EqualTo(cold));
      }
      Assert.That(image.Code[cold + 3], Is.EqualTo(0xE9));
      Assert.That(cold + 6 + ReadDisplacement(image.Code, cold + 4), Is.EqualTo(epilogue));
    }
  }

  [TestCase(0, 0)]
  [TestCase(100, 2)]
  [TestCase(100, -1)]
  public void Link_GivenNoQualifyingColdCount_ThenPreservesLayout(int entryCount, int coldCount) {
    var unit = FrameUnit(false, 1);
    var baseline = new Linker().Link(unit);
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), (ulong)entryCount);
    if (coldCount >= 0)
      profile.AddBlockCount(new("Work", 1), (ulong)coldCount);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);

    var image = linker.Link(unit);

    Assert.That(image.Code, Is.EqualTo(baseline.Code));
    Assert.That(image.Fragments.Select(fragment => (fragment.Function, fragment.BlockId)),
      Is.EqualTo(baseline.Fragments.Select(fragment => (fragment.Function, fragment.BlockId))));
  }

  [Test]
  public void Link_GivenBothArmsExecute_ThenSplitAndUnsplitProgramsPrintIdenticalBytes() {
    var main = new PbuFile {
      Name = "MAIN",
      Code = [
        0xB8, 0x42, 0, 0x50, 0x31, 0xC0, 0xE8, 0, 0, 0x83, 0xC4, 2, 0x88, 0xC2, 0xB4, 2, 0xCD, 0x21,
        0xB8, 0x41, 0, 0x50, 0xE8, 0, 0, 0x83, 0xC4, 2, 0x88, 0xC2, 0xB4, 2, 0xCD, 0x21,
        0xB8, 0, 0x4C, 0xCD, 0x21,
      ],
    };
    main.Imports.Add(new("Work", 0));
    main.Fixups.Add(new(7, PbuFixupKind.ImportCall, 0));
    main.Fixups.Add(new(23, PbuFixupKind.ImportCall, 0));
    var unit = FrameUnit(false, 200);
    var baselineLinker = new Linker();
    baselineLinker.AddUnit(unit);
    var splitLinker = new Linker();
    splitLinker.AddUnit(unit);
    splitLinker.UsePostLinkProfile(ColdProfile());

    var baseline = baselineLinker.Link(main);
    var split = splitLinker.Link(main);
    var baselineRun = Run(baseline);
    var splitRun = Run(split);

    Assert.Multiple(() => {
      Assert.That(split.Fragments.Single(fragment => fragment.Function == "Work" && fragment.BlockId == 1).Offset,
        Is.GreaterThan(split.ResolvedExports["Other"]));
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(splitRun.ExitCode, Is.EqualTo(baselineRun.ExitCode));
      Assert.That(baselineRun.Output, Is.EqualTo("BA"));
      Assert.That(splitRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [Test]
  public void Link_GivenRetainedShortBranchCannotReachColdArm_ThenFallsBackToUnsplitLayout() {
    var unit = FrameUnit(false, 200);
    // A non-terminal Jcc inside Work's entry body also reaches the cold arm.
    unit.Code = [.. unit.Code[..6], 0x74, 0x02, .. unit.Code[6..]];
    unit.Fragments[0] = unit.Fragments[0] with { Length = 10, BodyLength = 8 };
    for (var index = 1; index < unit.Fragments.Count; ++index)
      unit.Fragments[index] = unit.Fragments[index] with { Offset = unit.Fragments[index].Offset + 2 };
    unit.Exports[1] = unit.Exports[1] with { CodeOffset = 15 };
    unit.RelativeFixups[0] = unit.RelativeFixups[0] with { InstructionOffset = 8, TargetOffset = 13 };
    unit.RelativeFixups.Add(new(6, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.Equal, 10));
    var baseline = new Linker().Link(unit);
    var linker = new Linker();
    linker.UsePostLinkProfile(ColdProfile());

    var image = linker.Link(unit);

    Assert.That(image.Code, Is.EqualTo(baseline.Code));
    Assert.That(image.ResolvedExports["Other"], Is.EqualTo(baseline.ResolvedExports["Other"]));
  }

  [Test]
  public void Link_GivenSplitWouldExceedSegmentBudget_ThenKeepsUnsplitImage() {
    var unit = FrameUnit(false, 200);
    unit.Data = new byte[0x10000 - ((unit.Code.Length + 1) & ~1)];
    var baseline = new Linker().Link(unit);
    var linker = new Linker();
    linker.UsePostLinkProfile(ColdProfile());

    var image = linker.Link(unit);

    Assert.That(image.Code, Is.EqualTo(baseline.Code));
    Assert.That(image.Code.Length + image.Data.Length, Is.EqualTo(0x10000));
  }

  [Test]
  public void Link_GivenTwoSplitFunctions_ThenColdRangesShareARegionWithDistinctBlockIdentities() {
    var unit = FrameUnit(false, 1);
    var second = FrameUnit(false, 1);
    var secondStart = (uint)unit.Code.Length + 2;
    unit.Code = [.. unit.Code, 0xCC, 0xCC, .. second.Code, 0xAA, 0xBB];
    unit.Exports.AddRange(second.Exports.Select(export => export with {
      Name = export.Name + "2", CodeOffset = secondStart + export.CodeOffset,
    }));
    unit.Fragments.AddRange(second.Fragments.Select(fragment => fragment with {
      Function = fragment.Function + "2", Offset = secondStart + fragment.Offset,
    }));
    unit.RelativeFixups.AddRange(second.RelativeFixups.Select(fixup => fixup with {
      InstructionOffset = secondStart + fixup.InstructionOffset, TargetOffset = secondStart + fixup.TargetOffset,
    }));
    unit.Data = [8, 0]; // original address of Work's cold block
    unit.Fixups.Add(new(0, PbuFixupKind.NearCode, 0, InData: true));

    var profile = ColdProfile();
    profile.AddBlockCount(new("Work2", 0), 100);
    profile.AddBlockCount(new("Work2", 1), 0);
    profile.AddBlockCount(new("Work2", 2), 100);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);
    var image = linker.Link(unit);
    var cold = image.Fragments.Single(fragment => fragment.Function == "Work" && fragment.BlockId == 1);
    var last = image.Fragments[^1];
    var other = image.Fragments.Single(fragment => fragment.Function == "Other");

    Assert.Multiple(() => {
      Assert.That(image.Fragments.Select(fragment => (fragment.Function, fragment.BlockId)),
        Is.EqualTo(new[] { ("Work", 0), ("Work", 2), ("Other", 0), ("Work2", 0), ("Work2", 2),
          ("Other2", 0), ("Work", 1), ("Work2", 1) }));
      Assert.That(image.Data[0] | image.Data[1] << 8, Is.EqualTo(cold.Offset));
      Assert.That(image.Code.AsSpan((int)(other.Offset + other.Length), 2).ToArray(),
        Is.EqualTo(new byte[] { 0xCC, 0xCC }));
      Assert.That(image.Code.AsSpan((int)(last.Offset + last.Length), 2).ToArray(),
        Is.EqualTo(new byte[] { 0xAA, 0xBB }));
    });
  }

  private static IEnumerable<TestCaseData> DialectsAndModes() {
    foreach (var dialect in Enum.GetValues<Dialect>()) {
      yield return new TestCaseData(dialect, false);
      yield return new TestCaseData(dialect, true);
    }
  }

  [TestCaseSource(nameof(DialectsAndModes))]
  [Category("Slow")]
  public void EmitExecutable_GivenProfiledUnit_ThenPortableOutputIsIdentical(Dialect dialect, bool optimize) {
    const string source = """
      10 A% = 0
      20 FOR I% = 1 TO 6
      30 A% = A% + I%
      40 NEXT I%
      50 A% = A% * 2
      60 PRINT A%
      70 END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    // The linker keeps the original order where moving the cold arm would put it on one more page, and
    // where the unit lands depends on the runtime's size: with another unit in front it is not at a
    // page's end both times.
    var moved = false;
    foreach (var units in new PbuFile[][] { [FrameUnit(false, 200)], [Filler(1024), FrameUnit(false, 200)] })
      moved |= this.SplitImageDiffers(model, optimize, units);
    Assert.That(moved, "the profiled unit must actually move");
  }

  private static PbuFile Filler(int size) => new() { Name = "FILLER", Code = [.. Enumerable.Repeat((byte)0x90, size)] };

  private bool SplitImageDiffers(SemanticModel model, bool optimize, PbuFile[] units) {
    var baseline = new CodeGenerator(model) { Optimize = optimize };
    var split = new CodeGenerator(model) { Optimize = optimize, PostLinkProfile = ColdProfile() };
    var baselineImage = baseline.EmitExecutable(units, []);
    var splitImage = split.EmitExecutable(units, []);
    Assert.That(baseline.Errors, Is.Empty, "baseline: " + string.Join("; ", baseline.Errors));
    Assert.That(split.Errors, Is.Empty, "split: " + string.Join("; ", split.Errors));

    var baselineRun = Cpu8086.Run(baselineImage);
    var splitRun = Cpu8086.Run(splitImage);
    Assert.Multiple(() => {
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(splitRun.ExitCode, Is.EqualTo(baselineRun.ExitCode));
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("42"));
      Assert.That(splitRun.Output, Is.EqualTo(baselineRun.Output));
    });
    return !splitImage.AsSpan().SequenceEqual(baselineImage);
  }

  private static PostLinkProfile ColdProfile() {
    var profile = new PostLinkProfile();
    profile.AddBlockCount(new("Work", 0), 100);
    profile.AddBlockCount(new("Work", 1), 1);
    profile.AddBlockCount(new("Work", 2), 100);
    return profile;
  }

  private static Cpu8086 Run(LinkedImage image) {
    var writer = new MzExeWriter([.. image.Code, .. image.Data]);
    writer.SetStackAfterImage(256);
    return Cpu8086.Run(writer.ToArray());
  }

  private static short ReadDisplacement(byte[] code, int offset)
    => unchecked((short)(code[offset] | code[offset + 1] << 8));

  private static PbuFile FrameUnit(bool needs386, int otherSize) {
    // Work: push bp / mov bp,sp / cmp ax,0 / jne hot / mov ax,[bp+4] / hot: pop bp / ret.
    // Other is an independently callable function between the eventual hot and cold ranges.
    var unit = new PbuFile {
      Name = "FRAME",
      CpuFlags = needs386 ? PbuCpuFlags.Needs386 : PbuCpuFlags.None,
      Code = [0x55, 0x8B, 0xEC, 0x83, 0xF8, 0, 0x75, 0x03, 0x8B, 0x46, 0x04, 0x5D, 0xC3,
        .. Enumerable.Repeat((byte)0x90, otherSize - 1), 0xC3],
    };
    unit.Exports.Add(new("Work", PbuExportKind.Sub, 0, 0));
    unit.Exports.Add(new("Other", PbuExportKind.Sub, 0, 13));
    unit.Fragments.Add(new("Work", 0, 0, 8, 6, PbuFragmentControlKind.Conditional,
      2, 1, (byte)Condition.NotEqual, [1, 2]));
    unit.Fragments.Add(new("Work", 1, 8, 3, 3, PbuFragmentControlKind.Unconditional, 2, -1, 0, [2]));
    unit.Fragments.Add(new("Work", 2, 11, 2, 2, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Other", 0, 13, (uint)otherSize, (uint)otherSize,
      PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(6, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.NotEqual, 11));
    return unit;
  }
}
