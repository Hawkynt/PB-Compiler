using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Backend.Mos6502;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Backend.X86Native;
using PowerBasic.Compiler.Emit.Elf;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Cli;

/// <summary>Command-line front end for the PowerBASIC 3.5 compiler.</summary>
public static class Driver {

  /// <summary>
  /// The stack the compiler runs on, the same on every host (1 MiB on Windows, 8 MiB on Linux by
  /// default). Recursive passes move on to a fresh stack when the current one runs low, so this is
  /// not what lets deep programs compile; a big one only means ordinary programs never need to. It is
  /// address space reserved, not memory committed.
  /// </summary>
  public const int CompilerStackBytes = 64 * 1024 * 1024;

  /// <summary><see cref="Run"/> on a thread of its own with <see cref="CompilerStackBytes"/> of stack, the same on every host.</summary>
  public static int RunOnCompilerStack(string[] args, TextWriter stdout, TextWriter stderr) {
    var exit = 1;
    var compiler = new Thread(() => exit = Run(args, stdout, stderr), CompilerStackBytes) { Name = "pbc" };
    compiler.Start();
    compiler.Join();
    return exit;
  }

  public static int Run(string[] args, TextWriter stdout, TextWriter stderr) {
    if (args.Length == 0 || args is ["-h" or "--help" or "/?"]) {
      PrintUsage(stdout);
      return args.Length == 0 ? 1 : 0;
    }

    if (args[0].Equals("lib", StringComparison.OrdinalIgnoreCase))
      return RunLib(args[1..], stdout, stderr);

    string? source = null;
    string? output = null;
    string? profilePath = null;
    string? profileOutput = null;
    var sampleProfile = false;
    var includePaths = new List<string>();
    var linkPaths = new List<string>();
    var dumpStage = "";
    var listing = false;
    var segmentEach = false;
    string? sampleMap = null;
    string? sampleUse = null;
    string? sampleLauncher = null;
    var dialect = Dialect.Pb35;
    var checkBounds = false;
    var checkNumeric = false;
    var checkOverflow = false;
    var checkStack = false;
    var optimizeSpeed = false;
    var parallelLoops = false;
    var gpuOffload = false;
    bool? optimize = null; // null = dialect default (on for pb36); --optimize/--no-optimize override
    var platform = Platform.X86_16;

    for (var i = 0; i < args.Length; ++i)
      switch (args[i]) {
        case "-O" or "-o" or "--output" when i + 1 < args.Length:
          output = args[++i];
          break;
        case "-I" or "--include" when i + 1 < args.Length:
          includePaths.Add(args[++i]);
          break;
        case "-L" or "--linkdir" when i + 1 < args.Length:
          linkPaths.Add(args[++i]);
          break;
        case "--platform" when i + 1 < args.Length: {
          var name = args[++i];
          if (!TryParsePlatform(name, out platform)) {
            stderr.WriteLine($"pbc: unknown platform '{name}' (use x86-16|x86-32|x64|freebsd-x86-32|freebsd-x64|netbsd-x86-32|netbsd-x64|6502|vic20|apple2|atari8)");
            return 1;
          }
          break;
        }
        case "--dialect" when i + 1 < args.Length: {
          var name = args[++i];
          if (!DialectFacts.TryParse(name, out dialect)) {
            stderr.WriteLine($"pbc: unknown dialect '{name}' (use tb10|tb11|pb20|..|pb36|qb10|..|qb45|pds70|pds71)");
            return 1;
          }
          break;
        }
        case "-G386":
          break; // accepted for PBC.EXE compatibility; 386 codegen is driven by $CPU
        case "-EB":
          checkBounds = true;
          break;
        case "-EN":
          checkNumeric = true;
          break;
        case "-EO":
          checkOverflow = true;
          break;
        case "-ES":
          checkStack = true;
          break;
        case "-OZF":
          optimizeSpeed = true;
          break;
        case "--optimize":
          optimize = true; // enable the (dialect-agnostic) optimizer for any dialect
          break;
        case "--no-optimize":
          optimize = false; // the pb35-faithful escape hatch, even for pb36
          break;
        case "--profile-generate" or "--profile-sample":
          if (profileOutput is not null || i + 1 >= args.Length || args[i + 1].StartsWith('-')
              || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].Contains('\0')) {
            stderr.WriteLine("pbc: profile collection requires exactly one profile file");
            return 1;
          }
          sampleProfile = args[i] == "--profile-sample";
          profileOutput = args[++i];
          break;
        case "--profile-use":
          if (profilePath is not null || i + 1 >= args.Length || args[i + 1].StartsWith('-')
              || string.IsNullOrWhiteSpace(args[i + 1])) {
            stderr.WriteLine("pbc: --profile-use requires exactly one profile file");
            return 1;
          }
          profilePath = args[++i];
          break;
        case "--gpu-offload":
          gpuOffload = true;
          break;
        case "--parallel-loops":
          parallelLoops = true;
          break;
        case "--x-backend" or "--x-backend-strict" or "--no-x-backend":
          stderr.WriteLine($"pbc: {args[i]} was removed; the IR/native backend is mandatory");
          return 1;
        case "--dump-tokens" or "--dump-ast" or "--dump-bind" or "--emit-llvm" or "--emit-c" or "--emit-obj" or "--emit-com" or "--emit-lib" or "--emit-basic":
          dumpStage = args[i];
          break;
        case "--sample-map" or "--sample-use" or "--sample-launcher": {
          var option = args[i];
          if (i + 1 >= args.Length || args[i + 1].StartsWith('-')) {
            stderr.WriteLine($"pbc: {option} requires a file path");
            return 1;
          }
          if (option == "--sample-map")
            sampleMap = args[++i];
          else if (option == "--sample-use")
            sampleUse = args[++i];
          else
            sampleLauncher = args[++i];
          break;
        }
        case "--list":
          listing = true;
          break;
        case "--segment-each":
          segmentEach = true;
          break;
        case "--version":
          stdout.WriteLine($"pbc {Version}");
          return 0;
        case ['-', ..] when args[i] is not "-": // unknown switches are tolerated like PBC.EXE's
          break;
        default:
          if (source != null) {
            stderr.WriteLine($"pbc: more than one source file ('{source}', '{args[i]}')");
            return 1;
          }
          source = args[i];
          break;
      }

    if (source == null) {
      stderr.WriteLine("pbc: no source file");
      return 1;
    }
    if (!File.Exists(source)) {
      stderr.WriteLine($"pbc: source file '{source}' not found");
      return 1;
    }
    if (gpuOffload && dumpStage is not ("--emit-c" or "--emit-llvm")) {
      stderr.WriteLine("pbc: --gpu-offload is only available with --emit-c or --emit-llvm");
      return 1;
    }
    if (parallelLoops && dumpStage is not ("--emit-c" or "--emit-llvm")) {
      stderr.WriteLine("pbc: --parallel-loops is only available with --emit-c or --emit-llvm");
      return 1;
    }

    if (profileOutput is not null && (profilePath is not null || optimize == true || optimizeSpeed
        || dumpStage is not ("" or "--emit-com") || (dumpStage == "--emit-com" && platform != Platform.X86_16))) {
      stderr.WriteLine("pbc: --profile-generate requires a native executable without optimization or profile input");
      return 1;
    }

