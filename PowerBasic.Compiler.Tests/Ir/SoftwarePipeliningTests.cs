using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class SoftwarePipeliningTests {

  private static TargetCost Speed => new(CpuTier.Pentium, CostObjective.Speed);

  private static IrFunction MakeLoop(int trips, bool alias = false, int capacity = 32) {
    var module = new IrModule("pipeline");
    var fn = module.AddFunction(new IrFunction("f", IrType.I16));
    var source = module.AddGlobal(new IrGlobalVariable("a", IrType.I16) { Count = capacity });
    var destination = alias ? source : module.AddGlobal(new IrGlobalVariable("b", IrType.I16) { Count = capacity });
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(head));
    var counter = head.AppendPhi(new IrPhi(IrType.I16));
    var test = head.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, trips)));
    head.Append(new IrCondBr(test, body, exit));
    var builder = new IrBuilder(body);
    var offset = builder.Mul(counter, new IrConstantInt(IrType.I16, 2));
    var load = builder.Load(IrType.I16, builder.Gep(source, offset));
    var value = builder.Mul(load, new IrConstantInt(IrType.I16, 3));
    builder.Store(value, builder.Gep(destination, offset));
    var next = builder.Add(counter, new IrConstantInt(IrType.I16, 1));
    builder.Br(head);
    exit.Append(new IrRet(counter));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, body);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return fn;
  }

  [TestCase(8)]
  [TestCase(31)]
  public void Run_GivenIndependentWordLoop_ThenFillKernelDrainAndCounterArePreserved(int trips) {
    var fn = MakeLoop(trips);
    var head = fn.Blocks.Single(b => b.Label == "head");
    var body = fn.Blocks.Single(b => b.Label == "body");
    var counter = head.Phis.Single();
    Assert.That(SoftwarePipelining.Run(fn, Speed), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var fill = fn.Blocks.Single(b => b.Label.StartsWith("pipeline.fill.", StringComparison.Ordinal));
    var drain = fn.Blocks.Single(b => b.Label.StartsWith("pipeline.drain.", StringComparison.Ordinal));
    Assert.That(fill.Instructions.OfType<IrLoad>().Count(), Is.EqualTo(1));
    Assert.That(fill.Instructions.OfType<IrStore>(), Is.Empty);
    Assert.That(head.Phis.Count(), Is.EqualTo(3));
    Assert.That(((IrConstantInt)counter.IncomingFrom(fill)!).Value, Is.EqualTo(1));
    var store = body.Instructions.OfType<IrStore>().Single();
    Assert.That(store.Value, Is.InstanceOf<IrPhi>());
    Assert.That(store.Pointer, Is.InstanceOf<IrPhi>());
    Assert.That(drain.Instructions.OfType<IrStore>().Single().Value, Is.SameAs(store.Value));
    Assert.That(drain.Instructions.OfType<IrLoad>(), Is.Empty);
    Assert.That(fn.Blocks.Single(b => b.Label == "exit").Terminator!.Operands.Single(), Is.SameAs(counter));
    Assert.That(SoftwarePipelining.Run(fn, Speed), Is.Zero, "must not pipeline its own kernel");
  }

  [Test]
  public void Run_GivenPipeline_ThenNativeSelectionAndAllocationAcceptTheCarriedValues() {
    var fn = MakeLoop(31);
    Assert.That(SoftwarePipelining.Run(fn, Speed), Is.EqualTo(1));
    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: true, Cost: Speed, CpuLevel: 586);
    Assert.That(IrMachinePipeline.TryLowerFunction(fn, target, out _, out var error), Is.True, error);
  }

  [TestCase(0, false, 32)]
  [TestCase(1, false, 32)]
  [TestCase(7, false, 32)]
  [TestCase(8, true, 32)]
  [TestCase(33, false, 32)]
  public void Run_GivenUnsupportedOrUnprovenLoop_ThenLeavesItUnchanged(int trips, bool alias, int capacity) {
    var fn = MakeLoop(trips, alias, capacity);
    var instructions = fn.Blocks.SelectMany(b => b.Instructions).ToArray();
    Assert.That(SoftwarePipelining.Run(fn, Speed), Is.Zero);
    Assert.That(fn.Blocks.SelectMany(b => b.Instructions), Is.EqualTo(instructions));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(CpuTier.I8086, CostObjective.Speed)]
  [TestCase(CpuTier.I80486, CostObjective.Speed)]
  [TestCase(CpuTier.Pentium, CostObjective.Size)]
  [TestCase(CpuTier.P6, CostObjective.Balanced)]
  public void Run_GivenUnprofitableTarget_ThenDeclines(CpuTier tier, CostObjective objective) {
    var fn = MakeLoop(16);
    Assert.That(SoftwarePipelining.Run(fn, new TargetCost(tier, objective)), Is.Zero);
    Assert.That(fn.Blocks.Count, Is.EqualTo(4));
  }
}
