using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class FixedPointForCountersTests {

  private static IrFunction Loop(IrType type, double start, double limit, double stride,
      bool ascending, bool observe = true) {
    var fn = new IrFunction("f", observe ? type : IrType.Void);
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(head));
    var phi = head.AppendPhi(new IrPhi(type));
    var guard = head.Append(new IrCmp(ascending ? IrCmpPred.Fole : IrCmpPred.Foge,
      phi, new IrConstantFloat(type, limit)));
    head.Append(new IrCondBr(guard, body, exit));
    var next = body.Append(new IrBinary(IrBinaryOp.FAdd, phi, new IrConstantFloat(type, stride)));
    body.Append(new IrBr(head));
    exit.Append(new IrRet(observe ? phi : null));
    phi.AddIncoming(new IrConstantFloat(type, start), entry);
    phi.AddIncoming(next, body);
    return fn;
  }

  [TestCase(0, 1, .25, true, 0, 4, 1)]
  [TestCase(1, -.125, -.25, false, 8, -1, -2)]
  [TestCase(2, 1, .25, true, 8, 4, 1)]
  [TestCase(0, 16383, .5, true, 0, 32766, 1)]
  [TestCase(0, 0, 0.0000152587890625, true, 0, 0, 1)]
  public void Grid_GivenExactBoundedRecurrence_ThenUsesSignedWords(double start, double limit,
      double stride, bool ascending, long scaledStart, long scaledLimit, long scaledStride) {
    foreach (var type in new[] { IrType.F32, IrType.F64 }) {
      var fn = Loop(type, start, limit, stride, ascending);
      Assert.That(FixedPointForCounters.Run(fn), Is.EqualTo(1));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      var phi = fn.AllInstructions.OfType<IrPhi>().Single();
      var guard = fn.AllInstructions.OfType<IrCmp>().Single();
      var increment = fn.AllInstructions.OfType<IrBinary>().Single(i => i.Op == IrBinaryOp.Add);
      Assert.Multiple(() => {
        Assert.That(phi.Type, Is.EqualTo(IrType.I16));
        Assert.That(phi.Operands.OfType<IrConstantInt>().Single().Value, Is.EqualTo(scaledStart));
        Assert.That(guard.Pred, Is.EqualTo(ascending ? IrCmpPred.Sle : IrCmpPred.Sge));
        Assert.That(((IrConstantInt)guard.Rhs).Value, Is.EqualTo(scaledLimit));
        Assert.That(((IrConstantInt)increment.Rhs).Value, Is.EqualTo(scaledStride));
        Assert.That(fn.AllInstructions.OfType<IrRet>().Single().Value!.Type, Is.EqualTo(type));
        Assert.That(fn.AllInstructions.OfType<IrBinary>().Count(i => i.Op == IrBinaryOp.FMul), Is.EqualTo(1));
        Assert.That(FixedPointForCounters.Run(fn), Is.Zero);
      });
    }
  }

  [TestCase(0, 1, .1, true)]
  [TestCase(0, 16383.5, .5, true)]
  [TestCase(0, -16384, -.5, false)]
  [TestCase(0, 1, 0, true)]
  [TestCase(0, 1, -.25, true)]
  [TestCase(-0.0, 1, .25, true)]
  [TestCase(0, 1, 0.00000762939453125, true)]
  public void Unsafe_GivenAnUnprovedGridOrRange_ThenKeepsTheFloat(double start, double limit,
      double stride, bool ascending) {
    var fn = Loop(IrType.F64, start, limit, stride, ascending);
    var before = IrPrinter.Print(fn);
    Assert.That(FixedPointForCounters.Run(fn), Is.Zero);
    Assert.That(IrPrinter.Print(fn), Is.EqualTo(before));
  }

  [Test]
  public void Unobserved_GivenNoFloatReads_ThenIntroducesNoFloatOperations() {
    var fn = Loop(IrType.F32, 0, 1, .25, true, observe: false);
    Assert.That(FixedPointForCounters.Run(fn), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.Any(i => i.Type.IsIeeeFloat), Is.False);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Pipeline_GivenSourceFor_ThenFractionalDemotionIsSpeedOnly(bool speed) {
    const string source = "DIM t AS SINGLE\nFOR t = 0 TO 10 STEP .25\nPRINT t\nNEXT t\nPRINT t";
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty);
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, why);
    var fn = module!.Functions.First(f => f.Name.Equals("main", StringComparison.OrdinalIgnoreCase));
    var pipeline = IrMiddleEndPipeline.Standard(optimizeForSpeed: speed);
    pipeline.VerifyEachPass = true;
    pipeline.RunToFixpoint(fn);
    Assert.That(fn.AllInstructions.OfType<IrPhi>().Any(p => p.Type.IsIeeeFloat), Is.EqualTo(!speed));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
