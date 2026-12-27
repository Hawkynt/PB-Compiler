using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Runtime;

/// <summary>
/// The DOS-block allocator stage 3 of #954 moves the dynamic arrays onto, called directly: every
/// block one DOS block with a header paragraph that holds its byte count, zero-filled, grown in
/// place when DOS can and moved otherwise, failures as CF=1 with the BASIC error in AX.
/// </summary>
[TestFixture]
public sealed class DosBlockAllocatorTests {

  private const ushort _DATA = 0x0100;     // DS of a raw image under Cpu8086
  private const int _CELLS = 0x4000;       // where the harness keeps what each call answered

  /// <summary>A small program around the allocator: <paramref name="body"/> calls it, then the program exits.</summary>
  private static Cpu8086 Run(Action<Assembler, Harness> body) {
    var asm = new Assembler();
    var harness = new Harness(asm);
    body(asm, harness);
    asm.Mov(Reg.AX, (Imm)0x4c00);
    asm.Int(0x21);
    new DosRuntime().EmitProcedures(asm, section => section == "dosblock");
    var cpu = Cpu8086.Run(asm.ToArray());
    Assert.That(cpu.ExitCode, Is.Zero);
    return cpu;
  }

  /// <summary>Records AX and the carry after a call in result cell <c>n</c>, and can fill or read a block.</summary>
  private sealed class Harness(Assembler asm) {
    private int _next;

    /// <summary>Calls <paramref name="routine"/> and records AX and CF in the next cell; answers that cell.</summary>
    public int Call(string routine) {
      var cell = this._next++;
      asm.Call(asm.Lbl(routine));
      asm.Mov(Mem.Word(_CELLS + 4 * cell), Reg.AX);
      asm.Mov(Reg.AX, (Imm)0);
      asm.Adc(Reg.AX, (Imm)0);
      asm.Mov(Mem.Word(_CELLS + 4 * cell + 2), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(_CELLS + 4 * cell));
      return cell;
    }

    public void Alloc(int bytes) {
      asm.Mov(Reg.AX, (Imm)(bytes & 0xFFFF));
      asm.Mov(Reg.DX, (Imm)(bytes >> 16));
    }

    /// <summary>Writes 1, 2, 3, ... into the first <paramref name="bytes"/> bytes of the block whose segment is in cell <paramref name="cell"/>.</summary>
    public void Fill(int cell, int bytes) {
      asm.Push(Reg.ES);
      asm.Mov(Reg.ES, Mem.Word(_CELLS + 4 * cell));
      for (var i = 0; i < bytes; ++i)
        asm.Mov(Mem.Byte(i).Es(), (Imm)(i + 1));
      asm.Pop(Reg.ES);
    }

    public void SegmentOf(int cell, Reg target) => asm.Mov(target, Mem.Word(_CELLS + 4 * cell));
  }

  private static ushort Answer(Cpu8086 cpu, int cell)
    => (ushort)(cpu.MemoryAt(_DATA, _CELLS + 4 * cell) | cpu.MemoryAt(_DATA, _CELLS + 4 * cell + 1) << 8);

  private static bool Carry(Cpu8086 cpu, int cell) => cpu.MemoryAt(_DATA, _CELLS + 4 * cell + 2) != 0;

  private static ushort HeaderOf(Cpu8086 cpu, ushort data)
    => (ushort)(cpu.MemoryAt((ushort)(data - 1), 0) | cpu.MemoryAt((ushort)(data - 1), 1) << 8);

  private static byte[] Bytes(Cpu8086 cpu, ushort segment, int count)
    => [.. Enumerable.Range(0, count).Select(i => cpu.MemoryAt(segment, i))];

