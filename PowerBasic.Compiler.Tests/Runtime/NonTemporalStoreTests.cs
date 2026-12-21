using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Runtime;

[TestFixture]
public sealed class NonTemporalStoreTests {

  [TestCase(CpuTier.P6, CostObjective.Speed, 32768)]
  [TestCase(CpuTier.P6, CostObjective.Size, null)]
  [TestCase(CpuTier.P6, CostObjective.Balanced, null)]
  [TestCase(CpuTier.Pentium, CostObjective.Speed, null)]
  public void Cost_GivenTierAndObjective_ThenReturnsStreamingThreshold(
      CpuTier tier, CostObjective objective, int? threshold) =>
    Assert.That(new TargetCost(tier, objective).NonTemporalStoreThresholdBytes, Is.EqualTo(threshold));

  [Test]
  public void Encode_GivenSegmentedStreamingStore_ThenEmitsExactSse1Bytes() {
    var asm = new Assembler();
    asm.MovntpsTargetStore(Mem.At(Reg.DI).Es(), Reg.XMM0);
    asm.Sfence();
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x26, 0x0F, 0x2B, 0x05, 0x0F, 0xAE, 0xF8 }));
  }

  [TestCase("80586 SSE", "SPEED", true)]
  [TestCase("SSE2", "SPEED", true)]
  [TestCase("AVX", "SPEED", true)]
  [TestCase("80686", "SPEED", false)]
  [TestCase("SSE", "SIZE", false)]
  [TestCase("SSE", "OFF", false)]
  public void Compile_GivenArrayAllocation_ThenOnlyPermittedTargetsEmitFencedStreaming(
      string cpu, string objective, bool expected) {
    var image = Compile(cpu, objective);
    var store = image.AsSpan().IndexOf(new byte[] { 0x26, 0x0F, 0x2B, 0x05 });
    var fence = image.AsSpan().IndexOf(new byte[] { 0x0F, 0xAE, 0xF8 });
    Assert.Multiple(() => {
      Assert.That(store >= 0, Is.EqualTo(expected));
      Assert.That(fence >= 0, Is.EqualTo(expected));
      if (expected)
        Assert.That(fence, Is.GreaterThan(store));
    });
  }

  [TestCase(32767, true, false, false, false)]
  [TestCase(32768, true, false, false, true)]
  [TestCase(32769, true, false, false, true)]
  [TestCase(32768, false, false, false, false)]
  [TestCase(32768, true, true, false, false)]
  [TestCase(32768, true, false, true, false)]
  public void Select_GivenMemset_ThenOnlyLargeNonvolatileZeroOfKnownRamStreams(
      int bytes, bool sse, bool isVolatile, bool unknown, bool expected) {
    var memset = new IrFunction("llvm.memset.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I8, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    var fn = new IrFunction("fill", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
    var entry = fn.CreateBlock("entry");
    IrValue pointer = unknown ? fn.Parameters[0] : new IrGlobalVariable("g.buffer", IrType.I8) { Count = bytes };
    entry.Append(new IrCall(IrType.Void, memset, [
      pointer, new IrConstantInt(IrType.I8, 0), new IrConstantInt(IrType.I32, bytes),
      new IrConstantInt(IrType.I1, isVolatile ? 1 : 0),
    ]));
    entry.Append(new IrRet());
    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: true,
      Cost: new TargetCost(CpuTier.P6, CostObjective.Speed), CpuLevel: 686) { HasSse = sse };
    var machine = InstructionSelector.TrySelect(fn, out var reason, target);
    Assert.That(machine, Is.Not.Null, reason);
    var label = expected ? "rt_memset_stream" : "rt_memset";
    Assert.That(machine!.AllInstructions.Any(i => i.Opcode == MOpcode.Call
      && i.Operands is [MOperand.LabelRef targetLabel] && targetLabel.Name == label), Is.True);
  }

  // 16501 INTEGERs, 33002 bytes, is past the 32 KiB streaming threshold. The array is a frame
  // allocation of the main program, and a larger one runs its stack into the image under
  // $OPTIMIZE OFF (#946), which 17001 elements reached once the runtime grew by the QWORD routines.
  [Test]
  public void Compile_GivenExplicitWordZeroLoop_ThenTheProductionPipelineSelectsStreamingMemset() {
    const string source = """
      DIM a%(0 TO 16500), i%
      a%(0) = 7
      a%(16500) = 9
      FOR i% = 0 TO 16500
        a%(i%) = 0
      NEXT i%
      PRINT a%(0); a%(16500)
      END
      """;
    var image = CompileSource("$CPU SSE\n$OPTIMIZE SPEED\n" + source, out var generator);
    var main = generator.BackendModuleForTesting!.FindFunction("main")!;
    var fills = main.AllInstructions.OfType<IrCall>().Where(call =>
      call.Callee is IrFunction { Name: "llvm.memset.p0.i32" }).ToList();
    Assert.Multiple(() => {
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      Assert.That(fills.Any(call => call.Args.ElementAt(2) is IrConstantInt { Value: 33002 }), Is.True,
        "the explicit loop, not a separate allocation, must become the full-width memset");
      Assert.That(image.AsSpan().IndexOf(new byte[] { 0x26, 0x0F, 0x2B, 0x05 }), Is.GreaterThanOrEqualTo(0));
    });

    var baseline = Cpu8086.Run(CompileSource("$CPU 8086\n$OPTIMIZE OFF\n" + source, out _));
    var optimized = Cpu8086.Run(CompileSource("$CPU 8086\n$OPTIMIZE SPEED\n" + source, out _));
    Assert.Multiple(() => {
      Assert.That(baseline.ExitCode, Is.Zero);
      Assert.That(optimized.ExitCode, Is.Zero);
      Assert.That(baseline.Output, Is.EqualTo(" 0  0 \r\n"));
      Assert.That(optimized.Output, Is.EqualTo(baseline.Output));
    });
  }

  [Test]
  public void Compile_GivenSseStartup_ThenVectorStateIsEnabledBeforeBssVectorStores() {
    var image = Compile("SSE", "SPEED");
    var enable = image.AsSpan().IndexOf(new byte[] { 0x0F, 0x22, 0xE0 }); // MOV CR4,EAX
    var firstStore = image.AsSpan().IndexOf(new byte[] { 0x26, 0x0F, 0x11, 0x05 }); // MOVUPS ES:[DI],XMM0
    Assert.Multiple(() => {
      Assert.That(enable, Is.GreaterThanOrEqualTo(0));
      Assert.That(firstStore, Is.GreaterThan(enable));
    });
  }

  [Test]
  public void Execute_GivenLegacyArrayInitialization_ThenBothModesAgree() {
    var baseline = Cpu8086.Run(Compile("8086", "OFF"));
    var optimized = Cpu8086.Run(Compile("8086", "SPEED"));
    Assert.Multiple(() => {
      Assert.That(baseline.ExitCode, Is.Zero);
      Assert.That(optimized.ExitCode, Is.Zero);
      Assert.That(baseline.Output.Trim(), Is.EqualTo("0"));
      Assert.That(optimized.Output, Is.EqualTo(baseline.Output));
    });
  }

  private static byte[] Compile(string cpu, string objective) {
    var source = $"""
      $CPU {cpu}
      $OPTIMIZE {objective}
      DIM a%()
      REDIM a%(0 TO 17000)
      PRINT a%(17000)
      END
      """;
    return CompileSource(source, out _);
  }

  private static byte[] CompileSource(string source, out CodeGenerator generator) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return image;
  }
}
