namespace PowerBasic.Compiler.Backend.X86Native;

public sealed partial class X86Assembler {
  /// <summary>CPUID: EAX and ECX select the leaf, EAX/EBX/ECX/EDX receive the result.</summary>
  public void Cpuid() {
    this.Byte(0x0F);
    this.Byte(0xA2);
    this.End();
  }

  /// <summary>XGETBV: ECX selects the extended control register, EDX:EAX receives the value.</summary>
  public void Xgetbv() {
    this.Byte(0x0F);
    this.Byte(0x01);
    this.Byte(0xD0);
    this.End();
  }

  /// <summary>
  /// Eight dword lookups indexed by eight unsigned bytes: RSI = indices, RBX = table, RDI = destination.
  /// The mask, index and destination are distinct registers, and the mask is rebuilt every iteration.
  /// The caller must establish AVX2 and OS support before executing any of these instructions.
  /// </summary>
  public void GatherByteIndexDwords() {
    if (this.Machine != X86Machine.Amd64)
      throw new InvalidOperationException("The guarded gather kernel requires the flat x64 target.");
    // VEX.256.66.0F38.W0 31 /r: VPMOVZXBD ymm1, [rsi] (eight bytes, not a whole YMM load).
    this.Byte(0xC4);
    this.Byte(0xE2);
    this.Byte(0x7D);
    this.Byte(0x31);
    this.ModRmMemory(1, X86Mem.At(X86Reg.Si));
    this.End();
    // VPCMPEQD ymm2, ymm2, ymm2: every dword mask bit is set.
    this.Byte(0xC5);
    this.Byte(0xED);
    this.Byte(0x76);
    this.ModRmRegister(2, X86Reg.Dx);
    this.End();
    // VEX.256.66.0F38.W0 90 /vsib: VPGATHERDD ymm0, [rbx+ymm1*4], ymm2.
    this.Byte(0xC4);
    this.Byte(0xE2);
    this.Byte(0x6D);
    this.Byte(0x90);
    this.Byte(0x04);  // mod=00, reg=ymm0, r/m=VSIB
    this.Byte(0x8B);  // scale=4, vector index=ymm1, base=rbx
    this.End();
    // VMOVDQU [rdi], ymm0: the destination need not be aligned.
    this.Byte(0xC5);
    this.Byte(0xFE);
    this.Byte(0x7F);
    this.ModRmMemory(0, X86Mem.At(X86Reg.Di));
    this.End();
  }

  /// <summary>Clear the upper vector halves before returning to scalar or legacy SSE code.</summary>
  public void VzeroUpper() {
    this.Byte(0xC5);
    this.Byte(0xF8);
    this.Byte(0x77);
    this.End();
  }
}