  [Test]
  public void Alloc_ThenTheBlockHasAHeaderParagraphWithItsByteCount_AndIsZeroFilled_EvenWhereAFreedBlockLeftBytes() {
    var first = 0;
    var second = 0;
    var cpu = Run((asm, h) => {
      h.Alloc(100);
      first = h.Call("rt_dosblk_alloc");
      h.Fill(first, 100);
      h.SegmentOf(first, Reg.AX);
      h.Call("rt_dosblk_free");
      h.Alloc(100);
      second = h.Call("rt_dosblk_alloc");
    });
    var data = Answer(cpu, second);

    Assert.Multiple(() => {
      Assert.That(Carry(cpu, first) || Carry(cpu, second), Is.False);
      Assert.That(data, Is.EqualTo(Answer(cpu, first)), "the freed block is handed out again");
      Assert.That(HeaderOf(cpu, data), Is.EqualTo(100));
      Assert.That(Bytes(cpu, data, 100), Is.All.Zero);
      Assert.That(cpu.DosBlocks[(ushort)(data - 1)], Is.EqualTo(1 + 7), "one header paragraph and seven for 100 bytes");
    });
  }

  [TestCase(0, 1)]
  [TestCase(1, 2)]
  [TestCase(16, 2)]
  [TestCase(17, 3)]
  [TestCase(0xFFFF, 4097)]
  public void Alloc_GivenAByteCount_ThenItTakesItsParagraphsAndOneMore(int bytes, int paragraphs) {
    var cell = 0;
    var cpu = Run((asm, h) => {
      h.Alloc(bytes);
      cell = h.Call("rt_dosblk_alloc");
    });
    Assert.That(Carry(cpu, cell), Is.False);
    Assert.That(cpu.DosBlocks[(ushort)(Answer(cpu, cell) - 1)], Is.EqualTo(paragraphs));
  }

  [TestCase(0x10000)]
  [TestCase(0x30000)]
  public void Alloc_GivenMoreThan65535Bytes_ThenItIsError9_AndNothingIsAllocated(int bytes) {
    var cell = 0;
    var cpu = Run((asm, h) => {
      h.Alloc(bytes);
      cell = h.Call("rt_dosblk_alloc");
    });
    Assert.Multiple(() => {
      Assert.That(Carry(cpu, cell), Is.True);
      Assert.That(Answer(cpu, cell), Is.EqualTo(9));
      Assert.That(cpu.DosBlocks, Is.Empty);
    });
  }

  [Test]
  public void Alloc_WhenDosHasNoBlockThatLarge_ThenItIsError7_AndTheBlocksBeforeItStay() {
    // the emulated arena is 8000h paragraphs: seven blocks of 4097 fit, the eighth does not
    var cells = new int[8];
    var cpu = Run((asm, h) => {
      for (var i = 0; i < 8; ++i) {
        h.Alloc(0xFFFF);
        cells[i] = h.Call("rt_dosblk_alloc");
      }
    });
    Assert.Multiple(() => {
      Assert.That(cells.Take(7).Select(cell => Carry(cpu, cell)), Is.All.False);
      Assert.That(Carry(cpu, cells[7]), Is.True);
      Assert.That(Answer(cpu, cells[7]), Is.EqualTo(7));
      Assert.That(cpu.DosBlocks, Has.Count.EqualTo(7));
    });
  }

  [Test]
  public void Free_GivenNoBlock_ThenNothingHappens() {
    var cpu = Run((asm, h) => {
      asm.Xor(Reg.AX, Reg.AX);
      h.Call("rt_dosblk_free");
    });
    Assert.That(cpu.DosBlocks, Is.Empty);
  }

  [Test]
  public void Resize_WhenTheBlockCanGrowWhereItIs_ThenItKeepsItsSegmentAndBytes_AndTheNewBytesAreZero() {
    var block = 0;
    var resized = 0;
    var cpu = Run((asm, h) => {
      h.Alloc(32);
      block = h.Call("rt_dosblk_alloc");
      h.Fill(block, 32);
      h.SegmentOf(block, Reg.BX);
      h.Alloc(300);
      resized = h.Call("rt_dosblk_resize");
    });
    var data = Answer(cpu, resized);
    Assert.Multiple(() => {
      Assert.That(Carry(cpu, resized), Is.False);
      Assert.That(data, Is.EqualTo(Answer(cpu, block)));
      Assert.That(HeaderOf(cpu, data), Is.EqualTo(300));
      Assert.That(Bytes(cpu, data, 32), Is.EqualTo(Enumerable.Range(1, 32).Select(i => (byte)i)));
      Assert.That(Bytes(cpu, data, 300).Skip(32), Is.All.Zero);
      Assert.That(cpu.DosBlocks[(ushort)(data - 1)], Is.EqualTo(1 + 19));
    });
  }

