using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Runtime;

[TestFixture]
public sealed class SwarRuntimeTests {
  [TestCase("8086", "add")]
  [TestCase("8086", "sub")]
  [TestCase("8086", "and")]
  [TestCase("8086", "or")]
  [TestCase("8086", "xor")]
  [TestCase("8086", "not")]
  [TestCase("80386", "add")]
  [TestCase("80386", "sub")]
  [TestCase("80386", "and")]
  [TestCase("80386", "or")]
  [TestCase("80386", "xor")]
  [TestCase("80386", "not")]
  public void Execute_GivenPackedByteKernel_ThenMatchesIndependentScalarLanes(string cpu, string operation) {
    // Includes no full vector, exact vectors, all possible tail lengths and an unaligned start.
    foreach (var count in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 257 })
      foreach (var inPlace in new[] { false, true })
        CheckKernel(cpu, operation, count, inPlace);
  }

  private static void CheckKernel(string cpu, string operation, int count, bool inPlace) {
    var left = Enumerable.Range(0, count + 2).Select(i => (byte)(i * 127 + 255)).ToArray();
    var right = Enumerable.Range(0, count + 2).Select(i => (byte)(i * 131 + 1)).ToArray();
    var destination = inPlace ? left.ToArray() : Enumerable.Repeat((byte)77, count + 2).ToArray();
    var expected = destination.ToArray();
    for (var i = 1; i <= count; ++i)
      expected[i] = Scalar(operation, left[i], right[i]);

    var asm = new Assembler();
    asm.Db(new byte[0x100]);
    var entry = asm.DefineLabel();
    asm.Jmp(entry);
    var a = asm.MarkLabel("a");
    asm.Db(left);
    var b = asm.MarkLabel("b");
    asm.Db(right);
    var c = inPlace ? a : asm.MarkLabel("c");
    if (!inPlace)
      asm.Db(destination);
    asm.MarkLabel(entry);
    asm.Mov(Reg.BX, Imm.OffsetOf(a, 1));
    asm.Mov(Reg.SI, Imm.OffsetOf(b, 1));
    asm.Mov(Reg.DI, Imm.OffsetOf(c, 1));
    asm.Mov(Reg.CX, count);
    asm.Call(asm.Lbl("rt_packed8_" + operation));
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    new DosRuntime { Target = RuntimeTarget.For(cpu) }.EmitProcedures(asm, section => section == "packed8");

    var machine = Cpu8086.Run(asm.ToArray()[0x100..]);
    byte[] Read(Label label) => Enumerable.Range(0, count + 2)
      .Select(i => machine.MemoryAt(0x100, label.Position + i)).ToArray();
    Assert.Multiple(() => {
      Assert.That(machine.ExitCode, Is.Zero);
      Assert.That(Read(c), Is.EqualTo(expected), $"destination: count={count}, in-place={inPlace}");
      Assert.That(Read(b), Is.EqualTo(right), "right input must not change");
      if (!inPlace)
        Assert.That(Read(a), Is.EqualTo(left), "left input must not change");
      if (count >= 8)
        Assert.That(machine.OperandSizePrefixes > 0, Is.EqualTo(cpu == "80386"),
          "only a 386+ kernel may execute operand-size prefixes");
    });
  }

  private static byte Scalar(string operation, byte left, byte right) => unchecked((byte)(operation switch {
    "add" => left + right,
    "sub" => left - right,
    "and" => left & right,
    "or" => left | right,
    "xor" => left ^ right,
    "not" => ~left,
    _ => throw new ArgumentOutOfRangeException(nameof(operation)),
  }));
}
