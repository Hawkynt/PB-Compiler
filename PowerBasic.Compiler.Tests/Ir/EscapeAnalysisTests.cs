using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class EscapeAnalysisTests {

  [Test]
  public void Local_GivenDerivedFieldAccess_WhenAnalyzed_ThenDoesNotEscape() {
    var module = new IrModule("escape");
    var fn = module.AddFunction(new IrFunction("work", IrType.Void));
    var block = fn.CreateBlock("entry");
    var slot = block.Append(new IrAlloca(IrType.I8) { Count = 8, IsSourceVariable = true });
    var field = block.Append(new IrGep(slot, new IrConstantInt(IrType.I16, 2)));
    var cast = block.Append(new IrCast(IrCastOp.BitCast, field, IrType.Ptr));
    block.Append(new IrStore(new IrConstantInt(IrType.I16, 7), cast));
    block.Append(new IrLoad(IrType.I16, cast));
    block.Append(new IrRet());

    var analyses = new IrModuleAnalysisManager(module);
    var escape = analyses.Get(IrModuleAnalyses.Escape);
    Assert.That(escape.DoesNotEscape(slot), Is.True);
    Assert.That(analyses.Get(IrModuleAnalyses.Escape), Is.SameAs(escape));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void ByRef_GivenRecursiveForwarding_WhenAnalyzed_ThenCapturePropagates(bool captures) {
    var module = new IrModule("escape");
    var a = new IrArgument(IrType.Ptr, 0);
    var b = new IrArgument(IrType.Ptr, 0);
    var first = module.AddFunction(new IrFunction("first", IrType.Void, [a]));
    var second = module.AddFunction(new IrFunction("second", IrType.Void, [b]));
    var firstBlock = first.CreateBlock("entry");
    firstBlock.Append(new IrCall(IrType.Void, second, [a]));
    firstBlock.Append(new IrRet());
    var secondBlock = second.CreateBlock("entry");
    secondBlock.Append(new IrLoad(IrType.I16, b));
    secondBlock.Append(new IrCall(IrType.Void, first, [b]));
    if (captures) {
      var global = module.AddGlobal(new IrGlobalVariable("saved", IrType.Ptr));
      secondBlock.Append(new IrStore(b, global));
    }
    secondBlock.Append(new IrRet());
    var work = module.AddFunction(new IrFunction("work", IrType.Void));
    var block = work.CreateBlock("entry");
    var slot = block.Append(new IrAlloca(IrType.I16));
    block.Append(new IrCall(IrType.Void, first, [slot]));
    block.Append(new IrRet());

    var escape = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.Escape);
    Assert.Multiple(() => {
      Assert.That(escape.ParameterDoesNotEscape(first, 0), Is.EqualTo(!captures));
      Assert.That(escape.ParameterDoesNotEscape(second, 0), Is.EqualTo(!captures));
      Assert.That(escape.DoesNotEscape(slot), Is.EqualTo(!captures));
      Assert.That(new IrPointerEscapeAnalysis().DoesNotEscape(slot), Is.False,
        "local memory observers are not the same thing as capture");
    });
  }

  [TestCase("store")]
  [TestCase("return")]
  [TestCase("address")]
  [TestCase("external")]
  [TestCase("indirect")]
  [TestCase("asm")]
  [TestCase("error")]
  public void Local_GivenAnEscapeBoundary_WhenAnalyzed_ThenProofFails(string boundary) {
    var module = new IrModule("escape");
    var target = new IrArgument(IrType.Ptr, 0);
    var fn = module.AddFunction(new IrFunction("work", IrType.Ptr, [target]));
    var block = fn.CreateBlock("entry");
    var slot = block.Append(new IrAlloca(IrType.I16));
    var external = module.AddFunction(new IrFunction("opaque", IrType.Void,
      [new IrArgument(IrType.Ptr, 0)]));
    switch (boundary) {
      case "store":
        var local = block.Append(new IrAlloca(IrType.Ptr));
        block.Append(new IrStore(slot, local));
        break;
      case "address":
        block.Append(new IrCast(IrCastOp.PtrToInt, slot, IrType.I16));
        break;
      case "external":
        block.Append(new IrCall(IrType.Void, external, [slot]));
        break;
      case "indirect":
        block.Append(new IrCall(IrType.Void, target, [slot]));
        break;
      case "asm":
        fn.HasInlineAsm = true;
        break;
      case "error":
        fn.HasErrorHandler = true;
        break;
    }
    block.Append(new IrRet(boundary == "return" ? slot : new IrNullPtr()));

    var escape = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.Escape);
    Assert.That(escape.DoesNotEscape(slot), Is.False);
    Assert.That(escape.ParameterDoesNotEscape(external, 0), Is.False);
    Assert.That(escape.DoesNotEscape(new IrAlloca(IrType.I16)), Is.False);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void String_GivenBorrowOrOpaqueCall_WhenAnalyzed_ThenOnlyBorrowIsProven(bool opaque) {
    var module = new IrModule("escape");
    var create = module.AddFunction(new IrFunction("rt_str_space", IrType.Ptr,
      [new IrArgument(IrType.I32, 0)]));
    var observe = module.AddFunction(new IrFunction(opaque ? "unknown" : "rt_str_len_borrow",
      IrType.I32, [new IrArgument(IrType.Ptr, 0)]));
    var fn = module.AddFunction(new IrFunction("work", IrType.I32));
    var block = fn.CreateBlock("entry");
    var handle = block.Append(new IrCall(IrType.Ptr, create, [new IrConstantInt(IrType.I32, 3)]));
    var length = block.Append(new IrCall(IrType.I32, observe, [handle]));
    block.Append(new IrRet(length));

    var escape = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.Escape);
    Assert.That(escape.DoesNotEscape(handle), Is.EqualTo(!opaque));
  }

  [Test]
  public void Parameter_GivenSameActualInTwoPositions_WhenOneCaptures_ThenActualEscapes() {
    var module = new IrModule("escape");
    var first = new IrArgument(IrType.Ptr, 0);
    var second = new IrArgument(IrType.Ptr, 1);
    var callee = module.AddFunction(new IrFunction("callee", IrType.Ptr, [first, second]));
    callee.CreateBlock("entry").Append(new IrRet(second));
    var caller = module.AddFunction(new IrFunction("caller", IrType.Void));
    var block = caller.CreateBlock("entry");
    var slot = block.Append(new IrAlloca(IrType.I16));
    block.Append(new IrCall(IrType.Ptr, callee, [slot, slot]));
    block.Append(new IrRet());

    var escape = new IrModuleAnalysisManager(module).Get(IrModuleAnalyses.Escape);
    Assert.Multiple(() => {
      Assert.That(escape.ParameterDoesNotEscape(callee, 0), Is.True);
      Assert.That(escape.ParameterDoesNotEscape(callee, 1), Is.False);
      Assert.That(escape.DoesNotEscape(slot), Is.False);
    });
  }

  [Test]
  public void Cache_GivenNewCapture_WhenInvalidated_ThenRecomputes() {
    var module = new IrModule("escape");
    var parameter = new IrArgument(IrType.Ptr, 0);
    var fn = module.AddFunction(new IrFunction("work", IrType.Void, [parameter]));
    var block = fn.CreateBlock("entry");
    var ret = block.Append(new IrRet());
    var analyses = new IrModuleAnalysisManager(module);
    Assert.That(analyses.Get(IrModuleAnalyses.Escape).ParameterDoesNotEscape(fn, 0), Is.True);

    var global = module.AddGlobal(new IrGlobalVariable("saved", IrType.Ptr));
    block.InsertBefore(new IrStore(parameter, global), ret);
    analyses.Clear();

    Assert.That(analyses.Get(IrModuleAnalyses.Escape).ParameterDoesNotEscape(fn, 0), Is.False);
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Output_GivenPortableArrayProgram_WhenAnalyzed_ThenIrAndBothModesAgree(Dialect dialect) {
    const string source = """
      10 DIM A%(3)
      20 FOR I% = 1 TO 3
      30 A%(I%) = I% + 19
      40 NEXT I%
      50 PRINT A%(1) + A%(3)
      60 END
      """;
    SemanticModel Bind() {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty);
      return model;
    }

    var module = IrLowering.TryLowerModule(Bind(), out var why);
    Assert.That(module, Is.Not.Null, why);
    var before = IrPrinter.Print(module!);
    var escape = new IrModuleAnalysisManager(module!).Get(IrModuleAnalyses.Escape);
    foreach (var function in module!.Functions)
      foreach (var value in function.AllInstructions.Where(value => value.Type.IsPointer))
        _ = escape.DoesNotEscape(value);
    Assert.That(IrPrinter.Print(module), Is.EqualTo(before));

    var baseline = new CodeGenerator(Bind()) { Optimize = false };
    var optimized = new CodeGenerator(Bind()) { Optimize = true };
    var baselineImage = baseline.EmitExecutable();
    var optimizedImage = optimized.EmitExecutable();
    Assert.That(baseline.Errors, Is.Empty);
    Assert.That(optimized.Errors, Is.Empty);
    var baselineRun = Cpu8086.Run(baselineImage);
    var optimizedRun = Cpu8086.Run(optimizedImage);
    Assert.Multiple(() => {
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(optimizedRun.ExitCode, Is.Zero);
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("42"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }
}
