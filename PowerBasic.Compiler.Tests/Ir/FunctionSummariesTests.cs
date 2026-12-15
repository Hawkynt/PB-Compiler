using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// O0161 — per-procedure memory, normal-return and local parameter summaries and their consumers.
/// </summary>
[TestFixture]
public sealed class FunctionSummariesTests {

  private static IrFunction Add(IrModule module, string name, Action<IrBasicBlock, IrFunction> body) {
    var fn = module.AddFunction(new IrFunction(name, IrType.I16));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    body(entry, fn);
    entry.Append(new IrRet(new IrConstantInt(IrType.I16, 0)));
    return fn;
  }

  [Test]
  public void Summary_GivenAFunctionThatOnlyComputes_ThenItIsPure() {
    var module = new IrModule("t");
    var fn = Add(module, "Calc", (entry, _) =>
      entry.Append(new IrBinary(IrBinaryOp.Add, new IrConstantInt(IrType.I16, 1), new IrConstantInt(IrType.I16, 2))));

    Assert.That(FunctionSummaries.Compute(module).For(fn).IsPure, Is.True);
  }

  [Test]
  public void Summary_GivenAFunctionThatStores_ThenItIsNotPure() {
    var module = new IrModule("t");
    var global = module.AddGlobal(new IrGlobalVariable("g.x", IrType.I16));
    var fn = Add(module, "Poke", (entry, _) => entry.Append(new IrStore(new IrConstantInt(IrType.I16, 1), global)));

    Assert.That(FunctionSummaries.Compute(module).For(fn).IsPure, Is.False);
  }

  /// <summary>Impurity travels UP the call graph: a caller of something impure is impure.</summary>
  [Test]
  public void Summary_GivenItCallsSomethingImpure_ThenItIsImpureToo() {
    var module = new IrModule("t");
    var global = module.AddGlobal(new IrGlobalVariable("g.x", IrType.I16));
    var inner = Add(module, "Poke", (entry, _) => entry.Append(new IrStore(new IrConstantInt(IrType.I16, 1), global)));
    var outer = Add(module, "Wrapper", (entry, _) => entry.Append(new IrCall(IrType.I16, inner, [])));

    Assert.That(FunctionSummaries.Compute(module).For(outer).IsPure, Is.False);
  }

  [Test]
  public void Summary_GivenAnExternalDeclaration_ThenItIsAssumedToDoAnything() {
    var module = new IrModule("t");
    var external = module.AddFunction(new IrFunction("rt_print_nl", IrType.Void));
    var caller = Add(module, "Shout", (entry, _) => entry.Append(new IrCall(IrType.Void, external, [])));

    var summaries = FunctionSummaries.Compute(module);
    Assert.That(summaries.For(external).IsPure, Is.False, "nothing here can see through it");
    Assert.That(summaries.For(caller).IsPure, Is.False);
  }

  /// <summary>
  /// A recursive pure function stays pure. The fixpoint starts from "pure" and only ever adds
  /// impurity, so a cycle settles at the union of what is reachable round it - starting from "impure"
  /// would need a proof about the cycle before entering it.
  /// </summary>
  [Test]
  public void Summary_GivenARecursivePureFunction_ThenItStaysPure() {
    var module = new IrModule("t");
    var fn = module.AddFunction(new IrFunction("Down", IrType.I16, [new IrArgument(IrType.I16, 0)]));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    entry.Append(new IrCall(IrType.I16, fn, [new IrConstantInt(IrType.I16, 1)]));
    entry.Append(new IrRet(new IrConstantInt(IrType.I16, 0)));

    var summary = FunctionSummaries.Compute(module).For(fn);
    Assert.That(summary.IsPure, Is.True);
    Assert.That(summary.CanDiscard, Is.False);
  }

