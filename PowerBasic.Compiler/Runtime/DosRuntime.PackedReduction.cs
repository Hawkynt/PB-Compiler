using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {

  // BX -> near words, CX = count; AX returns the wrapping sum. The seed belongs to the caller.
  private void EmitPackedSum(Assembler asm) {
    asm.MarkLabel("rt_packed16_sum");
    asm.Xor(Reg.AX, Reg.AX);
    // VPADDW on ZMM needs BW; F-only targets still declare AVX2 through RuntimeTarget.
    var width = this.Target.PackedIntegerWidthBytes;
    if (width == 64 && !this.Target.Has(RuntimeCpuFeatures.Avx512Bw))
      width = 32;
    if (width > 0) {
      var (vector, scratch, shift) = width switch {
        64 => (Reg.ZMM0, Reg.ZMM1, 5),
        32 => (Reg.YMM0, Reg.YMM1, 4),
        16 => (Reg.XMM0, Reg.XMM1, 3),
        _ => (Reg.MM0, Reg.MM1, 2),
      };
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);
      for (var k = 0; k < shift; ++k)
        asm.Shr(Reg.CX, 1);
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      if (width == 8)
        asm.Pxor(vector, vector);
      else
        asm.VectorZeroTarget(vector);
      asm.MarkLabel(top);
      if (width == 8)
        asm.Paddw(vector, Mem.At(Reg.BX));
      else {
        LoadVector(asm, scratch, Mem.At(Reg.BX));
        if (width == 64)
          asm.EvexPacked(0xFD, vector, vector, scratch);
        else if (width == 32)
          asm.VexPacked(0xFD, vector, vector, scratch);
        else
          asm.PaddwX(vector, scratch);
      }
      asm.Add(Reg.BX, width);
      asm.Loop(top);
      EmitHorizontalSum(asm, width, vector, scratch);
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width / 2 - 1);
    }
    var done = asm.DefineLabel();
    var word = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(word);
    asm.Add(Reg.AX, Mem.Word(Reg.BX));
    asm.Add(Reg.BX, 2);
    asm.Loop(word);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private static void EmitHorizontalSum(Assembler asm, int width, Reg vector, Reg scratch) {
    if (width == 8) {
      asm.Movq(scratch, vector);
      asm.Psrlq(scratch, 32);
      asm.Paddw(vector, scratch);
      asm.Movq(scratch, vector);
      asm.Psrlq(scratch, 16);
      asm.Paddw(vector, scratch);
      asm.MovdStore(Reg.EAX, vector);
      asm.Emms();
      return;
    }
    // A single final spill works for all wider registers, without requiring cross-lane
    // shuffle extensions. BP is restored and only the allocated stack bytes are read.
    asm.Push(Reg.BP);
    asm.Sub(Reg.SP, width);
    asm.Mov(Reg.BP, Reg.SP);
    // A zero displacement also avoids EVEX's compressed disp8 scaling.
    StoreVector(asm, Mem.At(Reg.BP).Ss(), vector);
    for (var offset = 0; offset < width; offset += 2)
      asm.Add(Reg.AX, Mem.Word(Reg.BP, offset));
    asm.Add(Reg.SP, width);
    asm.Pop(Reg.BP);
  }
}
