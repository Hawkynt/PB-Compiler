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

  [Test]
  public void Calls_GivenEquivalentIntegerPatterns_ThenTheyShareOneResidual() {
    var (module, source, calls) = Program(-1, 65535);
    Assert.That(PartialEvaluation.Run(module), Is.EqualTo(1));
    Assert.That(calls[0].Callee, Is.Not.SameAs(source));
    Assert.That(calls[1].Callee, Is.SameAs(calls[0].Callee));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Calls_GivenDistinctFloatingZeros_ThenTheirBindingsAreNotMerged() {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var mode = new IrArgument(IrType.F32, 0, "mode");
    var value = new IrArgument(IrType.I16, 1, "value");
    var source = module.AddFunction(new IrFunction("f", IrType.F32, [mode, value]));
    source.CreateBlock("entry").Append(new IrRet(mode));
    var outside = new IrArgument(IrType.I16, 0, "outside");
    var main = module.AddFunction(new IrFunction("main", IrType.Void, [outside]));
    var entry = main.CreateBlock("entry");
    var positive = entry.Append(new IrCall(IrType.F32, source, [new IrConstantFloat(IrType.F32, 0.0), outside]));
    var negative = entry.Append(new IrCall(IrType.F32, source, [new IrConstantFloat(IrType.F32, -0.0), outside]));
    entry.Append(new IrRet());

    Assert.That(PartialEvaluation.Run(module), Is.EqualTo(2));
    Assert.That(positive.Callee, Is.Not.SameAs(negative.Callee));
    var positiveValue = (IrConstantFloat)((IrRet)((IrFunction)positive.Callee).Entry!.Terminator!).Value!;
    var negativeValue = (IrConstantFloat)((IrRet)((IrFunction)negative.Callee).Entry!.Terminator!).Value!;
    Assert.That(positiveValue.SameBits(negativeValue), Is.False);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Calls_GivenARecursiveEdge_ThenTheCopyCallsTheGeneralDefinition() {
    var (module, source, calls) = Program(1);
    source.Entry!.InsertAt(0, new IrCall(IrType.I16, source, [Const(0), source.Parameters[1]]));
    Assert.That(PartialEvaluation.Run(module), Is.EqualTo(1));
    var residual = (IrFunction)calls[0].Callee;
    Assert.That(residual.AllInstructions.OfType<IrCall>().Single().Callee, Is.SameAs(source));
    Assert.That(PartialEvaluation.Run(module), Is.Zero);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Calls_GivenAnOversizedBody_ThenTheModuleBudgetDeclinesIt() {
    var (module, source, calls) = Program(1);
    for (var i = 0; i < 1024; ++i)
      source.Entry!.InsertAt(0, new IrBinary(IrBinaryOp.Add, source.Parameters[0], Const(i)));

    Assert.That(PartialEvaluation.Run(module), Is.Zero);
    Assert.That(calls[0].Callee, Is.SameAs(source));
  }

  [Test]
  public void Calls_GivenAMismatchedActualType_ThenTheProcedureIsNotSpecialized() {
    var (module, source, calls) = Program(1, 2);
    calls[1].SetOperand(1, new IrConstantInt(IrType.I32, 2));
    Assert.That(PartialEvaluation.Run(module), Is.Zero);
    Assert.That(calls.All(call => ReferenceEquals(call.Callee, source)), Is.True);
  }
}
