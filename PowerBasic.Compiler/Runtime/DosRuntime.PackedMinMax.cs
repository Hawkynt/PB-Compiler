using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  private void EmitPackedMinMax(Assembler asm) {
    this.EmitPackedMinMaxReduction(asm, "rt_packed16_reduce_min", false);
    this.EmitPackedMinMaxReduction(asm, "rt_packed16_reduce_max", true);
  }

  // DS:SI points to CX signed words, AX is the original scalar accumulator and the result.
  private void EmitPackedMinMaxReduction(Assembler asm, string label, bool isMax) {
    asm.MarkLabel(label);
    var tail = asm.DefineLabel();
    var done = asm.DefineLabel();
    var scalar = asm.DefineLabel();
    var width = this.Target.HasSse2 ? 16 : this.Target.HasMmx || this.Target.HasSse ? 8 : 0;
    if (width > 0) {
      var lanes = width / 2;
      var top = asm.DefineLabel();
      var fold = asm.DefineLabel();
      var accumulator = width == 16 ? Reg.XMM0 : Reg.MM0;
      var candidate = width == 16 ? Reg.XMM1 : Reg.MM1;
      asm.Cmp(Reg.CX, lanes);
      asm.Jb(tail);
      // Seed the packed accumulator with the first whole vector. AX retains the caller's seed.
      if (width == 16)
        asm.Movdqu(accumulator, Mem.At(Reg.SI));
      else
        asm.Movq(accumulator, Mem.At(Reg.SI));
      asm.Add(Reg.SI, width);
      asm.Sub(Reg.CX, lanes);
      asm.Cmp(Reg.CX, lanes);
      asm.Jb(fold);
      asm.MarkLabel(top);
      if (width == 16)
        asm.Movdqu(candidate, Mem.At(Reg.SI));
      else
        asm.Movq(candidate, Mem.At(Reg.SI));
      this.EmitPackedWordExtremum(asm, accumulator, candidate, isMax);
      asm.Add(Reg.SI, width);
      asm.Sub(Reg.CX, lanes);
      asm.Cmp(Reg.CX, lanes);
      asm.Jae(top);

      // Fold the real lanes into AX, not a zero-filled shifted lane (zero is not an identity).
      asm.MarkLabel(fold);
      asm.Push(Reg.BP);
      asm.Mov(Reg.BP, Reg.SP);
      asm.Sub(Reg.SP, width);
      if (width == 16)
        asm.MovdquStore(Mem.At(Reg.BP, -width).Ss(), accumulator);
      else {
        asm.MovqStore(Mem.At(Reg.BP, -width).Ss(), accumulator);
        asm.Emms();
      }
      for (var offset = -width; offset < 0; offset += 2)
        EmitScalarWordExtremum(asm, Mem.Word(Reg.BP, offset).Ss(), isMax);
      asm.Mov(Reg.SP, Reg.BP);
      asm.Pop(Reg.BP);
    }

    asm.MarkLabel(tail);
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(scalar);
    EmitScalarWordExtremum(asm, Mem.Word(Reg.SI), isMax);
    asm.Add(Reg.SI, 2);
    asm.Loop(scalar);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private void EmitPackedWordExtremum(Assembler asm, Reg accumulator, Reg candidate, bool isMax) {
    if (this.Target.HasSse) {
      asm.EmitPacked(isMax ? (byte)0xEE : (byte)0xEA, accumulator, candidate);
      return;
    }
    // Original MMX has PCMPGTW but not PMAXSW/PMINSW. Blend the two inputs using its all-bit mask.
    asm.Movq(Reg.MM2, accumulator);
    asm.Pcmpgtw(Reg.MM2, candidate);
    if (isMax) {
      asm.Pand(accumulator, Reg.MM2);
      asm.Pandn(Reg.MM2, candidate);
    } else {
      asm.Pand(candidate, Reg.MM2);
      asm.Pandn(Reg.MM2, accumulator);
      asm.Movq(accumulator, candidate);
    }
    asm.Por(accumulator, Reg.MM2);
  }

  private static void EmitScalarWordExtremum(Assembler asm, Mem candidate, bool isMax) {
    var keep = asm.DefineLabel();
    asm.Mov(Reg.DX, candidate);
    asm.Cmp(Reg.AX, Reg.DX);
    if (isMax)
      asm.Jge(keep);
    else
      asm.Jle(keep);
    asm.Mov(Reg.AX, Reg.DX);
    asm.MarkLabel(keep);
  }
}
