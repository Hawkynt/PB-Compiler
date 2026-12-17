using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopDeadStoreEliminationTests {

  [TestCase(false)]
  [TestCase(true)]
  public void GivenFixedStore_WhenLoopRuns_ThenOnlyExitStoreRemains(bool postTest) {
    var (fn, body, _, store) = CreateLoop(postTest, "none");
    var pointer = store.Pointer;

    Assert.That(LoopDeadStoreElimination.Run(fn), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(body.Instructions.OfType<IrStore>(), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrStore>(), Has.One.Items);
      Assert.That(fn.AllInstructions.OfType<IrStore>().Single().Pointer, Is.SameAs(pointer));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
    Assert.That(LoopDeadStoreElimination.Run(fn), Is.Zero);
  }

  [Test]
  public void GivenPretestedLoop_WhenZeroTrips_ThenTheExitStoreIsGuarded() {
    var (fn, body, exit, _) = CreateLoop(false, "none");
    var header = fn.Blocks.Single(block => block.Label == "header");

    Assert.That(LoopDeadStoreElimination.Run(fn), Is.EqualTo(1));
    var guard = ((IrCondBr)header.Terminator!).IfFalse;
    var branch = (IrCondBr)guard.Terminator!;
    var executed = (IrPhi)branch.Condition;
    Assert.Multiple(() => {
      Assert.That(executed.IncomingFrom(fn.Entry!) is IrConstantInt { Value: 0 }, Is.True);
      Assert.That(executed.IncomingFrom(body) is IrConstantInt { Value: 1 }, Is.True);
      Assert.That(branch.IfFalse, Is.SameAs(exit));
      Assert.That(branch.IfTrue.Instructions.OfType<IrStore>(), Has.One.Items);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase("read")]
  [TestCase("write")]
  [TestCase("call")]
  [TestCase("early")]
  [TestCase("error")]
  public void GivenPotentialObserverOrExit_WhenOptimized_ThenStoreRemains(string barrier) {
    var (fn, body, _, store) = CreateLoop(false, barrier);
    Assert.Multiple(() => {
      Assert.That(LoopDeadStoreElimination.Run(fn), Is.Zero);
      Assert.That(store.Parent, Is.SameAs(body));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void GivenPortableLoop_WhenBothOptimizerModesExecute_ThenOutputIsByteIdentical(Dialect dialect) {
    const string source = """
      10 DIM A%(10)
      20 A%(1) = 77
      30 FOR I% = 1 TO 5
      40 A%(1) = I%
      50 NEXT I%
      60 PRINT A%(1)
      70 FOR I% = 2 TO 1
      80 A%(1) = 99
      90 NEXT I%
      100 PRINT A%(1)
      110 END
      """;
    var faithful = Execute(false);
    var optimized = Execute(true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful));
      Assert.That(optimized.TrimStart(), Does.StartWith("5"));
    });

    string Execute(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }
  }

  [Test]
  public void GivenExitPhi_WhenGuardIsInserted_ThenBothNewEdgesCarryTheOriginalValue() {
    var (fn, _, exit, _) = CreateLoop(false, "none");
    var header = fn.Blocks.Single(block => block.Label == "header");
    var counter = header.Phis.Single();
    var phi = exit.AppendPhi(new IrPhi(IrType.I16));
    phi.AddIncoming(counter, header);

    Assert.That(LoopDeadStoreElimination.Run(fn), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(phi.IncomingBlocks, Is.EquivalentTo(exit.Predecessors));
      Assert.That(phi.Operands, Is.All.SameAs(counter));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  private static (IrFunction Function, IrBasicBlock Body, IrBasicBlock Exit, IrStore Store)
      CreateLoop(bool postTest, string barrier) {
    var limit = new IrArgument(IrType.I16, 0, "limit");
    var fn = new IrFunction("f", IrType.I16, [limit]);
    var slot = new IrGlobalVariable("last", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    b.Br(header);
    b.Position(header);
    var counter = b.Phi(IrType.I16);
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    if (postTest)
      b.Br(body);
    else
      b.CondBr(b.Cmp(IrCmpPred.Slt, counter, limit), body, exit);
    b.Position(body);
    var store = b.Store(counter, slot);
    if (barrier == "read")
      b.Load(IrType.I16, slot);
    if (barrier == "write")
      b.Store(limit, slot);
    if (barrier == "call")
      b.Call(IrType.Void, new IrFunction("observe", IrType.Void));
    fn.HasErrorHandler = barrier == "error";
    var next = b.Add(counter, new IrConstantInt(IrType.I16, 1));
    counter.AddIncoming(next, body);
    if (postTest || barrier == "early")
      b.CondBr(b.Cmp(IrCmpPred.Slt, next, limit), header, exit);
    else
      b.Br(header);
    b.Position(exit);
    b.Ret(b.Load(IrType.I16, slot));
    return (fn, body, exit, store);
  }
}
