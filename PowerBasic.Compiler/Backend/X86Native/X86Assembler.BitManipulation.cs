namespace PowerBasic.Compiler.Backend.X86Native;

/// <summary>
/// The bit-manipulation extensions pb36's bit intrinsics map onto: POPCNT, LZCNT and TZCNT (the
/// <c>F3 0F</c> map), BSWAP (486) and BMI2's PDEP/PEXT (VEX). The callers decide whether the target may
/// have them; an encoder here only writes the bytes.
/// </summary>
public sealed partial class X86Assembler {

  /// <summary><c>F3 0F op /r</c> between registers: POPCNT (B8), TZCNT (BC) and LZCNT (BD).</summary>
  private void RepeatPrefixed(int opcode, X86Width width, X86Reg destination, X86Reg source) {
    if (width == X86Width.Byte)
      throw new ArgumentException("no byte form", nameof(width));
    if (width == X86Width.Word)
      this.Byte(0x66);
    this.Byte(0xF3);
    if (width == X86Width.Qword)
      this.Prefix(width);          // REX.W follows the legacy prefixes
    this.Byte(0x0F);
    this.Byte(opcode);
    this.ModRmRegister((int)destination, source);
    this.End();
  }

  public void Popcnt(X86Width width, X86Reg destination, X86Reg source) => this.RepeatPrefixed(0xB8, width, destination, source);
  public void Tzcnt(X86Width width, X86Reg destination, X86Reg source) => this.RepeatPrefixed(0xBC, width, destination, source);
  public void Lzcnt(X86Width width, X86Reg destination, X86Reg source) => this.RepeatPrefixed(0xBD, width, destination, source);

  /// <summary><c>BSWAP reg</c> (32 or 64 bits).</summary>
  public void Bswap(X86Width width, X86Reg register) {
    if (width is not (X86Width.Dword or X86Width.Qword))
      throw new ArgumentException("BSWAP swaps 32 or 64 bits", nameof(width));
    this.Prefix(width);
    this.Byte(0x0F);
    this.Byte(0xC8 + (int)register);
    this.End();
  }

  /// <summary>
  /// BMI2 <c>PDEP</c> (<paramref name="deposit"/>) or <c>PEXT</c>: <c>dst = op(value, mask)</c>, encoded
  /// VEX.LZ.F2/F3.0F38.W0/W1 F5 /r with the value in VEX.vvvv and the mask in r/m.
  /// </summary>
  public void ParallelBits(bool deposit, X86Width width, X86Reg destination, X86Reg value, X86Reg mask) {
    if (width is not (X86Width.Dword or X86Width.Qword))
      throw new ArgumentException("PDEP/PEXT work on 32 or 64 bits", nameof(width));
    if (width == X86Width.Qword && this.Machine != X86Machine.Amd64)
      throw new ArgumentException("i386 has no 64-bit operands", nameof(width));
    this.Byte(0xC4);
    this.Byte(0xE2);                                   // R X B set (no extended registers), map 0F38
    var w = width == X86Width.Qword ? 0x80 : 0;
    this.Byte(w | ((~(int)value & 15) << 3) | (deposit ? 3 : 2));   // L0; pp F2 = PDEP, F3 = PEXT
    this.Byte(0xF5);
    this.ModRmRegister((int)destination, mask);
    this.End();
  }
}
