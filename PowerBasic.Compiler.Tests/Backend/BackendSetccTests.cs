using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendSetccTests {

  [TestCase(IrCmpPred.Eq, Condition.Equal)]
  [TestCase(IrCmpPred.Ne, Condition.NotEqual)]
  [TestCase(IrCmpPred.Slt, Condition.Less)]
  [TestCase(IrCmpPred.Sle, Condition.LessOrEqual)]
  [TestCase(IrCmpPred.Sgt, Condition.Greater)]
  [TestCase(IrCmpPred.Sge, Condition.GreaterOrEqual)]
  [TestCase(IrCmpPred.Ule, Condition.BelowOrEqual)]
  [TestCase(IrCmpPred.Ugt, Condition.Above)]
  public void Select_GivenA386ComparisonValue_ThenUsesTheCorrespondingSetcc(IrCmpPred predicate, Condition condition) {
    var machine = Select(predicate, new SelectionTarget(Optimize: true, CpuLevel: 386));
    var instructions = machine.AllInstructions.ToArray();
    var set = instructions.Single(i => i.Opcode == MOpcode.Setcc);
    Assert.Multiple(() => {
      Assert.That(set.Condition, Is.EqualTo(condition));
      Assert.That(set.Effect.ReadsFlags, Is.True);
      Assert.That(set.Effect.WritesFlags, Is.False);
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.Jcc), Is.False);
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.Movzx), Is.True);
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.Neg), Is.True);
      Assert.That(LinearScanAllocator.Allocate(machine), Is.Not.Null);
    });
  }

  [TestCase(86, true)]
  [TestCase(286, true)]
  [TestCase(386, false)]
  public void Select_GivenAnIneligibleTarget_ThenRetainsTheBranch(int cpu, bool optimize) {
    var machine = Select(IrCmpPred.Sgt, new SelectionTarget(Optimize: optimize, CpuLevel: cpu));
    Assert.That(machine.AllInstructions.Any(i => i.Opcode == MOpcode.Jcc), Is.True);
    Assert.That(machine.AllInstructions.Any(i => i.Opcode == MOpcode.Setcc), Is.False);
  }

  [TestCase(IrCmpPred.Ult)]
  [TestCase(IrCmpPred.Uge)]
  public void Select_GivenACarryPredicate_ThenRetainsTheShorterMask(IrCmpPred predicate) {
    var machine = Select(predicate, new SelectionTarget(Optimize: true, CpuLevel: 386));
    Assert.That(machine.AllInstructions.Any(i => i.Opcode == MOpcode.Sbb), Is.True);
    Assert.That(machine.AllInstructions.Any(i => i.Opcode == MOpcode.Setcc), Is.False);
  }

  private static X86MachineFunction Select(IrCmpPred predicate, SelectionTarget target) {
    var fn = new IrFunction("Relation", IrType.I16, [new IrArgument(IrType.I16, 0), new IrArgument(IrType.I16, 1)]);
    var entry = fn.CreateBlock("entry");
    var cmp = entry.Append(new IrCmp(predicate, fn.Parameters[0], fn.Parameters[1]));
    var word = entry.Append(new IrCast(IrCastOp.SExt, cmp, IrType.I16));
    entry.Append(new IrRet(word));
    var machine = InstructionSelector.TrySelect(fn, out var reason, target);
    Assert.That(machine, Is.Not.Null, reason);
    return machine!;
  }

  [TestCase("8086")]
  [TestCase("80386")]
  public void Run_GivenMaterializedRelations_ThenBothModesReturnIdenticalTruthWords(string cpu) {
    var source = $"""
      $CPU {cpu}
      DECLARE SUB Compare(BYVAL a%, BYVAL b%)
      Compare -32768, 32767
      Compare 32767, -32768
      Compare 5, 5
      END

      SUB Compare(BYVAL a%, BYVAL b%) NOINLINE
        PRINT (a% < b%); (a% <= b%); (a% > b%); (a% >= b%); (a% = b%); (a% <> b%)
      END SUB
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36),
        Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("Compare"));
      return Cpu8086.Run(image).Output;
    }
    var baseline = Run(false);
    Assert.That(Words(baseline), Is.EqualTo(new[] { -1, -1, 0, 0, 0, -1, 0, 0, -1, -1, 0, -1, 0, -1, 0, -1, -1, 0 }));
    Assert.That(Run(true), Is.EqualTo(baseline));
  }

  [Test]
  public void Select_GivenACompareUsedOnlyByABranch_ThenDoesNotMaterializeIt() {
    var fn = new IrFunction("Branch", IrType.I16, [new IrArgument(IrType.I16, 0)]);
    var entry = fn.CreateBlock("entry");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    var cmp = entry.Append(new IrCmp(IrCmpPred.Sgt, fn.Parameters[0], new IrConstantInt(IrType.I16, 10)));
    entry.Append(new IrCondBr(cmp, yes, no));
    yes.Append(new IrRet(new IrConstantInt(IrType.I16, 1)));
    no.Append(new IrRet(new IrConstantInt(IrType.I16, 0)));
    var machine = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: true, CpuLevel: 386));
    Assert.That(machine, Is.Not.Null);
    Assert.That(machine!.AllInstructions.Any(i => i.Opcode == MOpcode.Jcc), Is.True);
    Assert.That(machine.AllInstructions.Any(i => i.Opcode == MOpcode.Setcc), Is.False);
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenPortableRelationValues_ThenBothModesAgreeInEveryDialect(Dialect dialect) {
    const string source = """
      10 FOR I% = 4 TO 6
      20 F% = (5 > I%)
      30 PRINT F%
      40 NEXT I%
      50 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      return Cpu8086.Run(image).Output;
    }
    var baseline = Run(false);
    Assert.That(Words(baseline), Is.EqualTo(new[] { -1, 0, 0 }));
    Assert.That(Run(true), Is.EqualTo(baseline));
  }

  private static int[] Words(string output)
    => output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();

}
