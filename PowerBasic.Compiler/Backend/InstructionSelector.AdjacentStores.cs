using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

public sealed partial class InstructionSelector {

  private readonly Dictionary<IrStore, IrValue[]> _packedStores = new(ReferenceEqualityComparer.Instance);

  private void CollectPackedStore(IrStore store) {
    var width = store.Value.Type.Bits;
    if (width != 16 && (width != 32 || !this._target.Cpu386OrLater))
      return;
    foreach (var cellBits in new[] { 8, 16 }) {
      if (cellBits >= width)
        continue;
      var pieces = new IrValue[width / cellBits];
      var absorbed = new List<IrInstruction>();
      if (!TryUnpackStore(store.Value, store.Parent, cellBits, pieces, pieces.Length - 1, absorbed))
        continue;
      this._packedStores.Add(store, pieces);
      this._consumed.UnionWith(absorbed);
      return;
    }
  }

  private static bool TryUnpackStore(IrValue value, IrBasicBlock? block, int cellBits,
      IrValue[] pieces, int index, List<IrInstruction> absorbed) {
    if (value is not IrInstruction { Users.Count: 1 } instruction || instruction.Parent != block)
      return false;
    if (index == 0) {
      if (instruction is not IrCast { Op: IrCastOp.ZExt } first || first.Value.Type.Bits != cellBits)
        return false;
      pieces[0] = first.Value;
      absorbed.Add(first);
      return true;
    }
    if (instruction is not IrBinary { Op: IrBinaryOp.Or,
          Rhs: IrBinary { Op: IrBinaryOp.Shl, Users.Count: 1,
            Lhs: IrCast { Op: IrCastOp.ZExt, Users.Count: 1 } piece,
            Rhs: IrConstantInt shift } shifted } combine
        || shifted.Parent != block || piece.Parent != block
        || shift.Value != index * cellBits || piece.Value.Type.Bits != cellBits)
      return false;
    pieces[index] = piece.Value;
    absorbed.AddRange([combine, shifted, piece]);
    return TryUnpackStore(combine.Lhs, block, cellBits, pieces, index - 1, absorbed);
  }

  private bool SelectPackedStore(IrStore store, IrValue[] pieces) {
    var size = RegSize(store.Value.Type);
    if (this.PointerMemory(store.Pointer, size) is not { } target)
      return false;
    var sources = new MOperand[pieces.Length];
    for (var i = 0; i < pieces.Length; ++i)
      if (!this.TryOperand(pieces[i], out sources[i]))
        return false;

    var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
    var al = new MOperand.Register(MReg.Physical_(Reg.AL, MRegSize.Byte));
    var ah = new MOperand.Register(MReg.Physical_(Reg.AH, MRegSize.Byte));
    var eax = new MOperand.Register(MReg.Physical_(Reg.EAX, MRegSize.Dword));
    if (size == MRegSize.Dword) {
      if (pieces.Length == 2)
        this.WritePackedPiece(ax, sources[1], preserve: false);
      else {
        this.WritePackedPiece(ah, sources[3], preserve: false);
        this.WritePackedPiece(al, sources[2], preserve: true);
      }
      this._current.Instructions.Add(new MInstr(MOpcode.Shl, [eax, new MOperand.Immediate(16)],
        new MInstrEffect([0], [0], false, true, false, false)));
    }
    if (pieces[0].Type.Bits == 16)
      this.WritePackedPiece(ax, sources[0], preserve: true);
    else {
      this.WritePackedPiece(ah, sources[1], preserve: size == MRegSize.Dword);
      this.WritePackedPiece(al, sources[0], preserve: true);
    }
    var packed = size == MRegSize.Dword ? eax : ax;
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [target, packed],
      new MInstrEffect([], [1], false, false, false, true)));
    return true;
  }

  private void WritePackedPiece(MOperand.Register destination, MOperand source, bool preserve) {
    // Partial writes carry the previously assembled bits. Describe that dependency explicitly
    // so scheduling and allocation cannot treat the accumulator as dead between the moves.
    IReadOnlyList<int> reads = source is MOperand.Register
      ? preserve ? [0, 1] : [1]
      : preserve ? [0] : [];
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, source],
      new MInstrEffect([0], reads, false, false, source.IsMemoryAccess(), false)));
  }
}
