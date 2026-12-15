using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Runtime;

[TestFixture]
public sealed class PackedAlignmentTests {

  [TestCase(0xFFFF, 0)]
  [TestCase(0x0102, 3)]
  [TestCase(0xFFFA, 3)]
  [TestCase(0xFFFC, 4)]
  [TestCase(0xFFFE, 5)]
  public void Execute_GivenShortOrWrappingSpan_ThenOnlyScalarElementsAreTouched(int source, int count) {
    // The test CPU has no MMX support: reaching a packed access is itself a failure.
    // Use a separate data segment so wrapping the source cannot overwrite the instructions.
    var asm = new Assembler();
    asm.Mov(Reg.AX, Reg.CS);
    asm.Add(Reg.AX, 0x1000);
    asm.Mov(Reg.DS, Reg.AX);
    const int right = 0x0200;
    const int destination = 0x0300;
    const int sentinel = 0x4321;
    asm.Mov(Mem.Word(destination - 2), sentinel);
    asm.Mov(Mem.Word(destination + 2 * count), sentinel);
    for (var i = 0; i < count; ++i) {
      asm.Mov(Mem.Word((source + 2 * i) & 0xFFFF), i + 7);
      asm.Mov(Mem.Word(right + 2 * i), 2 * i + 1);
      asm.Mov(Mem.Word(destination + 2 * i), sentinel);
    }

    asm.Mov(Reg.BX, source);
    asm.Mov(Reg.SI, right);
    asm.Mov(Reg.DI, destination);
    asm.Mov(Reg.CX, count);
    asm.Call(asm.Lbl("rt_packed16_add"));

    var failure = asm.DefineLabel();
    for (var i = 0; i < count; ++i) {
      asm.Cmp(Mem.Word(destination + 2 * i), 3 * i + 8);
      asm.Jnz(failure);
    }
    asm.Cmp(Mem.Word(destination - 2), sentinel);
    asm.Jnz(failure);
    asm.Cmp(Mem.Word(destination + 2 * count), sentinel);
    asm.Jnz(failure);
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(failure);
    asm.Mov(Reg.AX, 0x4C01);
    asm.Int(0x21);

    var runtime = new DosRuntime { Target = RuntimeTarget.For("80586", ["MMX"]) };
    runtime.EmitProcedures(asm, section => section == "packed16");
    var writer = new MzExeWriter(asm.ToArray()) {
      StackPointer = 0xFFFE, MinExtraParagraphs = 0x2000,
    };
    Assert.That(Cpu8086.Run(writer.ToArray()).ExitCode, Is.Zero);
  }
}
