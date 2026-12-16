using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendBranchlessSelectTests {

  private static SelectionTarget Target(int cpu, bool optimize = true, bool size = false, bool cost = true)
    => new(Optimize: optimize, OptimizeSpeed: !size, OptimizeSize: size,
      Cost: cost ? TargetCost.For(cpu, !size, size) : null, CpuLevel: cpu);

  private static IrFunction Choice(IrCmpPred predicate, bool constantArms, bool mirror = false) {
    var a = new IrArgument(IrType.I16, 0);
    var b = new IrArgument(IrType.I16, 1);
    // the register arms choose a third value: select(a > b, a, b) would be a MAX, which O0248
    // selects through its own min/max sequence before O0108 is consulted
    var c = new IrArgument(IrType.I16, 2);
    var fn = new IrFunction("Choice", IrType.I16, constantArms ? [a, b] : [a, b, c]);
    var entry = fn.CreateBlock("entry");
    var lhs = mirror ? (IrValue)new IrConstantInt(IrType.I16, 3) : a;
    var condition = entry.Append(new IrCmp(predicate, lhs, b));
    IrValue whenTrue = constantArms ? new IrConstantInt(IrType.I16, short.MinValue) : a;
    IrValue whenFalse = constantArms ? new IrConstantInt(IrType.I16, 12345) : c;
    entry.Append(new IrRet(entry.Append(new IrSelect(condition, whenTrue, whenFalse))));
    return fn;
  }

  private static MInstr[] Select(IrFunction fn, SelectionTarget target) {
    var result = InstructionSelector.TrySelect(fn, out var reason, target);
    Assert.That(result, Is.Not.Null, reason);
    return result!.AllInstructions.ToArray();
  }

  [TestCase(486, false, MOpcode.SetccMask)]
  [TestCase(586, true, MOpcode.SetccMask)]
  [TestCase(686, true, MOpcode.Cmovcc)]
  [TestCase(686, false, MOpcode.Cmovcc)]
  public void Select_GivenProfitableArms_ThenNoConditionalBranch(int cpu, bool constants, MOpcode opcode) {
    var instructions = Select(Choice(IrCmpPred.Sgt, constants), Target(cpu));
    Assert.That(instructions.Select(i => i.Opcode), Does.Not.Contain(MOpcode.Jcc));
    var select = instructions.Single(i => i.Opcode == opcode);
    Assert.That(select.Condition, Is.EqualTo(Condition.Greater));
    Assert.That(select.Effect.ReadsFlags, Is.True);
  }

  [TestCase(86, true, false, true)]
  [TestCase(386, true, false, true)]
  [TestCase(486, true, false, true)] // the immediate arm costs more than the model permits
  [TestCase(686, false, false, true)]
  [TestCase(686, true, true, true)]
  [TestCase(686, true, false, false)]
  public void Select_GivenAnUnprofitableOrDisabledTarget_ThenKeepsTheDiamond(
      int cpu, bool optimize, bool size, bool cost) {
    var instructions = Select(Choice(IrCmpPred.Sgt, true), Target(cpu, optimize, size, cost));
    Assert.That(instructions.Select(i => i.Opcode), Does.Contain(MOpcode.Jcc));
    Assert.That(instructions.Any(i => i.Opcode is MOpcode.SetccMask or MOpcode.Cmovcc), Is.False);
  }

  [Test]
  public void Select_GivenAnImmediateOnTheLeft_ThenMirrorsTheSignedPredicate() {
    var instructions = Select(Choice(IrCmpPred.Sgt, true, mirror: true), Target(586));
    Assert.That(instructions.Single(i => i.Opcode == MOpcode.SetccMask).Condition, Is.EqualTo(Condition.Less));
  }

  [Test]
  public void Select_GivenUnsignedComparison_ThenRetainsUnsignedFlags() {
    var instructions = Select(Choice(IrCmpPred.Ult, true), Target(686));
    Assert.That(instructions.Single(i => i.Opcode == MOpcode.Cmovcc).Condition, Is.EqualTo(Condition.Below));
  }

  [Test]
  public void Select_GivenLongConstantArms_ThenBothWordsUseTheSameNonzeroCondition() {
    var condition = new IrArgument(IrType.I1, 0);
    var fn = new IrFunction("Wide", IrType.I32, [condition]);
    var entry = fn.CreateBlock("entry");
    entry.Append(new IrRet(entry.Append(new IrSelect(condition,
      new IrConstantInt(IrType.I32, 0x12345678), new IrConstantInt(IrType.I32, -1234567)))));
    var instructions = Select(fn, Target(686));
    Assert.That(instructions.Select(i => i.Opcode), Does.Not.Contain(MOpcode.Jcc));
    var moves = instructions.Where(i => i.Opcode == MOpcode.Cmovcc).ToArray();
    Assert.That(moves, Has.Length.EqualTo(2));
    Assert.That(moves.Select(i => i.Condition), Is.All.EqualTo(Condition.NotEqual));
  }

  [TestCase(586, 0x9F)]
  [TestCase(686, 0x4F)]
  public void Emit_GivenProfitableSelect_ThenEncodesConditionalInstruction(int cpu, int opcode) {
    var target = Target(cpu);
    Assert.That(IrMachinePipeline.TryLowerFunction(Choice(IrCmpPred.Sgt, true), target,
      out var product, out var error), Is.True, error);
    var assembler = new Assembler();
    MachineEmitter.EmitFunction(assembler, product!.Function, product.Allocation, [6, 4], 4);
    var bytes = assembler.ToArray();
    Assert.That(Enumerable.Range(0, bytes.Length - 2).Any(i =>
      bytes[i] == 0x0F && bytes[i + 1] == opcode && bytes[i + 2] >= 0xC0), Is.True);
  }

  private static string Run(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    return run.Output;
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenPortableSelectAndSignedBoundaries_ThenBothModesPrintTheSameBytes(Dialect dialect) {
    const string source = """
      10 FOR I% = -2 TO 2
      20 IF I% < 0 THEN X% = -32767 ELSE X% = 32767
      30 PRINT X%
      40 NEXT I%
      50 END
      """;
    var faithful = Run(source, dialect, false);
    Assert.That(Run(source, dialect, true), Is.EqualTo(faithful));
    Assert.That(faithful.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()),
      Is.EqualTo(new[] { "-32767", "-32767", "32767", "32767", "32767" }));
  }

  [Test]
  public void Run_GivenPentiumSpeedSelect_ThenBothArmsAndSignedLimitsMatchFaithfulOutput() {
    const string source = """
      $CPU 80586
      $OPTIMIZE SPEED
      DECLARE FUNCTION Choose%(BYVAL a%, BYVAL b%)
      PRINT Choose%(-32768, 32767)
      PRINT Choose%(32767, -32768)
      PRINT Choose%(0, 0)
      END
      FUNCTION Choose%(BYVAL a%, BYVAL b%) NOINLINE
        IF a% < b% THEN Choose% = -32768 ELSE Choose% = 12345
      END FUNCTION
      """;
    var faithful = Run(source, Dialect.Pb36, false);
    Assert.That(Run(source, Dialect.Pb36, true), Is.EqualTo(faithful));
    Assert.That(faithful.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()),
      Is.EqualTo(new[] { "-32768", "12345", "12345" }));
  }
}