    if (sampleProfile && platform != Platform.X86_16) {
      stderr.WriteLine("pbc: --profile-sample is only available for DOS executables");
      return 1;
    }
    if (profileOutput is not null && platform == Platform.Mos6502
        && !Mos6502Compiler.IsProfileFileName(profileOutput)) {
      stderr.WriteLine("pbc: --profile-generate expects a 1–16 character C64 disk file name");
      return 1;
    }

    if (profileOutput is not null && platform == Platform.X86_16
        && !CodeGenerator.IsDosProfilePath(profileOutput)) {
      stderr.WriteLine("pbc: --profile-generate expects an ASCII DOS path");
      return 1;
    }

    IrProfile? profile = null;
    if (profilePath is not null) {
      if (dumpStage is "--dump-tokens" or "--dump-ast" or "--dump-bind" or "--emit-basic") {
        stderr.WriteLine("pbc: --profile-use requires IR compilation");
        return 1;
      }
      try {
        using var stream = File.OpenRead(profilePath);
        profile = IrNativeProfile.LoadAny(stream);
      } catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
        stderr.WriteLine($"pbc: --profile-use '{profilePath}': {e.Message}");
        return 1;
      }
    }

    if (segmentEach && !listing) {
      stderr.WriteLine("pbc: --segment-each is a size probe and needs --list");
      return 1;
    }

    if (sampleLauncher is not null && sampleMap is null) {
      stderr.WriteLine("pbc: --sample-launcher requires --sample-map");
      return 1;
    }
    var samples = sampleMap is not null || sampleUse is not null;
    if (samples && (sampleMap is not null && sampleUse is not null
        || platform != Platform.X86_16 || dumpStage != "" || listing)) {
      stderr.WriteLine("pbc: sample options are mutually exclusive and require DOS MZ executable output");
      return 1;
    }

    var sourceDir = Path.GetDirectoryName(Path.GetFullPath(source))!;
    var provider = new SearchPathSourceProvider([sourceDir, .. includePaths]);

    try {
      var tokens = Preprocessor.Expand(source, provider, dialect);

      if (dumpStage == "--dump-tokens") {
        foreach (var token in tokens)
          stdout.WriteLine(token);
        return 0;
      }

      var unit = Parser.Parse(tokens, source, dialect);
      if (dumpStage == "--dump-ast") {
        stdout.WriteLine($"{unit.Statements.Count} top-level statements");
        return 0;
      }

      var runtimeChecks = new RuntimeChecks(checkBounds, checkNumeric, checkOverflow, checkStack);
      SemanticModel Bind(Syntax.Ast.CompilationUnit parsed) {
        var bound = Binder.Bind(parsed, dialect);
        bound.DefaultRuntimeChecks = runtimeChecks;    // -EB/-EN/-EO/-ES; $ERROR in the source overrides
        return bound;
      }

      var model = Bind(unit);
      foreach (var warning in model.Warnings)
        stderr.WriteLine($"warning: {warning}");
      if (!model.Success) {
        foreach (var error in model.Errors)
          stderr.WriteLine($"error: {error}");
        return 1;
      }
      if (dumpStage == "--dump-bind") {
        stdout.WriteLine($"{model.Procedures.Count} procedures, {model.ModuleVariables.Count} module variables, {model.Equates.Count} equates");
        return 0;
      }

      if (dumpStage == "--emit-basic") {
        // back-emitter: turn the program back into PB 3.5-compatible PowerBASIC - declarations and
        // signatures from the surface unit, executable bodies (with the binder's pb36->pb35 lowering)
        // from the bound model. When the optimizer is in effect (its dialect default, unless
        // --no-optimize), run the AST-level passes whose effect is visible at the source level: the
        // statement pruner (dead-code / DEF SEG) mutates the tree, and pure-function folding produces
        // a call->constant map the back-emitter substitutes, so the output shows what the optimizer yields.
        Dictionary<Syntax.Ast.CallOrIndexExpr, Semantics.ConstantValue>? folds = null;
        if (optimize ?? (dialect == Dialect.Pb36)) {
          CodeGen.OptPruner.Prune(model);
          folds = CodeGen.OptPureFold.Analyze(model);
        }
        var basic = Emit.PowerBasic35Emitter.Render(model, unit, folds);
        if (output != null) {
          File.WriteAllText(output, basic, System.Text.Encoding.Latin1);   // DOS text: one byte per character, as it was read
          stdout.WriteLine($"{Path.GetFileName(output)}: {basic.Length} bytes of PowerBASIC");
        } else {
          stdout.Write(basic);
        }
        return 0;
      }

      if (profileOutput is not null && (IsUnitCompile(model)
          || (platform != Platform.X86_16 && IsComCompile(model))
          || (platform == Platform.X86_16 && model.MetaStatements.Any(meta => meta.Command == "LINK"
            || (meta.Command == "COMPILE" && meta.Arguments is [{ } target, ..]
              && target.Text.Equals("CHAIN", StringComparison.OrdinalIgnoreCase)))))) {
        stderr.WriteLine("pbc: --profile-generate requires a supported standalone executable");
        return 1;
      }

      if (profile is not null && platform != Platform.X86_16
          && dumpStage is not ("--emit-llvm" or "--emit-c")
          && (IsUnitCompile(model) || (platform == Platform.Mos6502 && dumpStage is "--emit-obj" or "--emit-lib"))) {
        stderr.WriteLine("pbc: --profile-use is not supported for unoptimized IR unit output");
        return 1;
      }

      if (dumpStage is "--emit-llvm" or "--emit-c") {
        var emittedC = dumpStage == "--emit-c";
        if (!TryEmitHostedSource(model, emittedC, optimize, optimizeSpeed, parallelLoops, gpuOffload, profile, dumpStage, stderr, out var text))
          return 1;
        if (output != null) {
          File.WriteAllText(output, text);
          stdout.WriteLine($"{Path.GetFileName(output)}: {text.Length} bytes of {(emittedC ? "C" : "LLVM IR")}");
        } else {
          stdout.Write(text);
        }
        return 0;
      }

      switch (platform) {
        case Platform.X86_32:
          return BuildNative(model, source, X86Machine.I386, dumpStage, output, optimize, optimizeSpeed, profile, profileOutput, [.. linkPaths, sourceDir], stdout, stderr);
        case Platform.X64:
          return BuildNative(model, source, X86Machine.Amd64, dumpStage, output, optimize, optimizeSpeed, profile, profileOutput, [.. linkPaths, sourceDir], stdout, stderr);
        case Platform.FreeBsdX86_32:
          return BuildNative(model, source, X86Machine.I386, dumpStage, output, optimize, optimizeSpeed, profile, profileOutput, [.. linkPaths, sourceDir], stdout, stderr, X86OperatingSystem.FreeBsd);
        case Platform.FreeBsdX64:
          return BuildNative(model, source, X86Machine.Amd64, dumpStage, output, optimize, optimizeSpeed, profile, profileOutput, [.. linkPaths, sourceDir], stdout, stderr, X86OperatingSystem.FreeBsd);
        case Platform.NetBsdX86_32:
          return BuildNative(model, source, X86Machine.I386, dumpStage, output, optimize, optimizeSpeed, profile, profileOutput, [.. linkPaths, sourceDir], stdout, stderr, X86OperatingSystem.NetBsd);
        case Platform.NetBsdX64:
          return BuildNative(model, source, X86Machine.Amd64, dumpStage, output, optimize, optimizeSpeed, profile, profileOutput, [.. linkPaths, sourceDir], stdout, stderr, X86OperatingSystem.NetBsd);
        case Platform.Mos6502:
        case Platform.Vic20:
        case Platform.AppleII:
        case Platform.Atari8:
          return Build6502(model, source, Machine6502(platform), dumpStage, output, optimize, optimizeSpeed,
            profile, profileOutput, [.. linkPaths, sourceDir], stdout, stderr);
      }

      if (dumpStage == "--emit-lib") {
        stderr.WriteLine("pbc: --emit-lib builds a hosted archive; a DOS library is 'pbc lib build <out.PBL|out.LIB> <unit.PBU>...'");
        return 1;
      }

      if (samples && (IsUnitCompile(model) || IsComCompile(model)
          || model.MetaStatements.Any(m => m.Command == "COMPILE"
            && m.Arguments is [{ } target, ..] && target.Text.Equals("CHAIN", StringComparison.OrdinalIgnoreCase)))) {
        stderr.WriteLine("pbc: sample options require DOS MZ executable output");
        return 1;
      }

      DosSampleCapture? postLinkSamples = null;
      if (sampleUse is not null) {
        using var stream = File.OpenRead(sampleUse);
        postLinkSamples = DosSampleCapture.Read(stream);
      }

      CodeGenerator CreateGenerator(SemanticModel bound) {
        var result = new CodeGenerator(bound) {
          OptimizeSpeed = optimizeSpeed,
          Profile = profile,
          ProfileOutput = profileOutput,
          SampleProfile = sampleProfile,
          PostLinkSamples = postLinkSamples,
          CapturePostLinkSamples = sampleMap is not null,
          MeasureProcedures = listing,
          SegmentEach = segmentEach,
        };
        if (optimize is { } opt)
          result.Optimize = opt;
        return result;
      }

      var generator = CreateGenerator(model);
      byte[] EmitStandalone(bool emitCom) {
        var result = CodeGenerator.CompileLayoutAwareDos(generator,
          () => CreateGenerator(Bind(Parser.Parse(tokens, source, dialect))), emitCom);
        generator = result.Generator;
        return result.Image;
      }

      if (dumpStage == "--emit-com") {
        if (model.MetaStatements.Any(m => m.Command == "LINK")) {
          stderr.WriteLine("error: COM output cannot use $LINK; DOS COM has no relocation table (use EXE)");
          return 1;
        }
        var com = EmitStandalone(true);
        if (generator.Errors.Count > 0) {
          foreach (var error in generator.Errors)
            stderr.WriteLine($"error: {error}");
          return 1;
        }
        output ??= Path.ChangeExtension(source, ".COM");
        File.WriteAllBytes(output, com);
        stdout.WriteLine($"{Path.GetFileName(output)}: {com.Length} bytes");
        return 0;
      }

      if (dumpStage == "--emit-obj") {
        var unitName = Path.GetFileNameWithoutExtension(source).ToUpperInvariant();
        var compiledUnit = generator.EmitUnit(unitName);
        if (generator.Errors.Count > 0) {
          foreach (var error in generator.Errors)
            stderr.WriteLine($"error: {error}");
          return 1;
        }
        var obj = Emit.Omf.OmfWriter.WriteObject(compiledUnit);
        output ??= Path.ChangeExtension(source, ".OBJ");
        File.WriteAllBytes(output, obj);
        stdout.WriteLine($"{Path.GetFileName(output)}: {obj.Length} bytes");
        return 0;
      }

      if (listing) {
        PbuFile? listedUnit = null;
        if (segmentEach && IsUnitCompile(model)) {
          stderr.WriteLine("error: --segment-each: a unit is one segment; a program with more than one code segment needs $COMPILE EXE");
          return 1;
        }
        if (IsUnitCompile(model)) {
          var unitName = Path.GetFileNameWithoutExtension(source).ToUpperInvariant();
          listedUnit = generator.EmitUnit(unitName);
        } else if (IsComCompile(model)) {
          if (model.MetaStatements.Any(m => m.Command == "LINK")) {
            stderr.WriteLine("error: COM output cannot use $LINK; DOS COM has no relocation table (use EXE)");
            return 1;
          }
          var image = EmitStandalone(true);
          if (image.Length == 0 && generator.Errors.Count == 0)
            return 1;
        } else {
          if (!TryLoadLinkTargets(model, [.. linkPaths, sourceDir], stderr, out var units, out var libraries))
            return 1;
          var image = units.Count == 0 && libraries.Count == 0
            ? EmitStandalone(false) : generator.EmitExecutable(units, libraries);
          if (image.Length == 0 && generator.Errors.Count == 0)
            return 1;
        }
        if (generator.Errors.Count > 0) {
          foreach (var error in generator.Errors)
            stderr.WriteLine($"error: {error}");
          return 1;
        }
        var listText = Listing.Render(Path.GetFileName(source), model, generator.DescribeImage(includeLayout: true), listedUnit);
        output ??= Path.ChangeExtension(source, ".LST");
        File.WriteAllText(output, listText);
        stdout.WriteLine($"{Path.GetFileName(output)}: {listText.Length} bytes");
        return 0;
      }

      byte[] artifact;
      if (IsUnitCompile(model)) {
        var unitName = Path.GetFileNameWithoutExtension(source).ToUpperInvariant();
        var compiledUnit = generator.EmitUnit(unitName);
        output ??= Path.ChangeExtension(source, ".PBU");
        using var buffer = new MemoryStream();
        compiledUnit.Write(buffer);
        artifact = buffer.ToArray();
      } else if (IsComCompile(model)) {
        if (model.MetaStatements.Any(m => m.Command == "LINK")) {
          stderr.WriteLine("error: COM output cannot use $LINK; DOS COM has no relocation table (use EXE)");
          return 1;
        }
        artifact = EmitStandalone(true);
        output ??= Path.ChangeExtension(source, ".COM");
      } else {
        if (!TryLoadLinkTargets(model, [.. linkPaths, sourceDir], stderr, out var units, out var libraries))
          return 1;
        artifact = units.Count == 0 && libraries.Count == 0
          ? EmitStandalone(false) : generator.EmitExecutable(units, libraries);
        var isChain = model.MetaStatements.Any(m => m.Command == "COMPILE"
          && m.Arguments is [{ } chainTarget, ..] && chainTarget.Text.Equals("CHAIN", StringComparison.OrdinalIgnoreCase));
        // an optimized self-contained program is written as a flat COM (CodeGenerator.Container), and
        // the file is named for what it holds
        var isCom = artifact is not [(byte)'M', (byte)'Z', ..] && artifact.Length > 0;
        output ??= Path.ChangeExtension(source, isChain ? ".PBC" : isCom ? ".COM" : ".EXE");
      }

      if (generator.Errors.Count > 0) {
        foreach (var error in generator.Errors)
          stderr.WriteLine($"error: {error}");
        return 1;
      }

      byte[]? launcher = null;
      if (samples) {
        var samplePath = Path.GetFullPath((sampleMap ?? sampleUse)!);
        if (string.Equals(samplePath, Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase)
            || string.Equals(samplePath, Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase)) {
          stderr.WriteLine("pbc: sample profile must not overwrite the source or executable");
          return 1;
        }
        if (sampleLauncher is not null) {
          var launcherPath = Path.GetFullPath(sampleLauncher);
          var launcherName = Path.GetFileName(launcherPath);
          var targetName = Path.GetFileName(output);
          var captureName = Path.GetFileName(samplePath);
          if (string.Equals(launcherPath, Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase)
              || string.Equals(launcherName, targetName, StringComparison.OrdinalIgnoreCase)
              || string.Equals(launcherName, captureName, StringComparison.OrdinalIgnoreCase)) {
            stderr.WriteLine("pbc: launcher, baseline, source and capture must use distinct paths and DOS names");
            return 1;
          }
          launcher = DosSampleLauncher.Build(targetName, captureName, generator.PostLinkSampleFingerprint!);
        }
      }
      File.WriteAllBytes(output, artifact);
      if (sampleMap is not null)
        File.WriteAllText(sampleMap, $"PBCSAMPLE1 {generator.PostLinkSampleFingerprint}\n");
      if (launcher is not null)
        File.WriteAllBytes(sampleLauncher!, launcher);
      stdout.WriteLine($"{Path.GetFileName(output)}: {artifact.Length} bytes");
      return 0;
    } catch (Exception e) when (samples && e is (IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)) {
      stderr.WriteLine($"error: {e.Message}");
      return 1;
    } catch (Exception e) when (e is LexerException or PreprocessorException or ParserException) {
      stderr.WriteLine($"error: {e.Message}");
      return 1;
    }
  }

  /// <summary>
  /// The optimizer setting an IR-built platform compiles with: the command line's, unless the source
  /// says otherwise with its one <c>$OPTIMIZE</c> - OFF turns it off, SPEED or SIZE picks the goal -
  /// exactly as the DOS build reads it.
  /// </summary>
  private static bool TryResolveOptimize(SemanticModel model, bool? optimize, bool optimizeSpeed, TextWriter stderr,
      out bool effectiveOptimize, out bool effectiveSpeed) {
    effectiveOptimize = optimize ?? true;
    effectiveSpeed = optimizeSpeed;
    var metas = model.MetaStatements
      .Where(meta => meta.Command.Equals("OPTIMIZE", StringComparison.OrdinalIgnoreCase))
      .ToList();
    if (metas.Count > 1) {
      stderr.WriteLine($"error: {metas[1].Position}: only one $OPTIMIZE per module");
      return false;
    }
    if (metas.FirstOrDefault()?.Arguments is [{ } mode, ..]) {
      if (mode.Text.Equals("OFF", StringComparison.OrdinalIgnoreCase))
        effectiveOptimize = false;
      effectiveSpeed = mode.Text.Equals("SPEED", StringComparison.OrdinalIgnoreCase);
    }
    return true;
  }

  /// <summary>
  /// The IR, through the hosted middle end, rendered as C99 or LLVM text - what <c>--emit-c</c> and
  /// <c>--emit-llvm</c> print. The source's own <c>$OPTIMIZE</c> is honoured the way the DOS build
  /// honours it.
  /// </summary>
  private static bool TryEmitHostedSource(SemanticModel model, bool emitC, bool? optimize, bool optimizeSpeed,
      bool parallelLoops, bool gpuOffload, IrProfile? profile, string label, TextWriter stderr, out string text) {
    text = "";
    if (!TryResolveOptimize(model, optimize, optimizeSpeed, stderr, out var effectiveOptimize, out var effectiveSpeed))
      return false;
    if (gpuOffload && !effectiveOptimize) {
      stderr.WriteLine("pbc: --gpu-offload requires optimization; remove --no-optimize / $OPTIMIZE OFF");
      return false;
    }
    if (parallelLoops && !effectiveOptimize) {
      stderr.WriteLine("pbc: --parallel-loops requires optimization; remove --no-optimize / $OPTIMIZE OFF");
      return false;
    }
    var compiled = IrBackendModule.TryCompile(model, new IrBackendOptions {
      Target = emitC ? IrBackendTarget.C : IrBackendTarget.Llvm,
      Optimize = effectiveOptimize,
      Profile = profile,
      OptimizeForSpeed = effectiveSpeed,
      EnableFpLookupTables = !emitC,
      RecoverIntegerArithmetic = effectiveOptimize,
      PrepareParallelLoops = parallelLoops,
      PrepareGpuOffload = gpuOffload,
    }, out var declined);
    if (compiled is null) {
      stderr.WriteLine($"pbc: {label}: {declined ?? "unsupported construct"} - outside the IR lowering's subset (see docs/IR.md)");
      return false;
    }
    var module = compiled.Module;
    module.AsciiOnly = model.AsciiOnly;

    var verifyErrors = IrVerifier.Verify(module);
    if (verifyErrors.Count > 0) {
      stderr.WriteLine($"pbc: {label}: internal error, optimized IR failed verification:");
      foreach (var e in verifyErrors)
        stderr.WriteLine("  " + e);
      return false;
    }
    var rendered = emitC
      ? CEmitter.TryEmit(module, out var refused)
      : LlvmEmitter.TryEmit(module, "x86_64-unknown-linux-gnu", out refused);
    if (rendered is null) {
      stderr.WriteLine($"pbc: {label}: {refused ?? "unsupported construct"} "
        + "- outside what this back end renders (see docs/BACKENDS.md)");
      return false;
    }
    text = rendered;
    return true;
  }

  /// <summary>
  /// A program for x86-32 or x64 Linux: the IR, through the hosted middle end, with the portable
  /// runtime defined into it and compiled by the native x86 back end - no C compiler, assembler or
  /// linker. A static executable by default; with <c>--emit-obj</c> an ELF object exporting
  /// <c>pb_main</c>, with <c>--emit-lib</c> an archive of it. <c>$COMPILE UNIT</c> writes an IR unit
  /// (<see cref="IrUnitFile"/>) and <c>$LINK</c> links IR units and libraries. A COM image is DOS's
  /// own container - a PSP and an entry at 0100h - and has no Linux form.
  /// </summary>
  private static int BuildNative(SemanticModel model, string source, X86Machine machine, string dumpStage,
      string? output, bool? optimize, bool optimizeSpeed, IrProfile? profile, string? profileOutput,
      IReadOnlyList<string> linkDirs, TextWriter stdout, TextWriter stderr,
      X86OperatingSystem operatingSystem = X86OperatingSystem.Linux) {
    var name = machine == X86Machine.Amd64 ? "x64" : "x86-32";
    name = operatingSystem switch {
      X86OperatingSystem.FreeBsd => "freebsd-" + name,
      X86OperatingSystem.NetBsd => "netbsd-" + name,
      _ => name,
    };
    if (dumpStage == "--emit-com" || IsComCompile(model)) {
      stderr.WriteLine("error: a COM image is a DOS container; build it with --platform x86-16");
      return 1;
    }
    if (profileOutput is not null && operatingSystem != X86OperatingSystem.Linux) {
      // The training runtime opens and writes its snapshot with Linux system calls.
      stderr.WriteLine($"error: --profile-generate is not supported for {name}");
      return 1;
    }
    if (IsUnitCompile(model))
      return CompileIrUnit(model, source, output, name, library: false, stdout, stderr);
    if (!TryLoadIrLinkTargets(model, linkDirs, name, stderr, out var linked))
      return 1;
    if (!TryResolveOptimize(model, optimize, optimizeSpeed, stderr, out var effectiveOptimize, out var effectiveSpeed))
      return 1;
    var cpu = model.MetaStatements.FirstOrDefault(meta => meta.Command.Equals("CPU", StringComparison.OrdinalIgnoreCase));
    var runtimeTarget = cpu?.Arguments is [{ } first, ..]
      ? RuntimeTarget.For(first.Text, cpu.Arguments.Skip(1).Select(a => a.Text))
      : RuntimeTarget.Baseline;
    var compiled = IrBackendModule.TryCompile(model, new IrBackendOptions {
      Target = machine == X86Machine.Amd64 ? IrBackendTarget.X64 : IrBackendTarget.X86_32,
      RuntimeTarget = runtimeTarget,
      IsaPolicy = CodeGenerator.IsaPolicyOf(model.MetaStatements),
      Optimize = effectiveOptimize && profileOutput is null,
      Profile = profile,
      CollectProfile = profileOutput is not null,
      OptimizeForSpeed = effectiveSpeed && profileOutput is null,
      RecoverIntegerArithmetic = effectiveOptimize && profileOutput is null,
      PortableRuntimeHeapBytes = NativeHeapBytes,
      LinkedModules = linked,
    }, out var declined);
    int? textOffset = effectiveOptimize && effectiveSpeed && dumpStage is not ("--emit-obj" or "--emit-lib")
      && operatingSystem == X86OperatingSystem.Linux
      ? ElfWriter.ExecutableTextOffset(machine) : null;
    var program = compiled is null ? null : profileOutput is null
      ? X86NativeCompiler.TryCompile(compiled.Module, machine, compiled.Options, operatingSystem, textOffset, out declined)
      : X86NativeCompiler.TryCompile(compiled, machine, profileOutput, out declined);
    if (program is null) {
      stderr.WriteLine($"error: {name}: {declined ?? "unsupported construct"}");
      return 1;
    }
    var (bytes, extension) = dumpStage switch {
      "--emit-obj" => (ElfWriter.Object(program), ".o"),
      "--emit-lib" => (ElfWriter.Archive([(Path.GetFileNameWithoutExtension(source).ToLowerInvariant() + ".o",
        ElfWriter.Object(program), ["pb_main", "pb_start"])]), ".a"),
      _ => (ElfWriter.Executable(program), ""),
    };
    output ??= Path.ChangeExtension(source, extension == "" ? null : extension);
    File.WriteAllBytes(output, bytes);
    if (extension == "" && !OperatingSystem.IsWindows())
      File.SetUnixFileMode(output, File.GetUnixFileMode(output) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    stdout.WriteLine($"{Path.GetFileName(output)}: {bytes.Length} bytes ({name})");
    return 0;
  }

  /// <summary>The string heap a C64 program starts with: grown into whatever the program leaves of its 46 KB, or shrunk towards <see cref="C64HeapFloor"/> for one a little too big.</summary>
  private const int C64HeapBytes = 4096;

  /// <summary>The smallest a program too big for the usual heap is given instead of being refused.</summary>
  private const int C64HeapFloor = 1024;

  /// <summary>The largest: a heap block's end has to be a positive 16-bit index.</summary>
  private const int C64HeapLimit = 28 << 10;

  /// <summary>The string heap of a native Linux program: uninitialised storage, so it costs no file space.</summary>
  private const int NativeHeapBytes = 16 << 20;

  /// <summary>The machines <c>--platform</c> selects.</summary>
  private enum Platform { X86_16, X86_32, X64, Mos6502, FreeBsdX86_32, FreeBsdX64, NetBsdX86_32, NetBsdX64, Vic20, AppleII, Atari8 }

  private static bool TryParsePlatform(string name, out Platform platform) {
    platform = name.ToLowerInvariant() switch {
      "x86-16" or "x86_16" or "dos" => Platform.X86_16,
      "x86-32" or "x86_32" or "i386" or "ia32" => Platform.X86_32,
      "x64" or "x86-64" or "x86_64" or "amd64" => Platform.X64,
      "freebsd-x86-32" => Platform.FreeBsdX86_32,
      "freebsd-x64" => Platform.FreeBsdX64,
      "netbsd-x86-32" => Platform.NetBsdX86_32,
      "netbsd-x64" => Platform.NetBsdX64,
      "6502" or "mos6502" or "c64" => Platform.Mos6502,
      "vic20" or "vic-20" => Platform.Vic20,
      "apple2" or "apple-ii" => Platform.AppleII,
      "atari8" or "atari-8bit" or "atari800" => Platform.Atari8,
      _ => (Platform)(-1),
    };
    return Enum.IsDefined(platform);
  }

  private static Mos6502Machine Machine6502(Platform platform) => platform switch {
    Platform.Mos6502 => Mos6502Machine.C64,
    Platform.Vic20 => Mos6502Machine.Vic20,
    Platform.AppleII => Mos6502Machine.AppleII,
    Platform.Atari8 => Mos6502Machine.Atari8,
    _ => throw new ArgumentOutOfRangeException(nameof(platform)),
  };

  /// <summary>
  /// A program for the 6502: the IR, through the native middle end, compiled by the 6502 back end
  /// into the selected machine's executable. Its object and library formats are the IR unit and library
  /// (<see cref="IrUnitFile"/>): <c>$COMPILE UNIT</c> or <c>--emit-obj</c> writes a unit,
  /// <c>--emit-lib</c> a library holding it, and <c>$LINK</c> links either. A COM image is DOS's own
  /// container and has no 6502 form.
  /// </summary>
  private static int Build6502(SemanticModel model, string source, Mos6502Machine machine, string dumpStage, string? output, bool? optimize,
      bool optimizeSpeed, IrProfile? profile, string? profileOutput,
      IReadOnlyList<string> linkDirs, TextWriter stdout, TextWriter stderr) {
    if (profileOutput is not null && machine != Mos6502Machine.C64) {
      // The training snapshot is written through the C64 KERNAL to a 1541 sequential file.
      stderr.WriteLine($"error: --profile-generate is not supported for the {machine.Name}");
      return 1;
    }
    if (dumpStage == "--emit-com" || IsComCompile(model)) {
      stderr.WriteLine($"error: a COM image is a DOS container; the 6502 builds a {machine.Name} {Mos6502Executable.Extension(machine)}, and units, objects and libraries of IR");
      return 1;
    }
    if (IsUnitCompile(model) || dumpStage == "--emit-obj")
      return CompileIrUnit(model, source, output, "6502", library: false, stdout, stderr);
    if (dumpStage == "--emit-lib")
      return CompileIrUnit(model, source, output, "6502", library: true, stdout, stderr);
    if (!TryLoadIrLinkTargets(model, linkDirs, "6502", stderr, out var linked))
      return 1;
    if (!TryResolveOptimize(model, optimize, optimizeSpeed, stderr, out var effectiveOptimize, out var effectiveSpeed))
      return 1;
    // RAM is limited: unless SPEED is asked for, optimize for size - and a
    // SPEED build that does not fit is built again for size, since a program that runs slower beats
    // one that does not load
    effectiveOptimize &= profileOutput is null;
    effectiveSpeed &= profileOutput is null;
    var image = Compile6502(machine, model, effectiveOptimize, effectiveSpeed, profile, profileOutput, linked, out var declined);
    if (image is null && effectiveSpeed && declined is { } tooLarge && Is6502SizeDecline(tooLarge)) {
      image = Compile6502(machine, model, effectiveOptimize, speed: false, profile, profileOutput, linked, out declined);
      if (image is not null)
        stderr.WriteLine($"warning: 6502: the $OPTIMIZE SPEED build does not fit a {machine.Name} ({tooLarge}); built for size instead");
    }
    if (image is null) {
      stderr.WriteLine($"error: 6502: {declined ?? "unsupported construct"}");
      return 1;
    }
    output ??= Path.ChangeExtension(source, Mos6502Executable.Extension(machine));
    var file = Mos6502Executable.Write(machine, image);
    File.WriteAllBytes(output, file);
    stdout.WriteLine($"{Path.GetFileName(output)}: {file.Length} bytes (6502, {machine.Name})");
    return 0;
  }

  /// <summary>
  /// The 6502 build: once with the smallest string heap, and - when that leaves memory unused below
  /// the soft stack - again with the heap grown into it. The heap's size is only a constant the code
  /// compares against, so the second build is the first one's size with a longer heap behind it.
  /// </summary>
  private static Mos6502Assembler.Image? Compile6502(Mos6502Machine machine, SemanticModel model, bool optimize, bool speed,
      IrProfile? profile, string? profileOutput,
      IReadOnlyList<IrModule> linked, out string? declined) {
    var image = Compile6502(machine, model, optimize, speed, profile, profileOutput, linked, C64HeapBytes, out declined);
    if (image is null)
      return null;
    // a page kept back, in case a constant the larger heap needs encodes longer somewhere
    var spare = machine.MemoryTop - image.End - 256;
    if (spare < 0) {
      // too big by less than the heap can give up: a smaller heap, down to a floor a program that
      // works its strings at all still needs, rather than no program
      var smaller = C64HeapBytes + spare;
      if (smaller < C64HeapFloor)
        return Overflowed(machine, image, out declined);
      var tighter = Compile6502(machine, model, optimize, speed, profile, profileOutput, linked, smaller, out var tighterDeclined);
      declined = tighterDeclined;
      return tighter is not null && tighter.End <= machine.MemoryTop ? tighter : Overflowed(machine, tighter ?? image, out declined);
    }
    if (spare < 1024)
      return image;
    // the runtime counts the heap in signed 16-bit indexes, so a block's end must stay below 32 KB
    var roomier = Compile6502(machine, model, optimize, speed, profile, profileOutput, linked, Math.Min(C64HeapBytes + spare, C64HeapLimit), out var roomierDeclined);
    if (roomier is null || roomier.End > machine.MemoryTop)
      return image;
    declined = roomierDeclined;
    return roomier;
  }

  private static Mos6502Assembler.Image? Compile6502(Mos6502Machine machine, SemanticModel model, bool optimize, bool speed,
      IrProfile? profile, string? profileOutput,
      IReadOnlyList<IrModule> linked, int heapBytes, out string? declined) {
    var compiled = IrBackendModule.TryCompile(model, new IrBackendOptions {
      Target = IrBackendTarget.Mos6502,
      Optimize = optimize,
      Profile = profile,
      CollectProfile = profileOutput is not null,
      OptimizeForSpeed = speed,
      OptimizeForSize = !speed,
      RecoverIntegerArithmetic = optimize,
      PortableRuntimeHeapBytes = heapBytes,
      PortableRuntimeIndexBits = 16,
      PortableRuntimeSoftMath = true,
      LinkedModules = linked,
    }, out declined);
    // laid out against the whole address space, so a program too big is measured rather than refused
    return compiled is null ? null : profileOutput is null
      ? Mos6502Compiler.TryCompile(compiled.Module, machine.CodeOrigin, 0x10000, machine, out declined)
      : Mos6502Compiler.TryCompile(compiled, machine.CodeOrigin, 0x10000, profileOutput, out declined);
  }

  /// <summary>The decline for an image past the machine's memory limit, saying how far past.</summary>
  private static Mos6502Assembler.Image? Overflowed(Mos6502Machine machine, Mos6502Assembler.Image image, out string? declined) {
    declined = $"the program needs memory up to ${image.End:X4}, past the ${machine.MemoryTop:X4} available";
    return null;
  }

  /// <summary>Whether a 6502 decline is the image not fitting, rather than a construct it cannot lower.</summary>
  private static bool Is6502SizeDecline(string declined)
    => declined.StartsWith("the program needs ", StringComparison.Ordinal);

  /// <summary>
  /// A unit for a platform compiled from IR: the lowered module, without its (empty) <c>main</c>, as
  /// an IR unit - or, with <paramref name="library"/>, a library holding that one unit. As on DOS, a
  /// unit is procedures only: module-level code has no caller to run it.
  /// </summary>
  private static int CompileIrUnit(SemanticModel model, string source, string? output, string platform, bool library,
      TextWriter stdout, TextWriter stderr) {
    var module = IrLowering.TryLowerModule(model, flatArrayDescriptors: true, out var declined);
    if (module is null) {
      stderr.WriteLine($"error: {platform}: {declined ?? "the unit does not lower"}");
      return 1;
    }
    module.AsciiOnly = model.AsciiOnly;
    if (module.FindFunction("main") is { } main) {
      if (main.AllInstructions.Any(instruction => instruction is not (IrRet or IrAlloca))) {
        stderr.WriteLine($"error: {platform}: a unit cannot contain module-level code (only SUBs and FUNCTIONs)");
        return 1;
      }
      module.RemoveFunction(main);
    }
    var unit = IrUnitFile.Write(module);
    var name = Path.GetFileNameWithoutExtension(source).ToUpperInvariant();
    var bytes = library ? IrUnitFile.WriteLibrary([(name, unit)]) : unit;
    output ??= Path.ChangeExtension(source, library ? ".PBL" : ".PBU");
    File.WriteAllBytes(output, bytes);
    var procedures = module.Functions.Count(function => !function.IsDeclaration);
    stdout.WriteLine($"{Path.GetFileName(output)}: {bytes.Length} bytes, {procedures} procedure(s) as IR ({platform})");
    return 0;
  }

  /// <summary>
  /// The IR units and libraries a program for an IR platform <c>$LINK</c>s, told apart by their magic
  /// rather than their extension - on these platforms <c>.OBJ</c> and <c>.LIB</c> are IR too. A DOS
  /// unit or OMF object holds 8086 code and is refused with the reason.
  /// </summary>
  private static bool TryLoadIrLinkTargets(SemanticModel model, IReadOnlyList<string> searchDirs, string platform,
      TextWriter stderr, out List<IrModule> modules) {
    modules = [];
    foreach (var meta in model.MetaStatements.Where(m => m.Command == "LINK")) {
      if (meta.Arguments is not [{ Kind: Syntax.TokenKind.StringLiteral } file]) {
        stderr.WriteLine($"error: {meta.Position}: $LINK expects a quoted file name");
        return false;
      }
      var path = Path.IsPathRooted(file.Text)
        ? file.Text
        : searchDirs.Select(dir => Path.Combine(dir, file.Text)).FirstOrDefault(File.Exists);
      if (path == null || !File.Exists(path)) {
        stderr.WriteLine($"error: {meta.Position}: $LINK file '{file.Text}' not found");
        return false;
      }
      var bytes = File.ReadAllBytes(path);
      try {
        if (IrUnitFile.IsIrUnit(bytes))
          modules.Add(IrUnitFile.Read(bytes));
        else if (IrUnitFile.IsIrLibrary(bytes))
          modules.AddRange(IrUnitFile.ReadLibrary(bytes).Select(member => IrUnitFile.Read(member.Unit)));
        else {
          stderr.WriteLine($"error: {meta.Position}: $LINK '{file.Text}' holds 8086 code (a DOS unit, library or object); "
            + $"a program for {platform} links units compiled with --platform {platform}");
          return false;
        }
      } catch (InvalidDataException e) {
        stderr.WriteLine($"error: {meta.Position}: $LINK '{file.Text}': {e.Message}");
        return false;
      }
    }
    return true;
  }

  private static bool IsUnitCompile(SemanticModel model)
    => model.MetaStatements.Any(m => m.Command == "COMPILE" && m.Arguments is [{ } target, ..] && target.Text.Equals("UNIT", StringComparison.OrdinalIgnoreCase));

  /// <summary>$COMPILE COM selects a flat PSP:0100h DOS image.</summary>
  private static bool IsComCompile(SemanticModel model)
    => model.MetaStatements.Any(m => m.Command == "COMPILE" && m.Arguments is [{ } target, ..] && target.Text.Equals("COM", StringComparison.OrdinalIgnoreCase));

  private static bool TryLoadLinkTargets(SemanticModel model, IReadOnlyList<string> searchDirs, TextWriter stderr, out List<PbuFile> units, out List<PblFile> libraries) {
    units = [];
    libraries = [];
    foreach (var meta in model.MetaStatements.Where(m => m.Command == "LINK")) {
      if (meta.Arguments is not [{ Kind: Syntax.TokenKind.StringLiteral } file]) {
        stderr.WriteLine($"error: {meta.Position}: $LINK expects a quoted file name");
        return false;
      }
      var path = Path.IsPathRooted(file.Text)
        ? file.Text
        : searchDirs.Select(dir => Path.Combine(dir, file.Text)).FirstOrDefault(File.Exists);
      if (path == null || !File.Exists(path)) {
        stderr.WriteLine($"error: {meta.Position}: $LINK file '{file.Text}' not found");
        return false;
      }
      var head = File.ReadAllBytes(path);
      if (IrUnitFile.IsIrUnit(head) || IrUnitFile.IsIrLibrary(head)) {
        stderr.WriteLine($"error: {meta.Position}: $LINK '{file.Text}' holds IR for x86-32, x64 or the 6502; "
          + "a DOS program links units compiled with --platform x86-16");
        return false;
      }
      try {
        if (path.EndsWith(".OBJ", StringComparison.OrdinalIgnoreCase)) {
          units.Add(Emit.Omf.OmfToPbu.Convert(Emit.Omf.OmfReader.ReadObject(File.ReadAllBytes(path))));
          continue;
        }
        if (path.EndsWith(".LIB", StringComparison.OrdinalIgnoreCase)) {
          var lib = new PblFile();
          foreach (var module in Emit.Omf.OmfReader.ReadLibrary(File.ReadAllBytes(path)))
            lib.Units.Add(Emit.Omf.OmfToPbu.Convert(module));
          libraries.Add(lib);
          continue;
        }
        using var stream = File.OpenRead(path);
        if (path.EndsWith(".PBL", StringComparison.OrdinalIgnoreCase))
          libraries.Add(PblFile.Read(stream));
        else
          units.Add(PbuFile.Read(stream));
      } catch (Emit.Omf.OmfException e) {
        stderr.WriteLine($"error: {meta.Position}: $LINK '{file.Text}': {e.Message}");
        return false;
      } catch (InvalidDataException e) {
        stderr.WriteLine($"error: {meta.Position}: $LINK '{file.Text}': {e.Message} (genuine PowerBASIC units are not binary-compatible; rebuild with pbc and point -L at them)");
        return false;
      }
    }
    return true;
  }

  private static int RunLib(string[] args, TextWriter stdout, TextWriter stderr) {
    switch (args) {
      case ["build", var output, .. var unitFiles] when unitFiles.Length > 0
          && unitFiles.All(File.Exists) && unitFiles.Any(file => IrUnitFile.IsIrUnit(File.ReadAllBytes(file))): {
        // units for an IR platform: a library of IR units, whatever the extension asked for
        var members = new List<(string, byte[])>();
        foreach (var file in unitFiles) {
          var bytes = File.ReadAllBytes(file);
          if (!IrUnitFile.IsIrUnit(bytes)) {
            stderr.WriteLine($"pbc lib: '{file}' is not an IR unit, and one library cannot mix DOS and IR units");
            return 1;
          }
          members.Add((Path.GetFileNameWithoutExtension(file).ToUpperInvariant(), bytes));
        }
        File.WriteAllBytes(output, IrUnitFile.WriteLibrary(members));
        stdout.WriteLine($"{Path.GetFileName(output)}: {members.Count} IR unit(s)");
        return 0;
      }

      case ["build", var output, .. var unitFiles] when unitFiles.Length > 0: {
        var units = new List<PbuFile>();
        foreach (var file in unitFiles) {
          if (!File.Exists(file)) {
            stderr.WriteLine($"pbc lib: unit '{file}' not found");
            return 1;
          }
          using var stream = File.OpenRead(file);
          units.Add(PbuFile.Read(stream));
        }
        if (output.EndsWith(".LIB", StringComparison.OrdinalIgnoreCase)) {
          File.WriteAllBytes(output, Emit.Omf.OmfLibraryWriter.WriteLibrary(units));
        } else {
          var library = new PblFile();
          library.Units.AddRange(units);
          using var stream = File.Create(output);
          library.Write(stream);
        }
        stdout.WriteLine($"{Path.GetFileName(output)}: {units.Count} unit(s)");
        return 0;
      }

      case ["list", var file] when File.Exists(file) && File.ReadAllBytes(file) is var bytes
          && (IrUnitFile.IsIrUnit(bytes) || IrUnitFile.IsIrLibrary(bytes)): {
        var members = IrUnitFile.IsIrUnit(bytes)
          ? [(Path.GetFileNameWithoutExtension(file).ToUpperInvariant(), bytes)]
          : IrUnitFile.ReadLibrary(bytes);
        foreach (var (name, unit) in members)
          DescribeIrUnit(name, IrUnitFile.Read(unit), stdout);
        return 0;
      }

      case ["list", var file] when File.Exists(file): {
        using var stream = File.OpenRead(file);
        if (file.EndsWith(".PBU", StringComparison.OrdinalIgnoreCase)) {
          DescribeUnit(PbuFile.Read(stream), stdout);
          return 0;
        }
        foreach (var unit in PblFile.Read(stream).Units)
          DescribeUnit(unit, stdout);
        return 0;
      }

      default:
        stderr.WriteLine("usage: pbc lib build <out.PBL|out.LIB> <unit.PBU>...");
        stderr.WriteLine("       pbc lib list <file.PBL|file.PBU>");
        return 1;
    }
  }

  private static void DescribeIrUnit(string name, IrModule unit, TextWriter stdout) {
    stdout.WriteLine($"{name}: IR unit, {unit.EffectiveDialect}, {unit.Globals.Count} global(s)");
    foreach (var function in unit.Functions.Where(function => !function.IsDeclaration))
      stdout.WriteLine($"  exports {function.Name}({string.Join(", ", function.Parameters.Select(parameter => parameter.Type))}) -> {function.ReturnType}");
    foreach (var function in unit.Functions.Where(function => function.IsDeclaration))
      stdout.WriteLine($"  imports {function.Name}");
  }

  private static void DescribeUnit(PbuFile unit, TextWriter stdout) {
    stdout.WriteLine($"{unit.Name}: code={unit.Code.Length} data={unit.Data.Length} bss={unit.BssSize} cpu={unit.CpuFlags}");
    foreach (var e in unit.Exports)
      stdout.WriteLine($"  exports {(e.Kind == PbuExportKind.Function ? "FUNCTION" : "SUB")} {e.Name} @{e.CodeOffset:X4}");
    foreach (var i in unit.Imports)
      stdout.WriteLine($"  imports {i.Name}");
  }

  /// <summary>
  /// The build's informational version: the project version, then <c>+</c> and the commit the build
  /// was made from - the SDK records it for a git checkout, and a build from a plain source tree
  /// passes it as <c>-p:SourceRevisionId=&lt;commit&gt;</c>.
  /// </summary>
  // System.Reflection is not imported: its Binder would shadow the semantic one this file uses
  private static string Version =>
    System.Reflection.CustomAttributeExtensions
      .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Driver).Assembly)
      ?.InformationalVersion ?? "unknown";

  private static void PrintUsage(TextWriter w) {
    w.WriteLine("PB-Compiler - PowerBASIC 3.5 compatible compiler for 16-bit real-mode DOS");
    w.WriteLine();
    w.WriteLine("Usage: pbc [options] <source.BAS>");
    w.WriteLine("       pbc lib build <out.PBL|out.LIB> <unit.PBU>...");
    w.WriteLine("       pbc lib list <file.PBL|file.PBU>");
    w.WriteLine();
    w.WriteLine("A source with $COMPILE UNIT produces .PBU (of IR for x86-32, x64 and 6502);");
    w.WriteLine("$COMPILE COM produces flat .COM,");
    w.WriteLine("as does any optimized program without $LINK ($COMPILE EXE keeps the .EXE);");
    w.WriteLine("$LINK \"X.PBU\" / $LINK \"Y.PBL\" directives (relative to the source");
    w.WriteLine("directory) are linked into the executable.");
    w.WriteLine();
    w.WriteLine("Options:");
    w.WriteLine("  -O <file>      output file name (default: <source>.EXE / .PBU)");
    w.WriteLine("  -I <dir>       additional $INCLUDE search directory");
    w.WriteLine("  -L <dir>       additional $LINK search directory");
    w.WriteLine("  --dialect <d>  language level: tb1x|pb2x..pb35 (default)|pb36 (optimizer)|qb1x..qb45|pds7x|");
    w.WriteLine("                 basica|gw (gwbasic)|qbasic");
    w.WriteLine("  -EB            preset $ERROR BOUNDS ON (Error 9 on a bad subscript)");
    w.WriteLine("  -EN            preset $ERROR NUMERIC ON (Error 6 when a FOR counter wraps)");
    w.WriteLine("  -EO            preset $ERROR OVERFLOW ON (Error 6 when INTEGER/LONG arithmetic wraps)");
    w.WriteLine("  -ES            preset $ERROR STACK ON (Error 201 when a procedure runs out of stack);");
    w.WriteLine("                 a $ERROR metastatement in the source overrides each preset");
    w.WriteLine("  -G386          allow 80386 instructions (PBC.EXE compatibility)");
    w.WriteLine("  -OZF           prefer SPEED; enables size-for-speed and relaxed-FP transforms when optimizing");
    w.WriteLine("  --optimize     enable the optimizer for any dialect");
    w.WriteLine("  --no-optimize  disable optimization even for pb36 / $OPTIMIZE SPEED");
    w.WriteLine("  --profile-use <file> load PB IR execution counts before optimization");
    w.WriteLine("  --profile-generate <file> build an unoptimized native training executable");
    w.WriteLine("  --profile-sample <file> build a DOS executable sampling BIOS timer ticks");
    w.WriteLine("  --parallel-loops opt in to O0311 for hosted C/LLVM; link runtime/pbc_parallel.c with OpenMP");
    w.WriteLine("  --gpu-offload  opt in to hosted GPU kernels; link runtime/pbc_gpu.c with OpenMP offload");
    w.WriteLine("  --dump-tokens  stop after lexing/preprocessing and list tokens");
    w.WriteLine("  --dump-ast     stop after parsing");
    w.WriteLine("  --dump-bind    stop after semantic analysis");
    w.WriteLine("  --emit-obj     compile to a linkable object: OMF .OBJ on DOS, ELF .o on x86-32|x64,");
    w.WriteLine("                 an IR unit .OBJ on the 6502");
    w.WriteLine("  --emit-com     compile to a flat DOS .COM image (no $LINK/segment relocations)");
    w.WriteLine("  --sample-map FILE  emit a DOS MZ baseline and its sample fingerprint");
    w.WriteLine("  --sample-use FILE  relink the same DOS MZ baseline using captured CS:IP samples");
    w.WriteLine("  --sample-launcher FILE  with --sample-map, emit a DOS timer-sampling launcher");
    w.WriteLine("  --platform <p> x86-16 (DOS, default) | x86-32 | x64 | 6502 (C64) | vic20 | apple2 | atari8");
    w.WriteLine("                 Linux ELF, Commodore .PRG, Apple II .BIN or Atari .XEX, emitted by pbc itself");
    w.WriteLine("                 freebsd-x86-32 | freebsd-x64: static FreeBSD ELF (limited runtime)");
    w.WriteLine("                 netbsd-x86-32 | netbsd-x64: static NetBSD ELF (limited runtime)");
    w.WriteLine("  --emit-lib     x86-32|x64: an ELF archive of the program and its runtime; 6502: an IR library");
    w.WriteLine("  --emit-basic   un-parse the bound program as PB 3.5 source (pb36 sugar lowered;");
    w.WriteLine("                 dead code pruned and pure calls folded when optimizing)");
    w.WriteLine("  --emit-llvm    optimize through the IR middle end and emit textual LLVM");
    w.WriteLine("  --emit-c       optimize through the IR middle end and emit portable C99");
    w.WriteLine("  --list         write a human-readable .LST map of the compiled image");
    w.WriteLine("  --segment-each with --list: measure every procedure in a far code segment of its own");
    w.WriteLine("  --version      print the version and the commit pbc was built from");
    w.WriteLine("  -h, --help     show this help");
  }
}
