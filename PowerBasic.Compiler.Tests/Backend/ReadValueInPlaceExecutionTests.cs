using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// O0286 on the DOS runtime: a numeric READ parses its DATA item through <c>rt_val_mem</c> instead of
/// copying it into a string for <c>rt_str_val</c>. The optimized image must print exactly what the
/// faithful one prints.
/// </summary>
[TestFixture]
public sealed class ReadValueInPlaceExecutionTests {

  private static readonly string _oracleProgram = File.ReadAllText(Path.Combine(
    TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "tests", "diff", "READVAL.BAS"));

  // Empty items, signs, fractions, exponents and surrounding blanks, read into every numeric width,
  // and a string item between numeric ones (which keeps its copy).
  private const string _formatsProgram = """
    DIM v#(11)
    FOR i% = 0 TO 11
      READ v#(i%)
    NEXT i%
    FOR i% = 0 TO 11
      PRINT v#(i%);
    NEXT i%
    PRINT
    READ b?, w??, s!, t$, q&
    PRINT b?; w??; s!; t$; q&
    t& = 0
    FOR k% = 1 TO 200
      RESTORE
      READ x#
      t& = t& + x#
    NEXT k%
    PRINT t&
    DATA 3,,-0, 1.5E2, -2.25, +8,  17  , 1e-2, .5, 6., 0.0, 99999
    DATA 255, 65535, 0.1, "text", -77
    END
    """;

  private static (Cpu8086 Run, IrModule? Module) Compile(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return (Cpu8086.Run(image), generator.BackendModuleForTesting);
  }

  private static void AssertSameOutput(string source, Dialect dialect, Func<Cpu8086, string?> observe) {
    var (faithful, _) = Compile(source, dialect, optimize: false);
    var (optimized, module) = Compile(source, dialect, optimize: true);
    var callees = module!.Functions.SelectMany(function => function.AllInstructions.OfType<IrCall>())
      .Select(call => call.Callee.Name).ToList();

    Assert.Multiple(() => {
      Assert.That(faithful.ExitCode, Is.Zero);
      Assert.That(optimized.ExitCode, Is.Zero);
      Assert.That(observe(faithful), Is.Not.Null.And.Not.Empty);
      Assert.That(observe(optimized), Is.EqualTo(observe(faithful)));
      Assert.That(callees, Does.Contain("rt_val_mem"), "the numeric items are parsed in place");
    });
    TestContext.Out.WriteLine(
      $"{dialect}: faithful {faithful.ExecutedInstructions}, optimized {optimized.ExecutedInstructions} instructions");
  }

  // A faithful image carries every runtime section untrimmed, so the entry must cost nothing unless asked for.
  [TestCase(false, ExpectedResult = 0)]
  [TestCase(true, ExpectedResult = true)]
  public object EmitProcedures_GivenTheInPlaceValueFlag_ThenOnlyThenEmitsTheValMemSection(bool flag) {
    var length = -1;
    var runtime = new DosRuntime { EmitInPlaceValue = flag };
    var asm = new Assembler();
    runtime.EmitEntry(asm, asm.DefineLabel());
    runtime.EmitProcedures(asm,
      onSection: (name, start, end) => { if (name == "valmem") length = end - start; });
    return flag ? length > 0 : length;
  }

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  [TestCase(Dialect.Qb45)]
  public void Run_GivenTheReadOracleProgram_WhenOptimized_ThenResultMatchesFaithfulBuild(Dialect dialect)
    => AssertSameOutput(_oracleProgram, dialect, cpu => cpu.FileContent("RESULT.TXT"));

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Run_GivenEveryNumericItemForm_WhenOptimized_ThenOutputMatchesFaithfulBuild(Dialect dialect)
    => AssertSameOutput(_formatsProgram, dialect, cpu => cpu.Output);
}
