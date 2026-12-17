using System.Diagnostics;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class BitPlaneDialectTests {
  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  private const string Source = """
    DIM a%(0 TO 34), b%(0 TO 34)
    a%(0) = -1
    a%(16) = -1
    a%(32) = -1
    b%(0) = -1
    b%(34) = -1
    FOR i% = 1 TO 33
      b%(i%) = a%(i%-1) XOR a%(i%+1)
    NEXT i%
    PRINT i%
    FOR j% = 0 TO 34
      PRINT b%(j%)
    NEXT j%
    END
    """;

  private const string LargeSource = """
      DIM a%(0 TO 999), b%(0 TO 999)
      a%(0) = -1
      a%(16) = -1
      a%(999) = -1
      FOR i% = 1 TO 998
        b%(i%) = a%(i%-1) XOR a%(i%+1)
      NEXT i%
      PRINT b%(15); b%(17); b%(998); i%
      END
      """;

  [TestCase(IrBackendTarget.X86_32)]
  [TestCase(IrBackendTarget.X64)]
  public void BooleanNeighbours_GivenBasicSource_ThenNativePipelinePacksItsArrays(IrBackendTarget target) {
    IrModule Compile(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(LargeSource, "TEST.BAS", Dialect.Pb36),
        "TEST.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var compiled = IrBackendModule.TryCompile(model, new IrBackendOptions {
        Target = target, Optimize = optimize, RecoverIntegerArithmetic = true,
        PortableRuntimeHeapBytes = 1 << 16,
      }, out var declined);
      Assert.That(compiled, Is.Not.Null, declined);
      return compiled!.Module;
    }
    var baseline = Compile(false).FindFunction("main")!;
    var optimized = Compile(true).FindFunction("main")!;
    Assert.Multiple(() => {
      Assert.That(baseline.AllInstructions.OfType<IrAlloca>().Count(a => a.Count == 1000), Is.EqualTo(2));
      Assert.That(optimized.AllInstructions.OfType<IrAlloca>().Count(a => a.Count == 63 && a.Allocated == IrType.I16),
        Is.EqualTo(2), "the optimizer must change the representation, not merely preserve output");
      Assert.That(optimized.AllInstructions.OfType<IrAlloca>().Any(a => a.Count == 1000), Is.False);
      Assert.That(IrVerifier.Verify(optimized), Is.Empty);
    });
  }

  [Test]
  public void BooleanNeighbours_Given8086Source_ThenTheRoutedFrameUsesPackedWords() {
    string Run(bool optimize, out IrFunction main) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize("$CPU 8086\n" + LargeSource, "TEST.BAS", Dialect.Pb36),
        "TEST.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      main = generator.BackendModuleForTesting!.FindFunction("main")!;
      return Cpu8086.Run(image).Output;
    }
    var baseline = Run(false, out var plain);
    Assert.That(Run(true, out var packed), Is.EqualTo(baseline));
    Assert.That(baseline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse),
      Is.EqualTo(new[] { -1, -1, -1, 999 }));
    Assert.That(plain.AllInstructions.OfType<IrAlloca>().Count(a => a.Count == 1000), Is.EqualTo(2));
    Assert.That(packed.AllInstructions.OfType<IrAlloca>().Count(a => a.Count == 63 && a.Allocated == IrType.I16),
      Is.EqualTo(2), "the routed 8086 frame must use the packed layout");
  }

  private static int[] Expected() {
    var values = new int[35];
    values[0] = values[16] = values[32] = -1;
    return [34, -1, .. Enumerable.Range(1, 33).Select(i => values[i - 1] ^ values[i + 1]), -1];
  }

  private static void AssertScalarOracle(string output) {
    var numbers = output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
      .Select(int.Parse).ToArray();
    Assert.That(numbers, Is.EqualTo(Expected()));
  }

  [TestCaseSource(nameof(_dialects))]
  public void BooleanNeighbours_GivenAnyDialect_ThenBothModesMatchTheScalarOracle(Dialect dialect) {
    // Numbered statements and implicit zero lower bounds are portable to BASICA and GW-BASIC.
    var source = string.Join("\n", Source.Replace("(0 TO ", "(").Split('\n')
      .Select((line, index) => $"{(index + 1) * 10} {line.TrimStart()}"));
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "TEST.BAS", dialect), "TEST.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var execution = Cpu8086.Run(image);
      Assert.That(execution.ExitCode, Is.Zero);
      return execution.Output;
    }
    var baseline = Run(false);
    AssertScalarOracle(baseline);
    Assert.That(Run(true), Is.EqualTo(baseline));
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  public void BooleanNeighbours_GivenFlatNativeTarget_ThenBothModesMatchTheScalarOracle(string platform) {
    Assume.That(OperatingSystem.IsLinux(), "the executables are Linux programs");
    var work = Directory.CreateTempSubdirectory("pbc-bitplane-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, Source);
      string Run(bool optimize) {
        var stderr = new StringWriter();
        var code = Driver.Run(["--dialect", "pb36", "--platform", platform,
          optimize ? "--optimize" : "--no-optimize", path], TextWriter.Null, stderr);
        Assert.That(code, Is.Zero, stderr.ToString());
        using var process = Process.Start(new ProcessStartInfo(Path.ChangeExtension(path, null)) {
          RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = work.FullName,
        })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero);
        return output;
      }
      var baseline = Run(false);
      AssertScalarOracle(baseline);
      Assert.That(Run(true), Is.EqualTo(baseline));
    } finally {
      work.Delete(recursive: true);
    }
  }
}
