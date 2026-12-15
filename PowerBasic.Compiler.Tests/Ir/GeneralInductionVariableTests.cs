using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class GeneralInductionVariableTests {

  [TestCase(false, false, false)]
  [TestCase(true, false, false)]
  [TestCase(false, true, false)]
  [TestCase(false, false, true)]
  [TestCase(true, false, true)]
  public void Run_GivenRuntimeAffineLoop_ThenCarriesValueAndPreservesCounter(
      bool subtract, bool earlyExit, bool runtimeStep) {
    var start = new IrArgument(IrType.I16, 0, "start");
    var bound = new IrArgument(IrType.I16, 1, "bound");
    var basis = new IrArgument(IrType.I16, 2, "basis");
    var stride = new IrArgument(IrType.I16, 3, "stride");
    var sink = new IrArgument(IrType.Ptr, 4, "sink");
    var step = new IrArgument(IrType.I16, 5, "step");
    var fn = new IrFunction("f", IrType.I16, [start, bound, basis, stride, sink, step]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");

    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16) { Name = "i" });
    var condition = header.Append(new IrCmp(subtract ? IrCmpPred.Sgt : IrCmpPred.Slt, counter, bound));
    header.Append(new IrCondBr(condition, body, exit));
    var scaled = body.Append(new IrBinary(IrBinaryOp.Mul, counter, stride));
    var derived = body.Append(new IrBinary(IrBinaryOp.Add, basis, scaled) { Name = "derived" });
    var store = body.Append(new IrStore(derived, sink));
    if (earlyExit) {
      // The early exit tests the counter: O0062 rewrites only complete value roots (stored or
      // returned), so a derived value that also feeds a comparison is deliberately left alone.
      var stop = body.Append(new IrCmp(IrCmpPred.Eq, counter, basis));
      body.Append(new IrCondBr(stop, exit, latch));
    } else {
      body.Append(new IrBr(latch));
    }
    IrValue increment = runtimeStep ? step : new IrConstantInt(IrType.I16, 3);
    var next = latch.Append(new IrBinary(subtract ? IrBinaryOp.Sub : IrBinaryOp.Add, counter, increment));
    latch.Append(new IrBr(header));
    var ret = exit.Append(new IrRet(counter));
    counter.AddIncoming(start, entry);
    counter.AddIncoming(next, latch);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    Assert.That(InductionVariableSimplification.Run(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var iv = header.Phis.Single(phi => !ReferenceEquals(phi, counter));
    Assert.That(store.Value, Is.SameAs(iv));
    Assert.That(derived.Parent, Is.Null);
    Assert.That(scaled.Parent, Is.Null);
    Assert.That(counter.IncomingFrom(entry), Is.SameAs(start));
    Assert.That(counter.IncomingFrom(latch), Is.SameAs(next));
    Assert.That(exit.Terminator, Is.SameAs(ret));
    Assert.That(ret.Value, Is.SameAs(counter));
    Assert.That(header.Terminator, Is.TypeOf<IrCondBr>());
    var advance = (IrBinary)iv.IncomingFrom(latch)!;
    Assert.That(advance.Op, Is.EqualTo(IrBinaryOp.Add));
    Assert.That(advance.Lhs, Is.SameAs(iv));

    // Independently compare the recurrence with the original expression, including overflow and
    // negative runtime coefficients. The bound is immaterial to the value on any reached iteration.
    foreach (var (initial, offset, scale, runtimeIncrement) in new (short, short, short, short)[] {
      (0, 7, 6, 3), (32766, 30000, 13, 17), (-32767, -30000, -17, -9), (8, 7, 0, 0),
    }) {
      var inputs = new Dictionary<IrValue, short> {
        [start] = initial, [basis] = offset, [stride] = scale, [step] = runtimeIncrement,
      };
      var amount = runtimeStep ? runtimeIncrement : 3;
      var value = Evaluate(iv.IncomingFrom(entry)!, inputs);
      var delta = Evaluate(advance.Rhs, inputs);
      var i = initial;
      for (var n = 0; n < 20; ++n) {
        Assert.That(value, Is.EqualTo(unchecked((short)(offset + i * scale))));
        i = unchecked((short)(i + (subtract ? -amount : amount)));
        value = unchecked((short)(value + delta));
      }
    }
    Assert.That(InductionVariableSimplification.Run(fn), Is.Zero, "the pass must reach a fixed point");
  }

  [Test]
  public void Run_GivenVaryingMemoryOperand_ThenDoesNotHoistTheLoadOrMultiply() {
    var sink = new IrArgument(IrType.Ptr, 0, "sink");
    var fn = new IrFunction("f", IrType.Void, [sink]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var condition = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, 10)));
    header.Append(new IrCondBr(condition, body, exit));
    var load = body.Append(new IrLoad(IrType.I16, sink));
    var product = body.Append(new IrBinary(IrBinaryOp.Mul, counter, load));
    body.Append(new IrStore(product, sink));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(header));
    exit.Append(new IrRet());
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, body);

    Assert.That(InductionVariableSimplification.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(load.Parent, Is.SameAs(body));
    Assert.That(product.Parent, Is.SameAs(body));
  }

  private static short Evaluate(IrValue value, Dictionary<IrValue, short> inputs) {
    if (value is IrConstantInt constant)
      return unchecked((short)constant.Value);
    if (inputs.TryGetValue(value, out var input))
      return input;
    var binary = (IrBinary)value;
    var left = Evaluate(binary.Lhs, inputs);
    var right = Evaluate(binary.Rhs, inputs);
    return unchecked((short)(binary.Op switch {
      IrBinaryOp.Add => left + right,
      IrBinaryOp.Sub => left - right,
      IrBinaryOp.Mul => left * right,
      IrBinaryOp.Shl => left << right,
      _ => throw new InvalidOperationException(),
    }));
  }
}
