using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ArgumentStructureReductionExtensionTests {

  [TestCase(2, 1)]
  [TestCase(3, 0)]
  public void Aggregate_GivenDynamicOffset_WhenRun_ThenEveryPossibleReadMustFit(int high, int expected) {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var reader = CreateReader(module);
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var main = module.AddFunction(new IrFunction("main", IrType.I16, [condition]));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = 4 });
    var index = entry.Append(new IrSelect(condition, new IrConstantInt(IrType.I32, 0),
      new IrConstantInt(IrType.I32, high)));
    var address = entry.Append(new IrGep(record, index));
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I16, reader, [address]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.EqualTo(expected));
    Assert.That(reader.Parameters.Single().Type, Is.EqualTo(expected == 1 ? IrType.I16 : IrType.Ptr));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false, 1)]
  [TestCase(true, 0)]
  public void Aggregate_GivenPointerReload_WhenRun_ThenUniqueReachingStoreIsRequired(bool overwrite, int expected) {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var reader = CreateReader(module);
    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = 4 });
    var cell = entry.Append(new IrAlloca(IrType.Ptr));
    entry.Append(new IrStore(record, cell));
    if (overwrite)
      entry.Append(new IrStore(entry.Append(new IrAlloca(IrType.I8)), cell));
    var address = entry.Append(new IrLoad(IrType.Ptr, cell));
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I16, reader, [address]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Aggregate_GivenTypedStorageAndField_WhenRun_ThenScalarUsesByteOffset() {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var parameter = new IrArgument(IrType.Ptr, 0, "r");
    var reader = module.AddFunction(new IrFunction("Read", IrType.I16, [parameter]));
    var body = reader.CreateBlock("entry");
    var field = body.Append(new IrGep(parameter, new IrConstantInt(IrType.I32, 1), IrType.I16));
    body.Append(new IrRet(body.Append(new IrLoad(IrType.I16, field))));
    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.I16) { Count = 2 });
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I16, reader, [record]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.EqualTo(1));
    var load = (IrLoad)main.AllInstructions.OfType<IrCall>().Single().Args.Single();
    Assert.That(((IrConstantInt)((IrGep)load.Pointer).ByteOffset).Value, Is.EqualTo(2));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(2, 0, 1)]
  [TestCase(1, 0, 0)]
  [TestCase(4, 0, 0)]
  [TestCase(2, 1, 0)]
  public void Aggregate_GivenMemoryIntrinsic_WhenRun_ThenOnlyDisjointNonvolatileWritesPass(
      int offset, int isVolatile, int expected) {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var memset = module.AddFunction(new IrFunction("llvm.memset.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0, "dst"), new IrArgument(IrType.I8, 1, "value"),
      new IrArgument(IrType.I32, 2, "length"), new IrArgument(IrType.I1, 3, "volatile"),
    ]));
    var recordParameter = new IrArgument(IrType.Ptr, 0, "r");
    var otherParameter = new IrArgument(IrType.Ptr, 1, "other");
    var reader = module.AddFunction(new IrFunction("Read", IrType.I16, [recordParameter, otherParameter]));
    var body = reader.CreateBlock("entry");
    body.Append(new IrCall(IrType.Void, memset, [
      otherParameter, new IrConstantInt(IrType.I8, 0), new IrConstantInt(IrType.I32, 2),
      new IrConstantInt(IrType.I1, isVolatile),
    ]));
    body.Append(new IrRet(body.Append(new IrLoad(IrType.I16, recordParameter))));
    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = 4 });
    var destination = entry.Append(new IrGep(record, new IrConstantInt(IrType.I32, offset)));
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I16, reader, [record, destination]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(2, 1)]
  [TestCase(1, 0)]
  public void Aggregate_GivenRuntimeCopy_WhenRun_ThenOnlyDisjointWritesPass(int offset, int expected) {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var copy = module.AddFunction(new IrFunction("rt_mem_copy", IrType.Void, [
      new IrArgument(IrType.Ptr, 0, "dst"), new IrArgument(IrType.Ptr, 1, "src"),
      new IrArgument(IrType.I32, 2, "length"),
    ]));
    var parameter = new IrArgument(IrType.Ptr, 0, "r");
    var other = new IrArgument(IrType.Ptr, 1, "dst");
    var reader = module.AddFunction(new IrFunction("Read", IrType.I16, [parameter, other]));
    var body = reader.CreateBlock("entry");
    var scratch = body.Append(new IrAlloca(IrType.I8) { Count = 2 });
    body.Append(new IrCall(IrType.Void, copy, [other, scratch, new IrConstantInt(IrType.I32, 2)]));
    body.Append(new IrRet(body.Append(new IrLoad(IrType.I16, parameter))));
    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = 4 });
    var destination = entry.Append(new IrGep(record, new IrConstantInt(IrType.I32, offset)));
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I16, reader, [record, destination]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(64, 1)]
  [TestCase(8, 0)]
  public void Aggregate_GivenPointerIntegerRoundTrip_WhenRun_ThenOnlyLosslessCastsPass(int bits, int expected) {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var reader = CreateReader(module);
    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = 4 });
    var integer = entry.Append(new IrCast(IrCastOp.PtrToInt, record, IrType.Integer(bits, signed: false)));
    var address = entry.Append(new IrCast(IrCastOp.IntToPtr, integer, IrType.Ptr));
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I16, reader, [address]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(2, 1)]
  [TestCase(3, 0)]
  public void Aggregate_GivenPointerSelection_WhenRun_ThenAllAlternativesMustFit(int offset, int expected) {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var reader = CreateReader(module);
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var main = module.AddFunction(new IrFunction("main", IrType.I16, [condition]));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = 4 });
    var other = entry.Append(new IrGep(record, new IrConstantInt(IrType.I32, offset)));
    var address = entry.Append(new IrSelect(condition, record, other));
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I16, reader, [address]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(CpuTier.I8086, CostObjective.Size, 0)]
  [TestCase(CpuTier.I80386, CostObjective.Speed, 1)]
  public void Aggregate_GivenTargetBudget_WhenRun_ThenExpansionRespectsMachineSlots(
      CpuTier tier, CostObjective objective, int expected) {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var parameter = new IrArgument(IrType.Ptr, 0, "r");
    var reader = module.AddFunction(new IrFunction("Read", IrType.I32, [parameter]));
    var body = reader.CreateBlock("entry");
    var first = body.Append(new IrLoad(IrType.I32, parameter));
    var second = body.Append(new IrLoad(IrType.I32,
      body.Append(new IrGep(parameter, new IrConstantInt(IrType.I32, 4)))));
    body.Append(new IrRet(body.Append(new IrBinary(IrBinaryOp.Add, first, second))));
    var main = module.AddFunction(new IrFunction("main", IrType.I32));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = 8 });
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I32, reader, [record]))));

    var result = ArgumentStructureReduction.Run(module, new IrModuleAnalysisManager(module),
      new TargetCost(tier, objective));
    Assert.That(result.Changes, Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(0, 0)]
  [TestCase(32, 1)]
  [TestCase(64, 1)]
  public void Aggregate_GivenFlatDescriptor_WhenRun_ThenKnownLayoutDeterminesFieldOffset(int bits, int expected) {
    var module = new IrModule("test") { OwnsProcedureAbi = true, FlatArrayDescriptors = true };
    var parameter = new IrArgument(IrType.Ptr, 0, "desc");
    var reader = module.AddFunction(new IrFunction("Read", IrType.I32, [parameter]));
    var body = reader.CreateBlock("entry");
    var header = body.Append(new IrGep(parameter, new IrConstantInt(IrType.I32, 1), IrType.Ptr));
    var field = body.Append(new IrGep(header, new IrConstantInt(IrType.I32, 2), IrType.I32));
    body.Append(new IrRet(body.Append(new IrLoad(IrType.I32, field))));
    var main = module.AddFunction(new IrFunction("main", IrType.I32));
    var entry = main.CreateBlock("entry");
    var descriptor = entry.Append(new IrAlloca(IrType.Ptr) { Count = 9 });
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I32, reader, [descriptor]))));

    var result = ArgumentStructureReduction.Run(module, new IrModuleAnalysisManager(module), null,
      bits == 0 ? null : new IrDataLayoutTarget(bits));
    Assert.That(result.Changes, Is.EqualTo(expected));
    if (expected != 0) {
      var load = (IrLoad)main.AllInstructions.OfType<IrCall>().Single().Args.Single();
      Assert.That(((IrConstantInt)((IrGep)load.Pointer).ByteOffset).Value, Is.EqualTo(bits / 8 + 8));
    }
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false, 1)]
  [TestCase(true, 0)]
  public void Aggregate_GivenCrossBlockReload_WhenRun_ThenClobberMustBeAWholePointerStore(bool clobber, int expected) {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var reader = CreateReader(module);
    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var entry = main.CreateBlock("entry");
    var next = main.CreateBlock("next");
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = 4 });
    var cell = entry.Append(new IrAlloca(IrType.Ptr));
    var scratch = entry.Append(new IrAlloca(IrType.I16));
    entry.Append(new IrStore(record, cell));
    entry.Append(new IrBr(next));
    next.Append(new IrStore(new IrConstantInt(IrType.I16, 0), clobber ? cell : scratch));
    var address = next.Append(new IrLoad(IrType.Ptr, cell));
    next.Append(new IrRet(next.Append(new IrCall(IrType.I16, reader, [address]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Aggregate_GivenLateByValCopyAfterAliasingWrite_WhenRun_ThenEntrySnapshotIsNotInvented() {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var memcpy = module.AddFunction(new IrFunction("llvm.memcpy.p0.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0, "dst"), new IrArgument(IrType.Ptr, 1, "src"),
      new IrArgument(IrType.I32, 2, "length"), new IrArgument(IrType.I1, 3, "volatile"),
    ]));
    var parameter = new IrArgument(IrType.Ptr, 0, "r");
    var alias = new IrArgument(IrType.Ptr, 1, "alias");
    var reader = module.AddFunction(new IrFunction("Read", IrType.I16, [parameter, alias]));
    var body = reader.CreateBlock("entry");
    var local = body.Append(new IrAlloca(IrType.I8) { Count = 4 });
    body.Append(new IrStore(new IrConstantInt(IrType.I16, 9), alias));
    body.Append(new IrCall(IrType.Void, memcpy, [
      local, parameter, new IrConstantInt(IrType.I32, 4), new IrConstantInt(IrType.I1, 0),
    ]));
    body.Append(new IrRet(body.Append(new IrLoad(IrType.I16, local))));
    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = 4 });
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I16, reader, [record, record]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.Zero);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Aggregate_GivenFlatDescriptorDataPointer_WhenRun_ThenPointerAddressSpaceSurvives() {
    var module = new IrModule("test") { OwnsProcedureAbi = true, FlatArrayDescriptors = true };
    var parameter = new IrArgument(IrType.Ptr, 0, "desc");
    var reader = module.AddFunction(new IrFunction("Read", IrType.FarPtr, [parameter]));
    var body = reader.CreateBlock("entry");
    body.Append(new IrRet(body.Append(new IrLoad(IrType.FarPtr, parameter))));
    var main = module.AddFunction(new IrFunction("main", IrType.FarPtr));
    var entry = main.CreateBlock("entry");
    var descriptor = entry.Append(new IrAlloca(IrType.Ptr) { Count = 9 });
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.FarPtr, reader, [descriptor]))));

    var result = ArgumentStructureReduction.Run(module, new IrModuleAnalysisManager(module), null,
      new IrDataLayoutTarget(64));
    Assert.That(result.Changes, Is.EqualTo(1));
    Assert.That(reader.Parameters.Single().Type, Is.EqualTo(IrType.FarPtr));
    Assert.That(main.AllInstructions.OfType<IrCall>().Single().Args.Single().Type, Is.EqualTo(IrType.FarPtr));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Aggregate_GivenUnsignedIndexWithSignBit_WhenRun_ThenAmbiguousDisplacementDeclines() {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var reader = CreateReader(module);
    var main = module.AddFunction(new IrFunction("main", IrType.I16));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.I8) { Count = 65536 });
    var address = entry.Append(new IrGep(record, new IrConstantInt(IrType.U16, 32768)));
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.I16, reader, [address]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.Zero);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Aggregate_GivenTypedExtendedFloatGep_WhenRun_ThenUnspecifiedStrideDeclines() {
    var module = new IrModule("test") { OwnsProcedureAbi = true };
    var parameter = new IrArgument(IrType.Ptr, 0, "r");
    var reader = module.AddFunction(new IrFunction("Read", IrType.F80, [parameter]));
    var body = reader.CreateBlock("entry");
    var address = body.Append(new IrGep(parameter, new IrConstantInt(IrType.I32, 1), IrType.F80));
    body.Append(new IrRet(body.Append(new IrLoad(IrType.F80, address))));
    var main = module.AddFunction(new IrFunction("main", IrType.F80));
    var entry = main.CreateBlock("entry");
    var record = entry.Append(new IrAlloca(IrType.F80) { Count = 2 });
    entry.Append(new IrRet(entry.Append(new IrCall(IrType.F80, reader, [record]))));

    Assert.That(ArgumentStructureReduction.Run(module), Is.Zero);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  private static IrFunction CreateReader(IrModule module) {
    var parameter = new IrArgument(IrType.Ptr, 0, "r");
    var reader = module.AddFunction(new IrFunction("Read", IrType.I16, [parameter]));
    var body = reader.CreateBlock("entry");
    body.Append(new IrRet(body.Append(new IrLoad(IrType.I16, parameter))));
    return reader;
  }
}
