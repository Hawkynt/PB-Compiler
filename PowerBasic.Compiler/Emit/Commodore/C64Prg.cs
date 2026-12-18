using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using PowerBasic.Compiler.Backend.Mos6502;

namespace PowerBasic.Compiler.Emit.Commodore;

/// <summary>
/// A Commodore 64 <c>.PRG</c>: a two-byte load address, then the bytes that load there. The program
/// loads at the start of BASIC memory behind a one-line BASIC program, <c>10 SYS 2061</c>, so
/// <c>LOAD "PROG",8</c> and <c>RUN</c> start it the way every machine-language program on the
/// machine starts, and its final <c>RTS</c> returns to <c>READY.</c>.
/// </summary>
public static class C64Prg {

  /// <summary>Where BASIC programs load.</summary>
  public const int LoadAddress = 0x0801;

  /// <summary>The first byte after the BASIC line: where the machine code starts, and what SYS names.</summary>
  public const int CodeOrigin = 0x080D;

  /// <summary>
  /// The first address the program cannot use: the soft stack's (<see cref="Mos6502Runtime.SoftStackBottom"/>).
  /// The 8 KB below it lie under the BASIC ROM, which start-up maps out for as long as the program
  /// runs - it calls the KERNAL, never BASIC - and <c>LOAD</c> writes RAM under a ROM regardless.
  /// </summary>
  public const int MemoryTop = Mos6502Runtime.SoftStackBottom;

  /// <summary>
  /// <c>10 SYS 2061</c>: the link to the next line, the line number, the SYS token, the address in
  /// PETSCII digits, the line's terminator, and a null link that ends the program.
  /// </summary>
  internal static ReadOnlySpan<byte> BasicStub => [
    0x0B, 0x08, 0x0A, 0x00, 0x9E, (byte)'2', (byte)'0', (byte)'6', (byte)'1', 0x00, 0x00, 0x00,
  ];

  /// <summary>The file for <paramref name="image"/>, assembled at <see cref="CodeOrigin"/>.</summary>
  public static byte[] Write(Mos6502Assembler.Image image) {
    ArgumentNullException.ThrowIfNull(image);
    if (image.Origin != CodeOrigin)
      throw new ArgumentException($"a C64 program starts at ${CodeOrigin:X4}, not ${image.Origin:X4}", nameof(image));
    return WriteSys(image, LoadAddress);
  }

  /// <summary>A Commodore PRG with a one-line BASIC loader, for a four-digit SYS address.</summary>
  internal static byte[] WriteSys(Mos6502Assembler.Image image, int loadAddress) {
    var digits = image.Origin.ToString(CultureInfo.InvariantCulture);
    if (digits.Length != 4 || image.Origin != loadAddress + 12)
      throw new ArgumentException("the image must start immediately after a four-digit SYS line", nameof(image));
    var file = new byte[14 + image.Bytes.Length];
    BinaryPrimitives.WriteUInt16LittleEndian(file, (ushort)loadAddress);
    BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), (ushort)(loadAddress + 10));
    file[4] = 10;
    file[6] = 0x9E;
    Encoding.ASCII.GetBytes(digits.AsSpan(), file.AsSpan(7, 4));
    image.Bytes.CopyTo(file, 14);
    return file;
  }
}
