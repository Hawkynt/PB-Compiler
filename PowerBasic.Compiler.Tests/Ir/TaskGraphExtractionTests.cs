using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Semantics;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class TaskGraphExtractionTests {

  internal static (IrModule Module, IrFunction Main, IrFunction Left, IrFunction Right) Create(
      string dependence = "none", Dialect dialect = Dialect.Pb35) {
    var module = new IrModule("task-graph", dialect);
    var cells = module.AddGlobal(new IrGlobalVariable("cells", IrType.I16) { Count = 3 });
    var left = module.AddFunction(new IrFunction("left", IrType.Void) { NoInline = true });
    var right = module.AddFunction(new IrFunction("right", IrType.Void) { NoInline = true });
    var a = new IrBuilder(left.CreateBlock("entry"));
    var b = new IrBuilder(right.CreateBlock("entry"));
    var zero = new IrConstantInt(IrType.I16, 0);
    var one = new IrConstantInt(IrType.I16, 1);
    var two = new IrConstantInt(IrType.I16, 2);
    var first = a.Gep(cells, zero, IrType.I16);
    var second = b.Gep(cells, dependence == "output" ? zero : one, IrType.I16);
    var inputA = a.Load(IrType.I16, a.Gep(cells, dependence == "anti" ? one : two, IrType.I16));
    var inputB = b.Load(IrType.I16, b.Gep(cells, dependence == "flow" ? zero : two, IrType.I16));
    a.Store(a.Add(a.Add(a.Load(IrType.I16, first), inputA), one), first);
    b.Store(b.Add(b.Add(b.Load(IrType.I16, second), inputB), two), second);
    if (dependence == "external") {
      var unknown = module.AddFunction(new IrFunction("unknown", IrType.Void));
      b.Call(IrType.Void, unknown);
    }
    if (dependence == "recursive")
      b.Call(IrType.Void, right);
    if (dependence == "trap")
      b.Store(b.SDiv(inputB, zero), second);
    if (dependence == "handler")
      right.HasErrorHandler = true;
    a.Ret();
    b.Ret();

    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var caller = new IrBuilder(main.CreateBlock("entry"));
    caller.Call(IrType.Void, left);
    if (dependence == "barrier")
      caller.Store(one, cells);
    caller.Call(IrType.Void, right);
    caller.Ret();
    return (module, main, left, right);
  }

  [Test]
  public void DisjointWritesAndSharedReads_WhenExtracted_ThenDispatchesEachTaskExactlyOnce() {
    var (module, main, left, right) = Create();
    Assert.That(TaskGraphExtraction.Run(module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var dispatch = main.AllInstructions.OfType<IrCall>().Single();
    Assert.That(dispatch.Callee, Is.SameAs(module.FindFunction("rt_parallel_for")));
    var helper = (IrFunction)dispatch.Args.Last();
    Assert.That(helper.NoInline, Is.True);
    Assert.That(helper.AllInstructions.OfType<IrCall>().Select(call => call.Callee),
      Is.EqualTo(new[] { left, right }));
    Assert.That(TaskGraphExtraction.Run(module), Is.Zero);
    Assert.That(CEmitter.Emit(module), Does.Contain("rt_parallel_for("));
    Assert.That(LlvmEmitter.Emit(module), Does.Contain("@rt_parallel_for("));
  }

  [Test]
  public void ThreeDisjointTasks_WhenExtracted_ThenOneBatchContainsAllThree() {
    var (module, main, _, _) = Create();
    var thirdCell = module.AddGlobal(new IrGlobalVariable("thirdCell", IrType.I16));
    var third = module.AddFunction(new IrFunction("third", IrType.Void));
    var builder = new IrBuilder(third.CreateBlock("entry"));
    builder.Store(new IrConstantInt(IrType.I16, 3), thirdCell);
    builder.Ret();
    main.Entry!.InsertBefore(new IrCall(IrType.Void, third, []), main.Entry.Terminator!);

    Assert.That(TaskGraphExtraction.Run(module), Is.EqualTo(1));
    var dispatch = main.AllInstructions.OfType<IrCall>().Single();
    Assert.That(((IrConstantInt)dispatch.Args.ElementAt(2)).Value, Is.EqualTo(3));
    Assert.That(((IrFunction)dispatch.Args.Last()).AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(3));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void TransitiveWriteDependence_WhenExtracted_ThenCallsRemainSequential() {
    var (module, main, left, right) = Create();
    var nested = module.AddFunction(new IrFunction("nested", IrType.Void));
    var b = new IrBuilder(nested.CreateBlock("entry"));
    b.Call(IrType.Void, left);
    b.Ret();
    right.Entry!.InsertBefore(new IrCall(IrType.Void, nested, []), right.Entry.Terminator!);

    Assert.That(TaskGraphExtraction.Run(module), Is.Zero);
    Assert.That(main.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(2));
  }

  internal static (IrModule Module, IrFunction Main) CreateLoops(int secondStart = 4, bool liveCounter = false, int trips = 4) {
    var module = new IrModule("loop-tasks");
    var data = module.AddGlobal(new IrGlobalVariable("data", IrType.I16) { Count = 3 * trips });
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var preheader = main.CreateBlock("entry");
    AddLoop(0);
    var secondCounter = AddLoop(secondStart);
    if (liveCounter)
      preheader.Append(new IrStore(secondCounter, data));
    preheader.Append(new IrRet());
    return (module, main);

    IrPhi AddLoop(int start) {
      var header = main.CreateBlock("header");
      var body = main.CreateBlock("body");
      var exit = main.CreateBlock("exit");
      preheader.Append(new IrBr(header));
      var counter = header.AppendPhi(new IrPhi(IrType.I16));
      counter.AddIncoming(new IrConstantInt(IrType.I16, start), preheader);
      var condition = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, start + trips)));
      header.Append(new IrCondBr(condition, body, exit));
      var builder = new IrBuilder(body);
      var cell = builder.Gep(data, counter, IrType.I16);
      builder.Store(builder.Add(builder.Load(IrType.I16, cell), new IrConstantInt(IrType.I16, 1)), cell);
      counter.AddIncoming(builder.Add(counter, new IrConstantInt(IrType.I16, 1)), body);
      builder.Br(header);
      preheader = exit;
      return counter;
    }
  }

  [TestCase(4, false, true)]
  [TestCase(2, false, false)]
  [TestCase(9, false, false)]
  [TestCase(4, true, false)]
  public void AdjacentLoops_WhenExtracted_ThenOnlyIndependentClosedRegionsAreOutlined(
      int secondStart, bool liveCounter, bool expected) {
    var (module, main) = CreateLoops(secondStart, liveCounter);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(TaskGraphExtraction.Run(module), Is.EqualTo(expected ? 1 : 0));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    if (!expected) {
      Assert.That(main.Blocks.Count, Is.EqualTo(7));
      return;
    }
    var dispatch = main.AllInstructions.OfType<IrCall>().Single();
    Assert.That(dispatch.Callee, Is.SameAs(module.FindFunction("rt_parallel_for")));
    var helper = (IrFunction)dispatch.Args.Last();
    var tasks = helper.AllInstructions.OfType<IrCall>().Select(call => (IrFunction)call.Callee).ToArray();
    Assert.That(tasks, Has.Length.EqualTo(2));
    Assert.That(tasks.All(task => task.AllInstructions.OfType<IrPhi>().Count() == 1), Is.True);
    Assert.That(main.AllInstructions.OfType<IrPhi>(), Is.Empty);
    Assert.That(TaskGraphExtraction.Run(module), Is.Zero);
    Assert.That(CEmitter.Emit(module), Does.Contain("rt_parallel_for("));
    Assert.That(LlvmEmitter.Emit(module), Does.Contain("@rt_parallel_for("));
  }

  [Test]
  public void LargeIndependentLoops_WhenPreparedForHostedExecution_ThenNoNestedParallelForIsIntroduced() {
    var (module, _) = CreateLoops(secondStart: 2048, trips: 2048);
    IrMiddleEndPipeline.RunHostedModule(module, optimize: false, parallelLoops: true);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(module.FindFunction("rt_parallel_for"), Is.Not.Null);
    Assert.That(module.FindFunction("rt_parallel_should_run"), Is.Null);
  }

  internal static (IrModule Module, IrFunction Main, IrFunction Worker, IrGlobalVariable Data) CreateByRef(
      int secondIndex = 2) {
    var module = new IrModule("byref-tasks");
    var data = module.AddGlobal(new IrGlobalVariable("data", IrType.I16) { Count = 5 });
    var pointer = new IrArgument(IrType.Ptr, 0);
    var worker = module.AddFunction(new IrFunction("worker", IrType.Void, [pointer]) { NoInline = true });
    var body = new IrBuilder(worker.CreateBlock("entry"));
    var value = new IrConstantInt(IrType.I16, 1);
    var next = body.Gep(pointer, new IrConstantInt(IrType.I16, 1), IrType.I16);
    body.Store(body.Add(body.Load(IrType.I16, pointer), value), pointer);
    body.Store(body.Add(body.Load(IrType.I16, next), value), next);
    body.Ret();
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var caller = new IrBuilder(main.CreateBlock("entry"));
    caller.Call(IrType.Void, worker, data);
    var second = caller.Gep(data, new IrConstantInt(IrType.I16, secondIndex), IrType.I16);
    caller.Call(IrType.Void, worker, second);
    caller.Ret();
    return (module, main, worker, data);
  }

  [TestCase(2, true)]
  [TestCase(1, false)]
  [TestCase(4, false)]
  [TestCase(-1, false)]
  public void ByRefRanges_GivenKnownActuals_ThenOnlyDisjointInBoundsRangesAreBatched(int secondIndex, bool expected) {
    var (module, main, worker, data) = CreateByRef(secondIndex);
    Assert.That(TaskGraphExtraction.Run(module), Is.EqualTo(expected ? 1 : 0));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    if (!expected)
      return;
    var dispatch = main.AllInstructions.OfType<IrCall>().Single();
    var helper = (IrFunction)dispatch.Args.Last();
    var calls = helper.AllInstructions.OfType<IrCall>().ToArray();
    Assert.That(calls.Select(call => call.Callee), Is.EqualTo(new[] { worker, worker }));
    Assert.That(calls[0].Args.Single(), Is.SameAs(data));
    Assert.That(calls[1].Args.Single(), Is.TypeOf<IrGep>());
    Assert.That(((IrGep)calls[1].Args.Single()).BasePtr, Is.SameAs(data));
    Assert.That(((IrGep)calls[1].Args.Single()).Parent?.Parent, Is.SameAs(helper));
    Assert.That(TaskGraphExtraction.Run(module), Is.Zero);
  }

  [Test]
  public void ByRefUnknownActual_WhenExtracted_ThenKeepsOriginalCalls() {
    var module = new IrModule("unknown-tasks");
    var data = module.AddGlobal(new IrGlobalVariable("data", IrType.I16));
    var pointer = new IrArgument(IrType.Ptr, 0);
    var worker = module.AddFunction(new IrFunction("worker", IrType.Void, [pointer]));
    var body = new IrBuilder(worker.CreateBlock("entry"));
    body.Store(new IrConstantInt(IrType.I16, 1), pointer);
    body.Ret();
    var unknown = new IrArgument(IrType.Ptr, 0);
    var caller = new IrBuilder(module.AddFunction(new IrFunction("caller", IrType.Void, [unknown])).CreateBlock("entry"));
    caller.Call(IrType.Void, worker, data);
    caller.Call(IrType.Void, worker, unknown);
    caller.Ret();
    Assert.That(TaskGraphExtraction.Run(module), Is.Zero);
    Assert.That(module.FindFunction("rt_parallel_for"), Is.Null);
  }

  [TestCase("flow")]
  [TestCase("anti")]
  [TestCase("output")]
  [TestCase("external")]
  [TestCase("recursive")]
  [TestCase("trap")]
  [TestCase("handler")]
  [TestCase("barrier")]
  public void DependentOrOpaqueCalls_WhenExtracted_ThenRemainSequential(string dependence) {
    var (module, main, left, right) = Create(dependence);
    Assert.That(TaskGraphExtraction.Run(module), Is.Zero);
    Assert.That(module.FindFunction("rt_parallel_for"), Is.Null);
    Assert.That(main.AllInstructions.OfType<IrCall>().Select(call => call.Callee),
      Is.EqualTo(new[] { left, right }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void BasicSource_GivenIndependentSharedAssignments_ThenHostedPipelineExtractsCalls(bool optimize) {
    const string source = """
      DIM leftValue AS SHARED INTEGER
      DIM rightValue AS SHARED INTEGER
      CALL SetLeft
      CALL SetRight
      PRINT leftValue; rightValue
      END
      SUB SetLeft
        leftValue = 1
      END SUB
      SUB SetRight
        rightValue = 2
      END SUB
      """;
    var unit = Parser.Parse(Lexer.Tokenize(source, "TASKS.BAS", Dialect.Pb35), "TASKS.BAS", Dialect.Pb35);
    var model = Binder.Bind(unit, Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty);
    var module = IrLowering.TryLowerModule(model, out var declined);
    Assert.That(module, Is.Not.Null, declined);

    IrMiddleEndPipeline.RunHostedModule(module!, optimize, parallelLoops: true);
    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    Assert.That(module!.FindFunction("rt_parallel_for"), Is.Not.Null);
  }

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(false, true)]
  [TestCase(true, true)]
  public void HostedPipeline_GivenOptIn_ThenOnlyEnabledModeEmitsDispatch(bool optimize, bool enabled) {
    foreach (var dialect in Enum.GetValues<Dialect>()) {
      var (module, _, _, _) = Create(dialect: dialect);
      IrMiddleEndPipeline.RunHostedModule(module, optimize, parallelLoops: enabled);
      Assert.That(IrVerifier.Verify(module), Is.Empty, dialect.ToString());
      Assert.That(module.FindFunction("rt_parallel_for") is not null, Is.EqualTo(enabled), dialect.ToString());
    }
  }
}
