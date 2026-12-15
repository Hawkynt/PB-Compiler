using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Backend.X86Native;
using PowerBasic.Compiler.Emit.Elf;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Semantics;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>The native battery uses the real hosted pipeline, assembler and executable writer. Only
/// a procedure's own natural loop blocks are measured; runtime routines do not leak into its extent.</summary>
internal sealed class OptimizationBatteryNative {
  private readonly IrModule _module;
  private readonly X86Assembler _assembler;
  private readonly OptimizationBatteryTarget _profile;
  private readonly Dictionary<string, int[]> _labels;
  private readonly byte[] _executable;

  private OptimizationBatteryNative(IrModule module, X86NativeCompiler.Program program,
      OptimizationBatteryTarget profile) {
    this._module = module;
    this._assembler = program.Assembler;
    this._profile = profile;
    this._executable = ElfWriter.Executable(program);
    this.Code = this._assembler.Link(0, 0, 0).Text;
    this._labels = this._assembler.Labels
      .Where(pair => pair.Value.Section == X86Section.Text)
      .GroupBy(pair => this._assembler.NameOf(pair.Key), StringComparer.OrdinalIgnoreCase)
      .ToDictionary(group => group.Key, group => group.Select(pair => pair.Value.Offset).ToArray(),
        StringComparer.OrdinalIgnoreCase);
    var functions = module.Functions.Where(function => !function.IsDeclaration)
      .Select(function => (function.Name, Offset: this._Label(function.Name)))
      .OrderBy(function => function.Offset).ToArray();
    var end = this._Label("pb.resumeNext");
    this.Extents = functions.Select((function, index) => (function.Name,
        Extent: (function.Offset, index + 1 == functions.Length ? end : functions[index + 1].Offset)))
      .ToDictionary(function => function.Name, function => function.Extent, StringComparer.OrdinalIgnoreCase);
  }

  public byte[] Code { get; }
  public IReadOnlyDictionary<string, (int Start, int End)> Extents { get; }

  public static OptimizationBatteryNative Compile(SemanticModel model, bool optimize, OptimizationBatteryTarget profile) {
    var compiled = IrBackendModule.TryCompile(model, new IrBackendOptions {
      Target = IrBackendTarget.X64,
      Optimize = optimize,
      OptimizeForSpeed = true,
      RecoverIntegerArithmetic = optimize,
      RuntimeTarget = profile.Hardware,
      PortableRuntimeHeapBytes = 16 << 20,
    }, out var declined);
    if (compiled is null)
      throw new InvalidOperationException($"native battery lowering declined: {declined}");
    var program = X86NativeCompiler.TryCompile(compiled.Module, X86Machine.Amd64, out declined);
    if (program is null)
      throw new InvalidOperationException($"native battery emission declined: {declined}");
    return new(compiled.Module, program, profile);
  }

  public (bool Ok, string Detail) Evaluate(string verb, string argument, string procedure,
      OptimizationBatteryNative? plain) {
    try {
      return verb switch {
        "vectorized-loop" or "no-scalar-main-loop" when argument.Length == 0 => this._Vectorized(procedure),
        "require" => this._Require(argument, procedure),
        "present" or "absent" => this._Presence(verb, argument, procedure),
        "present-call" or "absent-call" => this._CallPresence(verb, argument, procedure),
        "max-loads-per-iteration" => this._Loads(argument, procedure),
        "estimated-throughput-better-than-unoptimized" when argument.Length == 0
          => this._Throughput(procedure, plain),
        "estimated-cycles<=" or "estimated-cycles-better-than-unoptimized"
          => this._Cycles(verb, argument, procedure, plain),
        _ => (false, $"unsupported native assertion '{verb} {argument}'"),
      };
    } catch (InvalidOperationException exception) {
      return (false, exception.Message);
    }
  }

  private (bool Ok, string Detail) _Vectorized(string procedure) {
    var metrics = this._LoopMetrics(procedure);
    return (metrics.VectorBits > 0, $"observed vector arithmetic width: {metrics.VectorBits} bits");
  }