  [Test]
  public void Resize_WhenAnotherBlockFollows_ThenItMoves_TheKeptBytesAreCopied_AndTheOldBlockIsFreed() {
    var block = 0;
    var after = 0;
    var resized = 0;
    var cpu = Run((asm, h) => {
      h.Alloc(32);
      block = h.Call("rt_dosblk_alloc");
      h.Alloc(16);
      after = h.Call("rt_dosblk_alloc");
      h.Fill(block, 32);
      h.SegmentOf(block, Reg.BX);
      h.Alloc(1000);
      resized = h.Call("rt_dosblk_resize");
    });
    var data = Answer(cpu, resized);
    Assert.Multiple(() => {
      Assert.That(Carry(cpu, resized), Is.False);
      Assert.That(data, Is.Not.EqualTo(Answer(cpu, block)));
      Assert.That(HeaderOf(cpu, data), Is.EqualTo(1000));
      Assert.That(Bytes(cpu, data, 32), Is.EqualTo(Enumerable.Range(1, 32).Select(i => (byte)i)));
      Assert.That(Bytes(cpu, data, 1000).Skip(32), Is.All.Zero);
      Assert.That(cpu.DosBlocks.Keys, Is.EquivalentTo(new[] { (ushort)(Answer(cpu, after) - 1), (ushort)(data - 1) }),
        "the old block is given back");
    });
  }

  [Test]
  public void Resize_GivenFewerBytes_ThenItShrinksWhereItIs_AndKeepsThePrefix() {
    var block = 0;
    var resized = 0;
    var cpu = Run((asm, h) => {
      h.Alloc(200);
      block = h.Call("rt_dosblk_alloc");
      h.Fill(block, 200);
      h.SegmentOf(block, Reg.BX);
      h.Alloc(10);
      resized = h.Call("rt_dosblk_resize");
    });
    var data = Answer(cpu, resized);
    Assert.Multiple(() => {
      Assert.That(data, Is.EqualTo(Answer(cpu, block)));
      Assert.That(HeaderOf(cpu, data), Is.EqualTo(10));
      Assert.That(Bytes(cpu, data, 10), Is.EqualTo(Enumerable.Range(1, 10).Select(i => (byte)i)));
      Assert.That(cpu.DosBlocks[(ushort)(data - 1)], Is.EqualTo(1 + 1));
    });
  }

  [Test]
  public void Resize_WhenNoBlockAnywhereIsLargeEnough_ThenItIsError7_AndTheOldBlockStays() {
    var block = 0;
    var resized = 0;
    var cpu = Run((asm, h) => {
      h.Alloc(32);
      block = h.Call("rt_dosblk_alloc");
      for (var i = 0; i < 7; ++i) {
        h.Alloc(0xFFFF);
        h.Call("rt_dosblk_alloc");
      }
      h.Fill(block, 32);
      h.SegmentOf(block, Reg.BX);
      h.Alloc(0xFFFF);
      resized = h.Call("rt_dosblk_resize");
    });
    var data = Answer(cpu, block);
    Assert.Multiple(() => {
      Assert.That(Carry(cpu, resized), Is.True);
      Assert.That(Answer(cpu, resized), Is.EqualTo(7));
      Assert.That(HeaderOf(cpu, data), Is.EqualTo(32));
      Assert.That(Bytes(cpu, data, 32), Is.EqualTo(Enumerable.Range(1, 32).Select(i => (byte)i)));
    });
  }

  [Test]
  public void Resize_GivenMoreThan65535Bytes_ThenItIsError9_AndTheBlockStays() {
    var block = 0;
    var resized = 0;
    var cpu = Run((asm, h) => {
      h.Alloc(32);
      block = h.Call("rt_dosblk_alloc");
      h.SegmentOf(block, Reg.BX);
      h.Alloc(0x10000);
      resized = h.Call("rt_dosblk_resize");
    });
    Assert.Multiple(() => {
      Assert.That(Carry(cpu, resized), Is.True);
      Assert.That(Answer(cpu, resized), Is.EqualTo(9));
      Assert.That(HeaderOf(cpu, Answer(cpu, block)), Is.EqualTo(32));
    });
  }
}
