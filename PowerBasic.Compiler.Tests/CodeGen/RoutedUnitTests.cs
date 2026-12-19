using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// A <c>$COMPILE UNIT</c> compiled through the x86-16 back end, linked, and run.
///
/// Units were excluded from routing outright, alongside <c>_allowExternalCalls</c>. The reason did
/// not hold for procedures: a unit exports its procedures with the STACK convention - they are
  /// called from outside, so <c>IrModule.OwnsProcedureAbi</c> keeps
  /// <c>PrivateCallingConvention</c> from respecifying them - and that is exactly the ABI this back end
  /// emits. An imported callee retains its declared convention in the IR and at every call site.
///
/// The thing that matters is the artefact: a <c>.PBU</c> built through the IR path has to link
/// against a separately compiled main module and produce the program's output. Compiling is not the
/// test - the test is that the two halves still fit together.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class RoutedUnitTests {

  private const string _unit = """
    $COMPILE UNIT

    FUNCTION AddInts%(BYVAL a%, BYVAL b%)
      AddInts% = a% + b%
    END FUNCTION

    FUNCTION Poly%(BYVAL x%)
      Poly% = x% * x% + 3 * x% - 2
    END FUNCTION

    SUB Bump(x%)
      x% = x% + 7
    END SUB

    FUNCTION Greet$(name$)
      Greet$ = "HI " + name$ + "!"
    END FUNCTION
    """;

  private const string _main = """
    DECLARE FUNCTION AddInts%(BYVAL a%, BYVAL b%)
    DECLARE FUNCTION Poly%(BYVAL x%)
    DECLARE SUB Bump(x%)
    DECLARE FUNCTION Greet$(name$)

    PRINT AddInts%(2, 3)
    PRINT Poly%(5)
    n% = 35
    CALL Bump(n%)
    PRINT n%
    PRINT Greet$("UNIT")
    END
    """;

  private sealed class MemorySource(string text) : ISourceProvider {
    public bool TryReadSource(string name, string? includedFrom, out string sourceText, out string resolvedName) {
      sourceText = text;
      resolvedName = name;
      return true;
    }
  }

  private static SemanticModel Bind(string source, string file, Dialect dialect = Dialect.Pb35) {
    var model = Binder.Bind(Parser.Parse(Preprocessor.Expand(file, new MemorySource(source), dialect), file, dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static PbuFile CompileUnit(out IEnumerable<string> routedNames) {
    var generator = new CodeGenerator(Bind(_unit, "U.BAS")) { Optimize = true};
    var unit = generator.EmitUnit("MATHU");
    Assert.That(generator.Errors, Is.Empty, "unit codegen: " + string.Join("; ", generator.Errors));
    routedNames = generator.BackendRoutedNames.ToList();

    using var stream = new MemoryStream();
    unit.Write(stream);
    stream.Position = 0;
    return PbuFile.Read(stream);
  }

  private static string LinkAndRun(IReadOnlyList<PbuFile> units, IReadOnlyList<PblFile> libraries,
      bool optimize, out IReadOnlyList<string> routedNames) {
    var generator = new CodeGenerator(Bind(_main, "MAIN.BAS")) {
      Optimize = optimize,
    };
    var exe = generator.EmitExecutable(units, libraries);
    Assert.That(generator.Errors, Is.Empty, "link: " + string.Join("; ", generator.Errors));
    routedNames = generator.BackendRoutedNames.ToList();
    return Cpu8086.Run(exe).Output.Trim().Replace("\r\n", "|");
  }

  private static string LinkAndRun(PbuFile unit)
    => LinkAndRun([unit], [], optimize: true, out _);

  [Test]
  public void EmitUnit_GivenTheBackEnd_ThenItRoutesTheUnitsProcedures() {
    CompileUnit(out var names);

    Assert.That(names, Is.Not.Empty, "a unit's procedures are ordinary stack-ABI functions - they should route");
  }

  /// <summary>The artefact contract: a routed .PBU links and the program prints what it should.</summary>
  [Test]
  public void EmitUnit_GivenTheBackEnd_ThenTheLinkedProgramPrintsTheUnitsResults() {
    var routed = LinkAndRun(CompileUnit(out var names));

    Assert.That(names, Is.Not.Empty, "nothing routed, so this proves nothing");
    // AddInts(2, 3) = 5; Poly(5) = 25 + 15 - 2 = 38; Bump(35) = 42
    // PB pads a positive number with a leading sign space and a trailing one
    Assert.That(routed, Is.EqualTo("5 | 38 | 42 |HI UNIT!"));
  }

  [TestCase(false, false)]
  [TestCase(false, true)]
  [TestCase(true, false)]
  [TestCase(true, true)]
  public void EmitExecutable_GivenLinkedDefaultAbiProcedures_WhenBackEndEnabled_ThenMainRoutesAndPrintsTheUnitsResults(
      bool inLibrary, bool optimize) {
    var unit = CompileUnit(out _);
    var units = inLibrary ? Array.Empty<PbuFile>() : [unit];
    IReadOnlyList<PblFile> libraries = inLibrary ? [new PblFile { Units = { unit } }] : [];
    var routed = LinkAndRun(units, libraries, optimize, out var routedNames);

    Assert.Multiple(() => {
      Assert.That(routedNames, Does.Contain("main"),
        "a linked BASIC/PASCAL declaration has the same stack ABI as the routed call site");
      Assert.That(routed, Is.EqualTo("5 | 38 | 42 |HI UNIT!"));
    });
  }

  [TestCase(false, false)]
  [TestCase(false, true)]
  [TestCase(true, false)]
  [TestCase(true, true)]
  public void EmitExecutable_GivenPersistedLeafBody_WhenLinked_ThenOnlyOptimizedCallerInlinesIt(
      bool inLibrary, bool optimize) {
    const string unitSource = """
      $COMPILE UNIT
      FUNCTION Twice%(BYVAL x%)
        Twice% = x% + x%
      END FUNCTION
      """;
    const string mainSource = """
      DECLARE FUNCTION Twice%(BYVAL x%)
      PRINT Twice%(21)
      END
      """;
    var compiler = new CodeGenerator(Bind(unitSource, "LEAF.BAS")) { Optimize = false };
    var unit = compiler.EmitUnit("LEAF");
    Assert.That(compiler.Errors, Is.Empty);
    using var stream = new MemoryStream();
    if (inLibrary)
      new PblFile { Units = { unit } }.Write(stream);
    else
      unit.Write(stream);
    stream.Position = 0;
    var read = inLibrary ? PblFile.Read(stream).Units.Single() : PbuFile.Read(stream);
    Assert.That(IrUnitFile.IsIrUnit(read.LinkTimeIr), Is.True);

    var generator = new CodeGenerator(Bind(mainSource, "MAIN.BAS")) { Optimize = optimize };
    var exe = generator.EmitExecutable(inLibrary ? [] : [read],
      inLibrary ? [new PblFile { Units = { read } }] : []);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var calls = generator.BackendModuleForTesting!.FindFunction("main")!.AllInstructions.OfType<IrCall>();
    var hasNativeCall = calls.Any(call => call.Callee is IrFunction f
      && f.Name.Equals("Twice", StringComparison.OrdinalIgnoreCase));
    read.LinkTimeIr = [];
    var baseline = new CodeGenerator(Bind(mainSource, "MAIN.BAS")) { Optimize = optimize };
    var native = baseline.EmitExecutable(inLibrary ? [] : [read],
      inLibrary ? [new PblFile { Units = { read } }] : []);
    Assert.That(baseline.Errors, Is.Empty);
    Assert.Multiple(() => {
      Assert.That(hasNativeCall, Is.EqualTo(!optimize));
      Assert.That(Cpu8086.Run(exe).Output, Is.EqualTo(Cpu8086.Run(native).Output));
      Assert.That(Cpu8086.Run(exe).Output.Trim(), Is.EqualTo("42"));
    });
  }

  [Test]
  public void EmitExecutable_GivenStatefulUnit_WhenOptimized_ThenNativeStorageRemainsShared() {
    const string unitSource = """
      $COMPILE UNIT
      FUNCTION NextValue%()
        STATIC n%
        n% = n% + 1
        NextValue% = n%
      END FUNCTION
      """;
    const string mainSource = """
      DECLARE FUNCTION NextValue%()
      PRINT NextValue%()
      PRINT NextValue%()
      END
      """;
    var compiler = new CodeGenerator(Bind(unitSource, "STATE.BAS")) { Optimize = true };
    var unit = compiler.EmitUnit("STATE");
    Assert.That(compiler.Errors, Is.Empty, string.Join("; ", compiler.Errors));
    Assert.That(IrUnitFile.IsIrUnit(unit.LinkTimeIr), Is.True, "stateful unit must carry its complete graph");
    var generator = new CodeGenerator(Bind(mainSource, "MAIN.BAS")) { Optimize = true };
    var exe = generator.EmitExecutable([unit], []);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(exe).Output.Trim().Replace("\r\n", "|"), Is.EqualTo("1 | 2"));
  }

  [Test]
  public void EmitExecutable_GivenUnreadableSemanticSummary_WhenOptimized_ThenNativeCodeStillLinks() {
    var unit = CompileUnit(out _);
    unit.LinkTimeIr = "not an IR summary"u8.ToArray();
    Assert.That(LinkAndRun(unit), Is.EqualTo("5 | 38 | 42 |HI UNIT!"));
  }

  [TestCase(false, false)]
  [TestCase(false, true)]
  [TestCase(true, false)]
  [TestCase(true, true)]
  public void EmitExecutable_GivenTwoStatefulUnits_WhenLinked_ThenTheClosedGraphOwnsSeparateCells(
      bool inLibrary, bool optimize) {
    const string first = """
      $COMPILE UNIT
      DIM n AS SHARED INTEGER
      DIM unusedState AS SHARED INTEGER
      DECLARE FUNCTION BumpB%(BYVAL x%)
      FUNCTION BumpA%(BYVAL x%)
        n = n + x%
        BumpA% = n + BumpB%(x%)
      END FUNCTION
      FUNCTION Unused%()
        unusedState = unusedState + 1
        Unused% = unusedState
      END FUNCTION
      """;
    const string second = """
      $COMPILE UNIT
      DIM n AS SHARED INTEGER
      FUNCTION BumpB%(BYVAL x%)
        n = n + 2 * x%
        BumpB% = n
      END FUNCTION
      """;
    const string main = """
      DECLARE FUNCTION BumpA%(BYVAL x%)
      PRINT BumpA%(3)
      PRINT BumpA%(4)
      END
      """;
    var a = CompilePersistedUnit(first, "A");
    var b = CompilePersistedUnit(second, "B");
    var library = new PblFile { Units = { a, b } };
    var generator = new CodeGenerator(Bind(main, "MAIN.BAS")) { Optimize = optimize };
    var exe = generator.EmitExecutable(inLibrary ? [] : [a, b], inLibrary ? [library] : []);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var output = Cpu8086.Run(exe).Output;
    a.LinkTimeIr = b.LinkTimeIr = [];
    var native = new CodeGenerator(Bind(main, "MAIN.BAS")) { Optimize = false };
    var nativeExe = native.EmitExecutable(inLibrary ? [] : [a, b], inLibrary ? [library] : []);
    Assert.That(native.Errors, Is.Empty, string.Join("; ", native.Errors));
    Assert.Multiple(() => {
      Assert.That(generator.BackendModuleForTesting!.OwnsProcedureAbi, Is.EqualTo(optimize));
      Assert.That(output, Is.EqualTo(Cpu8086.Run(nativeExe).Output));
      Assert.That(output.Trim().Replace("\r\n", "|"), Is.EqualTo("9 | 21"));
    });
    if (optimize) {
      var module = generator.BackendModuleForTesting!;
      Assert.That(module.Functions.Any(function => function.Name.Equals("Unused", StringComparison.OrdinalIgnoreCase)), Is.False);
      Assert.That(module.Globals.Any(global => global.Name.Contains("unusedState", StringComparison.OrdinalIgnoreCase)), Is.False);
    }
  }

  [Test]
  public void EmitExecutable_GivenClosedSpeedLink_ThenAUnitProcedureMayUseThePrivateRegisterAbi() {
    const string unitSource = """
      $COMPILE UNIT
      FUNCTION StepValue%(BYVAL x%) NOINLINE
        StepValue% = x%
      END FUNCTION
      """;
    const string mainSource = """
      DECLARE FUNCTION StepValue%(BYVAL x%)
      PRINT StepValue%(3)
      PRINT StepValue%(4)
      END
      """;
    var unit = CompilePersistedUnit(unitSource, "STEP", Dialect.Pb36);
    var compiler = new CodeGenerator(Bind(mainSource, "MAIN.BAS", Dialect.Pb36)) {
      Optimize = true, OptimizeSpeed = true,
    };
    var image = compiler.EmitExecutable([unit], []);
    Assert.That(compiler.Errors, Is.Empty, string.Join("; ", compiler.Errors));
    var function = compiler.BackendModuleForTesting!.Functions.Single(f =>
      f.Name.Equals("StepValue", StringComparison.OrdinalIgnoreCase));
    Assert.Multiple(() => {
      Assert.That(compiler.BackendModuleForTesting!.OwnsProcedureAbi, Is.True);
      Assert.That(function.Convention, Is.EqualTo(IrCallConvention.WatcallFpc));
      Assert.That(Cpu8086.Run(image).Output.Trim().Replace("\r\n", "|"), Is.EqualTo("3 | 4"));
      Assert.That(unit.Exports.Single().Name, Is.EqualTo("StepValue").IgnoreCase);
    });
  }

  private static PbuFile CompilePersistedUnit(string source, string name, Dialect dialect = Dialect.Pb35) {
    var compiler = new CodeGenerator(Bind(source, name + ".BAS", dialect)) { Optimize = false };
    var unit = compiler.EmitUnit(name);
    Assert.That(compiler.Errors, Is.Empty, string.Join("; ", compiler.Errors));
    using var stream = new MemoryStream();
    unit.Write(stream);
    stream.Position = 0;
    return PbuFile.Read(stream);
  }

  /// <summary>Every procedure stays exported: routing must not change what the unit offers.</summary>
  [Test]
  public void EmitUnit_GivenTheBackEnd_ThenEveryProcedureIsExported() {
    var routed = CompileUnit(out _);

    Assert.That(routed.Exports.Select(e => e.Name.ToUpperInvariant()).Order(),
      Is.EqualTo(new[] { "ADDINTS", "BUMP", "GREET", "POLY" }));
  }
}
