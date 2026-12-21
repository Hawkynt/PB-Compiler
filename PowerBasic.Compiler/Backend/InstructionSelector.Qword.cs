using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// The 64-bit integer shapes beyond plain arithmetic: values that meet at a phi or a select, the
/// narrowing and widening casts, and the UNSIGNED half of the family (QWORD), whose add, subtract,
/// multiply, divide, compare and float conversion differ from a QUAD's.
///
/// <para>
/// Every 64-bit value on this target lives in an eight-byte frame cell of its own (see
/// <see cref="_qslots"/>), and everything here keeps to that: a phi is a cell its predecessors copy
/// into, a select a cell both arms write, a truncation a read of the cell's low words.
/// </para>
/// </summary>
public sealed partial class InstructionSelector {

  /// <summary>The unsigned 64-bit integer, QWORD: the part of <see cref="IsQuad"/> whose arithmetic differs.</summary>
  private static bool IsQword(IrType type) => type is { IsInteger: true, Bits: 64, Signed: false };

  private int NewQwordSlot() {
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    return slot;
  }

  private static MInstr QwordX87(MOpcode opcode, int slot, bool reads)
    => new(opcode, [new MOperand.StackSlot(slot, MRegSize.Qword)],
      new MInstrEffect([], [], ReadsFlags: false, WritesFlags: false, ReadsMemory: reads, WritesMemory: !reads));

  /// <summary>A qword cell copied whole: <c>FILD</c>/<c>FISTP</c> move any 64-bit pattern unchanged.</summary>
  private void CopyQword(int from, int to) {
    this._current.Instructions.Add(QwordX87(MOpcode.Fild, from, reads: true));
    this._current.Instructions.Add(QwordX87(MOpcode.Fistp, to, reads: false));
  }

  /// <summary>
  /// The parallel copy of one CFG edge's 64-bit phis. Every source is pushed on the x87 before any
  /// destination is written, so a phi that reads another phi of the same block (a loop swapping two
  /// QUADs) sees the value from before the edge - the property the register copies get from
  /// <see cref="SequenceEdgeCopies"/>. The x87 has eight slots, so an edge carries at most eight.
  /// </summary>
  private bool InsertQwordEdgeCopies(MBlock block, ref int insertAt, List<(int Destination, int Source)> copies) {
    if (copies.Count > 8)
      return this.Decline($"phi: {copies.Count} 64-bit values on one edge (the x87 holds eight)");
    foreach (var (_, source) in copies)
      block.Instructions.Insert(insertAt++, QwordX87(MOpcode.Fild, source, reads: true));
    for (var i = copies.Count - 1; i >= 0; --i)
      block.Instructions.Insert(insertAt++, QwordX87(MOpcode.Fistp, copies[i].Destination, reads: false));
    return true;
  }

