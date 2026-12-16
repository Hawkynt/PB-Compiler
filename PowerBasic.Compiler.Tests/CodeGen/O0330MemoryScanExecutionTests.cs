using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>Execute the actual O0330 DOS byte-scan kernel against a fixed, independently known buffer.</summary>
[TestFixture]
public sealed class O0330MemoryScanExecutionTests {

  [TestCase(0x10, 6, 0)]
  [TestCase(0xff, 6, 1)]
  [TestCase(0x00, 6, 2)]
  [TestCase(0x20, 5, 4)]
  [TestCase(0x20, 4, 4)]
  [TestCase(0x7f, 6, 6)]
  [TestCase(0x10, 0, 0)]
  public void Execute_GivenBoundedBuffer_ThenReturnsFirstMatchOrLength(int needle, int count, int expected) {
    var asm = new Assembler();
    var runtime = new DosRuntime();
    // Little-endian stack words produce 10 FF 00 FF 20 00 in increasing address order.
    foreach (var word in new[] { 0x0020, 0xff00, 0xff10 }) {
      asm.Mov(Reg.AX, word);
      asm.Push(Reg.AX);
    }

    asm.Mov(Reg.DI, Reg.SP);
    asm.Mov(Reg.BX, Reg.SS);
    asm.Mov(Reg.AX, needle);
    asm.Mov(Reg.CX, count);
    asm.Call(asm.Lbl("rt_mem_scan"));
    var equal = asm.DefineLabel();
    asm.Cmp(Reg.AX, expected);
    asm.Je(equal);
    asm.Mov(Reg.AX, 0x4c01);
    asm.Int(0x21);
    asm.MarkLabel(equal);
    asm.Mov(Reg.AX, 0x4c00);
    asm.Int(0x21);
    runtime.EmitProcedures(asm, filter: section => section == "memory");

    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero);
  }
}
