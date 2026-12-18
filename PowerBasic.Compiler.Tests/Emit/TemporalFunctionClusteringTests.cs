using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class TemporalFunctionClusteringTests {

  [Test]
  public void Link_GivenIndependentHelpersInOneWindow_ThenNeighborsAndRelocationsChange() {
    var unit = Helpers();
    var baseline = new Linker().Link(unit);
    var profile = PostLinkSampleAttribution.AttributeWindows(baseline, [
      [baseline.ResolvedExports["A"], baseline.ResolvedExports["C"], baseline.ResolvedExports["A"]],
      [baseline.ResolvedExports["A"], baseline.ResolvedExports["C"]],
    ]);

    var linker = new Linker();
    linker.UsePostLinkProfile(profile);
    var linked = linker.Link(unit);

    Assert.Multiple(() => {
      Assert.That(linked.Fragments.OrderBy(f => f.Offset).Select(f => f.Function),
        Is.EqualTo(new[] { "A", "C", "B" }));
      Assert.That(linked.ResolvedExports["A"], Is.EqualTo(12));
      Assert.That(linked.ResolvedExports["C"], Is.EqualTo(19));
      Assert.That(linked.Code[4] | linked.Code[5] << 8, Is.EqualTo(13));
      Assert.That(linked.Data[0] | linked.Data[1] << 8, Is.EqualTo(19));
      Assert.That(linked.Code.Length, Is.EqualTo(baseline.Code.Length));
      Assert.That(unit.Exports.Single(e => e.Name == "C").CodeOffset, Is.EqualTo(26));
      var expected = Run(baseline);
      var actual = Run(linked);
      Assert.That(expected, Is.EqualTo("AC"));
      Assert.That(actual, Is.EqualTo(expected));
    });
  }

  [Test]
  public void Link_GivenCompetingCallWeight_ThenCombinedObjectiveWins() {
    var profile = new PostLinkProfile();
    profile.AddFunctionWindow([new("HELPERS", "A"), new("HELPERS", "C"), new("HELPERS", "C")]);
    profile.AddFunctionCallCount(new("HELPERS", "A"), new("HELPERS", "B"), 2);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);

    var linked = linker.Link(Helpers());

    Assert.That(linked.ResolvedExports["B"], Is.EqualTo(19));
  }

  [Test]
  public void Link_GivenNoMatchingTemporalPair_ThenOriginalImageIsRetained() {
    var unit = Helpers();
    var profile = new PostLinkProfile();
    profile.AddFunctionWindow([new("HELPERS", "A"), new("OTHER", "C")]);
    profile.AddFunctionWindow([new("HELPERS", "C")]);
    profile.AddFunctionCallCount(new("HELPERS", "A"), new("HELPERS", "C"), ulong.MaxValue);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);

    Assert.That(linker.Link(unit).Code, Is.EqualTo(new Linker().Link(unit).Code));
  }

  [Test]
  public void Link_GivenShortTransferThatWouldOverflow_ThenOriginalOrderIsRetained() {
    var unit = new PbuFile { Name = "U", Code = new byte[206] };
    unit.Code[0] = 0xEB;
    unit.Code[1] = 2;
    unit.Code[3] = unit.Code[5] = unit.Code[^1] = 0xC3;
    AddFunction(unit, "A", 2, 2);
    AddFunction(unit, "B", 4, 2);
    AddFunction(unit, "C", 6, 200);
    unit.RelativeFixups.Add(new(0, 2, PbuRelativeFixupKind.Jump, 0, 4));
    var profile = new PostLinkProfile();
    profile.AddFunctionWindow([new("U", "A"), new("U", "C")]);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);

    Assert.That(linker.Link(unit).Code, Is.EqualTo(unit.Code));
  }

  [Test]
  public void AttributeWindows_GivenOutOfRangeSample_ThenRejectsInput() {
    var image = new Linker().Link(Helpers());

    Assert.Throws<ArgumentOutOfRangeException>(() =>
      PostLinkSampleAttribution.AttributeWindows(image, [[(uint)image.Code.Length]]));
  }

  [Test]
  public void Link_GivenOpaqueGap_ThenFunctionsCannotCrossIt() {
    var unit = Helpers();
    unit.Fragments.RemoveAll(fragment => fragment.Function == "B");
    var profile = new PostLinkProfile();
    profile.AddFunctionWindow([new("HELPERS", "A"), new("HELPERS", "C")]);
    var linker = new Linker();
    linker.UsePostLinkProfile(profile);

    Assert.That(linker.Link(unit).Code, Is.EqualTo(new Linker().Link(unit).Code));
  }

  [TestCaseSource(nameof(AllDialects))]
  [Category("Slow")]
  public void Run_GivenProfiledLink_ThenBothOptimizationModesPreserveOutput(Dialect dialect) {
    const string source = "10 A% = 21\n20 PRINT A% * 2\n30 END\n";
    var profile = new PostLinkProfile();
    profile.AddFunctionWindow([new("HELPERS", "A"), new("HELPERS", "C")]);
    foreach (var optimize in new[] { false, true }) {
      string Execute(PostLinkProfile? applied) {
        var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
        Assert.That(model.Errors, Is.Empty);
        var generator = new CodeGenerator(model) { Optimize = optimize, PostLinkProfile = applied };
        var executable = generator.EmitExecutable([Helpers()], []);
        Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
        var run = Cpu8086.Run(executable);
        Assert.That(run.ExitCode, Is.Zero);
        return run.Output;
      }
      var expected = Execute(null);
      Assert.That(expected.Trim(), Is.EqualTo("42"));
      Assert.That(Execute(profile), Is.EqualTo(expected));
    }
  }

  private static Dialect[] AllDialects => Enum.GetValues<Dialect>();

  private static PbuFile Helpers() {
    var unit = new PbuFile {
      Name = "HELPERS",
      Code = [
        0xE8, 9, 0, 0xE8, 20, 0, 0xB8, 0, 0x4C, 0xCD, 0x21, 0x90,
        0xB2, (byte)'A', 0xB4, 2, 0xCD, 0x21, 0xC3,
        0xB2, (byte)'B', 0xB4, 2, 0xCD, 0x21, 0xC3,
        0xB2, (byte)'C', 0xB4, 2, 0xCD, 0x21, 0xC3,
      ],
      Data = [26, 0],
    };
    unit.RelativeFixups.Add(new(0, 3, PbuRelativeFixupKind.Call, 0, 12));
    unit.RelativeFixups.Add(new(3, 3, PbuRelativeFixupKind.Call, 0, 26));
    unit.Fixups.Add(new(0, PbuFixupKind.NearCode, 0, InData: true));
    AddFunction(unit, "A", 12, 7);
    AddFunction(unit, "B", 19, 7);
    AddFunction(unit, "C", 26, 7);
    return unit;
  }

  private static void AddFunction(PbuFile unit, string name, uint offset, uint length) {
    unit.Exports.Add(new(name, PbuExportKind.Sub, 0, offset));
    unit.Fragments.Add(new(name, 0, offset, length, length, PbuFragmentControlKind.Preserve, -1, -1, 0, []));
  }

  private static string Run(LinkedImage image) {
    var writer = new MzExeWriter([.. image.Code, .. image.Data]);
    writer.SetStackAfterImage(1024);
    var result = Cpu8086.Run(writer.ToArray());
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }
}
