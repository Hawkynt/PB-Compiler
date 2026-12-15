using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PrivateResultConventionTests {

  [TestCase(IrCmpPred.Eq, false)]
  [TestCase(IrCmpPred.Slt, true)]
  public void Run_GivenOwnedComparisonAndImmediateBranch_ThenFlagsCarryTheResult(
      IrCmpPred predicate, bool invert) {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var value = new IrArgument(IrType.I16, 0);
    var callee = module.AddFunction(new IrFunction("predicate", IrType.I16, [value]));
    var body = callee.CreateBlock("entry");
    var comparison = body.Append(new IrCmp(predicate, new IrConstantInt(IrType.I16, 4), value));
    var extended = body.Append(new IrCast(IrCastOp.SExt, comparison, IrType.I16));
    body.Append(new IrRet(extended));

    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var entry = main.CreateBlock("entry");
    var yes = main.CreateBlock("yes");
    var no = main.CreateBlock("no");
    var call = entry.Append(new IrCall(IrType.I16, callee, [new IrConstantInt(IrType.I16, 3)]));
    var test = entry.Append(new IrCmp(invert ? IrCmpPred.Eq : IrCmpPred.Ne, call,
      new IrConstantInt(IrType.I16, 0)));
    entry.Append(new IrCondBr(test, yes, no));
    yes.Append(new IrRet(new IrConstantInt(IrType.I16, 41)));
    no.Append(new IrRet(new IrConstantInt(IrType.I16, 73)));

    var expected = invert ? 41 : 73;
    Assert.That(PrivateAbiExecution.Run(module).ExitCode, Is.EqualTo(expected));
    Assert.That(PrivateCallingConvention.Run(module), Is.EqualTo(1));
    Assert.That(callee.PrivateReturnCondition, Is.EqualTo(predicate));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(IrMachinePipeline.TrySelectFunction(callee, SelectionTarget.Baseline, out var selected,
      out var decline), Is.True, decline);
    Assert.That(IrMachinePipeline.TrySelectFunction(main, SelectionTarget.Baseline, out var caller,
      out decline), Is.True, decline);

    var calleeInstructions = selected!.Blocks.SelectMany(block => block.Instructions).ToArray();
    var callerInstructions = caller!.Blocks.SelectMany(block => block.Instructions).ToArray();
    Assert.Multiple(() => {
      Assert.That(calleeInstructions.Count(instruction => instruction.Opcode == MOpcode.Cmp), Is.EqualTo(1));
      Assert.That(calleeInstructions.Single(instruction => instruction.Opcode == MOpcode.Ret).Effect.ReadsFlags,
        Is.True);
      Assert.That(callerInstructions.Any(instruction => instruction.Opcode == MOpcode.Cmp), Is.False);
      var branch = callerInstructions.Single(instruction => instruction.Opcode == MOpcode.Jcc);
      Assert.That(branch.Effect.ReadsFlags, Is.True);
      Assert.That(branch.Condition, Is.EqualTo(predicate == IrCmpPred.Eq ? Condition.Equal : Condition.Less));
      Assert.That(branch.Operands[0], Is.EqualTo(new MOperand.LabelRef(invert ? "no" : "yes")));
    });
    Assert.That(PrivateAbiExecution.Run(module).ExitCode, Is.EqualTo(expected));
    Assert.That(PrivateAbiExecution.Run(module, optimize: true).ExitCode, Is.EqualTo(expected));
  }

  [Test]
  public void Run_GivenNumericResultUse_ThenTheOrdinaryReturnChannelRemains() {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var value = new IrArgument(IrType.I16, 0);
    var callee = module.AddFunction(new IrFunction("predicate", IrType.I1, [value]));
    var body = callee.CreateBlock("entry");
    body.Append(new IrRet(body.Append(new IrCmp(IrCmpPred.Ne, value, new IrConstantInt(IrType.I16, 0)))));
    var main = module.AddFunction(new IrFunction("main", IrType.I1)).CreateBlock("entry");
    main.Append(new IrRet(main.Append(new IrCall(IrType.I1, callee, [new IrConstantInt(IrType.I16, 3)]))));

    PrivateCallingConvention.Run(module);
    Assert.That(callee.PrivateReturnCondition, Is.Null);
  }

  [Test]
  public void Run_GivenRegisterQuartetAndStackOverflow_ThenTransferCostRetainsBasic() {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var first = new IrArgument(IrType.F64, 0);
    var second = new IrArgument(IrType.I16, 1);
    var callee = module.AddFunction(new IrFunction("mixed", IrType.Void, [first, second]));
    callee.CreateBlock("entry").Append(new IrRet());
    var main = module.AddFunction(new IrFunction("main", IrType.Void,
      [new IrArgument(IrType.F64, 0), new IrArgument(IrType.I16, 1)]));
    var entry = main.CreateBlock("entry");
    var call = entry.Append(new IrCall(IrType.Void, callee, [main.Parameters[0], main.Parameters[1]]));
    entry.Append(new IrRet());

    Assert.That(PrivateCallingConvention.Run(module), Is.Zero);
    Assert.That(call.Convention, Is.EqualTo(IrCallConvention.Basic));
    Assert.That(callee.Convention, Is.EqualTo(IrCallConvention.Basic));
  }
}
