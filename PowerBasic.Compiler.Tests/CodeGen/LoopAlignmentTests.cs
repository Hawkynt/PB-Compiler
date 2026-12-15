using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// pb36 C2 loop-top alignment: under <c>$CPU 80486</c>/<c>80586</c> + <c>$OPTIMIZE SPEED</c> a hot loop
/// top is NOP-padded to a 16-byte boundary (better instruction fetch / branch-target prefetch). The pad
/// runs once on fall-through entry and is skipped by the back-edge, so it is output-invariant - verified
/// here through emitter-owned padding counts, not NOP-looking bytes inside operands or data.
/// </summary>
[TestFixture]
public sealed class LoopAlignmentTests {

  private static (byte[] Image, int LoopPaddingBytes, int TotalPaddingBytes, IrFunction Main) Compile(string source, bool optimize = true) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"), "the alignment test must exercise routed code");
    var main = generator.BackendModuleForTesting!.Functions.Single(function => function.Name == "main");
    TestContext.WriteLine(IrPrinter.Print(main));
    return (exe, generator.LoopAlignmentPaddingForTesting, generator.CodeAlignmentPaddingForTesting, main);
  }

  // a CALL in the loop body keeps it off every register-resident / closed-form fast path,
  // so it takes the general loop emitter whose top is alignment-padded. NOINLINE is what makes
  // the call a barrier: an empty body is absorbable at the call site, and an empty loop body
  // leaves nothing to align.
  private const string _LOOP =
    "DECLARE SUB Foo()\nDIM i%\nFOR i% = 1 TO 100\n CALL Foo\nNEXT\nEND\nSUB Foo() NOINLINE\nEND SUB\n";

  [Test]
  public void Compile_GivenNopValuedImmediate_ThenDoesNotCountItAsAlignment() {
    var image = Compile("! MOV AX, 144\nEND\n");
    Assert.That(image.Image, Does.Contain((byte)0x90), "the immediate deliberately contains the NOP byte value");
    Assert.That(image.TotalPaddingBytes, Is.Zero, "operand bytes are not alignment instructions");
    Assert.That(image.LoopPaddingBytes, Is.Zero);
  }

  [Test]
  public void Compile_GivenLoopWithCpu586AndSpeed_ThenLoopTopNopPadded() {
    // Both 486 and later CPUs can align procedure entries; count only the loop-top pad.
    var aligned = Compile("$CPU 80586\n$OPTIMIZE SPEED\n" + _LOOP);
    var noSpeed = Compile("$CPU 80586\n" + _LOOP);
    Assert.Multiple(() => {
      Assert.That(aligned.LoopPaddingBytes, Is.GreaterThan(0), "the loop top is NOP-padded under 586 + SPEED");
      Assert.That(aligned.LoopPaddingBytes, Is.GreaterThan(noSpeed.LoopPaddingBytes), "alignment is a SPEED-gated tradeoff");
    });
  }

  [Test]
  public void Compile_GivenUnrolledShortBasicLoopWithCpu586AndSpeed_ThenNoLoopPaddingAndSameOutput() {
    var source = "$CPU 80586\n$OPTIMIZE SPEED\n" + _LOOP
      .Replace("TO 100", "TO 3", StringComparison.Ordinal)
      .Replace("NEXT\nEND\n", "NEXT\nPRINT i%\nEND\n", StringComparison.Ordinal);
    var optimized = Compile(source);
    var faithful = Compile(source, optimize: false);
    var optimizedRun = Cpu8086.Run(optimized.Image);
    var faithfulRun = Cpu8086.Run(faithful.Image);

    Assert.Multiple(() => {
      Assert.That(new IrAnalysisManager(optimized.Main).Get(IrAnalyses.Loops).Loops, Is.Empty,
        "the three-trip call loop is fully unrolled");
      Assert.That(optimized.LoopPaddingBytes, Is.Zero, "an unrolled loop has no loop-top padding");
      Assert.That(faithful.LoopPaddingBytes, Is.Zero, "the optimizer gate is unchanged");
      Assert.That(optimizedRun.ExitCode, Is.Zero);
      Assert.That(faithfulRun.ExitCode, Is.Zero);
      Assert.That(faithfulRun.Output.Trim(), Is.EqualTo("4"));
      Assert.That(optimizedRun.Output, Is.EqualTo(faithfulRun.Output));
    });
  }

  [Test]
  public void Compile_GivenSurvivingShortBasicDelayLoop_ThenNoLoopPaddingAndSameOutput() {
    // Source-empty loops intentionally survive unrolling and dead-loop elimination.
    const string source = "$CPU 80586\n$OPTIMIZE SPEED\nDIM i%\nFOR i% = 1 TO 3\nNEXT\nPRINT i%\nEND\n";
    var optimized = Compile(source);
    var faithful = Compile(source, optimize: false);
    var optimizedRun = Cpu8086.Run(optimized.Image);
    var faithfulRun = Cpu8086.Run(faithful.Image);
    var loops = new IrAnalysisManager(optimized.Main).Get(IrAnalyses.Loops).Loops;

    Assert.Multiple(() => {
      Assert.That(loops, Has.Count.EqualTo(1), "the optimized IR retains the source-empty loop");
      Assert.That(optimized.LoopPaddingBytes, Is.Zero, "the surviving three-trip loop needs no pad");
      Assert.That(faithful.LoopPaddingBytes, Is.Zero);
      Assert.That(optimizedRun.ExitCode, Is.Zero);
      Assert.That(faithfulRun.ExitCode, Is.Zero);
      Assert.That(faithfulRun.Output.Trim(), Is.EqualTo("4"));
      Assert.That(optimizedRun.Output, Is.EqualTo(faithfulRun.Output));
    });
  }

  [Test]
  public void Compile_GivenLoopWithCpu386_ThenNoLoopAlignment() {
    // alignment is a 486+/586+ cache-line optimization; a 386 target keeps the loop unpadded
    var asm386 = Compile("$CPU 80386\n$OPTIMIZE SPEED\n" + _LOOP);
    var noCpu = Compile("$OPTIMIZE SPEED\n" + _LOOP);
    Assert.Multiple(() => {
      Assert.That(asm386.LoopPaddingBytes, Is.Zero, "a 386 target must not request alignment padding");
      Assert.That(noCpu.LoopPaddingBytes, Is.Zero, "an 8086 target must not request alignment padding");
    });
  }
}
