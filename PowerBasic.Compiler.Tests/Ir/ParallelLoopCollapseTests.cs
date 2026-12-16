using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ParallelLoopCollapseTests {

  internal static (IrModule Module, IrBasicBlock Entry, IrBasicBlock Header, IrBasicBlock Exit) CreateNest(
      int outerTrips, int innerTrips, bool overlap = false, bool liveCounters = false,
      bool capture = false, bool stepped = false, int destinationCount = 16384) {
    var module = new IrModule("collapse");
    var destination = module.AddGlobal(new IrGlobalVariable("destination", IrType.I8) { Count = destinationCount });
    var finalOuter = module.AddGlobal(new IrGlobalVariable("finalOuter", IrType.I32));
    var finalInner = module.AddGlobal(new IrGlobalVariable("finalInner", IrType.I32));
    var fn = module.AddFunction(new IrFunction("f", IrType.Void));
    var entry = fn.CreateBlock("entry");
    var outer = fn.CreateBlock("outer");
    var pre = fn.CreateBlock("inner.pre");
    var inner = fn.CreateBlock("inner");
    var body = fn.CreateBlock("body");
    var latch = fn.CreateBlock("outer.latch");
    var exit = fn.CreateBlock("exit");
    IrValue root = capture ? entry.Append(new IrAlloca(IrType.I8) { Count = 16384 }) : destination;
    entry.Append(new IrBr(outer));

    var i = outer.AppendPhi(new IrPhi(IrType.I32));
    var j = inner.AppendPhi(new IrPhi(IrType.I32));
    var first = stepped ? 100 : 0;
    var step = stepped ? -2 : 1;
    IrConstantInt C(long value) => new(IrType.I32, value);
    var predicate = stepped ? IrCmpPred.Sgt : IrCmpPred.Slt;
    var it = outer.Append(new IrCmp(predicate, i, C(first + outerTrips * step)));
    outer.Append(new IrCondBr(it, pre, exit));
    pre.Append(new IrBr(inner));
    var jt = inner.Append(new IrCmp(IrCmpPred.Slt, j, C(innerTrips)));
    inner.Append(new IrCondBr(jt, body, latch));

    var builder = new IrBuilder(body);
    IrValue row = stepped ? builder.Sub(C(first), i) : i;
    var index = overlap ? (IrValue)j : builder.Add(builder.Mul(row, C(innerTrips)), j);
    var value = builder.Add(builder.Mul(i, C(3)), j);
    builder.Store(body.Append(new IrCast(IrCastOp.Trunc, value, IrType.I8)), builder.Gep(root, index));
    var nextJ = builder.Add(j, C(1));
    builder.Br(inner);
    var lb = new IrBuilder(latch);
    var nextI = lb.Add(i, C(step));
    lb.Br(outer);
    i.AddIncoming(C(first), entry);
    i.AddIncoming(nextI, latch);
    j.AddIncoming(C(0), pre);
    j.AddIncoming(nextJ, body);
    var eb = new IrBuilder(exit);
    if (liveCounters) {
      var carrier = outer.AppendPhi(new IrPhi(IrType.I32));
      carrier.AddIncoming(C(-1), entry);
      carrier.AddIncoming(j, latch);
      eb.Store(i, finalOuter);
      eb.Store(carrier, finalInner);
    }
    eb.Ret();
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    return (module, entry, outer, exit);
  }

  [TestCase(32, 32, false)]
  [TestCase(40, 30, true)]
  public void ShortIndependentNest_WhenVersioned_ThenSchedulesProductAndKeepsFallback(
      int outerTrips, int innerTrips, bool stepped) {
    var (module, entry, header, exit) = CreateNest(outerTrips, innerTrips, liveCounters: true, stepped: stepped);

    Assert.That(ParallelLoopVersioning.Run(module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var branch = (IrCondBr)entry.Terminator!;
    Assert.That(branch.IfFalse, Is.SameAs(header));
    var call = branch.IfTrue.Instructions.OfType<IrCall>().Single();
    Assert.That(call.Callee, Is.SameAs(module.FindFunction("rt_parallel_for")));
    Assert.That(call.Args.Take(3).Cast<IrConstantInt>().Select(value => value.Value),
      Is.EqualTo(new long[] { 0, 1, outerTrips * innerTrips }));
    var helper = (IrFunction)call.Args.ElementAt(3);
    var operations = helper.AllInstructions.OfType<IrBinary>().Select(binary => binary.Op).ToList();
    Assert.That(operations, Does.Contain(stepped ? IrBinaryOp.SDiv : IrBinaryOp.LShr));
    if (!stepped)
      Assert.That(operations, Does.Contain(IrBinaryOp.And));
    Assert.That(exit.Instructions.OfType<IrStore>().Select(store => ((IrConstantInt)store.Value).Value),
      Is.EqualTo(new long[] { stepped ? 100 - 2 * outerTrips : outerTrips, innerTrips }));
    Assert.That(ParallelLoopVersioning.Run(module), Is.Zero);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(CEmitter.Emit(module), Does.Contain("rt_parallel_for("));
    Assert.That(LlvmEmitter.Emit(module), Does.Contain("@rt_parallel_for"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void LoweredSharedArrayNest_GivenHostedOptIn_ThenSchedulesCombinedTrips(bool optimize) {
    const string source = """
      DIM SHARED A%(0 TO 31, 0 TO 31)
      DIM I%, J%
      FOR I% = 0 TO 31
        FOR J% = 0 TO 31
          A%(I%, J%) = I%
        NEXT J%
      NEXT I%
      CALL Show
      END
      SUB Show
        PRINT A%(31, 31)
      END SUB
      """;
    var dialect = Dialect.Qb45;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, why);

    IrMiddleEndPipeline.RunHostedModule(module!, optimize, parallelLoops: true);

    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    Assert.That(module!.FindFunction("rt_parallel_for"), Is.Not.Null);
    Assert.That(module.Functions.Any(function => function.Name.StartsWith("pb_parallel_body_",
      StringComparison.Ordinal)), Is.True);
  }

  [Test]
  public void Nest_GivenUniqueButOutOfBoundsWrites_ThenParallelizationDeclines() {
    var (module, entry, _, _) = CreateNest(32, 32, destinationCount: 1023);

    Assert.That(ParallelLoopVersioning.Run(module), Is.Zero);
    Assert.That(entry.Terminator, Is.TypeOf<IrBr>());
    Assert.That(module.FindFunction("rt_parallel_for"), Is.Null);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(31, 32, false, false)]
  [TestCase(32, 32, true, false)]
  [TestCase(32, 32, false, true)]
  public void UnsupportedNest_WhenVersioned_ThenRemainsSequential(
      int outerTrips, int innerTrips, bool overlap, bool capture) {
    var (module, entry, _, _) = CreateNest(outerTrips, innerTrips, overlap, capture: capture);

    Assert.That(ParallelLoopVersioning.Run(module), Is.Zero);
    Assert.That(entry.Terminator, Is.TypeOf<IrBr>());
    Assert.That(module.FindFunction("rt_parallel_for"), Is.Null);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }
}
