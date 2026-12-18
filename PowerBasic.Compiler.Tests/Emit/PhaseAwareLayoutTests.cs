using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class PhaseAwareLayoutTests {

  [Test]
  public void Link_GivenThreeInterleavedPhases_ThenPacksEachAndPreservesFragmentBytes() {
    var unit = CreateUnit();
    var profile = new PostLinkProfile();
    profile.AddPhase("startup", 3, [new("Work", 0), new("Work", 2)]);
    profile.AddPhase("interactive", 2, [new("Work", 1), new("Work", 3)]);
    profile.AddPhase("shutdown", 1, [new("Work", 4), new("Work", 5)]);

    var linker = new Linker();
    linker.AddUnit(unit);
    linker.UsePostLinkProfile(profile);
    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [0xC3] });
    var fragments = image.Fragments.Where(fragment => fragment.Function == "Work")
      .OrderBy(fragment => fragment.Offset).ToArray();

    Assert.That(fragments.Select(fragment => fragment.BlockId), Is.EqualTo(new[] { 0, 2, 1, 3, 4, 5 }));
    foreach (var fragment in fragments) {
      var original = unit.Fragments.Single(item => item.BlockId == fragment.BlockId);
      Assert.That(image.Code.AsSpan((int)fragment.Offset, (int)fragment.Length).ToArray(),
        Is.EqualTo(unit.Code.AsSpan((int)original.Offset, (int)original.Length).ToArray()));
    }
    Assert.That(image.ResolvedExports["Work"], Is.EqualTo(fragments[0].Offset));
  }

  [TestCase(1UL, 10UL, false)]
  [TestCase(10UL, 1UL, true)]
  [TestCase(10UL, 10UL, false)]
  public void Plan_GivenSharedEntry_ThenWeightedPageObjectiveDecides(
      ulong startupWeight, ulong interactiveWeight, bool shouldMove) {
    var unit = CreateUnit();
    var profile = new PostLinkProfile();
    profile.AddPhase("startup", startupWeight, [new("Work", 0), new("Work", 2)]);
    profile.AddPhase("interactive", interactiveWeight, [new("Work", 0), new("Work", 1)]);

    var plan = PostLinkLayoutPlanner.Plan(unit, profile);

    if (shouldMove)
      Assert.That(plan["Work"], Is.EqualTo(new[] { 0, 2, 1, 3, 4, 5 }));
    else
      Assert.That(plan, Is.Empty);
  }

  [Test]
  public void Plan_GivenNoRelevantPhase_ThenKeepsOriginalOrder() {
    var profile = new PostLinkProfile();
    profile.AddPhase("unrelated", 1, [new("Other", 0)]);
    Assert.That(PostLinkLayoutPlanner.Plan(CreateUnit(), profile), Is.Empty);
  }

  [Test]
  public void Profile_GivenInvalidPhaseDefinitions_ThenRejectsThem() {
    var profile = new PostLinkProfile();
    Assert.Throws<ArgumentException>(() => profile.AddPhase("", 1, []));
    Assert.Throws<ArgumentOutOfRangeException>(() => profile.AddPhase("startup", 0, []));
    Assert.Throws<ArgumentNullException>(() => profile.AddPhase("startup", 1, null!));
    profile.AddPhase("startup", 1, []);
    Assert.Throws<ArgumentException>(() => profile.AddPhase("startup", 2, []));
  }

  [Test]
  public void Plan_GivenStaleBlock_ThenFailsClosed() {
    var profile = new PostLinkProfile();
    profile.AddPhase("startup", 1, [new("Work", 99)]);
    Assert.Throws<LinkException>(() => PostLinkLayoutPlanner.Plan(CreateUnit(), profile));
  }

  [Test]
  public void Profile_GivenMutableMembership_ThenSnapshotsAndDeduplicatesIt() {
    var blocks = new List<PostLinkBlockId> { new("Work", 0), new("Work", 2), new("Work", 2) };
    var profile = new PostLinkProfile();
    profile.AddPhase("startup", 1, blocks);
    blocks.Clear();
    Assert.That(PostLinkLayoutPlanner.Plan(CreateUnit(), profile)["Work"],
      Is.EqualTo(new[] { 0, 2, 1, 3, 4, 5 }));
  }

  [Test]
  public void Link_GivenExecutedPhaseOrder_ThenTheEmulatorOutputIsIdentical() {
    var profile = new PostLinkProfile();
    profile.AddPhase("startup", 3, [new("Work", 0), new("Work", 2)]);
    profile.AddPhase("interactive", 2, [new("Work", 1), new("Work", 3)]);
    profile.AddPhase("shutdown", 1, [new("Work", 4), new("Work", 5)]);
    var unit = CreateExecutableUnit();
    var baseline = new Linker().Link(unit);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);
    var optimized = linker.Link(unit);

    Assert.That(optimized.Fragments.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId),
      Is.EqualTo(new[] { 0, 2, 1, 3, 4, 5 }));
    var expected = Cpu8086.Run(Executable(baseline.Code));
    var actual = Cpu8086.Run(Executable(optimized.Code));
    Assert.Multiple(() => {
      Assert.That(expected.ExitCode, Is.Zero);
      Assert.That(expected.Output, Is.EqualTo("ACBDEF"));
      Assert.That(actual.ExitCode, Is.EqualTo(expected.ExitCode));
      Assert.That(actual.Output, Is.EqualTo(expected.Output));
    });
  }

  private static IEnumerable<TestCaseData> DialectModes() {
    foreach (var dialect in Enum.GetValues<Dialect>())
      foreach (var optimize in new[] { false, true })
        yield return new TestCaseData(dialect, optimize);
  }

  [TestCaseSource(nameof(DialectModes))]
  [Category("Slow")]
  public void Emit_GivenPhaseProfileInEveryDialectAndMode_ThenPortableOutputIsUnchanged(
      Dialect dialect, bool optimize) {
    var profile = new PostLinkProfile();
    profile.AddPhase("startup", 3, [new("Work", 0), new("Work", 2)]);
    profile.AddPhase("interactive", 2, [new("Work", 1), new("Work", 3)]);
    profile.AddPhase("shutdown", 1, [new("Work", 4), new("Work", 5)]);

    var baseline = Emit(dialect, optimize, null);
    var optimized = Emit(dialect, optimize, profile);
    Assert.That(optimized, Is.Not.EqualTo(baseline), "the linked unit must actually change");
    var expected = Cpu8086.Run(baseline);
    var actual = Cpu8086.Run(optimized);
    Assert.Multiple(() => {
      Assert.That(expected.ExitCode, Is.Zero);
      Assert.That(expected.Output.Trim(), Is.EqualTo("42"));
      Assert.That(actual.ExitCode, Is.EqualTo(expected.ExitCode));
      Assert.That(actual.Output, Is.EqualTo(expected.Output));
    });
  }

  private static byte[] Emit(Dialect dialect, bool optimize, PostLinkProfile? profile) {
    const string source = """
      10 A% = 6
      20 PRINT A% * 7
      30 END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, Container = DosContainer.Exe,
      PostLinkProfile = profile };
    // This exercises the same linked-unit placement for every frontend, independently of
    // whether that dialect has source syntax for external declarations.
    var image = generator.EmitExecutable([CreateUnit()], []);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(image, Is.Not.Empty);
    return image;
  }

  private static byte[] Executable(byte[] code) {
    var writer = new MzExeWriter(code);
    writer.SetStackAfterImage(1024);
    return writer.ToArray();
  }

  private static PbuFile CreateExecutableUnit() {
    const int size = 2048;
    var unit = new PbuFile { Name = "MAIN", Code = new byte[6 * size] };
    int[] successors = [2, 3, 1, 4, 5, -1];
    Array.Fill(unit.Code, (byte)0x90);
    for (var block = 0; block < successors.Length; ++block) {
      var offset = block * size;
      byte[] print = [0xB2, (byte)('A' + block), 0xB4, 0x02, 0xCD, 0x21];
      print.CopyTo(unit.Code, offset);
      var next = successors[block];
      if (next < 0) {
        byte[] exit = [0xB8, 0x00, 0x4C, 0xCD, 0x21];
        exit.CopyTo(unit.Code, offset + print.Length);
        unit.Fragments.Add(new("Work", block, (uint)offset, size, size,
          PbuFragmentControlKind.Preserve, -1, -1, 0, []));
        continue;
      }

      var jump = offset + size - 3;
      var target = next * size;
      var displacement = unchecked((ushort)(target - (jump + 3)));
      unit.Code[jump] = 0xE9;
      unit.Code[jump + 1] = (byte)displacement;
      unit.Code[jump + 2] = (byte)(displacement >> 8);
      unit.RelativeFixups.Add(new((uint)jump, 3, PbuRelativeFixupKind.Jump, 0, (uint)target));
      unit.Fragments.Add(new("Work", block, (uint)offset, size, size - 3,
        PbuFragmentControlKind.Unconditional, next, -1, 0, [next]));
    }
    return unit;
  }

  private static PbuFile CreateUnit() {
    const int blockSize = 2048;
    var unit = new PbuFile { Name = "PHASES", Code = new byte[6 * blockSize] };
    unit.Exports.Add(new("Work", PbuExportKind.Sub, 0, 0));
    for (var block = 0; block < 6; ++block) {
      var offset = block * blockSize;
      Array.Fill(unit.Code, (byte)0x90, offset, blockSize);
      unit.Code[offset] = (byte)(0x40 + block);
      unit.Code[offset + blockSize - 1] = 0xC3;
      unit.Fragments.Add(new("Work", block, (uint)offset, blockSize, blockSize,
        PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    }
    return unit;
  }
}
