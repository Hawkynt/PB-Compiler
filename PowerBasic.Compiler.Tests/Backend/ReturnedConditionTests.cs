using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class ReturnedConditionTests {

  private static (IrModule Module, IrFunction Predicate, IrFunction Caller, IrFunction? Numeric) CreateModule(
      bool owned, bool numericCaller, bool invert = false, Dialect dialect = Dialect.Pb36,
      IrCallConvention convention = IrCallConvention.Basic) {
    var module = new IrModule("conditions", dialect) { OwnsProcedureAbi = owned };
    var arg = new IrArgument(IrType.I16, 0);
    var predicate = module.AddFunction(new IrFunction("predicate", IrType.I16, [arg]) { Convention = convention });
    var body = predicate.CreateBlock("entry");
    var comparison = body.Append(new IrCmp(IrCmpPred.Slt, arg, new IrConstantInt(IrType.I16, 0)));
    var result = body.Append(new IrCast(IrCastOp.SExt, comparison, IrType.I16));
    body.Append(new IrRet(result));
    var caller = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry = caller.CreateBlock("entry");
    var yes = caller.CreateBlock("yes");
    var no = caller.CreateBlock("no");
    var call = entry.Append(new IrCall(IrType.I16, predicate, [new IrConstantInt(IrType.I16, -1)], convention));
    var test = entry.Append(new IrCmp(invert ? IrCmpPred.Eq : IrCmpPred.Ne, call, new IrConstantInt(IrType.I16, 0)));
    entry.Append(new IrCondBr(test, yes, no));
    yes.Append(new IrRet());
    no.Append(new IrRet());
    IrFunction? numeric = null;
    if (numericCaller) {
      numeric = module.AddFunction(new IrFunction("numeric", IrType.I16));
      var block = numeric.CreateBlock("entry");
      var value = block.Append(new IrCall(IrType.I16, predicate, [new IrConstantInt(IrType.I16, 1)], convention));
      block.Append(new IrRet(value));
    }

    return (module, predicate, caller, numeric);
  }

  [TestCase(true, true, false, false, true)]
  [TestCase(true, true, true, false, true)]
  [TestCase(true, true, false, true, true)]
  [TestCase(false, true, false, false, false)]
  [TestCase(true, false, false, false, false)]
  public void Select_GivenWordPredicate_ThenOnlyOwnedOptimizedCallsUseFlags(
      bool owned, bool optimize, bool numericCaller, bool invert, bool expected) {
    var (module, predicate, caller, numeric) = CreateModule(owned, numericCaller, invert);
    var target = new SelectionTarget(Optimize: optimize, ReturnedConditions: ReturnedConditionPlan.Build(module));
    var calleeMachine = InstructionSelector.TrySelect(predicate, target)!;
    var callerMachine = InstructionSelector.TrySelect(caller, target)!;
    Assert.Multiple(() => {
      Assert.That(calleeMachine.AllInstructions.Single(i => i.Opcode == MOpcode.Ret).Effect.ReadsFlags,
        Is.EqualTo(expected));
      Assert.That(callerMachine.AllInstructions.Any(i => i.Opcode == MOpcode.Cmp), Is.EqualTo(!expected));
      if (expected) {
        var jump = callerMachine.AllInstructions.Single(i => i.Opcode == MOpcode.Jcc);
        var jumpsOnTrue = jump.Operands[0] is MOperand.LabelRef { Name: "yes" };
        Assert.That(jump.Condition, Is.EqualTo(jumpsOnTrue != invert ? Condition.Less : Condition.GreaterOrEqual));
      }
      if (numeric is not null)
        Assert.That(InstructionSelector.TrySelect(numeric, target)!.AllInstructions.Any(i => i.Opcode == MOpcode.Jcc),
          Is.True, "a numeric caller must materialize the returned signed condition");
    });
  }

  [TestCase("address")]
  [TestCase("indirect")]
  [TestCase("inline assembly")]
  [TestCase("error handler")]
  [TestCase("external caller")]
  public void Plan_GivenUnprovenOwnership_ThenReturnsRemainNumeric(string fence) {
    var (module, predicate, caller, _) = CreateModule(true, false);
    switch (fence) {
      case "address": {
        var sink = module.AddFunction(new IrFunction("sink", IrType.Void, [new IrArgument(IrType.Ptr, 0)]));
        var escape = module.AddFunction(new IrFunction("escape", IrType.Void)).CreateBlock("entry");
        escape.Append(new IrCall(IrType.Void, sink, [predicate]));
        escape.Append(new IrRet());
        break;
      }
      case "indirect": {
        var pointer = new IrArgument(IrType.Ptr, 0);
        var indirect = module.AddFunction(new IrFunction("indirect", IrType.Void, [pointer])).CreateBlock("entry");
        indirect.Append(new IrCall(IrType.Void, pointer, []));
        indirect.Append(new IrRet());
        break;
      }
      case "inline assembly":
        caller.HasInlineAsm = true;
        break;
      case "error handler":
        caller.HasErrorHandler = true;
        break;
      case "external caller":
        predicate.MayGainCallers = true;
        break;
    }
    Assert.That(ReturnedConditionPlan.Build(module), Is.Empty);
  }

  [TestCase(Dialect.Pb35, IrCallConvention.Basic, false)]
  [TestCase(Dialect.Pb36, IrCallConvention.Cdecl, false)]
  [TestCase(Dialect.Pb36, IrCallConvention.Watcall, true)]
  public void Plan_GivenDialectAndConvention_ThenOnlySupportedAbisReturnFlags(
      Dialect dialect, IrCallConvention convention, bool expected) {
    var (module, predicate, _, _) = CreateModule(true, false, dialect: dialect, convention: convention);
    Assert.That(ReturnedConditionPlan.Build(module).ContainsKey(predicate), Is.EqualTo(expected));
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

    static (string Output, int Conditions) Run(string source) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
        "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model);
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      return (Exec.Cpu8086.Run(image).Output, generator.ReturnedConditionCountForTesting);
    }

    var optimized = Run("$OPTIMIZE SPEED\n" + source);
    var unoptimized = Run("$OPTIMIZE OFF\n" + source);
    Assert.Multiple(() => {
      Assert.That(optimized.Conditions, Is.GreaterThan(0), "the production path must actually select the flags ABI");
      Assert.That(unoptimized.Conditions, Is.Zero);
      Assert.That(optimized.Output, Is.EqualTo(unoptimized.Output));
      Assert.That(optimized.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        Is.EqualTo(new[] { "negative", "-1", "negative", "-1", "nonnegative", "0", "nonnegative", "0",
          "nonnegative", "0" }));
    });
  }
}
