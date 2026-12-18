using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PrivateAggregateAbiTests {

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenExplicitFarArgument_ThenItUsesThePairOrDeclinesMixedPointers(bool mixed) {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var word = new IrArgument(IrType.I16, 0);
    var pointer = new IrArgument(IrType.Ptr, 1);
    var function = module.AddFunction(new IrFunction("f", IrType.Void, [word, pointer]));
    var body = function.CreateBlock("entry");
    body.Append(new IrStore(word, pointer));
    body.Append(new IrRet());
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry = main.CreateBlock("entry");
    var far = entry.Append(new IrFarPtr(new IrConstantInt(IrType.I16, unchecked((short)0xB800)),
      new IrConstantInt(IrType.I16, 10)));
    entry.Append(new IrCall(IrType.Void, function, [new IrConstantInt(IrType.I16, 65), far]));
    if (mixed)
      entry.Append(new IrCall(IrType.Void, function, [new IrConstantInt(IrType.I16, 66),
        entry.Append(new IrAlloca(IrType.I16))]));
    entry.Append(new IrRet());

    Assert.That(PrivateCallingConvention.Run(module), Is.EqualTo(mixed ? 0 : 1));
    if (mixed) {
      Assert.That(function.Convention, Is.EqualTo(IrCallConvention.Basic));
      return;
    }

    Assert.That(X86CallAbi.TryDefinitionStackLayout(function, out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { -2, -6 }));
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.AX, Reg.CX, Reg.BX }));
      Assert.That(layout.ParameterBytes, Is.Zero);
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });

    Assert.That(IrMachinePipeline.TrySelectFunction(function, SelectionTarget.Baseline,
      out var selected, out decline), Is.True, decline);
    Assert.That(selected!.Blocks.SelectMany(block => block.Instructions).SelectMany(instr => instr.Operands)
      .OfType<MOperand.Memory>().Any(memory => memory.Segment is not null), Is.True);
    Assert.That(IrMachinePipeline.TrySelectFunction(main, SelectionTarget.Baseline,
      out _, out decline), Is.True, decline);
    var cpu = PrivateAbiExecution.Run(module);
    Assert.That(cpu.MemoryAt(0xB800, 10), Is.EqualTo(65));
    Assert.That(cpu.MemoryAt(0xB800, 11), Is.Zero);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenClosedSmallResultBuffer_ThenWrittenWordsReturnWithoutTheHiddenPointer(bool sparse) {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var result = new IrArgument(IrType.Ptr, 0, "$sret");
    var function = module.AddFunction(new IrFunction("tuple", IrType.Void, [result]));
    var body = function.CreateBlock("entry");
    if (!sparse)
      body.Append(new IrStore(new IrConstantInt(IrType.I32, 0x11223344), result));
    var second = body.Append(new IrGep(result, new IrConstantInt(IrType.I32, 4)));
    body.Append(new IrStore(new IrConstantInt(IrType.I32, 0x55667788), second));
    body.Append(new IrRet());

    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var entry = main.CreateBlock("entry");
    var buffer = entry.Append(new IrAlloca(IrType.I8) { Count = 8 });
    entry.Append(new IrStore(new IrConstantInt(IrType.I16, 0x1234), buffer));
    entry.Append(new IrCall(IrType.Void, function, [buffer]));
    var field = entry.Append(new IrGep(buffer, new IrConstantInt(IrType.I32, 4)));
    var firstWord = entry.Append(new IrLoad(IrType.I16, buffer));
    var secondWord = entry.Append(new IrLoad(IrType.I16, field));
    var checksum = entry.Append(new IrBinary(IrBinaryOp.Xor, firstWord, secondWord));
    entry.Append(new IrRet(checksum));

    Assert.That(PrivateCallingConvention.Run(module), Is.EqualTo(1));
    Assert.That(function.PrivateResultWordOffsets, Is.EqualTo(sparse ? new[] { 4, 6 } : new[] { 0, 2, 4, 6 }));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(X86CallAbi.TryDefinitionStackLayout(function, out var layout, out var decline), Is.True, decline);
    Assert.That(layout.ParameterBytes, Is.Zero);
    Assert.That(layout.Spills, Is.Empty);

    Assert.That(IrMachinePipeline.TrySelectFunction(function, SelectionTarget.Baseline,
      out var selected, out decline), Is.True, decline);
    var ret = selected!.Blocks.SelectMany(block => block.Instructions)
      .Single(instruction => instruction.Opcode == MOpcode.Ret);
    Assert.That(ret.Operands.Count, Is.EqualTo(sparse ? 2 : 4));
    Assert.That(IrMachinePipeline.TrySelectFunction(main, SelectionTarget.Baseline,
      out var caller, out decline), Is.True, decline);
    var call = caller!.Blocks.SelectMany(block => block.Instructions)
      .Single(instruction => instruction.Opcode == MOpcode.Call);
    Assert.That(call.Operands.Count, Is.EqualTo(1), "only the target, not the hidden result address");
    // Sparse results must not overwrite the caller's pre-existing word zero.
    Assert.That(PrivateAbiExecution.Run(module).ExitCode, Is.EqualTo(sparse ? 0xBC : 0xCC));
    Assert.That(PrivateAbiExecution.Run(module, optimize: true).ExitCode, Is.EqualTo(sparse ? 0xBC : 0xCC));
  }

  [TestCase(true, true)]
  [TestCase(true, false)]
  [TestCase(false, true)]
  [TestCase(false, false)]
  public void Run_GivenMultipleReturns_ThenEveryTransportedWordMustBeWrittenOnEveryPath(
      bool complete, bool takeFirst) {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    var choice = new IrArgument(IrType.I16, 0);
    var result = new IrArgument(IrType.Ptr, 1, "$sret");
    var function = module.AddFunction(new IrFunction("tuple", IrType.Void, [choice, result]));
    var body = function.CreateBlock("entry");
    var first = function.CreateBlock("first");
    var second = function.CreateBlock("second");
    var condition = body.Append(new IrCmp(IrCmpPred.Ne, choice, new IrConstantInt(IrType.I16, 0)));
    body.Append(new IrCondBr(condition, first, second));
    first.Append(new IrStore(new IrConstantInt(IrType.I16, 0x11), result));
    first.Append(new IrRet());
    if (complete)
      second.Append(new IrStore(new IrConstantInt(IrType.I16, 0x22), result));
    second.Append(new IrRet());

    var main = module.AddFunction(new IrFunction("main", IrType.I16)).CreateBlock("entry");
    var buffer = main.Append(new IrAlloca(IrType.I8) { Count = 2 });
    main.Append(new IrStore(new IrConstantInt(IrType.I16, 0x55), buffer));
    main.Append(new IrCall(IrType.Void, function,
      [new IrConstantInt(IrType.I16, takeFirst ? 1 : 0), buffer]));
    main.Append(new IrRet(main.Append(new IrLoad(IrType.I16, buffer))));

    var expected = takeFirst ? 0x11 : complete ? 0x22 : 0x55;
    Assert.That(PrivateAbiExecution.Run(module).ExitCode, Is.EqualTo(expected));
    PrivateCallingConvention.Run(module);
    if (complete)
      Assert.That(function.PrivateResultWordOffsets, Is.EqualTo(new[] { 0 }));
    else
      Assert.That(function.PrivateResultWordOffsets, Is.Null, "a caller byte may remain unwritten");
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(PrivateAbiExecution.Run(module).ExitCode, Is.EqualTo(expected));
    Assert.That(PrivateAbiExecution.Run(module, optimize: true).ExitCode, Is.EqualTo(expected));
  }
}
