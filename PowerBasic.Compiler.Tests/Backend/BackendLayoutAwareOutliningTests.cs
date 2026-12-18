using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendLayoutAwareOutliningTests {

  private static CodeGenerator Create(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return new CodeGenerator(model) { Optimize = optimize };
  }

  [TestCaseSource(nameof(Dialects))]
  [Category("Slow")]
  public void Compile_GivenNoTargetGeometry_ThenTheEstablishedArtifactIsUnchanged(Dialect dialect, bool optimize) {
    const string source = "10 PRINT \"ok\"\n20 END\n";
    var baseline = Create(source, dialect, optimize);
    var expected = baseline.EmitExecutable();
    Assert.That(baseline.Errors, Is.Empty);
    var initial = Create(source, dialect, optimize);
    var actual = CodeGenerator.CompileLayoutAwareDos(initial,
      () => throw new AssertionException("no trial should be necessary without cache geometry"));

    Assert.Multiple(() => {
      Assert.That(actual.Generator, Is.SameAs(initial));
      Assert.That(actual.Generator.Errors, Is.Empty);
      Assert.That(actual.Image, Is.EqualTo(expected));
      Assert.That(actual.Generator.LayoutOutliningTrialCountForTesting, Is.Zero);
    });
  }

  private static IEnumerable<TestCaseData> Dialects() {
    foreach (var dialect in Enum.GetValues<Dialect>()) {
      yield return new TestCaseData(dialect, false);
      yield return new TestCaseData(dialect, true);
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Compile_GivenAColdTerminalArm_ThenBothPathsRetainTheirObservableOutput(bool optimize) {
    const string source = """
      $CPU 80486
      $OPTIMIZE SPEED
      DECLARE SUB Probe FASTCALL (BYVAL n%)
      Probe 0
      Probe 1
      PRINT "done"
      END

      SUB Probe FASTCALL (BYVAL n%) NOINLINE
        IF n% = 0 THEN
          PRINT "cold"
          PRINT "path"
          PRINT "taken"
          EXIT SUB
        END IF
      END SUB
      """;
    CodeGenerator Fresh() => Create(source, Dialect.Pb36, optimize);
    var actual = CodeGenerator.CompileLayoutAwareDos(Fresh(), Fresh);
    Assert.That(actual.Generator.Errors, Is.Empty, "codegen: " + string.Join("; ", actual.Generator.Errors));
    var result = Cpu8086.Run(actual.Image);
    Assert.Multiple(() => {
      Assert.That((result.Output, result.ExitCode), Is.EqualTo(("cold\r\npath\r\ntaken\r\ndone\r\n", 0)));
      if (optimize) {
        Assert.That(actual.Generator.LayoutOutliningTrialCountForTesting, Is.GreaterThan(0));
        Assert.That(actual.Generator.BackendGeneratedRoutedNames, Has.Some.StartsWith("Probe__cold_"),
          "the final artifact must retain the outlined region, not merely attempt it");
        Assert.That(actual.Generator.GetLayoutSpanForTesting("Probe") is { } span
          && span.FitsEveryPhase(16), Is.True, "measure the final caller, after relaxation");
      } else {
        Assert.That(actual.Generator.LayoutOutliningTrialCountForTesting, Is.Zero);
        Assert.That(actual.Generator.BackendGeneratedRoutedNames, Has.None.StartsWith("Probe__cold_"));
      }
    });
  }
}
