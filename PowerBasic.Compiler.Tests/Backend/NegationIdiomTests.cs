using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class NegationIdiomTests {

  [TestCase(8, false)]
  [TestCase(16, false)]
  [TestCase(8, true)]
  [TestCase(16, true)]
  public void Select_GivenZeroMinusInteger_ThenUsesOneNativeNegation(int width, bool optimize) {
    var type = width == 8 ? IrType.I8 : IrType.I16;
    var argument = new IrArgument(type, 0);
    var function = new IrFunction("Negate", type, [argument]);
    var entry = function.CreateBlock("entry");
    var result = entry.Append(new IrBinary(IrBinaryOp.Sub, new IrConstantInt(type, 0), argument));
    entry.Append(new IrRet(result));

    var machine = InstructionSelector.TrySelect(function, new SelectionTarget(Optimize: optimize));
    Assert.That(machine, Is.Not.Null);
    var instructions = machine!.AllInstructions.ToArray();
    var neg = instructions.SingleOrDefault(i => i.Opcode == MOpcode.Neg);
    Assert.That(neg, Is.Not.Null);
    Assert.Multiple(() => {
      Assert.That(instructions.Select(i => i.Opcode), Does.Not.Contain(MOpcode.Sub));
      Assert.That(neg!.Operands, Has.Count.EqualTo(1));
      Assert.That(neg.Effect.WrittenRegs, Is.EqualTo(new[] { 0 }));
      Assert.That(neg.Effect.ReadRegs, Is.EqualTo(new[] { 0 }));
      Assert.That(neg.Effect.WritesFlags, Is.True);
      Assert.That(((MOperand.Register)neg.Operands[0]).Reg.Size,
        Is.EqualTo(width == 8 ? MRegSize.Byte : MRegSize.Word));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Select_GivenLongNegation_ThenUsesNativeWidthOrThreadsTheBorrow(bool native) {
    var type = IrType.I32;
    var argument = new IrArgument(type, 0);
    var function = new IrFunction("NegateLong", type, [argument]);
    var entry = function.CreateBlock("entry");
    var result = entry.Append(new IrBinary(IrBinaryOp.Sub, new IrConstantInt(type, 0), argument));
    entry.Append(new IrRet(result));

    var machine = InstructionSelector.TrySelect(function,
      new SelectionTarget(Optimize: native, OptimizeSpeed: native, CpuLevel: native ? 386 : 86));
    Assert.That(machine, Is.Not.Null);
    var instructions = machine!.AllInstructions.ToArray();
    var neg = instructions.Single(i => i.Opcode == MOpcode.Neg);
    Assert.Multiple(() => {
      Assert.That(((MOperand.Register)neg.Operands[0]).Reg.Size,
        Is.EqualTo(native ? MRegSize.Dword : MRegSize.Word));
      Assert.That(instructions.Select(i => i.Opcode), Does.Not.Contain(MOpcode.Sub));
      if (!native)
        Assert.That(instructions.Single(i => i.Opcode == MOpcode.Sbb).Effect.ReadsFlags, Is.True);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Combine_GivenMultiplyByMinusOne_ThenSelectsNegation(bool constantFirst) {
    var type = IrType.I16;
    var argument = new IrArgument(type, 0);
    var minusOne = new IrConstantInt(type, -1);
    var function = new IrFunction("Negate", type, [argument]);
    var entry = function.CreateBlock("entry");
    var product = entry.Append(new IrBinary(IrBinaryOp.Mul,
      constantFirst ? minusOne : argument, constantFirst ? argument : minusOne));
    entry.Append(new IrRet(product));

    InstCombine.Run(function);
    var machine = InstructionSelector.TrySelect(function, new SelectionTarget(Optimize: true));
    Assert.That(machine, Is.Not.Null);
    Assert.That(machine!.AllInstructions.Select(i => i.Opcode),
      Does.Contain(MOpcode.Neg).And.Not.Contain(MOpcode.Imul).And.Not.Contain(MOpcode.Sub));
  }

  [TestCase(16, -32768L)]
  [TestCase(32, -2147483648L)]
  [TestCase(16, 0L)]
  [TestCase(32, 65536L)]
  public void Fold_GivenModularIntegerNegation_ThenPreservesItsWidth(int width, long value) {
    var type = width == 16 ? IrType.I16 : IrType.I32;
    var operand = new IrConstantInt(type, value);
    var zero = new IrConstantInt(type, 0);
    var first = (IrConstantInt)IrConstFold.TryFold(new IrBinary(IrBinaryOp.Sub, zero, operand))!;
    var second = (IrConstantInt)IrConstFold.TryFold(new IrBinary(IrBinaryOp.Sub, zero, first))!;
    Assert.That(second.Value, Is.EqualTo(value));
    var argument = new IrArgument(type, 0);
    Assert.That(InstCombine.Simplify(new IrBinary(IrBinaryOp.Sub, zero,
      new IrBinary(IrBinaryOp.Sub, zero, argument))), Is.SameAs(argument));
  }

  [Test]
  public void Execute_GivenEveryDialect_ThenBothModesPreserveNegationAndItsInput() {
    const string source = """
      10 A% = 7
      20 B% = 0 - A%
      30 C% = A% * -1
      40 D% = -(-A%)
      50 PRINT B%
      60 PRINT C%
      70 PRINT D%
      80 PRINT A%
      90 END
      """;
    foreach (var dialect in Enum.GetValues<Dialect>()) {
      string? faithful = null;
      foreach (var optimize in new[] { false, true }) {
        var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
        Assert.That(model.Errors, Is.Empty, $"{dialect}: {string.Join("; ", model.Errors)}");
        var generator = new CodeGenerator(model) { Optimize = optimize };
        var image = generator.EmitExecutable();
        Assert.That(generator.Errors, Is.Empty, $"{dialect}: {string.Join("; ", generator.Errors)}");
        Assert.That(generator.BackendRoutedNames, Does.Contain("main"), dialect.ToString());
        var run = Cpu8086.Run(image);
        Assert.That(run.ExitCode, Is.Zero, dialect.ToString());
        Assert.That(run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()),
          Is.EqualTo(new[] { "-7", "-7", "7", "7" }), dialect.ToString());
        if (optimize)
          Assert.That(run.Output, Is.EqualTo(faithful), dialect.ToString());
        else
          faithful = run.Output;
      }
    }
  }
}
