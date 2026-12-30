using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PackedLoopVersioningTests {

  private static (IrFunction Function, IrBasicBlock Entry, IrBasicBlock Header, IrBasicBlock Exit) MakeLoop(
      int trip = 16, int shift = 0, bool knownObjects = false, bool runtime = false, bool far = false) {
    var module = new IrModule("packed-versioning");
    var args = Enumerable.Range(0, 7).Select(i => new IrArgument(
      i < 3 && !far ? IrType.Ptr : IrType.I16, i)).ToArray();
    var fn = module.AddFunction(new IrFunction("work", IrType.I16, args));
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("loop.head");
    var body = fn.CreateBlock("loop.body");
    var exit = fn.CreateBlock("loop.exit");
    IrValue[] bases = knownObjects
      ? [.. args.Select(_ => entry.Append(new IrAlloca(IrType.I16) { Count = 64 }))]
      : [.. args];
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    IrValue limit = runtime ? args[6] : new IrConstantInt(IrType.I16, trip - 1);
    var condition = header.Append(new IrCmp(IrCmpPred.Sle, counter, limit));
    header.Append(new IrCondBr(condition, body, exit));
    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, counter, new IrConstantInt(IrType.I16, 2)));
    var destinationOffset = body.Append(new IrBinary(IrBinaryOp.Add, offset, new IrConstantInt(IrType.I16, shift)));
    IrValue Address(int index, IrValue displacement) => far
      ? body.Append(new IrFarPtr(args[index + 3], body.Append(new IrBinary(IrBinaryOp.Add, args[index], displacement))))
      : body.Append(new IrGep(bases[index], displacement));
    var destination = Address(0, destinationOffset);
    var left = body.Append(new IrLoad(IrType.I16, Address(1, offset)));
    var right = body.Append(new IrLoad(IrType.I16, Address(2, offset)));
    var sum = body.Append(new IrBinary(IrBinaryOp.Add, left, right));
    body.Append(new IrStore(sum, destination));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, body);
    exit.Append(new IrRet(counter));
    return (fn, entry, header, exit);
  }

  [TestCase(0x1000, 0x1020, 0x1040, 0, true)]  // touching endpoints
  [TestCase(0x1040, 0x1000, 0x1020, 0, true)]
  [TestCase(0x1000, 0x1020, 0x1020, 0, true)]  // read/read overlap
  [TestCase(0x1000, 0x1000, 0x1040, 0, false)]
  [TestCase(0x1002, 0x1000, 0x1040, 0, false)]
  [TestCase(0x1000, 0x1040, 0x101E, 0, false)]
  [TestCase(0x1000, 0x1020, 0x1040, 2, false)]  // offset changes the range
  [TestCase(0xFFE0, 0x1000, 0x1040, 0, true)]  // exactly one past the segment is valid
  [TestCase(0xFFE2, 0x1000, 0x1040, 0, false)]
  [TestCase(0x1000, 0xFFE2, 0x1040, 0, false)]
  public void GivenUnknownBases_WhenRangesAreChecked_ThenOnlyDisjointRangesEnterPackedPath(
      int destination, int left, int right, int shift, bool packed) {
    var (fn, entry, header, exit) = MakeLoop(shift: shift);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(entry.Terminator, Is.TypeOf<IrCondBr>());
    var branch = (IrCondBr)entry.Terminator!;
    Assert.That(branch.IfFalse, Is.SameAs(header));
    Assert.That(branch.IfTrue.Instructions.OfType<IrCall>().Single().Callee,
      Is.SameAs(fn.Module!.FindFunction("rt_packed16_add")));
    Assert.That(Evaluate(branch.Condition, [destination, left, right]), Is.EqualTo(packed ? 1L : 0L));
    var join = exit.Phis.Single();
    Assert.That(join.IncomingFrom(branch.IfTrue), Is.TypeOf<IrConstantInt>());
    Assert.That(((IrConstantInt)join.IncomingFrom(branch.IfTrue)!).Value, Is.EqualTo(16));
    Assert.That(join.IncomingFrom(header), Is.TypeOf<IrPhi>());
  }

  [Test]
  public void GivenDistinctObjects_WhenVectorized_ThenNoRuntimeGuardIsAdded() {
    var (fn, entry, header, _) = MakeLoop(knownObjects: true);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(entry.Terminator, Is.TypeOf<IrBr>());
    Assert.That(fn.Blocks, Does.Not.Contain(header));
  }

  [Test]
  public void GivenShortLoop_WhenVectorizationRuns_ThenOriginalLoopRemains() {
    var (fn, entry, header, _) = MakeLoop(trip: 7);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.Zero);
    Assert.That(((IrBr)entry.Terminator!).Target, Is.SameAs(header));
  }

  [Test]
  public void GivenPackedCandidate_WhenGenericVersioningRuns_ThenNativeVectorizerOwnsTheGuard() {
    var (fn, entry, header, _) = MakeLoop();
    Assert.That(LoopVersioning.Run(fn, 8), Is.Zero);
    Assert.That(((IrBr)entry.Terminator!).Target, Is.SameAs(header));
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(15, 0x2000, 0x2000, 0x2000, 0x1000, true)]
  [TestCase(15, 0x3000, 0x3000, 0x3000, 0x1000, true)]
  [TestCase(15, 0x9FFF, 0x9FFF, 0x9FFF, 0x1000, true)]
  [TestCase(15, 0xA000, 0xA000, 0xA000, 0x1000, false)]
  [TestCase(15, 0xB800, 0xB800, 0xB800, 0x1000, false)]
  [TestCase(15, 0x0040, 0x0040, 0x0040, 0x1000, false)]
  [TestCase(15, 0x2000, 0x2000, 0x2000, 0x1022, false)]
  [TestCase(15, 0x2000, 0x2001, 0x2000, 0x1000, false)]
  [TestCase(15, 0x2000, 0x2000, 0x2001, 0x1000, false)]
  [TestCase(15, 0x2000, 0x2000, 0x2000, 0xFFF0, false)]
  [TestCase(-1, 0x2000, 0x2000, 0x2000, 0x1000, false)]
  [TestCase(6, 0x2000, 0x2000, 0x2000, 0x1000, false)]
  [TestCase(7, 0x2000, 0x2000, 0x2000, 0x1000, true)]
  [TestCase(32767, 0x2000, 0x2000, 0x2000, 0x1000, false)]
  public void GivenSegmentedRuntimeTrip_WhenGuardEvaluates_ThenOnlySafeRangesUsePackedKernel(
      int limit, int cSegment, int aSegment, int bSegment, int destination, bool expected) {
    var (fn, entry, header, exit) = MakeLoop(runtime: true, far: true);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var branch = (IrCondBr)entry.Terminator!;
    Assert.That(branch.IfFalse, Is.SameAs(header));
    var call = branch.IfTrue.Instructions.OfType<IrCall>().Single();
    Assert.That(call.Callee, Is.SameAs(fn.Module!.FindFunction("rt_packed16_add_segment")));
    int[] arguments = [destination, 0x1020, 0x1040, cSegment, aSegment, bSegment, limit];
    Assert.That(Evaluate(branch.Condition, arguments), Is.EqualTo(expected ? 1L : 0L));
    if (expected) {
      Assert.That(Evaluate(call.Args.ElementAt(3), arguments), Is.EqualTo(limit + 1));
      Assert.That(Evaluate(exit.Phis.Single().IncomingFrom(branch.IfTrue)!, arguments), Is.EqualTo(limit + 1));
    }
  }

  // Evaluate the emitted guard, not a separately implemented range formula.
  private static long Evaluate(IrValue value, int[] arguments) {
    long Of(IrValue operand) => Evaluate(operand, arguments);
    long Unsigned(IrValue operand) => Of(operand) & (operand.Type.Bits == 16 ? 0xFFFFL : 0xFFFFFFFFL);
    long Signed(IrValue operand) => operand.Type.Bits == 16 ? unchecked((short)Of(operand)) : unchecked((int)Of(operand));
    return value switch {
      IrArgument argument => arguments[argument.Index],
      IrCall { Callee: IrFunction { Name: "rt_varseg" } } => 0x2000,
      IrConstantInt constant => constant.Value,
      IrCast { Op: IrCastOp.PtrToInt or IrCastOp.ZExt or IrCastOp.Trunc } cast => Of(cast.Value) & 0xFFFF,
      IrCast { Op: IrCastOp.SExt } cast => Signed(cast.Value),
      IrGep gep => (Of(gep.BasePtr) + Of(gep.ByteOffset)) & 0xFFFF,
      IrBinary { Op: IrBinaryOp.Add } binary => (Of(binary.Lhs) + Of(binary.Rhs))
        & (binary.Type.Bits == 16 ? 0xFFFFL : 0xFFFFFFFFL),
      IrBinary { Op: IrBinaryOp.Sub } binary => (Of(binary.Lhs) - Of(binary.Rhs))
        & (binary.Type.Bits == 16 ? 0xFFFFL : 0xFFFFFFFFL),
      IrBinary { Op: IrBinaryOp.Mul } binary => (Of(binary.Lhs) * Of(binary.Rhs))
        & (binary.Type.Bits == 16 ? 0xFFFFL : 0xFFFFFFFFL),
      IrBinary { Op: IrBinaryOp.And } binary => Of(binary.Lhs) & Of(binary.Rhs),
      IrBinary { Op: IrBinaryOp.Or } binary => Of(binary.Lhs) | Of(binary.Rhs),
      IrCmp { Pred: IrCmpPred.Ule } comparison => Unsigned(comparison.Lhs) <= Unsigned(comparison.Rhs) ? 1 : 0,
      IrCmp { Pred: IrCmpPred.Uge } comparison => Unsigned(comparison.Lhs) >= Unsigned(comparison.Rhs) ? 1 : 0,
      IrCmp { Pred: IrCmpPred.Ult } comparison => Unsigned(comparison.Lhs) < Unsigned(comparison.Rhs) ? 1 : 0,
      IrCmp { Pred: IrCmpPred.Sle } comparison => Signed(comparison.Lhs) <= Signed(comparison.Rhs) ? 1 : 0,
      IrCmp { Pred: IrCmpPred.Sge } comparison => Signed(comparison.Lhs) >= Signed(comparison.Rhs) ? 1 : 0,
      IrCmp { Pred: IrCmpPred.Eq } comparison => Of(comparison.Lhs) == Of(comparison.Rhs) ? 1 : 0,
      _ => throw new InvalidOperationException("unexpected guard expression: " + value),
    };
  }
}
