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

  private static byte[] Compile(string source) => Compile(source, null).Image;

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
    var image = Compile(Loop("$CPU 80586 AVX512\n$OPTIMIZE SPEED"));
    Assert.That(Count(image, 0x62, 0xF1, 0x7D, 0x48, 0xFD), Is.GreaterThan(0), "AVX-512 emits EVEX VPADDW on ZMM");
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
  [TestCase("AVX512", "-", new byte[] { 0x62, 0xF1, 0x7D, 0x48, 0xFA })]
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
    var vectorized = CompileCalling(Reduction("$CPU 80586 MMX\n$OPTIMIZE SPEED", op), "rt_packed16_" + Suffix(op) + "_reduce");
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
    var loops = IrLoopAnalysis.Build(main, IrDominators.Build(main)).Loops;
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
    var source = Loop("$CPU 80586 AVX512\n$OPTIMIZE SPEED", n: 103);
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
}
