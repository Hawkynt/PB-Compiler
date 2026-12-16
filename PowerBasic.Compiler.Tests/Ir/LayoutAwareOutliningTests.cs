using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LayoutAwareOutliningTests {

  [TestCase(32, 8, 25, 8, 24, true)]
  [TestCase(32, 8, 24, 8, 23, false)]
  [TestCase(32, 8, 26, 8, 25, false)]
  [TestCase(32, 8, 25, 0, 25, false)]
  [TestCase(32, 31, 4, 31, 2, false)]
  [TestCase(4096, 4090, 10, 4090, 6, true)]
  [TestCase(65536, 65530, 10, 65530, 6, true)]
  [TestCase(32, 8, 25, 8, 0, false)]
  public void Run_GivenMeasuredSpans_WhenOutlining_ThenOnlyARealFitIsAccepted(
      int boundary, int beforeStart, int beforeLength, int afterStart, int afterLength, bool expected) {
    var (module, function, cold, x) = CreateCandidate();
    var before = new IrCodeSpan((ulong)beforeStart, (ulong)beforeLength);
    var after = new IrCodeSpan((ulong)afterStart, (ulong)afterLength);
    var count = LayoutAwareOutlining.Run(module, boundary, (caller, blocks, liveIns) => {
      Assert.That(caller, Is.SameAs(function));
      Assert.That(blocks.Single(), Is.SameAs(cold));
      Assert.That(liveIns.Single(), Is.SameAs(x));
      return new IrOutlineLayout(before, after);
    });

    Assert.Multiple(() => {
      Assert.That(count, Is.EqualTo(expected ? 1 : 0));
      Assert.That(cold.Instructions, Has.Count.EqualTo(expected ? 2 : 3));
      Assert.That(module.Functions.Count(f => f.NoInline), Is.EqualTo(expected ? 1 : 0));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenMissingLayout_WhenOutlining_ThenTheFunctionIsUnchanged() {
    var (module, _, cold, _) = CreateCandidate();
    Assert.That(LayoutAwareOutlining.Run(module, 32, (_, _, _) => null), Is.Zero);
    Assert.That(cold.Instructions, Has.Count.EqualTo(3));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenNoColdnessEvidence_WhenOutlining_ThenLayoutCannotOverrideSafety() {
    var (module, _, cold, _) = CreateCandidate(7);
    Assert.That(LayoutAwareOutlining.Run(module, 32, (_, _, _) =>
      throw new AssertionException("unexpected layout query")), Is.Zero);
    Assert.That(cold.Instructions, Has.Count.EqualTo(3));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Run_GivenInvalidBoundary_WhenOutlining_ThenItRejectsTheArgument() {
    var (module, _, _, _) = CreateCandidate();
    Assert.That(() => LayoutAwareOutlining.Run(module, 0, (_, _, _) => null),
      Throws.TypeOf<ArgumentOutOfRangeException>());
  }

  [Test]
  public void Run_GivenVeryHighOffsets_WhenOutlining_ThenRangeMathDoesNotWrap() {
    var (module, _, _, _) = CreateCandidate();
    var before = new IrCodeSpan(ulong.MaxValue - 7, 9);
    var after = new IrCodeSpan(ulong.MaxValue - 7, 8);
    Assert.That(LayoutAwareOutlining.Run(module, 32, (_, _, _) => new IrOutlineLayout(before, after)),
      Is.Zero, "the original span extends beyond the representable byte address");
  }

  [TestCase(16, 16, 12, 20, 0, 16, true)]
  [TestCase(16, 16, 12, 20, 1, 16, false)]
  [TestCase(32, 16, 0, 33, 0, 16, true)]
  [TestCase(32, 16, 0, 32, 0, 16, false)]
  [TestCase(32, 16, 0, 33, 8, 16, false)]
  [TestCase(32, 16, 0, 33, 0, 17, false)]
  public void EnablesFit_GivenAnUnknownDosLoadPhase_ThenEveryPhaseMustBenefit(
      int boundary, int alignment, int start, int length, int afterStart, int afterLength, bool expected) {
    var before = new IrCodeSpan((ulong)start, (ulong)length);
    var after = new IrCodeSpan((ulong)afterStart, (ulong)afterLength);
    Assert.That(LayoutAwareOutlining.EnablesFit(new(before, after), boundary, alignment), Is.EqualTo(expected));
  }

  [Test]
  public void Run_GivenTwoCandidates_WhenFirstIsExtracted_ThenSecondSeesUpdatedFunction() {
    var (module, function, cold, x) = CreateCandidate();
    var sink = module.FindFunction("sink")!;
    var hot = function.Blocks.Single(block => block.Label == "hot");
    var second = function.CreateBlock("second.cold");
    var exit = function.CreateBlock("exit");
    hot.Terminator!.EraseFromParent();
    var cmp = hot.Append(new IrCmp(IrCmpPred.Eq, x, new IrConstantInt(x.Type, 0)));
    hot.Append(new IrCondBr(cmp, second, exit));
    second.Append(new IrCall(IrType.Void, sink, [x]));
    second.Append(new IrCall(IrType.Void, sink, [x]));
    second.Append(new IrRet());
    exit.Append(new IrRet());

    var predictions = 0;
    var count = LayoutAwareOutlining.Run(module, 32, (caller, blocks, _) => {
      ++predictions;
      Assert.That(caller, Is.SameAs(function));
      if (ReferenceEquals(blocks[0], cold))
        return new IrOutlineLayout(new IrCodeSpan(0, 40), new IrCodeSpan(0, 32));

      Assert.That(blocks[0], Is.SameAs(second));
      Assert.That(cold.Instructions, Has.Count.EqualTo(2), "the first extraction must already be visible");
      return new IrOutlineLayout(new IrCodeSpan(0, 32), new IrCodeSpan(0, 24));
    });

    Assert.Multiple(() => {
      Assert.That(predictions, Is.EqualTo(2));
      Assert.That(count, Is.EqualTo(1));
      Assert.That(second.Instructions, Has.Count.EqualTo(3));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  private static (IrModule Module, IrFunction Function, IrBasicBlock Cold, IrArgument Argument)
      CreateCandidate(int sentinel = 0) {
    var module = new IrModule("T");
    var sink = module.AddFunction(new IrFunction("sink", IrType.Void, [new IrArgument(IrType.I32, 0)]));
    var x = new IrArgument(IrType.I32, 0, "x");
    var function = module.AddFunction(new IrFunction("main", IrType.Void, [x]));
    var entry = function.CreateBlock("entry");
    var cold = function.CreateBlock("cold");
    var hot = function.CreateBlock("hot");

    var cmp = entry.Append(new IrCmp(IrCmpPred.Eq, x, new IrConstantInt(x.Type, sentinel)));
    entry.Append(new IrCondBr(cmp, cold, hot));
    cold.Append(new IrCall(IrType.Void, sink, [x]));
    cold.Append(new IrCall(IrType.Void, sink, [x]));
    cold.Append(new IrRet());
    hot.Append(new IrRet());
    return (module, function, cold, x);
  }
}
