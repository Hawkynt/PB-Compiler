using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class FsmPackedClassificationTests {

  [TestCase(48, false, false)]
  [TestCase(128, false, false)]
  [TestCase(200, true, false)]
  [TestCase(128, false, true)]
  public void IndependentBytes_GivenEvenCount_ThenBothPackedLanesMatchEveryScalarPair(
      int threshold, bool invert, bool signed) {
    var (fn, body, counter, _) = Build(32, 32, threshold, invert, signed);
    Assert.That(FsmPackedClassification.Run(fn), Is.EqualTo(1));
    var store = body.Instructions.OfType<IrStore>().Single();
    var load = body.Instructions.OfType<IrLoad>().Single();
    var update = (IrBinary)counter.IncomingFrom(body)!;

    Assert.Multiple(() => {
      Assert.That(load.Type, Is.EqualTo(IrType.U16));
      Assert.That(store.Value.Type, Is.EqualTo(IrType.U16));
      Assert.That(((IrConstantInt)update.Rhs).Value, Is.EqualTo(2));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(FsmPackedClassification.Run(fn), Is.Zero);
    });

    for (var pair = 0; pair <= ushort.MaxValue; ++pair) {
      int Classify(int input) => ((input >= threshold) != invert) ? 1 : 0;
      var expected = Classify(pair & 255) | (Classify(pair >> 8) << 8);
      var actual = Evaluate(store.Value, load, (ushort)pair);
      if (actual != expected)
        Assert.Fail($"threshold {threshold}, input {pair:x4}: expected {expected:x4}, got {actual:x4}");
    }
  }

  [TestCase(15, 16, false)]
  [TestCase(8, 8, false)]
  [TestCase(32, 31, false)]
  [TestCase(32, 32, true)]
  public void IndependentBytes_GivenAnUnprovenOrUnprofitableLoop_ThenScalarAccessesRemain(
      int trips, int capacity, bool alias) {
    var (fn, body, counter, original) = Build(trips, capacity, 128, false, false, alias);
    Assert.Multiple(() => {
      Assert.That(FsmPackedClassification.Run(fn), Is.Zero);
      Assert.That(body.Instructions.OfType<IrStore>().Single(), Is.SameAs(original));
      Assert.That(((IrConstantInt)((IrBinary)counter.IncomingFrom(body)!).Rhs).Value, Is.EqualTo(1));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  private static ushort Evaluate(IrValue value, IrLoad load, ushort input) {
    if (ReferenceEquals(value, load))
      return input;
    if (value is IrConstantInt constant)
      return unchecked((ushort)constant.Value);
    var binary = (IrBinary)value;
    var left = Evaluate(binary.Lhs, load, input);
    var right = Evaluate(binary.Rhs, load, input);
    return unchecked((ushort)(binary.Op switch {
      IrBinaryOp.And => left & right,
      IrBinaryOp.Or => left | right,
      IrBinaryOp.Xor => left ^ right,
      IrBinaryOp.Add => left + right,
      IrBinaryOp.LShr => left >> right,
      _ => throw new InvalidOperationException(binary.Op.ToString()),
    }));
  }

  private static (IrFunction Function, IrBasicBlock Body, IrPhi Counter, IrStore Store) Build(
      int trips, int capacity, int threshold, bool invert, bool signed, bool alias = false) {
    var fn = new IrFunction("classify", IrType.Void);
    var pre = fn.CreateBlock("pre");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var source = pre.Append(new IrAlloca(IrType.U8) { Count = capacity });
    var destination = alias ? source : pre.Append(new IrAlloca(IrType.U8) { Count = capacity });
    pre.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, trips)));
    header.Append(new IrCondBr(test, body, exit));

    var sourceAddress = body.Append(new IrGep(source, counter, IrType.U8));
    var input = body.Append(new IrLoad(IrType.U8, sourceAddress));
    var predicate = signed ? IrCmpPred.Slt : invert ? IrCmpPred.Ult : IrCmpPred.Uge;
    var compare = body.Append(new IrCmp(predicate, input, new IrConstantInt(IrType.U8, signed ? 0 : threshold)));
    var classification = body.Append(new IrCast(IrCastOp.ZExt, compare, IrType.U8));
    var destinationAddress = body.Append(new IrGep(destination, counter, IrType.U8));
    var store = body.Append(new IrStore(classification, destinationAddress));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), pre);
    counter.AddIncoming(next, body);
    exit.Append(new IrRet());
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return (fn, body, counter, store);
  }
}
