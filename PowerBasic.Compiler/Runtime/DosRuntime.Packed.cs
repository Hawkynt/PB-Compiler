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
  /// Each runs as many whole vectors as fit through the selected register - ZMM, YMM, XMM or MMX -
  /// then the remaining
  /// elements one word at a time. Every packed op is per-lane and wraps exactly like its scalar
  /// instruction, so the result is the loop's. MMX shares the x87 register file and is released with
  /// EMMS before returning; the wider registers are not the FPU's. A target without SIMD still gets the
  /// routine, as the scalar loop alone: the section's labels have to exist for the runtime trimmer's
  /// probe, which emits the runtime for the baseline CPU.
  /// </para>
  /// </summary>
  private void EmitPacked16(Assembler asm)
    => this.EmitPacked16AtWidth(asm, "", this.Target.PackedIntegerWidthBytes);

  private void EmitPacked16AtWidth(Assembler asm, string suffix, int width) {
    // The baseline optimized probe must bind every variant; unsupported variants are scalar there.
    // Unoptimized images never call the narrower variants and need not carry them.
    if (suffix.Length != 0 && !this.EnableTargetOptimizations)
      return;
    width = Math.Min(width, this.Target.PackedIntegerWidthBytes);
    foreach (var (label, packed, scalar) in _packedKernels)
      EmitPackedKernel(asm, label + suffix, packed, scalar, width);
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

  private static void EmitPackedKernel(Assembler asm, string label, byte packed, Action<Assembler> scalar, int width) {
    asm.MarkLabel(label);
    if (width >= 16) {
      var unaligned = asm.DefineLabel();
      var tail = asm.DefineLabel();
      EmitPackedAlignmentTest(asm, width);
      asm.Jnz(unaligned);
      asm.MarkLabel(label + "_aligned");
      EmitPackedVectors(asm, width, packed, aligned: true, tail);
      asm.Jmp(tail);
      asm.MarkLabel(unaligned);
      EmitPackedVectors(asm, width, packed, aligned: false, tail);
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, (width / 2) - 1);
    } else {
      // The baseline runtime probe must see every named entry, even without SIMD.
      asm.MarkLabel(label + "_aligned");
      if (width == 8) {
        var tail = asm.DefineLabel();
        EmitPackedVectors(asm, width, packed, aligned: false, tail);
        asm.MarkLabel(tail);
        asm.Pop(Reg.CX);
        asm.And(Reg.CX, (width / 2) - 1);
      }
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

  private static void EmitPackedVectors(Assembler asm, int width, byte packed, bool aligned, Label tail) {
    var laneShift = width switch { 64 => 5, 32 => 4, 16 => 3, _ => 2 };
    var top = asm.DefineLabel();
    asm.Push(Reg.CX);
    for (var k = 0; k < laneShift; ++k)
      asm.Shr(Reg.CX, 1);
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(tail);
    asm.MarkLabel(top);
    EmitPackedVector(asm, width, packed, aligned);
    asm.Add(Reg.BX, width);
    asm.Add(Reg.SI, width);
    asm.Add(Reg.DI, width);
    asm.Loop(top);
    if (width == 8)
      asm.Emms();                                 // MMX aliases the x87 stack
    else if (width >= 32)
      asm.VzeroUpper();                           // avoid a transition into legacy SSE
  }

  private static void EmitPackedVector(Assembler asm, int width, byte packed, bool aligned) {
    switch (width) {
      case 64:
        if (aligned)
          asm.Vmovdqa512(Reg.ZMM0, Mem.At(Reg.BX));
        else
          asm.Vmovdqu512(Reg.ZMM0, Mem.At(Reg.BX));
        asm.EvexPacked(packed, Reg.ZMM0, Reg.ZMM0, Mem.At(Reg.SI));
        if (aligned)
          asm.Vmovdqa512Store(Mem.At(Reg.DI), Reg.ZMM0);
        else
          asm.Vmovdqu512Store(Mem.At(Reg.DI), Reg.ZMM0);
        break;
      case 32:
        if (aligned)
          asm.Vmovdqa(Reg.YMM0, Mem.At(Reg.BX));
        else
          asm.Vmovdqu(Reg.YMM0, Mem.At(Reg.BX));
        asm.VexPacked(packed, Reg.YMM0, Reg.YMM0, Mem.At(Reg.SI));
        if (aligned)
          asm.VmovdqaStore(Mem.At(Reg.DI), Reg.YMM0);
        else
          asm.VmovdquStore(Mem.At(Reg.DI), Reg.YMM0);
        break;
      case 16:
        if (aligned) {
          asm.Movdqa(Reg.XMM0, Mem.At(Reg.BX));
          asm.EmitPacked(packed, Reg.XMM0, Mem.At(Reg.SI));
          asm.MovdqaStore(Mem.At(Reg.DI), Reg.XMM0);
        } else {
          // Legacy SSE2 packed arithmetic also requires an aligned memory operand.
          asm.Movdqu(Reg.XMM0, Mem.At(Reg.BX));
          asm.Movdqu(Reg.XMM1, Mem.At(Reg.SI));
          asm.EmitPacked(packed, Reg.XMM0, Reg.XMM1);
          asm.MovdquStore(Mem.At(Reg.DI), Reg.XMM0);
        }
        break;
      default:
        asm.Movq(Reg.MM0, Mem.At(Reg.BX));
        asm.EmitPacked(packed, Reg.MM0, Mem.At(Reg.SI));
        asm.MovqStore(Mem.At(Reg.DI), Reg.MM0);
        break;
    }
  }
}
