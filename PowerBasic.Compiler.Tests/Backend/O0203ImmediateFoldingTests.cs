using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class O0203ImmediateFoldingTests {
  [TestCase(IrCmpPred.Eq, false, false)]
  [TestCase(IrCmpPred.Ne, true, false)]
  [TestCase(IrCmpPred.Eq, true, true)]
  [TestCase(IrCmpPred.Ne, false, true)]
  public void Select_GivenWideZeroEquality_ThenOrFeedsTheCondition(
      IrCmpPred predicate, bool zeroFirst, bool unsigned) {
    var type = unsigned ? IrType.U32 : IrType.I32;
    foreach (var branch in new[] { false, true }) {
      var arg = new IrArgument(type, 0);
      var zero = new IrConstantInt(type, 0);
      var fn = new IrFunction("Zero", branch ? IrType.I16 : IrType.I1, [arg]);
      var entry = fn.CreateBlock("entry");
      var cmp = entry.Append(new IrCmp(predicate, zeroFirst ? zero : arg, zeroFirst ? arg : zero));
      if (branch) {
        var yes = fn.CreateBlock("yes");
        var no = fn.CreateBlock("no");
        entry.Append(new IrCondBr(cmp, yes, no));
        yes.Append(new IrRet(new IrConstantInt(IrType.I16, 1)));
        no.Append(new IrRet(new IrConstantInt(IrType.I16, 0)));
      } else
        entry.Append(new IrRet(cmp));

      var machine = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: true));
      Assert.That(machine, Is.Not.Null);
      var instructions = machine!.AllInstructions.ToArray();
      var or = instructions.Single(i => i.Opcode == MOpcode.Or);
      Assert.Multiple(() => {
        Assert.That(or.Effect.WritesFlags, Is.True);
        Assert.That(instructions.Any(i => i.Opcode == MOpcode.Cmp), Is.False);
        Assert.That(instructions.Single(i => i.Opcode == MOpcode.Jcc).Condition,
          Is.EqualTo(predicate == IrCmpPred.Eq ? Condition.Equal : Condition.NotEqual));
        if (branch)
          Assert.That(machine.Blocks, Has.Count.EqualTo(3), "do not materialize a branch-only predicate");
      });
      Assert.That(LinearScanAllocator.Allocate(machine), Is.Not.Null);
    }
  }

  [TestCase(IrCmpPred.Eq, 0, false)]
  [TestCase(IrCmpPred.Ne, 1, true)]
  [TestCase(IrCmpPred.Slt, 0, true)]
  [TestCase(IrCmpPred.Ugt, 0, true)]
  public void Select_GivenAnIneligibleComparison_ThenThePairCompareRemains(
      IrCmpPred predicate, int constant, bool optimize) {
    var arg = new IrArgument(IrType.I32, 0);
    var fn = new IrFunction("Compare", IrType.I1, [arg]);
    var entry = fn.CreateBlock("entry");
    var cmp = entry.Append(new IrCmp(predicate, arg, new IrConstantInt(IrType.I32, constant)));
    entry.Append(new IrRet(cmp));

    var machine = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: optimize));
    Assert.That(machine, Is.Not.Null);
    Assert.That(machine!.AllInstructions.Count(i => i.Opcode == MOpcode.Cmp), Is.EqualTo(2));
    Assert.That(machine.AllInstructions.Any(i => i.Opcode == MOpcode.Or), Is.False);
  }

  private static IEnumerable<TestCaseData> WideDialects() {
    foreach (var dialect in Enum.GetValues<Dialect>()) {
      if (DialectFacts.IsAvailable(LanguageFeature.LongType, dialect))
        yield return new TestCaseData(dialect, "LONG", "0, 1, 65536, -2147483648, -1");
      if (DialectFacts.IsAvailable(LanguageFeature.UnsignedTypes, dialect))
        yield return new TestCaseData(dialect, "DWORD", "0, 1, 65536, 2147483648, 4294967295");
    }
  }

  [TestCaseSource(nameof(WideDialects))]
  public void Run_GivenBothHalvesOfARuntimeValue_ThenZeroTruthAndTheInputSurvive(
      Dialect dialect, string type, string data) {
    var source = $"""
      DIM v AS {type}
      DIM i AS INTEGER
      DATA {data}
      FOR i = 1 TO 5
        READ v
        PRINT (v = 0); (0 <> v); (0 = v); (v <> 0)
        IF v = 0 THEN PRINT "zero" ELSE PRINT "nonzero"
        PRINT v
      NEXT i
      END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect),
        "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var cg = new CodeGenerator(model) { Optimize = optimize };
      var image = cg.EmitExecutable();
      Assert.That(cg.Errors, Is.Empty, string.Join("; ", cg.Errors));
      Assert.That(cg.BackendRoutedNames, Does.Contain("main"));
      var cpu = Cpu8086.Run(image);
      Assert.That(cpu.ExitCode, Is.Zero);
      return cpu.Output;
    }

    var plain = Run(false);
    Assert.That(Run(true), Is.EqualTo(plain));
    var expected = data.Split(',').SelectMany((value, i) => new[] {
      i == 0 ? "-1 0 -1 0" : "0 -1 0 -1",
      i == 0 ? "zero" : "nonzero",
      value.Trim(),
    });
    Assert.That(plain.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
      .Select(line => string.Join(" ", line.Split(' ', StringSplitOptions.RemoveEmptyEntries))),
      Is.EqualTo(expected));
  }
}
