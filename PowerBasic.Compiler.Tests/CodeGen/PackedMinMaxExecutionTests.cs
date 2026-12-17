using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class PackedMinMaxExecutionTests {
  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Execute_GivenPortableExtremaLoop_ThenBothModesMatchKnownAnswer(Dialect dialect) {
    // All dialects accept this common subset. The last two elements supply the exact extrema.
    const string source = """
      10 DIM A%(103)
      20 FOR I% = 1 TO 103
      30 A%(I%) = I% * 37 - 2000
      40 NEXT I%
      50 A%(102) = -32767
      60 A%(103) = 32767
      70 M% = -123
      80 N% = 123
      90 FOR I% = 1 TO 103
      100 IF A%(I%) > M% THEN M% = A%(I%)
      110 NEXT I%
      120 FOR I% = 1 TO 103
      130 IF A%(I%) < N% THEN N% = A%(I%)
      140 NEXT I%
      150 PRINT M%
      160 PRINT N%
      170 PRINT I%
      180 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect),
        "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, $"{dialect} bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, $"{dialect} codegen: " + string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var baseline = Run(false);
    var optimized = Run(true);
    Assert.Multiple(() => {
      Assert.That(baseline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "32767", "-32767", "104" }));
      Assert.That(optimized, Is.EqualTo(baseline));
    });
  }

  private static (byte[] Image, CodeGenerator Generator) Compile(string cpu, string mode, bool isMax,
      bool conditional, int seed, int count) {
    var op = isMax ? "MAX" : "MIN";
    var relation = isMax ? ">" : "<";
    var update = conditional
      ? $"IF a%(i%) {relation} m% THEN m% = a%(i%)"
      : $"m% = {op}%(m%, a%(i%))";
    var source = $"""
      $CPU 80586 {cpu}
      $OPTIMIZE {mode}
      DECLARE FUNCTION Opaque%(BYVAL v%)
      DIM a%(1 TO {count}), i%, m%
      FOR i% = 1 TO {count}
        a%(i%) = Opaque%(i% * 37 - 5000)
      NEXT
      a%({count}) = Opaque%({(isMax ? -1 : -32768)})
      m% = Opaque%({seed})
      FOR i% = 1 TO {count}
        {update}
      NEXT
      PRINT m%; i%
      END
      FUNCTION Opaque%(BYVAL v%) NOINLINE
        ! nop
        Opaque% = v%
      END FUNCTION
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return (image, generator);
  }

  private static bool HasReduction(CodeGenerator generator, bool isMax)
    => generator.BackendModuleForTesting?.FindFunction("main")?.Blocks.SelectMany(b => b.Instructions)
      .OfType<IrCall>().Any(c => c.Callee is IrFunction f
        && f.Name == (isMax ? "rt_packed16_reduce_max" : "rt_packed16_reduce_min")) == true;

  [TestCase(true, false, -32768)]
  [TestCase(false, false, 32767)]
  [TestCase(true, true, -32768)]
  [TestCase(false, true, 32767)]
  [TestCase(true, false, 17)]
  [TestCase(false, false, -32768)]
  public void Execute_GivenSignedReductionWithSeedAndTail_ThenMatchesScalar(
      bool isMax, bool conditional, int seed) {
    var packed = Compile("MMX", "SPEED", isMax, conditional, seed, 103);
    var scalar = Compile("MMX", "OFF", isMax, conditional, seed, 103);
    Assert.That(HasReduction(packed.Generator, isMax), Is.True, "must actually use the packed kernel");
    Assert.That(HasReduction(scalar.Generator, isMax), Is.False);
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed.Image)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar.Image))));
  }

  [TestCase(true, 0xEE)]
  [TestCase(false, 0xEA)]
  public void Compile_GivenSse2Reduction_ThenUsesNativeSignedWordInstruction(bool isMax, byte opcode) {
    var (image, generator) = Compile("SSE2", "SPEED", isMax, false, 0, 103);
    Assert.That(HasReduction(generator, isMax), Is.True);
    Assert.That(image.AsSpan().IndexOf(new byte[] { 0x66, 0x0F, opcode }), Is.GreaterThanOrEqualTo(0));
  }
}
