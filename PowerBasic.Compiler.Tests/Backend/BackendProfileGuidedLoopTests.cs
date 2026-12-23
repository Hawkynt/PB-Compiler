using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendProfileGuidedLoopTests {

  private static SemanticModel Bind(string source, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static IrProfile TrainingProfile(string source, Dialect dialect) {
    var module = IrLowering.TryLowerModule(Bind(source, dialect), out var why);
    Assert.That(module, Is.Not.Null, why);
    var main = module!.FindFunction("main")!;
    // the loop the source wrote; under pb36 a loop to a run-time limit also has an "edge." copy for
    // a limit at its counter's range end, which the profile does not describe
    var loop = IrLoopAnalysis.Build(main, IrDominators.Build(main)).Loops
      .Single(l => !l.Header.Label.StartsWith("edge.", StringComparison.Ordinal));
    var profile = new IrProfile();
    // Deliberately inaccurate: the optimizer must not make assumptions about runtime bounds.
    profile.RecordLoopTrips(loop.Header, 3, 95);
    profile.RecordLoopTrips(loop.Header, 200, 5);
    using var stream = new MemoryStream();
    profile.Save(stream);
    stream.Position = 0;
    return IrProfile.Load(stream);
  }

  [Test]
  [Category("Slow")]
  public void Compile_GivenPersistedTripProfile_ThenOutputMatchesUnprofiledCompilerInEveryDialect(
      [Values] Dialect dialect, [Values] bool optimize) {
    const string source = """
      10 N% = 6
      20 A% = 0
      30 FOR I% = 1 TO N%
      40 A% = A% + I%
      50 NEXT I%
      60 PRINT A% * 2; I%
      70 END
      """;
    var profile = TrainingProfile(source, dialect);
    var baseline = new CodeGenerator(Bind(source, dialect)) { Optimize = optimize };
    var profiled = new CodeGenerator(Bind(source, dialect)) { Optimize = optimize, Profile = profile };
    var expected = Cpu8086.Run(baseline.EmitExecutable());
    var actual = Cpu8086.Run(profiled.EmitExecutable());
    Assert.Multiple(() => {
      Assert.That(baseline.Errors, Is.Empty, string.Join("; ", baseline.Errors));
      Assert.That(profiled.Errors, Is.Empty, string.Join("; ", profiled.Errors));
      Assert.That(profiled.BackendRoutedNames, Does.Contain("main"));
      Assert.That(profiled.BackendModuleForTesting?.Profile, Is.SameAs(profile));
      Assert.That(actual.ExitCode, Is.EqualTo(expected.ExitCode));
      Assert.That(actual.Output, Is.EqualTo(expected.Output));
    });
  }
}
