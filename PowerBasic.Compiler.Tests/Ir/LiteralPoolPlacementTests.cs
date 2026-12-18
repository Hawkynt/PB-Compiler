using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Backend.X86Native;
using PowerBasic.Compiler.Backend.Mos6502;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LiteralPoolPlacementTests {

  private const string _SOURCE = """
    10 PRINT "COLD HOT marker diagnostic"
    20 FOR I% = 1 TO 20
    30 PRINT "HOT marker"
    40 NEXT I%
    50 PRINT "diagnostic"
    60 END
    """;

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  private static SemanticModel Bind(Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_SOURCE, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return model;
  }

  private static (IrModule Module, IrGlobalVariable Hot, IrGlobalVariable Cold, IrBasicBlock Body) CreateReads() {
    var module = new IrModule("placement");
    var hot = module.AddStringConstant("HOT marker"u8.ToArray());
    var hotSlice = module.AddStringConstant("marker"u8.ToArray());
    var cold = module.AddStringConstant("COLD HOT marker diagnostic"u8.ToArray());
    var coldSlice = module.AddStringConstant("diagnostic"u8.ToArray());
    var print = module.AddFunction(new IrFunction("rt_print_str", IrType.Void,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var condition = new IrArgument(IrType.I1, 0);
    var function = module.AddFunction(new IrFunction("main", IrType.Void, [condition]));
    var entry = function.AddBlock(new IrBasicBlock("entry"));
    var body = function.AddBlock(new IrBasicBlock("body"));
    var exit = function.AddBlock(new IrBasicBlock("exit"));

    void Read(IrBasicBlock block, IrGlobalVariable literal) =>
      block.Append(new IrCall(IrType.Void, print, [literal, new IrConstantInt(IrType.I32, literal.Bytes!.Length)]));

    Read(entry, cold);
    Read(entry, coldSlice);
    entry.Append(new IrBr(body));
    Read(body, hot);
    Read(body, hotSlice);
    body.Append(new IrCondBr(condition, body, exit));
    exit.Append(new IrRet());
    return (module, hot, cold, body);
  }

  [TestCase(true, 2)]
  [TestCase(false, 3)]
  public void Run_GivenHotAndColdContainment_WhenPartitioned_ThenOnlySameRegionBytesShare(
      bool placeHotLiterals, int removed) {
    var (module, hot, cold, _) = CreateReads();
    Assert.That(LiteralPooling.Run(module, placeHotLiterals), Is.EqualTo(removed));
    Assert.Multiple(() => {
      Assert.That(module.Globals, Does.Contain(cold));
      Assert.That(module.Globals.Contains(hot), Is.EqualTo(placeHotLiterals));
      Assert.That(module.Globals.Sum(global => global.Bytes!.Length),
        Is.EqualTo(cold.Bytes!.Length + (placeHotLiterals ? hot.Bytes!.Length : 0)),
        "the exact byte cost of separating the regions");
      Assert.That(cold.HotLiteralRegion, Is.Null);
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
    if (placeHotLiterals) {
      Assert.That(hot.HotLiteralRegion?.Function, Is.EqualTo("main"));
      Assert.That(hot.HotLiteralRegion?.LoopHeader, Is.EqualTo("body"));
      Assert.That(LiteralPooling.Run(module, true), Is.Zero);
      Assert.That(hot.HotLiteralRegion?.LoopHeader, Is.EqualTo("body"));
    }
  }

  [Test]
  public void Run_GivenOpaqueAssembly_ThenNoLiteralIsMoved() {
    var (module, hot, _, body) = CreateReads();
    body.Parent!.HasInlineAsm = true;
    Assert.That(LiteralPooling.Run(module, true), Is.Zero);
    Assert.That(hot.HotLiteralRegion, Is.Null);
  }

  [Test]
  public void Run_GivenAnObservableAddress_ThenTheLiteralStaysInTheTail() {
    var (module, hot, _, body) = CreateReads();
    body.InsertBefore(new IrCast(IrCastOp.PtrToInt, hot, IrType.I32), body.Terminator!);
    LiteralPooling.Run(module, true);
    Assert.That(hot.HotLiteralRegion, Is.Null);
    Assert.That(module.Globals, Does.Contain(hot));
  }

  [TestCaseSource(nameof(_dialects))]
  [Category("Slow")]
  public void Emit_GivenAnyDialect_ThenBothOptimizerModesPrintIdenticalBytes(Dialect dialect) {
    var expected = "COLD HOT marker diagnostic\r\n" + string.Concat(Enumerable.Repeat("HOT marker\r\n", 20))
      + "diagnostic\r\n";
    foreach (var optimize in new[] { false, true }) {
      var generator = new CodeGenerator(Bind(dialect)) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var result = Cpu8086.Run(image);
      Assert.Multiple(() => {
        Assert.That(result.ExitCode, Is.Zero);
        Assert.That(result.Output, Is.EqualTo(expected), $"{dialect}, optimize={optimize}");
      });
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Emit_GivenDosLoop_WhenOptimized_ThenHotBytesPrecedeColdData(bool com) {
    var generator = new CodeGenerator(Bind(Dialect.Pb35)) { Optimize = true, Container = DosContainer.Exe };
    var image = com ? generator.EmitCom() : generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var hot = image.AsSpan().IndexOf("HOT marker"u8);
    var cold = image.AsSpan().IndexOf("COLD HOT marker diagnostic"u8);
    Assert.Multiple(() => {
      Assert.That(hot, Is.GreaterThanOrEqualTo(0));
      Assert.That(cold, Is.GreaterThan(hot + "HOT marker"u8.Length));
      Assert.That(generator.HotLiteralOffsetsForTesting, Is.Not.Empty,
        "the native emitter, not just IR pooling, placed a literal");
    });
  }

  [TestCase(IrBackendTarget.X86_32, X86Machine.I386)]
  [TestCase(IrBackendTarget.X64, X86Machine.Amd64)]
  public void Emit_GivenFlatNativeLoop_ThenHotLiteralIsInText(IrBackendTarget target, X86Machine machine) {
    var compiled = IrBackendModule.TryCompile(Bind(Dialect.Pb35), new() {
      Target = target, Optimize = true, PortableRuntimeHeapBytes = 4096,
    }, out var why);
    Assert.That(compiled, Is.Not.Null, why);
    var program = X86NativeCompiler.TryCompile(compiled!.Module, machine, out why);
    Assert.That(program, Is.Not.Null, why);
    var asm = program!.Assembler;
    Assert.Multiple(() => {
      Assert.That(asm.Text.ToArray().AsSpan().IndexOf("HOT marker"u8), Is.GreaterThanOrEqualTo(0));
      Assert.That(asm.Data.ToArray().AsSpan().IndexOf("COLD HOT marker diagnostic"u8), Is.GreaterThanOrEqualTo(0));
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Plan_GivenAHotReference_ThenOnlySafeBoundariesAreEligible(bool safe) {
    var (module, hot, _, body) = CreateReads();
    LiteralPooling.Run(module, true);
    var function = body.Parent!;
    var plan = LiteralPoolPlacement.Plan(function.Name, function.Blocks, module.Globals,
      block => block.Label, index => safe && index == 2,
      (block, global) => block.Instructions.Any(instruction => instruction.Operands.Contains(global)));
    if (safe)
      Assert.That(plan[function.Blocks[2]], Is.EqualTo(new[] { hot }));
    else
      Assert.That(plan, Is.Empty);
  }

  [Test]
  public void Emit_GivenSizeObjective_ThenNoHotIslandsAreEmitted() {
    var generator = new CodeGenerator(Bind(Dialect.Pb35)) { Optimize = true, OptimizeSize = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(image, Is.Not.Empty);
    Assert.That(generator.HotLiteralOffsetsForTesting, Is.Empty);
  }

  [Test]
  public void Emit_Given6502Loop_WhenSpeedOptimized_ThenHotBytesPrecedeColdData() {
    var compiled = IrBackendModule.TryCompile(Bind(Dialect.Pb35), new() {
      Target = IrBackendTarget.Mos6502, Optimize = true, OptimizeForSpeed = true,
      PortableRuntimeHeapBytes = 4096, PortableRuntimeIndexBits = 16, PortableRuntimeSoftMath = true,
    }, out var why);
    Assert.That(compiled, Is.Not.Null, why);
    var image = Mos6502Compiler.TryCompile(compiled!.Module, 0x0801, 0x10000, out why);
    Assert.That(image, Is.Not.Null, why);
    var hot = image!.Bytes.AsSpan().IndexOf("HOT marker"u8);
    var cold = image.Bytes.AsSpan().IndexOf("COLD HOT marker diagnostic"u8);
    Assert.Multiple(() => {
      Assert.That(hot, Is.GreaterThanOrEqualTo(0));
      Assert.That(cold, Is.GreaterThan(hot + "HOT marker"u8.Length));
    });
  }
}
