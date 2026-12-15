using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Backend.Targets;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class LeafRegisterSaveElisionTests {

  private static IrMachineFunction Lower(bool optimize, bool liveSlot = false, bool parameter = false,
      IrCallConvention convention = IrCallConvention.Basic) {
    var argument = new IrArgument(IrType.I16, 0);
    var source = new IrFunction("leaf", IrType.I16, parameter ? [argument] : []) { Convention = convention };
    var entry = source.CreateBlock("entry");
    var local = entry.Append(new IrAlloca(IrType.I16));
    IrValue result = liveSlot ? entry.Append(new IrLoad(IrType.I16, local))
      : parameter ? argument : new IrConstantInt(IrType.I16, 42);
    entry.Append(new IrRet(result));
    Assert.That(FrameElision.IsCandidate(source), Is.False, "O0070 cannot prove the surviving IR alloca");
    Assert.That(IrMachinePipeline.TryLowerFunction(source, new SelectionTarget(Optimize: optimize),
      out var product, out var error), Is.True, error);
    return product!;
  }

  private static void Emit(Assembler asm, IrMachineFunction product, int[] offsets, int cleanup,
      Func<string, Label?>? resolveCallee = null)
    => X86ProductionEmitter.EmitFunction(asm, product, offsets, cleanup, resolveCallee, null,
      allowFrameElision: false);

  [TestCase(true)]
  [TestCase(false)]
  public void Emit_GivenUnusedFrameSlot_WhenLeaf_ThenOnlyOptimizedBodyOmitsBp(bool optimize) {
    var product = Lower(optimize);
    Assert.That(product.Function.StackSlots, Is.Not.Empty);
    Assert.That(product.Function.AllInstructions.SelectMany(i => i.Operands).OfType<MOperand.StackSlot>(), Is.Empty);
    var asm = new Assembler();

    Emit(asm, product, [], 0);

    var bytes = asm.ToArray();
    Assert.That(bytes[0] == 0x55, Is.EqualTo(!optimize), "PUSH BP must disappear only with optimization");
    Assert.That(bytes[^1], Is.EqualTo(0xC3), "near RET");
    if (optimize)
      Assert.That(bytes, Does.Not.Contain((byte)0x5D), "no POP BP");
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Emit_GivenTwoResultRegisters_ThenOnlyOptimizedLeafOmitsBp(bool optimize) {
    var source = new IrFunction("wideLeaf", IrType.I32, []);
    var entry = source.CreateBlock("entry");
    entry.Append(new IrAlloca(IrType.I16));
    entry.Append(new IrRet(new IrConstantInt(IrType.I32, 0x12345678)));
    Assert.That(FrameElision.IsCandidate(source), Is.False);
    Assert.That(IrMachinePipeline.TryLowerFunction(source, new SelectionTarget(Optimize: optimize),
      out var product, out var error), Is.True, error);
    var ret = product!.Function.AllInstructions.Single(i => i.Opcode == MOpcode.Ret);
    Assert.That(ret.Operands, Has.Count.EqualTo(2), "DX:AX are liveness operands, not a tail transfer");
    var asm = new Assembler();

    Emit(asm, product, [], 0);

    var bytes = asm.ToArray();
    Assert.That(bytes[0] == 0x55, Is.EqualTo(!optimize));
    Assert.That(bytes[^1], Is.EqualTo(0xC3));
  }

  [Test]
  public void Emit_GivenTailTransferWithoutStackArguments_ThenKeepsBp() {
    var product = Lower(true);
    var instructions = product.Function.Blocks[0].Instructions;
    Assert.That(instructions[^1].Opcode, Is.EqualTo(MOpcode.Ret));
    instructions[^1] = new MInstr(MOpcode.Ret,
      [new MOperand.LabelRef("callee"), new MOperand.Immediate(0)], MInstrEffect.None);
    var asm = new Assembler();
    var callee = asm.DefineLabel("callee");

    Emit(asm, product, [], 0, _ => callee);
    asm.MarkLabel(callee);
    asm.Ret();

    Assert.That(asm.ToArray()[0], Is.EqualTo(0x55));
  }

  [TestCase(true, false, false)]
  [TestCase(false, false, false)]
  [TestCase(true, true, false)]
  [TestCase(false, true, false)]
  [TestCase(true, true, true)]
  [TestCase(false, true, true)]
  public void Execute_GivenLeafAndSentinelCallerFrame_ThenResultAndStackSurvive(bool optimize, bool parameter,
      bool registerParameter) {
    var product = Lower(optimize, parameter: parameter,
      convention: registerParameter ? IrCallConvention.Fastcall : IrCallConvention.Basic);
    Assert.That(X86CallAbi.TryDefinitionStackLayout(product.Source, out var layout, out var error), Is.True, error);
    var asm = new Assembler();
    var leaf = asm.DefineLabel("leaf");
    var fail = asm.DefineLabel("fail");
    asm.Mov(Reg.SP, (Imm)0x4000);
    asm.Mov(Reg.BP, (Imm)0x1234);
    if (parameter) {
      asm.Mov(Reg.AX, (Imm)42);
      if (!registerParameter)
        asm.Push(Reg.AX);
    }
    asm.Call(leaf);
    asm.Cmp(Reg.AX, (Imm)42);
    asm.J(Condition.NotEqual, fail);
    asm.Cmp(Reg.SP, (Imm)0x4000);
    asm.J(Condition.NotEqual, fail);
    asm.Cmp(Reg.BP, (Imm)0x1234);
    asm.J(Condition.NotEqual, fail);
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);
    asm.MarkLabel(leaf);
    X86ProductionEmitter.EmitFunction(asm, product, layout.ParameterOffsets, layout.ParameterBytes,
      null, null, allowFrameElision: false, registerSpills: layout.Spills);

    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero);
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Emit_GivenRegisterArgument_ThenOnlyOptimizedLeafOmitsBpStaging(bool optimize) {
    var product = Lower(optimize, parameter: true, convention: IrCallConvention.Fastcall);
    Assert.That(X86CallAbi.TryDefinitionStackLayout(product.Source, out var layout, out var error), Is.True, error);
    var asm = new Assembler();

    X86ProductionEmitter.EmitFunction(asm, product, layout.ParameterOffsets, layout.ParameterBytes,
      null, null, allowFrameElision: false, registerSpills: layout.Spills);

    var bytes = asm.ToArray();
    Assert.That(bytes[0] == 0x55, Is.EqualTo(!optimize));
    Assert.That(bytes[^1], Is.EqualTo(0xC3), "the register argument occupies no caller stack bytes");
  }

  [TestCase(true, false)]
  [TestCase(false, true)]
  public void Emit_GivenOpaqueSourceState_ThenKeepsBp(bool handler, bool inlineAsm) {
    var product = Lower(true);
    product.Source.HasErrorHandler = handler;
    product.Source.HasInlineAsm = inlineAsm;
    var asm = new Assembler();

    Emit(asm, product, [], 0);

    Assert.That(asm.ToArray()[0], Is.EqualTo(0x55));
  }

  [Test]
  public void Emit_GivenLiveFrameSlot_ThenKeepsBp() {
    var asm = new Assembler();
    Emit(asm, Lower(true, liveSlot: true), [], 0);

    Assert.That(asm.ToArray()[0], Is.EqualTo(0x55));
  }

  [TestCase(Reg.BP)]
  [TestCase(Reg.EBP)]
  [TestCase(Reg.SP)]
  [TestCase(Reg.ESP)]
  public void Emit_GivenPhysicalStackRegisterClobber_ThenKeepsBp(Reg clobber) {
    var product = Lower(true);
    product.Function.Blocks[0].Instructions.Insert(0, new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(Reg.SI)), new MOperand.Immediate(7)],
      new MInstrEffect([0], [], false, false, false, false), clobbers: [clobber]));
    var asm = new Assembler();
    Emit(asm, product, [], 0);

    Assert.That(asm.ToArray()[0], Is.EqualTo(0x55));
  }

  [TestCase(Reg.SI)]
  [TestCase(Reg.DI)]
  public void Emit_GivenCallerSavedIndexRegisterWrite_ThenDoesNotInventASave(Reg index) {
    var product = Lower(true);
    product.Function.Blocks[0].Instructions.Insert(0, new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(index)), new MOperand.Immediate(7)],
      new MInstrEffect([0], [], false, false, false, false)));
    var asm = new Assembler();
    Emit(asm, product, [], 0);

    var bytes = asm.ToArray();
    Assert.Multiple(() => {
      Assert.That(bytes[0], Is.Not.EqualTo(0x55));
      Assert.That(bytes, Does.Not.Contain((byte)(0x50 + index.Index())));
      Assert.That(bytes, Does.Not.Contain((byte)(0x58 + index.Index())));
    });
  }

  [TestCase(Reg.BP)]
  [TestCase(Reg.SP)]
  public void Emit_GivenExplicitStackRegisterRead_ThenKeepsBp(Reg register) {
    var product = Lower(true);
    product.Function.Blocks[0].Instructions.Insert(0, new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(Reg.SI)), new MOperand.Register(MReg.Physical_(register))],
      new MInstrEffect([0], [1], false, false, false, false)));
    var asm = new Assembler();
    Emit(asm, product, [], 0);

    Assert.That(asm.ToArray()[0], Is.EqualTo(0x55));
  }

  [Test]
  public void Emit_GivenBpRelativeAddress_ThenKeepsBp() {
    var product = Lower(true);
    product.Function.Blocks[0].Instructions.Insert(0, new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(Reg.SI)),
        new MOperand.Memory(MReg.Physical_(Reg.BP), null, 1, 4, MRegSize.Word)],
      new MInstrEffect([0], [], false, false, true, false)));
    var asm = new Assembler();
    Emit(asm, product, [], 0);

    Assert.That(asm.ToArray()[0], Is.EqualTo(0x55));
  }

  [Test]
  public void Emit_GivenCallInSelectedBody_ThenKeepsOrdinaryFrame() {
    var product = Lower(true);
    var asm = new Assembler();
    var callee = asm.DefineLabel("callee");
    product.Function.Blocks[0].Instructions.Insert(0,
      new MInstr(MOpcode.Call, [new MOperand.LabelRef("callee")], MInstrEffect.None));
    Emit(asm, product, [], 0, _ => callee);
    asm.MarkLabel(callee);
    asm.Ret();

    Assert.That(asm.ToArray()[0], Is.EqualTo(0x55));
  }
}
