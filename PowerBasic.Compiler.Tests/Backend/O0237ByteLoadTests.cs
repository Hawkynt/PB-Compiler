using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0237ByteLoadTests {

  [TestCase(false, 386, true, false)]
  [TestCase(true, 386, true, false)]
  [TestCase(false, 486, true, false)]
  [TestCase(true, 286, true, false)]
  [TestCase(false, 386, false, false)]
  [TestCase(true, 86, false, false)]
  [TestCase(false, 386, true, true)]
  [TestCase(true, 386, true, true)]
  public void Selection_GivenByteLoad_WhenWidened_ThenOnlyEligibleTargetsFuse(
      bool isSigned, int cpu, bool isOptimized, bool isLong) {
    var byteType = isSigned ? IrType.I8 : IrType.U8;
    var resultType = isLong ? IrType.I32 : IrType.I16;
    var fn = new IrFunction("Widen", resultType);
    var entry = fn.CreateBlock("entry");
    var cell = entry.Append(new IrAlloca(byteType));
    entry.Append(new IrStore(new IrConstantInt(byteType, 127), cell));
    var load = entry.Append(new IrLoad(byteType, cell));
    entry.Append(new IrStore(new IrConstantInt(byteType, 0), cell));
    var cast = entry.Append(new IrCast(isSigned ? IrCastOp.SExt : IrCastOp.ZExt, load, resultType));
    entry.Append(new IrRet(cast));

    var selected = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: isOptimized, CpuLevel: cpu));
    Assert.That(selected, Is.Not.Null);
    var instructions = selected!.AllInstructions.ToArray();
    var extensions = instructions.Where(i => i.Opcode.ToString() is "Movzx" or "Movsx").ToArray();
    if (!isOptimized || cpu < 386) {
      Assert.That(extensions, Is.Empty);
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.Mov
        && i.Operands[1] is MOperand.StackSlot { Size: MRegSize.Byte }), Is.True);
      return;
    }

    Assert.That(extensions, Has.Length.EqualTo(1));
    var extension = extensions[0];
    Assert.Multiple(() => {
      Assert.That(extension.Opcode.ToString(), Is.EqualTo(isSigned ? "Movsx" : "Movzx"));
      Assert.That(extension.Operands[0], Is.InstanceOf<MOperand.Register>());
      Assert.That(extension.Operands[1], Is.EqualTo(new MOperand.StackSlot(0, MRegSize.Byte)));
      Assert.That(extension.Effect.ReadsMemory, Is.True);
      Assert.That(extension.Effect.WritesMemory, Is.False);
      Assert.That(extension.Effect.WritesFlags, Is.False);
      Assert.That(instructions.Count(i => i.Effect.ReadsMemory), Is.EqualTo(1));
      Assert.That(Array.IndexOf(instructions, extension), Is.LessThan(Array.FindLastIndex(instructions,
        i => i.Effect.WritesMemory)), "the read must precede the overwriting store");
    });
  }

  [Test]
  public void Selection_GivenSharedLoad_WhenWidenedTwice_ThenRetainsTheOriginalByte() {
    var fn = new IrFunction("Shared", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var cell = entry.Append(new IrAlloca(IrType.U8));
    var load = entry.Append(new IrLoad(IrType.U8, cell));
    var a = entry.Append(new IrCast(IrCastOp.ZExt, load, IrType.I16));
    var b = entry.Append(new IrCast(IrCastOp.SExt, load, IrType.I16));
    entry.Append(new IrRet(entry.Append(new IrBinary(IrBinaryOp.Add, a, b))));

    var selected = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: true, CpuLevel: 386));
    Assert.That(selected, Is.Not.Null);
    Assert.That(selected!.AllInstructions.Any(i => i.Opcode.ToString() is "Movzx" or "Movsx"), Is.False);
  }

  private const string _SOURCE = """
    $CPU {0}
    DECLARE FUNCTION UnsignedWord%(BYREF b AS BYTE)
    DECLARE FUNCTION SignedWord%(BYREF b AS SBYTE)
    DECLARE FUNCTION UnsignedLong&(BYREF b AS BYTE)
    DECLARE FUNCTION SignedLong&(BYREF b AS SBYTE)
    DIM u AS BYTE, s AS SBYTE
    u = 0 : s = 0
    PRINT UnsignedWord%(u); SignedWord%(s); UnsignedLong&(u); SignedLong&(s)
    u = 127 : s = 127
    PRINT UnsignedWord%(u); SignedWord%(s); UnsignedLong&(u); SignedLong&(s)
    u = 128 : s = -128
    PRINT UnsignedWord%(u); SignedWord%(s); UnsignedLong&(u); SignedLong&(s)
    u = 255 : s = -1
    PRINT UnsignedWord%(u); SignedWord%(s); UnsignedLong&(u); SignedLong&(s)
    END
    FUNCTION UnsignedWord%(BYREF b AS BYTE) NOINLINE
      UnsignedWord% = b
    END FUNCTION
    FUNCTION SignedWord%(BYREF b AS SBYTE) NOINLINE
      SignedWord% = b
    END FUNCTION
    FUNCTION UnsignedLong&(BYREF b AS BYTE) NOINLINE
      UnsignedLong& = b
    END FUNCTION
    FUNCTION SignedLong&(BYREF b AS SBYTE) NOINLINE
      SignedLong& = b
    END FUNCTION
    """;

  [TestCase("8086", false)]
  [TestCase("8086", true)]
  [TestCase("80386", false)]
  [TestCase("80386", true)]
  public void Run_GivenByteBoundaries_ThenBothModesPrintTheSameValues(string cpu, bool isOptimized) {
    var source = string.Format(_SOURCE, cpu);
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = isOptimized };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    foreach (var name in new[] { "UnsignedWord", "SignedWord", "UnsignedLong", "SignedLong" })
      Assert.That(generator.BackendRoutedNames, Does.Contain(name));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    Assert.That(run.Output, Is.EqualTo(" 0  0  0  0 \r\n 127  127  127  127 \r\n"
      + " 128 -128  128 -128 \r\n 255 -1  255 -1 \r\n"));
  }
}
