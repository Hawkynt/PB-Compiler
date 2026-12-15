using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class SoftwarePipeliningTests {

  private static TargetCost Speed => new(CpuTier.Pentium, CostObjective.Speed);

  private static IrFunction MakeLoop(int trips, bool alias = false, int capacity = 32, bool local = false) {
    var module = new IrModule("pipeline");
    var fn = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = fn.CreateBlock("entry");
    IrValue Storage(string name) => local
      ? entry.Append(new IrAlloca(IrType.I16) { Count = capacity })
      : module.AddGlobal(new IrGlobalVariable("g." + name, IrType.I16) { Count = capacity });
    var source = Storage("a");
    var destination = alias ? source : Storage("b");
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

  [TestCase(8, false)]
  [TestCase(31, false)]
  [TestCase(31, true)]
  public void Run_GivenIndependentWordLoop_ThenFillKernelDrainAndCounterArePreserved(int trips, bool local) {
    var fn = MakeLoop(trips, local: local);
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
    var operations = body.Instructions.ToList();
    Assert.That(operations.IndexOf(store), Is.GreaterThan(operations.IndexOf(operations.OfType<IrLoad>().Last())));
    Assert.That(operations.IndexOf(store), Is.LessThan(operations.IndexOf(operations.OfType<IrBinary>()
      .Single(i => i.Op == IrBinaryOp.Mul && i.Lhs is IrLoad))),
      "the previous store must separate the current load from its consumer");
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

  [TestCase(8)]
  [TestCase(31)]
  public void Execute_GivenPipeline_ThenEveryWordAndTheFinalCounterMatchScalar(int trips) {
    var fn = MakeLoop(trips);
    Assert.That(SoftwarePipelining.Run(fn, Speed), Is.EqualTo(1));
    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: true, Cost: Speed, CpuLevel: 586);
    Assert.That(IrMachinePipeline.TryLowerFunction(fn, target, out var machine, out var error), Is.True, error);
    Assert.That(X86CallAbi.TryDefinitionStackLayout(fn, out var layout, out error), Is.True, error);

    // COM execution uses one segment for code, data and stack. Reserve two fixed,
    // non-overlapping data ranges well away from the test program and stack.
    var asm = new Assembler();
    var source = asm.DefineLabel("a");
    source.IsConstant = true;
    source.Position = 0x3000;
    var destination = asm.DefineLabel("b");
    destination.IsConstant = true;
    destination.Position = 0x3100;
    var callee = asm.DefineLabel("f");
    var fail = asm.DefineLabel("fail");
    for (var i = 0; i < 32; ++i) {
      asm.Mov(Mem.Word(source, 2 * i), (Imm)(i - 15));
      asm.Mov(Mem.Word(destination, 2 * i), (Imm)0x5555);
    }
    asm.Call(callee);
    asm.Cmp(Reg.AX, (Imm)trips);
    asm.J(Condition.NotEqual, fail);
    for (var i = 0; i < 32; ++i) {
      asm.Mov(Reg.AX, Mem.Word(destination, 2 * i));
      asm.Cmp(Reg.AX, (Imm)(i < trips ? 3 * (i - 15) : 0x5555));
      asm.J(Condition.NotEqual, fail);
    }
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);
    asm.MarkLabel(callee);
    MachineEmitter.EmitFunction(asm, machine!.Function, machine.Allocation,
      layout.ParameterOffsets, layout.ParameterBytes,
      resolveData: name => name switch {
        "g.a" => Mem.Word(source),
        "g.b" => Mem.Word(destination),
        _ => throw new InvalidOperationException($"Unexpected global {name}"),
      });
    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero,
      "the filled, overlapped and drained iterations must each write exactly their own element");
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
