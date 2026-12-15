using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {

  /// <summary>BX = array, AX = word key, CX = trip count; returns the number of matches in AX.</summary>
  private void EmitPacked16Count(Assembler asm) {
    asm.MarkLabel("rt_packed16_count_eq");
    var width = Math.Min(16, this.Target.PackedIntegerWidthBytes);
    asm.Xor(Reg.DX, Reg.DX);
    if (width > 0) {
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);
      for (var lanes = width / 2; lanes > 1; lanes >>= 1)
        asm.Shr(Reg.CX, 1);
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);

      var xmm = width == 16;
      var (value, key, sum) = xmm ? (Reg.XMM0, Reg.XMM1, Reg.XMM2) : (Reg.MM0, Reg.MM1, Reg.MM2);
      if (xmm)
        asm.MovdX(key, Reg.EAX);
      else
        asm.Movd(key, Reg.EAX);
      asm.EmitPacked(0x61, key, key); // broadcast low word, independent of EAX's high half
      asm.EmitPacked(0x62, key, key);
      if (xmm)
        asm.EmitPacked(0x6C, key, key);
      asm.EmitPacked(0xEF, sum, sum);
      asm.MarkLabel(top);
      if (xmm)
        asm.Movdqu(value, Mem.At(Reg.BX));
      else
        asm.Movq(value, Mem.At(Reg.BX));
      asm.EmitPacked(0x75, value, key);
      asm.EmitPacked(0xF9, sum, value); // subtract -1 for each match
      asm.Add(Reg.BX, width);
      asm.Loop(top);

      EmitPackedCountFold(asm, xmm, value, sum);
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width / 2 - 1);
    }
    EmitPackedCountTail(asm);
  }

  private static void EmitPackedCountFold(Assembler asm, bool xmm, Reg value, Reg sum) {
    // At most 32767 iterations: both the lane accumulators and horizontal sum fit in a word.
    if (xmm) {
      asm.Movdqa(value, sum);
      asm.EmitPacked(0x6D, value, value); // duplicate high qword
      asm.EmitPacked(0xFD, sum, value);
      asm.Movdqa(value, sum);
      asm.PsrlqX(value, 32);
      asm.EmitPacked(0xFD, sum, value);
      asm.Movdqa(value, sum);
      asm.PsrldX(value, 16);
      asm.EmitPacked(0xFD, sum, value);
      asm.MovdXStore(Reg.EDX, sum);
    } else {
      asm.Movq(value, sum);
      asm.Psrlq(value, 32);
      asm.EmitPacked(0xFD, sum, value);
      asm.Movq(value, sum);
      asm.Psrld(value, 16);
      asm.EmitPacked(0xFD, sum, value);
      asm.MovdStore(Reg.EDX, sum);
      asm.Emms();
    }
  }

  private static void EmitPackedCountTail(Assembler asm) {
    var done = asm.DefineLabel();
    var word = asm.DefineLabel();
    var skip = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(word);
    asm.Cmp(Reg.AX, Mem.Word(Reg.BX));
    asm.Jne(skip);
    asm.Inc(Reg.DX);
    asm.MarkLabel(skip);
    asm.Add(Reg.BX, 2);
    asm.Loop(word);
    asm.MarkLabel(done);
    asm.Mov(Reg.AX, Reg.DX);
    asm.Ret();
  }
}
