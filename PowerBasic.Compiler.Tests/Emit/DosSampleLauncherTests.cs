using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class DosSampleLauncherTests {

  [Test]
  public void Timer_GivenInterruptFrames_ThenPreservesRegistersAndBoundsTheCapture() {
    var asm = new Assembler();
    var handler = asm.DefineLabel();
    var oldHandler = asm.DefineLabel();
    var oldVector = asm.DefineLabel();
    var parent = asm.DefineLabel();
    var header = asm.DefineLabel();
    var buffer = asm.DefineLabel();
    var afterSample = asm.DefineLabel();
    var failure = asm.DefineLabel();

    asm.Mov(Reg.AX, Reg.CS);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Mov(Mem.Word(oldVector), Imm.OffsetOf(oldHandler));
    asm.Mov(Mem.Word(oldVector, 2), Reg.CS);
    asm.Sub(Reg.AX, 0x10);
    asm.Mov(Reg.ES, Reg.AX);
    asm.Mov(Mem.Word(0).Es(), 0x20CD);
    asm.Mov(Mem.Word(0x16).Es(), 0x1234);
    asm.Mov(Mem.Word(parent), 0x4321);

    // PUSHF/PUSH CS/CALL creates the same saved FLAGS:CS:IP frame as IRQ0.
    asm.Pushf();
    asm.Push(Reg.CS);
    asm.Call(handler);
    asm.Cmp(Mem.Word(header, 42), 0);
    asm.Jnz(failure);

    asm.Mov(Mem.Word(0x16).Es(), 0x4321);
    asm.Mov(Reg.AX, 0x1234);
    asm.Mov(Reg.BX, 0x2345);
    asm.Mov(Reg.BP, 0x3456);
    asm.Stc();
    asm.Pushf();
    asm.Push(Reg.CS);
    asm.Call(handler);
    asm.MarkLabel(afterSample);
    asm.Jnc(failure);
    asm.Cmp(Reg.AX, 0x1234);
    asm.Jnz(failure);
    asm.Cmp(Reg.BX, 0x2345);
    asm.Jnz(failure);
    asm.Cmp(Reg.BP, 0x3456);
    asm.Jnz(failure);
    asm.Cmp(Mem.Word(header, 42), 2);
    asm.Jnz(failure);
    asm.Mov(Reg.AX, Reg.CS);
    asm.Cmp(Mem.Word(header, 40), Reg.AX);
    asm.Jnz(failure);
    asm.Cmp(Mem.Word(buffer), Imm.OffsetOf(afterSample));
    asm.Jnz(failure);

    asm.Mov(Mem.Word(header, 42), DosSampleLauncher.BufferBytes);
    asm.Pushf();
    asm.Push(Reg.CS);
    asm.Call(handler);
    asm.Cmp(Mem.Word(header, 42), DosSampleLauncher.BufferBytes);
    asm.Jnz(failure);
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(failure);
    asm.Mov(Reg.AX, 0x4C01);
    asm.Int(0x21);

    asm.MarkLabel(oldHandler);
    asm.Iret();
    DosSampleLauncher.EmitTimerHandler(asm, handler, oldVector, parent, header, buffer);
    asm.MarkLabel(oldVector);
    asm.Dw(0);
    asm.Dw(0);
    asm.MarkLabel(parent);
    asm.Dw(0);
    asm.MarkLabel(header);
    asm.Db(new byte[44]);
    asm.MarkLabel(buffer);
    asm.Db(new byte[DosSampleLauncher.BufferBytes]);

    var exe = new MzExeWriter(asm.ToArray()) { StackPointer = 0xFFFE }.ToArray();
    Assert.That(Cpu8086.Run(exe).ExitCode, Is.Zero);
  }

  [Test]
  public void Build_GivenDistinctDosNames_ThenProducesMzLauncher() {
    var exe = DosSampleLauncher.Build("BASE.EXE", "BASE.SMP", new string('A', 64));
    Assert.That(exe[..2], Is.EqualTo(new byte[] { 0x4D, 0x5A }));
  }

  [TestCase("longfilename.exe", "BASE.SMP")]
  [TestCase("BASE.EXE", "base.exe")]
  [TestCase("DIR\\BASE.EXE", "BASE.SMP")]
  public void Build_GivenInvalidNames_ThenRejects(string target, string capture) {
    Assert.Throws<ArgumentException>(() => DosSampleLauncher.Build(target, capture, new string('A', 64)));
  }
}
