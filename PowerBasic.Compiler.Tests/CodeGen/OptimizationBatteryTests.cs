using System.Text;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// The optimization battery: every SUB in <c>tests/optimize/*.BAS</c> is one scenario that
/// states, in its own header comment, what the optimizer is expected to do with it - and the
/// harness checks that expectation against the bytes actually emitted for that SUB.
///
/// A scenario is written as an annotation block directly above a <c>NOINLINE</c> SUB:
/// <code>
/// ' @scenario BoundsCheckDroppedForCounterIndex
/// ' @what     a%(i%) indexed by a FOR counter proven inside the array's bounds
/// ' @expect   the Error-9 bounds check disappears entirely
/// ' @assert   absent-call rt_bounds
/// ' @status   done
/// SUB BoundsCheckDroppedForCounterIndex NOINLINE
/// </code>
///
/// Assertions (repeatable; every one must hold):
/// <list type="bullet">
///   <item><c>present &lt;pattern&gt;</c> / <c>absent &lt;pattern&gt;</c> - a named byte
///     pattern from <see cref="_patterns"/> occurs (or not) inside the SUB's code.</item>
///   <item>A pattern may name ALTERNATIVES as <c>a|b</c>, holding when any of them occurs. That is
///     for an expectation about the OPERATION rather than one encoding of it: the reciprocal
///     multiply is the same optimization whether the allocator parked the magic number in BX or in
///     CX, so <c>present imul-bx|imul-cx</c> says what the scenario means and
///     <c>present imul-bx</c> only says what one emitter happened to do. Keep the alternatives to
///     encodings of a single operation - a list spanning two different instructions asserts
///     nothing.</item>
///   <item><c>present-call &lt;label&gt;</c> / <c>absent-call &lt;label&gt;</c> - the SUB
///     contains (or not) a near call whose target is that runtime label or procedure.</item>
///   <item><c>count &lt;pattern&gt; &lt;n&gt;</c> - the pattern occurs exactly n times (says what
///     present/absent cannot: a value loaded ONCE, not recomputed). Alternatives separated by
///     <c>|</c> are summed.</item>
///   <item><c>bytes&lt;= &lt;n&gt;</c> - the SUB's emitted code is at most n bytes.</item>
///   <item><c>smaller-than-unoptimized</c> - the SUB shrank versus the same source with the
///     optimizer off.</item>
///   <item><c>estimated-cycles&lt;= &lt;n&gt;</c> / <c>estimated-cycles-better-than-unoptimized</c> -
///     static serial estimates for a scenario with an explicit <c>@target</c> profile.</item>
///   <item>Native profiles also accept vector-width requirements and loop-level load/throughput assertions.</item>
/// </list>
///
/// <c>@status done</c> scenarios gate the build; <c>@status roadmap</c> ones are reported but
/// never fail - that is how a not-yet-implemented idea is parked in the battery: write the
/// scenario, watch it report as roadmap, implement the optimization, flip the status.
/// </summary>
[TestFixture]
public sealed class OptimizationBatteryTests {

