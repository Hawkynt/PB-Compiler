using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopInterleavingTests {

  private static IrFunction CreateLoop(bool runtime, bool aliases = false, bool opaque = false) {
    var limit = new IrArgument(IrType.I16, 0, "limit");
    var fn = new IrFunction("f", IrType.I16, [limit]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var input = entry.Append(new IrAlloca(IrType.I16) { Count = 32 });
    var output = aliases ? input : entry.Append(new IrAlloca(IrType.I16) { Count = 32 });
    entry.Append(new IrBr(header));

    var i = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(IrCmpPred.Sle, i, runtime ? limit : new IrConstantInt(IrType.I16, 3)));
    header.Append(new IrCondBr(test, body, exit));

    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, i, new IrConstantInt(IrType.I16, 2)));
    var address = body.Append(new IrGep(input, offset));
    var loaded = body.Append(new IrLoad(IrType.I16, address));
    var result = body.Append(new IrBinary(IrBinaryOp.Mul, loaded, new IrConstantInt(IrType.I16, 3)));
    var destination = body.Append(new IrGep(output, offset));
    body.Append(new IrStore(result, destination));
    if (opaque)
      body.Append(new IrCall(IrType.Void, new IrFunction("opaque", IrType.Void), []));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, i, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(header));
    i.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    i.AddIncoming(next, body);
    exit.Append(new IrRet(i));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return fn;
  }

  private static IrInstruction[] Copies(IrFunction fn) => fn.Blocks
    .Where(b => b.Label.StartsWith("unroll", StringComparison.Ordinal)
      && b.Label.EndsWith(".body", StringComparison.Ordinal)
      && !b.Label.Contains(".scalar.", StringComparison.Ordinal))   // the runtime remainder loop
    .SelectMany(b => b.Instructions).ToArray();

  [TestCase(false)]
  [TestCase(true)]
  public void Unroll_GivenIndependentCopies_ThenLoadsPrecedeTheFirstConsumer(bool runtime) {
    var fn = CreateLoop(runtime);
    Assert.That(LoopUnroll.Run(fn, interleaveLoads: true), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var instructions = Copies(fn);
    var loads = instructions.OfType<IrLoad>().ToArray();
    var stores = instructions.OfType<IrStore>().ToArray();
    Assert.That(loads, Has.Length.EqualTo(4));
    Assert.That(stores, Has.Length.EqualTo(4));
    for (var lane = 0; lane < loads.Length; lane += 2) {
      var consumer = loads[lane].Users.Single();
      Assert.That(Array.IndexOf(instructions, loads[lane + 1]),
        Is.LessThan(Array.IndexOf(instructions, consumer)));
      Assert.That(Array.IndexOf(instructions, stores[lane]),
        Is.LessThan(Array.IndexOf(instructions, stores[lane + 1])));
    }
    if (runtime) {
      Assert.That(fn.Blocks.Any(b => b.Label == "unroll4.guard"), Is.True);
      Assert.That(fn.Blocks.Single(b => b.Label == "unroll4.main").Predecessors.Count(), Is.EqualTo(2));
    } else {
      var counter = (IrConstantInt)fn.Blocks.Single(b => b.Label == "exit").Terminator!.Operands.Single();
      Assert.That(counter.Value, Is.EqualTo(4));
    }
  }

  [TestCase(true, false, true)]
  [TestCase(false, true, true)]
  [TestCase(false, false, false)]
  public void Unroll_GivenAliasBarrierOrDisabledPolicy_ThenCopiesStaySequential(
      bool aliases, bool opaque, bool enabled) {
    var fn = CreateLoop(false, aliases, opaque);
    Assert.That(LoopUnroll.Run(fn, interleaveLoads: enabled), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var instructions = Copies(fn);
    var loads = instructions.OfType<IrLoad>().ToArray();
    Assert.That(loads, Has.Length.EqualTo(4));
    Assert.That(Array.IndexOf(instructions, loads[1]),
      Is.GreaterThan(Array.IndexOf(instructions, loads[0].Users.Single())));
  }

  [TestCase(CpuTier.I80386, CostObjective.Speed, false)]
  [TestCase(CpuTier.I80486, CostObjective.Speed, true)]
  [TestCase(CpuTier.P6, CostObjective.Speed, true)]
  [TestCase(CpuTier.P6, CostObjective.Balanced, false)]
  [TestCase(CpuTier.P6, CostObjective.Size, false)]
  public void Cost_GivenTargetAndObjective_ThenOnlyPipelinedSpeedTargetsInterleave(
      CpuTier tier, CostObjective objective, bool expected) =>
    Assert.That(new TargetCost(tier, objective).InterleaveLoopLoads, Is.EqualTo(expected));
}
