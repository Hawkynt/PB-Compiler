using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class ReturnedConditionTests {

  [TestCase(true, true, false, true)]
  [TestCase(true, true, true, true)]
  [TestCase(false, true, false, false)]
  [TestCase(true, false, false, false)]
  public void Select_GivenWordPredicate_ThenOnlyOwnedOptimizedCallsUseFlags(
      bool owned, bool optimize, bool numericCaller, bool expected) {
    var module = new IrModule("conditions", Dialect.Pb36) { OwnsProcedureAbi = owned };
    var arg = new IrArgument(IrType.I16, 0);
    var predicate = module.AddFunction(new IrFunction("predicate", IrType.I16, [arg]));
    var body = predicate.CreateBlock("entry");
    var comparison = body.Append(new IrCmp(IrCmpPred.Slt, arg, new IrConstantInt(IrType.I16, 0)));
    var result = body.Append(new IrCast(IrCastOp.SExt, comparison, IrType.I16));
    body.Append(new IrRet(result));
    var caller = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry = caller.CreateBlock("entry");
    var yes = caller.CreateBlock("yes");
    var no = caller.CreateBlock("no");
    var call = entry.Append(new IrCall(IrType.I16, predicate, [new IrConstantInt(IrType.I16, -1)]));
    var test = entry.Append(new IrCmp(IrCmpPred.Ne, call, new IrConstantInt(IrType.I16, 0)));
    entry.Append(new IrCondBr(test, yes, no));
    yes.Append(new IrRet());
    no.Append(new IrRet());
    IrFunction? numeric = null;
    if (numericCaller) {
      numeric = module.AddFunction(new IrFunction("numeric", IrType.I16));
      var block = numeric.CreateBlock("entry");
      var value = block.Append(new IrCall(IrType.I16, predicate, [new IrConstantInt(IrType.I16, 1)]));
      block.Append(new IrRet(value));
    }

    var target = new SelectionTarget(Optimize: optimize, ReturnedConditions: ReturnedConditionPlan.Build(module));
    var calleeMachine = InstructionSelector.TrySelect(predicate, target)!;
    var callerMachine = InstructionSelector.TrySelect(caller, target)!;
    Assert.Multiple(() => {
      Assert.That(calleeMachine.AllInstructions.Single(i => i.Opcode == MOpcode.Ret).Effect.ReadsFlags,
        Is.EqualTo(expected));
      Assert.That(callerMachine.AllInstructions.Any(i => i.Opcode == MOpcode.Cmp), Is.EqualTo(!expected));
      if (expected)
        Assert.That(callerMachine.AllInstructions.Single(i => i.Opcode == MOpcode.Jcc).Condition,
          Is.AnyOf(Condition.Less, Condition.GreaterOrEqual));
      if (numeric is not null)
        Assert.That(InstructionSelector.TrySelect(numeric, target)!.AllInstructions.Any(i => i.Opcode == MOpcode.Jcc),
          Is.True, "a numeric caller must materialize the returned signed condition");
    });
  }

  [Test]
  public void Execute_GivenBranchAndNumericCallers_ThenBothModesAgree() {
    const string source = """
      DECLARE FUNCTION negative(BYVAL n AS INTEGER) AS INTEGER
      DIM n AS INTEGER
      FOR n = -2 TO 2
        IF negative(n) THEN PRINT "negative" ELSE PRINT "nonnegative"
        PRINT negative(n)
      NEXT n
      FUNCTION negative(BYVAL n AS INTEGER) AS INTEGER NOINLINE
        negative = n < 0
      END FUNCTION
      """;

    static string Run(string source) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
        "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model);
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      return Exec.Cpu8086.Run(image).Output;
    }

    var optimized = Run("$OPTIMIZE SPEED\n" + source);
    Assert.That(optimized, Is.EqualTo(Run("$OPTIMIZE OFF\n" + source)));
    Assert.That(optimized, Does.Contain("negative"));
  }
}
