using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class O0148PackedWidthTests {

  // a raw string literal keeps the checkout's line endings (CRLF on Windows); the shifted-loop test edits by "\n"
  private static string Loop(string feature, string optimize, string expression, int n, bool inPlace) => $$"""
    $CPU 80586 {{feature}}
    $OPTIMIZE {{optimize}}
    DECLARE FUNCTION Opaque%(BYVAL v%)
    DIM a(1 TO {{n}}) AS BYTE, b(1 TO {{n}}) AS BYTE, c(1 TO {{n}}) AS BYTE
    DIM i%
    FOR i% = 1 TO {{n}}
      a(i%) = Opaque%((i% * 37 + 218) AND 255)
      b(i%) = Opaque%((i% * 101 + 154) AND 255)
    NEXT
    FOR i% = 1 TO {{n}}
      {{(inPlace ? "a" : "c")}}(i%) = {{expression}}
    NEXT
    PRINT i%
    FOR i% = 1 TO {{n}}
      PRINT {{(inPlace ? "a" : "c")}}(i%);
    NEXT
    END
    FUNCTION Opaque%(BYVAL v%) NOINLINE
      ! nop
      Opaque% = v%
    END FUNCTION
    """.ReplaceLineEndings("\n");

  private static (byte[] Image, string[] Calls, string Ir) Compile(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var calls = generator.BackendModuleForTesting?.FindFunction("main")?.Blocks
      .SelectMany(block => block.Instructions).OfType<IrCall>()
      .Select(call => call.Callee).OfType<IrFunction>().Select(fn => fn.Name).ToArray() ?? [];
    return (image, calls, generator.BackendModuleForTesting is { } module ? IrPrinter.Print(module) : "No backend IR");
  }

  // A promoted BYTE sum or difference stored back into a byte wraps, and the stack's byte lanes
  // (PADDB/PSUBB) claim it before the widening kernels are tried.
  [TestCase("(a(i%) \\ 2) + (b(i%) \\ 2)", "rt_packed8_half_add", false)]
  [TestCase("a(i%) + b(i%)", "rt_packed8_add", false)]
  [TestCase("a(i%) - b(i%)", "rt_packed8_sub", true)]
  public void Execute_GivenByteLoopWithTail_ThenMatchesScalar(string expression, string kernel, bool inPlace) {
    var packed = Compile(Loop("MMX", "SPEED", expression, 103, inPlace));
    var scalar = Compile(Loop("MMX", "OFF", expression, 103, inPlace));
    Assert.That(packed.Calls, Does.Contain(kernel), packed.Ir);
    Assert.That(scalar.Calls, Does.Not.Contain(kernel));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed.Image)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar.Image))));
  }

  [TestCase("(a(i%) \\ 2) + (b(i%) \\ 2)", "rt_packed8_half_add", 0xFC)]
  [TestCase("a(i%) + b(i%)", "rt_packed8_add", 0xFC)]
  public void Compile_GivenSse2ByteLoop_ThenSelectsExpectedKernel(string expression, string kernel, byte opcode) {
    var packed = Compile(Loop("SSE2", "SPEED", expression, 103, false));
    Assert.That(packed.Calls, Does.Contain(kernel), packed.Ir);
    Assert.That(Enumerable.Range(0, packed.Image.Length - 2)
      .Any(i => packed.Image[i] == 0x66 && packed.Image[i + 1] == 0x0F && packed.Image[i + 2] == opcode), Is.True);
  }

  [Test]
  public void Compile_GivenShiftedInPlaceLoop_ThenPreservesElementOrder() {
    var source = Loop("MMX", "SPEED", "a(i%) + b(i%)", 103, true)
      .Replace("a(i%) = a(i%) + b(i%)", "a(i% + 1) = a(i%) + b(i%)")
      .Replace("FOR i% = 1 TO 103\n  a(i% + 1)", "FOR i% = 1 TO 102\n  a(i% + 1)");
    Assert.That(source, Does.Contain("FOR i% = 1 TO 102\n  a(i% + 1)"));
    var compiled = Compile(source);
    Assert.That(compiled.Calls.Any(name => name.StartsWith("rt_packed8_", StringComparison.Ordinal)), Is.False);
  }

  // Not ineligible on the combined stack: without MMX at 103 trips O0153's SWAR byte lanes apply,
  // and SSE2 at 15 trips still fills MMX-width byte lanes.
  [TestCase("MMX", "SPEED", 7)]
  [TestCase("MMX", "OFF", 103)]
  public void Compile_GivenIneligibleByteLoop_ThenKeepsScalar(string feature, string optimize, int n) {
    var compiled = Compile(Loop(feature, optimize, "a(i%) + b(i%)", n, false));
    Assert.That(compiled.Calls.Any(name => name.StartsWith("rt_packed8_", StringComparison.Ordinal)), Is.False);
  }
}
