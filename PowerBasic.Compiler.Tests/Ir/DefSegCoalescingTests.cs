using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class DefSegCoalescingTests {

  private const string _SAMPLE = """
    DEF SEG = &HB800
    PRINT "hello"
    LOCATE 2, 1
    PRINT 42
    DEF SEG = &HA000
    POKE 100, 77
    PRINT PEEK(100)
    END
    """;

  private static IEnumerable<Dialect> AllDialects => Enum.GetValues<Dialect>();

  private static SemanticModel Bind(Dialect dialect) {
    // BASICA and GW-BASIC require line numbers; keep the entire coalescing window on one line.
    var source = dialect is Dialect.Basica or Dialect.Gw ? "10 " + _SAMPLE.ReplaceLineEndings(":") : _SAMPLE;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect),
      "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return model;
  }

  [TestCaseSource(nameof(AllDialects))]
  public void Pipeline_GivenTransparentConsoleCalls_ThenOnlyTheFinalSegmentStoreRemains(Dialect dialect) {
    var module = IrLowering.TryLowerModule(Bind(dialect), out var reason);
    Assert.That(module, Is.Not.Null, reason);
    var pipeline = IrMiddleEndPipeline.Standard();
    pipeline.VerifyEachPass = true;
    pipeline.RunOnModule(module!);

    var stores = module!.Functions.SelectMany(fn => fn.AllInstructions).OfType<IrStore>()
      .Where(store => store.Pointer is IrGlobalVariable { Name: "rt_defseg" }).ToArray();
    Assert.That(stores, Has.Length.EqualTo(1));
    Assert.That(stores[0].Value, Is.TypeOf<IrConstantInt>());
    Assert.That(unchecked((ushort)((IrConstantInt)stores[0].Value).Value), Is.EqualTo(0xA000));
  }

  [TestCaseSource(nameof(AllDialects))]
  [Category("Slow")]
  public void Execute_GivenTransparentConsoleCalls_ThenOutputAndDisplayAreUnchanged(Dialect dialect) {
    var plain = Execute(dialect, false);
    var optimized = Execute(dialect, true);
    Assert.Multiple(() => {
      Assert.That(optimized.Output, Is.EqualTo(plain.Output));
      Assert.That(optimized.Output, Does.Contain("77"));
      Assert.That(optimized.Screen, Is.EqualTo(plain.Screen));
      Assert.That(optimized.Cursor, Is.EqualTo(plain.Cursor));
    });
  }

  private static Cpu8086 Execute(Dialect dialect, bool optimize) {
    var generator = new CodeGenerator(Bind(dialect)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendDeclines, Is.Empty);
    return Cpu8086.Run(image);
  }

  [TestCase("rt_print_nl", true, 1)]
  [TestCase("rt_print_nl", false, 0)]
  [TestCase("rt_print_comma", true, 1)]
  [TestCase("rt_defseg_reset", true, 0)]
  [TestCase("rt_unknown", true, 0)]
  public void Run_GivenAConsoleOrOpaqueCall_ThenOnlySegmentTransparentStoresCoalesce(
      string name, bool isSegment, int expected) {
    var fn = new IrFunction("f", IrType.Void);
    var block = fn.CreateBlock("entry");
    var b = new IrBuilder(block);
    var cell = new IrGlobalVariable(isSegment ? "rt_defseg" : "ordinary", IrType.I16);
    var first = b.Store(new IrConstantInt(IrType.I16, 1), cell);
    var call = b.Call(IrType.Void, new IrFunction(name, IrType.Void));
    var last = b.Store(new IrConstantInt(IrType.I16, 2), cell);
    b.Ret();

    Assert.Multiple(() => {
      Assert.That(DeadStoreElim.Run(fn), Is.EqualTo(expected));
      Assert.That(block.Instructions.Contains(first), Is.EqualTo(expected == 0));
      Assert.That(block.Instructions, Does.Contain(call));
      Assert.That(block.Instructions, Does.Contain(last));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase("load")]
  [TestCase("peek")]
  [TestCase("poke")]
  [TestCase("indirect")]
  [TestCase("definition")]
  [TestCase("abi")]
  [TestCase("signature")]
  [TestCase("pointer")]
  [TestCase("block")]
  [TestCase("asm")]
  [TestCase("handler")]
  public void Run_GivenAnObserverOrUnprovenCall_ThenBothSegmentStoresRemain(string barrier) {
    var target = new IrArgument(IrType.Ptr, 0);
    var fn = new IrFunction("f", IrType.Void, [target]);
    var block = fn.CreateBlock("entry");
    var b = new IrBuilder(block);
    var cell = new IrGlobalVariable("rt_defseg", IrType.I16);
    var one = new IrConstantInt(IrType.I16, 1);
    var first = b.Store(one, cell);
    switch (barrier) {
      case "load":
        b.Load(IrType.I16, cell);
        break;
      case "peek":
        b.Call(IrType.I16, new IrFunction("rt_peek", IrType.I16, [new IrArgument(IrType.I16, 0)]), one);
        break;
      case "poke":
        b.Call(IrType.Void, new IrFunction("rt_poke", IrType.Void,
          [new IrArgument(IrType.I16, 0), new IrArgument(IrType.I16, 1)]), one, one);
        break;
      case "indirect":
        b.Call(IrType.Void, target);
        break;
      case "definition":
        var definition = new IrFunction("rt_print_nl", IrType.Void);
        new IrBuilder(definition.CreateBlock("entry")).Ret();
        b.Call(IrType.Void, definition);
        break;
      case "abi":
        b.Call(IrType.Void, new IrFunction("rt_print_nl", IrType.Void),
          IrCallConvention.Cdecl, []);
        break;
      case "signature":
        b.Call(IrType.Void, new IrFunction("rt_print_nl", IrType.Void, [new IrArgument(IrType.I16, 0)]), one);
        break;
      case "pointer":
        b.Call(IrType.Void, new IrFunction("rt_print_str", IrType.Void,
          [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]), cell, IrBuilder.ConstI32(2));
        break;
      case "block":
        var next = fn.CreateBlock("next");
        b.Br(next);
        b.Position(next);
        break;
      case "asm":
        block.Append(new IrInlineAsm("nop"));
        break;
      case "handler":
        fn.HasErrorHandler = true;
        break;
    }
    var last = b.Store(new IrConstantInt(IrType.I16, 2), cell);
    b.Ret();

    Assert.Multiple(() => {
      Assert.That(DeadStoreElim.Run(fn), Is.Zero);
      Assert.That(first.Parent, Is.Not.Null);
      Assert.That(last.Parent, Is.Not.Null);
    });
  }
}
