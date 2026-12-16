using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

public sealed partial class InstructionSelector {

  /// <summary>
  /// O0056's target-neutral signed high multiply is spelled in IR as
  /// <c>trunc((sext i16 x * i32 magic) ashr 16)</c>. On x86-16 that exact single-use shape is one
  /// accumulator <c>IMUL r/m16</c>, whose high half is already in DX. Selecting it as such avoids
  /// turning the middle-end optimization into a 32-bit runtime multiply on the very target it is
  /// intended to accelerate.
  /// </summary>
  private bool TrySelectSignedMulHigh(IrBinary multiply) {
    // Under any optimizing objective, not only SPEED: the middle end forms this shape whenever it
    // expands a 16-bit division by a constant, and declining it leaves an i32 AShr 16 the selector has
    // no encoding for - a failed compile, not a slower one.
    if (!this._target.Optimize || SignedMulHighShape(multiply) is not { } shape)
      return false;
    if (!this.TryOperand(shape.Source, out var source))
      return false;

    // These users are the target-neutral spelling of "take DX". Once the multiply owns the machine
    // idiom they must not be selected separately. The preceding SExt has already been walked by the
    // selector; after this fold its machine pair is dead but semantically inert.
    this._consumed.Add(shape.HighShift);
    this._consumed.Add(shape.Truncate);

    var factor = new MOperand.Register(this.FreshVreg(IrType.I16));
    var immediate = new MOperand.Immediate(shape.Magic);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [factor, immediate], MovEffect(factor, immediate)));

    var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
    var dx = new MOperand.Register(MReg.Physical_(Reg.DX, MRegSize.Word));
    Reg[] pinned = [Reg.AX, Reg.DX];
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [ax, source], MovEffect(ax, source),
      condition: null, clobbers: pinned));
    this._current.Instructions.Add(new MInstr(MOpcode.Imul, [factor],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false),
      condition: null, clobbers: pinned));

    var destination = this.FreshVreg(IrType.I16);
    this._vregs[shape.Truncate] = destination;
    var destinationOperand = new MOperand.Register(destination);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destinationOperand, dx], MovEffect(destinationOperand, dx)));
    return true;
  }

  private static (IrValue Source, short Magic, IrBinary HighShift, IrCast Truncate)? SignedMulHighShape(IrBinary multiply) {
    // Signedness of the TYPES is not asked: the SExt carries the semantics, and IR type identity
    // ignores signedness everywhere else. A narrowed WORD reaches here as a sign-extended u16.
    if (multiply.Op != IrBinaryOp.Mul || multiply.Type is not { IsInteger: true, Bits: 32 }
        || multiply.Users.Count != 1)
      return null;

    IrCast extend;
    IrConstantInt constant;
    if (multiply.Lhs is IrCast left && multiply.Rhs is IrConstantInt right) {
      extend = left;
      constant = right;
    } else if (multiply.Rhs is IrCast rightExtend && multiply.Lhs is IrConstantInt leftConstant) {
      extend = rightExtend;
      constant = leftConstant;
    } else {
      return null;
    }

    // The WIDENING may be shared, and in the programs this exists for it always is: two divisions of
    // the same dividend by different constants value-number to ONE sext, and O0056 lowers both. What
    // the idiom takes is the sext's 16-bit SOURCE, so another reader of the widened value neither
    // sees nor is seen by this IMUL - only the multiply itself must be single-use, because the fold
    // consumes its shift and truncate. Demanding a single-use sext instead declined every real
    // occurrence: the whole function then fell back to the direct emitter over an i32 AShr 16 the
    // selector has no encoding for, and nothing but the routing census noticed.
    if (extend.Op != IrCastOp.SExt || extend.Type.Bits != 32
        || extend.Value.Type is not { IsInteger: true, Bits: 16 }
        || constant.Type is not { IsInteger: true, Bits: 32 }
        || constant.Value is < short.MinValue or > short.MaxValue)
      return null;

    if (multiply.Users.Single() is not IrBinary {
          Op: IrBinaryOp.AShr,
          Rhs: IrConstantInt { Value: 16 },
          Users.Count: 1
        } highShift
        || !ReferenceEquals(highShift.Lhs, multiply)
        || highShift.Users.Single() is not IrCast {
          Op: IrCastOp.Trunc,
          Type: { IsInteger: true, Bits: 16 }
        } truncate
        || !ReferenceEquals(truncate.Value, highShift))
      return null;

    // The extension itself may live in any dominating block - a loop's widened counter is hoisted to
    // the loop head - because the IMUL reads its 16-bit source, which is live wherever the sext is.
    if (!ReferenceEquals(highShift.Parent, multiply.Parent)
        || !ReferenceEquals(truncate.Parent, multiply.Parent))
      return null;

    return (extend.Value, checked((short)constant.Value), highShift, truncate);
  }

  /// <summary>
  /// The exact unsigned 32-bit high half: trunc(lshr(mul(zext(x), magic), 32)).
  /// Consume only the product/shift/truncation, never an independently used widening.
  /// </summary>
  private static (IrCast Extend, uint Magic, IrBinary Shift, IrCast Truncate)? UnsignedLongMulHighShape(
      IrBinary multiply) {
    if (multiply.Op != IrBinaryOp.Mul || multiply.Type is not { IsInteger: true, Bits: 64 }
        || multiply.Users.Count != 1)
      return null;
    var extend = multiply.Lhs as IrCast ?? multiply.Rhs as IrCast;
    var constant = multiply.Lhs as IrConstantInt ?? multiply.Rhs as IrConstantInt;
    if (extend is not { Op: IrCastOp.ZExt, Value.Type: { IsInteger: true, Bits: 32 } }
        || constant is not { Value: >= 0 and <= uint.MaxValue }
        || multiply.Users.Single() is not IrBinary {
          Op: IrBinaryOp.LShr, Rhs: IrConstantInt { Value: 32 }, Users.Count: 1
        } shift || !ReferenceEquals(shift.Lhs, multiply)
        || shift.Users.Single() is not IrCast { Op: IrCastOp.Trunc, Type: { IsInteger: true, Bits: 32 } } trunc
        || !ReferenceEquals(trunc.Value, shift)
        || !ReferenceEquals(multiply.Parent, shift.Parent) || !ReferenceEquals(multiply.Parent, trunc.Parent))
      return null;
    return (extend, (uint)constant.Value, shift, trunc);
  }

  private static bool IsReciprocalLongExtension(IrCast cast)
    => cast.Op == IrCastOp.ZExt && cast.Type.Bits == 64 && cast.Users.Count > 0
      && cast.Users.All(user => user is IrBinary binary && UnsignedLongMulHighShape(binary) is { } shape
        && ReferenceEquals(shape.Extend, cast));

  private bool TrySelectUnsignedLongMulHigh(IrBinary multiply) {
    if (!this._target.Optimize || UnsignedLongMulHighShape(multiply) is not { } shape
        || !this.TryOperandPair(shape.Extend.Value, out var low, out var high))
      return false;
    this._consumed.Add(shape.Shift);
    this._consumed.Add(shape.Truncate);

    // Stage both source words before pinning the accumulator. The frame cells also avoid keeping
    // four overlapping product pairs and carry temporaries live across the accumulator multiplies.
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(10);
    var sourceLow = new MOperand.StackSlot(slot, MRegSize.Word);
    var sourceHigh = new MOperand.StackSlot(slot, MRegSize.Word, 2);
    this.StoreWord(sourceLow, low);
    this.StoreWord(sourceHigh, high);

    var middle = new MOperand.StackSlot(slot, MRegSize.Word, 4);
    var resultLow = new MOperand.StackSlot(slot, MRegSize.Word, 6);
    var resultHigh = new MOperand.StackSlot(slot, MRegSize.Word, 8);
    var ax = Pinned(Reg.AX);
    var dx = Pinned(Reg.DX);
    var factor = Pinned(Reg.CX);
    Reg[] pinned = [Reg.AX, Reg.DX, Reg.CX];
    var zero = new MOperand.Immediate(0);

    void Product(MOperand source, ushort word) {
      var immediate = new MOperand.Immediate(unchecked((short)word));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [factor, immediate],
        MovEffect(factor, immediate), clobbers: pinned));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [ax, source],
        MovEffect(ax, source), clobbers: pinned));
      this._current.Instructions.Add(new MInstr(MOpcode.Mul, [factor],
        new MInstrEffect([], [0], false, true, false, false), clobbers: pinned));
    }

    void Accumulate(MOpcode opcode, MOperand cell, MOperand value) =>
      this._current.Instructions.Add(new MInstr(opcode, [cell, value],
        new MInstrEffect([], value is MOperand.Register ? [1] : [], opcode == MOpcode.Adc,
          true, true, true)));

    // Accumulate the three upper limbs of the schoolbook product. Each ADC carries the
    // preceding ADD into the next word. The discarded bottom limb cannot affect them.
    var ml = (ushort)shape.Magic;
    var mh = (ushort)(shape.Magic >> 16);
    if (this._target.Cpu386OrLater) {
      this.SelectNativeLongMulHigh(slot, shape.Magic);
    } else {
      Product(sourceLow, ml);
      this.StoreWord(middle, dx);
      this.StoreWord(resultLow, zero);
      this.StoreWord(resultHigh, zero);
      Product(sourceLow, mh);
      Accumulate(MOpcode.Add, middle, ax);
      Accumulate(MOpcode.Adc, resultLow, dx);
      Accumulate(MOpcode.Adc, resultHigh, zero);
      Product(sourceHigh, ml);
      Accumulate(MOpcode.Add, middle, ax);
      Accumulate(MOpcode.Adc, resultLow, dx);
      Accumulate(MOpcode.Adc, resultHigh, zero);
      Product(sourceHigh, mh);
      Accumulate(MOpcode.Add, resultLow, ax);
      Accumulate(MOpcode.Adc, resultHigh, dx);
    }

    // Keep the add-back correction together with the high multiply when it has exactly the
    // reciprocal shape. The original source and product already occupy independent frame words;
    // no live virtual pair needs to survive the subtract, rotate and add carry chains.
    IrValue result = shape.Truncate;
    if (TryLongReciprocalAddBack(shape.Extend.Value, shape.Truncate) is { } correction) {
      this._consumed.Add(correction.Subtract);
      this._consumed.Add(correction.Half);
      this._consumed.Add(correction.Add);
      result = correction.Add;
      this.SelectLongReciprocalAddBack(slot);
    }

    var (lo, hi) = this.FreshPair(result);
    this.LoadWord(lo, resultLow);
    this.LoadWord(hi, resultHigh);
    return true;
  }

  private void SelectNativeLongMulHigh(int slot, uint magic) {
    var eax = new MOperand.Register(MReg.Physical_(Reg.EAX, MRegSize.Dword));
    var ecx = new MOperand.Register(MReg.Physical_(Reg.ECX, MRegSize.Dword));
    var edx = new MOperand.Register(MReg.Physical_(Reg.EDX, MRegSize.Dword));
    Reg[] pinned = [Reg.AX, Reg.CX, Reg.DX];
    var cell = new MOperand.StackSlot(slot, MRegSize.Dword);
    var immediate = new MOperand.Immediate(unchecked((int)magic));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [ecx, immediate],
      MovEffect(ecx, immediate), clobbers: pinned));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [eax, cell],
      MovEffect(eax, cell), clobbers: pinned));
    this._current.Instructions.Add(new MInstr(MOpcode.Mul, [ecx],
      new MInstrEffect([], [0], false, true, false, false), clobbers: pinned));
    this.StoreWord(new MOperand.StackSlot(slot, MRegSize.Dword, 6), edx);
  }

  /// <summary>Recognizes the overflow-free average h + ((n - h) &gt;&gt; 1), including commuted ADD.</summary>
  private static (IrBinary Subtract, IrBinary Half, IrBinary Add)? TryLongReciprocalAddBack(
      IrValue numerator, IrCast high) {
    if (high.Users.Count != 2)
      return null;
    var subtract = high.Users.OfType<IrBinary>().FirstOrDefault(user =>
      user.Op == IrBinaryOp.Sub && ReferenceEquals(user.Lhs, numerator) && ReferenceEquals(user.Rhs, high));
    if (subtract is null || subtract.Users.Count != 1
        || subtract.Users.Single() is not IrBinary {
          Op: IrBinaryOp.LShr, Rhs: IrConstantInt { Value: 1 }, Users.Count: 1
        } half || !ReferenceEquals(half.Lhs, subtract)
        || half.Users.Single() is not IrBinary { Op: IrBinaryOp.Add } add
        || !(ReferenceEquals(add.Lhs, high) && ReferenceEquals(add.Rhs, half)
          || ReferenceEquals(add.Rhs, high) && ReferenceEquals(add.Lhs, half))
        || !ReferenceEquals(high.Parent, subtract.Parent) || !ReferenceEquals(high.Parent, half.Parent)
        || !ReferenceEquals(high.Parent, add.Parent))
      return null;
    return (subtract, half, add);
  }

  /// <summary>Computes the unsigned add-back with the original numerator and high product in frame cells.</summary>
  private void SelectLongReciprocalAddBack(int slot) {
    var ax = Pinned(Reg.AX);
    var dx = Pinned(Reg.DX);
    var nLow = new MOperand.StackSlot(slot, MRegSize.Word);
    var nHigh = new MOperand.StackSlot(slot, MRegSize.Word, 2);
    var hLow = new MOperand.StackSlot(slot, MRegSize.Word, 6);
    var hHigh = new MOperand.StackSlot(slot, MRegSize.Word, 8);
    Reg[] pinned = [Reg.AX, Reg.DX];

    void Move(MOperand.Register dest, MOperand source) =>
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, source],
        MovEffect(dest, source), clobbers: pinned));

    void Step(MOpcode opcode, MOperand.Register dest, MOperand source, bool readsCarry = false) =>
      this._current.Instructions.Add(new MInstr(opcode, [dest, source],
        new MInstrEffect([0], source is MOperand.Register ? [0, 1] : [0], readsCarry,
          true, source.IsMemoryAccess(), false), clobbers: pinned));

    Move(ax, nLow);
    Move(dx, nHigh);
    Step(MOpcode.Sub, ax, hLow);
    Step(MOpcode.Sbb, dx, hHigh, readsCarry: true);
    Step(MOpcode.Shr, dx, new MOperand.Immediate(1));
    Step(MOpcode.Rcr, ax, new MOperand.Immediate(1), readsCarry: true);
    Step(MOpcode.Add, ax, hLow);
    Step(MOpcode.Adc, dx, hHigh, readsCarry: true);
    this.StoreWord(hLow, ax);
    this.StoreWord(hHigh, dx);
  }
}
