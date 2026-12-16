using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {

  /// <summary>The packed 16-bit kernels: routine label, the SIMD opcode (0F xx), and the scalar twin.</summary>
  private static readonly (string Label, byte Packed, Action<Assembler> Scalar)[] _packedKernels = [
    ("rt_packed16_add", 0xFD, asm => asm.Add(Reg.AX, Mem.Word(Reg.SI))),    // PADDW
    ("rt_packed16_sub", 0xF9, asm => asm.Sub(Reg.AX, Mem.Word(Reg.SI))),    // PSUBW
    ("rt_packed16_and", 0xDB, asm => asm.And(Reg.AX, Mem.Word(Reg.SI))),    // PAND
    ("rt_packed16_or", 0xEB, asm => asm.Or(Reg.AX, Mem.Word(Reg.SI))),      // POR
    ("rt_packed16_xor", 0xEF, asm => asm.Xor(Reg.AX, Mem.Word(Reg.SI))),    // PXOR
    ("rt_packed16_mul", 0xD5, asm => asm.Imul(Mem.Word(Reg.SI))),           // PMULLW; IMUL keeps the low word in AX
  ];

  /// <summary>
  /// R4 packed kernels, the target half of <c>Ir.Passes.PackedLoopVectorization</c>:
  /// <c>c(i) = a(i) OP b(i)</c> for CX 16-bit elements, DI -&gt; c, BX -&gt; a, SI -&gt; b, all in DS.
  ///
  /// <para>
  /// Each runs as many whole vectors as fit through the widest register the target declares - ZMM,
  /// YMM, XMM or MMX, the same order the direct emitter's vectoriser chose - then the remaining
  /// elements in a masked vector on AVX-512BW, one word at a time otherwise, or as an overlapping
  /// final vector for proven disjoint ranges. Every packed op wraps like its scalar
  /// instruction, so the result is the loop's. MMX shares the x87 register file and is released with
  /// EMMS before returning; the wider registers are not the FPU's. A target without SIMD still gets the
  /// routine, as the scalar loop alone: the section's labels have to exist for the runtime trimmer's
  /// probe, which emits the runtime for the baseline CPU.
  /// </para>
  /// </summary>
  private void EmitPacked16(Assembler asm) {
    foreach (var (label, packed, scalar) in _packedKernels)
      this.EmitPackedKernel(asm, label, packed, scalar, this.Target.PackedIntegerWidthBytes);
    EmitCheckedKernel(asm, "rt_packed16_add_checked", "rt_packed16_add", a => a.Add(Reg.AX, Mem.Word(Reg.SI)));
    EmitCheckedKernel(asm, "rt_packed16_sub_checked", "rt_packed16_sub", a => a.Sub(Reg.AX, Mem.Word(Reg.SI)));
  }

  /// <summary>O0150: packed comparisons produce BASIC's sign-extended truth words.</summary>
  private void EmitPacked16Compare(Assembler asm) {
    // AVX-512 comparisons target mask registers rather than vector registers. SSE2 still
    // provides the exact word-mask representation without requiring AVX-512BW mask expansion.
    var width = this.Target.PackedIntegerWidthBytes == 64 ? 16 : this.Target.PackedIntegerWidthBytes;
    this.EmitPackedKernel(asm, "rt_packed16_eq", 0x75, a => EmitScalarComparison(a, true), width);
    this.EmitPackedKernel(asm, "rt_packed16_gt", 0x65, a => EmitScalarComparison(a, false), width);
  }

  private void EmitPacked16MinMax(Assembler asm) {
    var width = this.Target.PackedIntegerWidthBytes;
    this.EmitPackedKernel(asm, "rt_packed16_min", 0xEA, a => EmitScalarMinMax(a, false), width);
    this.EmitPackedKernel(asm, "rt_packed16_max", 0xEE, a => EmitScalarMinMax(a, true), width);
  }

  private void EmitPacked16Abs(Assembler asm) {
    var width = Math.Min(16, this.Target.PackedIntegerWidthBytes);
    this.EmitPackedKernel(asm, "rt_packed16_abs", 0, EmitScalarAbs, width);
  }

  private static void EmitScalarAbs(Assembler asm) {
    var done = asm.DefineLabel();
    asm.Or(Reg.AX, Reg.AX);
    asm.Jge(done);
    asm.Neg(Reg.AX);
    asm.MarkLabel(done);
  }

  private static void EmitVectorAbs(Assembler asm, Reg vector, Reg mask) {
    // All-ones where x < 0, then (x XOR mask) - mask, including wrapping -32768.
    asm.EmitPacked(0xEF, mask, mask);
    asm.EmitPacked(0x65, mask, vector);
    asm.EmitPacked(0xEF, vector, mask);
    asm.EmitPacked(0xF9, vector, mask);
  }

  private static void EmitScalarMinMax(Assembler asm, bool maximum) {
    var done = asm.DefineLabel();
    asm.Cmp(Reg.AX, Mem.Word(Reg.SI));
    if (maximum)
      asm.Jge(done);
    else
      asm.Jle(done);
    asm.Mov(Reg.AX, Mem.Word(Reg.SI));
    asm.MarkLabel(done);
  }

  private static void EmitMmxMinMax(Assembler asm, bool maximum) {
    // PMINSW/PMAXSW require SSE even in their MMX encodings. Plain MMX instead selects with a mask.
    asm.Movq(Reg.MM1, Mem.At(maximum ? Reg.BX : Reg.SI));
    if (maximum)
      asm.EmitPacked(0x65, Reg.MM1, Mem.At(Reg.SI));
    else
      asm.EmitPacked(0x65, Reg.MM1, Reg.MM0);
    asm.EmitPacked(0xDB, Reg.MM0, Reg.MM1);        // a & mask
    asm.EmitPacked(0xDF, Reg.MM1, Mem.At(Reg.SI)); // b & ~mask
    asm.EmitPacked(0xEB, Reg.MM0, Reg.MM1);
  }

  private static void EmitScalarComparison(Assembler asm, bool equality) {
    var done = asm.DefineLabel();
    asm.Cmp(Reg.AX, Mem.Word(Reg.SI));
    asm.Mov(Reg.AX, 0); // MOV preserves the comparison flags.
    if (equality)
      asm.Jne(done);
    else
      asm.Jle(done);
    asm.Mov(Reg.AX, -1);
    asm.MarkLabel(done);
  }

  // Keep the new kernel family in a separate runtime section so a scalar-tail
  // caller (including checked arithmetic) does not pay for unused overlap code.
  private void EmitPacked16Overlap(Assembler asm) {
    foreach (var (label, packed, scalar) in _packedKernels)
      this.EmitPackedKernel(asm, label + "_overlap", packed, scalar, this.Target.PackedIntegerWidthBytes, null, true);
  }

  /// <summary>
  /// O0308: the same registers as the plain kernel, answering AX = 0 when every element's sum or
  /// difference fits (and then computing them packed), or AX = 1 - having written nothing - when one
  /// overflows, so the caller's checked loop runs and raises Error 6 where it always did. The scan is
  /// the scalar instruction itself with JO, which is exactly the condition the loop tests.
  /// </summary>
  private static void EmitCheckedKernel(Assembler asm, string label, string plain, Action<Assembler> operation) {
    asm.MarkLabel(label);
    var scan = asm.DefineLabel();
    var clean = asm.DefineLabel();
    var overflow = asm.DefineLabel();
    asm.Push(Reg.BX);
    asm.Push(Reg.SI);
    asm.Push(Reg.CX);
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(clean);
    asm.MarkLabel(scan);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    operation(asm);
    asm.Jo(overflow);
    asm.Add(Reg.BX, 2);
    asm.Add(Reg.SI, 2);
    asm.Loop(scan);
    asm.MarkLabel(clean);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.BX);
    asm.Call(asm.Lbl(plain));
    asm.Xor(Reg.AX, Reg.AX);
    asm.Ret();
    asm.MarkLabel(overflow);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.BX);
    asm.Mov(Reg.AX, 1);
    asm.Ret();
  }

  private void EmitPackedKernel(Assembler asm, string label, byte packed, Action<Assembler> scalar, int width)
    => this.EmitPackedKernel(asm, label, packed, scalar, width, null);

  private void EmitPackedKernel(Assembler asm, string label, Action<Assembler> scalar, int width,
      Action<Assembler, Reg> vectorOperation)
    => this.EmitPackedKernel(asm, label, 0, scalar, width, vectorOperation);

  private void EmitPackedKernel(Assembler asm, string label, byte packed, Action<Assembler> scalar, int width,
      Action<Assembler, Reg>? vectorOperation, bool overlap = false) {
    asm.MarkLabel(label);
    var tail = asm.DefineLabel();
    if (width > 0) {
      // O0254: AVX-512BW finishes the plain lane-local kernels with one masked vector.
      // A failed segment guard still takes the scalar loop.
      var maskedTail = width == 64 && vectorOperation is null && packed != 0 && !overlap;
      var vectorTail = maskedTail ? asm.DefineLabel() : tail;
      EmitSegmentGuard(asm, tail);
      var unaligned = asm.DefineLabel();
      EmitAlignmentPeel(asm, width, scalar, unaligned, vectorTail);
      if (width > 8)
        EmitWholeVectors(asm, width, packed, vectorOperation, true, overlap, vectorTail);
      asm.MarkLabel(unaligned);

      EmitWholeVectors(asm, width, packed, vectorOperation, false, overlap, vectorTail);
      if (maskedTail) {
        asm.MarkLabel(vectorTail);
        _EmitMaskedWordTail(asm, packed);
      }
    }

    asm.MarkLabel(tail);
    var done = asm.DefineLabel();
    var word = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(word);
    EmitScalarElement(asm, scalar);
    asm.Loop(word);
    asm.MarkLabel(done);
    asm.Ret();
  }

  /// <summary>Prove that the last requested byte of every span lies in DS, without offset wrap.</summary>
  private static void EmitSegmentGuard(Assembler asm, Label scalar) {
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(scalar);
    asm.Mov(Reg.AX, Reg.CX);
    asm.Add(Reg.AX, Reg.AX);
    asm.Jc(scalar);
    asm.Dec(Reg.AX);
    // AX is the inclusive byte extent (2 * count - 1); adding each start must not carry.
    foreach (var pointer in new[] { Reg.BX, Reg.SI, Reg.DI }) {
      asm.Add(Reg.AX, pointer);
      asm.Jc(scalar);
      asm.Sub(Reg.AX, pointer);
    }
  }

  /// <summary>Only equal, even residues can all reach zero by advancing two bytes at a time.</summary>
  private static void EmitAlignmentPeel(Assembler asm, int width, Action<Assembler> scalar,
      Label unaligned, Label tail) {
    var mask = width - 1;
    asm.Test(Reg.BX, 1);
    asm.Jnz(unaligned);
    foreach (var pointer in new[] { Reg.SI, Reg.DI }) {
      asm.Mov(Reg.AX, Reg.BX);
      asm.Xor(Reg.AX, pointer);
      asm.Test(Reg.AX, mask);
      asm.Jnz(unaligned);
    }

    // DS is paragraph-aligned in real mode. For widths beyond a paragraph,
    // include the low bits of DS * 16 instead of testing the offset alone.
    var top = asm.DefineLabel();
    var aligned = asm.DefineLabel();
    asm.MarkLabel(top);
    if (width > 16) {
      asm.Mov(Reg.AX, Reg.DS);
      asm.Shl(Reg.AX, 4);
      asm.Add(Reg.AX, Reg.BX);
      asm.Test(Reg.AX, mask);
    } else
      asm.Test(Reg.BX, mask);
    asm.Jz(aligned);
    asm.Cmp(Reg.CX, width / 2);
    asm.Jb(tail);
    EmitScalarElement(asm, scalar);
    asm.Dec(Reg.CX);
    asm.Jmp(top);
    asm.MarkLabel(aligned);
  }

  private static void EmitWholeVectors(Assembler asm, int width, byte packed,
      Action<Assembler, Reg>? vectorOperation, bool isAligned, bool overlap, Label tail) {
    var (vector, laneShift) = width switch {
      64 => (Reg.ZMM0, 5),
      32 => (Reg.YMM0, 4),
      16 => (Reg.XMM0, 3),
      _ => (Reg.MM0, 2),
    };
    var finish = asm.DefineLabel();
    var top = asm.DefineLabel();
    asm.Push(Reg.CX);
    for (var k = 0; k < laneShift; ++k)
      asm.Shr(Reg.CX, 1);
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(finish);
    asm.MarkLabel(top);
    EmitVectorStep(asm, width, vector, packed, vectorOperation, isAligned);
    asm.Add(Reg.BX, width);
    asm.Add(Reg.SI, width);
    asm.Add(Reg.DI, width);
    asm.Loop(top);
    if (overlap) {
      // O0255: at least one full vector ran. The pointers are at the first unprocessed
      // word; move back by width - remainderBytes to end exactly at the range end. The
      // final vector starts at an arbitrary word, so it always uses unaligned accesses.
      var done = asm.DefineLabel();
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width / 2 - 1);
      asm.Jz(done);
      asm.Shl(Reg.CX, 1);
      asm.Mov(Reg.AX, width);
      asm.Sub(Reg.AX, Reg.CX);
      asm.Sub(Reg.BX, Reg.AX);
      asm.Sub(Reg.SI, Reg.AX);
      asm.Sub(Reg.DI, Reg.AX);
      EmitVectorStep(asm, width, vector, packed, vectorOperation, false);
      asm.MarkLabel(done);
      if (width == 8)
        asm.Emms();
      asm.Ret();
      asm.MarkLabel(finish);                        // shorter than one vector
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width / 2 - 1);
      asm.Jmp(tail);
      return;
    }
    if (width == 8)
      asm.Emms();
    asm.MarkLabel(finish);
    asm.Pop(Reg.CX);
    asm.And(Reg.CX, width / 2 - 1);
    asm.Jmp(tail);
  }

  private static void EmitVectorStep(Assembler asm, int width, Reg vector, byte packed,
      Action<Assembler, Reg>? vectorOperation, bool isAligned) {
    switch (width) {
      case 64 when isAligned:
        asm.Vmovdqa512(vector, Mem.At(Reg.BX));
        asm.EvexPacked(packed, vector, vector, Mem.At(Reg.SI));
        asm.Vmovdqa512Store(Mem.At(Reg.DI), vector);
        break;
      case 64:
        asm.Vmovdqu512(vector, Mem.At(Reg.BX));
        asm.EvexPacked(packed, vector, vector, Mem.At(Reg.SI));
        asm.Vmovdqu512Store(Mem.At(Reg.DI), vector);
        break;
      case 32 when isAligned:
        asm.Vmovdqa(vector, Mem.At(Reg.BX));
        asm.VexPacked(packed, vector, vector, Mem.At(Reg.SI));
        asm.VmovdqaStore(Mem.At(Reg.DI), vector);
        break;
      case 32:
        asm.Vmovdqu(vector, Mem.At(Reg.BX));
        asm.VexPacked(packed, vector, vector, Mem.At(Reg.SI));
        asm.VmovdquStore(Mem.At(Reg.DI), vector);
        break;
      case 16 when isAligned:
        asm.Movdqa(vector, Mem.At(Reg.BX));
        if (vectorOperation is not null)
          vectorOperation(asm, vector);
        else if (packed == 0)
          EmitVectorAbs(asm, vector, Reg.XMM1);
        else
          asm.EmitPacked(packed, vector, Mem.At(Reg.SI));
        asm.MovdqaStore(Mem.At(Reg.DI), vector);
        break;
      case 16:
        asm.Movdqu(vector, Mem.At(Reg.BX));
        if (vectorOperation is not null)
          vectorOperation(asm, vector);
        else if (packed == 0)
          EmitVectorAbs(asm, vector, Reg.XMM1);
        else {
          // Legacy SSE2 arithmetic memory operands also require alignment; MOVDQU alone
          // on the first input cannot make the second input safe.
          asm.Movdqu(Reg.XMM1, Mem.At(Reg.SI));
          asm.EmitPacked(packed, vector, Reg.XMM1);
        }
        asm.MovdquStore(Mem.At(Reg.DI), vector);
        break;
      default:
        asm.Movq(vector, Mem.At(Reg.BX));
        if (vectorOperation is not null)
          vectorOperation(asm, vector);
        else if (packed == 0)
          EmitVectorAbs(asm, vector, Reg.MM1);
        else if (packed is 0xEA or 0xEE)
          EmitMmxMinMax(asm, packed == 0xEE);
        else
          asm.EmitPacked(packed, vector, Mem.At(Reg.SI));
        asm.MovqStore(Mem.At(Reg.DI), vector);
        break;
    }
  }

  private static void EmitScalarElement(Assembler asm, Action<Assembler> scalar) {
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    scalar(asm);
    asm.Mov(Mem.Word(Reg.DI), Reg.AX);
    asm.Add(Reg.BX, 2);
    asm.Add(Reg.SI, 2);
    asm.Add(Reg.DI, 2);
  }

  private void EmitPacked8(Assembler asm) {
    this.EmitPackedByteKernel(asm, "rt_packed8_half_add", subtract: false, half: true);
    this.EmitPackedByteKernel(asm, "rt_packed8_add_wide", subtract: false, half: false);
    this.EmitPackedByteKernel(asm, "rt_packed8_sub_wide", subtract: true, half: false);
  }

  /// <summary>O0148: unsigned byte lanes, with a wrap-correct word path and a byte scalar tail.</summary>
  private void EmitPackedByteKernel(Assembler asm, string label, bool subtract, bool half) {
    asm.MarkLabel(label);
    // AVX-512F alone does not provide byte/word EVEX instructions. Use the existing SSE2 subset.
    var width = Math.Min(16, this.Target.PackedIntegerWidthBytes);
    if (width > 0) {
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);
      for (var k = 0; k < (width == 16 ? 4 : 3); ++k)
        asm.Shr(Reg.CX, 1);
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      var registers = width == 16
        ? new[] { Reg.XMM0, Reg.XMM1, Reg.XMM2, Reg.XMM3, Reg.XMM4, Reg.XMM5 }
        : new[] { Reg.MM0, Reg.MM1, Reg.MM2, Reg.MM3, Reg.MM4, Reg.MM5 };
      var mask = registers[4];
      var zero = registers[5];
      asm.EmitPacked(0x74, mask, mask);             // PCMPEQB: all ones
      if (half)
        asm.EmitPacked(0xFC, mask, mask);           // PADDB: FE in every byte
      else {
        asm.EmitPackedShiftImm(0x71, 2, mask, 8);  // PSRLW: 00FF in every word
        asm.EmitPacked(0xEF, zero, zero);           // PXOR
      }
      asm.MarkLabel(top);
      if (width == 16) {
        asm.Movdqu(registers[0], Mem.At(Reg.BX));
        asm.Movdqu(registers[1], Mem.At(Reg.SI));
      } else {
        asm.Movq(registers[0], Mem.At(Reg.BX));
        asm.Movq(registers[1], Mem.At(Reg.SI));
      }
      if (half)
        EmitHalfByteAdd(asm, registers[0], registers[1], mask);
      else
        EmitWidenedByteArithmetic(asm, registers, subtract, width == 16);
      if (width == 16)
        asm.MovdquStore(Mem.At(Reg.DI), registers[0]);
      else
        asm.MovqStore(Mem.At(Reg.DI), registers[0]);
      asm.Add(Reg.BX, width);
      asm.Add(Reg.SI, width);
      asm.Add(Reg.DI, width);
      asm.Loop(top);
      if (width == 8)
        asm.Emms();
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width - 1);
    }
    EmitByteTail(asm, subtract, half);
  }

  private static void EmitHalfByteAdd(Assembler asm, Reg left, Reg right, Reg mask) {
    // A word shift would otherwise move the upper byte's low bit into the lower byte.
    asm.EmitPacked(0xDB, left, mask);
    asm.EmitPacked(0xDB, right, mask);
    asm.EmitPackedShiftImm(0x71, 2, left, 1);
    asm.EmitPackedShiftImm(0x71, 2, right, 1);
    asm.EmitPacked(0xFC, left, right);
  }

  private static void EmitWidenedByteArithmetic(Assembler asm, Reg[] registers, bool subtract, bool xmm) {
    var (left, right, highLeft, highRight, mask, zero) =
      (registers[0], registers[1], registers[2], registers[3], registers[4], registers[5]);
    if (xmm) {
      asm.Movdqa(highLeft, left);
      asm.Movdqa(highRight, right);
    } else {
      asm.Movq(highLeft, left);
      asm.Movq(highRight, right);
    }
    asm.EmitPacked(0x60, left, zero);              // PUNPCKLBW
    asm.EmitPacked(0x60, right, zero);
    asm.EmitPacked(0x68, highLeft, zero);          // PUNPCKHBW
    asm.EmitPacked(0x68, highRight, zero);
    byte opcode = subtract ? (byte)0xF9 : (byte)0xFD;
    asm.EmitPacked(opcode, left, right);
    asm.EmitPacked(opcode, highLeft, highRight);
    // Modulo 256 before the saturating pack: carry and borrow must not clamp.
    asm.EmitPacked(0xDB, left, mask);
    asm.EmitPacked(0xDB, highLeft, mask);
    asm.EmitPacked(0x67, left, highLeft);
  }

  private static void EmitByteTail(Assembler asm, bool subtract, bool half) {
    var done = asm.DefineLabel();
    var top = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(top);
    asm.Mov(Reg.AL, Mem.Byte(Reg.BX));
    asm.Mov(Reg.DL, Mem.Byte(Reg.SI));
    if (half) {
      asm.Shr(Reg.AL, 1);
      asm.Shr(Reg.DL, 1);
    }
    if (subtract)
      asm.Sub(Reg.AL, Reg.DL);
    else
      asm.Add(Reg.AL, Reg.DL);
    asm.Mov(Mem.Byte(Reg.DI), Reg.AL);
    asm.Inc(Reg.BX);
    asm.Inc(Reg.SI);
    asm.Inc(Reg.DI);
    asm.Loop(top);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private static void _EmitMaskedWordTail(Assembler asm, byte packed) {
    var done = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    // CX is 1..31. One low mask bit per remaining word, without a shift by 32.
    asm.Mov(Reg.EAX, 1);
    asm.Shl(Reg.EAX, Reg.CL);
    asm.Dec(Reg.EAX);
    asm.Kmovd(1, Reg.EAX);
    asm.Vmovdqu16Masked(Reg.ZMM0, Mem.At(Reg.BX), 1);
    asm.Vmovdqu16Masked(Reg.ZMM1, Mem.At(Reg.SI), 1);
    asm.EvexPacked(packed, Reg.ZMM0, Reg.ZMM0, Reg.ZMM1);
    asm.Vmovdqu16MaskedStore(Mem.At(Reg.DI), Reg.ZMM0, 1);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private static void EmitPackedVector(Assembler asm, int width, Reg vector, byte packed, bool overlap) {
    switch (width) {
      case 64:
        asm.Vmovdqu512(vector, Mem.At(Reg.BX));
        asm.EvexPacked(packed, vector, vector, Mem.At(Reg.SI));
        asm.Vmovdqu512Store(Mem.At(Reg.DI), vector);
        break;
      case 32:
        asm.Vmovdqu(vector, Mem.At(Reg.BX));
        asm.VexPacked(packed, vector, vector, Mem.At(Reg.SI));
        asm.VmovdquStore(Mem.At(Reg.DI), vector);
        break;
      case 16:
        asm.Movdqu(vector, Mem.At(Reg.BX));
        // Legacy SSE2 packed memory operands require alignment; the final vector
        // starts at an arbitrary word, so load the second operand explicitly.
        if (overlap) {
          asm.Movdqu(Reg.XMM1, Mem.At(Reg.SI));
          asm.EmitPacked(packed, vector, Reg.XMM1);
        } else
          asm.EmitPacked(packed, vector, Mem.At(Reg.SI));
        asm.MovdquStore(Mem.At(Reg.DI), vector);
        break;
      default:
        asm.Movq(vector, Mem.At(Reg.BX));
        asm.EmitPacked(packed, vector, Mem.At(Reg.SI));
        asm.MovqStore(Mem.At(Reg.DI), vector);
        break;
    }
  }
}
