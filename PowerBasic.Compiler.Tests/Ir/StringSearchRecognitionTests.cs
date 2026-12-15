using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0334 — reorder non-consuming string-view comparisons, not handle lifetime operations.</summary>
[TestFixture]
public sealed class StringSearchRecognitionTests {

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(false, true)]
  [TestCase(true, true)]
  public void SortedStringSearch_GivenBorrowedViews_ThenTheTreePreservesResultsAndLifetime(
      bool tableFirst, bool equalityOnly) {
    byte[] data = [1, 255, 2, 0, 3, 255, 4, 0, 127, 0, 128, 0, 254, 1, 255, 0];
    var module = new IrModule("strings");
    var fn = BuildSearch(module, data, tableFirst, false, equalityOnly);
    var calls = fn.AllInstructions.OfType<IrCall>().ToArray();
    var allocation = calls.Single(call => ((IrFunction)call.Callee).Name == "rt_str_const");
    var release = calls.Single(call => ((IrFunction)call.Callee).Name == "rt_str_free");

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(fn.Blocks.Any(block => block.Label == "header"), Is.False);
      Assert.That(allocation.Parent!.Label, Is.EqualTo("pre"));
      Assert.That(release.Parent!.Label, Is.EqualTo("exit"));
      Assert.That(fn.AllInstructions.OfType<IrCall>().Count(call =>
        ((IrFunction)call.Callee).Name == "rt_str_const"), Is.EqualTo(1));
      for (var first = 0; first <= byte.MaxValue; ++first)
        foreach (var key in new byte[][] { [(byte)first], [(byte)first, 0], [(byte)first, 255], [(byte)first, 0, 0] }) {
          var expected = -1;
          for (var index = 0; index < data.Length / 2; ++index)
            if (data.AsSpan(index * 2, 2).SequenceEqual(key))
              expected = index;
          Assert.That(EvaluateTree(fn, data, key), Is.EqualTo(expected), $"key {first}, length {key.Length}");
        }
      Assert.That(EvaluateTree(fn, data, []), Is.EqualTo(-1));
    });
  }

  [TestCase(false, true)]
  [TestCase(true, false)]
  public void StringSearch_GivenDuplicateKeysOrEscapingLiteralHandle_ThenTheLoopRemains(bool duplicate, bool escape) {
    byte[] data = [1, 0, 2, 0, 3, 0, 4, 0, 5, 0, 6, 0, 7, 0, 8, 0];
    if (duplicate)
      data[8] = 4;
    var module = new IrModule("strings");
    var fn = BuildSearch(module, data, false, escape);
    Assert.That(StaticSearchRecognition.Run(module), Is.Zero);
    Assert.That(fn.Blocks.Any(block => block.Label == "header"), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static IrFunction BuildSearch(IrModule module, byte[] data, bool tableFirst, bool escape,
      bool equalityOnly = false) {
    var literal = module.AddGlobal(new IrGlobalVariable("literal", IrType.U8) {
      Bytes = data, Count = data.Length, IsZeroInitialized = false,
    });
    var allocate = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var compare = module.AddFunction(new IrFunction(equalityOnly ? "rt_str_compare_eq_view" : "rt_str_compare_view", IrType.I32,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1), new IrArgument(IrType.I32, 2),
       new IrArgument(IrType.Ptr, 3), new IrArgument(IrType.I32, 4), new IrArgument(IrType.I32, 5)]));
    var free = module.AddFunction(new IrFunction("rt_str_free", IrType.Void, [new IrArgument(IrType.Ptr, 0)]));
    var key = new IrArgument(IrType.Ptr, 0, "key");
    var length = new IrArgument(IrType.I32, 1, "length");
    var fn = module.AddFunction(new IrFunction("search", IrType.I32, [key, length]));
    var pre = fn.CreateBlock("pre");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var found = fn.CreateBlock("found");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    var handle = pre.Append(new IrCall(IrType.Ptr, allocate, [literal, I32(data.Length)]));
    if (escape) {
      var unknown = module.AddFunction(new IrFunction("unknown", IrType.Void, [new IrArgument(IrType.Ptr, 0)]));
      pre.Append(new IrCall(IrType.Void, unknown, [handle]));
    }
    pre.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I32));
    var within = header.Append(new IrCmp(IrCmpPred.Slt, counter, I32(data.Length / 2)));
    header.Append(new IrCondBr(within, body, exit));
    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, counter, I32(2)));
    var start = body.Append(new IrBinary(IrBinaryOp.Add, offset, I32(1)));
    IrValue[] args = tableFirst
      ? [handle, start, I32(2), key, I32(1), length]
      : [key, I32(1), length, handle, start, I32(2)];
    var cmp = body.Append(new IrCall(IrType.I32, compare, args));
    var equal = body.Append(new IrCmp(IrCmpPred.Eq, cmp, I32(0)));
    body.Append(new IrCondBr(equal, found, latch));
    found.Append(new IrBr(exit));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, I32(1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(I32(0), pre);
    counter.AddIncoming(next, latch);
    var result = exit.AppendPhi(new IrPhi(IrType.I32));
    result.AddIncoming(counter, found);
    result.AddIncoming(I32(-1), header);
    exit.Append(new IrCall(IrType.Void, free, [handle]));
    exit.Append(new IrRet(result));
    return fn;
  }

  private static IrConstantInt I32(long value) => new(IrType.I32, value);

  private static long EvaluateTree(IrFunction fn, byte[] data, byte[] key) {
    var block = fn.Blocks[0];
    IrBasicBlock? previous = null;
    for (var i = 0; i < fn.Blocks.Count; ++i) {
      var current = block;
      switch (block.Terminator) {
        case IrRet { Value: IrPhi result }:
          return ((IrConstantInt)result.IncomingFrom(previous!)!).Value;
        case IrBr branch:
          block = branch.Target;
          break;
        case IrCondBr { Condition: IrCmp { Lhs: IrCall call } cmp } branch:
          Assert.That(((IrFunction)call.Callee).Name, Is.EqualTo("rt_str_compare_view"));
          var start = (int)((IrConstantInt)call.GetOperand(5)).Value;
          var order = key.AsSpan().SequenceCompareTo(data.AsSpan(start - 1, 2));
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
      previous = current;
    }
    throw new InvalidOperationException("Search tree did not terminate");
  }
}
