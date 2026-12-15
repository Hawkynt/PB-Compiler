using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>Execute the directional DOS kernels against overlapping storage and known-answer bytes.</summary>
[TestFixture]
public sealed class O0330MemoryMoveExecutionTests {

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenDirectionCompatibleOverlap_ThenPreservesSnapshotBytes(bool backward) {
    var asm = new Assembler();
    var runtime = new DosRuntime();
    foreach (var word in new[] { 0x0605, 0x0403, 0x0201 }) {
      asm.Mov(Reg.AX, word);
      asm.Push(Reg.AX);
    }

    asm.Mov(Reg.SI, Reg.SP);
    asm.Mov(Reg.DI, Reg.SP);
    if (backward)
      asm.Add(Reg.DI, 2);
    else
      asm.Add(Reg.SI, 2);
    asm.Mov(Reg.DX, Reg.SS);
    asm.Mov(Reg.BX, Reg.SS);
    asm.Mov(Reg.CX, 4);
    asm.Call(asm.Lbl(backward ? "rt_memmove_backward" : "rt_memcpy"));
    var failure = asm.DefineLabel();
    foreach (var word in backward ? new[] { 0x0201, 0x0201, 0x0403 } : new[] { 0x0403, 0x0605, 0x0605 }) {
      asm.Pop(Reg.AX);
      asm.Cmp(Reg.AX, word);
      asm.Jne(failure);
    }
    asm.Mov(Reg.AX, 0x4c00);
    asm.Int(0x21);
    asm.MarkLabel(failure);
    asm.Mov(Reg.AX, 0x4c01);
    asm.Int(0x21);
    runtime.EmitProcedures(asm, filter: section => section == "memory");

    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero);
  }
}
