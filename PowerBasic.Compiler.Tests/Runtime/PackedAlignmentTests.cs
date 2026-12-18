using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;
using PowerBasic.Compiler.Tests.CodeGen;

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
    var image = Build(source, 0x0200, 0x0300, count);
    Assert.That(Cpu8086.Run(image).ExitCode, Is.Zero);
  }

  [TestCase(0x0100, 0x0200, 0x0300, 8)]
  [TestCase(0x0102, 0x0202, 0x0302, 11)]
  [TestCase(0x0102, 0x0204, 0x0302, 9)]
  [TestCase(0x0101, 0x0201, 0x0301, 9)]
  [TestCase(0x0106, 0x0206, 0x0306, 4)]
  public void Execute_GivenKnownResidues_ThenPackedHeadAndTailMatchScalar(
      int source, int right, int destination, int count) {
    var image = Build(source, right, destination, count);
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(image)), Is.EqualTo("OK"));
  }

  private static byte[] Build(int source, int right, int destination, int count) {
    // Use a separate data segment so wrapping the source cannot overwrite the instructions.
    var asm = new Assembler();
    asm.Mov(Reg.AX, Reg.CS);
    asm.Add(Reg.AX, 0x1000);
    asm.Mov(Reg.DS, Reg.AX);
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
    EmitExit(asm, true);
    asm.MarkLabel(failure);
    EmitExit(asm, false);

    var runtime = new DosRuntime { Target = RuntimeTarget.For("80586", ["MMX"]) };
    runtime.EmitProcedures(asm, section => section == "packed16");
    var writer = new MzExeWriter(asm.ToArray()) {
      StackPointer = 0xFFFE, MinExtraParagraphs = 0x2000,
    };
    return writer.ToArray();
  }

  private static void EmitExit(Assembler asm, bool success) {
    asm.Mov(Reg.AH, 2);
    asm.Mov(Reg.DL, success ? 'O' : 'N');
    asm.Int(0x21);
    asm.Mov(Reg.AH, 2);
    asm.Mov(Reg.DL, success ? 'K' : 'O');
    asm.Int(0x21);
    asm.Mov(Reg.AX, success ? 0x4C00 : 0x4C01);
    asm.Int(0x21);
  }
}
