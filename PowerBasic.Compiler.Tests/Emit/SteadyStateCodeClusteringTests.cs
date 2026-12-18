using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class SteadyStateCodeClusteringTests {

  [TestCase(0u)]
  [TestCase(16u)]
  public void Link_GivenSeparatedRepeatedBlocks_ThenPacksAndPreservesOutput(uint pageSize) {
    var baseline = new Linker().Link(LoopUnit());
    var linker = new Linker();
    linker.UsePostLinkProfile(Profile(pageSize));
    var optimized = linker.Link(LoopUnit());

    Assert.Multiple(() => {
      Assert.That(Order(optimized), Is.EqualTo(new[] { 0, 1, 3, 2, 4 }));
      Assert.That(optimized.Code.Length, Is.LessThanOrEqualTo(baseline.Code.Length));
      Assert.That(Footprint(optimized, pageSize), Is.LessThan(Footprint(baseline, pageSize)));
      Assert.That(Cpu8086.Run(baseline.Code).Output, Is.EqualTo("AAA"));
      Assert.That(Cpu8086.Run(optimized.Code).Output, Is.EqualTo(Cpu8086.Run(baseline.Code).Output));
      Assert.That(Cpu8086.Run(optimized.Code).ExitCode, Is.Zero);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Link_GivenNoPositivePhaseCounts_ThenOrdinaryCountsDoNotTriggerClustering(bool zeroPhaseCounts) {
    var profile = new PostLinkProfile { SteadyStatePageSize = 16 };
    profile.AddBlockCount(new("Loop", 1), 100);
    profile.AddBlockCount(new("Loop", 3), 100);
    if (zeroPhaseCounts)
      profile.AddSteadyStateBlockCount(new("Loop", 1), 0);

    var baseline = new Linker().Link(LoopUnit());
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);
    Assert.That(linker.Link(LoopUnit()).Code, Is.EqualTo(baseline.Code));
  }

  [Test]
  public void Link_GivenPageCountTie_ThenRetainsBaseline() {
    var baseline = new Linker().Link(LoopUnit());
    var linker = new Linker();
    linker.UsePostLinkProfile(Profile(64));
    var optimized = linker.Link(LoopUnit());
    Assert.That(optimized.Code, Is.EqualTo(baseline.Code));
    Assert.That(Order(optimized), Is.EqualTo(Order(baseline)));
  }

  [Test]
  public void Link_GivenReferenceIntoRemovedTerminal_ThenRetainsBaseline() {
    var unit = LoopUnit();
    unit.Exports.Add(new("Terminal", PbuExportKind.Sub, 0, 9));
    var baseline = new Linker().Link(unit);
    var linker = new Linker();
    linker.UsePostLinkProfile(Profile(16));
    var optimized = linker.Link(unit);

    Assert.That(optimized.Code, Is.EqualTo(baseline.Code));
    Assert.That(optimized.ResolvedExports["Terminal"], Is.EqualTo(baseline.ResolvedExports["Terminal"]));
  }

  [Test]
  public void Profile_GivenDuplicateAndZeroCounts_ThenSaturatesAndOmitsZero() {
    var profile = new PostLinkProfile();
    var block = new PostLinkBlockId("Loop", 1);
    profile.AddSteadyStateBlockCount(block, ulong.MaxValue);
    profile.AddSteadyStateBlockCount(block, 1);
    profile.AddSteadyStateBlockCount(new("Loop", 2), 0);

    Assert.That(profile.SteadyStateBlockCounts, Has.Count.EqualTo(1));
    Assert.That(profile.SteadyStateBlockCounts[block], Is.EqualTo(ulong.MaxValue));
  }

  private static IEnumerable<TestCaseData> _DialectModes() {
    foreach (var dialect in Enum.GetValues<Dialect>())
      foreach (var optimize in new[] { false, true })
        yield return new TestCaseData(dialect, optimize);
  }

  [TestCaseSource(nameof(_DialectModes))]
  [Category("Slow")]
  public void LinkedProgram_GivenPhaseProfile_ThenBothModesPreserveDialectOutput(Dialect dialect, bool optimize) {
    const string source = """
      10 A% = 0
      20 FOR I% = 1 TO 6
      30 A% = A% + I%
      40 NEXT I%
      50 PRINT A% * 2
      60 END
      """;
    string Run(PostLinkProfile? profile) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty);
      var generator = new CodeGenerator(model) { Optimize = optimize, PostLinkProfile = profile };
      var image = generator.EmitExecutable([LoopUnit()], []);
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }

    var baseline = Run(null);
    Assert.That(baseline.Trim(), Is.EqualTo("42"));
    Assert.That(Run(Profile(0)), Is.EqualTo(baseline));
  }

  private static PostLinkProfile Profile(uint pageSize) {
    var profile = new PostLinkProfile { SteadyStatePageSize = pageSize };
    profile.AddSteadyStateBlockCount(new("Loop", 1), 3);
    profile.AddSteadyStateBlockCount(new("Loop", 3), 3);
    return profile;
  }

  private static int[] Order(LinkedImage image) => image.Fragments.OrderBy(fragment => fragment.Offset)
    .Select(fragment => fragment.BlockId).ToArray();

  private static uint Footprint(LinkedImage image, uint pageSize) {
    var hot = image.Fragments.Where(fragment => fragment.BlockId is 1 or 3).ToArray();
    if (pageSize == 0)
      return hot.Max(fragment => fragment.Offset + fragment.Length) - hot.Min(fragment => fragment.Offset);
    return (uint)hot.SelectMany(fragment => Enumerable.Range((int)(fragment.Offset / pageSize),
      (int)((fragment.Offset + fragment.Length - 1) / pageSize - fragment.Offset / pageSize + 1)))
      .Distinct().Count();
  }

  private static PbuFile LoopUnit() {
    var unit = new PbuFile { Name = "LOOP", Code = [
      0xB9, 0x03, 0x00,                         // mov cx,3
      0xB2, 0x41, 0xB4, 0x02, 0xCD, 0x21,       // print A
      0xEB, 0x10,                               // jump over cold block
      .. Enumerable.Repeat((byte)0x90, 15), 0xC3,
      0x49, 0x75, 0xE5,                         // dec cx; jnz print
      0xB8, 0x00, 0x4C, 0xCD, 0x21,             // exit
    ] };
    unit.Fragments.Add(new("Loop", 0, 0, 3, 3, PbuFragmentControlKind.Unconditional, 1, -1, 0, [1]));
    unit.Fragments.Add(new("Loop", 1, 3, 8, 6, PbuFragmentControlKind.Unconditional, 3, -1, 0, [3]));
    unit.Fragments.Add(new("Loop", 2, 11, 16, 16, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.Fragments.Add(new("Loop", 3, 27, 3, 1, PbuFragmentControlKind.Conditional,
      1, 4, (byte)Condition.NotEqual, [1, 4]));
    unit.Fragments.Add(new("Loop", 4, 30, 5, 5, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
    unit.RelativeFixups.Add(new(9, 2, PbuRelativeFixupKind.Jump, 0, 27));
    unit.RelativeFixups.Add(new(28, 2, PbuRelativeFixupKind.Conditional, (byte)Condition.NotEqual, 3));
    return unit;
  }
}
