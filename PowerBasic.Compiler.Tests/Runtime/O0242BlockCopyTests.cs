using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Runtime;

[TestFixture]
public sealed class O0242BlockCopyTests {

  [TestCase("8086", false, 1)]
  [TestCase("8086", true, 2)]
  [TestCase("80286", true, 2)]
  [TestCase("80386", false, 1)]
  [TestCase("80386", true, 4)]
  public void MemCopy_GivenTargetAndOptimizerMode_ThenUsesLegalTransferWidth(string cpu, bool optimize, int width) {
    var asm = new Assembler();
    var runtime = new DosRuntime { Target = RuntimeTarget.For(cpu), EnableTargetOptimizations = optimize };
    runtime.EmitProcedures(asm, name => name == "memory");
    var copy = asm.ToArray()[runtime.MemCopy.Position..runtime.MemSet.Position];
    Assert.Multiple(() => {
      // Only inspect rt_memcpy, not unrelated instructions elsewhere in the image.
      Assert.That(Contains(copy, [0xF3, 0xA4]), Is.True, "byte copy or remainder");
      Assert.That(Contains(copy, [0xF3, 0xA5]) && !Contains(copy, [0x66, 0xF3, 0xA5]), Is.EqualTo(width == 2), "word copy");
      Assert.That(Contains(copy, [0xF3, 0x66, 0xA5]) ||
        Contains(copy, [0x66, 0xF3, 0xA5]), Is.EqualTo(width == 4), "DWORD copy");
    });
  }

  [TestCase("8086", false)]
  [TestCase("8086", true)]
  [TestCase("80286", true)]
  [TestCase("80386", false)]
  [TestCase("80386", true)]
  public void MemCopy_GivenEveryRemainderAndUnalignedBuffers_ThenCopiesExactlyTheRequestedBytes(string cpu, bool optimize) {
    foreach (var length in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 10, 255, 256, 257 })
      CheckCopy(cpu, optimize, length);
  }

  private static void CheckCopy(string cpu, bool optimize, int length) {
    var asm = new Assembler();
    asm.Db(new byte[0x100]);
    var entry = asm.DefineLabel();
    asm.Jmp(entry);
    var runtime = new DosRuntime { Target = RuntimeTarget.For(cpu), EnableTargetOptimizations = optimize };
    runtime.EmitProcedures(asm, name => name == "memory");
    asm.Align(2);
    var input = asm.MarkLabel("input");
    var bytes = Enumerable.Range(0, length + 2).Select(i => (byte)(i * 37 + 13)).ToArray();
    asm.Db(bytes);
    asm.Align(2);
    var output = asm.MarkLabel("output");
    asm.Db(Enumerable.Repeat((byte)0xCC, length + 2).ToArray());
    var registers = asm.MarkLabel("registers");
    asm.Db(new byte[10]);
    asm.MarkLabel(entry);
    asm.Cld();
    // Use different segment:offset aliases of the two buffers to exercise the segment ABI.
    asm.Mov(Reg.DX, Reg.DS);
    asm.Inc(Reg.DX);
    asm.Mov(Reg.BX, Reg.DS);
    asm.Add(Reg.BX, 2);
    asm.Lea(Reg.SI, Mem.Word(input, 1 - 16));
    asm.Lea(Reg.DI, Mem.Word(output, 1 - 32));
    asm.Mov(Reg.CX, length);
    asm.Call(runtime.MemCopy);
    asm.Mov(Mem.Word(registers), Reg.CX);
    asm.Mov(Mem.Word(registers, 2), Reg.SI);
    asm.Mov(Mem.Word(registers, 4), Reg.DI);
    asm.Mov(Reg.AX, Reg.DS);
    asm.Mov(Mem.Word(registers, 6), Reg.AX);
    asm.Mov(Reg.AX, Reg.ES);
    asm.Mov(Mem.Word(registers, 8), Reg.AX);
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);

    var machine = Cpu8086.Run(asm.ToArray()[0x100..]);
    int Word(int offset) => machine.MemoryAt(0x100, registers.Position + offset) |
      machine.MemoryAt(0x100, registers.Position + offset + 1) << 8;
    var expected = new byte[] { 0xCC }.Concat(bytes.Skip(1).Take(length)).Append((byte)0xCC);
    Assert.Multiple(() => {
      Assert.That(Enumerable.Range(0, length + 2).Select(i => machine.MemoryAt(0x100, output.Position + i)),
        Is.EqualTo(expected), $"length {length}, including both guard bytes");
      Assert.That(Enumerable.Range(0, length + 2).Select(i => machine.MemoryAt(0x100, input.Position + i)),
        Is.EqualTo(bytes), "source unchanged");
      Assert.That(Word(0), Is.Zero, "CX exhausted");
      Assert.That(Word(2), Is.EqualTo(input.Position + 1 - 16 + length));
      Assert.That(Word(4), Is.EqualTo(output.Position + 1 - 32 + length));
      Assert.That(Word(6), Is.EqualTo(0x100), "DS restored");
      Assert.That(Word(8), Is.EqualTo(0x100), "ES restored");
    });
  }

  private static bool Contains(byte[] haystack, byte[] needle)
    => haystack.AsSpan().IndexOf(needle) >= 0;
}
