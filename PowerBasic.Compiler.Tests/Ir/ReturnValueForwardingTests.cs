using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0102: a private result cell is an SSA value, not a second string owner.</summary>
[TestFixture]
public sealed class ReturnValueForwardingTests {

  private const string _SOURCE = """
    DECLARE FUNCTION PickResult$(BYVAL mode%, BYVAL seed$)
    PRINT "["; PickResult$(0, "a"); "]"
    PRINT "["; PickResult$(1, "b"); "]"
    PRINT "["; PickResult$(2, "c"); "]"
    END
    FUNCTION PickResult$(BYVAL mode%, BYVAL seed$) NOINLINE
      DIM scratch AS STRING
      scratch = seed$ + "!"
      IF mode% = 0 THEN EXIT FUNCTION
      PickResult$ = "old"
      IF mode% = 1 THEN
        PickResult$ = scratch
      ELSE
        PickResult$ = seed$ + "?"
      END IF
    END FUNCTION
    """;

  private static SemanticModel Bind() {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_SOURCE, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Promote_GivenPrivateStringResultOnMultipleExits_ThenEachReturnUsesItsReachingHandle(bool optimize) {
    var module = IrLowering.TryLowerModule(Bind(), out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    var fn = module!.FindFunction("PickResult")!;
    Assert.That(fn.AllInstructions.OfType<IrAlloca>(), Is.Not.Empty,
      "the lowering must expose the result cell before promotion");

    if (optimize)
      Mem2Reg.Run(fn);
    else
      Mem2Reg.RunForFaithfulSelection(fn);

    var returns = fn.Blocks.Where(block => block.Terminator is IrRet).ToList();
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrAlloca>(), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrLoad>(), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrStore>(), Is.Empty);
      Assert.That(returns, Has.Count.EqualTo(2));
      Assert.That(returns.Select(block => ((IrRet)block.Terminator!).Value),
        Has.Exactly(1).TypeOf<IrNullPtr>(), "the early exit transfers the empty handle");
      Assert.That(returns.Select(block => ((IrRet)block.Terminator!).Value),
        Has.Exactly(1).TypeOf<IrPhi>(), "the join forwards the handle from the taken arm");
      foreach (var block in returns) {
        var ret = (IrRet)block.Terminator!;
        var frees = block.Instructions.OfType<IrCall>()
          .Where(call => (call.Callee as IrFunction)?.Name == "rt_str_free").ToList();
        Assert.That(frees, Has.Count.GreaterThanOrEqualTo(2), "each exit cleans up local and BYVAL strings");
        if (ret.Value is IrPhi)
          Assert.That(frees.SelectMany(call => call.Args), Does.Not.Contain(ret.Value),
            "the caller, not the callee, owns the reaching result");
      }
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Execute_GivenEmptyAndReplacedStringResults_ThenCleanupDoesNotDestroyTheReturnedValue(bool optimize) {
    var generator = new CodeGenerator(Bind()) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("PickResult"),
      "the return channel under test must be selected by the back end");
    var run = Cpu8086.Run(image);
    Assert.Multiple(() => {
      Assert.That(run.ExitCode, Is.Zero);
      Assert.That(run.Output.Replace("\r\n", "|"), Is.EqualTo("[]|[b!]|[c?]|"));
    });
  }
}
