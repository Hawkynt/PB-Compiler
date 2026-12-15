using System.Diagnostics;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// The retargeting proof: a program compiled through the IR to C, built by the host C compiler
/// and run natively, must print exactly what the DOS binary built from the same source prints -
/// the goldens in <c>tests/*.expected</c>, which the DOSBox battery already verifies against the
/// 16-bit executable.
///
/// Everything before the last step is shared with the x86-16 and LLVM paths: the same front end,
/// the same <see cref="IrLowering"/>, the same optimization pipeline. Only <see cref="CEmitter"/>
/// differs, so a mismatch here means either a back end or the middle end is wrong - which is
/// exactly the check a future ARM/68k/C++ target needs to be able to lean on.
///
/// Skipped when no C compiler is on PATH. A program the IR lowering declines is reported and
/// skipped, not failed: the covered subset is documented in docs/IR.md and grows deliberately.
/// </summary>
[TestFixture]
public sealed class CBackendTests {

  private static readonly string _repoRoot =
    Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));

  private static readonly string? _cc = Locate("cc", "gcc", "clang");

  /// <summary>
  /// Finds a C compiler on PATH. Windows names executables <c>gcc.exe</c>, so probing the bare name
  /// alone would never find one there - and this check silently skipping is exactly how a back end
  /// stops being verified without anyone noticing.
  /// </summary>
  private static string? Locate(params string[] names) {
    var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
    var extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : [""];
    foreach (var name in names)
      foreach (var dir in paths) {
        if (string.IsNullOrWhiteSpace(dir))
          continue;
        foreach (var extension in extensions) {
          var candidate = Path.Combine(dir, name + extension);
          if (File.Exists(candidate))
            return candidate;
        }
      }
    return null;
  }

  /// <summary>Every DOS battery program that has a golden output to compare against.</summary>
  public static IEnumerable<string> Programs() {
    var dir = Path.Combine(_repoRoot, "tests");
    if (!Directory.Exists(dir))
      yield break;
    foreach (var file in Directory.EnumerateFiles(dir, "*.BAS").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
      if (File.Exists(Path.ChangeExtension(file, ".expected")))
        yield return Path.GetFileName(file);
  }

  [TestCase(32)]
  [TestCase(64)]
  public void Emit_GivenFloatingNegation_WhenExecutedAsC_ThenChangesOnlyTheSignBit(int width) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    var type = width == 32 ? IrType.F32 : IrType.F64;
    var native = width == 32 ? "float" : "double";
    var bits = width == 32
      ? "0, 0x80000000, 1, 0x7F7FFFFF, 0x7F800000, 0x7FC12345, 0x7F800001"
      : "0, 0x8000000000000000, 1, 0x7FEFFFFFFFFFFFFF, 0x7FF0000000000000, 0x7FF8123456789ABC, 0x7FF0000000000001";
    var module = new IrModule("negation");
    var argument = new IrArgument(type, 0);
    var block = module.AddFunction(new IrFunction("NegValue", type, [argument])).CreateBlock("entry");
    block.Append(new IrRet(block.Append(new IrFNeg(argument))));
    var driver = $$"""

      int main(void) {
        uint{{width}}_t inputs[] = { {{bits}} };
        for (unsigned i = 0; i < sizeof(inputs) / sizeof(inputs[0]); ++i) {
          {{native}} value;
          memcpy(&value, &inputs[i], sizeof(value));
          {{native}} result = NegValue(value);
          uint{{width}}_t observed;
          memcpy(&observed, &result, sizeof(observed));
          if (observed != (inputs[i] ^ ((uint{{width}}_t)1 << {{width - 1}})))
            return 1;
        }
        return 0;
      }
      """;
    var work = Directory.CreateTempSubdirectory("pbc-c-negation-").FullName;
    try {
      var source = Path.Combine(work, "negation.c");
      File.WriteAllText(source, CEmitter.Emit(module) + driver);
      var executable = Path.Combine(work, "negation.exe");
      var runtime = Path.Combine(_repoRoot, "runtime");
      var build = Run(_cc!, $"-std=c99 -O2 -I \"{runtime}\" -o \"{executable}\" \"{source}\"", work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      Assert.That(Run(executable, "", work, null).ExitCode, Is.Zero, "a floating payload changed beyond its sign");
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  [TestCase(64)]
  [TestCase(128)]
  [TestCase(256)]
  [TestCase(512)]
  public void Emit_GivenPackedAdditionWithOverlappingMemory_ThenUsesOriginalLanes(int width) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    var lanes = width / 16;
    var type = IrType.Vector(IrType.U16, lanes);
    var module = new IrModule("packed");
    var fn = module.AddFunction(new IrFunction("PackedAdd", IrType.Void,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1), new IrArgument(IrType.Ptr, 2)]));
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var left = b.Load(type, fn.Parameters[0]);
    // The loaded SSA value must survive both an intervening write and overlapping destination.
    b.Store(new IrConstantInt(IrType.I16, 0), fn.Parameters[0]);
    var right = b.Load(type, fn.Parameters[1]);
    b.Store(b.Add(left, right), fn.Parameters[2]);
    b.Ret();

    Assert.That(IrExtendedLegalization.TryRun(module, out var error), Is.True, error);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var driver = $$"""

      int main(void) {
        uint16_t left[{{lanes + 1}}], right[{{lanes}}], expected[{{lanes}}];
        for (unsigned i = 0; i < {{lanes}}; ++i) {
          left[i] = (uint16_t)(65535u - i);
          right[i] = (uint16_t)(2u * i + 1u);
          expected[i] = (uint16_t)(left[i] + right[i]);
        }
        PackedAdd(left, right, left + 1);
        for (unsigned i = 0; i < {{lanes}}; ++i)
          if (left[i + 1] != expected[i]) return 1;
        return left[0] != 0;
      }
      """;
    var work = Directory.CreateTempSubdirectory("pbc-c-packed-").FullName;
    try {
      var source = Path.Combine(work, "packed.c");
      File.WriteAllText(source, CEmitter.Emit(module) + driver);
      var executable = Path.Combine(work, "packed.exe");
      var runtime = Path.Combine(_repoRoot, "runtime");
      var build = Run(_cc!, $"-std=c99 -O2 -I \"{runtime}\" -o \"{executable}\" \"{source}\"", work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      Assert.That(Run(executable, "", work, null).ExitCode, Is.Zero);
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  [TestCaseSource(nameof(Programs))]
  public void Emit_GivenBatteryProgram_WhenBuiltThroughCBackend_ThenPrintsTheDosGoldenOutput(string program) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH - C back-end test skipped");
    var source = Path.Combine(_repoRoot, "tests", program);
    var expected = Normalize(File.ReadAllText(Path.ChangeExtension(source, ".expected")));

    var model = Bind(source);
    var module = IrLowering.TryLowerModule(model);
    Assume.That(module, Is.Not.Null, $"{program}: outside the IR lowering's subset (docs/IR.md)");

    // the same pipeline the LLVM path runs - the back end sees optimized IR, not raw lowering
    var pipeline = IrMiddleEndPipeline.Standard();
    pipeline.RunOnModule(module!);
    Inliner.Run(module!);
    pipeline.RunOnModule(module!);
    GlobalDce.Run(module!);
    Assert.That(IrVerifier.Verify(module!), Is.Empty, "optimized IR failed verification");

    // A program that calls into ANOTHER OBJECT FILE cannot be built alone, and that is a property of
    // the program rather than of the back end: LINKDEMO declares AddInts%, Bump and Greet, which
    // MATHUNIT supplies. The DOS harness links the pair; this fixture compiles one file, so it says
    // so instead of reporting a link error as though the emitted C were wrong.
    var externals = module!.Functions
      .Where(f => f.IsDeclaration && !f.Name.StartsWith("rt_", StringComparison.Ordinal)
                                  && !f.Name.StartsWith("llvm.", StringComparison.Ordinal))
      .Select(f => f.Name).ToList();
    Assume.That(externals, Is.Empty,
      $"{program}: calls {string.Join(", ", externals)} from another object file, which this fixture does not link");

    var work = Path.Combine(Path.GetTempPath(), "pbc-c-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(work);
    try {
      var csource = Path.Combine(work, "prog.c");
      // The emitter DECLINING a construct it does not model is the same kind of answer as the
      // lowering declining a program outside its subset, three lines above - and a decline is not a
      // disagreement. Counting it as a failure makes "not implemented yet" indistinguishable from
      // "emitted C that behaves differently from the DOS golden", which is the only thing this
      // fixture exists to catch. Narrow on purpose: a compile error or a mismatched output still
      // fails, because those ARE disagreements - and so does any RAISE, which is neither.
      var emitted = CEmitter.TryEmit(module!, out var declined);
      if (emitted is null) {
        Assume.That(false, $"{program}: {declined}");
        return;
      }
      File.WriteAllText(csource, emitted);
      var exe = Path.Combine(work, "prog");
      var runtime = Path.Combine(_repoRoot, "runtime");
      var build = Run(_cc!, $"-std=c99 -O2 -I \"{runtime}\" -o \"{exe}\" \"{csource}\" \"{Path.Combine(runtime, "pbc_rt.c")}\" -lm", work, null);
      Assert.That(build.ExitCode, Is.Zero, $"C compilation failed:\n{build.Output}");

      var stdinFile = Path.ChangeExtension(source, ".IN");
      var run = Run(exe, "", work, File.Exists(stdinFile) ? File.ReadAllText(stdinFile) : null);
      Assert.That(Normalize(run.Output), Is.EqualTo(expected), $"{program}: C back end disagrees with the DOS golden");
    } finally {
      try { Directory.Delete(work, recursive: true); } catch (IOException) { /* best effort */ }
    }
  }

  [Test]
  public void Emit_GivenContainedLiterals_WhenPooledInTheMiddleEnd_ThenCPrintsTheOriginalSlices() {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    const string source = "PRINT \"Hallo World\":PRINT \"Test\":PRINT \"Hallo\":PRINT \"World\"";
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35),
      "T.BAS", Dialect.Pb35), Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty);
    var compiled = IrBackendModule.TryCompile(model, new() {
      Target = IrBackendTarget.C,
      Optimize = true,
    }, out var why);
    Assert.That(compiled, Is.Not.Null, why);
    var module = compiled!.Module;
    Assert.That(module.Globals.Where(g => g.Bytes is not null).Sum(g => g.Bytes!.Length), Is.EqualTo(15));
    var work = Path.Combine(Path.GetTempPath(), "pbc-c-pool-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(work);
    try {
      var csource = Path.Combine(work, "prog.c");
      File.WriteAllText(csource, CEmitter.Emit(module));
      var exe = Path.Combine(work, "prog.exe");
      var runtime = Path.Combine(_repoRoot, "runtime");
      var build = Run(_cc!,
        $"-std=c99 -O2 -I \"{runtime}\" -o \"{exe}\" \"{csource}\" \"{Path.Combine(runtime, "pbc_rt.c")}\" -lm",
        work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      var run = Run(exe, "", work, null);
      Assert.That(run.ExitCode, Is.Zero, run.Output);
      Assert.That(Normalize(run.Output), Is.EqualTo("Hallo World\nTest\nHallo\nWorld"));
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  [Test]
  public void Emit_GivenBinaryRecordAliases_WhenBuiltThroughCBackend_ThenRunsWithTheSharedRuntime() {
    var runtime = Path.Combine(_repoRoot, "runtime");
    var header = File.ReadAllText(Path.Combine(runtime, "pbc_rt.h"));
    var implementation = File.ReadAllText(Path.Combine(runtime, "pbc_rt.c"));
    Assert.Multiple(() => {
      foreach (var name in new[] { "rt_str_mkbyt", "rt_str_cvbyt", "rt_str_cvwrd", "rt_str_cve" }) {
        Assert.That(header, Does.Contain(name), $"portable runtime header does not declare {name}");
        Assert.That(implementation, Does.Contain(name), $"portable runtime does not define {name}");
      }
    });
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH - C back-end test skipped");
    const string source = """
      ok% = -1
      IF CVBYT(MKBYT$(200)) <> 200 THEN ok% = 0
      IF CVWRD(MKWRD$(50000)) <> 50000 THEN ok% = 0
      IF CVE(MKE$(2.5)) <> 2.5 THEN ok% = 0
      PRINT ok%
      """;
    var model = Binder.Bind(
      Parser.Parse(Lexer.Tokenize(source, "ALIASES.BAS", Dialect.Pb36), "ALIASES.BAS", Dialect.Pb36),
      Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model);
    Assert.That(module, Is.Not.Null);
    IrMiddleEndPipeline.Standard().RunOnModule(module!);

    var work = Path.Combine(Path.GetTempPath(), "pbc-c-alias-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(work);
    try {
      var csource = Path.Combine(work, "prog.c");
      File.WriteAllText(csource, CEmitter.Emit(module!));
      var exe = Path.Combine(work, "prog");
      var build = Run(_cc!,
        $"-std=c99 -O2 -I \"{runtime}\" -o \"{exe}\" \"{csource}\" \"{Path.Combine(runtime, "pbc_rt.c")}\" -lm",
        work, null);
      Assert.That(build.ExitCode, Is.Zero, $"C compilation failed:\n{build.Output}");

      var run = Run(exe, "", work, null);
      Assert.That(Normalize(run.Output), Is.EqualTo("-1"));
    } finally {
      try { Directory.Delete(work, recursive: true); } catch (IOException) { /* best effort */ }
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void NumaRuntime_GivenOddArrayAndDescendingCounter_ThenMatchesSequentialOracle(bool openMp) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    const string driver = """
      #include "pbc_parallel.c"
      #define TRIPS 20003
      static uint32_t values[TRIPS + 2];
      static int owners[TRIPS];
      static void body(int64_t counter) {
        int64_t i = (100000 - counter) / 3;
        values[i + 1] += (uint32_t)(i + 1);
      #ifdef _OPENMP
        owners[i] = omp_get_thread_num();
      #endif
      }
      int main(void) {
        rt_parallel_for_numa(100000, -3, TRIPS, values + 1, sizeof(values[0]), body);
      #if defined(__linux__) && defined(_OPENMP) && _OPENMP >= 201307
        long page = sysconf(_SC_PAGESIZE);
        if (page > 0 && omp_get_num_places() > 1 && omp_get_proc_bind() != omp_proc_bind_false) {
          for (int i = 1; i < TRIPS; ++i)
            if ((uintptr_t)(values + i) / page == (uintptr_t)(values + i + 1) / page
                && owners[i] != owners[i - 1]) return 3;
        }
        int nodes[] = {2, 4, 2, 4};
        if (pbc_numa_owner(0, 8, 4, nodes, 4) != 1) return 4;
        if (pbc_numa_owner(7, 8, 2, nodes, 4) != 0) return 5;
        if (pbc_numa_owner(4, 8, -1, nodes, 4) != 2) return 6;
      #endif
        rt_parallel_for_numa(100000, -3, TRIPS, values + 1, sizeof(values[0]), body);
        for (int i = 0; i < TRIPS; ++i)
          if (values[i + 1] != (uint32_t)(2 * (i + 1))) return 1;
        return values[0] != 0 || values[TRIPS + 1] != 0;
      }
      """;
    var work = Path.Combine(Path.GetTempPath(), "pbc-numa-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(work);
    try {
      var source = Path.Combine(work, "numa.c");
      var exe = Path.Combine(work, "numa.exe");
      var runtime = Path.Combine(_repoRoot, "runtime");
      var flags = openMp ? "-fopenmp" : "";
      if (openMp) {
        File.WriteAllText(source, "#include <omp.h>\nint main(void) { return omp_get_max_threads() < 1; }");
        var probe = Run(_cc!, $"-std=c99 {flags} -o \"{exe}\" \"{source}\"", work, null);
        Assume.That(probe.ExitCode, Is.Zero, "OpenMP unavailable: " + probe.Output);
      }
      File.WriteAllText(source, driver);
      var build = Run(_cc!, $"-std=c99 -O2 {flags} -I \"{runtime}\" -o \"{exe}\" \"{source}\"", work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      var run = Run(exe, "", work, null, openMp);
      Assert.That(run.ExitCode, Is.Zero, run.Output);
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  private static SemanticModel Bind(string path) {
    var name = Path.GetFileName(path);
    var text = File.ReadAllText(path);
    // the preprocessor, not the lexer - see BackendCoverageTests for what tokenizing directly costs
    var model = Binder.Bind(
      Parser.Parse(Preprocessor.Expand(path, new FileSourceProvider(), Dialect.Pb36), name, Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static (int ExitCode, string Output) Run(string file, string arguments, string workingDirectory, string? input,
      bool bindWorkers = false) {
    var psi = new ProcessStartInfo(file, arguments) {
      WorkingDirectory = workingDirectory,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      RedirectStandardInput = input is not null,
      UseShellExecute = false,
    };
    if (bindWorkers) {
      psi.Environment["OMP_NUM_THREADS"] = "4";
      psi.Environment["OMP_DYNAMIC"] = "FALSE";
      psi.Environment["OMP_PLACES"] = "cores";
      psi.Environment["OMP_PROC_BIND"] = "spread";
    }
    using var process = Process.Start(psi)!;
    if (input is not null) {
      process.StandardInput.Write(input);
      process.StandardInput.Close();
    }
    var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
    process.WaitForExit(60000);
    return (process.ExitCode, output);
  }

  /// <summary>Trailing blanks carry no meaning here - PB pads numerics with one, editors eat them.</summary>
  private static string Normalize(string text) =>
    string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).TrimEnd('\n');
}
