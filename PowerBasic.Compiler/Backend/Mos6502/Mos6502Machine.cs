namespace PowerBasic.Compiler.Backend.Mos6502;

/// <summary>A machine's RAM and firmware contract, independent of the executable container.</summary>
public sealed class Mos6502Machine {
  public static Mos6502Machine C64 { get; } = new("C64", 0x0801, 0x080D, 0xD000, true);
  public static Mos6502Machine Vic20 { get; } = new("VIC-20", 0x1201, 0x120D, 0x8000, true);
  public static Mos6502Machine AppleII { get; } = new("Apple II", 0x2000, 0x2000, 0x8000, false);
  public static Mos6502Machine Atari8 { get; } = new("Atari 8-bit", 0x3000, 0x3000, 0x9000, false);

  public string Name { get; }
  public int LoadAddress { get; }
  public int CodeOrigin { get; }
  public int SoftStackTop { get; }
  public int MemoryTop => this.SoftStackTop - 0x1000;
  public bool UsesKernal { get; }

  // Keep the OS's low page zero available during screen output and interrupts.
  internal int ZeroPageOffset => this.UsesKernal ? 0 : 0x7E;
  internal int ZeroPageEnd => this.UsesKernal ? Mos6502ZeroPage.FrameWindowEnd : 0x82;

  private Mos6502Machine(string name, int loadAddress, int codeOrigin, int softStackTop, bool usesKernal) {
    this.Name = name;
    this.LoadAddress = loadAddress;
    this.CodeOrigin = codeOrigin;
    this.SoftStackTop = softStackTop;
    this.UsesKernal = usesKernal;
  }
}
