using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

public sealed partial class InstructionSelector {

  /// <summary>
  /// <c>rt_unwind_link(record, entries...)</c>: links the record of what this frame owns (#984). Where
  /// its cells lie is the frame layout's to say, so they go into a static table as BP offsets, behind the
  /// function that releases each, instead of being stored into the record one by one (#1009).
  /// </summary>
  private bool SelectUnwindLink(IrCall call) {
    if (this.FrameCell(call.GetOperand(1)) is not { } record)
      return this.Decline("unwind record: not a frame cell");
    var table = new List<MOperand> { new MOperand.Register(MReg.Physical_(Reg.AX)) };
    for (var index = 2; index <= call.ArgCount; ++index) {
      MOperand? entry = call.GetOperand(index) is IrFunction release ? new MOperand.LabelRef(release.Name) : this.FrameCell(call.GetOperand(index));
      if (entry is null)
        return this.Decline("unwind record: an owned cell is not on the frame");
      table.Add(entry);
    }

    var address = new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: false);
    this._current.Instructions.Add(new MInstr(MOpcode.Lea,
      [new MOperand.Register(MReg.Physical_(Reg.BX)), record], address));
    this._current.Instructions.Add(new MInstr(MOpcode.LeaFrameTable, table, address));
    this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("rt_unwind_push")],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true, ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: [Reg.AX, Reg.BX]));
    return true;
  }

  /// <summary>The first cell of an alloca: its last slot, the lowest address of the block.</summary>
  private MOperand.StackSlot? FrameCell(IrValue value)
    => value is IrAlloca alloca && this._slots.TryGetValue(alloca, out var slot)
      ? new MOperand.StackSlot(slot + (int)alloca.Count - 1, MRegSize.Word)
      : null;
}
