using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PartialEvaluationTests {

  private static IrConstantInt Const(long value) => new(IrType.I16, value);

  private static (IrModule Module, IrFunction Source, IrCall[] Calls) Program(params long[] modes) {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var mode = new IrArgument(IrType.I16, 0, "mode");
    var value = new IrArgument(IrType.I16, 1, "value");
    var source = module.AddFunction(new IrFunction("scale", IrType.I16, [mode, value]));
    var body = source.CreateBlock("entry");
    var yes = source.CreateBlock("yes");
    var no = source.CreateBlock("no");
    body.Append(new IrCondBr(body.Append(new IrCmp(IrCmpPred.Eq, mode, Const(1))), yes, no));
    var offset = yes.Append(new IrBinary(IrBinaryOp.Add, Const(32767), mode));
    yes.Append(new IrRet(yes.Append(new IrBinary(IrBinaryOp.Add, value, offset))));
    no.Append(new IrRet(value));

    var dynamicValue = new IrArgument(IrType.I16, 0, "n");
    var main = module.AddFunction(new IrFunction("main", IrType.Void, [dynamicValue]));
    var entry = main.CreateBlock("entry");
    var calls = modes.Select(m => entry.Append(new IrCall(IrType.I16, source, [Const(m), dynamicValue])))
      .ToList();
    calls.Add(entry.Append(new IrCall(IrType.I16, source, [dynamicValue, dynamicValue])));
    entry.Append(new IrRet());
    return (module, source, calls.ToArray());
  }

  [Test]
  public void Calls_GivenMixedModesFromOneCaller_ThenResidualBodiesShareOnlyMatchingBindings() {
    var (module, source, calls) = Program(1, 0, 1);
    Assert.That(PartialEvaluation.Run(module), Is.EqualTo(2));

    var first = (IrFunction)calls[0].Callee;
    var second = (IrFunction)calls[1].Callee;
    Assert.Multiple(() => {
      Assert.That(first, Is.Not.SameAs(source));
      Assert.That(second, Is.Not.SameAs(first));
      Assert.That(calls[2].Callee, Is.SameAs(first));
      Assert.That(calls[3].Callee, Is.SameAs(source));
      Assert.That(first.ClonedFrom, Is.EqualTo(source.Name));
      Assert.That(first.Parameters, Has.Count.EqualTo(1));
      Assert.That(calls[0].ArgCount, Is.EqualTo(1));
      Assert.That(first.AllInstructions.OfType<IrCondBr>(), Is.Empty);
      Assert.That(second.AllInstructions.OfType<IrCondBr>(), Is.Empty);
      var add = first.AllInstructions.OfType<IrBinary>().Single();
      Assert.That(add.Operands.OfType<IrConstantInt>().Single().ZeroExtended, Is.EqualTo(32768UL));
      Assert.That(source.Parameters, Has.Count.EqualTo(2));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void Calls_GivenMoreThanThreeBindings_ThenTheBudgetSurvivesRepeatedRuns() {
    var (module, source, calls) = Program(1, 2, 3, 4, 5);
    Assert.That(PartialEvaluation.Run(module), Is.EqualTo(3));
    Assert.That(PartialEvaluation.Run(module), Is.Zero);
    Assert.That(calls.Count(call => !ReferenceEquals(call.Callee, source)), Is.EqualTo(3));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase("unowned")]
  [TestCase("handler")]
  [TestCase("asm")]
  [TestCase("escape")]
  public void Calls_GivenAnUnsafeProcedure_ThenNoCallIsRebound(string reason) {
    var (module, source, calls) = Program(1, 0);
    switch (reason) {
      case "unowned": module.OwnsProcedureAbi = false; break;
      case "handler": source.HasErrorHandler = true; break;
      case "asm": source.HasInlineAsm = true; break;
      case "escape":
        var sink = module.AddFunction(new IrFunction("sink", IrType.Void, [new IrArgument(IrType.Ptr, 0)]));
        calls[0].Parent!.InsertAt(0, new IrCall(IrType.Void, sink, [source]));
        break;
    }
    Assert.That(PartialEvaluation.Run(module), Is.Zero);
    Assert.That(calls.All(call => ReferenceEquals(call.Callee, source)), Is.True);
  }

  [Test]
  public void Calls_GivenAllSitesAgree_ThenOrdinaryPropagationOwnsTheFact() {
    var (module, _, calls) = Program(1, 1);
    calls[^1].SetOperand(1, Const(1));
    Assert.That(PartialEvaluation.Run(module), Is.Zero);
  }
}
