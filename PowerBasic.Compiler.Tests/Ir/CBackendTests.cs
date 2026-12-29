using System.Diagnostics;
using PowerBasic.Compiler.Cli;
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

  [TestCase(false)]
  [TestCase(true)]
  public void Pipeline_GivenPartialFinalChunk_WhenExecutedAsC_ThenMatchesSequentialOracle(bool openMp) {
    var compiler = openMp ? Locate("gcc") : _cc;
    Assume.That(compiler, Is.Not.Null, "no suitable C compiler on PATH");
    const int trips = 2051;
    var baseline = ParallelLoopVersioningTests.CreatePipelineFixture(trips);
    var optimized = ParallelLoopVersioningTests.CreatePipelineFixture(trips);
    Assert.That(PipelineParallelization.Run(optimized), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(optimized), Is.Empty);
    var driver = """
      #include <stdio.h>
      #ifdef _OPENMP
      #include <omp.h>
      #endif
      extern int32_t rt_parallel_should_run(int64_t);
      int main(void) {
        #ifdef _OPENMP
        omp_set_dynamic(0);
        omp_set_num_threads(3);
        if (!rt_parallel_should_run(2051)) return 2;
        #else
        if (rt_parallel_should_run(2051)) return 2;
        #endif
        for (int i = 0; i < 2059; ++i) {
          source[i] = (int8_t)(i % 256 - 128);
          destination[i] = 17;
        }
        f();
        for (int i = 0; i < 2059; ++i) {
          int8_t expected = i < 2051 ? (int8_t)(source[i] ^ 90) : 17;
          if (destination[i] != expected) return 1;
          printf("%d\n", (int)destination[i]);
        }
        return 0;
      }
      """;
    var work = Directory.CreateTempSubdirectory("pbc-pipeline-").FullName;
    try {
      var runtime = Path.Combine(_repoRoot, "runtime");
      var flags = openMp ? "-fopenmp" : "";
      string Execute(IrModule module, string name) {
        var source = Path.Combine(work, name + ".c");
        var executable = Path.Combine(work, name + ".exe");
        File.WriteAllText(source, CEmitter.Emit(module) + driver);
        var build = Run(compiler!,
          $"-std=c99 -O2 {flags} -I \"{runtime}\" -o \"{executable}\" \"{source}\" " +
          $"\"{Path.Combine(runtime, "pbc_parallel.c")}\"", work, null);
        Assert.That(build.ExitCode, Is.Zero, build.Output);
        var run = Run(executable, "", work, null);
        Assert.That(run.ExitCode, Is.Zero, run.Output);
        return run.Output;
      }
      Assert.That(Execute(optimized, "pipeline"), Is.EqualTo(Execute(baseline, "sequential")));
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  /// <summary>
  /// #1018: optimized LLVM output calls the borrowing string routines, inline functions for C, and links
  /// against pbc_rt.c all the same. The module's <c>main</c> is the <c>pb_main</c> that file calls.
  /// </summary>
  [Test]
  public void OptimizedLlvm_GivenStringViews_WhenLinkedWithTheRuntime_ThenRuns() {
    var clang = Locate("clang");
    Assume.That(clang, Is.Not.Null, "no clang on PATH");
    Assume.That(!OperatingSystem.IsWindows(), "pbc_rt.c needs unistd.h, which clang for Windows does not have");
    var work = Directory.CreateTempSubdirectory("pbc-llvm-").FullName;
    try {
      var source = Path.Combine(work, "V.BAS");
      var module = Path.Combine(work, "v.ll");
      var executable = Path.Combine(work, "v.exe");
      File.WriteAllText(source, """
        DIM a AS STRING, i AS INTEGER, n AS INTEGER
        a = "abcdef"
        FOR i = 1 TO 4
          a = a + CHR$(64 + i)
          n = n + LEN(a)
          IF MID$(a, i, 2) = "bc" THEN PRINT "hit"; i
          IF MID$(a, i, 2) < MID$(a, 3, 2) THEN PRINT "below"; i
          PRINT MID$(a, i, 3)
        NEXT
        PRINT n; LEN(a)
        """);
      using var log = new StringWriter();
      Assert.That(Driver.Run(["--dialect", "pb36", "--emit-llvm", source, "-O", module], log, log), Is.Zero, log.ToString());
      var text = File.ReadAllText(module);
      Assert.That(text, Does.Contain("@rt_str_len_borrow").And.Contain("@rt_print_strview"));
      File.WriteAllText(module, text.Replace("@main(", "@pb_main("));
      var runtime = Path.Combine(_repoRoot, "runtime");
      var build = Run(clang!, $"-w -I \"{runtime}\" -o \"{executable}\" \"{module}\" \"{Path.Combine(runtime, "pbc_rt.c")}\" -lm", work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      var run = Run(executable, "", work, null);
      Assert.That(run.Output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd()),
        Is.EqualTo(new[] { "below 1", "abc", "hit 2", "below 2", "bcd", "cde", "def", " 34  10" }));
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  [Test]
  public void GpuChain_GivenNoOpenMp_WhenExecutedAsC_ThenRetainsCpuResultAndLeavesOutputUntouchedOnDecline() {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    var fixture = AutomaticGpuOffloadTests.CreateLoop();
    Assert.That(AutomaticGpuOffload.Run(fixture.Module), Is.EqualTo(1));
    const string driver = """

      int main(void) {
        for (unsigned i = 0; i < 65536; ++i) {
          uint32_t av = UINT32_MAX - i;
          uint32_t bv = 2u * i + 1u;
          memcpy(a + i, &av, sizeof(av));
          memcpy(b + i, &bv, sizeof(bv));
          output[i] = -1;
        }
        if (rt_gpu_try_chain(a, b, output, 65536, 26833) != 0) return 1;
        for (unsigned i = 0; i < 65536; ++i)
          if (output[i] != -1) return 2;
        f();
        for (unsigned i = 0; i < 65536; ++i) {
          uint32_t av = UINT32_MAX - i, bv = 2u * i + 1u;
          uint32_t expected = ((((av + bv) - bv) * bv) & bv) ^ bv;
          uint32_t observed;
          memcpy(&observed, output + i, sizeof(observed));
          if (observed != expected) return 3;
        }
        return 0;
      }
      """;
    var work = Directory.CreateTempSubdirectory("pbc-gpu-fallback-").FullName;
    try {
      var source = Path.Combine(work, "gpu.c");
      File.WriteAllText(source, CEmitter.Emit(fixture.Module) + driver);
      var executable = Path.Combine(work, "gpu.exe");
      var runtime = Path.Combine(_repoRoot, "runtime");
      var build = Run(_cc!, $"-std=c99 -O2 -I \"{runtime}\" -o \"{executable}\" \"{source}\" " +
        $"\"{Path.Combine(runtime, "pbc_gpu.c")}\"", work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      var run = Run(executable, "", work, null);
      Assert.That(run.ExitCode, Is.Zero, run.Output);
    } finally {
      Directory.Delete(work, recursive: true);
    }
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

  [TestCase(IrBinaryOp.Add, 16)]
  [TestCase(IrBinaryOp.Mul, 16)]
  [TestCase(IrBinaryOp.And, 16)]
  [TestCase(IrBinaryOp.Or, 16)]
  [TestCase(IrBinaryOp.Xor, 16)]
  [TestCase(IrBinaryOp.Add, 32)]
  [TestCase(IrBinaryOp.Mul, 64)]
  public void Emit_GivenLargeReduction_WhenExecutedOnHost_ThenMatchesSequentialOutput(IrBinaryOp op, int bits) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    var module = ParallelReductionTests.BuildHostedReduction(op, IrType.Integer(bits));
    var sequential = CEmitter.Emit(module);
    Assert.That(ParallelLoopVersioning.Run(module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var parallel = CEmitter.Emit(module);

    var work = Path.Combine(Path.GetTempPath(), "pbc-reduction-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(work);
    try {
      var runtime = Path.Combine(_repoRoot, "runtime");
      var source = Path.Combine(work, "reduction.c");
      var executable = Path.Combine(work, "reduction.exe");
      var driver = """

        #include <stdio.h>
        #include <inttypes.h>
        #ifdef _OPENMP
        #include <omp.h>
        #endif
        int main(void) {
        #ifdef _OPENMP
          omp_set_dynamic(0);
          omp_set_num_threads(2);
          if (!rt_parallel_should_run(2048)) return 3;
        #endif
          printf("%" PRIu64 "\n", (uint64_t)(uintWIDTH_t)reduction());
          return 0;
        }
        """.Replace("WIDTH", bits.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
      var arguments = $"-std=c99 -O2 -I \"{runtime}\" -o \"{executable}\" \"{source}\" \"{Path.Combine(runtime, "pbc_parallel.c")}\"";
      File.WriteAllText(source, sequential + driver);
      var build = Run(_cc!, arguments, work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      var oracle = Run(executable, "", work, null);
      Assert.That(oracle.ExitCode, Is.Zero, oracle.Output);

      File.WriteAllText(source, parallel + driver);
      build = Run(_cc!, arguments, work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      var fallback = Run(executable, "", work, null);
      Assert.That(fallback.ExitCode, Is.Zero, fallback.Output);
      Assert.That(fallback.Output, Is.EqualTo(oracle.Output));

      // Probe OpenMP support separately so a real generated-code build failure is never skipped.
      File.WriteAllText(source, "#include <omp.h>\nint main(void) { return omp_get_max_threads() < 1; }");
      if (Run(_cc!, arguments + " -fopenmp", work, null).ExitCode != 0) {
        TestContext.WriteLine("OpenMP unavailable; sequential fallback verified.");
        return;
      }
      File.WriteAllText(source, parallel + driver);
      build = Run(_cc!, arguments + " -fopenmp", work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      var threaded = Run(executable, "", work, null);
      Assert.That(threaded.ExitCode, Is.Zero, threaded.Output);
      Assert.That(threaded.Output, Is.EqualTo(oracle.Output));
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  [TestCase("calls", false, false)]
  [TestCase("calls", true, false)]
  [TestCase("calls", false, true)]
  [TestCase("calls", true, true)]
  [TestCase("byref", false, false)]
  [TestCase("byref", true, false)]
  [TestCase("byref", false, true)]
  [TestCase("byref", true, true)]
  [TestCase("loops", false, false)]
  [TestCase("loops", true, false)]
  [TestCase("loops", false, true)]
  [TestCase("loops", true, true)]
  public void Emit_GivenIndependentTasks_WhenExecutedAsC_ThenMatchesSequentialOutput(
      string kind, bool optimize, bool openMp) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    var work = Directory.CreateTempSubdirectory("pbc-task-graph-").FullName;
    try {
      var runtime = Path.Combine(_repoRoot, "runtime");
      var flags = openMp ? "-fopenmp" : "";
      if (openMp) {
        var probe = Path.Combine(work, "probe.c");
        File.WriteAllText(probe, "#include <omp.h>\nint main(void) { return omp_get_max_threads() < 1; }");
        var probeResult = Run(_cc!, $"-fopenmp -o \"{Path.Combine(work, "probe.exe")}\" \"{probe}\"", work, null);
        Assume.That(probeResult.ExitCode, Is.Zero, "host C compiler does not provide OpenMP");
      }

      string? expected = null;
      foreach (var enabled in new[] { false, true }) {
        var (module, main, cells, answer) = CreateTaskFixture(kind);
        var observe = module.AddFunction(new IrFunction("observe", IrType.Void, [new IrArgument(IrType.Ptr, 0)]));
        var entry = main.Blocks.Single(block => block.Terminator is IrRet);
        entry.InsertBefore(new IrCall(IrType.Void, observe, [cells]), entry.Terminator!);

        IrMiddleEndPipeline.RunHostedModule(module, optimize, parallelLoops: enabled);
        Assert.That(IrVerifier.Verify(module), Is.Empty);
        Assert.That(module.FindFunction("rt_parallel_for") is not null, Is.EqualTo(enabled));

        var source = Path.Combine(work, "tasks.c");
        File.WriteAllText(source, CEmitter.Emit(module) + $$"""
          
          #include <stdio.h>
          #ifdef _OPENMP
          #include <omp.h>
          #endif
          void observe(void *memory) {
            int16_t *cells = (int16_t *)memory;
            for (int i = 0; i < {{cells.Count}}; ++i)
              printf("%s%d", i ? " " : "", (int)cells[i]);
            putchar('\n');
          }
          int main(void) {
          #ifdef _OPENMP
            omp_set_dynamic(0);
            omp_set_num_threads(2);
          #endif
            pb_main();
            pb_main();
            return 0;
          }
          """);
        var executable = Path.Combine(work, enabled ? "parallel.exe" : "serial.exe");
        var build = Run(_cc!, $"-std=c99 -O2 {flags} -I \"{runtime}\" -o \"{executable}\" \"{source}\" " +
          $"\"{Path.Combine(runtime, "pbc_parallel.c")}\"", work, null);
        Assert.That(build.ExitCode, Is.Zero, build.Output);
        var run = Run(executable, "", work, null);
        Assert.That(run.ExitCode, Is.Zero, run.Output);
        Assert.That(Normalize(run.Output), Is.EqualTo(answer));
        expected ??= run.Output;
        Assert.That(run.Output, Is.EqualTo(expected), "parallel output must be byte-identical to serial");
      }
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  private static (IrModule Module, IrFunction Main, IrGlobalVariable Cells, string Answer) CreateTaskFixture(string kind) {
    if (kind == "loops") {
      var (module, main) = TaskGraphExtractionTests.CreateLoops();
      return (module, main, module.FindGlobal("data")!, "1 1 1 1 1 1 1 1 0 0 0 0\n2 2 2 2 2 2 2 2 0 0 0 0");
    }
    if (kind == "byref") {
      var (module, main, _, data) = TaskGraphExtractionTests.CreateByRef();
      return (module, main, data, "1 1 1 1 0\n2 2 2 2 0");
    }
    var (calls, caller, _, _) = TaskGraphExtractionTests.Create();
    return (calls, caller, calls.FindGlobal("cells")!, "1 2 0\n2 4 0");
  }

  [TestCase(32, 32, false)]
  [TestCase(40, 30, true)]
  public void Emit_GivenCollapsedNest_WhenBothPathsExecute_ThenMatchesSequentialBytes(
      int outerTrips, int innerTrips, bool stepped) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    var (module, _, _, _) = ParallelLoopCollapseTests.CreateNest(outerTrips, innerTrips,
      liveCounters: true, stepped: stepped);
    var baseline = CEmitter.Emit(module);
    Assert.That(ParallelLoopVersioning.Run(module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var driver = """

      #include <stdarg.h>
      #include <stdio.h>
      static int force_parallel;
      static int callback_count;
      int32_t rt_parallel_should_run(int64_t trips) {
        return force_parallel && trips >= 1024;
      }
      void rt_parallel_for(int64_t first, int64_t step, int64_t trips, ...) {
        va_list args;
        va_start(args, trips);
        void (*body)(int64_t) = va_arg(args, void (*)(int64_t));
        va_end(args);
        /* Reverse order deliberately tests independence from sequential scheduling. */
        while (trips > 0) {
          body(first + --trips * step);
          ++callback_count;
        }
      }
      int main(int argc, char **argv) {
        force_parallel = argc > 1;
        f();
        if (force_parallel && callback_count != EXPECTED_TRIPS) return 1;
        if (!force_parallel && callback_count != 0) return 2;
        for (unsigned i = 0; i < sizeof(destination); ++i)
          printf("%02x", (unsigned)(uint8_t)destination[i]);
        printf(" %d %d", (int)finalOuter, (int)finalInner);
        return 0;
      }
      """;
    driver = driver.Replace("EXPECTED_TRIPS", (outerTrips * innerTrips).ToString(
      System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    var work = Directory.CreateTempSubdirectory("pbc-c-collapse-").FullName;
    try {
      var runtime = Path.Combine(_repoRoot, "runtime");
      var sequential = Build("sequential", baseline);
      var versioned = Build("versioned", CEmitter.Emit(module));
      var expected = Run(sequential, "", work, null);
      Assert.That(expected.ExitCode, Is.Zero, expected.Output);
      foreach (var arguments in new[] { "", "parallel" }) {
        var actual = Run(versioned, arguments, work, null);
        Assert.That(actual.ExitCode, Is.Zero, actual.Output);
        Assert.That(actual.Output, Is.EqualTo(expected.Output));
      }

      string Build(string name, string emitted) {
        var source = Path.Combine(work, name + ".c");
        var executable = Path.Combine(work, name + ".exe");
        File.WriteAllText(source, emitted + driver);
        var build = Run(_cc!, $"-std=c99 -O2 -I \"{runtime}\" -o \"{executable}\" \"{source}\"", work, null);
        Assert.That(build.ExitCode, Is.Zero, build.Output);
        return executable;
      }
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Emit_GivenPrivatePointerField_ThenDereferenceAndNullMatchOracle(bool optimize) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    var module = new IrModule("pointer_field");
    var fn = module.AddFunction(new IrFunction("ReadField", IrType.I16));
    var entry = fn.CreateBlock("entry");
    var region = entry.Append(new IrAlloca(IrType.I16) { Count = 2 });
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = IntPtr.Size + 2 });
    var target = entry.Append(new IrGep(region, new IrConstantInt(IrType.I32, 1), IrType.I16));
    var scalar = entry.Append(new IrGep(record, new IrConstantInt(IrType.I32, IntPtr.Size)));
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, 123), target));
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, 42), scalar));
    entry.Append(new IrStore(target, record));
    var loaded = entry.Append(new IrLoad(IrType.Ptr, record));
    var value = entry.Append(new IrLoad(IrType.I16, loaded));
    entry.Append(new IrStore(new IrNullPtr(), record));
    var nul = entry.Append(new IrLoad(IrType.Ptr, record));
    var isNull = entry.Append(new IrCmp(IrCmpPred.Eq, nul, new IrNullPtr()));
    var neighbor = entry.Append(new IrLoad(IrType.I16, scalar));
    var sum = entry.Append(new IrBinary(IrBinaryOp.Add, value, neighbor));
    entry.Append(new IrRet(entry.Append(new IrSelect(isNull, sum, new IrConstantInt(IrType.I16, -1)))));

    if (optimize)
      Assert.That(PointerCompression.Run(fn, IntPtr.Size * 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var work = Directory.CreateTempSubdirectory("pbc-c-pointer-field-").FullName;
    try {
      var source = Path.Combine(work, "pointer_field.c");
      File.WriteAllText(source, CEmitter.Emit(module) + "\nint main(void) { return ReadField() == 165 ? 0 : 1; }\n");
      var executable = Path.Combine(work, "pointer_field.exe");
      var runtime = Path.Combine(_repoRoot, "runtime");
      var build = Run(_cc!, $"-std=c99 -O0 -I \"{runtime}\" -o \"{executable}\" \"{source}\"", work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      Assert.That(Run(executable, "", work, null).ExitCode, Is.Zero,
        "dereference, neighboring value or null did not match the uncompressed result");
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  // O0317: the O0312 runtime keeps no shared per-worker partial array, because its OpenMP
  // reduction clause gives every thread a private accumulator. Pin that premise: the runtime must
  // still use the clause, and the clause must place each thread's partial on its own cache line.
  [Test]
  public void FalseSharing_GivenReductionRuntime_ThenWorkerPartialsOccupyDistinctCacheLines() {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    var runtime = File.ReadAllText(Path.Combine(_repoRoot, "runtime", "pbc_parallel.c"));
    Assert.That(runtime, Does.Contain("omp parallel for schedule(static) reduction(op:result)"));
    var line = FalseSharingAvoidance.HostedTarget.CacheLineBytes;
    var driver = """
      #include <omp.h>
      #include <stdint.h>
      #define WORKERS 4
      static uintptr_t where[WORKERS];
      int main(void) {
        uint64_t result = 0;
        int64_t ordinal;
        omp_set_dynamic(0);
        omp_set_num_threads(WORKERS);
      #pragma omp parallel for schedule(static) reduction(+:result)
        for (ordinal = 0; ordinal < 4096; ++ordinal) {
          where[omp_get_thread_num()] = (uintptr_t)&result;
          result += (uint64_t)ordinal;
        }
        if (result != 4096u * 4095u / 2u) return 1;
        for (int i = 0; i < WORKERS; ++i)
          for (int j = i + 1; j < WORKERS; ++j)
            if (!where[i] || !where[j] || where[i] / LINE == where[j] / LINE) return 2;
        return 0;
      }
      """.Replace("LINE", line.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    var work = Directory.CreateTempSubdirectory("pbc-false-sharing-").FullName;
    try {
      var source = Path.Combine(work, "partials.c");
      var executable = Path.Combine(work, "partials.exe");
      File.WriteAllText(source, "#include <omp.h>\nint main(void) { return omp_get_max_threads() < 1; }");
      var probe = Run(_cc!, $"-std=c99 -fopenmp -o \"{executable}\" \"{source}\"", work, null);
      Assume.That(probe.ExitCode, Is.Zero, "OpenMP unavailable: " + probe.Output);
      File.WriteAllText(source, driver);
      var build = Run(_cc!, $"-std=c99 -O2 -fopenmp -o \"{executable}\" \"{source}\"", work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      var run = Run(executable, "", work, null);
      Assert.That(run.ExitCode, Is.Zero, run.Output);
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

  [TestCase("PRINT \"Hallo World\":PRINT \"Test\":PRINT \"Hallo\":PRINT \"World\"", 15, "Hallo World\nTest\nHallo\nWorld")]
  [TestCase("PRINT \"ABCDEF\":PRINT \"DEFGHI\":PRINT \"GHIX\"", 10, "ABCDEF\nDEFGHI\nGHIX")]
  public void Emit_GivenOverlappingLiterals_WhenPooledInTheMiddleEnd_ThenCPrintsTheOriginalSlices(
      string source, int bytes, string expected) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35),
      "T.BAS", Dialect.Pb35), Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty);
    var compiled = IrBackendModule.TryCompile(model, new() {
      Target = IrBackendTarget.C,
      Optimize = true,
    }, out var why);
    Assert.That(compiled, Is.Not.Null, why);
    var module = compiled!.Module;
    Assert.That(module.Globals.Where(g => g.Bytes is not null).Sum(g => g.Bytes!.Length), Is.EqualTo(bytes));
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
      Assert.That(Normalize(run.Output), Is.EqualTo(expected));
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

  /// <summary>Positions, records, LOC, SEEK and EOF by the file's mode; the expected lines were read off PBC 3.50 (#1005).</summary>
  [Test]
  public void Emit_GivenFilesOfEveryMode_WhenBuiltThroughCBackend_ThenTheyMatchPbc() {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH - C back-end test skipped");
    const string source = """
      DEFINT A-Z
      OPEN "B.DAT" FOR BINARY AS #1
      PUT$ #1, "0123456789" : PRINT LOC(1); SEEK(1); LOF(1); EOF(1)
      GET #1, 0, i : PRINT i; LOC(1)
      GET #1, 9, i : PRINT i; LOC(1); EOF(1)
      SEEK #1, 3 : PRINT SEEK(1); EOF(1)
      CLOSE #1
      OPEN "R.DAT" FOR RANDOM AS #1 LEN = 12
      k& = 7
      PUT #1, , k& : PRINT LOC(1); SEEK(1)
      PUT #1, 5, k& : PRINT LOC(1); SEEK(1)
      GET #1, 1, k& : PRINT k&; LOC(1); EOF(1)
      GET #1, 6, k& : PRINT k&; LOC(1); EOF(1)
      CLOSE #1
      OPEN "S.TXT" FOR OUTPUT AS #1
      PRINT #1, STRING$(130, "a"); : PRINT LOC(1); SEEK(1)
      CLOSE #1
      OPEN "S.TXT" FOR INPUT AS #1
      a$ = INPUT$(129, #1) : PRINT LEN(a$); LOC(1); EOF(1)
      a$ = INPUT$(1, #1) : PRINT a$; EOF(1)
      CLOSE #1
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "FILES.BAS", Dialect.Pb36), "FILES.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model);
    Assert.That(module, Is.Not.Null);
    IrMiddleEndPipeline.Standard().RunOnModule(module!);

    var runtime = Path.Combine(_repoRoot, "runtime");
    var work = Path.Combine(Path.GetTempPath(), "pbc-c-files-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(work);
    try {
      var csource = Path.Combine(work, "prog.c");
      File.WriteAllText(csource, CEmitter.Emit(module!));
      var exe = Path.Combine(work, "prog");
      var build = Run(_cc!, $"-std=c99 -O2 -I \"{runtime}\" -o \"{exe}\" \"{csource}\" \"{Path.Combine(runtime, "pbc_rt.c")}\" -lm", work, null);
      Assert.That(build.ExitCode, Is.Zero, $"C compilation failed:\n{build.Output}");
      var lines = Run(exe, "", work, null).Output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').Select(line => line.TrimEnd());
      Assert.That(lines, Is.EqualTo(new[] {
        " 10  10  10  0", " 12592  2", " 57  10 -1", " 3  0", " 1  2", " 5  6", " 7  1  0", " 0  6 -1", " 1  130", " 129  1  0", "a-1",
      }));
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

  private static readonly Dialect[] _scanDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_scanDialects))]
  [Category("Slow")]
  public void Emit_GivenPortablePrefixScan_ThenEveryDialectAndOptimizerModeMatchesSerialOutput(Dialect dialect) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    const int trips = 1025;
    // The line-numbered subset also runs in BASICA/GW. XOR has exact integer
    // semantics in both families and does not rely on FP rounding or overflow.
    const string source = """
      10 DIM A%(1025), T%(1025)
      20 FOR I% = 1 TO 1025
      30 A%(I%) = I%
      40 NEXT I%
      50 T%(0) = 7
      60 FOR I% = 1 TO 1025
      70 T%(I%) = T%(I% - 1) XOR A%(I%)
      80 NEXT I%
      90 FOR I% = 0 TO 1025
      100 PRINT T%(I%)
      110 NEXT I%
      120 END
      """;
    var work = Directory.CreateTempSubdirectory("pbc-dialect-scan-").FullName;
    try {
      var csource = Path.Combine(work, "scan.c");
      var executable = Path.Combine(work, "scan.exe");
      var runtime = Path.Combine(_repoRoot, "runtime");
      // Probe OpenMP support before selecting compiler flags, as in the
      // dedicated runtime tests. The non-OpenMP build exercises the guard.
      File.WriteAllText(csource, "#include <omp.h>\nint main(void) { return omp_get_max_threads() < 1; }");
      var probe = Run(_cc!, $"-std=c99 -fopenmp -o \"{executable}\" \"{csource}\"", work, null);
      var flags = probe.ExitCode == 0 ? "-fopenmp" : "";
      string Execute(bool optimize, bool parallel) {
        var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "SCAN.BAS", dialect),
          "SCAN.BAS", dialect), dialect);
        Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
        var compiled = IrBackendModule.TryCompile(model, new() {
          Target = IrBackendTarget.C,
          Optimize = optimize,
          RecoverIntegerArithmetic = optimize,
          PrepareParallelLoops = parallel,
        }, out var why);
        Assert.That(compiled, Is.Not.Null, why);
        File.WriteAllText(csource, CEmitter.Emit(compiled!.Module));
        var build = Run(_cc!, $"-std=c99 -O2 {flags} -I \"{runtime}\" -o \"{executable}\" \"{csource}\" "
          + $"\"{Path.Combine(runtime, "pbc_rt.c")}\" \"{Path.Combine(runtime, "pbc_parallel.c")}\" -lm",
          work, null);
        Assert.That(build.ExitCode, Is.Zero, build.Output);
        var run = Run(executable, "", work, null, openMpThreads: 3);
        Assert.That(run.ExitCode, Is.Zero, run.Output);
        return run.Output;
      }

      var serial = Execute(optimize: false, parallel: false);
      var expected = new int[trips + 1];
      expected[0] = 7;
      for (var i = 1; i <= trips; ++i)
        expected[i] = expected[i - 1] ^ i;
      Assert.That(Normalize(serial).Split('\n').Select(line =>
        int.Parse(line, System.Globalization.CultureInfo.InvariantCulture)), Is.EqualTo(expected),
        "the faithful output must itself agree with the independent prefix calculation");
      Assert.That(Execute(optimize: false, parallel: true), Is.EqualTo(serial),
        "parallel preparation changed the faithful output");
      Assert.That(Execute(optimize: true, parallel: true), Is.EqualTo(serial),
        "optimized hosted output differs byte-for-byte from faithful output");
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Emit_GivenVersionedPrefixScan_ThenBothPathsMatchEverySerialPrefix(bool openMp) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    const int trips = 1025;
    var module = new IrModule("scan-parity");
    var input = module.AddGlobal(new IrGlobalVariable("scan_input", IrType.U32) { Count = trips + 2 });
    var output = module.AddGlobal(new IrGlobalVariable("scan_output", IrType.U32) { Count = trips + 2 });
    var fn = module.AddFunction(new IrFunction("scan_prefix", IrType.Void));
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(head));
    var counter = head.AppendPhi(new IrPhi(IrType.I32));
    var test = head.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I32, trips + 1)));
    head.Append(new IrCondBr(test, body, exit));
    var builder = new IrBuilder(body);
    var previousIndex = builder.Add(counter, new IrConstantInt(IrType.I32, -1));
    var previous = builder.Load(IrType.U32, builder.Gep(output, previousIndex, IrType.U32));
    var current = builder.Load(IrType.U32, builder.Gep(input, counter, IrType.U32));
    builder.Store(builder.Add(previous, current), builder.Gep(output, counter, IrType.U32));
    var next = builder.Add(counter, new IrConstantInt(IrType.I32, 1));
    builder.Br(head);
    new IrBuilder(exit).Ret();
    counter.AddIncoming(new IrConstantInt(IrType.I32, 1), entry);
    counter.AddIncoming(next, body);

    Assert.That(ParallelPrefixScan.RunHosted(module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var work = Directory.CreateTempSubdirectory("pbc-emitted-scan-").FullName;
    try {
      var source = Path.Combine(work, "scan.c");
      var executable = Path.Combine(work, "scan.exe");
      var flags = openMp ? "-fopenmp" : "";
      if (openMp) {
        File.WriteAllText(source, "#include <omp.h>\nint main(void) { return omp_get_max_threads() < 1; }");
        var probe = Run(_cc!, $"-std=c99 {flags} -o \"{executable}\" \"{source}\"", work, null);
        Assume.That(probe.ExitCode, Is.Zero, "host C compiler lacks OpenMP: " + probe.Output);
      }

      File.WriteAllText(source, CEmitter.Emit(module) + """
        
        #ifdef _OPENMP
        #include <omp.h>
        #endif

        static int check_scan(void) {
          uint32_t expected = UINT32_MAX - 7;
          scan_output[0] = expected;
          scan_output[1026] = 123;
          for (int i = 1; i <= 1025; ++i) {
            scan_input[i] = UINT32_MAX - (uint32_t)i;
            scan_output[i] = 0;
          }
          scan_prefix();
          for (int i = 1; i <= 1025; ++i) {
            expected += scan_input[i];
            if (scan_output[i] != expected) return 1;
          }
          return scan_output[0] != UINT32_MAX - 7 || scan_output[1026] != 123;
        }

        int main(void) {
        #ifdef _OPENMP
          omp_set_dynamic(0);
          omp_set_num_threads(1);
        #endif
          if (check_scan()) return 1;
        #ifdef _OPENMP
          omp_set_num_threads(3);
          if (!rt_parallel_should_run(1025)) return 2;
          if (check_scan()) return 3;
        #endif
          return 0;
        }
        """);
      var runtime = Path.Combine(_repoRoot, "runtime");
      var build = Run(_cc!, $"-std=c99 -O2 {flags} -I \"{runtime}\" -o \"{executable}\" \"{source}\" "
        + $"\"{Path.Combine(runtime, "pbc_parallel.c")}\"", work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      var run = Run(executable, "", work, null);
      Assert.That(run.ExitCode, Is.Zero, run.Output);
    } finally {
      Directory.Delete(work, recursive: true);
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void ParallelScan_GivenUnevenChunksAndNonzeroSeed_ThenEveryPrefixMatchesSerial(bool openMp) {
    Assume.That(_cc, Is.Not.Null, "no C compiler on PATH");
    var work = Directory.CreateTempSubdirectory("pbc-c-scan-").FullName;
    try {
      var source = Path.Combine(work, "scan.c");
      var executable = Path.Combine(work, "scan.exe");
      var flags = openMp ? "-fopenmp" : "";
      if (openMp) {
        File.WriteAllText(source, "#include <omp.h>\nint main(void) { return omp_get_max_threads() < 1; }");
        var probe = Run(_cc!, $"-std=c99 {flags} -o \"{executable}\" \"{source}\"", work, null);
        Assume.That(probe.ExitCode, Is.Zero, "host C compiler lacks OpenMP: " + probe.Output);
      }

      File.WriteAllText(source, """
        #include <stdint.h>
        #ifdef _OPENMP
        #include <omp.h>
        #endif

        extern int32_t rt_parallel_should_run(int64_t);
        extern void rt_parallel_scan(void *, void *, int64_t, int32_t, int32_t);
        enum { trips = 1025 };

        static uint64_t serial(int op, uint64_t prefix, uint64_t value) {
          if (op == 0) return prefix + value;
          if (op == 1) return prefix * value;
          if (op == 2) return prefix & value;
          if (op == 3) return prefix | value;
          return prefix ^ value;
        }

        #define CHECK(T) do { \
          T input[trips + 2], output[trips + 2]; \
          for (int i = 0; i < trips + 2; ++i) input[i] = (T)(UINT64_MAX - 2 * (uint64_t)i); \
          for (int op = 0; op < 5; ++op) { \
            T seed = (T)(UINT64_MAX - 6), expected = seed; \
            output[0] = seed; output[trips + 1] = (T)123; \
            rt_parallel_scan(input + 2, output + 1, trips, sizeof(T), op); \
            for (int i = 0; i < trips; ++i) { \
              expected = (T)serial(op, expected, input[i + 2]); \
              if (output[i + 1] != expected) return 1; \
            } \
            if (output[0] != seed || output[trips + 1] != (T)123) return 2; \
          } \
        } while (0)

        int main(void) {
        #ifdef _OPENMP
          omp_set_dynamic(0);
          omp_set_num_threads(3);
          if (!rt_parallel_should_run(trips)) return 3;
          omp_set_num_threads(1);
          if (rt_parallel_should_run(trips)) return 4;
          omp_set_num_threads(3);
        #else
          if (rt_parallel_should_run(trips)) return 5;
        #endif
          if (rt_parallel_should_run(1023)) return 6;
          CHECK(uint8_t);
          CHECK(uint16_t);
          CHECK(uint32_t);
          CHECK(uint64_t);
          return 0;
        }
        """);
      var runtime = Path.Combine(_repoRoot, "runtime", "pbc_parallel.c");
      var build = Run(_cc!, $"-std=c99 -O2 {flags} -o \"{executable}\" \"{source}\" \"{runtime}\"",
        work, null);
      Assert.That(build.ExitCode, Is.Zero, build.Output);
      var run = Run(executable, "", work, null);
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
      bool bindWorkers = false, int? openMpThreads = null) {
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

    if (openMpThreads is { } threads) {
      psi.Environment["OMP_NUM_THREADS"] = threads.ToString(System.Globalization.CultureInfo.InvariantCulture);
      psi.Environment["OMP_DYNAMIC"] = "FALSE";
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
