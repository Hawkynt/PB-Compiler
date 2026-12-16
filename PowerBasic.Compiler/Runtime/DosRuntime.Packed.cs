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
  /// elements one word at a time. Every packed op is per-lane and wraps exactly like its scalar
  /// instruction, so the result is the loop's. MMX shares the x87 register file and is released with
  /// EMMS before returning; the wider registers are not the FPU's. A target without SIMD still gets the
  /// routine, as the scalar loop alone: the section's labels have to exist for the runtime trimmer's
  /// probe, which emits the runtime for the baseline CPU.
  /// </para>
  /// </summary>
  private void EmitPacked16(Assembler asm) {
    this.EmitPackedSum(asm);
    foreach (var (label, packed, scalar) in _packedKernels) {
      this.EmitPackedKernel(asm, label, packed, scalar);
      EmitSegmentKernel(asm, label);
    }
    EmitCheckedKernel(asm, "rt_packed16_add_checked", "rt_packed16_add", a => a.Add(Reg.AX, Mem.Word(Reg.SI)));
    EmitCheckedKernel(asm, "rt_packed16_sub_checked", "rt_packed16_sub", a => a.Sub(Reg.AX, Mem.Word(Reg.SI)));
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
    });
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

  private void EmitPackedKernel(Assembler asm, string label, byte? packed, Action<Assembler> scalar) {
    asm.MarkLabel(label);
    var width = packed is not null ? this.Target.PackedIntegerWidthBytes
      : this.EnableTargetOptimizations ? Math.Min(16, this.Target.PackedIntegerWidthBytes) : 0;
    if (width > 0) {
      var (vector, laneShift) = width switch {
        64 => (Reg.ZMM0, 5),
        32 => (Reg.YMM0, 4),
        16 => (Reg.XMM0, 3),
        _ => (Reg.MM0, 2),
      };
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);                            // the element count, for the tail
      for (var k = 0; k < laneShift; ++k)
        asm.Shr(Reg.CX, 1);                         // whole vectors
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      asm.MarkLabel(top);
      switch (width) {
        case 64:
          asm.Vmovdqu512(vector, Mem.At(Reg.BX));
          asm.EvexPacked(packed!.Value, vector, vector, Mem.At(Reg.SI));
          asm.Vmovdqu512Store(Mem.At(Reg.DI), vector);
          break;
        case 32:
          asm.Vmovdqu(vector, Mem.At(Reg.BX));
          asm.VexPacked(packed!.Value, vector, vector, Mem.At(Reg.SI));
          asm.VmovdquStore(Mem.At(Reg.DI), vector);
          break;
        case 16:
          // Legacy SSE2 arithmetic memory operands require 16-byte alignment.
          // A BASIC array or record field has no such guarantee (Intel SDM, PADDW).
          asm.Movdqu(vector, Mem.At(Reg.BX));
          this.EmitPackedOperation(asm, packed, vector);
          asm.MovdquStore(Mem.At(Reg.DI), vector);
          break;
        default:
          asm.Movq(vector, Mem.At(Reg.BX));
          this.EmitPackedOperation(asm, packed, vector);
          asm.MovqStore(Mem.At(Reg.DI), vector);
          break;
      }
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

    var done = asm.DefineLabel();
    var word = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(word);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    scalar(asm);
    asm.Mov(Mem.Word(Reg.DI), Reg.AX);
    asm.Add(Reg.BX, 2);
    asm.Add(Reg.SI, 2);
    asm.Add(Reg.DI, 2);
    asm.Loop(word);
    asm.MarkLabel(done);
    asm.Ret();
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
}
