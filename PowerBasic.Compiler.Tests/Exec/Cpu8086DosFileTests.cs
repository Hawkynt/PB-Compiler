using System.Text;
using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Tests.Exec;

/// <summary>
/// The INT 21h file calls answer as MS-DOS does, error codes included: a BASIC runtime turns each
/// carry-set AX into an ERR value, so an executor that succeeds where DOS fails (or fails with a
/// different code) hides exactly the behaviour a differential comparison is meant to see.
/// </summary>
[TestFixture]
public sealed class Cpu8086DosFileTests {

  private sealed record Outcome(bool Carry, ushort Ax);

  /// <summary>
  /// Runs <paramref name="calls"/> in order. Each call is (AH, AL, BX, CX, a file name for DS:DX,
  /// a second name for ES:DI); a negative BX means "the handle the last open or create returned".
  /// For AH=42h the CX value is the signed seek offset instead.
  /// </summary>
  private static (Outcome[] Results, Cpu8086 Cpu) Run(
      IReadOnlyDictionary<string, byte[]> disk,
      params (byte Ah, byte Al, int Bx, ushort Cx, string? Name, string? Target)[] calls) {
    var asm = new Assembler();
    asm.Db(new byte[0x100]);
    var code = asm.DefineLabel();
    asm.Jmp(code);
    var names = new List<Label?>();
    var targets = new List<Label?>();
    for (var i = 0; i < calls.Length; ++i) {
      names.Add(calls[i].Name is { } name ? Zstring(asm, $"n{i}", name) : null);
      targets.Add(calls[i].Target is { } target ? Zstring(asm, $"t{i}", target) : null);
    }
    var buffer = asm.MarkLabel("buffer");
    asm.Db(Encoding.ASCII.GetBytes("WXYZ"));
    asm.Db(new byte[60]);
    var handle = asm.MarkLabel("handle");
    asm.Dw(0);
    var results = asm.MarkLabel("results");
    asm.Db(new byte[calls.Length * 4]);
    asm.MarkLabel(code);
    asm.Push(Reg.DS);
    asm.Pop(Reg.ES);
    for (var i = 0; i < calls.Length; ++i) {
      var (ah, al, bx, cx, _, _) = calls[i];
      asm.Mov(Reg.AX, (ushort)((ah << 8) | al));
      if (bx < 0)
        asm.Mov(Reg.BX, Mem.Word(handle));
      else
        asm.Mov(Reg.BX, (ushort)bx);
      if (ah == 0x42) {                                    // CX is a signed 16-bit offset, widened into CX:DX
        asm.Mov(Reg.CX, (ushort)((short)cx < 0 ? 0xFFFF : 0));
        asm.Mov(Reg.DX, cx);
      } else {
        asm.Mov(Reg.CX, cx);
        asm.Mov(Reg.DX, (names[i] ?? buffer).Position);   // data precedes the code, so every label is placed
      }
      if (targets[i] is { } t)
        asm.Mov(Reg.DI, t.Position);
      asm.Int(0x21);
      var failed = asm.DefineLabel();
      var stored = asm.DefineLabel();
      asm.Jc(failed);
      asm.Mov(Mem.Byte(results, i * 4), 0);
      if (ah is 0x3C or 0x3D or 0x5B) {
        asm.Mov(Mem.Word(handle), Reg.AX);
      }
      asm.Jmp(stored);
      asm.MarkLabel(failed);
      asm.Mov(Mem.Byte(results, i * 4), 1);
      asm.MarkLabel(stored);
      asm.Mov(Mem.Word(results, i * 4 + 2), Reg.AX);
    }
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    var cpu = Cpu8086.Run(asm.ToArray()[0x100..], disk, out var fault);
    if (fault is not null)
      throw fault;
    return (Enumerable.Range(0, calls.Length).Select(i => new Outcome(
      cpu.MemoryAt(0x100, results.Position + i * 4) != 0,
      (ushort)(cpu.MemoryAt(0x100, results.Position + i * 4 + 2) | (cpu.MemoryAt(0x100, results.Position + i * 4 + 3) << 8))))
      .ToArray(), cpu);
  }

  private static Label Zstring(Assembler asm, string label, string text) {
    var at = asm.MarkLabel(label);
    asm.Db(Encoding.ASCII.GetBytes(text + "\0"));
    return at;
  }

  private static readonly Dictionary<string, byte[]> _withData = new() { ["DATA.DAT"] = "ABCDEFGH"u8.ToArray() };
  private static readonly Dictionary<string, byte[]> _empty = [];

  [Test]
  public void CreateNew_GivenAnExistingFile_ThenFailsWithFileExistsAndKeepsTheContents() {
    var (results, cpu) = Run(_withData, (0x5B, 0, 0, 0, "DATA.DAT", null));
    Assert.Multiple(() => {
      Assert.That(results[0], Is.EqualTo(new Outcome(true, 0x50)));
      Assert.That(cpu.FileContent("DATA.DAT"), Is.EqualTo("ABCDEFGH"));
    });
  }

