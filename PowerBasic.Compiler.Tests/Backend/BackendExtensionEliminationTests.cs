using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendExtensionEliminationTests {

  [TestCase(IrCastOp.ZExt, MOpcode.Movzx)]
  [TestCase(IrCastOp.SExt, MOpcode.Movsx)]
  public void TrySelect_Given386ByteWidening_ThenOneExtendingMoveIsSelected(
      IrCastOp extension, MOpcode opcode) {
    var x = new IrArgument(IrType.I8, 0);
    var fn = new IrFunction("f", IrType.I16, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    b.Ret(b.Cast(extension, x, IrType.I16));

    var machine = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: true, CpuLevel: 386));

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
  public void TrySelect_GivenKnownWordSign_ThenUpperWordIsImmediate(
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
    Assert.That(instructions.Any(i => i.Opcode == MOpcode.Mov
      && i.Operands is [_, MOperand.Immediate { Value: var immediate }] && immediate == highWord), Is.True);
  }
}