  /// <summary>
  /// A 64-bit select: one cell, written by whichever arm the condition picks - the shape
  /// <see cref="SelectFloatSelect"/> has, with <c>FILD</c>/<c>FISTP</c> for its loads and stores.
  /// Neither touches the CPU flags, so the compare stays in front of the true arm's copy.
  /// </summary>
  private bool SelectQwordSelect(IrSelect sel) {
    var (whenTrue, whenFalse) = this.HasSwappedArms(sel) ? (sel.IfFalse, sel.IfTrue) : (sel.IfTrue, sel.IfFalse);
    if (!this.TryQwordSlot(whenTrue, out var ifTrue) || !this.TryQwordSlot(whenFalse, out var ifFalse))
      return false;
    if (!this.TryOperand(sel.Condition, out var cond))
      return false;
    if (cond is not MOperand.Register) {
      if (!this.TryMaterializeScalar(cond, sel.Condition.Type, out var held))
        return this.Decline("select: condition is not materializable");
      cond = held;
    }

    var destination = this.NewQwordSlot();
    this._qslots[sel] = destination;
    var falseBlock = new MBlock($"{this._current.Label}.selfalse{this._splitCount}");
    var doneBlock = new MBlock($"{this._current.Label}.seldone{this._splitCount}");
    ++this._splitCount;

    this._current.Instructions.Add(new MInstr(MOpcode.Cmp, [cond, new MOperand.Immediate(0)],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
    this.CopyQword(ifTrue, destination);
    this._current.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(doneBlock.Label)],
      new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false),
      Condition.NotEqual));
    this._current.Successors.Add(doneBlock.Label);
    this._current.Successors.Add(falseBlock.Label);

    this._current = falseBlock;
    this.CopyQword(ifFalse, destination);
    falseBlock.Successors.Add(doneBlock.Label);

    this._function.Blocks.Add(falseBlock);
    this._function.Blocks.Add(doneBlock);
    this._current = doneBlock;
    return true;
  }

  /// <summary>
  /// A 64-bit value narrowed to a LONG, an INTEGER or a BYTE: the low words of its cell, which is
  /// all a truncation keeps (<c>q \ 4294967296&amp;&amp;</c> assigned to a LONG).
  /// </summary>
  private bool SelectQwordTruncation(IrCast cast) {
    if (!this.TryQwordSlot(cast.Value, out var slot))
      return false;
    var low = new MOperand.StackSlot(slot, MRegSize.Word);
    if (IsWide(cast.Type)) {
      var (lo, hi) = this.FreshPair(cast);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lo, low], MovEffect(lo, low)));
      var high = Shifted(low, 2);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [hi, high], MovEffect(hi, high)));
      return true;
    }
    var word = this.FreshVreg(IrType.I16);
    var dest = new MOperand.Register(word);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, low], MovEffect(dest, low)));
    // a byte is the low half of that word, named at byte width - the same view a 16 -> 8 Trunc takes
    this._vregs[cast] = cast.Type.Bits == 8 ? word with { Size = MRegSize.Byte } : word;
    return true;
  }

  /// <summary>
  /// A truth value widened to 64 bits. BASIC's truth is a full word of -1 or 0, so <c>SExt</c>
  /// repeats that word four times; <c>ZExt</c> wants 1 or 0, the low bit, with three zero words
  /// above it. <c>h = h + (q &lt; x)</c> over QUADs is the program that asks for the first.
  /// </summary>
  private bool SelectBoolToQword(IrCast cast) {
    if (!this.TryOperand(cast.Value, out var truth))
      return false;
    var slot = this.NewQwordSlot();
    this._qslots[cast] = slot;
    var cell = new MOperand.StackSlot(slot, MRegSize.Word);
    var word = new MOperand.Register(this.FreshVreg(IrType.I16));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [word, truth], MovEffect(word, truth)));
    if (cast.Op == IrCastOp.ZExt) {
      this.Add(MOpcode.And, word, new MOperand.Immediate(1));
      this.StoreWord(cell, word);
      for (var offset = 2; offset < 8; offset += 2)
        this.StoreWord(Shifted(cell, offset), new MOperand.Immediate(0));
      return true;
    }
    for (var offset = 0; offset < 8; offset += 2)
      this.StoreWord(Shifted(cell, offset), word);
    return true;
  }

  /// <summary>A QUAD read as a QWORD or the other way round: the same eight bytes, in a cell of its own.</summary>
  private bool SelectQwordBitCast(IrCast cast) {
    if (!this.TryQwordSlot(cast.Value, out var source))
      return false;
    var slot = this.NewQwordSlot();
    this._qslots[cast] = slot;
    this.CopyQword(source, slot);
    return true;
  }

  /// <summary>
  /// A QWORD add or subtract, as a carry chain over the four words. The x87 that adds QUADs reads
  /// its operands SIGNED, so 9223372036854775807 + 2 would leave its range and store the integer
  /// indefinite; the chain wraps modulo 2^64 like every other unsigned type here.
  /// </summary>
  private bool SelectQwordCarryChain(IrBinary bin, MOpcode opcode) {
    if (!this.TryQwordSlot(bin.Lhs, out var lhs) || !this.TryQwordSlot(bin.Rhs, out var rhs))
      return false;
    var carried = opcode == MOpcode.Add ? MOpcode.Adc : MOpcode.Sbb;
    var words = new MOperand.Register[4];
    for (var i = 0; i < 4; ++i) {
      words[i] = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
      var source = new MOperand.StackSlot(lhs, MRegSize.Word, i * 2);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [words[i], source], MovEffect(words[i], source)));
    }
    // ADC/SBB read the carry the word below wrote: the effects say so, which keeps them in order
    for (var i = 0; i < 4; ++i) {
      var operand = new MOperand.StackSlot(rhs, MRegSize.Word, i * 2);
      this._current.Instructions.Add(new MInstr(i == 0 ? opcode : carried, [words[i], operand],
        PairEffect(operand, readsFlags: i != 0, writesFlags: true)));
    }
    var result = this.NewQwordSlot();
    this._qslots[bin] = result;
    for (var i = 0; i < 4; ++i)
      this.StoreWord(new MOperand.StackSlot(result, MRegSize.Word, i * 2), words[i]);
    return true;
  }

  /// <summary>
  /// A copy of a qword cell with its sign bit flipped. Adding 2^63 maps the unsigned order onto the
  /// signed one (0 becomes the most negative, 2^64 - 1 the most positive), so the x87's signed
  /// compare of two biased cells answers the unsigned question.
  /// </summary>
  private int BiasedQword(int slot) {
    var biased = this.NewQwordSlot();
    for (var offset = 0; offset < 8; offset += 2) {
      var word = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
      var source = new MOperand.StackSlot(slot, MRegSize.Word, offset);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [word, source], MovEffect(word, source)));
      if (offset == 6)
        this.Add(MOpcode.Xor, word, new MOperand.Immediate(unchecked((short)0x8000)));
      this.StoreWord(new MOperand.StackSlot(biased, MRegSize.Word, offset), word);
    }
    return biased;
  }

  /// <summary>
  /// A QWORD converted to a float. <c>FILD</c> reads the cell signed, which is 2^64 too little for
  /// a value of 2^63 or more; that much is added back when the top bit is set. The correction is a
  /// SINGLE whose high word is the sign smeared over 0x5F80 (2^64) or zero, so no branch is needed.
  /// </summary>
  private void CorrectUnsignedQwordLoad(int slot) {
    var correction = this._function.StackSlots.Count;
    this._function.StackSlots.Add(4);
    var high = new MOperand.Register(this.FreshVreg(IrType.I16));
    var top = new MOperand.StackSlot(slot, MRegSize.Word, 6);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, top], MovEffect(high, top)));
    this.SmearSign(high);
    this.Add(MOpcode.And, high, new MOperand.Immediate(0x5F80));
    var cell = new MOperand.StackSlot(correction, MRegSize.Word);
    this.StoreWord(cell, new MOperand.Immediate(0));
    this.StoreWord(Shifted(cell, 2), high);
    this.EmitX87(MOpcode.Fadd, new MOperand.StackSlot(correction, MRegSize.Dword), reads: true);
  }

  /// <summary>
  /// An INT8 as the word a 16-bit routine reads: the byte sign-extended, by the same
  /// <c>(x XOR 80h) - 80h</c> identity over the zero-extended byte that <see cref="SelectIntToFloat"/>
  /// uses, so no CBW pins AX.
  /// </summary>
  private bool TrySignedByteWord(IrValue value, string what, out MOperand operand) {
    operand = null!;
    if (value.Type is not { IsInteger: true, Bits: 8 })
      return this.Decline($"call: {what}, got {value.Type}");
    if (value is IrConstantInt literal) {
      operand = new MOperand.Immediate((sbyte)literal.Value);
      return true;
    }
    if (!this.TryOperand(value, out var narrow))
      return false;
    var id = this._nextVreg++;
    var word = new MOperand.Register(MReg.Virtual(id, MRegSize.Word));
    var lowByte = new MOperand.Register(MReg.Virtual(id, MRegSize.Byte));
    if (!this.TryEmitByteExtension(word, narrow, signed: true)) {
      var zero = new MOperand.Immediate(0);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [word, zero], MovEffect(word, zero)));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lowByte, narrow], MovEffect(lowByte, narrow)));
      this.Add(MOpcode.Xor, word, new MOperand.Immediate(0x80));
      this.Add(MOpcode.Sub, word, new MOperand.Immediate(0x80));
    }
    operand = word;
    return true;
  }

  /// <summary>
  /// A float into a QWORD. <c>FISTP</c> stores only signed integers, so a value of 2^63 or more is
  /// brought into range by adding -2^63 first, and the top bit goes back on afterwards. Which case
  /// applies comes from one compare against 2^63, turned into a word mask by <c>SBB r,r</c> (all ones
  /// below 2^63): no branch, and the same instructions either way.
  /// </summary>
  private bool SelectFloatToQword(IrCast cast) {
    if (!this.TryFloatOperand(cast.Value, out var source))
      return false;
    var constants = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    var twoTo63 = new MOperand.StackSlot(constants, MRegSize.Word);       // SINGLE 2^63 = 5F000000h
    var correction = new MOperand.StackSlot(constants, MRegSize.Word, 4); // -2^63 = DF000000h, or 0
    this.StoreWord(twoTo63, new MOperand.Immediate(0));
    this.StoreWord(Shifted(twoTo63, 2), new MOperand.Immediate(0x5F00));
    this.EmitX87(MOpcode.Fld, source, reads: true);
    this.EmitX87(MOpcode.Fcomp, new MOperand.StackSlot(constants, MRegSize.Dword), reads: true);
    this.EmitStatusToFlags();                                             // CF: below 2^63

    var low = new MOperand.Register(this.FreshVreg(IrType.I16));
    this._current.Instructions.Add(new MInstr(MOpcode.Sbb, [low, low],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [0, 1], ReadsFlags: true, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
    var high = new MOperand.Register(this.FreshVreg(IrType.I16));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, low], MovEffect(high, low)));
    this._current.Instructions.Add(new MInstr(MOpcode.Not, [high],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: false, WritesMemory: false)));                       // all ones at 2^63 and up
    var exponent = new MOperand.Register(this.FreshVreg(IrType.I16));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [exponent, high], MovEffect(exponent, high)));
    this.Add(MOpcode.And, exponent, new MOperand.Immediate(unchecked((short)0xDF00)));
    this.StoreWord(correction, new MOperand.Immediate(0));
    this.StoreWord(Shifted(correction, 2), exponent);

    var slot = this.NewQwordSlot();
    this._qslots[cast] = slot;
    this.EmitX87(MOpcode.Fld, source, reads: true);
    this.EmitX87(MOpcode.Fadd, new MOperand.StackSlot(constants, MRegSize.Dword, 4), reads: true);
    if (cast.Op == IrCastOp.FPToUI)
      this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("rt_trunc")],
        new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
          ReadsMemory: true, WritesMemory: true),
        condition: null, clobbers: _callClobbers));
    this._current.Instructions.Add(QwordX87(MOpcode.Fistp, slot, reads: false));
    this.Add(MOpcode.And, high, new MOperand.Immediate(unchecked((short)0x8000)));
    var top = new MOperand.Register(this.FreshVreg(IrType.I16));
    var topCell = new MOperand.StackSlot(slot, MRegSize.Word, 6);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [top, topCell], MovEffect(top, topCell)));
    this._current.Instructions.Add(new MInstr(MOpcode.Xor, [top, high],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [0, 1], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
    this.StoreWord(topCell, top);
    return true;
  }

  /// <summary>
  /// A 64-bit shift the word-wise form cannot take: an arithmetic one (pb36's <c>&gt;&gt;</c> of a
  /// QUAD), or one whose count the program computes. The four words are loaded into registers and
  /// shifted one bit per pass, the first word by SHL/SHR/SAR and the carry rotating through the
  /// others, exactly as the 32-bit runtime loop does on its pair; see <see cref="EmitShiftLoop"/>.
  /// </summary>
  private bool SelectQwordShiftLoop(IrBinary bin, MOpcode opcode) {
    if (!this.TryQwordSlot(bin.Lhs, out var source) || !this.TryShiftCount(bin.Rhs, out var low, out var high))
      return false;
    var words = new MOperand.Register[4];
    for (var i = 0; i < 4; ++i) {
      words[i] = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
      var cell = new MOperand.StackSlot(source, MRegSize.Word, i * 2);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [words[i], cell], MovEffect(words[i], cell)));
    }
    this.EmitShiftLoop(words, opcode, low, high);
    var result = this.NewQwordSlot();
    this._qslots[bin] = result;
    for (var i = 0; i < 4; ++i)
      this.StoreWord(new MOperand.StackSlot(result, MRegSize.Word, i * 2), words[i]);
    return true;
  }

  /// <summary>
  /// A LONG arithmetic shift right by a count the unrolled steps do not take: the pair shifted one bit
  /// per pass (<c>SAR hi,1 / RCR lo,1</c>). The logical shifts have the runtime's rt_shl32/rt_shr32
  /// for this; the arithmetic one has no entry, and needs none.
  /// </summary>
  private bool SelectWideShiftLoop(IrBinary bin) {
    if (!this.TryOperandPair(bin.Lhs, out var lhsLo, out var lhsHi) || !this.TryShiftCount(bin.Rhs, out var low, out var high))
      return false;
    var (destLo, destHi) = this.FreshPair(bin);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destLo, lhsLo], MovEffect(destLo, lhsLo)));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destHi, lhsHi], MovEffect(destHi, lhsHi)));
    this.EmitShiftLoop([destLo, destHi], MOpcode.Sar, low, high);
    return true;
  }

  /// <summary>The low word of a shift count, and every word above it (empty for a 16-bit count).</summary>
  private bool TryShiftCount(IrValue count, out MOperand low, out MOperand[] high) {
    high = [];
    if (IsQuad(count.Type)) {
      low = null!;
      if (!this.TryQwordSlot(count, out var slot))
        return false;
      low = new MOperand.StackSlot(slot, MRegSize.Word);
      high = [.. new[] { 2, 4, 6 }.Select(offset => (MOperand)new MOperand.StackSlot(slot, MRegSize.Word, offset))];
      return true;
    }
    if (IsWide(count.Type)) {
      if (!this.TryOperandPair(count, out low, out var countHigh))
        return false;
      high = [countHigh];
      return true;
    }
    if (!this.TryOperand(count, out low))
      return false;
    // the lowering widens a count to the shifted value's type; a narrower one is not a shape it makes
    if (RegSize(count.Type) != MRegSize.Word)
      return this.Decline($"shift: a {count.Type} count");
    return true;
  }

  /// <summary>
  /// Shifts <paramref name="words"/> (low word first, already holding the value) by a run-time count,
  /// one bit per pass of a loop built here: SHL on the low word with RCL carrying up for a left shift,
  /// SHR or SAR on the high word with RCR carrying down for a right one.
  ///
  /// <para>
  /// The count is taken unsigned and saturated at the width first, without a branch
  /// (<c>SUB c,w / SBB m,0 / AND c,m / ADD c,w</c>), and any non-zero word above its low one
  /// saturates it as well (<c>NEG t / SBB t,t / OR c,t</c>). That gives every target's answer for a
  /// count of the width or more - zero, or the sign smeared through every bit for SAR - in at most
  /// width passes, and a count of zero skips the loop and leaves the value. Every instruction is an
  /// 8086 one; a shift by one is the only immediate shift the 8086 has.
  /// </para>
  /// </summary>
  private void EmitShiftLoop(MOperand.Register[] words, MOpcode opcode, MOperand countLow, MOperand[] countHigh) {
    var width = words.Length * 16;
    var count = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [count, countLow], MovEffect(count, countLow)));
    if (countHigh.Length > 0) {
      var any = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [any, countHigh[0]], MovEffect(any, countHigh[0])));
      foreach (var word in countHigh.Skip(1))
        this.Add(MOpcode.Or, any, word);
      this._current.Instructions.Add(new MInstr(MOpcode.Neg, [any],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
          ReadsMemory: false, WritesMemory: false)));
      this._current.Instructions.Add(new MInstr(MOpcode.Sbb, [any, any],
        PairEffect(any, readsFlags: true, writesFlags: true)));
      this.Add(MOpcode.Or, count, any);
    }
    // the mask register is zeroed BEFORE the subtract: a zeroing move between SUB and SBB could be
    // rewritten to XOR, which would destroy the borrow SBB reads
    var mask = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
    var zero = new MOperand.Immediate(0);
    var widthOperand = new MOperand.Immediate(width);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [mask, zero], MovEffect(mask, zero)));
    this.Add(MOpcode.Sub, count, widthOperand);
    this._current.Instructions.Add(new MInstr(MOpcode.Sbb, [mask, zero], PairEffect(zero, readsFlags: true, writesFlags: true)));
    this.Add(MOpcode.And, count, mask);
    this.Add(MOpcode.Add, count, widthOperand);

    var loop = new MBlock($"{this._current.Label}.shloop{this._splitCount}");
    var done = new MBlock($"{this._current.Label}.shdone{this._splitCount}");
    ++this._splitCount;
    var flagsOnly = new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false);

    this._current.Instructions.Add(new MInstr(MOpcode.Cmp, [count, zero],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
    this._current.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(done.Label)], flagsOnly, Condition.Equal));
    this._current.Successors.Add(done.Label);
    this._current.Successors.Add(loop.Label);

    this._current = loop;
    var one = new MOperand.Immediate(1);
    var left = opcode == MOpcode.Shl;
    for (var step = 0; step < words.Length; ++step) {
      var word = left ? words[step] : words[words.Length - 1 - step];
      var op = step == 0 ? opcode : left ? MOpcode.Rcl : MOpcode.Rcr;
      this._current.Instructions.Add(new MInstr(op, [word, one],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: step != 0, WritesFlags: true,
          ReadsMemory: false, WritesMemory: false)));
    }
    this.Add(MOpcode.Sub, count, one);
    this._current.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(loop.Label)], flagsOnly, Condition.NotEqual));
    loop.Successors.Add(loop.Label);
    loop.Successors.Add(done.Label);

    this._function.Blocks.Add(loop);
    this._function.Blocks.Add(done);
    this._current = done;
  }
}
