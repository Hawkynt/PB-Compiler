using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// O0110 on whole programs: <c>base + i*stride</c> with runtime coefficients that is printed, compared
/// or converted - not only stored - becomes a stepped value, and the program prints the same thing.
/// The coefficients come from DATA so no earlier pass can fold them into constants.
/// </summary>
[TestFixture]
public sealed class GeneralInductionVariableExecutionTests {

  private const string _DECLARATIONS = """
    DIM b AS INTEGER, k AS INTEGER, s AS INTEGER, t AS INTEGER, i AS INTEGER, j AS INTEGER
    DIM c AS INTEGER, st AS INTEGER, bl AS LONG, kl AS LONG, il AS LONG, jl AS LONG, sl AS LONG, tl AS LONG
    READ b, k, s, t, st, sl, tl
    bl = b
    kl = k

    """;

  /// <summary>Each loop prints its derived value and, after the loop, the counter's final value.</summary>
  private static readonly (string Name, string Loop)[] _LOOPS = [
    ("compared and printed INTEGER", """
      c = 0
      FOR i = s TO t
        j = b + i * k
        IF j > 40 THEN c = c + 1
        PRINT j;
      NEXT i
      PRINT i, c
      """),
    ("wrapping LONG, negative STEP, early EXIT", """
      FOR il = tl TO sl STEP -1
        jl = bl - il * kl * 70000
        PRINT jl;
        IF jl > 57000000 THEN EXIT FOR
      NEXT il
      PRINT il
      """),
    ("wrapping INTEGER, runtime STEP", """
      FOR i = s TO t * 4 STEP st
        j = b * 1000 + i * k * 900
        PRINT j;
      NEXT i
      PRINT i
      """),
    ("zero trips", """
      FOR i = t TO s
        j = b + i * k
        PRINT j;
      NEXT i
      PRINT i
      """),
    ("two values, one stride", """
      FOR i = s TO t
        j = b + i * k
        c = t + i * k
        PRINT j; c;
      NEXT i
      PRINT i
      """),
  ];

  private static string Program(string loop) => _DECLARATIONS + loop + "\nDATA 5, 7, 2, 9, 3, 70002, 70009\nEND\n";

  private static SemanticModel Bind(string source, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static IEnumerable<TestCaseData> Loops()
    => _LOOPS.Select(loop => new TestCaseData(loop.Loop).SetArgDisplayNames(loop.Name));

  private static IReadOnlyList<IrLoopAnalysis.Loop> OptimizedLoops(string loop) {
    var module = IrLowering.TryLowerModule(Bind(Program(loop), Dialect.Pb36), out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    // The DOS code generator's configuration: BASIC evaluates INTEGER arithmetic in floating point
    // until integer recovery proves the narrow form exact.
    IrMiddleEndPipeline.RunNativeModule(module!, optimize: true, recoverIntegerArithmetic: true, pointerBits: 16,
      legalizeQwords: true);
    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    var main = module!.Functions.Single(fn => fn.Name == "main");
    var loops = IrLoopAnalysis.Build(main, IrDominators.Build(main)).Loops;
    foreach (var copy in loops.Where(IsEdgeCopy))
      TestContext.Out.WriteLine($"edge copy {copy.Header.Label}: {Multiplies(copy).Count} multiply(s)");
    loops = loops.Where(l => !IsEdgeCopy(l)).ToList();
    Assert.That(loops, Is.Not.Empty);
    return loops;
  }

  // a pb36 loop to a run-time limit also has a copy for a limit at its counter's range end, which runs
  // only then; what is asked of the loop the source wrote is asked of the classic loop
  private static bool IsEdgeCopy(IrLoopAnalysis.Loop loop) => loop.Header.Label.StartsWith("edge.", StringComparison.Ordinal);

  private static List<IrBinary> Multiplies(IrLoopAnalysis.Loop loop) => loop.Blocks.SelectMany(block => block.Instructions)
    .OfType<IrBinary>().Where(binary => binary.Op == IrBinaryOp.Mul).ToList();

  [TestCaseSource(nameof(Loops))]
  public void Pipeline_GivenRuntimeAffineValueUsedBeyondAStore_ThenNoMultiplyRemainsInTheLoop(string loop) {
    var multiplies = OptimizedLoops(loop).SelectMany(l => l.Blocks).SelectMany(block => block.Instructions)
      .OfType<IrBinary>().Where(binary => binary.Op == IrBinaryOp.Mul).ToList();
    Assert.That(multiplies, Is.Empty, "the affine value is stepped by an add, not recomputed");
  }

  [Test]
  public void Pipeline_GivenTwoValuesWithTheSameStride_ThenOneCarriedValueRemains() {
    // b + i*k and t + i*k advance in lockstep. O0062 mints one recurrence per distinct start value;
    // O0111 must fold the second into the first plus an invariant offset, leaving one extra phi.
    var loop = OptimizedLoops(_LOOPS[4].Loop).Single();
    Assert.That(loop.Header.Phis.Count(), Is.EqualTo(2), "the counter and one stepped value");
    Assert.That(loop.Blocks.SelectMany(block => block.Instructions).OfType<IrBinary>()
      .Any(binary => binary.Op == IrBinaryOp.Mul), Is.False);
  }

  [TestCaseSource(nameof(Loops))]
  public void Execute_GivenRuntimeAffineValueUsedBeyondAStore_WhenOptimized_ThenOutputIsUnchanged(string loop) {
    var source = Program(loop);
    Assert.That(Run(source, Dialect.Pb36, optimize: true),
      Is.EqualTo(Run(source, Dialect.Pb35, optimize: false)));
  }

  [Test]
  public void Execute_GivenOverflowChecking_WhenOptimized_ThenTheSameIterationTraps() {
    // b*1000 + i*k*900 leaves INTEGER range on the second iteration; the check must still stop there.
    var source = "$ERROR OVERFLOW ON\n" + Program(_LOOPS[2].Loop);
    var expected = Run(source, Dialect.Pb35, optimize: false);
    Assert.That(expected, Does.Contain("17600").And.Contain("6"));
    Assert.That(expected, Does.Not.Contain("-29036"), "the wrapped value is never printed");
    Assert.That(Run(source, Dialect.Pb36, optimize: true), Is.EqualTo(expected));
  }

  private static string Run(string source, Dialect dialect, bool optimize) {
    var generator = new CodeGenerator(Bind(source, dialect)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return DosBoxRunner.Normalize(DosBoxRunner.Run(image));
  }
}