  [Test]
  public void CreateNew_GivenAFreshName_ThenCreatesIt() {
    var (results, cpu) = Run(_empty, (0x5B, 0, 0, 0, "NEW.DAT", null));
    Assert.Multiple(() => {
      Assert.That(results[0].Carry, Is.False);
      Assert.That(cpu.FileContent("NEW.DAT"), Is.EqualTo(""));
    });
  }

  [Test]
  public void Close_GivenAHandleThatIsNotOpen_ThenFailsWithInvalidHandle() {
    var (results, _) = Run(_empty, (0x3E, 0, 9, 0, null, null));
    Assert.That(results[0], Is.EqualTo(new Outcome(true, 6)));
  }

  [Test]
  public void Close_GivenTheSameHandleTwice_ThenTheSecondFailsWithInvalidHandle() {
    var (results, _) = Run(_withData,
      (0x3D, 0, 0, 0, "DATA.DAT", null), (0x3E, 0, -1, 0, null, null), (0x3E, 0, -1, 0, null, null));
    Assert.Multiple(() => {
      Assert.That(results[1].Carry, Is.False);
      Assert.That(results[2], Is.EqualTo(new Outcome(true, 6)));
    });
  }

  [Test]
  public void Write_GivenAHandleThatIsNotOpen_ThenFailsWithInvalidHandle() {
    var (results, _) = Run(_empty, (0x40, 0, 9, 4, null, null));
    Assert.That(results[0], Is.EqualTo(new Outcome(true, 6)));
  }

  [Test]
  public void Write_GivenAReadOnlyHandle_ThenFailsWithAccessDeniedAndLeavesTheFile() {
    var (results, cpu) = Run(_withData, (0x3D, 0, 0, 0, "DATA.DAT", null), (0x40, 0, -1, 4, null, null));
    Assert.Multiple(() => {
      Assert.That(results[1], Is.EqualTo(new Outcome(true, 5)));
      Assert.That(cpu.FileContent("DATA.DAT"), Is.EqualTo("ABCDEFGH"));
    });
  }

  [Test]
  public void Read_GivenAWriteOnlyHandle_ThenFailsWithAccessDenied() {
    var (results, _) = Run(_withData, (0x3D, 1, 0, 0, "DATA.DAT", null), (0x3F, 0, -1, 4, null, null));
    Assert.That(results[1], Is.EqualTo(new Outcome(true, 5)));
  }

  [Test]
  public void ReadWrite_GivenAReadWriteHandle_ThenOverwritesInPlace() {
    var (results, cpu) = Run(_withData, (0x3D, 2, 0, 0, "DATA.DAT", null), (0x40, 0, -1, 4, null, null));
    Assert.Multiple(() => {
      Assert.That(results[1], Is.EqualTo(new Outcome(false, 4)));
      Assert.That(cpu.FileContent("DATA.DAT"), Is.EqualTo("WXYZEFGH"));
    });
  }

  [Test]
  public void Open_GivenAnInvalidAccessMode_ThenFailsWithInvalidAccessCode() {
    var (results, _) = Run(_withData, (0x3D, 3, 0, 0, "DATA.DAT", null));
    Assert.That(results[0], Is.EqualTo(new Outcome(true, 0x0C)));
  }

  [Test]
  public void Seek_GivenAnInvalidOrigin_ThenFailsWithInvalidFunction() {
    var (results, _) = Run(_withData, (0x3D, 0, 0, 0, "DATA.DAT", null), (0x42, 3, -1, 0, null, null));
    Assert.That(results[1], Is.EqualTo(new Outcome(true, 1)));
  }

  [Test]
  public void Seek_GivenANegativeOffsetFromTheEnd_ThenMovesBackwards() {
    // CX:DX = -3 from the end of eight bytes: the new position, in DX:AX, is 5.
    var (results, _) = Run(_withData, (0x3D, 0, 0, 0, "DATA.DAT", null), (0x42, 2, -1, unchecked((ushort)-3), null, null));
    Assert.That(results[1], Is.EqualTo(new Outcome(false, 5)));
  }

  [Test]
  public void Rename_GivenATargetThatExists_ThenFailsWithAccessDenied() {
    var disk = new Dictionary<string, byte[]> { ["A.DAT"] = [1], ["B.DAT"] = [2] };
    var (results, cpu) = Run(disk, (0x56, 0, 0, 0, "A.DAT", "B.DAT"));
    Assert.Multiple(() => {
      Assert.That(results[0], Is.EqualTo(new Outcome(true, 5)));
      Assert.That(cpu.FileBytes("A.DAT"), Is.EqualTo(new byte[] { 1 }));
      Assert.That(cpu.FileBytes("B.DAT"), Is.EqualTo(new byte[] { 2 }));
    });
  }

  [Test]
  public void Rename_GivenASourceThatIsMissing_ThenFailsWithFileNotFound() {
    var (results, _) = Run(_empty, (0x56, 0, 0, 0, "A.DAT", "B.DAT"));
    Assert.That(results[0], Is.EqualTo(new Outcome(true, 2)));
  }

  [Test]
  public void Delete_GivenAMissingName_ThenFailsWithFileNotFound() {
    var (results, _) = Run(_empty, (0x41, 0, 0, 0, "GONE.DAT", null));
    Assert.That(results[0], Is.EqualTo(new Outcome(true, 2)));
  }
}