  private (bool Ok, string Detail) _Require(string argument, string procedure) {
    var parts = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length != 2 || parts[0] != "vector-width" || !int.TryParse(parts[1], out var bits)
        || bits is not (128 or 256 or 512))
      return (false, $"unknown native requirement '{argument}'");
    if (bits > this._profile.VectorBits)
      return (false, $"target budget {this._profile.VectorBits} bits cannot satisfy {bits} bits");
    var actual = this._LoopMetrics(procedure).VectorBits;
    return (actual == bits, $"required {bits}-bit arithmetic, observed {actual} bits");
  }

  private (bool Ok, string Detail) _Presence(string verb, string argument, string procedure) {
    if (argument is not ("paddb" or "paddw" or "paddd" or "paddq" or "vpaddb" or "vpaddw" or "vpaddd" or "vpaddq"))
      return (false, $"unsupported native instruction name '{argument}'");
    var present = this._ProcedureMetrics(procedure).Mnemonics.Contains(argument);
    return (present == (verb == "present"), present ? $"{argument} is present" : $"{argument} is absent");
  }

  private (bool Ok, string Detail) _CallPresence(string verb, string argument, string procedure) {
    var (start, end) = this.Extents[procedure];
    var present = this._assembler.Fixups.Any(fixup => fixup.Section == X86Section.Text
      && fixup.Kind == X86FixupKind.Relative32 && fixup.Offset > start && fixup.Offset + 4 <= end
      && this.Code[fixup.Offset - 1] == 0xE8
      && this._assembler.NameOf(fixup.Target).Equals(argument, StringComparison.OrdinalIgnoreCase));
    return (present == (verb == "present-call"), present ? $"calls {argument}" : $"does not call {argument}");
  }

  private (bool Ok, string Detail) _Loads(string argument, string procedure) {
    if (!double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out var limit)
        || !double.IsFinite(limit) || limit < 0)
      return (false, $"'{argument}' is not a finite nonnegative load count");
    var metrics = this._LoopMetrics(procedure);
    return (metrics.LoadsPerElement <= limit,
      FormattableString.Invariant($"{metrics.LoadsPerElement:G} loads per element (limit {limit:G})"));
  }

  private (bool Ok, string Detail) _Throughput(string procedure, OptimizationBatteryNative? plain) {
    if (plain is null || !plain.Extents.ContainsKey(procedure))
      return (false, "unoptimized native procedure is unavailable");
    var after = this._LoopMetrics(procedure);
    var before = plain._LoopMetrics(procedure);
    if (before.VectorBits != 0)
      return (false, "expected a scalar unoptimized loop");
    return (after.CyclesPerElement < before.CyclesPerElement,
      FormattableString.Invariant($"{before.CyclesPerElement:G} -> {after.CyclesPerElement:G} estimated cycles/element"));
  }

  private (bool Ok, string Detail) _Cycles(string verb, string argument, string procedure,
      OptimizationBatteryNative? plain) {
    var after = this._ProcedureMetrics(procedure).Cycles;
    if (verb == "estimated-cycles<=") {
      if (!long.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var limit))
        return (false, $"'{argument}' is not a nonnegative cycle count");
      return (after <= limit, $"{after} estimated cycles (limit {limit})");
    }
    if (argument.Length != 0 || plain is null || !plain.Extents.ContainsKey(procedure))
      return (false, "expected an argumentless comparison with an unoptimized native procedure");
    var before = plain._ProcedureMetrics(procedure).Cycles;
    return (after < before, $"{before} -> {after} estimated cycles");
  }

  private OptimizationBatteryNativeMetrics.Metrics _ProcedureMetrics(string procedure) {
    var (start, end) = this.Extents[procedure];
    return OptimizationBatteryNativeMetrics.Measure(this.Code.AsSpan(start, end - start), this._profile, true);
  }

  private OptimizationBatteryNativeMetrics.Metrics _LoopMetrics(string procedure) {
    var function = this._module.Functions.SingleOrDefault(function =>
      function.Name.Equals(procedure, StringComparison.OrdinalIgnoreCase) && !function.IsDeclaration);
    if (function is null)
      throw new InvalidOperationException($"no native function '{procedure}'");
    var loops = new IrAnalysisManager(function).Get(IrAnalyses.Loops).Loops;
    if (loops is not [var loop] || loop.ExitBlocks.Count != 1
        || loop.Blocks.Any(block => block.Successors.Count(loop.Contains) != 1
          || block.Predecessors.Count(loop.Contains) != 1))
      throw new InvalidOperationException("expected one simple non-nested natural loop");
    var (_, end) = this.Extents[procedure];
    var offsets = function.Blocks.Select(block => this._Label($"{function.Name}.{block.Label}")).Append(end).ToArray();
    var bytes = new List<byte>();
    for (var index = 0; index < function.Blocks.Count; ++index)
      if (loop.Contains(function.Blocks[index]))
        bytes.AddRange(this.Code.AsSpan(offsets[index], offsets[index + 1] - offsets[index]).ToArray());
    if (bytes.Count == 0)
      throw new InvalidOperationException("loop emitted no instructions");
    return OptimizationBatteryNativeMetrics.Measure(bytes.ToArray(), this._profile);
  }

  private int _Label(string name)
    => this._labels.TryGetValue(name, out var offsets) && offsets is [var offset]
      ? offset : throw new InvalidOperationException($"missing or ambiguous native code label '{name}'");

  public string Run() {
    Assume.That(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64,
      "native golden execution requires a Linux x64 host");
    Assume.That(this._profile.VectorBits switch {
      128 => Sse2.IsSupported, 256 => Avx2.IsSupported, 512 => Avx512F.IsSupported, _ => false,
    }, "native golden execution requires the scenario's ISA");
    var work = Directory.CreateTempSubdirectory("pbc-opt-native-");
    try {
      var path = Path.Combine(work.FullName, "program");
      File.WriteAllBytes(path, this._executable);
      if (OperatingSystem.IsLinux())
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
      using var process = Process.Start(new ProcessStartInfo(path) {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        WorkingDirectory = work.FullName,
      })!;
      var output = process.StandardOutput.ReadToEndAsync();
      var errors = process.StandardError.ReadToEndAsync();
      if (!process.WaitForExit(60000)) {
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
        throw new InvalidOperationException("native golden executable timed out");
      }
      Assert.That(process.ExitCode, Is.Zero, errors.GetAwaiter().GetResult());
      return output.GetAwaiter().GetResult();
    } finally {
      work.Delete(recursive: true);
    }
  }
}
