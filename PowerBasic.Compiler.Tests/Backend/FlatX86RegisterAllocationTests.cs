using PowerBasic.Compiler.Backend.X86Native;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class FlatX86RegisterAllocationTests {

  [TestCase(X86Machine.I386, 32)]
  [TestCase(X86Machine.Amd64, 32)]
  [TestCase(X86Machine.Amd64, 64)]
  public void Compile_GivenOverlappingIntegerValues_ThenArithmeticUsesRegisters(X86Machine machine, int bits) {
    var module = new IrModule("registers");
    var type = IrType.Integer(bits);
    var main = module.AddFunction(new IrFunction("main", type));
    var builder = new IrBuilder(main.CreateBlock("entry"));
    var a = builder.Add(new IrConstantInt(type, 10), new IrConstantInt(type, 20));
    var b = builder.Sub(new IrConstantInt(type, 70), new IrConstantInt(type, 12));
    builder.Ret(builder.Xor(a, b));

    var program = X86NativeCompiler.TryCompile(module, machine, out var declined);
    Assert.That(program, Is.Not.Null, declined);
    var asm = program!.Assembler;
    var entry = asm.Labels.Single(pair => asm.NameOf(pair.Key) == "main.entry").Value.Offset;
    var width = bits == 64 ? X86Width.Qword : X86Width.Dword;
    var expected = new X86Assembler(machine);
    expected.MovImmediate(width, X86Reg.Bx, 10);
    expected.AluImmediate(X86Alu.Add, width, X86Reg.Bx, 20);
    expected.MovImmediate(width, X86Reg.Si, 70);
    expected.AluImmediate(X86Alu.Sub, width, X86Reg.Si, 12);
    expected.Mov(width, X86Reg.Di, X86Reg.Bx);
    expected.Alu(X86Alu.Xor, width, X86Reg.Di, X86Reg.Si);
    Assert.That(asm.Text.Skip(entry).Take(expected.Text.Count), Is.EqualTo(expected.Text));
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Run_GivenArithmeticAndCalls_ThenResultsSurviveRegisterPressure(string platform) {
    const string source = """
      FUNCTION Calc&(BYVAL a&, BYVAL b&, BYVAL c&, BYVAL d&)
        Calc& = (a& + b&) * (c& - d&) + (a& XOR c&) - (b& AND d&)
      END FUNCTION
      PRINT Calc&(10, 20, 7, 3)
      PRINT Calc&(1, 2, 8, 4)
      """;
    var result = FlatTargets.Run(platform, source).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    Assert.That(result, Is.EqualTo(new[] { "133", "21" }));
  }
}
