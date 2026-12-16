using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class VectorTailTests {

  private static IrFunction BuildLoop(bool inclusive, bool shifted, bool inPlace, bool unsupported = false) {
    var module = new IrModule("tail");
    var limit = new IrArgument(IrType.I16, 0, "limit");
    var function = module.AddFunction(new IrFunction("work", IrType.I16, [limit]));
    var entry = function.CreateBlock("entry");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    var a = module.AddGlobal(new IrGlobalVariable("a", IrType.I16) { Count = 64 });
    var b = module.AddGlobal(new IrGlobalVariable("b", IrType.I16) { Count = 64 });
    var c = inPlace ? a : module.AddGlobal(new IrGlobalVariable("c", IrType.I16) { Count = 64 });
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(inclusive ? IrCmpPred.Sle : IrCmpPred.Slt, counter, limit));
    header.Append(new IrCondBr(test, body, exit));
    var index = body.Append(new IrCast(IrCastOp.SExt, counter, IrType.I32));
    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, index, new IrConstantInt(IrType.I32, 2)));
    var readOffset = shifted
      ? body.Append(new IrBinary(IrBinaryOp.Add, offset, new IrConstantInt(IrType.I32, 2)))
      : offset;
    var left = body.Append(new IrLoad(IrType.I16, body.Append(new IrGep(a, readOffset))));
    var right = body.Append(new IrLoad(IrType.I16, body.Append(new IrGep(b, offset))));
    var sum = body.Append(new IrBinary(unsupported ? IrBinaryOp.SDiv : IrBinaryOp.Add, left, right));
    body.Append(new IrStore(sum, body.Append(new IrGep(c, offset))));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, body);
    exit.Append(new IrRet(counter));
    return function;
  }

  [TestCase(true, false, 8)]
  [TestCase(false, false, 16)]
  [TestCase(true, true, 32)]
  [TestCase(false, true, 64)]
  public void Run_GivenRuntimeLimit_ThenGuardsPackedCallAndPreservesCounter(bool inclusive, bool inPlace, int width) {
    var function = BuildLoop(inclusive, false, inPlace);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
    Assert.That(PackedLoopVectorization.Run(function, width), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
    var call = function.AllInstructions.OfType<IrCall>().Single();
    Assert.That(call.Callee, Is.TypeOf<IrFunction>().With.Property("Name").EqualTo("rt_packed16_add"));
    Assert.That(call.Args.ElementAt(3), Is.Not.TypeOf<IrConstantInt>(), "the count is computed at runtime");
    Assert.That(function.Entry!.Terminator, Is.TypeOf<IrCondBr>());
    var limits = function.Entry.Instructions.OfType<IrCmp>()
      .Select(cmp => ((IrConstantInt)cmp.Rhs).Value);
    Assert.That(limits, Is.EquivalentTo(new long[] {
      Math.Max(8, width / 2) - (inclusive ? 1 : 0), 64 - (inclusive ? 1 : 0),
    }), "the signed guard covers exactly the profitable in-bounds range");
    Assert.That(function.AllInstructions.OfType<IrStore>().Count(), Is.EqualTo(1), "scalar fallback survives");
    Assert.That(PackedLoopVectorization.Run(function, width), Is.Zero, "must not version the fallback again");
  }

  [Test]
  public void Run_GivenShiftedInPlaceAccess_ThenStaysScalar() {
    var function = BuildLoop(true, true, true);
    Assert.That(PackedLoopVectorization.Run(function, 8), Is.Zero);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Run_GivenNativeSimd_ThenOnlySupportedPackedOperationsDeferRuntimeUnrolling() {
    var packed = BuildLoop(true, false, false);
    Assert.That(LoopUnroll.Run(packed, packedVectorBytes: 8), Is.Zero);
    Assert.That(PackedLoopVectorization.Run(packed, 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(packed), Is.Empty);

    var scalar = BuildLoop(true, false, false, unsupported: true);
    Assert.That(LoopUnroll.Run(scalar, packedVectorBytes: 8), Is.EqualTo(1),
      "a division has no packed kernel, so it remains eligible for scalar unrolling");
    Assert.That(IrVerifier.Verify(scalar), Is.Empty);
  }
}
