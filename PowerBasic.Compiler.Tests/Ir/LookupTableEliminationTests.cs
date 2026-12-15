using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0333 — lookup-table elimination formula recovery.</summary>
[TestFixture]
public sealed class LookupTableEliminationTests {

  [TestCase(IrBinaryOp.And, 0x5a)]
  [TestCase(IrBinaryOp.Or, 0xa5)]
  public void BitwiseMaskTable_GivenAnExactFormula_ThenTheLoadBecomesOneOperation(IrBinaryOp op, int mask) {
    var module = new IrModule("test");
    var table = module.AddGlobal(new IrGlobalVariable("mask", IrType.U8) {
      Bytes = [.. Enumerable.Range(0, 256).Select(index => Apply(op, index, mask))],
      Count = 256,
      IsZeroInitialized = false,
    });
    var index = new IrArgument(IrType.U8, 0, "index");
    var fn = module.AddFunction(new IrFunction("read", IrType.U8, [index]));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var at = entry.Append(new IrGep(table, index, IrType.U8));
    var load = entry.Append(new IrLoad(IrType.U8, at));
    var ret = entry.Append(new IrRet(load));

    Assert.That(LookupTableElimination.Run(module), Is.EqualTo(1));
    var binary = fn.AllInstructions.OfType<IrBinary>().Single();
    Assert.Multiple(() => {
      Assert.That(module.FindGlobal("mask"), Is.Null);
      Assert.That(binary.Op, Is.EqualTo(op));
      Assert.That(ret.Value, Is.SameAs(binary));
      Assert.That(fn.AllInstructions.OfType<IrLoad>(), Is.Empty);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void BitwiseMaskTable_GivenOneMismatchingEntry_ThenTheTableRemains() {
    var bytes = Enumerable.Range(0, 256).Select(index => (byte)(index & 0x5a)).ToArray();
    bytes[17] ^= 1;
    var module = new IrModule("test");
    var table = module.AddGlobal(new IrGlobalVariable("almostMask", IrType.U8) {
      Bytes = bytes,
      Count = 256,
      IsZeroInitialized = false,
    });
    var index = new IrArgument(IrType.U8, 0, "index");
    var fn = module.AddFunction(new IrFunction("read", IrType.U8, [index]));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var at = entry.Append(new IrGep(table, index, IrType.U8));
    var load = entry.Append(new IrLoad(IrType.U8, at));
    entry.Append(new IrRet(load));

    Assert.That(LookupTableElimination.Run(module), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(module.FindGlobal("almostMask"), Is.SameAs(table));
      Assert.That(fn.AllInstructions.OfType<IrLoad>().Single(), Is.SameAs(load));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }


  [TestCase("affine")]
  [TestCase("quadratic")]
  [TestCase("shift")]
  public void ExactFormula_GivenHostedCost_ThenEveryIndexAgrees(string kind) {
    var bytes = Enumerable.Range(0, 256).Select(i => (byte)(kind switch {
      "affine" => 3 * i + 7,
      "quadratic" => i * i + 3 * i + 7,
      _ => i >> 3,
    })).ToArray();
    var (module, fn, index, load, ret) = MakeTable(IrType.U8, bytes, 256);
    Assert.That(LookupTableElimination.Run(module, new TargetCost(CpuTier.P6, CostObjective.Speed)), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(module.Globals, Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrLoad>(), Is.Empty);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      for (var i = 0; i < bytes.Length; ++i)
        Assert.That(Evaluate(ret.Value!, index, i), Is.EqualTo((long)bytes[i]), $"index {i}");
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void QuadraticTable_GivenEarlyCpuOrNearMiss_ThenItRemains(bool nearMiss) {
    var bytes = Enumerable.Range(0, 256).Select(i => (byte)(i * i + 3 * i + 7)).ToArray();
    if (nearMiss)
      bytes[255] ^= 1;
    var (module, fn, _, load, _) = MakeTable(IrType.U8, bytes, 256);
    var cost = new TargetCost(nearMiss ? CpuTier.P6 : CpuTier.I8086, CostObjective.Speed);
    Assert.That(LookupTableElimination.Run(module, cost), Is.Zero);
    Assert.That(fn.AllInstructions.OfType<IrLoad>().Single(), Is.SameAs(load));
    Assert.That(module.Globals, Has.Count.EqualTo(1));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void WordTable_GivenBoundedOrUnboundedIndex_ThenOnlyBoundedAccessIsEliminated(bool bounded) {
    var bytes = Enumerable.Range(0, 512).SelectMany(i => new byte[] { (byte)i, (byte)(i >> 8) }).ToArray();
    var (module, fn, index, load, ret) = MakeTable(IrType.U16, bytes, 512, bounded);
    Assert.That(LookupTableElimination.Run(module), Is.EqualTo(bounded ? 1 : 0));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    if (!bounded) {
      Assert.That(ret.Value, Is.SameAs(load));
      return;
    }
    for (var i = 0; i < 512; ++i)
      Assert.That(Evaluate(ret.Value!, index, i), Is.EqualTo((long)i));
  }

  [TestCase(256, false, 1, false)]
  [TestCase(255, false, 0, false)]
  [TestCase(256, true, 0, false)]
  [TestCase(256, false, 1, true)]
  [TestCase(255, false, 0, true)]
  public void InitializerLoop_GivenFullDominatingStores_ThenOnlySafeTableDisappears(
      int count, bool earlyRead, int expected, bool frame) {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var index = new IrArgument(IrType.U8, 0, "index");
    var fn = module.AddFunction(new IrFunction("read", IrType.U8, [index]));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));
    IrValue table = frame ? entry.Append(new IrAlloca(IrType.U8) { Count = 256 })
      : module.AddGlobal(new IrGlobalVariable("table", IrType.U8) { Count = 256 });
    if (earlyRead)
      entry.Append(new IrLoad(IrType.U8, entry.Append(new IrGep(table, index, IrType.U8))));
    entry.Append(new IrBr(header));
    var counter = header.Append(new IrPhi(IrType.I16));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, count)));
    header.Append(new IrCondBr(test, body, exit));
    var value = body.Append(new IrCast(IrCastOp.Trunc, counter, IrType.U8));
    var address = body.Append(frame ? new IrGep(table, counter) : new IrGep(table, counter, IrType.U8));
    body.Append(new IrStore(value, address));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    counter.AddIncoming(next, body);
    body.Append(new IrBr(header));
    var load = exit.Append(new IrLoad(IrType.U8, exit.Append(new IrGep(table, index, IrType.U8))));
    var ret = exit.Append(new IrRet(load));

    Assert.That(LookupTableElimination.Run(module), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(module.Globals.Count + fn.AllInstructions.OfType<IrAlloca>().Count(), Is.EqualTo(1 - expected));
    Assert.That(fn.AllInstructions.OfType<IrStore>().Count(), Is.EqualTo(1 - expected));
    Assert.That(ret.Value, Is.SameAs(expected == 1 ? (IrValue)index : load));
  }

  [Test]
  public void IdentityTable_GivenDependentLoads_ThenBothAreReplacedWithOriginalIndex() {
    var bytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
    var (module, fn, index, load, ret) = MakeTable(IrType.U8, bytes, 256);
    var entry = fn.Entry!;
    var table = module.Globals.Single();
    var address = entry.InsertBefore(new IrGep(table, load, IrType.U8), ret);
    var second = entry.InsertBefore(new IrLoad(IrType.U8, address), ret);
    ret.SetOperand(0, second);

    Assert.That(LookupTableElimination.Run(module), Is.EqualTo(1));
    Assert.That(ret.Value, Is.SameAs(index));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void IdentityTable_GivenAnEscapingAddress_ThenNothingIsRewritten() {
    var bytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
    var (module, fn, _, load, ret) = MakeTable(IrType.U8, bytes, 256);
    var callee = module.AddFunction(new IrFunction("external", IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "pointer")]));
    fn.Entry!.InsertBefore(new IrCall(IrType.Void, callee, [module.Globals.Single()]), ret);

    Assert.That(LookupTableElimination.Run(module), Is.Zero);
    Assert.That(ret.Value, Is.SameAs(load));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static (IrModule Module, IrFunction Fn, IrArgument Index, IrLoad Load, IrRet Ret)
      MakeTable(IrType type, byte[] bytes, int count, bool bounded = false) {
    var module = new IrModule("test");
    var table = module.AddGlobal(new IrGlobalVariable("table", type) {
      Bytes = bytes, Count = count, IsZeroInitialized = false,
    });
    var index = new IrArgument(type, 0, "index");
    var fn = module.AddFunction(new IrFunction("read", type, [index]));
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    IrValue offset = bounded
      ? entry.Append(new IrBinary(IrBinaryOp.And, index, new IrConstantInt(type, count - 1)))
      : index;
    var load = entry.Append(new IrLoad(type, entry.Append(new IrGep(table, offset, type))));
    return (module, fn, index, load, entry.Append(new IrRet(load)));
  }

  private static long Evaluate(IrValue value, IrArgument index, int input) {
    if (ReferenceEquals(value, index))
      return input;
    if (value is IrConstantInt constant)
      return (long)constant.ZeroExtended;
    if (value is IrBinary binary) {
      var left = new IrConstantInt(binary.Lhs.Type, Evaluate(binary.Lhs, index, input));
      var right = new IrConstantInt(binary.Rhs.Type, Evaluate(binary.Rhs, index, input));
      var instruction = new IrBinary(binary.Op, left, right);
      var folded = (IrConstantInt)IrConstFold.TryFold(instruction)!;
      return (long)folded.ZeroExtended;
    }
    throw new AssertionException($"Unexpected formula node {value}");
  }

  private static byte Apply(IrBinaryOp op, int index, int mask) => op switch {
    IrBinaryOp.And => (byte)(index & mask),
    IrBinaryOp.Or => (byte)(index | mask),
    _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Only bitwise mask formulas are tested here"),
  };
}
