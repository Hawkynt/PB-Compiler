using System.Diagnostics;
using System.Runtime.Intrinsics.X86;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Backend.X86Native;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;
using PowerBasic.Compiler.Emit.Elf;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Runtime;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class ScatterStoresTests {

  private static IrConstantInt I(int value) => new(IrType.I32, value);

  private static IrModule Loop(int count, string indices = "increasing", bool alias = false, bool words = false) {
    var module = new IrModule("scatter");
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var type = words ? IrType.I16 : IrType.I32;
    var width = words ? 2 : 4;
    var positions = Enumerable.Range(0, count).Select(i => 2 * i + 1).ToArray();
    if (indices == "duplicate")
      positions[15] = positions[14];
    if (indices == "descending")
      (positions[16], positions[17]) = (positions[17], positions[16]);
    var index = module.AddGlobal(new IrGlobalVariable("indices", IrType.I32) {
      Count = count, Bytes = positions.SelectMany(i => BitConverter.GetBytes(i)).ToArray(),
    });
    var destination = module.AddGlobal(new IrGlobalVariable("destination", type) {
      Count = 2 * count, Bytes = Enumerable.Repeat((byte)0xA5, 2 * count * width).ToArray(),
    });
    var source = alias ? destination : module.AddGlobal(new IrGlobalVariable("source", type) {
      Count = count, Bytes = Enumerable.Range(0, count)
        .SelectMany(i => words ? BitConverter.GetBytes((short)(i * 13 - 400)) : BitConverter.GetBytes(i * 13 - 400))
        .ToArray(),
    });
    var final = module.AddGlobal(new IrGlobalVariable("final", IrType.I32));
    var write = module.AddFunction(new IrFunction("sys_write", IrType.I32,
      [new IrArgument(IrType.I32, 0), new IrArgument(IrType.Ptr, 1), new IrArgument(IrType.I32, 2)]));
    var entry = main.CreateBlock("entry");
    var header = main.CreateBlock("header");
    var body = main.CreateBlock("body");
    var exit = main.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I32));
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, I(count)));
    header.Append(new IrCondBr(test, body, exit));
    var builder = new IrBuilder(body);
    var position = builder.Load(IrType.I32, builder.Gep(index, builder.Shl(counter, I(2))));
    var value = builder.Load(type, builder.Gep(source, builder.Mul(counter, I(width))));
    builder.Store(value, builder.Gep(destination, builder.Mul(position, I(width))));
    var next = builder.Add(counter, I(1));
    builder.Br(header);
    counter.AddIncoming(I(0), entry);
    counter.AddIncoming(next, body);
    builder = new IrBuilder(exit);
    builder.Store(counter, final);
    builder.Call(IrType.I32, write, I(1), destination, I(2 * count * width));
    builder.Call(IrType.I32, write, I(1), final, I(4));
    builder.Ret();
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    return module;
  }

  private static X86NativeCompiler.Program Compile(IrModule module, X86Machine machine, bool optimize = true,
      bool speed = true, string cpu = "AVX512") {
    var options = new IrBackendOptions {
      Optimize = optimize, OptimizeForSpeed = speed, RuntimeTarget = RuntimeTarget.For(cpu),
    };
    var program = X86NativeCompiler.TryCompile(module, machine, options, out var declined);
    Assert.That(program, Is.Not.Null, declined);
    return program!;
  }

  private static bool HasScatter(X86NativeCompiler.Program program) {
    var bytes = program.Assembler.Text.ToArray();
    return bytes.AsSpan().IndexOf(new byte[] { 0x62, 0xF2, 0x7D, 0x49, 0xA0, 0x0C, 0x83 }) >= 0;
  }

  [TestCase(X86Machine.I386)]
  [TestCase(X86Machine.Amd64)]
  public void Emit_GivenIndependentLongScatterWithTail_ThenEmitsVsib(X86Machine machine) {
    var program = Compile(Loop(35), machine);
    Assert.That(HasScatter(program), Is.True);
    Assert.That(program.Assembler.Text.ToArray().AsSpan()
      .IndexOf(new byte[] { 0xC5, 0xF4, 0x46, 0xC9 }), Is.GreaterThanOrEqualTo(0), "reset K1 before scatter");
  }

  [Test]
  public void Emit_GivenStrengthReducedByteOffsets_ThenStillScatters() {
    var module = Loop(35);
    var main = module.Functions.Single(function => function.Name == "main");
    Assert.That(InductionVariableSimplification.Run(main), Is.GreaterThan(0));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var fast = Compile(module, X86Machine.Amd64);
    Assert.That(HasScatter(fast), Is.True);
    if (OperatingSystem.IsLinux() && Environment.Is64BitProcess && Avx512F.IsSupported)
      Assert.That(Run(fast), Is.EqualTo(Run(Compile(module, X86Machine.Amd64, optimize: false))));
  }

  [TestCase(31, false, false, true, true, "AVX512")]
  [TestCase(35, true, false, true, true, "AVX512")]
  [TestCase(35, false, true, true, true, "AVX512")]
  [TestCase(35, false, false, false, true, "AVX512")]
  [TestCase(35, false, false, true, false, "AVX512")]
  [TestCase(35, false, false, true, true, "AVX2")]
  public void Emit_GivenUnqualifiedLoop_ThenStaysScalar(int count, bool alias, bool words, bool optimize,
      bool speed, string cpu) {
    Assert.That(HasScatter(Compile(Loop(count, alias: alias, words: words), X86Machine.Amd64,
      optimize, speed, cpu)), Is.False);
  }

  [TestCase("increasing", 32)]
  [TestCase("increasing", 35)]
  [TestCase("duplicate", 35)]
  [TestCase("descending", 35)]
  public void Execute_GivenGuardedScatter_ThenAllBytesAndFinalCounterMatchScalar(string indices, int count) {
    Assume.That(OperatingSystem.IsLinux() && Environment.Is64BitProcess, "native x64 Linux executables");
    if (indices == "increasing")
      Assume.That(Avx512F.IsSupported, "actual AVX-512F hardware and OS state required for the fast path");
    var module = Loop(count, indices);
    var fast = Compile(module, X86Machine.Amd64);
    Assert.That(HasScatter(fast), Is.True);
    var scalar = Compile(module, X86Machine.Amd64, optimize: false);
    Assert.That(Run(fast), Is.EqualTo(Run(scalar)));
  }

  [TestCase("increasing")]
  [TestCase("duplicate")]
  [TestCase("descending")]
  public void Execute_GivenEarlyScatterPrefixAndScalarOptimization_ThenResultMatchesOriginal(string indices) {
    var module = Loop(35, indices);
    IrMiddleEndPipeline.RunHostedModule(module, optimize: true, optimizeForSpeed: true,
      prepareScatterStores: true);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var optimized = Compile(module, X86Machine.Amd64);
    Assert.That(HasScatter(optimized), Is.True, "the native prefix must survive scalar optimization");
    Assume.That(OperatingSystem.IsLinux() && Environment.Is64BitProcess, "native x64 Linux executables");
    if (indices == "increasing")
      Assume.That(Avx512F.IsSupported, "actual AVX-512F hardware and OS state required for the fast path");
    var scalar = Compile(Loop(35, indices), X86Machine.Amd64, optimize: false);
    Assert.That(Run(optimized), Is.EqualTo(Run(scalar)));
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Compile_GivenBasicLongScatter_ThenCpuAndOptimizationSelectTheFastPath(string machine) {
    const string source = """
      DIM i&, idx&(0 TO 34), src&(0 TO 34), dst&(0 TO 69)
      FOR i& = 0 TO 34
        idx&(i&) = 2 * i& + 1
        src&(i&) = i& * 13 - 400
      NEXT i&
      FOR i& = 0 TO 34
        dst&(idx&(i&)) = src&(i&)
      NEXT i&
      PRINT i&
      FOR i& = 0 TO 69
        PRINT dst&(i&)
      NEXT i&
      END
      """;
    var work = Directory.CreateTempSubdirectory("pbc-scatter-source-");
    try {
      var input = Path.Combine(work.FullName, "scatter.bas");
      var output = Path.Combine(work.FullName, "scatter");
      byte[] Build(string cpu, string optimization, string bounds = "OFF") {
        File.WriteAllText(input, $"$CPU 80586 {cpu}\n$OPTIMIZE {optimization}\n$ERROR BOUNDS {bounds}\n" + source);
        using var errors = new StringWriter();
        Assert.That(Driver.Run(["--dialect", "pb36", "--platform", machine, "-O", output, input],
          TextWriter.Null, errors), Is.Zero, errors.ToString());
        return File.ReadAllBytes(output);
      }
      byte[] opcode = [0x62, 0xF2, 0x7D, 0x49, 0xA0, 0x0C, 0x83];
      Assert.That(Build("AVX512", "SPEED").AsSpan().IndexOf(opcode), Is.GreaterThanOrEqualTo(0));
      Assert.That(Build("AVX2", "SPEED").AsSpan().IndexOf(opcode), Is.EqualTo(-1));
      Assert.That(Build("AVX512", "OFF").AsSpan().IndexOf(opcode), Is.EqualTo(-1));
      Assert.That(Build("AVX512", "SPEED", "ON").AsSpan().IndexOf(opcode), Is.EqualTo(-1));
    } finally {
      work.Delete(recursive: true);
    }
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenPortableIntegerScatter_ThenBothOptimizationModesRetainScalarOrdering(Dialect dialect) {
    const string source = """
      10 DIM I%(34), S%(34), D%(69)
      20 FOR J% = 1 TO 34
      30 I%(J%) = J% * 2
      40 S%(J%) = J% + 100
      50 NEXT J%
      60 I%(16) = I%(15)
      70 FOR J% = 1 TO 34
      80 D%(I%(J%)) = S%(J%)
      90 NEXT J%
      100 PRINT D%(30) + D%(32) + D%(68) + J%
      110 END
      """;
    string RunMode(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }
    var scalar = RunMode(false);
    Assert.That(scalar.Trim(), Is.EqualTo("285")); // 116 + 0 + 134 + 35
    Assert.That(RunMode(true), Is.EqualTo(scalar));
  }

  private static byte[] Run(X86NativeCompiler.Program program) {
    var work = Directory.CreateTempSubdirectory("pbc-scatter-");
    try {
      var executable = Path.Combine(work.FullName, "prog");
      File.WriteAllBytes(executable, ElfWriter.Executable(program));
      if (OperatingSystem.IsLinux())
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
      using var process = Process.Start(new ProcessStartInfo(executable) {
        RedirectStandardOutput = true, UseShellExecute = false,
      })!;
      using var bytes = new MemoryStream();
      process.StandardOutput.BaseStream.CopyTo(bytes);
      Assert.That(process.WaitForExit(TimeSpan.FromSeconds(30)), Is.True);
      Assert.That(process.ExitCode, Is.Zero);
      return bytes.ToArray();
    } finally {
      work.Delete(recursive: true);
    }
  }
}
