using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0233HardwareConstantDivideTests {
  private static IrFunction Divide(IrBinaryOp op, long? divisor) {
    var fn = new IrFunction("D", IrType.I32,
      [new IrArgument(IrType.I32, 0), new IrArgument(IrType.I32, 1)]);
    var entry = fn.CreateBlock("entry");
    var rhs = divisor is { } value ? (IrValue)new IrConstantInt(IrType.I32, value) : fn.Parameters[1];
    entry.Append(new IrRet(entry.Append(new IrBinary(op, fn.Parameters[0], rhs))));
    return fn;
  }

  [TestCase(IrBinaryOp.SDiv, 2L, false)]
  [TestCase(IrBinaryOp.SRem, -2L, false)]
  [TestCase(IrBinaryOp.SDiv, -2147483648L, true)]
  [TestCase(IrBinaryOp.SRem, 2147483647L, true)]
  [TestCase(IrBinaryOp.SDiv, 4294967289L, true)]
  public void Select_GivenSafeConstantOnOptimized386_ThenUsesDwordIdiv(
      IrBinaryOp op, long divisor, bool speed) {
    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: speed, CpuLevel: 386);
    var machine = InstructionSelector.TrySelect(Divide(op, divisor), out var reason, target);
    Assert.That(machine, Is.Not.Null, reason);
    var instructions = machine!.AllInstructions.ToList();
    Assert.That(instructions.Any(i => i.Opcode == MOpcode.Call), Is.False);
    var divide = instructions.Single(i => i.Opcode == MOpcode.Idiv);
    Assert.That(divide.Operands[0], Is.EqualTo(new MOperand.Register(MReg.Physical_(Reg.ECX, MRegSize.Dword))));
    Assert.That(divide.Clobbers, Is.EquivalentTo(new[] { Reg.AX, Reg.CX, Reg.DX }));
    var result = new MOperand.Register(MReg.Physical_(op == IrBinaryOp.SDiv ? Reg.EAX : Reg.EDX, MRegSize.Dword));
    Assert.That(instructions.Skip(instructions.IndexOf(divide) + 1)
      .Any(i => i.Opcode == MOpcode.Mov && i.Operands.Count == 2 && i.Operands[1].Equals(result)), Is.True);
    MachineScheduler.Schedule(machine);
    var allocation = LinearScanAllocator.Allocate(machine, target, out var allocationReason);
    Assert.That(allocation, Is.Not.Null, $"allocation declined: {allocationReason}");
  }

  [TestCase(IrBinaryOp.SDiv, -1L, true, 386, "rt_ldiv")]
  [TestCase(IrBinaryOp.SRem, 4294967295L, true, 386, "rt_lmod")]
  [TestCase(IrBinaryOp.SDiv, 0L, true, 386, "rt_ldiv")]
  [TestCase(IrBinaryOp.SRem, 1L, true, 386, "rt_lmod")]
  [TestCase(IrBinaryOp.SDiv, null, true, 386, "rt_ldiv")]
  [TestCase(IrBinaryOp.SRem, 7L, true, 286, "rt_lmod")]
  [TestCase(IrBinaryOp.SDiv, 7L, false, 386, "rt_ldiv")]
  public void Select_GivenIneligibleDivide_ThenKeepsRuntime(
      IrBinaryOp op, long? divisor, bool optimize, int cpu, string label) {
    var machine = InstructionSelector.TrySelect(Divide(op, divisor), out var reason,
      new SelectionTarget(Optimize: optimize, CpuLevel: cpu));
    Assert.That(machine, Is.Not.Null, reason);
    Assert.That(machine!.AllInstructions.Single(i => i.Opcode == MOpcode.Call).Operands,
      Is.EqualTo(new[] { new MOperand.LabelRef(label) }));
    Assert.That(machine.AllInstructions.Any(i => i.Opcode == MOpcode.Idiv), Is.False);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenLongExtremaAndLiveDividend_ThenMatchesSignedArithmetic(bool optimize) {
    const string source = """
      $CPU 80386
      DECLARE SUB Report(BYVAL n&)
      Report 2147483647
      Report -2147483647 - 1
      Report -8
      END
      SUB Report(BYVAL n&) NOINLINE
        PRINT n& \ 7; n& MOD 7; n& \ -7; n& MOD -7; n&
      END SUB
      """;
    var syntax = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(syntax, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("Report"));
    var expected = new[] { int.MaxValue, int.MinValue, -8 }
      .SelectMany(n => new[] { n / 7, n % 7, n / -7, n % -7, n }.Select(v => v.ToString()));
    Assert.That(Cpu8086.Run(image).Output.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(expected));
  }
}