  [Test]
  public void Summary_GivenInlineAsm_ThenItIsAssumedToDoAnything() {
    var module = new IrModule("t");
    var fn = Add(module, "Raw", (entry, owner) => {
      entry.Append(new IrInlineAsm("STI"));
      owner.HasInlineAsm = true;
    });

    Assert.That(FunctionSummaries.Compute(module).For(fn).IsPure, Is.False);
  }

  /// <summary>
  /// The checked exception to "a declaration is a wall": the float math intrinsics take their
  /// arguments by value, so there is no memory they could reach - and a caller of one is no less
  /// pure than it was.
  /// </summary>
  [Test]
  public void Summary_GivenAMathIntrinsicDeclaration_ThenItIsPure() {
    var module = new IrModule("t");
    var sqrt = module.AddFunction(new IrFunction("llvm.sqrt.f80", IrType.F80, [new IrArgument(IrType.F80, 0)]));
    var caller = Add(module, "Root", (entry, _) =>
      entry.Append(new IrCall(IrType.F80, sqrt, [new IrConstantFloat(IrType.F80, 2)])));

    var summaries = FunctionSummaries.Compute(module);
    Assert.That(summaries.For(sqrt).IsPure, Is.True);
    Assert.That(summaries.For(caller).IsPure, Is.True);
  }

  /// <summary>
  /// The rows that are NOT on the list, and the reason the list is worth having: a string entry
  /// consumes or allocates a handle, so it can neither be merged with another nor moved.
  /// </summary>
  [TestCase("rt_str_len")]
  [TestCase("rt_str_dup")]
  [TestCase("rt_print_nl")]
  [TestCase("llvm.memcpy.p0.p0.i32")]
  public void Summary_GivenARuntimeEntryThatIsNotPure_ThenItIsNotOnTheList(string name) {
    Assert.That(FunctionSummaries.IsPureExternal(name), Is.False);
    Assert.That(FunctionSummaries.IsSpeculatableExternal(name), Is.False);
  }

  [TestCase("llvm.sqrt.f64")]
  [TestCase("llvm.sin.f32")]
  [TestCase("llvm.pow.f80")]
  public void Summary_GivenAMathIntrinsic_ThenItIsPureAtEveryWidth(string name) {
    Assert.That(FunctionSummaries.IsPureExternal(name), Is.True);
    Assert.That(FunctionSummaries.IsSpeculatableExternal(name), Is.True);
  }

  [Test]
  public void DeadPureCall_GivenNothingUsesTheResult_ThenTheCallGoes() {
    var module = new IrModule("t");
    var calc = Add(module, "Calc", (entry, _) =>
      entry.Append(new IrBinary(IrBinaryOp.Add, new IrConstantInt(IrType.I16, 1), new IrConstantInt(IrType.I16, 2))));
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry2 = main.AddBlock(new IrBasicBlock("entry"));
    var call = entry2.Append(new IrCall(IrType.I16, calc, []));
    entry2.Append(new IrRet());

    Assert.That(FunctionSummaries.RemoveDeadPureCalls(module), Is.EqualTo(1));
    Assert.That(call.Parent, Is.Null);
  }

  [Test]
  public void DeadPureCall_GivenTheCalleeMayTrap_ThenTheCallStays() {
    var divisor = new IrArgument(IrType.I16, 0, "divisor");
    var module = new IrModule("t");
    var divide = module.AddFunction(new IrFunction("Divide", IrType.I16, [divisor]));
    var divideEntry = divide.AddBlock(new IrBasicBlock("entry"));
    divideEntry.Append(new IrBinary(IrBinaryOp.SDiv,
      new IrConstantInt(IrType.I16, 10), divisor));
    divideEntry.Append(new IrRet(new IrConstantInt(IrType.I16, 0)));

    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var mainEntry = main.AddBlock(new IrBasicBlock("entry"));
    var call = mainEntry.Append(new IrCall(IrType.I16, divide,
      [new IrConstantInt(IrType.I16, 0)]));
    mainEntry.Append(new IrRet());

    Assert.That(FunctionSummaries.Compute(module).For(divide).CanDiscard, Is.False);
    Assert.That(FunctionSummaries.RemoveDeadPureCalls(module), Is.Zero);
    Assert.That(call.Parent, Is.Not.Null);
  }

