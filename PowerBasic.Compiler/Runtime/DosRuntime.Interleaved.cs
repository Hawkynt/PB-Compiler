using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {

  private static readonly (string Name, byte Opcode, Action<Assembler, Mem> Scalar)[] _interleavedByteOps = [
    ("add", 0xFC, (asm, mem) => asm.Add(Reg.AL, mem)),
    ("sub", 0xF8, (asm, mem) => asm.Sub(Reg.AL, mem)),
    ("and", 0xDB, (asm, mem) => asm.And(Reg.AL, mem)),
    ("or", 0xEB, (asm, mem) => asm.Or(Reg.AL, mem)),
    ("xor", 0xEF, (asm, mem) => asm.Xor(Reg.AL, mem)),
  ];

  private void EmitInterleaved8(Assembler asm) {
    // Only the optimizing native pipeline references these kernels; like the O0149 kernels they
    // stay out of faithful untrimmed runtime images (the trimmer's probe enables optimizations).
    if (!this.EnableTargetOptimizations)
      return;
    var width = Math.Min(16, this.Target.PackedIntegerWidthBytes);
    for (var stride = 2; stride <= 4; ++stride)
      EmitInterleavedInvert(asm, width, stride);
    foreach (var (name, opcode, scalar) in _interleavedByteOps)
      for (var channel = 0; channel < 2; ++channel)
        EmitInterleavedPair(asm, width, channel, name, opcode, scalar);
  }

  private static Reg[] ByteVectors(int width) => width == 16
    ? [Reg.XMM0, Reg.XMM1, Reg.XMM2, Reg.XMM3, Reg.XMM4, Reg.XMM5, Reg.XMM6]
    : [Reg.MM0, Reg.MM1, Reg.MM2, Reg.MM3, Reg.MM4, Reg.MM5, Reg.MM6];

  private static void LoadBytes(Assembler asm, int width, Reg vector, int offset) {
    if (width == 16)
      asm.Movdqu(vector, Mem.At(Reg.DI, offset));
    else
      asm.Movq(vector, Mem.At(Reg.DI, offset));
  }

  private static void StoreBytes(Assembler asm, int width, Reg vector, int offset) {
    if (width == 16)
      asm.MovdquStore(Mem.At(Reg.DI, offset), vector);
    else
      asm.MovqStore(Mem.At(Reg.DI, offset), vector);
  }

  private static void CopyBytes(Assembler asm, int width, Reg dest, Reg source) {
    if (width == 16)
      asm.Movdqa(dest, source);
    else
      asm.Movq(dest, source);
  }

  // The inverse shuffle of a constant XOR mask is itself a constant mask. Construct it from
  // its mathematical lane positions; no lookup table, alignment requirement or extra data segment.
  private static void LoadChannelMask(Assembler asm, int width, int stride, int vectorIndex,
      Reg dest, Reg temp, Reg scratch) {
    int Dword(int offset) {
      uint bits = 0;
      for (var lane = 0; lane < 4; ++lane)
        if ((vectorIndex * width + offset + lane) % stride == 0)
          bits |= 255u << (8 * lane);
      return unchecked((int)bits);
    }
    void LoadDword(Reg reg, int offset) {
      asm.Mov(Reg.EAX, Dword(offset));
      if (width == 16)
        asm.MovdX(reg, Reg.EAX);
      else
        asm.Movd(reg, Reg.EAX);
    }
    LoadDword(dest, 0);
    LoadDword(temp, 4);
    asm.EmitPacked(0x62, dest, temp); // PUNPCKLDQ
    if (width == 16) {
      LoadDword(temp, 8);
      LoadDword(scratch, 12);
      asm.EmitPacked(0x62, temp, scratch);
      asm.EmitPacked(0x6C, dest, temp); // PUNPCKLQDQ
    }
  }

  private static void EmitInterleavedInvert(Assembler asm, int width, int stride) {
    asm.MarkLabel($"rt_interleaved8_invert{stride}");
    var done = asm.DefineLabel();
    var scalar = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    if (width > 0) {
      var v = ByteVectors(width);
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);
      // Leave at least one selected byte scalar: the last vector may otherwise read past that byte
      // when the first pointer was a nonzero field of the final record.
      asm.Dec(Reg.CX);
      for (var k = 1; k < width; k <<= 1)
        asm.Shr(Reg.CX, 1);
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      for (var j = 0; j < stride; ++j)
        LoadChannelMask(asm, width, stride, j, v[j + 1], v[5], v[6]);
      asm.MarkLabel(top);
      for (var j = 0; j < stride; ++j) {
        LoadBytes(asm, width, v[0], j * width);
        asm.EmitPacked(0xEF, v[0], v[j + 1]);
        StoreBytes(asm, width, v[0], j * width);
      }
      asm.Add(Reg.DI, stride * width);
      asm.Loop(top);
      if (width == 8)
        asm.Emms();
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.Dec(Reg.CX);
      asm.And(Reg.CX, width - 1);
      asm.Inc(Reg.CX);
    }
    asm.MarkLabel(scalar);
    asm.Not(Mem.Byte(Reg.DI));
    asm.Add(Reg.DI, stride);
    asm.Loop(scalar);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private static void EmitInterleavedPair(Assembler asm, int width, int channel, string name,
      byte opcode, Action<Assembler, Mem> scalarOperation) {
    asm.MarkLabel($"rt_interleaved8_pair{channel}_{name}");
    if (width > 0) {
      var v = ByteVectors(width);
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);
      for (var k = 1; k < width; k <<= 1)
        asm.Shr(Reg.CX, 1);
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      asm.EmitPacked(0x74, v[4], v[4]); // all ones
      asm.EmitPackedShiftImm(0x71, 2, v[4], 8); // low byte of each word
      asm.MarkLabel(top);
      EmitPairGroup(asm, width, channel, opcode, v);
      asm.Add(Reg.DI, 2 * width);
      asm.Loop(top);
      if (width == 8)
        asm.Emms();
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width - 1);
    }
    var done = asm.DefineLabel();
    var scalar = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(scalar);
    asm.Mov(Reg.AL, Mem.Byte(Reg.DI, channel));
    scalarOperation(asm, Mem.Byte(Reg.DI, 1 - channel));
    asm.Mov(Mem.Byte(Reg.DI, channel), Reg.AL);
    asm.Add(Reg.DI, 2);
    asm.Loop(scalar);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private static void EmitPairGroup(Assembler asm, int width, int channel, byte opcode, Reg[] v) {
    LoadBytes(asm, width, v[0], 0);
    LoadBytes(asm, width, v[1], width);
    CopyBytes(asm, width, v[2], v[0]);
    CopyBytes(asm, width, v[3], v[1]);
    asm.EmitPacked(0xDB, v[2], v[4]);
    asm.EmitPacked(0xDB, v[3], v[4]);
    asm.EmitPackedShiftImm(0x71, 2, v[0], 8);
    asm.EmitPackedShiftImm(0x71, 2, v[1], 8);
    // Both halves now contain unsigned values in 0..255; PACKUSWB cannot saturate them.
    asm.EmitPacked(0x67, v[2], v[3]); // low channel
    asm.EmitPacked(0x67, v[0], v[1]); // high channel
    if (channel == 0)
      asm.EmitPacked(opcode, v[2], v[0]);
    else
      asm.EmitPacked(opcode, v[0], v[2]);
    CopyBytes(asm, width, v[1], v[2]);
    asm.EmitPacked(0x60, v[2], v[0]); // PUNPCKLBW
    asm.EmitPacked(0x68, v[1], v[0]); // PUNPCKHBW
    StoreBytes(asm, width, v[2], 0);
    StoreBytes(asm, width, v[1], width);
  }
}
