using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

public sealed partial class InstructionSelector {

  /// <summary>O0108: the arm cost is the larger of the two straight-line move sequences.</summary>
  private bool PreferBranchlessSelect(IrSelect select, MOperand whenTrue, MOperand whenFalse,
      MOperand? trueHigh = null, MOperand? falseHigh = null) {
    if (!this._target.Optimize || this._target.OptimizeSize || !this._target.Cpu386OrLater
        || select.Type is not { IsInteger: true, Bits: 16 or 32 }
        || (trueHigh is not null && !this._target.Cpu686OrLater))
      return false;
    static int MoveBytes(MOperand? operand) => operand switch {
      null => 0,
      MOperand.Register => 2,
      MOperand.Immediate => 3,
      _ => 4,
    };
    var armBytes = Math.Max(MoveBytes(whenTrue) + MoveBytes(trueHigh),
      MoveBytes(whenFalse) + MoveBytes(falseHigh));
    // IrSelect's arms already exist as SSA values; this does not move source-level effects.
    return this._cost?.PreferBranchless(armBytes, sideEffectFree: true) == true;
  }

  /// <summary>Choose one word on the current flags. On P6 the flags survive for a second word.</summary>
  private void EmitBranchlessSelect(Condition condition, MOperand.Register destination,
      MOperand whenTrue, MOperand whenFalse) {
    if (this._target.Cpu686OrLater) {
      // CMOV has no immediate form. Stage the true arm before defining the destination;
      // both MOVs preserve the comparison flags, including when a second word follows.
      if (whenTrue is not MOperand.Register source) {
        source = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [source, whenTrue], MovEffect(source, whenTrue)));
      }
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, whenFalse],
        MovEffect(destination, whenFalse)));
      this._current.Instructions.Add(new MInstr(MOpcode.Cmovcc, [destination, source],
        new MInstrEffect([0], [0, 1], ReadsFlags: true, WritesFlags: false,
          ReadsMemory: false, WritesMemory: false), condition));
      return;
    }

    var mask = this.EmitSelectMask(condition);
    if (whenTrue is MOperand.Immediate t && whenFalse is MOperand.Immediate f) {
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, mask], MovEffect(destination, mask)));
      var delta = new MOperand.Immediate(unchecked((short)(t.Value ^ f.Value)));
      this.EmitSelectAlu(MOpcode.And, destination, delta);
    } else {
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, whenTrue],
        MovEffect(destination, whenTrue)));
      this.EmitSelectAlu(MOpcode.Xor, destination, whenFalse);
      this.EmitSelectAlu(MOpcode.And, destination, mask);
    }
    this.EmitSelectAlu(MOpcode.Xor, destination, whenFalse);
  }

  private MOperand.Register EmitSelectMask(Condition condition) {
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX));
    this._current.Instructions.Add(new MInstr(MOpcode.SetccMask, [ax],
      new MInstrEffect([0], [], ReadsFlags: true, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false), condition, clobbers: [Reg.AX]));
    var mask = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [mask, ax], MovEffect(mask, ax)));
    return mask;
  }

  private void EmitSelectAlu(MOpcode opcode, MOperand.Register destination, MOperand source)
    => this._current.Instructions.Add(new MInstr(opcode, [destination, source],
      PairEffect(source, readsFlags: false, writesFlags: true)));
}
