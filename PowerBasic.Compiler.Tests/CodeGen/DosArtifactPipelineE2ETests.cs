using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Emit.Omf;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// End-to-end artifact gate for the mandatory multi-stage DOS path. These tests start at BASIC
/// source, require the x86-16 backend to own every emitted body, serialize the requested artifact,
/// consume it again, and execute the resulting DOS program where applicable.
/// </summary>
[TestFixture]
public sealed class DosArtifactPipelineE2ETests {

  private static SemanticModel Bind(string source, string file = "T.BAS") {
    var model = Binder.Bind(
      Parser.Parse(Lexer.Tokenize(source, file, Dialect.Pb36), file, Dialect.Pb36),
      Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  [Test]
  public void Program_GivenSameIrPipeline_WhenEmittedAsExeAndCom_ThenBothExecuteIdentically() {
    const string source = "END 7";

    var exeGen = new CodeGenerator(Bind(source)) { Optimize = true, Container = DosContainer.Exe };
    var exe = exeGen.EmitExecutable();
    var comGen = new CodeGenerator(Bind(source)) { Optimize = true };
    var com = comGen.EmitCom();

    Assert.Multiple(() => {
      Assert.That(exeGen.Errors, Is.Empty, string.Join("; ", exeGen.Errors));
      Assert.That(comGen.Errors, Is.Empty, string.Join("; ", comGen.Errors));
      Assert.That(exeGen.BackendDeclines, Is.Empty);
      Assert.That(comGen.BackendDeclines, Is.Empty);
      Assert.That(exeGen.BackendRoutedNames, Does.Contain("main"));
      Assert.That(comGen.BackendRoutedNames, Does.Contain("main"));
      Assert.That(exe.Take(2), Is.EqualTo(new byte[] { (byte)'M', (byte)'Z' }));
      Assert.That(com.Take(2), Is.Not.EqualTo(new byte[] { (byte)'M', (byte)'Z' }));
    });

    var exeRun = Cpu8086.Run(exe);
    var comRun = Cpu8086.Run(com);
    Assert.Multiple(() => {
      Assert.That(exeRun.ExitCode, Is.EqualTo(7));
      Assert.That(comRun.ExitCode, Is.EqualTo(7));
      Assert.That((comRun.Output, comRun.ExitCode), Is.EqualTo((exeRun.Output, exeRun.ExitCode)));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Program_GivenTrainingOutput_ThenDosWritesCountsWithoutChangingExecution(bool com) {
    const string source = "FOR i% = 1 TO 3\nPRINT i%\nNEXT i%\nEND 7";
    var baseline = new CodeGenerator(Bind(source)) { Optimize = false, Container = DosContainer.Exe };
    var trainer = new CodeGenerator(Bind(source)) {
      Optimize = false, Container = DosContainer.Exe, ProfileOutput = "TRAIN.RAW",
    };
    var plain = Cpu8086.Run(com ? baseline.EmitCom() : baseline.EmitExecutable());
    var image = com ? trainer.EmitCom() : trainer.EmitExecutable();
    Assert.That(trainer.Errors, Is.Empty, string.Join("; ", trainer.Errors));
    var trained = Cpu8086.Run(image);
    Assert.Multiple(() => {
      Assert.That(trained.Output, Is.EqualTo(plain.Output));
      Assert.That(trained.ExitCode, Is.EqualTo(plain.ExitCode));
      Assert.That(trained.FileBytes("TRAIN.RAW"), Is.Not.Null);
    });
    using var stream = new MemoryStream(trained.FileBytes("TRAIN.RAW")!);
    var profile = IrNativeProfile.Load(stream);
    Assert.Multiple(() => {
      Assert.That(profile.BlockCounts[new("main", 0)], Is.EqualTo(1UL));
      Assert.That(profile.EdgeCounts.Values, Has.Some.GreaterThan(0UL));
      Assert.That(profile.CallCounts.Values, Has.Some.GreaterThan(0UL));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Program_GivenTimerSamples_ThenDosRestoresVectorsAndWritesOnlyBlockCounts(bool com) {
    const string source = "FOR i% = 1 TO 100\nNEXT i%\nPRINT i%\nEND 7";
    var baseline = new CodeGenerator(Bind(source)) { Optimize = false, Container = DosContainer.Exe };
    var trainer = new CodeGenerator(Bind(source)) {
      Optimize = false, Container = DosContainer.Exe, ProfileOutput = "SAMPLE.RAW", SampleProfile = true,
    };
    var plain = Cpu8086.Run(com ? baseline.EmitCom() : baseline.EmitExecutable());
    var image = com ? trainer.EmitCom() : trainer.EmitExecutable();
    Assert.That(trainer.Errors, Is.Empty, string.Join("; ", trainer.Errors));
    var trained = Cpu8086.Run(image, timerSampleInterval: 17);
    Assert.Multiple(() => {
      Assert.That(trained.Output, Is.EqualTo(plain.Output));
      Assert.That(trained.ExitCode, Is.EqualTo(plain.ExitCode));
      Assert.That(trained.TimerVectorsRestored, Is.True);
      Assert.That(trained.FileBytes("SAMPLE.RAW"), Is.Not.Null);
    });
    using var stream = new MemoryStream(trained.FileBytes("SAMPLE.RAW")!);
    var profile = IrNativeProfile.Load(stream);
    Assert.Multiple(() => {
      Assert.That(profile.BlockCounts.Values, Has.Some.GreaterThan(0UL));
      Assert.That(profile.EdgeCounts, Is.Empty);
      Assert.That(profile.CallCounts, Is.Empty);
    });
  }

  [Test]
  public void Unit_GivenPbuObjAndLibSerializations_ThenEveryArtifactLinksBackIntoARunningProgram() {
    const string unitSource = """
      $COMPILE UNIT
      FUNCTION AddOne%(BYVAL n%)
        AddOne% = n% + 1
      END FUNCTION
      """;
    var unitGen = new CodeGenerator(Bind(unitSource, "ADDONE.BAS")) { Optimize = true };
    var compiled = unitGen.EmitUnit("ADDONE");
    Assert.Multiple(() => {
      Assert.That(unitGen.Errors, Is.Empty, string.Join("; ", unitGen.Errors));
      Assert.That(unitGen.BackendDeclines.Where(d => !d.Name.Equals("main", StringComparison.OrdinalIgnoreCase)), Is.Empty,
        "UNIT has no module body; only real procedure declines matter");
      Assert.That(unitGen.BackendRoutedNames, Does.Contain("AddOne"));
      Assert.That(compiled.Code, Is.Not.Empty);
    });

    using var pbuStream = new MemoryStream();
    compiled.Write(pbuStream);
    var pbuBytes = pbuStream.ToArray();
    pbuStream.Position = 0;
    var pbu = PbuFile.Read(pbuStream);

    var objBytes = OmfWriter.WriteObject(compiled);
    var obj = OmfToPbu.Convert(OmfReader.ReadObject(objBytes));

    var libBytes = OmfLibraryWriter.WriteLibrary([compiled]);
    var pbl = new PblFile();
    foreach (var module in OmfReader.ReadLibrary(libBytes))
      pbl.Units.Add(OmfToPbu.Convert(module));

    Assert.Multiple(() => {
      Assert.That(pbuBytes, Is.Not.Empty);
      Assert.That(pbu.Exports.Select(e => e.Name), Does.Contain("AddOne"));
      Assert.That(objBytes, Is.Not.Empty);
      Assert.That(obj.Exports.Select(e => e.Name), Does.Contain("AddOne"));
      Assert.That(libBytes, Is.Not.Empty);
      Assert.That(pbl.Units.SelectMany(u => u.Exports).Select(e => e.Name), Does.Contain("AddOne"));
    });

    Assert.That(RunMain([pbu], []).Trim(), Is.EqualTo("42"), "serialized PBU must link and execute");
    Assert.That(RunMain([obj], []).Trim(), Is.EqualTo("42"), "OMF OBJ must round-trip, link and execute");
    Assert.That(RunMain([], [pbl]).Trim(), Is.EqualTo("42"), "OMF LIB must be searched, linked and execute");
  }

  private static string RunMain(IReadOnlyList<PbuFile> units, IReadOnlyList<PblFile> libraries) {
    const string source = """
      DECLARE FUNCTION AddOne%(BYVAL n%)
      PRINT AddOne%(41)
      END
      """;
    var generator = new CodeGenerator(Bind(source, "MAIN.BAS")) { Optimize = true };
    var exe = generator.EmitExecutable(units, libraries);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendDeclines, Is.Empty);
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    return Cpu8086.Run(exe).Output;
  }
}
