using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

public sealed partial class InstructionSelector {

  private readonly Dictionary<IrBinary, IrValue> _byteSwaps = new(ReferenceEqualityComparer.Instance);

  /// <summary>Recognizes an exact four-byte permutation before selecting any of its constituents.</summary>
  private void CollectByteSwapIdioms(IrFunction function) {
    if (!this._target.Optimize || !this._target.Cpu486OrLater)
      return;

    foreach (var block in function.Blocks)
      foreach (var root in block.Instructions.OfType<IrBinary>()) {
        if (root.Op != IrBinaryOp.Or || !IsWide(root.Type) || this._consumed.Contains(root))
          continue;
        var absorbed = new List<IrBinary>();
        IrValue? source = null;
        var covered = 0u;
        if (!MatchByteSwapTree(root, root, absorbed, ref source, ref covered, 0)
            || covered != uint.MaxValue || source is null
            || absorbed.Any(i => this._consumed.Contains(i) || this._byteSwaps.ContainsKey(i)))
          continue;
        this._byteSwaps.Add(root, source);
        this._consumed.UnionWith(absorbed);
      }
  }

  /// <summary>
  /// Each OR leaf must account for exactly one output byte. The masks are tracked at the output
  /// of the shift, so masking before or after it is equivalent, including the two naturally
  /// truncated outer bytes. No intervening loads or other impure instructions are absorbed.
  /// </summary>
  private static bool MatchByteSwapTree(IrValue value, IrBinary root, List<IrBinary> absorbed,
      ref IrValue? source, ref uint covered, int depth) {
    if (depth > 4)
      return false;
    if (value is IrBinary { Op: IrBinaryOp.Or } union) {
      if (!ReferenceEquals(union, root) && !CanAbsorbByteSwap(union, root))
        return false;
      if (!ReferenceEquals(union, root))
        absorbed.Add(union);
      return MatchByteSwapTree(union.Lhs, root, absorbed, ref source, ref covered, depth + 1)
        && MatchByteSwapTree(union.Rhs, root, absorbed, ref source, ref covered, depth + 1);
    }
    if (!MatchByteSwapTerm(value, root, absorbed, out var input, out var mask)
        || (covered & mask) != 0 || (source is not null && !ReferenceEquals(source, input)))
      return false;
    source = input;
    covered |= mask;
    return true;
  }

  private static bool MatchByteSwapTerm(IrValue value, IrBinary root, List<IrBinary> absorbed,
      out IrValue input, out uint outputMask) {
    input = null!;
    outputMask = 0;
    var after = uint.MaxValue;
    if (TryByteSwapMask(value, root, out var masked, out var mask, absorbed)) {
      value = masked;
      after = mask;
    }
    if (value is not IrBinary { Op: IrBinaryOp.Shl or IrBinaryOp.LShr } shift
        || !CanAbsorbByteSwap(shift, root)
        || WideShiftCount(shift.Rhs) is not (8 or 24))
      return false;
    var count = (int)WideShiftCount(shift.Rhs)!.Value;
    var left = shift.Op == IrBinaryOp.Shl;
    var before = uint.MaxValue;
    input = shift.Lhs;
    if (TryByteSwapMask(input, root, out masked, out mask, absorbed)) {
      input = masked;
      before = mask;
    }
    if (!IsWide(input.Type))
      return false;

    outputMask = (left ? before << count : before >> count) & after;
    var expected = (left, count) switch {
      (true, 24) => 0xFF000000u,
      (true, 8) => 0x00FF0000u,
      (false, 8) => 0x0000FF00u,
      _ => 0x000000FFu,
    };
    if (outputMask != expected)
      return false;
    absorbed.Add(shift);
    return true;
  }

  private static bool TryByteSwapMask(IrValue value, IrBinary root, out IrValue input,
      out uint mask, List<IrBinary> absorbed) {
    input = null!;
    mask = 0;
    if (value is not IrBinary { Op: IrBinaryOp.And } and || !CanAbsorbByteSwap(and, root))
      return false;
    if (and.Rhs is IrConstantInt rhs) {
      input = and.Lhs;
      mask = unchecked((uint)rhs.Value);
    } else if (and.Lhs is IrConstantInt lhs) {
      input = and.Rhs;
      mask = unchecked((uint)lhs.Value);
    } else
      return false;
    absorbed.Add(and);
    return true;
  }

  private static bool CanAbsorbByteSwap(IrBinary instruction, IrBinary root)
    => IsWide(instruction.Type) && instruction.Users.Count == 1
      && ReferenceEquals(instruction.Parent, root.Parent);

  private bool SelectByteSwap(IrBinary result, IrValue source) {
    var effect = new MInstrEffect([0], [0], false, false, false, false);
    if (this.TryNativeDwordOperand(source, out var native)) {
      var register = this.FreshVreg(result.Type);
      this._vregs[result] = register;
      var destination = new MOperand.Register(register);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, native], MovEffect(destination, native)));
      this._current.Instructions.Add(new MInstr(MOpcode.Bswap, [destination], effect));
      return true;
    }

    // The SIZE objective and values that still live in two words use the existing frame-cell bridge.
    // EAX is pinned only between the load and store; the public word-pair ABI remains unchanged.
    if (!this.TryOperandPair(source, out var low, out var high))
      return false;
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(4);
    var lowCell = new MOperand.StackSlot(slot, MRegSize.Word);
    var highCell = new MOperand.StackSlot(slot, MRegSize.Word, 2);
    var cell = new MOperand.StackSlot(slot, MRegSize.Dword);
    this.StoreWord(lowCell, low);
    this.StoreWord(highCell, high);
    var eax = new MOperand.Register(MReg.Physical_(Reg.EAX, MRegSize.Dword));
    Reg[] pinned = [Reg.AX];
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [eax, cell], MovEffect(eax, cell), clobbers: pinned));
    this._current.Instructions.Add(new MInstr(MOpcode.Bswap, [eax], effect, clobbers: pinned));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [cell, eax],
      new MInstrEffect([], [1], false, false, false, true), clobbers: pinned));
    var (destLow, destHigh) = this.FreshPair(result);
    this.LoadWord(destLow, lowCell);
    this.LoadWord(destHigh, highCell);
    return true;
  }
}
