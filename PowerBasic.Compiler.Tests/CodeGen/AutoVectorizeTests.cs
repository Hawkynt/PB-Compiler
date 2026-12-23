using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Tests.Exec;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// pb36 R4 auto-vectorisation: a counted <c>FOR i: c(i) = a(i) OP b(i)</c> over 2-byte elements becomes a
/// packed kernel (<c>Ir.Passes.PackedLoopVectorization</c> + the DOS runtime's <c>rt_packed16_*</c>) that
/// runs a cost-selected legal SIMD width - MMX, SSE2, AVX2 or AVX-512 - under <c>$OPTIMIZE SPEED</c>,
/// and stays scalar otherwise. The lane ops wrap exactly like the scalar ones, so the output is the
/// scalar loop's; the MMX path is proven by execution in DOSBox, the wider ones by their encodings.
///
/// <para>
/// Every program here is OBSERVABLE: the arrays are filled through <c>Opaque%</c>, whose inline assembly
/// the optimizer cannot see into, and a checksum loop reads the result. The first version of these
/// tests computed into arrays nobody read - a loop any optimizer is right to delete, and once one did,
/// every "stays scalar" assertion passed for the wrong reason.
/// </para>
/// </summary>
[TestFixture]
public sealed class AutoVectorizeTests {

  private static byte[] Compile(string source) => Compile(source, null).Image;

  private static (byte[] Image, CodeGenerator Generator) CompileProgram(string source) => Compile(source, null);

  private static byte[] Compile(string source, out CodeGenerator generator) {
    var (image, compiled) = Compile(source, null);
    generator = compiled;
    return image;
  }

