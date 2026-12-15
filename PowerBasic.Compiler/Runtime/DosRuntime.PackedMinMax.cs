using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  private void EmitPackedMinMax(Assembler asm) {
    foreach (var (kind, bytes, signed) in new (string, int, bool)[] {
      ("16", 2, true), ("16u", 2, false), ("8s", 1, true), ("8u", 1, false),
    })
      foreach (var isMax in new[] { false, true })
        this.EmitPackedMinMaxReduction(asm, $"rt_packed{kind}_reduce_{(isMax ? "max" : "min")}", bytes, signed, isMax);
  }

  // DS:SI points to CX elements; AX (AL for a byte) is the original scalar accumulator and result.
  private void EmitPackedMinMaxReduction(Assembler asm, string label, int bytes, bool signed, bool isMax) {
    asm.MarkLabel(label);
    var tail = asm.DefineLabel();
    var done = asm.DefineLabel();
    var scalar = asm.DefineLabel();
    byte? native = (bytes, signed, isMax) switch {
      (2, true, true) => 0xEE, (2, true, false) => 0xEA,
      (1, false, true) => 0xDE, (1, false, false) => 0xDA,
      _ => null,
    };
    if (!this.Target.HasSse)
      native = null; // original MMX has compares but not the min/max instructions
    var width = native is not null && this.Target.HasAvx512 && this.Target.Has(RuntimeCpuFeatures.Avx512Bw) ? 64
      : this.Target.HasAvx2 ? 32 : this.Target.HasSse2 ? 16
      : this.Target.HasMmx || this.Target.HasSse ? 8 : 0;
    if (width > 0)
      EmitPackedExtremaPrefix(asm, width, bytes, signed, isMax, native, tail);

    asm.MarkLabel(tail);
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(scalar);
    EmitScalarExtremum(asm, Reg.SI, 0, bytes, signed, isMax);
    asm.Add(Reg.SI, bytes);
    asm.Loop(scalar);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private static void EmitPackedExtremaPrefix(Assembler asm, int width, int bytes, bool signed, bool isMax,
      byte? native, Label tail) {
    var lanes = width / bytes;
    var top = asm.DefineLabel();
    var fold = asm.DefineLabel();
    var (accumulator, candidate, mask, scratch, bias) = width switch {
      64 => (Reg.ZMM0, Reg.ZMM1, Reg.ZMM2, Reg.ZMM3, Reg.ZMM4),
      32 => (Reg.YMM0, Reg.YMM1, Reg.YMM2, Reg.YMM3, Reg.YMM4),
      16 => (Reg.XMM0, Reg.XMM1, Reg.XMM2, Reg.XMM3, Reg.XMM4),
      _ => (Reg.MM0, Reg.MM1, Reg.MM2, Reg.MM3, Reg.MM4),
    };
    asm.Cmp(Reg.CX, lanes);
    asm.Jb(tail);
    // Seed with the first real vector. AX retains the caller's seed for the horizontal fold.
    LoadExtremaVector(asm, accumulator, Mem.At(Reg.SI));
    asm.Add(Reg.SI, width);
    asm.Sub(Reg.CX, lanes);
    asm.Cmp(Reg.CX, lanes);
    asm.Jb(fold);
    if (native is null && !signed) {
      // Bias unsigned comparisons into signed order. Doubling all-ones lanes leaves just the sign bit.
      EmitExtremaOp(asm, 0x74, bias, bias);
      for (var bit = 1; bit < bytes * 8; ++bit)
        EmitExtremaOp(asm, bytes == 1 ? (byte)0xFC : (byte)0xFD, bias, bias);
    }

    asm.MarkLabel(top);
    LoadExtremaVector(asm, candidate, Mem.At(Reg.SI));
    if (native is { } opcode)
      EmitExtremaOp(asm, opcode, accumulator, candidate);
    else
      EmitExtremaMask(asm, accumulator, candidate, mask, scratch, bias, bytes, signed, isMax);
    asm.Add(Reg.SI, width);
    asm.Sub(Reg.CX, lanes);
    asm.Cmp(Reg.CX, lanes);
    asm.Jae(top);

    asm.MarkLabel(fold);
    FoldExtremaVector(asm, accumulator, width, bytes, signed, isMax);
  }

  private static void EmitExtremaMask(Assembler asm, Reg a, Reg b, Reg mask, Reg scratch, Reg bias,
      int bytes, bool signed, bool isMax) {
    CopyExtremaVector(asm, mask, a);
    var compare = b;
    if (!signed) {
      EmitExtremaOp(asm, 0xEF, mask, bias);
      CopyExtremaVector(asm, scratch, b);
      EmitExtremaOp(asm, 0xEF, scratch, bias);
      compare = scratch;
    }
    EmitExtremaOp(asm, bytes == 1 ? (byte)0x64 : (byte)0x65, mask, compare);
    // PCMPGT produces all-one lanes for a > b, all-zero otherwise.
    if (isMax) {
      EmitExtremaOp(asm, 0xDB, a, mask);
      EmitExtremaOp(asm, 0xDF, mask, b);
    } else {
      EmitExtremaOp(asm, 0xDB, b, mask);
      EmitExtremaOp(asm, 0xDF, mask, a);
      CopyExtremaVector(asm, a, b);
    }
    EmitExtremaOp(asm, 0xEB, a, mask);
  }

  private static void EmitExtremaOp(Assembler asm, byte opcode, Reg dest, Reg source) {
    if (dest.IsZmm())
      asm.EvexPacked(opcode, dest, dest, source);
    else if (dest.IsYmm())
      asm.VexPacked(opcode, dest, dest, source);
    else
      asm.EmitPacked(opcode, dest, source);
  }

  private static void CopyExtremaVector(Assembler asm, Reg dest, Reg source) {
    if (dest.IsYmm())
      asm.Vmovdqa(dest, source);
    else if (dest.IsXmm())
      asm.Movdqa(dest, source);
    else
      asm.Movq(dest, source);
  }

  private static void LoadExtremaVector(Assembler asm, Reg dest, Mem source) {
    if (dest.IsZmm())
      asm.Vmovdqu512(dest, source);
    else if (dest.IsYmm())
      asm.Vmovdqu(dest, source);
    else if (dest.IsXmm())
      asm.Movdqu(dest, source);
    else
      asm.Movq(dest, source);
  }

  private static void FoldExtremaVector(Assembler asm, Reg accumulator, int width, int bytes, bool signed, bool isMax) {
    // Fold real lanes, never zero-filled shifted lanes (zero is not an identity). BP addresses SS.
    asm.Push(Reg.BP);
    asm.Sub(Reg.SP, width);
    asm.Mov(Reg.BP, Reg.SP);
    // Zero displacement also avoids EVEX compressed-displacement scaling.
    var spill = Mem.At(Reg.BP);
    if (width == 64)
      asm.Vmovdqu512Store(spill, accumulator);
    else if (width == 32)
      asm.VmovdquStore(spill, accumulator);
    else if (width == 16)
      asm.MovdquStore(spill, accumulator);
    else {
      asm.MovqStore(spill, accumulator);
      asm.Emms();
    }
    var top = asm.DefineLabel();
    asm.Mov(Reg.BX, width / bytes);
    asm.MarkLabel(top);
    EmitScalarExtremum(asm, Reg.BP, 0, bytes, signed, isMax);
    asm.Add(Reg.BP, bytes);
    asm.Dec(Reg.BX);
    asm.Jnz(top);
    asm.Add(Reg.SP, width);
    asm.Pop(Reg.BP);
  }

  private static void EmitScalarExtremum(Assembler asm, Reg pointer, int offset, int bytes, bool signed, bool isMax) {
    var keep = asm.DefineLabel();
    var a = bytes == 1 ? Reg.AL : Reg.AX;
    var b = bytes == 1 ? Reg.DL : Reg.DX;
    asm.Mov(b, bytes == 1 ? Mem.Byte(pointer, offset) : Mem.Word(pointer, offset));
    asm.Cmp(a, b);
    if (signed) {
      if (isMax)
        asm.Jge(keep);
      else
        asm.Jle(keep);
    } else if (isMax)
      asm.Jae(keep);
    else
      asm.Jbe(keep);
    asm.Mov(a, b);
    asm.MarkLabel(keep);
  }
}