  [Test]
  public void DeadPureCall_GivenTheCalleePrints_ThenTheCallStays() {
    var module = new IrModule("t");
    var external = module.AddFunction(new IrFunction("rt_print_nl", IrType.Void));
    var shout = Add(module, "Shout", (entry, _) => entry.Append(new IrCall(IrType.Void, external, [])));
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry2 = main.AddBlock(new IrBasicBlock("entry"));
    var call = entry2.Append(new IrCall(IrType.I16, shout, []));
    entry2.Append(new IrRet());

    Assert.That(FunctionSummaries.RemoveDeadPureCalls(module), Is.Zero);
    Assert.That(call.Parent, Is.Not.Null);
  }

  [Test]
  public void DeadPureCall_GivenACyclicCallee_ThenTheCallStays() {
    var module = new IrModule("t");
    var spin = module.AddFunction(new IrFunction("Spin", IrType.Void));
    var start = spin.AddBlock(new IrBasicBlock("entry"));
    var loop = spin.AddBlock(new IrBasicBlock("loop"));
    start.Append(new IrBr(loop));
    loop.Append(new IrBr(loop));
    var main = Add(module, "main", (entry, _) => entry.Append(new IrCall(IrType.Void, spin, [])));

    Assert.That(FunctionSummaries.Compute(module).For(spin).IsPure, Is.True);
    Assert.That(FunctionSummaries.RemoveDeadPureCalls(module), Is.Zero);
    Assert.That(main.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(1));
  }

  [Test]
  public void DeadPureCall_GivenARecursiveWrapper_ThenTheCallStays() {
    var module = new IrModule("t");
    var spin = module.AddFunction(new IrFunction("Spin", IrType.Void));
    var entry = spin.AddBlock(new IrBasicBlock("entry"));
    entry.Append(new IrCall(IrType.Void, spin, []));
    entry.Append(new IrRet());
    Add(module, "main", (block, _) => block.Append(new IrCall(IrType.Void, spin, [])));

    Assert.That(FunctionSummaries.RemoveDeadPureCalls(module), Is.Zero);
  }

