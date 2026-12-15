using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class RecursiveArgumentEvolutionTests {

  private static (IrModule Module, IrFunction Function, IrArgument N, IrArgument Acc, IrArgument Ptr,
      IrBasicBlock Body) Build(long? start, long limit = 1, long step = 1, bool guard = true,
      IrType? type = null, IrCmpPred predicate = IrCmpPred.Sgt, bool baseOnTrue = false) {
    var module = new IrModule("recursion");
    var n = new IrArgument(type ?? IrType.I16, 0, "n");
    var acc = new IrArgument(n.Type, 1, "acc");
    var ptr = new IrArgument(IrType.Ptr, 2, "ptr");
    var fn = module.AddFunction(new IrFunction("Walk", IrType.Void, [n, acc, ptr]));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));
    var cmp = entry.Append(new IrCmp(predicate, n, new IrConstantInt(n.Type, limit)));
    entry.Append<IrInstruction>(guard
      ? new IrCondBr(cmp, baseOnTrue ? exit : body, baseOnTrue ? body : exit) : new IrBr(body));
    var next = body.Append(new IrBinary(IrBinaryOp.Sub, n, new IrConstantInt(n.Type, step)));
    var sum = body.Append(new IrBinary(IrBinaryOp.Add, acc, n));
    var advance = body.Append(new IrGep(ptr, new IrConstantInt(IrType.I16, 2)));
    body.Append(new IrCall(IrType.Void, fn, [next, sum, advance]));
    body.Append(new IrRet());
    exit.Append(new IrRet());

    var input = new IrArgument(n.Type, 0, "input");
    var main = module.AddFunction(new IrFunction("main", IrType.Void, [input]));
    var caller = main.AddBlock(new IrBasicBlock("entry"));
    caller.Append(new IrCall(IrType.Void, fn,
      [start is { } value ? new IrConstantInt(n.Type, value) : input,
        new IrConstantInt(acc.Type, 0), new IrNullPtr()]));
    caller.Append(new IrRet());
    return (module, fn, n, acc, ptr, body);
  }

  [Test]
  public void Analyze_GivenGuardedCountdown_ThenRangesAndDepthAreProved() {
    var (module, fn, n, acc, ptr, _) = Build(5);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);

    Assert.Multiple(() => {
      Assert.That(facts.DepthFor(fn)?.MaxEdges(5), Is.EqualTo(4));
      Assert.That(facts.DepthFor(fn)?.MaximumActivations, Is.EqualTo(5));
      Assert.That(facts.RangeFor(n), Is.EqualTo(new ValueRange(1, 5)));
      Assert.That(facts.RangeFor(acc), Is.EqualTo(new ValueRange(0, 20)));
      Assert.That(facts.RecurrenceFor(acc)?.Step, Is.SameAs(n));
      Assert.That(facts.RecurrenceFor(ptr)?.IsPointer, Is.True);
      Assert.That(facts.RecurrenceFor(ptr)?.Step, Is.TypeOf<IrConstantInt>());
    });
  }

  [TestCase(32767, 1, 32766)]
  [TestCase(0, 0, 0)]
  [TestCase(1, 1, 0)]
  [TestCase(5, 1, 4)]
  public void Analyze_GivenEntryValue_ThenBaseCaseIsIncluded(long start, long minimum, long edges) {
    var (module, fn, n, _, _, _) = Build(start);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.DepthFor(fn)?.MaxEdges(start), Is.EqualTo(edges));
    Assert.That(facts.RangeFor(n), Is.EqualTo(new ValueRange(minimum, start)));
  }

  [Test]
  public void Analyze_GivenRuntimeInput_ThenSymbolicBoundDoesNotAssumePositiveEntry() {
    var (module, fn, n, _, _, _) = Build(null);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.DepthFor(fn)?.MaxEdges(17), Is.EqualTo(16));
    Assert.That(facts.RangeFor(n), Is.EqualTo(ValueRange.OfType(n.Type)));
  }

  [TestCase(1, 1, false)]
  [TestCase(-32768, 2, true)]
  [TestCase(1, 0, true)]
  [TestCase(1, -1, true)]
  public void Analyze_GivenMissingOrWrappingProgress_ThenDepthIsUnknown(long limit, long step, bool guard) {
    var (module, fn, n, _, _, _) = Build(5, limit, step, guard);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.DepthFor(fn), Is.Null);
    Assert.That(facts.RangeFor(n), Is.EqualTo(ValueRange.OfType(n.Type)));
  }

  [Test]
  public void Analyze_GivenAscendingCounter_ThenUpperGuardBoundsDepth() {
    var (module, fn, n, _, _, _) = Build(0, 4, -1, predicate: IrCmpPred.Slt);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.DepthFor(fn)?.MaximumEdges, Is.EqualTo(4));
    Assert.That(facts.RangeFor(n), Is.EqualTo(new ValueRange(0, 4)));
  }

  [Test]
  public void Analyze_GivenTheBaseCaseIsTheTrueArm_ThenTheFalseArmProvesDescent() {
    var (module, fn, n, _, _, _) = Build(5, predicate: IrCmpPred.Sle, baseOnTrue: true);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.DepthFor(fn)?.MaximumEdges, Is.EqualTo(4));
    Assert.That(facts.RangeFor(n), Is.EqualTo(new ValueRange(1, 5)));
  }

  [Test]
  public void Analyze_GivenUnsignedNonzeroGuard_ThenUnderflowIsExcluded() {
    var (module, fn, n, _, _, _) = Build(65535, 0, type: IrType.U16, predicate: IrCmpPred.Ne);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.DepthFor(fn)?.MaximumActivations, Is.EqualTo(65536));
    Assert.That(facts.RangeFor(n), Is.EqualTo(new ValueRange(0, 65535)));
  }

  [Test]
  public void Analyze_GivenSignednessMismatchedGuard_ThenDepthIsUnknown() {
    var (module, fn, n, _, _, _) = Build(5, predicate: IrCmpPred.Ugt);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.DepthFor(fn), Is.Null);
    Assert.That(facts.RangeFor(n), Is.EqualTo(ValueRange.OfType(n.Type)));
  }

  [Test]
  public void Analyze_GivenAccumulatorCanWrap_ThenItsRangeStaysUnknown() {
    var (module, fn, _, acc, _, _) = Build(32767);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.DepthFor(fn)?.MaximumEdges, Is.EqualTo(32766));
    Assert.That(facts.RangeFor(acc), Is.EqualTo(ValueRange.OfType(acc.Type)));
  }

  [Test]
  public void Fold_GivenUnsignedRangeAboveSignBit_ThenSignedComparisonIsNotFoldedAsUnsigned() {
    var (module, fn, n, _, _, _) = Build(65535, 65533, type: IrType.U16, predicate: IrCmpPred.Ugt);
    var entry = fn.Entry!;
    var signed = entry.InsertBefore(new IrCmp(IrCmpPred.Sgt, n, new IrConstantInt(n.Type, 0)),
      entry.Terminator!);
    var analyses = new IrAnalysisManager(fn, new IrModuleAnalysisManager(module));
    var ranges = analyses.Get(IrAnalyses.Ranges)!;
    Assert.That(ranges.RangeOf(n), Is.EqualTo(new ValueRange(65533, 65535)));
    Assert.That(ranges.Decide(signed, entry), Is.Null);
  }

  [Test]
  public void Analyze_GivenConflictingSelfCalls_ThenTheParameterHasNoRecurrence() {
    var (module, fn, n, acc, ptr, body) = Build(5);
    body.InsertBefore(new IrCall(IrType.Void, fn, [n, acc, ptr]), body.Terminator!);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.RecurrenceFor(n), Is.Null);
    Assert.That(facts.DepthFor(fn), Is.Null);
    Assert.That(facts.RangeFor(n), Is.EqualTo(ValueRange.OfType(n.Type)));
  }

  [Test]
  public void Analyze_GivenAnExportedFunction_ThenLiteralCallsCannotRestrictItsEntryRange() {
    var (module, fn, n, _, _, _) = Build(5);
    fn.MayGainCallers = true;
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.DepthFor(fn)?.MaxEdges(5), Is.EqualTo(4));
    Assert.That(facts.RangeFor(n), Is.EqualTo(ValueRange.OfType(n.Type)));
  }

  [Test]
  public void Analyze_GivenFarEntryEscape_ThenLiteralCallsCannotRestrictItsEntryRange() {
    var (module, fn, n, _, _, _) = Build(5);
    var caller = module.Functions.Single(function => function.Name == "main").Entry!;
    var slot = caller.InsertBefore(new IrAlloca(IrType.Ptr), caller.Terminator!);
    caller.InsertBefore(new IrStore(new IrFarEntry(fn), slot), caller.Terminator!);
    var facts = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.RecursiveArgumentEvolution);
    Assert.That(facts.DepthFor(fn)?.MaxEdges(5), Is.EqualTo(4));
    Assert.That(facts.RangeFor(n), Is.EqualTo(ValueRange.OfType(n.Type)));
  }

  [Test]
  public void Analyze_GivenCallGraphInvalidation_ThenEntryFactsAreRecomputed() {
    var (module, fn, n, _, _, _) = Build(5);
    var analyses = new IrModuleAnalysisManager(module);
    Assert.That(analyses.Get(IrModuleAnalyses.RecursiveArgumentEvolution).RangeFor(n),
      Is.EqualTo(new ValueRange(1, 5)));
    fn.MayGainCallers = true;
    analyses.Invalidate(IrModulePreservedAnalyses.None);
    Assert.That(analyses.Get(IrModuleAnalyses.RecursiveArgumentEvolution).RangeFor(n),
      Is.EqualTo(ValueRange.OfType(n.Type)));
  }

  [Test]
  public void Fold_GivenProvedRecursiveRange_ThenExistingRangeConsumerFoldsComparison() {
    var (module, fn, n, _, _, _) = Build(5);
    var entry = fn.Entry!;
    var cmp = entry.Instructions.OfType<IrCmp>().Single();
    var safe = entry.InsertBefore(new IrCmp(IrCmpPred.Sge, n, new IrConstantInt(n.Type, 1)), cmp);
    entry.InsertBefore(new IrBinary(IrBinaryOp.And, cmp, safe), entry.Terminator!);
    var analyses = new IrAnalysisManager(fn, new IrModuleAnalysisManager(module));
    Assert.That(analyses.Get(IrAnalyses.Ranges)!.RangeOf(n), Is.EqualTo(new ValueRange(1, 5)));
    Assert.That(analyses.Get(IrAnalyses.Ranges)!.Decide(cmp, entry), Is.Null);
    Assert.That(RangeCheckElim.Run(fn, analyses).Changes, Is.EqualTo(1));
    Assert.That(safe.HasNoUsers, Is.True);
  }
}
