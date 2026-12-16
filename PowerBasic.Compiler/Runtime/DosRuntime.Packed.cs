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
      if (packed is 0xFD or 0xDB or 0xEB or 0xEF)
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
  /// Each runs as many whole vectors as fit through the widest register the target declares - ZMM,
  /// YMM, XMM or MMX, the same order the direct emitter's vectoriser chose - then the remaining
  /// elements one word at a time. Every packed op is per-lane and wraps exactly like its scalar
  /// instruction, so the result is the loop's. MMX shares the x87 register file and is released with
  /// EMMS before returning; the wider registers are not the FPU's. A target without SIMD still gets the
  /// routine, as the scalar loop alone: the section's labels have to exist for the runtime trimmer's
  /// probe, which emits the runtime for the baseline CPU.
  /// </para>
  /// </summary>
  private void EmitPacked16(Assembler asm)
    => EmitWidthKernels(asm, "", this.Target.PackedIntegerWidthBytes);

  // Separate sections allow the runtime trimmer to keep ordinary, unprofiled binaries unchanged.
  // Emit labels even during its baseline probe; the optimizer only selects supported widths.
  private void EmitPacked16Width16(Assembler asm)
    => EmitWidthKernels(asm, "_w16", this.Target.PackedIntegerWidthBytes >= 16 ? 16 : 0);

  private void EmitPacked16Width32(Assembler asm)
    => EmitWidthKernels(asm, "_w32", this.Target.PackedIntegerWidthBytes >= 32 ? 32 : 0);

  private static void EmitWidthKernels(Assembler asm, string suffix, int width) {
    foreach (var (label, packed, scalar) in _packedKernels) {
      EmitPackedKernel(asm, label + suffix, packed, scalar, width);
      // O0074: the same word operation against one invariant word, and the associative reductions
      EmitPackedKernel(asm, label + "_scalar" + suffix, packed, a => EmitWordScalar(a, packed), width,
        broadcast: true);
      if (packed is 0xFD or 0xDB or 0xEB or 0xEF)
        EmitPackedReduction(asm, label + "_reduce" + suffix, packed, width);
    }
    foreach (var (name, byteOpcode, dwordOpcode, byteOp, lowOp, highOp) in _widePackedKernels) {
      EmitPackedKernel(asm, $"rt_packed8_{name}{suffix}", byteOpcode, byteOp, width, elementBytes: 1);
      EmitPackedKernel(asm, $"rt_packed32_{name}{suffix}", dwordOpcode, lowOp, width, elementBytes: 4, high: highOp);
    }
    EmitPackedKernel(asm, "rt_packed16_max" + suffix, 0xEE, a => SelectWord(a, maximum: true), width);
    EmitPackedKernel(asm, "rt_packed16_min" + suffix, 0xEA, a => SelectWord(a, maximum: false), width);
    EmitCheckedKernel(asm, "rt_packed16_add_checked" + suffix, "rt_packed16_add" + suffix,
      a => a.Add(Reg.AX, Mem.Word(Reg.SI)));
    EmitCheckedKernel(asm, "rt_packed16_sub_checked" + suffix, "rt_packed16_sub" + suffix,
      a => a.Sub(Reg.AX, Mem.Word(Reg.SI)));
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

  private static void EmitPackedKernel(Assembler asm, string label, byte packed, Action<Assembler> scalar, int width,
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
}
