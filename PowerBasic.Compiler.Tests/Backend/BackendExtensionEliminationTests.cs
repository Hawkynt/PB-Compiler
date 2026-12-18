using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendExtensionEliminationTests {

  [TestCase(IrCastOp.ZExt, MOpcode.Movzx)]
  [TestCase(IrCastOp.SExt, MOpcode.Movsx)]
  public void TrySelect_GivenPentiumSpeedByteWidening_ThenOneExtendingMoveIsSelected(
      IrCastOp extension, MOpcode opcode) {
    var x = new IrArgument(IrType.I8, 0);
    var fn = new IrFunction("f", IrType.I16, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    b.Ret(b.Cast(extension, x, IrType.I16));

    // O0091's cost decision admits the extending move on Pentium-or-later SPEED targets.
    var machine = InstructionSelector.TrySelect(fn,
      new SelectionTarget(Optimize: true, OptimizeSpeed: true, CpuLevel: 586));

    Assert.That(machine, Is.Not.Null);
    Assert.That(machine!.AllInstructions.Select(i => i.Opcode), Does.Contain(opcode));
    Assert.That(machine.AllInstructions.Select(i => i.Opcode), Does.Not.Contain(MOpcode.Cbw));
  }

  [TestCase(86, true)]
  [TestCase(386, false)]
  public void TrySelect_GivenBaselineOrOptimizerOff_ThenLegacyExtensionRemains(int cpu, bool optimize) {
    var x = new IrArgument(IrType.I8, 0);
    var fn = new IrFunction("f", IrType.I16, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    b.Ret(b.SExt(x, IrType.I16));

    var machine = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: optimize, CpuLevel: cpu));

    Assert.That(machine, Is.Not.Null);
    Assert.That(machine!.AllInstructions.Select(i => i.Opcode), Does.Contain(MOpcode.Cbw));
  }

  [TestCase(IrBinaryOp.And, 32767L, 0L)]
  [TestCase(IrBinaryOp.Or, -32768L, 65535L)]
  public void TrySelect_GivenKnownWordSign_ThenUpperWordIsConstant(
      IrBinaryOp operation, long mask, long highWord) {
    var x = new IrArgument(IrType.I16, 0);
    var fn = new IrFunction("f", IrType.I32, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var value = b.Binary(operation, x, new IrConstantInt(IrType.I16, mask));
    b.Ret(b.SExt(value, IrType.I32));

    var machine = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: true));

    Assert.That(machine, Is.Not.Null);
    var instructions = machine!.AllInstructions.ToArray();
    Assert.That(instructions.Select(i => i.Opcode), Does.Not.Contain(MOpcode.Sar));
    Assert.That(instructions.Select(i => i.Opcode), Does.Not.Contain(MOpcode.Sbb));
    Assert.That(instructions.Select(i => i.Opcode), Does.Not.Contain(MOpcode.Cwd));

    // Copy folding places the constant directly in the return register DX. The zero idiom
    // may then replace MOV DX,0 with XOR DX,DX when the flags are dead.
    var dx = new MOperand.Register(MReg.Physical_(Reg.DX, MRegSize.Word));
    var definition = instructions.Last(i => i.Effect.WrittenRegs.Contains(0)
      && i.Operands.Count > 0 && Equals(i.Operands[0], dx));
    var isConstant = definition.Opcode == MOpcode.Mov
      && definition.Operands is [_, MOperand.Immediate { Value: var immediate }] && immediate == highWord;
    var isZeroIdiom = highWord == 0 && definition.Opcode == MOpcode.Xor
      && definition.Operands is [_, MOperand.Register source] && source.Equals(dx);
    Assert.That(isConstant || isZeroIdiom, Is.True, "DX must be defined by the proven high word");
  }
}
