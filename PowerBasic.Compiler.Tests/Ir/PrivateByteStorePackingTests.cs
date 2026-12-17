using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PrivateByteStorePackingTests {
  private static (IrFunction Function, IrBuilder Builder, IrAlloca Buffer) Create(int count = 8) {
    var function = new IrFunction("f", IrType.Void);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var buffer = builder.Block!.Append(new IrAlloca(IrType.I8) { Count = count });
    buffer.IsSourceVariable = true;
    return (function, builder, buffer);
  }

  private static IrStore Write(IrBuilder builder, IrAlloca buffer, int index, byte value)
    => builder.Store(new IrConstantInt(IrType.I8, value),
      builder.Gep(buffer, new IrConstantInt(IrType.I32, index)));

  private static IrStore[] Writes(IrFunction function) => function.AllInstructions.OfType<IrStore>().ToArray();

  [Test]
  public void Pack_GivenSequentialArrayBytesOn8086_ThenBuildsTwoLittleEndianWords() {
    var (fn, builder, buffer) = Create();
    Write(builder, buffer, 0, 1);
    Write(builder, buffer, 1, 2);
    Write(builder, buffer, 2, 3);
    Write(builder, buffer, 3, 4);
    builder.Ret();

    var changed = PrivateByteStorePacking.Run(fn,
      new TargetCost(CpuTier.I8086, CostObjective.Balanced));

    Assert.Multiple(() => {
      Assert.That(changed, Is.EqualTo(2));
      Assert.That(Writes(fn).Select(store => store.Value.Type.Bits), Is.EqualTo(new[] { 16, 16 }));
      Assert.That(Writes(fn).Select(store => ((IrConstantInt)store.Value).ZeroExtended),
        Is.EqualTo(new ulong[] { 0x0201, 0x0403 }));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Pack_GivenReversedByteWritesAndAProvenDisjointRead_ThenReordersIntoOne386Dword() {
    var (fn, builder, buffer) = Create();
    var independent = builder.Alloca(IrType.I8);
    builder.Store(new IrConstantInt(IrType.I8, 99), independent);
    Write(builder, buffer, 2, 3);
    var read = builder.Load(IrType.I8, independent);
    builder.Store(read, independent); // Keep the disjoint read observably used.
    Write(builder, buffer, 0, 1);
    Write(builder, buffer, 3, 4);
    Write(builder, buffer, 1, 2);
    builder.Ret();

    var changed = PrivateByteStorePacking.Run(fn,
      new TargetCost(CpuTier.I80386, CostObjective.Balanced));
    var packet = Writes(fn).Single(store => store.IsPackedPrivateWrite);

    Assert.Multiple(() => {
      Assert.That(changed, Is.EqualTo(1));
      Assert.That(packet.Value.Type.Bits, Is.EqualTo(32));
      Assert.That(((IrConstantInt)packet.Value).ZeroExtended, Is.EqualTo(0x04030201u));
      Assert.That(read.Parent, Is.Not.Null, "the proven-disjoint observation must remain");
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Select_GivenPackedPrivateArrayOnBalanced386_ThenEmitsOneDwordStore() {
    var (fn, builder, buffer) = Create();
    Write(builder, buffer, 3, 4);
    Write(builder, buffer, 1, 2);
    Write(builder, buffer, 0, 1);
    Write(builder, buffer, 2, 3);
    builder.Ret();
    Assert.That(PrivateByteStorePacking.Run(fn,
      new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.EqualTo(1));
    var machine = InstructionSelector.TrySelect(fn, out var decline,
      new SelectionTarget(Optimize: true, CpuLevel: 386));
    Assert.That(machine, Is.Not.Null, decline);
    Assert.That(machine!.AllInstructions.Count(instr => instr.Opcode == MOpcode.Mov
      && instr.Operands is [
        MOperand.Memory { Size: MRegSize.Dword },
        MOperand.Immediate { Value: 0x04030201 }
      ]), Is.EqualTo(1), "the 386 selector must preserve the optimized packet width");
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenOutOfOrderPb35ByteArrayWrites_ThenPreservesAllValues(bool optimize) {
    const string source = """
      DIM payload(0 TO 3) AS BYTE
      payload(2) = 3
      payload(0) = 1
      payload(3) = 4
      payload(1) = 2
      PRINT payload(0); payload(1); payload(2); payload(3)
      END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "ARRAY.BAS", Dialect.Pb35),
      "ARRAY.BAS", Dialect.Pb35), Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var compiler = new CodeGenerator(model) { Optimize = optimize };
    var image = compiler.EmitExecutable();
    Assert.That(compiler.Errors, Is.Empty, string.Join("; ", compiler.Errors));
    Assert.That(compiler.BackendDeclines, Is.Empty);
    Assert.That(Cpu8086.Run(image).Output, Does.Contain("1  2  3  4"));
  }

  [Test]
  public void Pack_GivenIntermediateReadOfTheNextByte_ThenDoesNotMoveTheFutureWrite() {
    var (fn, builder, buffer) = Create();
    Write(builder, buffer, 0, 1);
    var observed = builder.Load(IrType.I8,
      builder.Gep(buffer, new IrConstantInt(IrType.I32, 1)));
    Write(builder, buffer, 1, 2);
    builder.Ret();

    Assert.Multiple(() => {
      Assert.That(PrivateByteStorePacking.Run(fn,
        new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.Zero);
      Assert.That(Writes(fn), Has.Length.EqualTo(2));
      Assert.That(observed.Parent, Is.Not.Null);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Pack_GivenUnknownIntermediateReadOffset_ThenLeavesWritesSeparate() {
    var fn = new IrFunction("f", IrType.Void, [new IrArgument(IrType.I32, 0)]);
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var buffer = builder.Block!.Append(new IrAlloca(IrType.I8) { Count = 8 });
    Write(builder, buffer, 0, 1);
    builder.Load(IrType.I8, builder.Gep(buffer, fn.Parameters[0]));
    Write(builder, buffer, 1, 2);
    builder.Ret();

    Assert.That(PrivateByteStorePacking.Run(fn,
      new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Pack_GivenPartiallyOverlappingIntermediateWord_ThenDoesNotChangeStoreOrder() {
    var (fn, builder, buffer) = Create();
    Write(builder, buffer, 0, 1);
    builder.Store(new IrConstantInt(IrType.I16, 0xABCD),
      builder.Gep(buffer, new IrConstantInt(IrType.I32, 0)));
    Write(builder, buffer, 1, 2);
    builder.Ret();

    Assert.Multiple(() => {
      Assert.That(PrivateByteStorePacking.Run(fn,
        new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.Zero);
      Assert.That(Writes(fn).Select(store => store.Value.Type.Bits),
        Is.EqualTo(new[] { 8, 16, 8 }));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Pack_GivenCallOrEscapedBuffer_ThenLeavesStoresSeparate() {
    var (fn, builder, buffer) = Create();
    var opaque = new IrFunction("opaque", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
    Write(builder, buffer, 0, 1);
    builder.Call(IrType.Void, opaque, buffer);
    Write(builder, buffer, 1, 2);
    builder.Ret();

    Assert.That(PrivateByteStorePacking.Run(fn,
      new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.Zero);
    Assert.That(Writes(fn), Has.Length.EqualTo(2));
  }

  [Test]
  public void Pack_GivenAbsoluteSegmentArray_ThenNeverAssumesItIsPrivateRam() {
    var fn = new IrFunction("f", IrType.Void);
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var pinned = builder.FarPtr(new IrConstantInt(IrType.I16, unchecked((short)0xB800)),
      new IrConstantInt(IrType.I16, 0));
    builder.Store(new IrConstantInt(IrType.I8, 1), pinned);
    var next = builder.FarPtr(new IrConstantInt(IrType.I16, unchecked((short)0xB800)),
      new IrConstantInt(IrType.I16, 1));
    builder.Store(new IrConstantInt(IrType.I8, 2), next);
    builder.Ret();

    Assert.Multiple(() => {
      Assert.That(PrivateByteStorePacking.Run(fn,
        new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.Zero);
      Assert.That(Writes(fn).Select(store => store.Value.Type.Bits), Is.EqualTo(new[] { 8, 8 }));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Pack_GivenPartialObjectBoundary_ThenDoesNotWriteOutsideTheBuffer() {
    var (fn, builder, buffer) = Create(3);
    Write(builder, buffer, 1, 0xAA);
    Write(builder, buffer, 2, 0xBB);
    builder.Ret();

    Assert.That(PrivateByteStorePacking.Run(fn,
      new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.EqualTo(1));
    Assert.That(Writes(fn).Single().Value.Type.Bits, Is.EqualTo(16));
    Assert.That(((IrConstantInt)Writes(fn).Single().Value).ZeroExtended, Is.EqualTo(0xBBAAu));
  }

  [TestCase(CpuTier.I8086, 0)]
  [TestCase(CpuTier.I80386, 1)]
  public void Pack_GivenAdjacentWordCells_ThenUsesOnlySupportedStoreWidth(CpuTier cpu, int packets) {
    var (fn, builder, buffer) = Create();
    builder.Store(new IrConstantInt(IrType.I16, -2), buffer);
    builder.Store(new IrConstantInt(IrType.U16, 0xABCD),
      builder.Gep(buffer, new IrConstantInt(IrType.I32, 2)));
    builder.Ret();

    Assert.That(PrivateByteStorePacking.Run(fn, new TargetCost(cpu, CostObjective.Balanced)),
      Is.EqualTo(packets));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    if (packets == 0) {
      Assert.That(Writes(fn), Has.Length.EqualTo(2));
      return;
    }
    var packet = Writes(fn).Single();
    Assert.That(packet.Value.Type.Bits, Is.EqualTo(32));
    Assert.That(((IrConstantInt)packet.Value).ZeroExtended, Is.EqualTo(0xABCDFFFEu));
  }

  [TestCase(8, 86, CpuTier.I8086, MRegSize.Word)]
  [TestCase(16, 386, CpuTier.I80386, MRegSize.Dword)]
  public void Select_GivenComputedAdjacentCells_ThenEmitsOneRegisterStore(
      int bits, int level, CpuTier cpu, MRegSize size) {
    var type = bits == 8 ? IrType.I8 : IrType.I16;
    var fn = new IrFunction("f", IrType.Void, [new IrArgument(type, 0), new IrArgument(type, 1)]);
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var buffer = builder.Block!.Append(new IrAlloca(IrType.I8) { Count = 4 });
    builder.Store(fn.Parameters[1], builder.Gep(buffer, new IrConstantInt(IrType.I32, bits / 8)));
    builder.Store(fn.Parameters[0], buffer);
    builder.Ret();

    Assert.That(PrivateByteStorePacking.Run(fn, new TargetCost(cpu, CostObjective.Balanced)),
      Is.EqualTo(1));
    Assert.That(Writes(fn).Single().Value.Type.Bits, Is.EqualTo(bits * 2));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var machine = InstructionSelector.TrySelect(fn, out var decline,
      new SelectionTarget(Optimize: true, CpuLevel: level));
    Assert.That(machine, Is.Not.Null, decline);
    Assert.That(machine!.AllInstructions.Count(instr => instr.Opcode == MOpcode.Mov
      && instr.Operands is [MOperand.Memory mem, MOperand.Register reg]
      && mem.Size == size && reg.Reg.Size == size), Is.EqualTo(1));
    Assert.That(machine.AllInstructions.Count(instr => instr.Effect.WritesMemory), Is.EqualTo(1));
  }

  [Test]
  public void Pack_GivenOpaqueCallBetweenWordStores_ThenPreservesTheIndividualStores() {
    var (fn, builder, buffer) = Create();
    builder.Store(new IrConstantInt(IrType.I16, 1), buffer);
    builder.Call(IrType.Void, new IrFunction("opaque", IrType.Void));
    builder.Store(new IrConstantInt(IrType.I16, 2),
      builder.Gep(buffer, new IrConstantInt(IrType.I32, 2)));
    builder.Ret();

    Assert.That(PrivateByteStorePacking.Run(fn,
      new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.Zero);
    Assert.That(Writes(fn), Has.Length.EqualTo(2));
  }

  [TestCase(1)]
  [TestCase(3)]
  [TestCase(7)]
  public void Pack_GivenOverlappingGappedOrOutOfBoundsWords_ThenDoesNotWiden(int offset) {
    var (fn, builder, buffer) = Create();
    builder.Store(new IrConstantInt(IrType.I16, 1), buffer);
    builder.Store(new IrConstantInt(IrType.I16, 2),
      builder.Gep(buffer, new IrConstantInt(IrType.I32, offset)));
    builder.Ret();

    Assert.That(PrivateByteStorePacking.Run(fn,
      new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.Zero);
    Assert.That(Writes(fn), Has.Length.EqualTo(2));
  }

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Execute_GivenAdjacentRecordFields_ThenPreservesTheirRawValues(Dialect dialect, bool optimize) {
    const string source = """
      $CPU 80386
      TYPE Pair
        Lo AS INTEGER
        Hi AS INTEGER
      END TYPE
      DIM p AS Pair
      p.Lo = -2 : p.Hi = 12345
      PRINT p.Lo; p.Hi
      END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "PAIR.BAS", dialect),
      "PAIR.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendDeclines, Is.Empty);
    Assert.That(Cpu8086.Run(image).Output.Trim(), Is.EqualTo("-2  12345"));
  }

  [Test]
  public void Select_GivenComputedHighWordAndZeroLowWord_ThenKeepsTheAccumulatorDependency() {
    var fn = new IrFunction("f", IrType.Void, [new IrArgument(IrType.I16, 0)]);
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var buffer = builder.Block!.Append(new IrAlloca(IrType.I8) { Count = 4 });
    builder.Store(new IrConstantInt(IrType.I16, 0), buffer);
    builder.Store(fn.Parameters[0], builder.Gep(buffer, new IrConstantInt(IrType.I32, 2)));
    builder.Ret();
    Assert.That(PrivateByteStorePacking.Run(fn,
      new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.EqualTo(1));
    var machine = InstructionSelector.TrySelect(fn, out var decline,
      new SelectionTarget(Optimize: true, CpuLevel: 386));
    Assert.That(machine, Is.Not.Null, decline);
    var low = machine!.AllInstructions.Single(instr => instr.Opcode == MOpcode.Mov
      && instr.Operands is [
        MOperand.Register { Reg: { IsVirtual: false, Size: MRegSize.Word } },
        MOperand.Immediate { Value: 0 }
      ]);
    Assert.That(low.Effect.ReadRegs, Does.Contain(0), "the low-half write preserves the high half");
  }

  [TestCase(0, 0xABCD)]
  [TestCase(0xFFFE, 0x8001)]
  public void Execute_GivenComputedWordPacket_ThenReturnsBothOriginalBitPatterns(int low, int high) {
    var fn = new IrFunction("f", IrType.U32, [new IrArgument(IrType.I16, 0), new IrArgument(IrType.I16, 1)]);
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var buffer = builder.Block!.Append(new IrAlloca(IrType.I8) { Count = 4 });
    builder.Store(fn.Parameters[1], builder.Gep(buffer, new IrConstantInt(IrType.I32, 2)));
    builder.Store(fn.Parameters[0], buffer);
    builder.Ret(builder.Load(IrType.U32, buffer));
    Assert.That(PrivateByteStorePacking.Run(fn,
      new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.EqualTo(1));
    Assert.That(IrMachinePipeline.TryLowerFunction(fn, new SelectionTarget(Optimize: true, CpuLevel: 386),
      out var machine, out var error), Is.True, error);
    Assert.That(X86CallAbi.TryDefinitionStackLayout(fn, out var layout, out error), Is.True, error);

    var asm = new Assembler();
    var entry = asm.DefineLabel("f");
    var fail = asm.DefineLabel("fail");
    asm.Mov(Reg.SP, (Imm)0x4000);
    asm.Mov(Reg.AX, (Imm)unchecked((short)low));
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, (Imm)unchecked((short)high));
    asm.Push(Reg.AX);
    asm.Call(entry);
    asm.Cmp(Reg.AX, (Imm)unchecked((short)low));
    asm.J(Condition.NotEqual, fail);
    asm.Cmp(Reg.DX, (Imm)unchecked((short)high));
    asm.J(Condition.NotEqual, fail);
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);
    asm.MarkLabel(entry);
    MachineEmitter.EmitFunction(asm, machine!.Function, machine.Allocation,
      layout.ParameterOffsets, layout.ParameterBytes, _ => entry, allowFrameElision: true);
    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero);
  }
}