  private static readonly string _batteryDir =
    Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "tests", "optimize"));

  /// <summary>
  /// Named 8086 byte patterns an expectation can name. Kept small and literal on purpose: each
  /// entry is one unambiguous encoding the optimizer either produces or avoids. Add to it when a
  /// new scenario needs a new shape.
  /// </summary>
  private static readonly Dictionary<string, byte[]> _patterns = new(StringComparer.OrdinalIgnoreCase) {
    ["imul-bx"] = [0xF7, 0xEB],          // IMUL BX   - signed 16x16 -> 32 in DX:AX
    ["imul-cx"] = [0xF7, 0xE9],          // IMUL CX   - the same multiply out of the other register
    ["mul-bx"] = [0xF7, 0xE3],           // MUL BX    - unsigned 16x16 -> 32
    ["idiv-bx"] = [0xF7, 0xFB],          // IDIV BX   - signed 32/16 divide
    ["div-bx"] = [0xF7, 0xF3],           // DIV BX    - unsigned 32/16 divide
    ["cmp-ax-bx"] = [0x39, 0xD8],        // CMP AX,BX - a 16-bit comparison
    ["cmp-ax-frame"] = [0x3B, 0x46],     // CMP AX,[BP+disp8] - the same comparison against an
                                         // operand left in the frame instead of staged through BX
    ["cmp-frame-ax"] = [0x39, 0x46],     // CMP [BP+disp8],AX - the same comparison with the operands swapped
    ["cmp-dx-cx"] = [0x39, 0xCA],        // CMP DX,CX - the high-word compare of a signed 32-bit fold
    ["cmp-ax-imm"] = [0x83, 0xF8],       // CMP AX,imm8 - a comparison against a small constant
    ["cmp-frame-imm"] = [0x83, 0x7E],    // CMP WORD PTR [BP+disp8],imm8 - the same against a frame
                                         // cell, without loading it into the accumulator first
    ["cmp-si-imm"] = [0x83, 0xFE],       // CMP SI,imm8 - the same with the value resident in SI
    ["and-ax-imm8"] = [0x83, 0xE0],      // AND AX,imm8 - a bit mask materialized (the bit test avoids it)
    ["sub-ax-bx"] = [0x29, 0xD8],        // SUB AX,BX
    ["sbb-dx-cx"] = [0x19, 0xCA],        // SBB DX,CX - the 2nd instruction of every 32-bit compare/subtract
    ["adc-dx-cx"] = [0x11, 0xCA],        // ADC DX,CX - the 2nd instruction of a 32-bit add
    ["rep-stosw"] = [0xF3, 0xAB],        // REP STOSW - the frame/array zero fill
    ["cwd"] = [0x99],                    // CWD       - sign-extend AX into DX:AX
    ["xor-ax-ax"] = [0x31, 0xC0],        // XOR AX,AX - the zero idiom
    ["push-ax-pop-ax"] = [0x50, 0x58],   // PUSH AX / POP AX - staging that cancels itself out
    ["mov-ax-mem-bx"] = [0x8B, 0x87],    // MOV AX,[BX+disp16] - one read of an array element
    ["mov-dx-mem-bx"] = [0x8B, 0x17],    // MOV DX,[BX] - the same read through a stepped pointer
    ["mov-ax-frame"] = [0x8B, 0x46],     // MOV AX,[BP+disp8] - a read of a frame cell
    ["add-ax-mem-bx"] = [0x03, 0x87],    // ADD AX,[BX+disp16] - an array element fused into the op
    ["add-di-mem-bx"] = [0x03, 0x3F],    // ADD DI,[BX] - an element read straight into the accumulate
    ["add-di-mem-si"] = [0x03, 0x3C],    // ADD DI,[SI] - the same through the other pointer register
    ["add-di-mem-bp"] = [0x03, 0x7E],    // ADD DI,[BP+disp8] - accumulate a frame scratch into the resident register
    ["add-si-ax"] = [0x01, 0xC6],        // ADD SI,AX - the same accumulate with the term already
                                         // in a register, so nothing goes through the frame at all
    ["add-bx-2"] = [0x83, 0xC3, 0x02],   // ADD BX,2  - the element pointer stepping over 2-byte elements
    ["add-si-2"] = [0x83, 0xC6, 0x02],   // ADD SI,2  - the same pointer, allocated to SI
    ["mov-bx-ax"] = [0x89, 0xC3],        // MOV BX,AX - an address computed into the index register
    ["mov-ax-minus1"] = [0xB8, 0xFF, 0xFF],  // MOV AX,-1 - PB's TRUE, materialized from a comparison
    ["test-ax-ax"] = [0x85, 0xC0],       // TEST AX,AX - the branch reading that materialized truth value
    ["jmp-to-next"] = [0xEB, 0x00],      // JMP +0 - a jump to the following instruction
    ["mov-mem-imm"] = [0xC7, 0x46],      // MOV WORD PTR [BP+disp8],imm16 - a constant straight into a local
    ["fild-dword"] = [0xDB, 0x06],       // FILD dword [mem] - an integer entering the x87
    ["fistp-dword"] = [0xDB, 0x1E],      // FISTP dword [mem] - and coming back out
  };

  // Raw absence of a one-byte opcode is not meaningful: an address, displacement or immediate can
  // contain the same byte. Use a surrounding instruction signature where the battery asks that such
  // an opcode disappear. CWD in the parity scenario belongs to the signed MOD power-of-two bias path,
  // whose next instruction is AND DX,imm8 (83 E2 xx); SGN's intentional CWD/NEG/ADC remains detectable
  // through the ordinary one-byte presence assertion above.
  private static readonly Dictionary<string, byte[]> _absenceSignatures = new(StringComparer.OrdinalIgnoreCase) {
    ["cwd"] = [0x99, 0x83, 0xE2],
  };

  /// <summary>One annotated scenario: a NOINLINE procedure plus what is expected of its code.</summary>
  private sealed record Scenario(string Name, string What, string Expect, string Status, IReadOnlyList<string> Asserts, int Line, string Target) {
    public bool IsRoadmap => this.Status.Equals("roadmap", StringComparison.OrdinalIgnoreCase);
  }

  /// <summary>A compiled battery file: the raw code image plus the per-procedure byte extents.</summary>
  private sealed class Compiled {
    public required byte[] Code { get; init; }
    public required CodeGenerator.ListingInfo Listing { get; init; }
    public OptimizationBatteryNative? Native { get; init; }
    public required IReadOnlyDictionary<string, (int Start, int End)> Extents { get; init; }

    public ReadOnlySpan<byte> CodeOf(string procedure) {
      var (start, end) = this.Extents[procedure];
      return this.Code.AsSpan(start, end - start);
    }
  }

  /// <summary>Every battery file, by name - the fixture resolves it under tests/optimize/.</summary>
  public static IEnumerable<string> Batteries() {
    if (!Directory.Exists(_batteryDir))
      yield break;
    foreach (var file in Directory.EnumerateFiles(_batteryDir, "*.BAS").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
      yield return Path.GetFileName(file);
  }


  /// <summary>
  /// Gate 4 of the direct-emitter retirement: the same expectations with the x86-16 back end FORCED.
  /// What the routed path does not meet is the work list for the IR and machine passes - it is not a
  /// reason to keep syntax-to-machine lowering, and it is not a reason to reproduce the direct
  /// emitter's instruction shapes either.
  ///
  /// <para>
  /// Reported against a recorded baseline rather than gating, because most of these assertions name a
  /// specific INSTRUCTION, and a routed sequence that reaches the same result by another shape is not
  /// a regression. The baseline is what stops the list growing quietly.
  /// </para>
  /// <para>
  /// <b>An unmet byte-pattern expectation is not a behavioural one.</b> The clearest case here is
  /// <c>IndexRangeUnknownKeepsCheck</c>, the control that proves the range lattice does not simply
  /// drop every bounds check: it asserts <c>present-call rt_raise</c>, and the routed image calls no
  /// raise routine at all - yet an out-of-range index traps with error 9 in both optimizer modes,
  /// because the routed path performs the check INLINE and jumps to the handler. The assertion
  /// encodes the direct emitter's mechanism, not the language's promise.
  /// </para>
  /// </summary>
  [TestCaseSource(nameof(Batteries))]
  public void Battery_GivenScenarios_WhenTheBackEndIsForced_ThenTheUnmetListDoesNotGrow(string battery) {
    var file = Path.Combine(_batteryDir, battery);
    var source = File.ReadAllText(file);
    var scenarios = ParseScenarios(source);
    Assert.That(scenarios, Is.Not.Empty, $"{Path.GetFileName(file)} declares no @scenario blocks");

    var optimizedByTarget = CompileVariants(source, file, scenarios, optimize: true);
    var plainByTarget = CompileVariants(source, file, scenarios, optimize: false);

    var unmet = new List<string>();
    foreach (var scenario in scenarios) {
      var optimized = optimizedByTarget[scenario.Target];
      var plain = plainByTarget[scenario.Target];
      if (!optimized.Extents.ContainsKey(scenario.Name)) {
        unmet.Add($"{scenario.Name}: absent from the routed image");
        continue;
      }
      foreach (var assertion in scenario.Asserts) {
        var (ok, detail) = Evaluate(assertion, scenario.Name, optimized, plain, scenario.Target);
        if (!ok)
          unmet.Add($"{scenario.Name}: {assertion} -> {detail}");
      }
    }

    TestContext.Out.WriteLine($"{Path.GetFileName(file)}: {scenarios.Count} scenarios, {unmet.Count} unmet with routing forced"
      + (unmet.Count == 0 ? "" : Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", unmet)));
    Assert.That(unmet.Count, Is.LessThanOrEqualTo(_forcedBackendUnmet[Path.GetFileName(file)]),
      "the routed path now misses MORE of the battery's expectations than the recorded baseline:"
        + Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", unmet));
  }

  /// <summary>
  /// How many of each battery's expectations the routed path does not meet today. Recorded so the
  /// number can only go down: every one of them is either an IR/machine pass still to write or a
  /// fixture that encodes the legacy instruction sequence and wants rewriting, and telling those two
  /// apart is done one at a time, by argument, not by relaxing the gate.
  ///
  /// <para>
  /// The three left are one missing pass, not three. <c>AccumulateOverArrayIsHandQuality</c> and
  /// <c>MaxScanReadsEachElementOnce</c> both walk an array by index, and the routed path recomputes
  /// <c>base + i*2</c> from scratch every iteration - sign-extending a 16-bit counter into 32 bits
  /// to do it - where the direct emitter strength-reduces the index to a pointer it steps by 2.
  /// That is induction-variable strength reduction, and it is the last thing between the routed
  /// path and this battery.
  /// </para>
  /// <para>
  /// What the earlier, larger number mostly was: scenarios driven from the main body with ONE
  /// literal argument, which the routed path's interprocedural propagation folded away entirely -
  /// so the construct under test no longer existed to assert about. A second call site restores it.
  /// See the <c>@note</c> on each, and <c>IndexRangeUnknownKeepsCheck</c>, where the same thing was
  /// found first.
  /// </para>
  /// </summary>
  private static readonly IReadOnlyDictionary<string, int> _forcedBackendUnmet =
    new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) {
      ["CODEGEN.BAS"] = 3,
      ["CYCLES.BAS"] = 0,
      ["RANGES.BAS"] = 0,
    };

  [TestCaseSource(nameof(Batteries))]
  public void Battery_GivenScenarios_WhenCompiledOptimized_ThenEachExpectationHolds(string battery) {
    var file = Path.Combine(_batteryDir, battery);
    var source = File.ReadAllText(file);
    var scenarios = ParseScenarios(source);
    Assert.That(scenarios, Is.Not.Empty, $"{Path.GetFileName(file)} declares no @scenario blocks");

    var optimizedByTarget = CompileVariants(source, file, scenarios, optimize: true);
    var plainByTarget = CompileVariants(source, file, scenarios, optimize: false);

    var failures = new List<string>();
    var roadmap = new List<string>();
    foreach (var scenario in scenarios) {
      var optimized = optimizedByTarget[scenario.Target];
      var plain = plainByTarget[scenario.Target];
      if (!optimized.Extents.ContainsKey(scenario.Name)) {
        Report(scenario, $"no procedure named '{scenario.Name}' survived to the image - is it called from the main body, and is it NOINLINE?");
        continue;
      }
      foreach (var assertion in scenario.Asserts) {
        var (ok, detail) = Evaluate(assertion, scenario.Name, optimized, plain, scenario.Target);
        if (!ok)
          Report(scenario, $"{assertion} -> {detail}");
      }
    }

    void Report(Scenario scenario, string message) {
      var line = $"{Path.GetFileName(file)}({scenario.Line}) {scenario.Name}: {message}";
      (scenario.IsRoadmap ? roadmap : failures).Add(line);
    }

    if (roadmap.Count > 0)
      TestContext.Out.WriteLine("roadmap scenarios (reported, not gating):" + Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", roadmap));
    TestContext.Out.WriteLine($"{scenarios.Count} scenarios, {roadmap.Count} roadmap expectation(s) still unmet");
    Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
  }

  /// <summary>
  /// The battery must also RUN: its main body drives every scenario and prints one line each,
  /// which must match the sibling <c>.expected</c> file. An optimization that changes behaviour
  /// is a bug however good the emitted code looks. Skipped without DOSBox.
  /// </summary>
  [TestCaseSource(nameof(Batteries))]
  public void Battery_GivenScenarios_WhenRunUnderDosBox_ThenOutputMatchesGoldenBothWays(string battery) {
    var file = Path.Combine(_batteryDir, battery);
    var expectedFile = Path.ChangeExtension(file, ".expected");
    Assume.That(File.Exists(expectedFile), $"no golden output next to {Path.GetFileName(file)}");
    var source = File.ReadAllText(file);
    var expected = DosBoxRunner.Normalize(File.ReadAllText(expectedFile));

    foreach (var (target, variant) in SourceVariants(source, ParseScenarios(source))) {
      var profile = target.Length == 0 ? null : OptimizationBatteryTarget.Parse(target);
      foreach (var optimize in (bool[])[false, true]) {
        var model = Bind(variant, file);
        string output;
        if (profile is { IsNative: true }) {
          output = OptimizationBatteryNative.Compile(model, optimize, profile).Run();
        } else {
          var generator = new CodeGenerator(model) { Optimize = optimize };
          var exe = generator.EmitExecutable();
          Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
          output = DosBoxRunner.Run(exe);
        }
        Assert.That(DosBoxRunner.Normalize(output), Is.EqualTo(expected),
          $"{Path.GetFileName(file)} target={target} with optimize={optimize}");
      }
    }
  }

  [Test]
  public void Battery_GivenTargetAndCycleLimit_WhenCompiled_ThenTheAssertionUsesProcedureBytes() {
    const string source = """
      DECLARE SUB Probe(BYVAL n%)
      Probe 3
      Probe 5
      END
      ' @scenario Probe
      ' @target 8086-speed
      ' @assert estimated-cycles<= 10000
      SUB Probe(BYVAL n%) NOINLINE
        PRINT n%
      END SUB
      """;
    var scenarios = ParseScenarios(source);
    var scenario = scenarios.Single();
    var optimized = CompileVariants(source, "cycles.bas", scenarios, true)[scenario.Target];
    var plain = CompileVariants(source, "cycles.bas", scenarios, false)[scenario.Target];
    var result = Evaluate(scenario.Asserts.Single(), scenario.Name, optimized, plain, scenario.Target);
    Assert.That(result.Ok, Is.True, result.Detail);
    Assert.That(Evaluate("estimated-cycles<= 0", scenario.Name, optimized, plain, scenario.Target).Ok, Is.False);
    Assert.That(Evaluate(scenario.Asserts.Single(), scenario.Name, optimized, plain, "").Ok, Is.False);
  }

  [Test]
  public void Battery_GivenDuplicateTarget_WhenParsed_ThenItIsRejected() {
    const string source = """
      ' @scenario Probe
      ' @target 8086-speed
      ' @target generic-size
      SUB Probe NOINLINE
      END SUB
      """;
    Assert.Throws<InvalidOperationException>(() => ParseScenarios(source));
  }

  [Test]
  public void Battery_GivenUnsupportedRequirement_WhenParsed_ThenItIsRejected() {
    const string source = """
      ' @scenario Probe
      ' @target 8086-speed
      ' @require vector-widht 256
      SUB Probe NOINLINE
      END SUB
      """;
    Assert.Throws<InvalidOperationException>(() => ParseScenarios(source));
  }

  [Test]
  public void Battery_GivenNativeTarget_WhenCompiled_ThenScalarCodeCannotSatisfyVectorAssertions() {
    const string source = """
      DECLARE SUB Probe(BYVAL n%)
      Probe 3
      Probe 5
      END
      ' @scenario Probe
      ' @target x86-64-sse2
      ' @require vector-width 128
      ' @assert vectorized-loop
      SUB Probe(BYVAL n%) NOINLINE
        DIM i%, total%
        FOR i% = 1 TO n%
          total% = total% + i%
        NEXT
        PRINT total%
      END SUB
      """;
    var scenarios = ParseScenarios(source);
    var scenario = scenarios.Single();
    var plain = CompileVariants(source, "cycles.bas", scenarios, false)[scenario.Target];
    Assert.That(plain.Native, Is.Not.Null, "the native profile must not use the DOS emitter");
    Assert.That(plain.CodeOf(scenario.Name).Length, Is.Positive);
    foreach (var assertion in scenario.Asserts)
      Assert.That(Evaluate(assertion, scenario.Name, plain, plain, scenario.Target).Ok, Is.False, assertion);
  }

  #region annotations

  /// <summary>Reads the <c>' @key value</c> blocks; a block ends at the SUB/FUNCTION it describes.</summary>
  private static List<Scenario> ParseScenarios(string source) {
    var scenarios = new List<Scenario>();
    var lines = source.Replace("\r\n", "\n").Split('\n');
    string? name = null, what = null, expect = null, status = null, target = null;
    var asserts = new List<string>();
    var line = 0;

    for (var i = 0; i < lines.Length; ++i) {
      var text = lines[i].Trim();
      if (text.StartsWith('\'')) {
        var body = text.TrimStart('\'', ' ', '=');
        if (!body.StartsWith('@'))
          continue;
        var space = body.IndexOf(' ');
        var (key, value) = space < 0 ? (body[1..], "") : (body[1..space], body[(space + 1)..].Trim());
        switch (key.ToLowerInvariant()) {
          case "scenario": name = value; line = i + 1; break;
          case "what": what = value; break;
          case "expect": expect = value; break;
          case "status": status = value; break;
          case "assert": asserts.Add(value); break;
          case "require": {
            var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || parts[0] != "vector-width" || !int.TryParse(parts[1], out var bits)
                || bits is not (128 or 256 or 512))
              throw new InvalidOperationException($"unsupported @require '{value}' at line {i + 1}");
            asserts.Add("require " + value);
            break;
          }
          case "target":
            if (target is not null)
              throw new InvalidOperationException($"duplicate @target at line {i + 1}");
            _ = OptimizationBatteryTarget.Parse(value);
            target = value;
            break;
        }
        continue;
      }
      if (name == null || text.Length == 0)
        continue;
      // the first non-comment line closes the block; it must be the procedure it describes
      if (text.StartsWith("SUB ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("FUNCTION ", StringComparison.OrdinalIgnoreCase))
        scenarios.Add(new(name, what ?? "", expect ?? "", status ?? "done", [.. asserts], line, target ?? ""));
      (name, what, expect, status, target) = (null, null, null, null, null);
      asserts.Clear();
    }
    return scenarios;
  }

  #endregion

  #region compilation

  private static IEnumerable<(string Target, string Source)> SourceVariants(string source,
      IReadOnlyList<Scenario> scenarios) {
    if (scenarios.Count == 0 || scenarios.Any(scenario => scenario.Target.Length == 0))
      yield return ("", source);
    foreach (var target in scenarios.Select(scenario => scenario.Target)
        .Where(target => target.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase))
      yield return (target, OptimizationBatteryTarget.Parse(target).ConfigureSource(source));
  }

  private static Dictionary<string, Compiled> CompileVariants(string source, string path,
      IReadOnlyList<Scenario> scenarios, bool optimize)
    => SourceVariants(source, scenarios).ToDictionary(variant => variant.Target,
      variant => Compile(variant.Source, path, optimize, variant.Target), StringComparer.OrdinalIgnoreCase);

  private static SemanticModel Bind(string source, string path) {
    var name = Path.GetFileName(path);
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, name, Dialect.Pb36), name, Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static Compiled Compile(string source, string path, bool optimize, string target) {
    var model = Bind(source, path);
    if (target.Length != 0 && OptimizationBatteryTarget.Parse(target) is { IsNative: true } profile) {
      var native = OptimizationBatteryNative.Compile(model, optimize, profile);
      return new() { Code = native.Code, Listing = default, Extents = native.Extents, Native = native };
    }
    var generator = new CodeGenerator(model) { Optimize = optimize};
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var listing = generator.DescribeImage();

    // the listing's offsets index the raw image, which the MZ header prefixes
    var code = PowerBasic.Compiler.Tests.Exec.DosImageCode.ByListingOffset(exe);

    // a procedure runs to the next thing bound after it - the next procedure, the first runtime
    // label past it, or the end of the code
    var boundaries = listing.Procedures.Where(p => p.CodeOffset >= 0).Select(p => p.CodeOffset)
      .Concat(listing.RuntimeLabels.Where(l => !l.IsConstant).Select(l => l.Offset))
      .Append(Math.Min(listing.CodeLength, code.Length))
      .Distinct().OrderBy(o => o).ToList();
    var extents = new Dictionary<string, (int Start, int End)>(StringComparer.OrdinalIgnoreCase);
    foreach (var procedure in listing.Procedures.Where(p => p is { CodeOffset: >= 0, IsExternal: false })) {
      var end = boundaries.FirstOrDefault(o => o > procedure.CodeOffset, code.Length);
      end = Math.Min(end, code.Length);
      // the word alignment of what follows can leave one zero byte after the RET, which is no instruction
      if (end % 2 == 0 && end - procedure.CodeOffset >= 2 && code[end - 1] == 0 && code[end - 2] == 0xC3)
        --end;
      extents[procedure.Name] = (procedure.CodeOffset, end);
    }
    return new() { Code = code, Listing = listing, Extents = extents };
  }

  #endregion

  #region assertions

  private static (bool Ok, string Detail) Evaluate(string assertion, string procedure, Compiled optimized,
      Compiled plain, string target) {
    var space = assertion.IndexOf(' ');
    var verb = (space < 0 ? assertion : assertion[..space]).Trim();
    var argument = space < 0 ? "" : assertion[(space + 1)..].Trim();
    var code = optimized.CodeOf(procedure);

    if (optimized.Native is { } native && verb.ToLowerInvariant() is not ("bytes<=" or "smaller-than-unoptimized"))
      return native.Evaluate(verb.ToLowerInvariant(), argument.ToLowerInvariant(), procedure, plain.Native);

    switch (verb.ToLowerInvariant()) {
      case "present":
      case "absent": {
        var absent = verb.Equals("absent", StringComparison.OrdinalIgnoreCase);
        var alternatives = argument.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hit = (string?)null;
        foreach (var alternative in alternatives) {
          if (!_patterns.TryGetValue(alternative, out var pattern))
            return (false, $"unknown byte pattern '{alternative}' (known: {string.Join(", ", _patterns.Keys.Order())})");
          if (absent && _absenceSignatures.TryGetValue(alternative, out var absenceSignature))
            pattern = absenceSignature;
          if (code.IndexOf(pattern) >= 0) {
            hit = alternative;
            break;
          }
        }
        return (hit is not null == !absent, hit is not null ? $"{hit} is present" : $"{argument} is absent");
      }

      case "present-call":
      case "absent-call": {
        var called = CallTargets(optimized, procedure);
        var found = called.Contains(argument);
        var want = verb.Equals("present-call", StringComparison.OrdinalIgnoreCase);
        return (found == want, found
          ? $"calls {argument}"
          : $"does not call {argument} (calls: {(called.Count == 0 ? "nothing" : string.Join(", ", called.Order()))})");
      }

      case "count": {
        // "count <pattern> <n>" - the pattern occurs exactly n times. Says what present/absent
        // cannot: that a value is loaded ONCE per iteration rather than recomputed.
        var parts = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !int.TryParse(parts[1], out var want))
          return (false, $"'{argument}' is not '<pattern> <count>'");
        // alternatives are summed: encodings of one operation, counted wherever each occurs
        var seen = 0;
        foreach (var alternative in parts[0].Split('|', StringSplitOptions.RemoveEmptyEntries)) {
          if (!_patterns.TryGetValue(alternative, out var counted))
            return (false, $"unknown byte pattern '{alternative}' (known: {string.Join(", ", _patterns.Keys.Order())})");
          for (var at = 0; at + counted.Length <= code.Length; ++at)
            if (code[at..].StartsWith(counted))
              ++seen;
        }
        return (seen == want, $"{parts[0]} occurs {seen}x, expected {want}x");
      }

      case "bytes<=": {
        if (!int.TryParse(argument, out var limit))
          return (false, $"'{argument}' is not a byte count");
        return (code.Length <= limit, $"{code.Length} bytes");
      }

      case "smaller-than-unoptimized": {
        if (!plain.Extents.ContainsKey(procedure))
          return (false, "the unoptimized build has no such procedure");
        var before = plain.CodeOf(procedure).Length;
        return (code.Length < before, $"{before} -> {code.Length} bytes");
      }

      case "estimated-cycles<=":
      case "estimated-cycles-better-than-unoptimized": {
        if (target.Length == 0)
          return (false, "cycle assertions require an explicit @target");
        var compare = verb.Equals("estimated-cycles-better-than-unoptimized", StringComparison.OrdinalIgnoreCase);
        if (compare && !plain.Extents.ContainsKey(procedure))
          return (false, "the unoptimized build has no such procedure");
        return OptimizationBatteryCycles.Evaluate(verb, argument, code,
          compare ? plain.CodeOf(procedure) : ReadOnlySpan<byte>.Empty, OptimizationBatteryTarget.Parse(target).Cost);
      }

      default:
        return (false, $"unknown assertion verb '{verb}'");
    }
  }

  /// <summary>
  /// The named targets of the near calls (<c>E8 rel16</c>) inside a procedure. A linear scan, so
  /// it only reports a call when the decoded target lands exactly on a bound runtime label or
  /// procedure entry - an immediate byte that happens to be 0xE8 practically never does.
  /// </summary>
  private static HashSet<string> CallTargets(Compiled battery, string procedure) {
    var byOffset = new Dictionary<int, string>();
    foreach (var label in battery.Listing.RuntimeLabels.Where(l => !l.IsConstant))
      byOffset.TryAdd(label.Offset, label.Name);
    foreach (var proc in battery.Listing.Procedures.Where(p => p.CodeOffset >= 0))
      byOffset.TryAdd(proc.CodeOffset, proc.Name);

    var (start, end) = battery.Extents[procedure];
    var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    for (var i = start; i + 2 < end; ++i) {
      if (battery.Code[i] != 0xE8)
        continue;
      var target = i + 3 + BitConverter.ToInt16(battery.Code, i + 1);
      if (byOffset.TryGetValue(target, out var name))
        targets.Add(name);
    }
    return targets;
  }

  #endregion
}
