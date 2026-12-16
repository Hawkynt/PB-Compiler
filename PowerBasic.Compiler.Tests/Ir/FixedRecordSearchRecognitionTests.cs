using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0334 — searches of immutable packed records use the runtime's unsigned byte ordering.</summary>
[TestFixture]
public sealed class FixedRecordSearchRecognitionTests {

  [TestCase(false)]
  [TestCase(true)]
  public void SortedRecordSearch_GivenRawEquality_ThenTreeReturnsOriginalRecordIndex(bool reverse) {
    byte[] data = [1, 255, 2, 0, 3, 255, 4, 0, 127, 0, 128, 0, 254, 1, 255, 0];
    var module = new IrModule("records");
    var fn = BuildSearch(module, data, reverse);

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(fn.Blocks.Any(block => block.Label == "header"), Is.False);
      for (var first = 0; first <= byte.MaxValue; ++first)
        foreach (var second in new byte[] { 0, 1, 255 }) {
          byte[] key = [(byte)first, second];
          var expected = -1;
          for (var index = 0; index < data.Length / 2; ++index)
            if (data.AsSpan(index * 2, 2).SequenceEqual(key))
              expected = index;
          Assert.That(EvaluateTree(fn, data, key), Is.EqualTo(expected), $"key {first},{second}");
        }
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void RecordSearch_GivenUnorderedOrDuplicateRecords_ThenLoopRemains(bool duplicate) {
    byte[] data = [1, 0, 2, 0, 3, 0, 4, 0, 5, 0, 6, 0, 7, 0, 8, 0];
    data[8] = duplicate ? (byte)4 : (byte)9;
    var module = new IrModule("records");
    var fn = BuildSearch(module, data, false);

    Assert.That(StaticSearchRecognition.Run(module), Is.Zero);
    Assert.That(fn.Blocks.Any(block => block.Label == "header"), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static IrFunction BuildSearch(IrModule module, byte[] data, bool reverse) {
    var table = module.AddGlobal(new IrGlobalVariable("records", IrType.U8) {
      Bytes = data, Count = data.Length, IsZeroInitialized = false,
    });
    var memcmp = module.AddFunction(new IrFunction("rt_mem_compare", IrType.I32,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1), new IrArgument(IrType.I32, 2)]));
    var key = new IrArgument(IrType.Ptr, 0, "key");
    var fn = module.AddFunction(new IrFunction("search", IrType.I16, [key]));
    var pre = fn.CreateBlock("pre");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var found = fn.CreateBlock("found");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    pre.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var count = data.Length / 2;
    var within = header.Append(new IrCmp(reverse ? IrCmpPred.Sge : IrCmpPred.Slt, counter,
      new IrConstantInt(IrType.I16, reverse ? 0 : count)));
    header.Append(new IrCondBr(within, body, exit));
    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, counter, new IrConstantInt(IrType.I16, 2)));
    var record = body.Append(new IrGep(table, offset));
    var cmp = body.Append(new IrCall(IrType.I32, memcmp, [record, key, new IrConstantInt(IrType.I32, 2)]));
    var equal = body.Append(new IrCmp(IrCmpPred.Eq, cmp, new IrConstantInt(IrType.I32, 0)));
    body.Append(new IrCondBr(equal, found, latch));
    found.Append(new IrRet(counter));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, reverse ? -1 : 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, reverse ? count - 1 : 0), pre);
    counter.AddIncoming(next, latch);
    exit.Append(new IrRet(new IrConstantInt(IrType.I16, -1)));
    return fn;
  }

  private static long EvaluateTree(IrFunction fn, byte[] data, byte[] key) {
    var block = fn.Blocks[0];
    for (var i = 0; i < fn.Blocks.Count; ++i) {
      switch (block.Terminator) {
        case IrRet { Value: IrConstantInt value }:
          return value.Value;
        case IrBr branch:
          block = branch.Target;
          break;
        case IrCondBr { Condition: IrCmp { Lhs: IrCall call } cmp } branch:
          var record = (IrGep)call.GetOperand(2);
          var offset = (int)((IrConstantInt)record.ByteOffset).Value;
          var order = key.AsSpan().SequenceCompareTo(data.AsSpan(offset, 2));
          var takeTrue = cmp.Pred switch {
            IrCmpPred.Eq => order == 0,
            IrCmpPred.Slt => order < 0,
            _ => throw new InvalidOperationException("Unexpected comparison"),
          };
          block = takeTrue ? branch.IfTrue : branch.IfFalse;
          break;
        default:
          throw new InvalidOperationException("Unexpected terminator");
      }
    }
    throw new InvalidOperationException("Search tree did not terminate");
  }
}
