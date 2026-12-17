using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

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
  /// O0074 byte and dword lanes: PADDB/PSUBB and PADDD/PSUBD, with the bitwise ops shared. The dword
  /// tail uses two 16-bit halves so the baseline runtime-trimming probe needs no 386 opcodes.
  /// </summary>
  private static readonly (string Suffix, byte ByteOpcode, byte DwordOpcode, Action<Assembler> ByteOp,
    Action<Assembler> LowOp, Action<Assembler> HighOp)[] _widePackedKernels = [
    ("add", 0xFC, 0xFE, a => a.Add(Reg.AL, Mem.Byte(Reg.SI)), a => a.Add(Reg.AX, Mem.Word(Reg.SI)),
      a => a.Adc(Reg.DX, Mem.Word(Reg.SI, 2))),
    ("sub", 0xF8, 0xFA, a => a.Sub(Reg.AL, Mem.Byte(Reg.SI)), a => a.Sub(Reg.AX, Mem.Word(Reg.SI)),
      a => a.Sbb(Reg.DX, Mem.Word(Reg.SI, 2))),
    ("and", 0xDB, 0xDB, a => a.And(Reg.AL, Mem.Byte(Reg.SI)), a => a.And(Reg.AX, Mem.Word(Reg.SI)),
      a => a.And(Reg.DX, Mem.Word(Reg.SI, 2))),
    ("or", 0xEB, 0xEB, a => a.Or(Reg.AL, Mem.Byte(Reg.SI)), a => a.Or(Reg.AX, Mem.Word(Reg.SI)),
      a => a.Or(Reg.DX, Mem.Word(Reg.SI, 2))),
    ("xor", 0xEF, 0xEF, a => a.Xor(Reg.AL, Mem.Byte(Reg.SI)), a => a.Xor(Reg.AX, Mem.Word(Reg.SI)),
      a => a.Xor(Reg.DX, Mem.Word(Reg.SI, 2))),
  ];

  /// <summary>Every O0074 kernel name without a width suffix; the ABI registers each per O0272 width.</summary>
  internal static IEnumerable<(string Label, PackedKernelKind Kind)> WiderPackedKernels() {
    foreach (var (label, packed, _) in _packedKernels) {
      yield return (label + "_scalar", PackedKernelKind.Broadcast);
      // O0145's rt_packed16_sum owns the wrapping word sum
      if (packed is 0xDB or 0xEB or 0xEF)
        yield return (label + "_reduce", PackedKernelKind.Reduction);
    }
    foreach (var (suffix, _, _, _, _, _) in _widePackedKernels) {
      yield return ($"rt_packed8_{suffix}", PackedKernelKind.Elementwise);
      yield return ($"rt_packed32_{suffix}", PackedKernelKind.Elementwise);
    }
    yield return ("rt_packed16_max", PackedKernelKind.Elementwise);
    yield return ("rt_packed16_min", PackedKernelKind.Elementwise);
  }

  /// <summary>The register contract of an O0074 kernel.</summary>
  internal enum PackedKernelKind { Elementwise, Broadcast, Reduction }

  /// <summary>
  /// R4 packed kernels, the target half of <c>Ir.Passes.PackedLoopVectorization</c>:
  /// <c>c(i) = a(i) OP b(i)</c> for CX 16-bit elements, DI -&gt; c, BX -&gt; a, SI -&gt; b, all in DS.
  ///
  /// <para>
  /// Each runs as many whole vectors as fit through the selected register - ZMM, YMM, XMM or MMX -
  /// then the remaining elements in a masked vector on AVX-512BW, one word at a time otherwise, or
  /// as an overlapping final vector for proven disjoint ranges. Every packed op is per-lane and wraps
  /// exactly like its scalar instruction, so the result is the loop's. MMX shares the x87 register file and is released with
  /// EMMS before returning; the wider registers are not the FPU's. A target without SIMD still gets the
  /// routine, as the scalar loop alone: the section's labels have to exist for the runtime trimmer's
  /// probe, which emits the runtime for the baseline CPU.
  /// </para>
  /// </summary>
  private void EmitPacked16(Assembler asm) {
    this.EmitPackedSum(asm);
    this.EmitPacked16AtWidth(asm, "", this.Target.PackedIntegerWidthBytes);
  }

  // O0272: separate sections allow the runtime trimmer to keep ordinary, unprofiled binaries unchanged.
  // Emit labels even during its baseline probe; the optimizer only selects supported widths.
  private void EmitPacked16Width16(Assembler asm)
    => this.EmitWidthKernels(asm, "_w16", this.Target.PackedIntegerWidthBytes >= 16 ? 16 : 0);

  private void EmitPacked16Width32(Assembler asm)
    => this.EmitWidthKernels(asm, "_w32", this.Target.PackedIntegerWidthBytes >= 32 ? 32 : 0);

  private void EmitWidthKernels(Assembler asm, string suffix, int width) {
    foreach (var (label, packed, scalar) in _packedKernels)
      this.EmitPackedKernel(asm, label + suffix, packed, scalar, width);
    EmitWiderPackedKernels(asm, suffix, width, includeBytes: true);
    EmitCheckedKernel(asm, "rt_packed16_add_checked" + suffix, "rt_packed16_add" + suffix,
      a => a.Add(Reg.AX, Mem.Word(Reg.SI)));
    EmitCheckedKernel(asm, "rt_packed16_sub_checked" + suffix, "rt_packed16_sub" + suffix,
      a => a.Sub(Reg.AX, Mem.Word(Reg.SI)));
  }

  /// <summary>
  /// O0074's kernels at one width: the word operations against one invariant word, the associative
  /// word reductions, byte and dword lanes and signed-word min/max. At the full width the byte
  /// kernels are the packed8 section's, which carries the SWAR body on targets without packed integers.
  /// </summary>
  private static void EmitWiderPackedKernels(Assembler asm, string suffix, int width, bool includeBytes) {
    foreach (var (label, packed, _) in _packedKernels) {
      EmitWidePackedKernel(asm, label + "_scalar" + suffix, packed, a => EmitWordScalar(a, packed), width,
        broadcast: true);
      if (packed is 0xDB or 0xEB or 0xEF)
        EmitPackedReduction(asm, label + "_reduce" + suffix, packed, width);
    }
    foreach (var (name, byteOpcode, dwordOpcode, byteOp, lowOp, highOp) in _widePackedKernels) {
      if (includeBytes)
        EmitWidePackedKernel(asm, $"rt_packed8_{name}{suffix}", byteOpcode, byteOp, width, elementBytes: 1);
      EmitWidePackedKernel(asm, $"rt_packed32_{name}{suffix}", dwordOpcode, lowOp, width, elementBytes: 4, high: highOp);
    }
    // At the full width these are O0150's packed16_minmax kernels: one definition per label.
    if (suffix.Length == 0)
      return;
    EmitWidePackedKernel(asm, "rt_packed16_max" + suffix, 0xEE, a => SelectWord(a, maximum: true), width);
    EmitWidePackedKernel(asm, "rt_packed16_min" + suffix, 0xEA, a => SelectWord(a, maximum: false), width);
  }

  private void EmitPacked16AtWidth(Assembler asm, string suffix, int width) {
    // The baseline optimized probe must bind every variant; unsupported variants are scalar there.
    // Unoptimized images never call the narrower variants and need not carry them.
    if (suffix.Length != 0 && !this.EnableTargetOptimizations)
      return;
    width = Math.Min(width, this.Target.PackedIntegerWidthBytes);
    foreach (var (label, packed, scalar) in _packedKernels) {
      this.EmitPackedKernel(asm, label + suffix, packed, scalar, width);
      // O0152 versions same-segment streams only at the target's full width.
      if (suffix.Length == 0)
        EmitSegmentKernel(asm, label);
    }
    if (suffix.Length == 0)
      EmitWiderPackedKernels(asm, suffix, width, includeBytes: false);
    EmitCheckedKernel(asm, "rt_packed16_add_checked" + suffix, "rt_packed16_add" + suffix,
      a => a.Add(Reg.AX, Mem.Word(Reg.SI)));
    EmitCheckedKernel(asm, "rt_packed16_sub_checked" + suffix, "rt_packed16_sub" + suffix,
      a => a.Sub(Reg.AX, Mem.Word(Reg.SI)));
  }

  /// <summary>O0258 lives in its own trim section; unrelated binary kernels do not retain it.</summary>
  private void EmitPackedAbs16(Assembler asm) {
    this.EmitPackedKernel(asm, "rt_packed16_abs", null, a => {
      // A full faithful runtime can still provide the symbol to a linked object, without
      // embedding either the SIMD kernel or the optimized scalar ABS instruction pattern.
      var nonNegative = a.DefineLabel();
      a.Test(Reg.AX, Reg.AX);
      a.Jns(nonNegative);
      a.Neg(Reg.AX);
      a.MarkLabel(nonNegative);
    }, this.Target.PackedIntegerWidthBytes);
  }

  /// <summary>O0150: packed comparisons produce BASIC's sign-extended truth words.</summary>
  private void EmitPacked16Compare(Assembler asm) {
    // AVX-512 comparisons target mask registers rather than vector registers. SSE2 still
    // provides the exact word-mask representation without requiring AVX-512BW mask expansion.
    var width = this.Target.PackedIntegerWidthBytes == 64 ? 16 : this.Target.PackedIntegerWidthBytes;
    this.EmitPackedKernel(asm, "rt_packed16_eq", 0x75, a => EmitScalarComparison(a, true), width);
    this.EmitPackedKernel(asm, "rt_packed16_gt", 0x65, a => EmitScalarComparison(a, false), width);
  }

  /// <summary>
  /// O0150/O0074: signed-word min/max at the full width. PMINSW/PMAXSW need SSE even in their MMX
  /// encodings, so plain MMX selects with a PCMPGTW mask instead.
  /// </summary>
  private void EmitPacked16MinMax(Assembler asm) {
    var width = this.Target.PackedIntegerWidthBytes;
    this.EmitPackedKernel(asm, "rt_packed16_min", 0xEA, a => SelectWord(a, maximum: false), width);
    this.EmitPackedKernel(asm, "rt_packed16_max", 0xEE, a => SelectWord(a, maximum: true), width);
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

  private static void SelectWord(Assembler asm, bool maximum) {
    var keep = asm.DefineLabel();
    asm.Cmp(Reg.AX, Mem.Word(Reg.SI));
    if (maximum)
      asm.Jge(keep);
    else
      asm.Jle(keep);
    asm.Mov(Reg.AX, Mem.Word(Reg.SI));
    asm.MarkLabel(keep);
  }

  // Original MMX has PCMPGTW and the mask operations, but not SSE's PMAXSW/PMINSW.
  private static void EmitMmxSelection(Assembler asm, Mem right, bool maximum) {
    asm.Movq(Reg.MM1, right);
    asm.Movq(Reg.MM2, maximum ? Reg.MM0 : Reg.MM1);
    asm.EmitPacked(0x65, Reg.MM2, maximum ? Reg.MM1 : Reg.MM0);
    asm.EmitPacked(0xDB, Reg.MM0, Reg.MM2); // a AND mask
    asm.EmitPacked(0xDF, Reg.MM2, Reg.MM1); // NOT mask AND b
    asm.EmitPacked(0xEB, Reg.MM0, Reg.MM2);
  }

  private static void EmitWordScalar(Assembler asm, byte opcode) {
    switch (opcode) {
      case 0xFD: asm.Add(Reg.AX, Reg.SI); break;
      case 0xF9: asm.Sub(Reg.AX, Reg.SI); break;
      case 0xDB: asm.And(Reg.AX, Reg.SI); break;
      case 0xEB: asm.Or(Reg.AX, Reg.SI); break;
      case 0xEF: asm.Xor(Reg.AX, Reg.SI); break;
      case 0xD5: asm.Imul(Reg.SI); break;
      default: throw new ArgumentOutOfRangeException(nameof(opcode));
    }
  }

  /// <summary>
  /// O0074 word reduction: BX -&gt; source, DI = seed, CX = element count, answer in AX. The first whole
  /// vector supplies the partial lanes (so AND needs no identity), the lanes fold into the seed, and
  /// the remainder follows one word at a time.
  /// </summary>
  private static void EmitPackedReduction(Assembler asm, string label, byte packed, int width) {
    asm.MarkLabel(label);
    asm.Mov(Reg.AX, Reg.DI);
    if (width > 0) {
      var (vector, other) = width switch {
        64 => (Reg.ZMM0, Reg.ZMM1),
        32 => (Reg.YMM0, Reg.YMM1),
        16 => (Reg.XMM0, Reg.XMM1),
        _ => (Reg.MM0, Reg.MM1),
      };
      var tail = asm.DefineLabel();
      var fold = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);
      for (var lanes = width / 2; lanes > 1; lanes >>= 1)
        asm.Shr(Reg.CX, 1);
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      LoadVector(asm, width, vector, Mem.At(Reg.BX));
      asm.Add(Reg.BX, width);
      asm.Dec(Reg.CX);
      asm.Jz(fold);
      asm.MarkLabel(top);
      LoadVector(asm, width, other, Mem.At(Reg.BX));
      if (width == 64)
        asm.EvexPacked(packed, vector, vector, other);
      else if (width == 32)
        asm.VexPacked(packed, vector, vector, other);
      else
        asm.EmitPacked(packed, vector, other);
      asm.Add(Reg.BX, width);
      asm.Loop(top);
      asm.MarkLabel(fold);
      asm.Push(Reg.BP);
      asm.Sub(Reg.SP, width);
      asm.Mov(Reg.BP, Reg.SP);
      StoreVector(asm, width, Mem.At(Reg.BP), vector);
      for (var offset = 0; offset < width; offset += 2)
        FoldWord(asm, packed, Mem.Word(Reg.BP, offset));
      asm.Add(Reg.SP, width);
      asm.Pop(Reg.BP);
      if (width == 8)
        asm.Emms();
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width / 2 - 1);
    }
    var done = asm.DefineLabel();
    var word = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(word);
    FoldWord(asm, packed, Mem.Word(Reg.BX));
    asm.Add(Reg.BX, 2);
    asm.Loop(word);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private static void FoldWord(Assembler asm, byte opcode, Mem source) {
    switch (opcode) {
      case 0xFD: asm.Add(Reg.AX, source); break;
      case 0xDB: asm.And(Reg.AX, source); break;
      case 0xEB: asm.Or(Reg.AX, source); break;
      case 0xEF: asm.Xor(Reg.AX, source); break;
      default: throw new ArgumentOutOfRangeException(nameof(opcode));
    }
  }

  private static void LoadVector(Assembler asm, int width, Reg destination, Mem source) {
    switch (width) {
      case 64: asm.Vmovdqu512(destination, source); break;
      case 32: asm.Vmovdqu(destination, source); break;
      case 16: asm.Movdqu(destination, source); break;
      default: asm.Movq(destination, source); break;
    }
  }

  private static void StoreVector(Assembler asm, int width, Mem destination, Reg source) {
    switch (width) {
      case 64: asm.Vmovdqu512Store(destination, source); break;
      case 32: asm.VmovdquStore(destination, source); break;
      case 16: asm.MovdquStore(destination, source); break;
      default: asm.MovqStore(destination, source); break;
    }
  }

  // O0074: byte, dword, broadcast and selection lanes. The word kernels above keep their O0251
  // alignment entries and O0152 segment twins; these generalized ones carry neither.
  private static void EmitWidePackedKernel(Assembler asm, string label, byte packed, Action<Assembler> scalar, int width,
      int elementBytes = 2, Action<Assembler>? high = null, bool broadcast = false) {
    asm.MarkLabel(label);
    if (width > 0) {
      var (vector, laneShift) = width switch {
        64 => (Reg.ZMM0, 5),
        32 => (Reg.YMM0, 4),
        16 => (Reg.XMM0, 3),
        _ => (Reg.MM0, 2),
      };
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      // A word repeated on the stack gives every target the same broadcast without newer instructions.
      // BP addresses SS, and the original frame pointer is restored before the scalar tail.
      if (broadcast) {
        asm.Push(Reg.BP);
        for (var k = 0; k < width / 2; ++k)
          asm.Push(Reg.SI);
        asm.Mov(Reg.BP, Reg.SP);
      }
      var rhs = Mem.At(broadcast ? Reg.BP : Reg.SI);
      asm.Push(Reg.CX);                            // the element count, for the tail
      laneShift += elementBytes == 1 ? 1 : elementBytes == 4 ? -1 : 0;
      for (var k = 0; k < laneShift; ++k)
        asm.Shr(Reg.CX, 1);                         // whole vectors
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      asm.MarkLabel(top);
      switch (width) {
        case 64:
          asm.Vmovdqu512(vector, Mem.At(Reg.BX));
          asm.EvexPacked(packed, vector, vector, rhs);
          asm.Vmovdqu512Store(Mem.At(Reg.DI), vector);
          break;
        case 32:
          asm.Vmovdqu(vector, Mem.At(Reg.BX));
          asm.VexPacked(packed, vector, vector, rhs);
          asm.VmovdquStore(Mem.At(Reg.DI), vector);
          break;
        case 16:
          // a legacy-SSE memory operand must be 16-byte aligned; the arrays need not be
          asm.Movdqu(vector, Mem.At(Reg.BX));
          asm.Movdqu(Reg.XMM1, rhs);
          asm.EmitPacked(packed, vector, Reg.XMM1);
          asm.MovdquStore(Mem.At(Reg.DI), vector);
          break;
        default:
          asm.Movq(vector, Mem.At(Reg.BX));
          if (packed is 0xEE or 0xEA)
            EmitMmxSelection(asm, rhs, packed == 0xEE);
          else
            asm.EmitPacked(packed, vector, rhs);
          asm.MovqStore(Mem.At(Reg.DI), vector);
          break;
      }
      asm.Add(Reg.BX, width);
      if (!broadcast)
        asm.Add(Reg.SI, width);
      asm.Add(Reg.DI, width);
      asm.Loop(top);
      if (width == 8)
        asm.Emms();                                 // MMX aliases the x87 stack
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      if (broadcast) {
        asm.Add(Reg.SP, width);
        asm.Pop(Reg.BP);
      }
      asm.And(Reg.CX, (width / elementBytes) - 1);  // the elements no whole vector covered
    }

    var done = asm.DefineLabel();
    var word = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(word);
    if (elementBytes == 1) {
      asm.Mov(Reg.AL, Mem.Byte(Reg.BX));
      scalar(asm);
      asm.Mov(Mem.Byte(Reg.DI), Reg.AL);
    } else {
      asm.Mov(Reg.AX, Mem.Word(Reg.BX));
      if (elementBytes == 4)
        asm.Mov(Reg.DX, Mem.Word(Reg.BX, 2));
      scalar(asm);
      high?.Invoke(asm);
      asm.Mov(Mem.Word(Reg.DI), Reg.AX);
      if (elementBytes == 4)
        asm.Mov(Mem.Word(Reg.DI, 2), Reg.DX);
    }
    asm.Add(Reg.BX, elementBytes);
    if (!broadcast)
      asm.Add(Reg.SI, elementBytes);
    asm.Add(Reg.DI, elementBytes);
    asm.Loop(word);
    asm.MarkLabel(done);
    asm.Ret();
  }

  // The caller has proved that all three ranges are in the same segment and do not wrap.
  // The existing packed kernel only touches its three streams; stack operations still use SS.
  private static void EmitSegmentKernel(Assembler asm, string plain) {
    asm.MarkLabel(plain + "_segment");
    asm.Push(Reg.DS);
    asm.Mov(Reg.DS, Reg.DX);
    asm.Call(asm.Lbl(plain));
    asm.Pop(Reg.DS);
    asm.Ret();
  }

  private void EmitPackedKernel(Assembler asm, string label, Action<Assembler> scalar, int width,
      Action<Assembler, Reg> vectorOperation)
    => this.EmitPackedKernel(asm, label, 0, scalar, width, vectorOperation);

  /// <summary>
  /// One word kernel: DI -&gt; c, BX -&gt; a, SI -&gt; b, CX words. A null opcode is O0258's absolute
  /// value; a vector operation replaces the opcode for the O0150 mask kernels. Spans that would wrap
  /// an offset stay scalar. O0251 enters the aligned loop at once when all three linear addresses are
  /// aligned (or at <c>label_aligned</c> when the caller proved it); O0139 otherwise peels words while
  /// the residues agree. AVX-512BW finishes with a masked vector (O0254); the overlap twin (O0255)
  /// ends with one unaligned vector that rewrites the last words.
  /// </summary>
  private void EmitPackedKernel(Assembler asm, string label, byte? packed, Action<Assembler> scalar, int width,
      Action<Assembler, Reg>? vectorOperation = null, bool overlap = false) {
    asm.MarkLabel(label);
    // O0258 ABS has no wide packed form here: XMM at most, and only in optimizing images.
    if (packed is null && vectorOperation is null)
      width = this.EnableTargetOptimizations ? Math.Min(16, width) : 0;
    // The baseline runtime probe must see every named entry, even without SIMD.
    if (width < 16 && !overlap)
      asm.MarkLabel(label + "_aligned");
    var tail = asm.DefineLabel();
    if (width > 0) {
      // O0254: AVX-512BW finishes the plain lane-local kernels with one masked vector.
      // A failed segment guard still takes the scalar loop.
      var maskedTail = width == 64 && vectorOperation is null && packed is not (null or 0) && !overlap;
      var vectorTail = maskedTail ? asm.DefineLabel() : tail;
      EmitSegmentGuard(asm, tail);
      var unaligned = asm.DefineLabel();
      if (width >= 16) {
        var aligned = asm.DefineLabel();
        EmitPackedAlignmentTest(asm, width);
        asm.Jz(aligned);
        EmitAlignmentPeel(asm, width, scalar, unaligned, vectorTail);
        asm.MarkLabel(aligned);
        if (!overlap)
          asm.MarkLabel(label + "_aligned");
        this.EmitWholeVectors(asm, width, packed, vectorOperation, true, overlap, vectorTail);
      } else
        EmitAlignmentPeel(asm, width, scalar, unaligned, vectorTail);
      asm.MarkLabel(unaligned);
      this.EmitWholeVectors(asm, width, packed, vectorOperation, false, overlap, vectorTail);
      if (maskedTail) {
        asm.MarkLabel(vectorTail);
        _EmitMaskedWordTail(asm, packed!.Value);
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

  private void EmitWholeVectors(Assembler asm, int width, byte? packed,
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
    this.EmitVectorStep(asm, width, vector, packed, vectorOperation, isAligned);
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
      this.EmitVectorStep(asm, width, vector, packed, vectorOperation, false);
      asm.MarkLabel(done);
      if (width == 8)
        asm.Emms();
      else if (width >= 32)
        asm.VzeroUpper();                           // avoid a transition into legacy SSE
      asm.Ret();
      asm.MarkLabel(finish);                        // shorter than one vector
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width / 2 - 1);
      asm.Jmp(tail);
      return;
    }
    if (width == 8)
      asm.Emms();                                   // MMX aliases the x87 stack
    else if (width >= 32)
      asm.VzeroUpper();                             // avoid a transition into legacy SSE
    asm.MarkLabel(finish);
    asm.Pop(Reg.CX);
    asm.And(Reg.CX, width / 2 - 1);
    asm.Jmp(tail);
  }

  private void EmitVectorStep(Assembler asm, int width, Reg vector, byte? packed,
      Action<Assembler, Reg>? vectorOperation, bool isAligned) {
    switch (width) {
      case 64 when isAligned:
        asm.Vmovdqa512(vector, Mem.At(Reg.BX));
        asm.EvexPacked(packed!.Value, vector, vector, Mem.At(Reg.SI));
        asm.Vmovdqa512Store(Mem.At(Reg.DI), vector);
        break;
      case 64:
        asm.Vmovdqu512(vector, Mem.At(Reg.BX));
        asm.EvexPacked(packed!.Value, vector, vector, Mem.At(Reg.SI));
        asm.Vmovdqu512Store(Mem.At(Reg.DI), vector);
        break;
      case 32 when isAligned:
        asm.Vmovdqa(vector, Mem.At(Reg.BX));
        asm.VexPacked(packed!.Value, vector, vector, Mem.At(Reg.SI));
        asm.VmovdqaStore(Mem.At(Reg.DI), vector);
        break;
      case 32:
        asm.Vmovdqu(vector, Mem.At(Reg.BX));
        asm.VexPacked(packed!.Value, vector, vector, Mem.At(Reg.SI));
        asm.VmovdquStore(Mem.At(Reg.DI), vector);
        break;
      case 16 when isAligned:
        asm.Movdqa(vector, Mem.At(Reg.BX));
        if (vectorOperation is not null)
          vectorOperation(asm, vector);
        else if (packed is { } opcode)
          asm.EmitPacked(opcode, vector, Mem.At(Reg.SI));
        else
          this.EmitPackedOperation(asm, null, vector);
        asm.MovdqaStore(Mem.At(Reg.DI), vector);
        break;
      case 16:
        asm.Movdqu(vector, Mem.At(Reg.BX));
        if (vectorOperation is not null)
          vectorOperation(asm, vector);
        else
          this.EmitPackedOperation(asm, packed, vector);
        asm.MovdquStore(Mem.At(Reg.DI), vector);
        break;
      default:
        asm.Movq(vector, Mem.At(Reg.BX));
        if (vectorOperation is not null)
          vectorOperation(asm, vector);
        else if (packed is 0xEA or 0xEE)
          EmitMmxSelection(asm, Mem.At(Reg.SI), packed == 0xEE);
        else
          this.EmitPackedOperation(asm, packed, vector);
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

  /// <summary>Word pack or byte saturation, followed by a byte-exact scalar tail.</summary>
  private void EmitSaturatingPack(Assembler asm, string label, bool signed, int sourceBytes = 2,
      byte byteOperation = 0, bool subtract = false) {
    // These kernels are only referenced by the optimizing native pipeline. Leave faithful
    // untrimmed runtime images unchanged; the trimmer's probe enables optimizations.
    if (!this.EnableTargetOptimizations)
      return;
    asm.MarkLabel(label);
    // Wider VPACK forms operate in independent 128-bit lanes, not in source-array order.
    // Use the contiguous SSE2 form on those targets too, until a wider permutation is costed.
    var width = Math.Min(16, this.Target.PackedIntegerWidthBytes);
    if (width > 0) {
      var (first, second, bias) = width == 16 ? (Reg.XMM0, Reg.XMM1, Reg.XMM2) : (Reg.MM0, Reg.MM1, Reg.MM2);
      var top = asm.DefineLabel();
      var tail = asm.DefineLabel();
      asm.Push(Reg.CX);
      for (var lanes = width; lanes > 1; lanes >>= 1)
        asm.Shr(Reg.CX, 1);
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);

      // Replicate SI's low word; the undefined upper half of ESI is discarded by the first unpack.
      if (width == 16)
        asm.MovdX(bias, Reg.ESI);
      else
        asm.Movd(bias, Reg.ESI);
      if (sourceBytes == 1)
        asm.EmitPacked(0x60, bias, bias); // PUNPCKLBW
      asm.EmitPacked(0x61, bias, bias); // PUNPCKLWD
      asm.EmitPacked(0x62, bias, bias); // PUNPCKLDQ
      if (width == 16)
        asm.EmitPacked(0x6C, bias, bias); // PUNPCKLQDQ

      asm.MarkLabel(top);
      if (width == 16) {
        asm.Movdqu(first, Mem.At(Reg.BX));
        if (sourceBytes == 2)
          asm.Movdqu(second, Mem.At(Reg.BX, width));
      } else {
        asm.Movq(first, Mem.At(Reg.BX));
        if (sourceBytes == 2)
          asm.Movq(second, Mem.At(Reg.BX, width));
      }
      if (sourceBytes == 2) {
        asm.EmitPacked(0xFD, first, bias); // PADDW: wrap before saturation
        asm.EmitPacked(0xFD, second, bias);
        asm.EmitPacked(signed ? (byte)0x63 : (byte)0x67, first, second);
      } else
        asm.EmitPacked(byteOperation, first, bias);
      if (width == 16)
        asm.MovdquStore(Mem.At(Reg.DI), first);
      else
        asm.MovqStore(Mem.At(Reg.DI), first);
      asm.Add(Reg.BX, sourceBytes * width);
      asm.Add(Reg.DI, width);
      asm.Loop(top);
      if (width == 8)
        asm.Emms();
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width - 1);
    }
    EmitSaturatingPackTail(asm, signed, sourceBytes, subtract);
  }

  private static void EmitSaturatingPackTail(Assembler asm, bool signed, int sourceBytes, bool subtract) {
    var top = asm.DefineLabel();
    var done = asm.DefineLabel();
    var lowOk = asm.DefineLabel();
    var highOk = asm.DefineLabel();
    var lower = signed ? -128 : 0;
    var upper = signed ? 127 : 255;
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(top);
    if (sourceBytes == 2)
      asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    else {
      asm.Mov(Reg.AL, Mem.Byte(Reg.BX));
      if (signed)
        asm.Cbw();
      else
        asm.Xor(Reg.AH, Reg.AH);
    }
    if (subtract)
      asm.Sub(Reg.AX, Reg.SI);
    else
      asm.Add(Reg.AX, Reg.SI);
    asm.Cmp(Reg.AX, lower);
    asm.Jge(lowOk);
    asm.Mov(Reg.AX, lower);
    asm.MarkLabel(lowOk);
    asm.Cmp(Reg.AX, upper);
    asm.Jle(highOk);
    asm.Mov(Reg.AX, upper);
    asm.MarkLabel(highOk);
    asm.Mov(Mem.Byte(Reg.DI), Reg.AL);
    asm.Add(Reg.BX, sourceBytes);
    asm.Inc(Reg.DI);
    asm.Loop(top);
    asm.MarkLabel(done);
    asm.Ret();
  }

  /// <summary>One wrapping signed word absolute value per lane, with no saturation.</summary>
  private void EmitPackedOperation(Assembler asm, byte? packed, Reg vector) {
    if (packed is { } opcode) {
      if (vector == Reg.XMM0) {
        // Legacy SSE2 arithmetic memory operands require 16-byte alignment.
        // A BASIC array or record field has no such guarantee (Intel SDM, PADDW).
        asm.Movdqu(Reg.XMM1, Mem.At(Reg.SI));
        asm.EmitPacked(opcode, vector, Reg.XMM1);
      } else
        asm.EmitPacked(opcode, vector, Mem.At(Reg.SI));
      return;
    }
    if (this.Target.HasSsse3) {
      asm.Pabsw(vector, vector);
      return;
    }
    var mask = vector == Reg.MM0 ? Reg.MM1 : Reg.XMM1;
    if (vector == Reg.MM0)
      asm.Movq(mask, vector);
    else
      asm.Movdqa(mask, vector);
    asm.EmitPackedShiftImm(0x71, 4, mask, 15); // PSRAW: sign mask
    asm.EmitPacked(0xEF, vector, mask);       // PXOR
    asm.EmitPacked(0xF9, vector, mask);       // PSUBW
  }

  /// <summary>O0251: ZF is set only when all three linear addresses are vector-aligned.</summary>
  internal static void EmitPackedAlignmentTest(Assembler asm, int width) {
    asm.Mov(Reg.AX, Reg.BX);
    if (width == 16) {
      // DS is paragraph-aligned in real mode, so only offset bits matter here.
      asm.Or(Reg.AX, Reg.SI);
      asm.Or(Reg.AX, Reg.DI);
    } else {
      // All offsets must have the same low bits, and DS:BX must be aligned.
      // Checking offsets alone is not sufficient for YMM or ZMM.
      asm.Xor(Reg.AX, Reg.SI);
      asm.Mov(Reg.DX, Reg.BX);
      asm.Xor(Reg.DX, Reg.DI);
      asm.Or(Reg.AX, Reg.DX);
      asm.Mov(Reg.DX, Reg.DS);
      asm.Shl(Reg.DX, 4);
      asm.Add(Reg.DX, Reg.BX);
      asm.Or(Reg.AX, Reg.DX);
    }
    asm.Test(Reg.AX, (Imm)(width - 1));
  }

  /// <summary>O0148 byte lanes; ours O0153 <c>packed8</c> section owns the plain byte kernels.</summary>
  private void EmitPacked8Widened(Assembler asm) {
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
    asm.VzeroUpper();
    asm.MarkLabel(done);
    asm.Ret();
  }

  /// <summary>
  /// O0265 word multiply-add: DI -&gt; c, BX -&gt; a, SI -&gt; b, AX -&gt; d, CX words; c = a * b + d.
  /// Spans that could wrap an offset take the scalar loop, like the other word kernels.
  /// </summary>
  private void EmitPackedMultiplyAdd(Assembler asm) {
    asm.MarkLabel("rt_packed16_madd");
    // The fifth near pointer arrives in AX. BP keeps it across scalar IMUL (which writes DX:AX).
    // Swap through BX when addressing it, so memory still uses DS rather than BP's default SS.
    asm.Push(Reg.BP);
    asm.Mov(Reg.BP, Reg.AX);
    var width = this.Target.PackedIntegerWidthBytes;
    var scalarLoop = asm.DefineLabel();
    if (width > 0) {
      var (vector, laneShift) = width switch {
        64 => (Reg.ZMM0, 5),
        32 => (Reg.YMM0, 4),
        16 => (Reg.XMM0, 3),
        _ => (Reg.MM0, 2),
      };
      var lanes = Enumerable.Range(0, width / 2).ToArray();
      EmitSegmentGuard(asm, scalarLoop);
      // The guard proved 2 * CX does not carry; the addend span must not wrap either.
      asm.Mov(Reg.AX, Reg.CX);
      asm.Add(Reg.AX, Reg.AX);
      asm.Dec(Reg.AX);
      asm.Add(Reg.AX, Reg.BP);
      asm.Jc(scalarLoop);
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);                            // the element count, for the tail
      for (var k = 0; k < laneShift; ++k)
        asm.Shr(Reg.CX, 1);                         // whole vectors
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      asm.MarkLabel(top);
      EmitVectorLoad(asm, width, vector);
      vector = EmitVectorOperation(asm, width, vector, 0xD5, Reg.SI, true, lanes);
      asm.Xchg(Reg.BX, Reg.BP);
      vector = EmitVectorOperation(asm, width, vector, 0xFD, Reg.BX, true, lanes);
      asm.Xchg(Reg.BX, Reg.BP);
      asm.Add(Reg.BP, width);
      EmitVectorStore(asm, width, vector);
      asm.Add(Reg.BX, width);
      asm.Add(Reg.SI, width);
      asm.Add(Reg.DI, width);
      asm.Loop(top);
      if (width == 8)
        asm.Emms();                                 // MMX aliases the x87 stack
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, (width / 2) - 1);             // the elements no whole vector covered
    }

    asm.MarkLabel(scalarLoop);
    var done = asm.DefineLabel();
    var word = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(word);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    asm.Imul(Mem.Word(Reg.SI));
    asm.Xchg(Reg.BX, Reg.BP);
    asm.Add(Reg.AX, Mem.Word(Reg.BX));
    asm.Xchg(Reg.BX, Reg.BP);
    asm.Add(Reg.BP, 2);
    asm.Mov(Mem.Word(Reg.DI), Reg.AX);
    asm.Add(Reg.BX, 2);
    asm.Add(Reg.SI, 2);
    asm.Add(Reg.DI, 2);
    asm.Loop(word);
    asm.MarkLabel(done);
    asm.Pop(Reg.BP);
    asm.Ret();
  }

  private static void EmitVectorLoad(Assembler asm, int width, Reg vector) {
    switch (width) {
      case 64: asm.Vmovdqu512(vector, Mem.At(Reg.BX)); break;
      case 32: asm.Vmovdqu(vector, Mem.At(Reg.BX)); break;
      case 16: asm.Movdqu(vector, Mem.At(Reg.BX)); break;
      default: asm.Movq(vector, Mem.At(Reg.BX)); break;
    }
  }

  // Every intermediate owns the same ordered lanes and dies at the next operation. The legacy
  // destination must be tied to the first source; the three-operand forms can choose that same
  // register without a move. Legacy SSE2 arithmetic requires an aligned memory operand, so the
  // new chain loads each potentially unaligned right operand into a separate scratch register.
  private static Reg EmitVectorOperation(Assembler asm, int width, Reg vector, byte op, Reg source,
      bool chain, ReadOnlyMemory<int> lanes) {
    var memory = Mem.At(source);
    Reg? scratch = width == 16 && chain ? Reg.XMM1 : null;
    // The accumulator's last use is this operation; the matcher established that the
    // intermediate does not escape. All the loads have the same logical lane order.
    var plan = PackedLaneAllocator.Allocate(new(vector, lanes, true), new(scratch, lanes, true),
      lanes.Span, free: null, destructive: width <= 16, commutative: false)
      ?? throw new InvalidOperationException("The packed kernel has no compatible accumulator.");
    if (scratch is { } register)
      asm.Movdqu(register, memory);
    switch (width) {
      case 64: asm.EvexPacked(op, plan.Destination, plan.FirstSource, memory); break;
      case 32: asm.VexPacked(op, plan.Destination, plan.FirstSource, memory); break;
      default:
        if (plan.SecondSource is { } second)
          asm.EmitPacked(op, plan.Destination, second);
        else
          asm.EmitPacked(op, plan.Destination, memory);
        break;
    }
    return plan.Destination;
  }

  private static void EmitVectorStore(Assembler asm, int width, Reg vector) {
    switch (width) {
      case 64: asm.Vmovdqu512Store(Mem.At(Reg.DI), vector); break;
      case 32: asm.VmovdquStore(Mem.At(Reg.DI), vector); break;
      case 16: asm.MovdquStore(Mem.At(Reg.DI), vector); break;
      default: asm.MovqStore(Mem.At(Reg.DI), vector); break;
    }
  }
}