  [TestCase("pure", 1)]
  [TestCase("writes", 2)]
  [TestCase("unknown", 2)]
  [TestCase("noinline", 2)]
  [TestCase("wrapper", 2)]
  public void MemoryForwarding_GivenACall_ThenOnlyProvenHarmlessCallsPreserveMemory(string kind, int loads) {
    var module = new IrModule("t");
    var global = module.AddGlobal(new IrGlobalVariable("g.x", IrType.I16));
    var work = module.AddFunction(new IrFunction("Work", IrType.I16) {
      NoInline = kind is "noinline" or "wrapper",
    });
    if (kind != "unknown") {
      var entry = work.CreateBlock("entry");
      if (kind == "writes")
        entry.Append(new IrStore(new IrConstantInt(IrType.I16, 5), global));
      entry.Append(new IrRet(new IrConstantInt(IrType.I16, 0)));
    }
    var callee = kind == "wrapper"
      ? Add(module, "Wrapper", (entry, _) => entry.Append(new IrCall(IrType.I16, work, [])))
      : work;
    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var block = main.AddBlock(new IrBasicBlock("entry"));
    var first = block.Append(new IrLoad(IrType.I16, global));
    block.Append(new IrCall(IrType.I16, callee, []));
    var second = block.Append(new IrLoad(IrType.I16, global));
    var sum = block.Append(new IrBinary(IrBinaryOp.Add, first, second));
    block.Append(new IrRet(sum));

    new IrPassManager().AddAnalyzed("memopt", RedundantMemory.Run).RunOnModule(module);

    Assert.That(main.AllInstructions.OfType<IrLoad>().Count(), Is.EqualTo(loads));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Parameter_GivenAReadOrEscape_ThenTheSummaryIsConservative(bool escapes) {
    var module = new IrModule("t");
    var pointer = new IrArgument(IrType.Ptr, 0);
    var fn = module.AddFunction(new IrFunction("Read", escapes ? IrType.Ptr : IrType.Void, [pointer]));
    var entry = fn.CreateBlock("entry");
    entry.Append(new IrLoad(IrType.I16, pointer));
    entry.Append(new IrRet(escapes ? pointer : null));

    var summary = FunctionSummaries.Compute(module).ForParameter(fn, 0);
    Assert.That(summary.ReadsMemory, Is.True);
    Assert.That(summary.WritesMemory, Is.EqualTo(escapes));
    Assert.That(summary.MayEscape, Is.EqualTo(escapes));
  }

  [TestCase(7, 7, true)]
  [TestCase(7, 8, false)]
  public void Return_GivenLiteralExits_ThenOnlyAgreementYieldsAConstant(int left, int right, bool agrees) {
    var module = new IrModule("t");
    var fn = module.AddFunction(new IrFunction("Choose", IrType.I16, [new IrArgument(IrType.I1, 0)]));
    var entry = fn.CreateBlock("entry");
    var a = fn.CreateBlock("a");
    var b = fn.CreateBlock("b");
    entry.Append(new IrCondBr(fn.Parameters[0], a, b));
    a.Append(new IrRet(new IrConstantInt(IrType.I16, left)));
    b.Append(new IrRet(new IrConstantInt(IrType.I16, right)));

    var summaries = FunctionSummaries.Compute(module);
    Assert.That(summaries.For(fn).AlwaysReturns, Is.True);
    Assert.That(summaries.ConstantIntegerReturn(fn)?.Value, Is.EqualTo(agrees ? (long?)left : null));
  }

  [Test]
  public void DeadPureCall_GivenANoInlineWrapper_ThenTheCallsStay() {
    var module = new IrModule("t");
    var opaque = module.AddFunction(new IrFunction("Opaque", IrType.Void) { NoInline = true });
    opaque.CreateBlock("entry").Append(new IrRet());
    var wrapper = Add(module, "Wrapper", (entry, _) => entry.Append(new IrCall(IrType.Void, opaque, [])));
    Add(module, "main", (entry, _) => entry.Append(new IrCall(IrType.I16, wrapper, [])));

    Assert.That(FunctionSummaries.RemoveDeadPureCalls(module), Is.Zero);
  }

  [Test]
  public void Summary_GivenMultipleCallsToReturningCallee_ThenTheWrapperReturns() {
    var module = new IrModule("t");
    var leaf = Add(module, "Leaf", (_, _) => { });
    var wrapper = Add(module, "Wrapper", (entry, _) => {
      entry.Append(new IrCall(IrType.I16, leaf, []));
      entry.Append(new IrCall(IrType.I16, leaf, []));
    });

    var summary = FunctionSummaries.Compute(module).For(wrapper);
    Assert.That(summary.AlwaysReturns, Is.True);
    Assert.That(summary.CanDiscard, Is.True);
  }

  [Test]
  public void Parameter_GivenAStoreThroughThePointer_ThenOnlyWriteIsSet() {
    var module = new IrModule("t");
    var pointer = new IrArgument(IrType.Ptr, 0);
    var fn = module.AddFunction(new IrFunction("Write", IrType.Void, [pointer]));
    var entry = fn.CreateBlock("entry");
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, 3), pointer));
    entry.Append(new IrRet());

    var summary = FunctionSummaries.Compute(module).ForParameter(fn, 0);
    Assert.That(summary, Is.EqualTo(new FunctionSummaries.ParameterSummary(false, true, false)));
  }
}