  private static (byte[] Image, CodeGenerator Generator) Compile(string source, IrProfile? profile) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Profile = profile };
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return (exe, generator);
  }

  // A raw byte pattern is not an instruction decoder: immediates and data can contain 0F FD.
  private static IrCall[] PackedCalls(CodeGenerator generator) {
    var main = generator.BackendModuleForTesting?.FindFunction("main");
    Assert.That(main, Is.Not.Null, "the native backend must have lowered the program");
    return main!.AllInstructions.OfType<IrCall>()
      .Where(call => call.Callee is IrFunction function
        && function.Name.StartsWith("rt_packed16_", StringComparison.Ordinal))
      .ToArray();
  }

  private static int CountAbsCalls(CodeGenerator generator) {
    var main = generator.BackendModuleForTesting?.FindFunction("main");
    Assert.That(main, Is.Not.Null, "the production backend must lower main through IR");
    return main!.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>()
      .Count(call => call.Callee is IrFunction { Name: "rt_packed16_abs" });
  }

  // Unoptimized executables include unused runtime bodies, so their raw opcode bytes do not
  // establish that a source loop was vectorized. Inspect the actual native IR call sites.
  private static bool CallsPackedSelect(CodeGenerator generator) {
    Assert.That(generator.BackendModuleForTesting, Is.Not.Null, "native module");
    return generator.BackendModuleForTesting!.Functions
      .Where(fn => !fn.IsDeclaration).SelectMany(fn => fn.AllInstructions).OfType<IrCall>()
      .Any(call => call.Callee is IrFunction callee
        && callee.Name.StartsWith("rt_packed16_select_", StringComparison.Ordinal));
  }

  // An OFF build includes unused runtime sections, so an opcode scan alone cannot
  // tell whether the user's program actually calls a packed kernel.
  private static int PackedAddCalls(CodeGenerator generator) {
    var module = generator.BackendModuleForTesting;
    Assert.That(module, Is.Not.Null, "the native IR pipeline must have run");
    Assert.That(generator.BackendDeclines.Select(decline => decline.Name), Does.Not.Contain("main"));
    var main = module!.FindFunction("main");
    Assert.That(main, Is.Not.Null);
    return main!.AllInstructions.OfType<IrCall>()
      .Count(call => call.Callee is IrFunction { Name: "rt_packed16_add" });
  }

  // O0074: the kernel the native module actually calls; the shared runtime section's instruction
  // bytes alone do not prove which kernel was selected.
  private static byte[] CompileCalling(string source, string expectedKernel) {
    var (image, generator) = Compile(source, null);
    var main = generator.BackendModuleForTesting?.FindFunction("main");
    Assert.That(main, Is.Not.Null, "the native SSA module must be selected");
    Assert.That(main!.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>()
      .Select(call => (call.Callee as IrFunction)?.Name), Does.Contain(expectedKernel), IrPrinter.Print(main));
    return image;
  }

  private static string Suffix(string op) => op switch {
    "+" => "add",
    "-" => "sub",
    "*" => "mul",
    _ => op.ToLowerInvariant(),
  };

  private static int Count(byte[] image, params byte[] pattern) {
    var n = 0;
    for (var i = 0; i + pattern.Length <= image.Length; ++i) {
      var hit = true;
      for (var k = 0; k < pattern.Length; ++k)
        if (image[i + k] != pattern[k]) { hit = false; break; }
      if (hit)
        ++n;
    }
    return n;
  }

  /// <summary>An observable <c>c(i) = a(i) OP b(i)</c> over <paramref name="n"/> elements, after the directives.</summary>
  internal static string Loop(string directives, string op = "+", int n = 100, string body = "c%(i%) = a%(i%) {0} b%(i%)") => $"""
    {directives}
    DECLARE FUNCTION Opaque%(BYVAL v%)
    DIM a%(1 TO {n}), b%(1 TO {n}), c%(1 TO {n})
    DIM i%, s%
    FOR i% = 1 TO {n}
      a%(i%) = Opaque%(i% * 37 - 900)
      b%(i%) = Opaque%(i% * 101 + 7)
    NEXT
    FOR i% = 1 TO {n}
      {string.Format(body, op)}
    NEXT
    FOR i% = 1 TO {n}
      s% = (s% XOR c%(i%)) + i%
    NEXT
    PRINT s%; c%(1); c%({n})
    END
    FUNCTION Opaque%(BYVAL v%) NOINLINE
      ! nop
      Opaque% = v%
    END FUNCTION
    """.ReplaceLineEndings("\n"); // a CRLF checkout must not defeat the callers' line-based edits

  [Test]
  public void Compile_GivenAddLoopWithMmxAndSpeed_ThenEmitsPaddw() {
    var image = Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED"));
    Assert.That(Count(image, 0x0F, 0xFD), Is.GreaterThan(0), "the add loop vectorises to PADDW");
    Assert.That(Count(image, 0x0F, 0x77), Is.GreaterThan(0), "and ends the MMX block with EMMS");
  }

  [Test]
  public void Compile_GivenAddLoopWithoutMmxFeature_ThenStaysScalar() {
    // $OPTIMIZE SPEED but no MMX feature requested -> no SIMD
    var image = Compile(Loop("$CPU 80586\n$OPTIMIZE SPEED"));
    Assert.That(Count(image, 0x0F, 0xFD), Is.EqualTo(0), "without the MMX feature the loop stays scalar");
  }

  [Test]
  public void Compile_GivenAddLoopWithMmxButNoSpeed_ThenStaysScalar() {
    // the kernel is a SPEED trade - a call and a routine for a loop that was a few bytes
    var image = Compile(Loop("$CPU 80586 MMX"));
    Assert.That(Count(image, 0x0F, 0xFD), Is.EqualTo(0), "without $OPTIMIZE SPEED the loop stays scalar");
  }

  [Test]
  public void Compile_GivenAddLoopWithSse2_ThenEmitsWiderXmmPaddw() {
    // with SSE2 the vectoriser picks the 128-bit XMM width (8 lanes): 66-prefixed PADDW, no MMX/EMMS
    var image = Compile(Loop("$CPU 80586 SSE2\n$OPTIMIZE SPEED"));
    Assert.Multiple(() => {
      Assert.That(Count(image, 0x66, 0x0F, 0xFD, 0xC1), Is.GreaterThan(0), "SSE2 uses register PADDW");
      Assert.That(Count(image, 0xF3, 0x0F, 0x6F, 0x0C), Is.GreaterThan(0), "unaligned second input uses MOVDQU");
      Assert.That(Count(image, 0x0F, 0x77), Is.EqualTo(0), "XMM does not alias x87, so no EMMS");
    });
  }

  [Test]
  public void Compile_GivenAddLoopWithAvx2_ThenEmitsVexYmmVpaddw() {
    // AVX2 picks 256-bit YMM (16 lanes): VEX-encoded VPADDW (C5 .. FD), 3-operand non-destructive
    var image = Compile(Loop("$CPU 80586 AVX2\n$OPTIMIZE SPEED"));
    Assert.That(Count(image, 0xC5, 0xFD, 0xFD), Is.GreaterThan(0), "AVX2 emits VEX VPADDW on YMM");
  }

  [Test]
  public void Compile_GivenAddLoopWithAvx512FOnly_ThenUsesAvx2Words() {
    var image = Compile(Loop("$CPU 80586 AVX512F\n$OPTIMIZE SPEED"));
    Assert.Multiple(() => {
      Assert.That(Count(image, 0xC5, 0xFD, 0xFD), Is.GreaterThan(0));
      Assert.That(Count(image, 0x62, 0xF1, 0x7D, 0x48, 0xFD), Is.Zero);
    });
  }

  [Test]
  public void Compile_GivenAddLoopWithAvx512Bw_ThenEmitsEvexZmmVpaddw() {
    // AVX-512BW picks 512-bit ZMM (32 lanes): EVEX-encoded VPADDW (62 F1 7D 48 FD)
    var image = Compile(Loop("$CPU 80586 AVX512BW\n$OPTIMIZE SPEED"));
    Assert.That(Count(image, 0x62, 0xF1, 0x7D, 0x48, 0xFD), Is.GreaterThan(0), "AVX-512 emits EVEX VPADDW on ZMM");
  }

  // O0007 can fully unroll up to 16 trips before O0147 runs. At 24 trips, three XMM vectors
  // beat a YMM vector plus eight scalar elements without the unroller consuming the loop.
  [TestCase("AVX512BW", 20, 32)]
  [TestCase("AVX512BW", 24, 16)]
  [TestCase("AVX512BW", 64, 64)]
  [TestCase("AVX512F", 64, 32)]
  [TestCase("AVX2", 24, 16)]
  [TestCase("AVX512BW", 4, 0)]
  public void Compile_GivenTripCountAndIsa_ThenEmitsOnlyChosenWidth(string feature, int trips, int width) {
    var image = Compile(Loop($"$CPU 80586 {feature}\n$OPTIMIZE SPEED", n: trips));
    Assert.Multiple(() => {
      Assert.That(Count(image, 0x66, 0x0F, 0xFD) > 0, Is.EqualTo(width == 16), "XMM");
      Assert.That(Count(image, 0xC5, 0xFD, 0xFD) > 0, Is.EqualTo(width == 32), "YMM");
      Assert.That(Count(image, 0x62, 0xF1, 0x7D, 0x48, 0xFD) > 0, Is.EqualTo(width == 64), "ZMM");
      if (width >= 32)
        Assert.That(Count(image, 0xC5, 0xF8, 0x77), Is.GreaterThan(0), "AVX cleanup");
    });
  }

  [Test]
  public void Compile_GivenTwoLoopSizes_ThenBothWidthVariantsAreLinked() {
    var source = Loop("$CPU 80586 AVX512BW\n$OPTIMIZE SPEED", n: 64)
      .Replace("FOR i% = 1 TO 64\n  c%(i%) = a%(i%) + b%(i%)\nNEXT",
        "FOR i% = 1 TO 64\n  c%(i%) = a%(i%) + b%(i%)\nNEXT\n"
        // The call between the loops keeps O0062 loop fusion from merging the 1..20 loop into
        // the 1..64 loop, so each loop is vectorised at its own width.
        + "PRINT c%(1)\n"
        + "FOR i% = 1 TO 20\n  c%(i%) = c%(i%) + b%(i%)\nNEXT");
    Assert.That(source, Does.Contain("FOR i% = 1 TO 20"));
    var image = Compile(source);
    Assert.Multiple(() => {
      Assert.That(Count(image, 0xC5, 0xFD, 0xFD), Is.GreaterThan(0));
      Assert.That(Count(image, 0x62, 0xF1, 0x7D, 0x48, 0xFD), Is.GreaterThan(0));
    });
  }

  private static string LongLoop(string directives, string op, int n = 103)
    => Loop(directives, op, n).Replace("a%", "a&").Replace("b%", "b&").Replace("c%", "c&")
      .Replace("DIM i%, s%", "DIM i%, s&").Replace("s%", "s&")
      .Replace("Opaque%(i% * 37 - 900)", "CLNG(Opaque%(i% * 37 - 900)) * 65537&")
      .Replace("Opaque%(i% * 101 + 7)", "CLNG(Opaque%(i% * 101 + 7)) * 65539&");

  private static string ByteLoop(string directives, string op) => $"""
    {directives}
    DECLARE FUNCTION Opaque%(BYVAL v%)
    DIM a(1 TO 103) AS BYTE, b(1 TO 103) AS BYTE, c(1 TO 103) AS BYTE
    DIM i%, s%
    FOR i% = 1 TO 103
      a(i%) = Opaque%(i% * 37) AND 255
      b(i%) = Opaque%(i% * 101 + 7) AND 255
    NEXT
    FOR i% = 1 TO 103
      c(i%) = a(i%) {op} b(i%)
    NEXT
    FOR i% = 1 TO 103
      s% = (s% XOR c(i%)) + i%
    NEXT
    PRINT s%; c(1); c(103)
    END
    FUNCTION Opaque%(BYVAL v%) NOINLINE
      ! nop
      Opaque% = v%
    END FUNCTION
    """;

  [TestCase("+", 0xFC)]
  [TestCase("-", 0xF8)]
  public void Execute_GivenByteLanesWithTail_ThenMatchesScalar(string op, byte opcode) {
    var packed = CompileCalling(ByteLoop("$CPU 80586 MMX\n$OPTIMIZE SPEED", op), "rt_packed8_" + Suffix(op));
    var scalar = Compile(ByteLoop("$CPU 80586 MMX\n$OPTIMIZE OFF", op));
    Assert.That(Count(packed, 0x0F, opcode), Is.GreaterThan(0));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [TestCase("MMX", "+", new byte[] { 0x0F, 0xFE })]
  [TestCase("SSE2", "+", new byte[] { 0x66, 0x0F, 0xFE })]
  [TestCase("AVX2", "-", new byte[] { 0xC5, 0xFD, 0xFA })]
  [TestCase("AVX512BW", "-", new byte[] { 0x62, 0xF1, 0x7D, 0x48, 0xFA })]
  public void Compile_GivenLongArrayLoop_ThenEmitsDwordLanes(string cpu, string op, byte[] opcode) {
    var image = CompileCalling(LongLoop("$CPU 80586 " + cpu + "\n$OPTIMIZE SPEED", op), "rt_packed32_" + Suffix(op));
    Assert.That(Count(image, opcode), Is.GreaterThan(0));
  }

  [TestCase("+")]
  [TestCase("-")]
  public void Execute_GivenLongArrayLoopWithTail_ThenMatchesScalar(string op) {
    var vectorized = CompileCalling(LongLoop("$CPU 80586 MMX\n$OPTIMIZE SPEED", op), "rt_packed32_" + Suffix(op));
    var scalar = Compile(LongLoop("$CPU 80586 MMX\n$OPTIMIZE OFF", op));
    Assert.That(Count(vectorized, 0x0F, 0x77), Is.GreaterThan(0));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(vectorized)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [TestCase("+", 0xFD)]
  [TestCase("-", 0xF9)]
  [TestCase("AND", 0xDB)]
  [TestCase("OR", 0xEB)]
  [TestCase("XOR", 0xEF)]
  [TestCase("*", 0xD5)]
  public void Compile_GivenAvx512BwRemainder_ThenMasksBothLoadsAndTheStore(string op, int opcode) {
    var image = Compile(Loop("$CPU 80586 AVX512BW\n$OPTIMIZE SPEED", op, 63));
    // KMOVD k1,eax; two zeroing word loads; register-only arithmetic; masked word store.
    Assert.That(Count(image,
      0xC5, 0xFB, 0x92, 0xC8,
      0x62, 0xF1, 0xFF, 0xC9, 0x6F, 0x07,
      0x62, 0xF1, 0xFF, 0xC9, 0x6F, 0x0C,
      0x62, 0xF1, 0x7D, 0x48, (byte)opcode, 0xC1,
      0x62, 0xF1, 0xFF, 0x49, 0x7F, 0x05), Is.GreaterThan(0));
  }

  [TestCase(32)]
  [TestCase(33)]
  [TestCase(63)]
  [TestCase(64)]
  public void Compile_GivenAvx512BwBoundary_ThenEmitsSharedMaskedKernel(int count) {
    var image = Compile(Loop("$CPU 80586 AVX512BW\n$OPTIMIZE SPEED", n: count));
    Assert.That(Count(image, 0xC5, 0xFB, 0x92, 0xC8), Is.GreaterThan(0));
    // MOV EAX,1; SHL EAX,CL; DEC EAX.
    Assert.That(Count(image, 0x66, 0xB8, 1, 0, 0, 0, 0x66, 0xD3, 0xE0, 0x66, 0x48),
      Is.GreaterThan(0), "the runtime derives the low remainder bits, not a fixed mask");
  }

  [TestCase("MMX")]
  [TestCase("SSE2")]
  [TestCase("AVX2")]
  [TestCase("AVX512")]
  public void Compile_GivenNoAvx512Bw_ThenDoesNotEmitWordMask(string target) {
    var image = Compile(Loop($"$CPU 80586 {target}\n$OPTIMIZE SPEED", n: 63));
    Assert.That(Count(image, 0xC5, 0xFB, 0x92, 0xC8), Is.Zero);
  }

  [Test]
  public void Compile_GivenAvx512FOnly_ThenUsesAvx2WordArithmetic() {
    var image = Compile(Loop("$CPU 80586 AVX512\n$OPTIMIZE SPEED", n: 63));
    Assert.Multiple(() => {
      Assert.That(Count(image, 0xC5, 0xFD, 0xFD), Is.GreaterThan(0));
      Assert.That(Count(image, 0x62, 0xF1, 0x7D, 0x48, 0xFD), Is.Zero);
    });
  }

  [TestCase("SPEED", true)]
  [TestCase("OFF", false)]
  public void Compile_GivenAvx512Bw_ThenPackedKernelCallsDependOnOptimizer(string objective, bool expected) {
    var (_, generator) = CompileProgram(Loop($"$CPU 80586 AVX512BW\n$OPTIMIZE {objective}", n: 63));
    var main = generator.BackendModuleForTesting?.FindFunction("main");
    Assert.That(main, Is.Not.Null, "the loop must have been lowered through the production IR backend");

    // OFF includes the entire untrimmed runtime, including all six unused packed kernels.
    // Test the caller, not the mere presence of instruction bytes in the executable.
    var callsPackedKernel = main!.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>()
      .Any(call => call.Callee is IrFunction { Name: "rt_packed16_add" or "rt_packed16_add_checked" });
    Assert.That(callsPackedKernel, Is.EqualTo(expected));
  }

  [Test]
  public void Compile_GivenMultiplyLoop_ThenEmitsPmullw() {
    var image = Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", "*"));
    Assert.That(Count(image, 0x0F, 0xD5), Is.GreaterThan(0), "the multiply loop vectorises to PMULLW");
  }

  [Test]
  public void Compile_GivenSmallLoop_ThenNotVectorized() {
    // fewer than four words cannot form even one MMX SLP pack
    var image = Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", n: 3));
    Assert.That(Count(image, 0x0F, 0xFD), Is.EqualTo(0), "less than one SIMD vector stays scalar");
  }

  [Test]
  public void Compile_GivenNonVectorizableBody_ThenStaysScalar() {
    // The counter is not a loop-invariant scalar.
    var image = Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", body: "c%(i%) = a%(i%) + i%"));
    Assert.That(Count(image, 0x0F, 0xFD), Is.EqualTo(0));
  }

  [TestCase("+")]
  [TestCase("-")]
  [TestCase("AND")]
  [TestCase("OR")]
  [TestCase("XOR")]
  [TestCase("*")]
  public void Execute_GivenWordBroadcastWithTail_ThenMatchesScalar(string op) {
    const string body = "c%(i%) = a%(i%) {0} 123";
    var vectorized = CompileCalling(Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", op, 103, body),
      "rt_packed16_" + (op == "-" ? "add" : Suffix(op)) + "_scalar");
    var scalar = Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE OFF", op, 103, body));
    Assert.That(Count(vectorized, 0x0F, 0x77), Is.GreaterThan(0));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(vectorized)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [Test]
  public void Compile_GivenNonconstantInvariantSubtrahend_ThenCallsSubtractBroadcastKernel() {
    var source = Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", "-", 103, "c%(i%) = a%(i%) {0} k%")
      .Replace("\r\n", "\n")
      .Replace("DIM i%, s%", "DIM i%, s%, k%")
      .Replace("FOR i% = 1 TO 103\n  c%", "k% = Opaque%(123)\nFOR i% = 1 TO 103\n  c%");
    Assert.That(source, Does.Contain("k% = Opaque%(123)"));
    CompileCalling(source, "rt_packed16_sub_scalar");
  }

  [TestCase(">", 0xEE)]
  [TestCase("<", 0xEA)]
  public void Compile_GivenSignedWordSelection_ThenEmitsPackedMinMax(string comparison, byte opcode) {
    var source = Selection("$CPU 80586 SSE2\n$OPTIMIZE SPEED", comparison);
    Assert.That(Count(CompileCalling(source, comparison == ">" ? "rt_packed16_max" : "rt_packed16_min"), 0x66, 0x0F, opcode), Is.GreaterThan(0));
  }

  [TestCase(">")]
  [TestCase("<")]
  public void Execute_GivenSignedWordSelectionWithTail_ThenMatchesScalar(string comparison) {
    var packed = CompileCalling(Selection("$CPU 80586 MMX\n$OPTIMIZE SPEED", comparison),
      comparison == ">" ? "rt_packed16_max" : "rt_packed16_min");
    var scalar = Compile(Selection("$CPU 80586 MMX\n$OPTIMIZE OFF", comparison));
    Assert.That(Count(packed, 0x0F, 0x65), Is.GreaterThan(0), "PCMPGTW");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  private static string Selection(string directives, string comparison) {
    var body = $"x% = a%(i%)\n  y% = b%(i%)\n  IF x% {comparison} y% THEN\n"
      + "    t% = x%\n  ELSE\n    t% = y%\n  END IF\n  c%(i%) = t%";
    return Loop(directives, n: 103, body: body).Replace("DIM i%, s%", "DIM i%, s%, x%, y%, t%");
  }

  private static string Reduction(string directives, string op, int n = 103) => $"""
    {directives}
    DECLARE FUNCTION Opaque%(BYVAL v%)
    DIM a%(1 TO {n}), i%, s%
    FOR i% = 1 TO {n}
      a%(i%) = Opaque%(i% * 379 - 20000)
    NEXT
    s% = Opaque%(123)
    FOR i% = 1 TO {n}
      s% = s% {op} a%(i%)
    NEXT
    PRINT s%; i%
    END
    FUNCTION Opaque%(BYVAL v%) NOINLINE
      ! nop
      Opaque% = v%
    END FUNCTION
    """;

  [TestCase("+")]
  [TestCase("AND")]
  [TestCase("OR")]
  [TestCase("XOR")]
  public void Execute_GivenWordReductionWithSeedAndTail_ThenMatchesScalar(string op) {
    // O0145 owns the wrapping word sum
    var vectorized = CompileCalling(Reduction("$CPU 80586 MMX\n$OPTIMIZE SPEED", op),
      op == "+" ? "rt_packed16_sum" : "rt_packed16_" + Suffix(op) + "_reduce");
    var scalar = Compile(Reduction("$CPU 80586 MMX\n$OPTIMIZE OFF", op));
    Assert.That(Count(vectorized, 0x0F, 0x77), Is.GreaterThan(0));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(vectorized)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  /// <summary>
  /// The packed kernels compute what the loop computes, for every operator, including the scalar tail:
  /// 103 elements are 25 MMX vectors and three words. The unoptimized build is the reference.
  /// </summary>
  [TestCase("+")]
  [TestCase("-")]
  [TestCase("AND")]
  [TestCase("OR")]
  [TestCase("XOR")]
  [TestCase("*")]
  public void Execute_GivenAVectorizedLoop_ThenItPrintsWhatTheScalarLoopPrints(string op) {
    var vectorized = Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", op, 103));
    var scalar = Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE OFF", op, 103));
    Assert.That(Count(vectorized, 0x0F, 0x77), Is.GreaterThan(0), "the optimized build must actually use the MMX kernel");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(vectorized)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [TestCase("MMX")]
  [TestCase("SSE2")]
  public void Compile_GivenConditionalWordLoop_ThenEmitsPackedBlend(string isa) {
    var image = Compile(Loop($"$CPU 80586 {isa}\n$OPTIMIZE SPEED", n: 103,
      body: "IF a%(i%) > b%(i%) THEN c%(i%) = b%(i%) ELSE c%(i%) = a%(i%)"), out var generator);
    Assert.That(CallsPackedSelect(generator), Is.True, "the loop calls a packed select");
    var prefix = isa == "SSE2" ? new byte[] { 0x66, 0x0F } : new byte[] { 0x0F };
    Assert.Multiple(() => {
      foreach (byte opcode in new byte[] { 0x65, 0xDB, 0xDF, 0xEB })
        Assert.That(Count(image, [.. prefix, opcode]), Is.GreaterThan(0), $"packed opcode {opcode:X2}");
      Assert.That(Count(image, 0x0F, 0x77), isa == "MMX" ? Is.GreaterThan(0) : Is.Zero);
    });
  }

  [TestCase(">", "a%(i%)", "0")]
  [TestCase("<", "0", "a%(i%)")]
  [TestCase("=", "b%(i%)", "a%(i%)")]
  [TestCase("<>", "a%(i%)", "b%(i%)")]
  [TestCase(">=", "a%(i%)", "b%(i%)")]
  [TestCase("<=", "b%(i%)", "a%(i%)")]
  public void Execute_GivenPackedSelectWithTail_ThenMatchesScalar(string op, string yes, string no) {
    var rhs = yes == "0" || no == "0" ? "0" : "b%(i%)";
    var body = $"IF a%(i%) {op} {rhs} THEN c%(i%) = {yes} ELSE c%(i%) = {no}";
    var source = Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", n: 103, body: body)
      .Replace("i% * 101 + 7", "i% * 73 - 1800");
    var vectorized = Compile(source, out var optimizedGenerator);
    var scalar = Compile(source.Replace("$OPTIMIZE SPEED", "$OPTIMIZE OFF"), out var scalarGenerator);
    Assert.That(CallsPackedSelect(optimizedGenerator), Is.True, "must actually vectorize");
    Assert.That(CallsPackedSelect(scalarGenerator), Is.False, "scalar reference must not vectorize");
    Assert.That(Count(vectorized, 0x0F, 0x77), Is.GreaterThan(0), "MMX state is released");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(vectorized)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [Test]
  public void Compile_GivenSse2PackedLoop_ThenEmitsAlignedAndSafeUnalignedVersions() {
    var image = Compile(Loop("$CPU 80586 SSE2\n$OPTIMIZE SPEED", n: 103));
    Assert.Multiple(() => {
      Assert.That(Count(image, 0x66, 0x0F, 0x6F, 0x07), Is.GreaterThan(0), "MOVDQA XMM0,[BX]");
      Assert.That(Count(image, 0x66, 0x0F, 0x7F, 0x05), Is.GreaterThan(0), "MOVDQA [DI],XMM0");
      Assert.That(Count(image, 0xF3, 0x0F, 0x6F, 0x0C), Is.GreaterThan(0), "MOVDQU XMM1,[SI]");
      Assert.That(Count(image, 0x66, 0x0F, 0xFD, 0xC1), Is.GreaterThan(0), "PADDW XMM0,XMM1");
    });
  }

  // Small constant loops can be unrolled before the packed-loop matcher sees them.
  // Exercise the runtime's short-count boundaries directly in PackedAlignmentTests.
  [TestCase(100, false)]
  [TestCase(101, false)]
  [TestCase(102, false)]
  [TestCase(104, false)]
  [TestCase(104, true)]
  public void Execute_GivenShiftedPackedLoop_ThenHeadAndTailMatchScalar(int n, bool shiftSource) {
    var body = shiftSource ? "c%(i%) = a%(i% - 1) + b%(i%)" : "c%(i%) = a%(i%) + b%(i%)";
    string Program(string mode) {
      var source = Loop("$CPU 80586 MMX\n$OPTIMIZE " + mode, n: n, body: body);
      return source.Replace($"FOR i% = 1 TO {n}\n  {body}", $"FOR i% = 2 TO {n}\n  {body}");
    }

    var vectorized = Compile(Program("SPEED"));
    var scalar = Compile(Program("OFF"));
    Assert.That(Count(vectorized, 0x0F, 0x77), Is.GreaterThan(0), "the shifted loop must vectorize");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(vectorized)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [TestCase("$CPU 80586\n$OPTIMIZE SPEED", 103)]
  [TestCase("$CPU 80586 MMX\n$OPTIMIZE OFF", 103)]
  [TestCase("$CPU 80586 MMX\n$OPTIMIZE SPEED", 4)]
  public void Compile_GivenDisabledSelectGate_ThenStaysScalar(string directives, int n) {
    Compile(Loop(directives, n: n,
      body: "IF a%(i%) > 0 THEN c%(i%) = a%(i%) ELSE c%(i%) = 0"), out var generator);
    Assert.That(CallsPackedSelect(generator), Is.False);
  }

  [Test]
  public void Compile_GivenEffectfulSelectArm_ThenStaysScalar() {
    Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED",
      body: "IF a%(i%) > 0 THEN c%(i%) = Opaque%(a%(i%)) ELSE c%(i%) = 0"), out var generator);
    Assert.That(CallsPackedSelect(generator), Is.False);
  }

  private static string StraightLine(string directives, bool unroll = false) {
    var body = unroll
      ? "FOR i% = 1 TO 4\n  c%(i%) = a%(i%) + b%(i%)\nNEXT"
      : string.Join("\n", Enumerable.Range(1, 4).Select(i => $"c%({i}) = a%({i}) + b%({i})"));
    return $"""
      {directives}
      DECLARE FUNCTION Opaque%(BYVAL v%)
      DIM a%(1 TO 100), b%(1 TO 100), c%(1 TO 4)
      DIM i%, s%
      FOR i% = 1 TO 100
        a%(i%) = Opaque%(i% * 37 + 32700)
        b%(i%) = Opaque%(i% * 101 + 7)
      NEXT
      {body}
      FOR i% = 1 TO Opaque%(4)
        PRINT c%(i%)
      NEXT
      END
      FUNCTION Opaque%(BYVAL v%) NOINLINE
        ! nop
        Opaque% = v%
      END FUNCTION
      """;
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStraightLineOrUnrolledWordAssignments_ThenPacksAndPreservesOutput(bool unroll) {
    var packed = Compile(StraightLine("$CPU 80586 MMX\n$OPTIMIZE SPEED", unroll), out var optimized);
    var scalar = Compile(StraightLine("$CPU 80586 MMX\n$OPTIMIZE OFF", unroll), out var plain);
    Assert.That(PackedAddCalls(optimized), Is.EqualTo(1), "SLP must replace the four assignments");
    Assert.That(Count(packed, 0x0F, 0xFD), Is.GreaterThan(0), "SLP must emit PADDW");
    Assert.That(PackedAddCalls(plain), Is.Zero);
    Assert.That(DosBoxRunner.RunMmx(packed), Is.EqualTo(DosBoxRunner.RunMmx(scalar)));
  }

  [TestCase("$CPU 80586\n$OPTIMIZE SPEED")]
  [TestCase("$CPU 80586 MMX")]
  [TestCase("$CPU 80586 MMX\n$OPTIMIZE OFF")]
  public void Compile_GivenStraightLineWordsWithoutTheSlpGate_ThenStaysScalar(string directives) {
    Compile(StraightLine(directives), out var generator);
    Assert.That(PackedAddCalls(generator), Is.Zero);
  }

  private const string _RECORD = """
    TYPE Vec4
      x AS INTEGER
      y AS INTEGER
      z AS INTEGER
      w AS INTEGER
    END TYPE
    SUB Fill(p AS Vec4, BYVAL n AS INTEGER) NOINLINE
      ! nop
      p.x = n
      p.y = n + 1
      p.z = n + 2
      p.w = n + 3
    END SUB
    SUB Show(p AS Vec4) NOINLINE
      PRINT p.x; p.y; p.z; p.w
    END SUB
    DIM a AS Vec4, b AS Vec4, c AS Vec4
    Fill a, 32760
    Fill b, 13
    c.x = a.x + b.x
    c.y = a.y + b.y
    c.z = a.z + b.z
    c.w = a.w + b.w
    Show c
    END
    """;

  [Test]
  public void Execute_GivenAdjacentRecordFields_ThenPacksAndPreservesWordWrap() {
    var packed = Compile("$CPU 80586 MMX\n$OPTIMIZE SPEED\n" + _RECORD);
    var scalar = Compile("$CPU 80586 MMX\n$OPTIMIZE OFF\n" + _RECORD);
    Assert.That(Count(packed, 0x0F, 0xFD), Is.GreaterThan(0), "record fields must pack");
    Assert.That(DosBoxRunner.RunMmx(packed), Is.EqualTo(DosBoxRunner.RunMmx(scalar)));
  }

  [TestCase(0, false)]
  [TestCase(1, false)]
  [TestCase(7, false)]
  [TestCase(8, false)]
  [TestCase(9, false)]
  [TestCase(10, false)]
  [TestCase(11, false)]
  [TestCase(103, false)]
  [TestCase(11, true)]
  public void Execute_GivenRuntimeTail_ThenMatchesScalarIncludingFinalCounterAndSuffix(int count, bool inPlace) {
    string Source(string optimize) {
      var source = Loop("$CPU 80586 MMX\n$OPTIMIZE " + optimize, n: 103)
        .Replace("DIM i%, s%", "DIM i%, s%, limit%")
        .Replace("FOR i% = 1 TO 103\n  c%(i%) = a%(i%) + b%(i%)\nNEXT",
          $"limit% = Opaque%({count})\nFOR i% = 1 TO limit%\n  c%(i%) = a%(i%) + b%(i%)\nNEXT\nPRINT i%")
        .Replace("s% = (s% XOR c%(i%)) + i%", "PRINT c%(i%)");
      return inPlace
        ? source.Replace("b%(i%) = Opaque%(i% * 101 + 7)",
            "b%(i%) = Opaque%(i% * 101 + 7)\n  c%(i%) = Opaque%(i% * 37 - 900)")
          .Replace("c%(i%) = a%(i%) + b%(i%)", "c%(i%) = c%(i%) + b%(i%)")
        : source;
    }
    var vectorized = Compile(Source("SPEED"));
    var scalar = Compile(Source("OFF"));
    Assert.That(Count(vectorized, 0x0F, 0xFD), Is.GreaterThan(0), "the runtime bound must reach the packed kernel");
    Assert.That(DosBoxRunner.RunMmx(vectorized), Is.EqualTo(DosBoxRunner.RunMmx(scalar)));
  }

  private static string AbsLoop(string directives, int n = 103, string destination = "a%(i%)") => $"""
    {directives}
    DECLARE FUNCTION Opaque%(BYVAL v%)
    DIM a%(0 TO {n + 1}), i%
    FOR i% = 0 TO {n + 1}
      a%(i%) = Opaque%(i% * 37 - 900)
    NEXT
    a%(1) = Opaque%(-32767 - 1)
    a%(2) = Opaque%(0)
    a%({n}) = Opaque%(-32767 - 1)
    FOR i% = 1 TO {n}
      IF a%(i%) < 0 THEN {destination} = -a%(i%)
    NEXT
    PRINT i%; a%(0); a%({n + 1})
    FOR i% = 1 TO {n}
      PRINT a%(i%);
    NEXT
    END
    FUNCTION Opaque%(BYVAL v%) NOINLINE
      ! nop
      Opaque% = v%
    END FUNCTION
    """;

  [TestCase("MMX", new byte[] { 0x0F, 0x71, 0xE1, 15 })]
  [TestCase("SSE2", new byte[] { 0x66, 0x0F, 0x71, 0xE1, 15 })]
  [TestCase("SSSE3", new byte[] { 0x66, 0x0F, 0x38, 0x1D })]
  public void Compile_GivenPackedAbsLoop_ThenEmitsTargetInstruction(string cpu, byte[] encoding) {
    var (image, generator) = CompileProgram(AbsLoop($"$CPU 80586 {cpu}\n$OPTIMIZE SPEED"));
    Assert.That(CountAbsCalls(generator), Is.EqualTo(1));
    Assert.That(Count(image, encoding), Is.GreaterThan(0));
  }

  [Test]
  public void Execute_GivenPackedAbsWithTailAndMinValue_ThenMatchesScalar() {
    var packed = Compile(AbsLoop("$CPU 80586 MMX\n$OPTIMIZE SPEED"));
    var scalar = Compile(AbsLoop("$CPU 80586 MMX\n$OPTIMIZE OFF"));
    Assert.That(Count(packed, 0x0F, 0x71, 0xE1, 15), Is.GreaterThan(0));
    Assert.That(Count(packed, 0x0F, 0x77), Is.GreaterThan(0));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [TestCase("$CPU 80586\n$OPTIMIZE SPEED", 103, "a%(i%)")]
  [TestCase("$CPU 80586 MMX\n$OPTIMIZE OFF", 103, "a%(i%)")]
  [TestCase("$CPU 80586 MMX\n$OPTIMIZE SPEED", 4, "a%(i%)")]
  [TestCase("$CPU 80586 MMX\n$OPTIMIZE SPEED", 103, "a%(i% + 1)")]
  [TestCase("$CPU 80586 MMX\n$OPTIMIZE SPEED\n$ERROR OVERFLOW ON", 103, "a%(i%)")]
  [TestCase("$CPU 80586 MMX\n$OPTIMIZE SPEED\n$ERROR ALL ON", 103, "a%(i%)")]
  public void Compile_GivenIneligibleAbsLoop_ThenStaysScalar(string directives, int n, string destination) {
    var (image, generator) = CompileProgram(AbsLoop(directives, n, destination));
    Assert.That(CountAbsCalls(generator), Is.Zero);
    Assert.That(Count(image, 0x0F, 0x71, 0xE1, 15), Is.Zero);
  }

  [TestCase(0)]
  [TestCase(3)]
  [TestCase(4)]
  [TestCase(7)]
  [TestCase(8)]
  [TestCase(9)]
  [TestCase(103)]
  public void Execute_GivenRuntimeTripCount_ThenEachVersionMatchesScalar(int count) {
    string Source(string objective) => Loop($"$CPU 80586 MMX\n$OPTIMIZE {objective}", n: 103)
      .Replace("\r\n", "\n", StringComparison.Ordinal)
      .Replace("DIM i%, s%", "DIM i%, s%, n%", StringComparison.Ordinal)
      .Replace("FOR i% = 1 TO 103\n  c%(i%) = a%(i%) + b%(i%)",
        $"n% = Opaque%({count})\nFOR i% = 1 TO n%\n  c%(i%) = a%(i%) + b%(i%)", StringComparison.Ordinal)
      .Replace("NEXT\nFOR i% = 1 TO 103\n  s%", "NEXT\nPRINT i%\nFOR i% = 1 TO 103\n  s%",
        StringComparison.Ordinal);
    Assert.That(Source("SPEED"), Does.Contain("FOR i% = 1 TO n%"), "the runtime-bound fixture must be substituted");
    var optimized = Compile(Source("SPEED"), out var optimizedGenerator);
    var scalar = Compile(Source("OFF"), out var scalarGenerator);
    var calls = PackedCalls(optimizedGenerator);
    Assert.That(calls, Has.Length.EqualTo(1), "the runtime bound must still admit a packed version");
    Assert.That(calls[0].Callee, Is.TypeOf<IrFunction>());
    Assert.That(((IrFunction)calls[0].Callee).Name, Is.EqualTo("rt_packed16_add"));
    Assert.That(calls[0].Args.ElementAt(3), Is.Not.InstanceOf<IrConstantInt>(), "the count must be computed at run time");
    Assert.That(PackedCalls(scalarGenerator), Is.Empty, "optimization OFF must keep the original scalar loop");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(optimized)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [Test]
  public void Compile_GivenRuntimeShiftedAlias_ThenNoPackedVersionIsEmitted() {
    var source = Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", n: 103,
        body: "a%(i% + 1) = a%(i%) + b%(i%)")
      .Replace("\r\n", "\n", StringComparison.Ordinal)
      .Replace("DIM i%, s%", "DIM i%, s%, n%", StringComparison.Ordinal)
      .Replace("FOR i% = 1 TO 103\n  a%(i% + 1) =",
        "n% = Opaque%(102)\nFOR i% = 1 TO n%\n  a%(i% + 1) =", StringComparison.Ordinal)
      .Replace("PRINT s%; c%(1); c%(103)", "PRINT s%; a%(1); a%(103)", StringComparison.Ordinal);
    Assert.That(source, Does.Contain("FOR i% = 1 TO n%"), "the runtime-bound fixture must be substituted");
    var optimized = Compile(source, out var optimizedGenerator);
    var scalar = Compile(source.Replace("$OPTIMIZE SPEED", "$OPTIMIZE OFF", StringComparison.Ordinal));
    Assert.That(PackedCalls(optimizedGenerator), Is.Empty, "a shifted destination observes previous stores");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(optimized)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  private static IrProfile MiddleLoopProfile(string source, int trips) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, why);
    var main = module!.FindFunction("main")!;
    // the source's loops; a pb36 loop to a run-time limit also has an "edge." copy for a limit at its
    // counter's range end, which the profile does not describe
    var loops = IrLoopAnalysis.Build(main, IrDominators.Build(main)).Loops
      .Where(loop => !loop.Header.Label.StartsWith("edge.", StringComparison.Ordinal)).ToList();
    Assert.That(loops, Has.Count.EqualTo(3), "initialization, packed computation and checksum");
    var profile = new IrProfile();
    // Broad enough not to select dominant-count peeling; stale on purpose.
    profile.RecordLoopTrips(loops[1].Header, trips, 60);
    profile.RecordLoopTrips(loops[1].Header, trips + 1, 35);
    profile.RecordLoopTrips(loops[1].Header, 103, 5);
    using var stream = new MemoryStream();
    profile.Save(stream);
    stream.Position = 0;
    return IrProfile.Load(stream);
  }

  private static void AssertPackedCall(CodeGenerator generator, string kernel) {
    Assert.That(generator.BackendEmittedNamesForTesting, Does.Contain("main"), "production machine emission");
    var main = generator.BackendModuleForTesting!.FindFunction("main")!;
    var calls = main.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>();
    Assert.That(calls.Any(call => call.Callee is IrFunction callee && callee.Name == kernel), Is.True,
      $"expected actual call to {kernel}\n{IrPrinter.Print(main)}");
  }

  [TestCase(8, 16)]
  [TestCase(16, 32)]
  public void Compile_GivenMediumTripProfileOnAvx512_ThenEmitsOnlyTheSelectedNarrowerKernel(int trips, int width) {
    var source = Loop("$CPU 80586 AVX512BW\n$OPTIMIZE SPEED", n: 103);
    var (image, generator) = Compile(source, MiddleLoopProfile(source, trips));
    AssertPackedCall(generator, $"rt_packed16_add_w{width}");

    Assert.Multiple(() => {
      Assert.That(Count(image, 0x66, 0x0F, 0xFD), width == 16 ? Is.GreaterThan(0) : Is.Zero);
      Assert.That(Count(image, 0xC5, 0xFD, 0xFD), width == 32 ? Is.GreaterThan(0) : Is.Zero);
      Assert.That(Count(image, 0x62, 0xF1, 0x7D, 0x48, 0xFD), Is.Zero);
    });
  }

  private static string RuntimeLoop(int bound, string optimize) {
    var source = Loop($"$CPU 80586 MMX\n$OPTIMIZE {optimize}\n$ERROR BOUNDS OFF\n$ERROR OVERFLOW OFF", n: 103);
    var original = "FOR i% = 1 TO 103\n  c%(i%)";
    Assert.That(source, Does.Contain(original));
    return source.Replace(original, $"FOR i% = 1 TO Opaque%({bound})\n  c%(i%)", StringComparison.Ordinal);
  }

  [Test]
  public void Compile_GivenProfiledVariableBound_ThenEmitsTheGuardedPackedCall() {
    var source = RuntimeLoop(103, "SPEED");
    var (image, generator) = Compile(source, MiddleLoopProfile(source, 8));
    AssertPackedCall(generator, "rt_packed16_add");
    Assert.That(Count(image, 0x0F, 0xFD), Is.GreaterThan(0));
    var calls = generator.BackendModuleForTesting!.FindFunction("main")!.Blocks
      .SelectMany(block => block.Instructions).OfType<IrCall>();
    var call = calls.Single(call => call.Callee is IrFunction { Name: "rt_packed16_add" });
    Assert.That(call.Args.ElementAt(3), Is.Not.InstanceOf<IrConstantInt>(), "use the runtime count, not the profile");
  }

  [TestCase(0)]
  [TestCase(7)]
  [TestCase(8)]
  [TestCase(103)]
  public void Execute_GivenProfiledRuntimeLoop_ThenTheGuardsAndPackedTailMatchTheScalarOutput(int bound) {
    var source = RuntimeLoop(bound, "SPEED");
    var (packed, generator) = Compile(source, MiddleLoopProfile(source, 8));
    AssertPackedCall(generator, "rt_packed16_add");
    Assert.That(Count(packed, 0x0F, 0xFD), Is.GreaterThan(0));
    var scalar = Compile(RuntimeLoop(bound, "OFF"));
    if (bound < 8) {
      // The short path must not execute a packed instruction, even when the binary contains one.
      Assert.That(Cpu8086.Run(packed).Output, Is.EqualTo(Cpu8086.Run(scalar).Output));
      return;
    }
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [TestCase("AVX2", new byte[] { 0xC5, 0xFD, 0x6F, 0x07 }, new byte[] { 0xC5, 0xFE, 0x6F, 0x07 })]
  [TestCase("AVX512BW", new byte[] { 0x62, 0xF1, 0x7D, 0x48, 0x6F, 0x07 },
    new byte[] { 0x62, 0xF1, 0x7E, 0x48, 0x6F, 0x07 })]
  public void Compile_GivenWidePackedLoop_ThenEmitsBothMoveVersions(string feature, byte[] aligned, byte[] unaligned) {
    var image = Compile(Loop("$CPU 80586 " + feature + "\n$OPTIMIZE SPEED"));
    Assert.Multiple(() => {
      Assert.That(Count(image, aligned), Is.GreaterThan(0), "aligned load");
      Assert.That(Count(image, unaligned), Is.GreaterThan(0), "unaligned load");
    });
  }
  [TestCase("=", 0x75)]
  [TestCase(">", 0x65)]
  public void Execute_GivenWordComparison_ThenEmitsPackedMaskAndPreservesTail(string op, int opcode) {
    string Source(string optimize) => Loop("$CPU 80586 MMX\n$OPTIMIZE " + optimize, op, 103,
      "c%(i%) = (a%(i%) {0} b%(i%))")
      .Replace("i% * 101 + 7", "i% * 37 - 900 + (i% MOD 3 - 1) * 100");
    var packed = Compile(Source("SPEED"));
    var scalar = Compile(Source("OFF"));
    Assert.That(Count(packed, 0x0F, (byte)opcode), Is.GreaterThan(0), "the compare must vectorize");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }
  [TestCase(">")]
  [TestCase("<")]
  public void Execute_GivenConditionalMinMax_ThenUsesMaskAndPreservesTail(string op) {
    string Source(string optimize) => Loop("$CPU 80586 MMX\n$OPTIMIZE " + optimize, op, 103,
      "IF a%(i%) {0} b%(i%) THEN c%(i%) = a%(i%) ELSE c%(i%) = b%(i%)")
      .Replace("i% * 101 + 7", "i% * 37 - 900 + (i% MOD 3 - 1) * 100");
    var packed = Compile(Source("SPEED"));
    var scalar = Compile(Source("OFF"));
    Assert.That(Count(packed, 0x0F, 0x65), Is.GreaterThan(0), "the compare must vectorize");
    Assert.That(Count(packed, 0x0F, 0xDF), Is.GreaterThan(0), "MMX selects with PANDN");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }
  [TestCase("ABS(a%(i%))")]
  [TestCase("MAX(a%(i%), b%(i%))")]
  [TestCase("MIN(a%(i%), b%(i%))")]
  public void Execute_GivenPackedIntrinsic_ThenMatchesScalar(string expression) {
    string Source(string optimize) => Loop("$CPU 80586 MMX\n$OPTIMIZE " + optimize, n: 103,
      body: "c%(i%) = " + expression)
      .Replace("i% * 37 - 900", "((i% - 1) * 317 - 32768) * (1 - 2 * ((i% + 1) MOD 2))")
      .Replace("i% * 101 + 7", "i% * 37 - 900");
    var packed = Compile(Source("SPEED"));
    var scalar = Compile(Source("OFF"));
    Assert.That(Count(packed, 0x0F, 0x77), Is.GreaterThan(0), "the intrinsic must vectorize");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [Test]
  public void Execute_GivenConditionalInPlaceAbs_ThenMatchesScalarIncludingMinValue() {
    string Source(string optimize) => Loop("$CPU 80586 MMX\n$OPTIMIZE " + optimize, n: 103,
      body: "IF a%(i%) < 0 THEN a%(i%) = -a%(i%)")
      .Replace("i% * 37 - 900", "((i% - 1) * 317 - 32768) * (1 - 2 * ((i% + 1) MOD 2))")
      .Replace("XOR c%(i%)", "XOR a%(i%)")
      .Replace("c%(1); c%(103)", "a%(1); a%(103)");
    var packed = Compile(Source("SPEED"));
    var scalar = Compile(Source("OFF"));
    Assert.That(Count(packed, 0x0F, 0x77), Is.GreaterThan(0), "the in-place abs must vectorize");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }
  private static string CountSource(string optimize, string key) => Loop("$CPU 80586 MMX\n$OPTIMIZE " + optimize,
    n: 103, body: $"IF a%(i%) = {key} THEN s% = s% + 1")
    .Replace("i% * 37 - 900", "i% MOD 3 - 1")
    .Replace("FOR i% = 1 TO 103\n  IF", "s% = 7\nFOR i% = 1 TO 103\n  IF")
    .Replace("FOR i% = 1 TO 103\n  s% = (s% XOR c%(i%)) + i%\nNEXT\n", "")
    .Replace("PRINT s%; c%(1); c%(103)", "PRINT s%; i%");

  [TestCase("-1")]
  [TestCase("0")]
  [TestCase("1")]
  [TestCase("-32768")]
  public void Execute_GivenEqualityCount_ThenReducesMasksAndPreservesInitialCountAndTail(string key) {
    string Source(string optimize) => CountSource(optimize, key);
    var packed = Compile(Source("SPEED"), out var generator);
    var scalar = Compile(Source("OFF"));
    Assert.That(Count(packed, 0x0F, 0x75), Is.GreaterThan(0),
      "the equality count must vectorize\n" + string.Join("\n", generator.BackendDeclines)
      + (generator.BackendModuleForTesting is { } module ? "\n" + IrPrinter.Print(module) : ""));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }
  [TestCase("0.5")]
  [TestCase("32768")]
  [TestCase("-32769")]
  public void Compile_GivenNonWordEqualityKey_ThenDoesNotTruncateItToPackedWord(string key) {
    Compile(CountSource("SPEED", key), out var generator);
    Assert.That(generator.BackendModuleForTesting?.FindFunction("rt_packed16_count_eq"), Is.Null,
      "a fractional or out-of-range key must not be rounded or truncated to a word");
  }

  [TestCase("IF a%(i%) > 0 THEN c%(i%) = b%(i%) ELSE c%(i%) = 0")]
  [TestCase("IF a%(i%) < 0 THEN c%(i%) = 0 ELSE c%(i%) = b%(i%)")]
  [TestCase("IF a%(i%) = 0 THEN c%(i%) = b%(i%) ELSE c%(i%) = 0")]
  public void Execute_GivenZeroArmSelection_ThenUsesPackedMask(string body) {
    string Source(string optimize) => Loop("$CPU 80586 MMX\n$OPTIMIZE " + optimize, n: 103, body: body)
      .Replace("i% * 37 - 900", "i% - 51");
    var packed = Compile(Source("SPEED"));
    var scalar = Compile(Source("OFF"));
    Assert.That(Count(packed, 0x0F, 0x77), Is.GreaterThan(0), "the selection must vectorize");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [TestCase("<>", false)]
  [TestCase("<=", false)]
  [TestCase(">=", false)]
  [TestCase(">", true)]
  [TestCase("<=", true)]
  public void Execute_GivenComparisonPredicate_ThenPreservesWordMask(string op, bool unsigned) {
    string Source(string optimize) {
      var source = Loop("$CPU 80586 MMX\n$OPTIMIZE " + optimize, op, 103,
        "c%(i%) = (a%(i%) {0} b%(i%))")
        .Replace("i% * 101 + 7", "i% * 37 - 900 + (i% MOD 3 - 1) * 100");
      return unsigned ? source.Replace("DIM a%(1 TO 103), b%(1 TO 103), c%(1 TO 103)",
          "DIM a(1 TO 103) AS WORD\nDIM b(1 TO 103) AS WORD\nDIM c%(1 TO 103)")
        .Replace("a%(", "a(").Replace("b%(", "b(") : source;
    }
    var packed = Compile(Source("SPEED"));
    var scalar = Compile(Source("OFF"));
    Assert.That(Count(packed, 0x0F, 0x77), Is.GreaterThan(0), "the predicate must vectorize");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }
  [TestCase(">")]
  [TestCase("=")]
  public void Execute_GivenIndependentSelectArms_ThenBlendsDifferentArrays(string op) {
    string Source(string optimize) => Loop("$CPU 80586 MMX\n$OPTIMIZE " + optimize, op, 103,
      "IF a%(i%) {0} b%(i%) THEN c%(i%) = d%(i%) ELSE c%(i%) = e%(i%)")
      .Replace("c%(1 TO 103)", "c%(1 TO 103), d%(1 TO 103), e%(1 TO 103)")
      .Replace("b%(i%) = Opaque%(i% * 101 + 7)",
        "b%(i%) = Opaque%(i% * 37 - 900 + (i% MOD 3 - 1) * 100)\n"
        + "  d%(i%) = Opaque%(i% * 2)\n  e%(i%) = Opaque%(-i%)");
    var packed = Compile(Source("SPEED"));
    var scalar = Compile(Source("OFF"));
    Assert.That(Count(packed, 0x0F, 0xDF), Is.GreaterThan(0), "the independent arms must blend");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [Test]
  public void Execute_GivenShiftedAlias_ThenRetainsScalarDependence() {
    string Source(string optimize) => Loop("$CPU 80586 MMX\n$OPTIMIZE " + optimize, n: 103,
      body: "a%(i% + 1) = (a%(i%) > b%(i%))")
      .Replace("a%(1 TO 103)", "a%(1 TO 104)")
      .Replace("XOR c%(i%)", "XOR a%(i%)")
      .Replace("c%(1); c%(103)", "a%(1); a%(104)");
    var optimized = Compile(Source("SPEED"));
    var scalar = Compile(Source("OFF"));
    Assert.That(Count(optimized, 0x0F, 0x77), Is.Zero, "a shifted overlap must not vectorize");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(optimized)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [Test]
  public void Compile_GivenConditionalCall_ThenDoesNotSpeculateArm() {
    var image = Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", body:
      "IF a%(i%) > b%(i%) THEN c%(i%) = Opaque%(a%(i%)) ELSE c%(i%) = b%(i%)"));
    Assert.That(Count(image, 0x0F, 0x77), Is.Zero, "a call in an arm is not a packed select");
  }
}
