using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ExtremaScanTests {

  [TestCase(IrCmpPred.Sgt, true, false)]
  [TestCase(IrCmpPred.Slt, false, false)]
  [TestCase(IrCmpPred.Ugt, true, true)]
  [TestCase(IrCmpPred.Ule, false, true)]
  public void Scan_GivenAnEmptyUpdateArm_WhenRecognized_ThenSelectPreservesTheReduction(
      IrCmpPred predicate, bool updateOnTrue, bool unsigned) {
    var (fn, candidate, accumulator, compare, branch) = Build(predicate, updateOnTrue, unsigned, false);

    Assert.That(IfConversion.RunExtremaScans(fn), Is.EqualTo(1));
    var select = fn.AllInstructions.OfType<IrSelect>().Single();
    Assert.Multiple(() => {
      Assert.That(select.Condition, Is.SameAs(compare));
      Assert.That(select.IfTrue, Is.SameAs(updateOnTrue ? candidate : accumulator));
      Assert.That(select.IfFalse, Is.SameAs(updateOnTrue ? accumulator : candidate));
      Assert.That(select.Parent, Is.SameAs(compare.Parent));
      Assert.That(branch.Parent, Is.Null);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Scan_GivenAnUpdateArmThatDoesMoreWork_WhenRecognized_ThenKeepsTheBranch() {
    var (fn, _, _, _, branch) = Build(IrCmpPred.Sgt, true, false, true);
    Assert.That(IfConversion.RunExtremaScans(fn), Is.Zero);
    Assert.That(branch.Parent, Is.Not.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static (IrFunction Function, IrLoad Candidate, IrPhi Accumulator, IrCmp Compare, IrCondBr Branch)
      Build(IrCmpPred predicate, bool updateOnTrue, bool unsigned, bool extraWork) {
    var type = unsigned ? IrType.U16 : IrType.I16;
    var pointer = new IrArgument(IrType.Ptr, 0);
    var seed = new IrArgument(type, 1);
    var fn = new IrFunction("scan", type, [pointer, seed]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var update = fn.CreateBlock("update");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var accumulator = header.AppendPhi(new IrPhi(type));
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, 20)));
    header.Append(new IrCondBr(test, body, exit));
    var at = body.Append(new IrGep(pointer, counter, type));
    var candidate = body.Append(new IrLoad(type, at));
    var compare = body.Append(new IrCmp(predicate, candidate, accumulator));
    var branch = body.Append(updateOnTrue
      ? new IrCondBr(compare, update, latch)
      : new IrCondBr(compare, latch, update));
    if (extraWork)
      update.Append(new IrStore(candidate, at));
    update.Append(new IrBr(latch));
    var next = latch.AppendPhi(new IrPhi(type));
    next.AddIncoming(candidate, update);
    next.AddIncoming(accumulator, body);
    var advance = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    accumulator.AddIncoming(seed, entry);
    accumulator.AddIncoming(next, latch);
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(advance, latch);
    exit.Append(new IrRet(accumulator));
    return (fn, candidate, accumulator, compare, branch);
  }
}
