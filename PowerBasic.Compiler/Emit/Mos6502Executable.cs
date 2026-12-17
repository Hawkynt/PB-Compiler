using System.Buffers.Binary;
using PowerBasic.Compiler.Backend.Mos6502;
using PowerBasic.Compiler.Emit.Commodore;

namespace PowerBasic.Compiler.Emit;

/// <summary>Wraps a 6502 image in its machine's native binary loader format.</summary>
public static class Mos6502Executable {
  public static string Extension(Mos6502Machine machine) {
    ArgumentNullException.ThrowIfNull(machine);
    return machine == Mos6502Machine.AppleII ? ".BIN" : machine == Mos6502Machine.Atari8 ? ".XEX" : ".PRG";
  }

  public static byte[] Write(Mos6502Machine machine, Mos6502Assembler.Image image) {
    ArgumentNullException.ThrowIfNull(machine);
    ArgumentNullException.ThrowIfNull(image);
    if (image.Origin != machine.CodeOrigin || image.Bytes.Length == 0
        || image.Bytes.Length > machine.MemoryTop - machine.CodeOrigin
        || image.End < image.UninitializedStart || image.End > machine.MemoryTop)
      throw new ArgumentException($"the image does not fit the {machine.Name} memory layout", nameof(image));
    if (machine == Mos6502Machine.C64)
      return C64Prg.Write(image);
    if (machine == Mos6502Machine.Vic20)
      return C64Prg.WriteSys(image, machine.LoadAddress);
    return machine == Mos6502Machine.AppleII ? WriteAppleII(image) : WriteAtari(image);
  }

  private static byte[] WriteAppleII(Mos6502Assembler.Image image) {
    // DOS 3.3 B file contents: load address, stored byte count, stored bytes.
    var file = new byte[4 + image.Bytes.Length];
    WriteWord(file, 0, image.Origin);
    WriteWord(file, 2, image.Bytes.Length);
    image.Bytes.CopyTo(file, 4);
    return file;
  }

  private static byte[] WriteAtari(Mos6502Assembler.Image image) {
    // DOS binary load: marker, inclusive address range, data, then RUNAD's two-byte segment.
    var file = new byte[12 + image.Bytes.Length];
    WriteWord(file, 0, 0xFFFF);
    WriteWord(file, 2, image.Origin);
    WriteWord(file, 4, image.UninitializedStart - 1);
    image.Bytes.CopyTo(file, 6);
    var run = 6 + image.Bytes.Length;
    WriteWord(file, run, 0x02E0);
    WriteWord(file, run + 2, 0x02E1);
    WriteWord(file, run + 4, image.Origin);
    return file;
  }

  private static void WriteWord(byte[] bytes, int offset, int value)
    => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), checked((ushort)value));
}
