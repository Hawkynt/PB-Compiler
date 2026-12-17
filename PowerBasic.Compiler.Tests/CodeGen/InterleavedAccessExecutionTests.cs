using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class InterleavedAccessExecutionTests {

  [TestCase("MMX", 35)]
  [TestCase("SSE2", 67)]
  public void GivenRgbRecords_WhenSpeedOptimized_ThenNativeCodeUsesGroupedInversion(string cpu, int n) {
    var (_, generator) = Compile(Program(cpu, "SPEED", n));
    AssertKernel(generator, "rt_interleaved8_invert3");
  }

  [Test]
  public void GivenRgbRecordsWithTail_WhenExecuted_ThenEveryChannelMatchesScalar() {
    var (packed, generator) = Compile(Program("MMX", "SPEED", 35));
    AssertKernel(generator, "rt_interleaved8_invert3");
    var (scalar, _) = Compile(Program("MMX", "OFF", 35));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [TestCase(0, "+", "add")]
  [TestCase(1, "-", "sub")]
  [TestCase(0, "XOR", "xor")]
  public void GivenBytePairs_WhenExecuted_ThenPackedShuffleMatchesScalar(int channel, string op, string suffix) {
    var destination = channel == 0 ? "r" : "g";
    var other = channel == 0 ? "g" : "r";
    string PairProgram(string mode) => Program("MMX", mode, 35)
      .Replace("  b AS BYTE\n", "")
      .Replace("  img(i%).b = Opaque%(i% * 3)\n", "")
      .Replace("; img(i%).b", "")
      .Replace("img(i%).r = 255 - img(i%).r", $"img(i%).{destination} = img(i%).{destination} {op} img(i%).{other}");
    var (packed, generator) = Compile(PairProgram("SPEED"));
    var (scalar, _) = Compile(PairProgram("OFF"));
    AssertKernel(generator, $"rt_interleaved8_pair{channel}_{suffix}");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  private static void AssertKernel(CodeGenerator generator, string kernel) {
    var module = generator.BackendModuleForTesting;
    Assert.That(module, Is.Not.Null);
    var calls = module!.Functions.SelectMany(fn => fn.Blocks)
      .SelectMany(block => block.Instructions).OfType<IrCall>();
    Assert.That(calls.Any(call => call.Callee is IrFunction f && f.Name == kernel), Is.True,
      $"Expected {kernel} in native IR:\n{IrPrinter.Print(module)}");
  }

  private static (byte[] Image, CodeGenerator Generator) Compile(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return (image, generator);
  }

  private static string Program(string cpu, string mode, int n) => $"""
    $CPU 80586 {cpu}
    $OPTIMIZE {mode}
    DECLARE FUNCTION Opaque%(BYVAL v%)
    TYPE Rgb
      r AS BYTE
      g AS BYTE
      b AS BYTE
    END TYPE
    DIM img(0 TO {n - 1}) AS Rgb, i%
    FOR i% = 0 TO {n - 1}
      img(i%).r = Opaque%(i% * 7)
      img(i%).g = Opaque%(255 - i%)
      img(i%).b = Opaque%(i% * 3)
    NEXT
    FOR i% = 0 TO {n - 1}
      img(i%).r = 255 - img(i%).r
    NEXT
    PRINT i%
    FOR i% = 0 TO {n - 1}
      PRINT img(i%).r; img(i%).g; img(i%).b
    NEXT
    END
    FUNCTION Opaque%(BYVAL v%) NOINLINE
      ! nop
      Opaque% = v%
    END FUNCTION
    """.ReplaceLineEndings("\n"); // a CRLF checkout must not defeat the line-based edits above
}
