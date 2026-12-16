using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// pb36 R4 auto-vectorisation: a counted <c>FOR i: c(i) = a(i) OP b(i)</c> over 2-byte elements becomes a
/// packed kernel (<c>Ir.Passes.PackedLoopVectorization</c> + the DOS runtime's <c>rt_packed16_*</c>) that
/// runs the widest SIMD the target declares - MMX, SSE2, AVX2 or AVX-512 - under <c>$OPTIMIZE SPEED</c>,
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

  private static byte[] Compile(string source) => Compile(source, out _);

  private static (byte[] Image, CodeGenerator Generator) CompileProgram(string source)
    => (Compile(source, out var generator), generator);

  private static byte[] Compile(string source, out CodeGenerator generator) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    generator = new CodeGenerator(model);
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return exe;
  }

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
    """;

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
      Assert.That(Count(image, 0x66, 0x0F, 0xFD), Is.GreaterThan(0), "SSE2 emits the 128-bit XMM PADDW");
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
  public void Compile_GivenAddLoopWithAvx512_ThenEmitsEvexZmmVpaddw() {
    // AVX-512 picks 512-bit ZMM (32 lanes): EVEX-encoded VPADDW (62 F1 7D 48 FD)
    var image = Compile(Loop("$CPU 80586 AVX512BW\n$OPTIMIZE SPEED"));
    Assert.That(Count(image, 0x62, 0xF1, 0x7D, 0x48, 0xFD), Is.GreaterThan(0), "AVX-512 emits EVEX VPADDW on ZMM");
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
    // a tiny trip count is left to the scalar/unroll path (n < 8)
    var image = Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", n: 4));
    Assert.That(Count(image, 0x0F, 0xFD), Is.EqualTo(0), "n < 8 is not vectorised");
  }

  [Test]
  public void Compile_GivenNonVectorizableBody_ThenStaysScalar() {
    // c(i) = a(i) + 1 is not the a(i) OP b(i) shape -> no MMX
    var image = Compile(Loop("$CPU 80586 MMX\n$OPTIMIZE SPEED", body: "c%(i%) = a%(i%) + 1"));
    Assert.That(Count(image, 0x0F, 0xFD), Is.EqualTo(0));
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
