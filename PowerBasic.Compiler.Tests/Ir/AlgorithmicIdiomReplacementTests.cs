using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class AlgorithmicIdiomReplacementTests {

  [TestCase(1, 400, 1, IrCmpPred.Sle, 401)]
  [TestCase(10, 0, -3, IrCmpPred.Sge, -2)]
  [TestCase(0, 100, 3, IrCmpPred.Slt, 102)]
  [TestCase(32766, -32768, 1, IrCmpPred.Ne, -32768)]
  public void DeadLoop_GivenOnlyTheCounterIsLive_ThenReturnsTheExactExitValue(
      int start, int limit, int step, IrCmpPred predicate, int expected) {
    var (fn, _, header, _, ret) = MakeLoop(start, limit, step, predicate);

    Assert.That(DeadLoopElimination.Run(fn), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(header.Parent, Is.Null);
      Assert.That(ret.Value, Is.TypeOf<IrConstantInt>());
      Assert.That(((IrConstantInt)ret.Value!).Value, Is.EqualTo(expected));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void DeadLoop_GivenSourceEmptyWaitWithLiveCounter_ThenRetainsTheWait() {
    var (fn, _, header, _, _) = MakeLoop(1, 400, 1, IrCmpPred.Sle);
    header.IsSourceEmptyLoopHeader = true;

    Assert.That(DeadLoopElimination.Run(fn), Is.Zero);
    Assert.That(header.Parent, Is.SameAs(fn));
  }

  [Test]
  public void DeadLoop_GivenNonterminatingCounter_ThenRetainsTheLoop() {
    var (fn, _, header, _, _) = MakeLoop(0, 1, 2, IrCmpPred.Ne);

    Assert.That(DeadLoopElimination.Run(fn), Is.Zero);
    Assert.That(header.Parent, Is.SameAs(fn));
  }

  [Test]
  public void DeadLoop_GivenAnInternalCycle_ThenCannotAssumeTheLatchIsReached() {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var fn = new IrFunction("f", IrType.Void, [condition]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var inner = fn.CreateBlock("inner");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, 10)));
    header.Append(new IrCondBr(test, inner, exit));
    inner.Append(new IrCondBr(condition, inner, latch));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, latch);
    exit.Append(new IrRet());

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(DeadLoopElimination.Run(fn), Is.Zero);
    Assert.That(inner.Parent, Is.SameAs(fn));
  }

  [Test]
  public void DeadLoop_GivenAnExitPhiAndConditionalEntry_ThenPreservesTheOtherPath() {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var fn = new IrFunction("f", IrType.I16, [condition]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var other = fn.CreateBlock("other");
    var exit = fn.CreateBlock("exit");
    var branch = entry.Append(new IrCondBr(condition, header, other));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, 10)));
    header.Append(new IrCondBr(test, body, exit));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, body);
    other.Append(new IrBr(exit));
    var result = exit.AppendPhi(new IrPhi(IrType.I16));
    result.AddIncoming(counter, header);
    var alternate = new IrConstantInt(IrType.I16, 99);
    result.AddIncoming(alternate, other);
    exit.Append(new IrRet(result));

    Assert.That(DeadLoopElimination.Run(fn), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(branch.IfTrue, Is.SameAs(exit));
      Assert.That(branch.IfFalse, Is.SameAs(other));
      Assert.That(result.IncomingFrom(entry), Is.TypeOf<IrConstantInt>());
      Assert.That(((IrConstantInt)result.IncomingFrom(entry)!).Value, Is.EqualTo(10));
      Assert.That(result.IncomingFrom(other), Is.SameAs(alternate));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  private static (IrFunction Function, IrBasicBlock Entry, IrBasicBlock Header, IrBasicBlock Body, IrRet Return)
      MakeLoop(int start, int limit, int step, IrCmpPred predicate) {
    var fn = new IrFunction("f", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(predicate, counter, new IrConstantInt(IrType.I16, limit)));
    header.Append(new IrCondBr(test, body, exit));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, step)));
    body.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, start), entry);
    counter.AddIncoming(next, body);
    var ret = exit.Append(new IrRet(counter));
    return (fn, entry, header, body, ret);
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Execute_GivenPortableComputationLoop_ThenBothOptimizerModesAgree(Dialect dialect) {
    const string source = """
      10 T% = 0
      20 FOR I% = 1 TO 400
      30 T% = T% + 2
      40 NEXT I%
      50 PRINT I%
      60 PRINT T%
      70 END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var faithful = new CodeGenerator(model) { Optimize = false };
    var faithfulImage = faithful.EmitExecutable();
    Assert.That(faithful.Errors, Is.Empty, string.Join("; ", faithful.Errors));
    var optimized = new CodeGenerator(model) { Optimize = true, OptimizeSpeed = true };
    var optimizedImage = optimized.EmitExecutable();
    Assert.That(optimized.Errors, Is.Empty, string.Join("; ", optimized.Errors));
    var before = Cpu8086.Run(faithfulImage);
    var after = Cpu8086.Run(optimizedImage);

    Assert.Multiple(() => {
      Assert.That(before.ExitCode, Is.Zero);
      Assert.That(after.ExitCode, Is.EqualTo(before.ExitCode));
      Assert.That(after.Output, Is.EqualTo(before.Output));
      Assert.That(after.Output, Does.Contain("401").And.Contain("800"));
    });
  }
}
