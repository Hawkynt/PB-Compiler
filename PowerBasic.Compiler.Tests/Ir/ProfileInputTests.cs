using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ProfileInputTests {

  [TestCase(IrBackendTarget.C, true)]
  [TestCase(IrBackendTarget.C, false)]
  [TestCase(IrBackendTarget.X86_16, true)]
  [TestCase(IrBackendTarget.X64, true)]
  [TestCase(IrBackendTarget.Mos6502, false)]
  public void Compile_GivenProfile_ThenModuleRetainsIt(IrBackendTarget target, bool optimize) {
    const string source = "PRINT 42";
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    var profile = new IrProfile();
    profile.AddBlockCount("main", 0, 42);

    var compiled = IrBackendModule.TryCompile(model, new IrBackendOptions {
      Target = target, Optimize = optimize, Profile = profile,
    }, out var declined);

    Assert.That(compiled, Is.Not.Null, declined);
    Assert.That(compiled!.Module.Profile, Is.SameAs(profile));
    Assert.That(profile.BlockCounts[new("main", 0)], Is.EqualTo(42UL));
  }

  [TestCase("--emit-c", "--optimize")]
  [TestCase("--emit-llvm", "--no-optimize")]
  public void Cli_GivenEmptyProfile_ThenOutputMatchesUnprofiledBuild(string emitter, string optimization) {
    var directory = Directory.CreateTempSubdirectory("pbc-profile-");
    try {
      var source = Path.Combine(directory.FullName, "T.BAS");
      var profile = Path.Combine(directory.FullName, "profile.json");
      File.WriteAllText(source, "PRINT 42");
      using (var stream = File.Create(profile))
        new IrProfile().Save(stream);
      using var baseline = new StringWriter();
      using var actual = new StringWriter();
      using var errors = new StringWriter();

      Assert.That(Driver.Run([emitter, optimization, source], baseline, errors), Is.Zero, errors.ToString());
      Assert.That(Driver.Run([emitter, optimization, "--profile-use", profile, source], actual, errors),
        Is.Zero, errors.ToString());
      Assert.That(actual.ToString(), Is.EqualTo(baseline.ToString()));
    } finally {
      directory.Delete(recursive: true);
    }
  }

  [TestCase("missing")]
  [TestCase("malformed")]
  [TestCase("duplicate")]
  [TestCase("no-path")]
  [TestCase("dump")]
  public void Cli_GivenInvalidProfileRequest_ThenCompilationFails(string kind) {
    var directory = Directory.CreateTempSubdirectory("pbc-profile-");
    try {
      var source = Path.Combine(directory.FullName, "T.BAS");
      var profile = Path.Combine(directory.FullName, "profile.json");
      File.WriteAllText(source, "PRINT 42");
      if (kind == "malformed")
        File.WriteAllText(profile, "not json");
      string[] args = kind switch {
        "duplicate" => ["--emit-c", "--profile-use", profile, "--profile-use", profile, source],
        "no-path" => ["--emit-c", source, "--profile-use"],
        "dump" => ["--dump-ast", "--profile-use", profile, source],
        _ => ["--emit-c", "--profile-use", profile, source],
      };
      using var errors = new StringWriter();

      Assert.That(Driver.Run(args, TextWriter.Null, errors), Is.Not.Zero);
      Assert.That(errors.ToString(), Does.Contain("profile"));
    } finally {
      directory.Delete(recursive: true);
    }
  }
}
