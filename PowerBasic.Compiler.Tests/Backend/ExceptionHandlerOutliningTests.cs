using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class ExceptionHandlerOutliningTests {

  [TestCase(false)]
  [TestCase(true)]
  public void GivenHandlerEdge_WhenClassified_ThenOnlyExceptionalRegionIsCold(bool ordinaryEntry) {
    var arm = new IrFunction("rt_onerr_arm", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
    var function = new IrFunction("main", IrType.Void) { HasErrorHandler = true };
    var entry = function.CreateBlock("entry");
    var handler = function.CreateBlock("handler");
    var normal = function.CreateBlock("normal");
    var caught = function.CreateBlock("caught");
    var cleanup = function.CreateBlock("cleanup");
    entry.Append(new IrCall(IrType.Void, arm, [new IrBlockAddress(handler)]));
    entry.Append(new IrCondBr(new IrConstantInt(IrType.I1, 0), handler, normal));
    handler.Append(new IrBr(caught));
    caught.Append(new IrBr(cleanup));
    normal.Append(new IrBr(ordinaryEntry ? handler : cleanup));
    cleanup.Append(new IrRet());

    var cold = ExceptionHandlerOutlining.Classify(function);

    Assert.That(cold, Is.EquivalentTo(ordinaryEntry ? Array.Empty<IrBasicBlock>() : [handler, caught]));
  }

  [Test]
  public void GivenHandlerLocalResumeBoundary_WhenClassified_ThenTheHandlerRemainsCold() {
    var arm = new IrFunction("rt_onerr_arm", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
    var mark = new IrFunction("rt_resume_mark", IrType.Void,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1)]);
    var function = new IrFunction("main", IrType.Void) { HasErrorHandler = true };
    var entry = function.CreateBlock("entry");
    var normal = function.CreateBlock("normal");
    var handler = function.CreateBlock("handler");
    var continuation = function.CreateBlock("handler.next");
    entry.Append(new IrCall(IrType.Void, arm, [new IrBlockAddress(handler)]));
    entry.Append(new IrCondBr(new IrConstantInt(IrType.I1, 0), handler, normal));
    normal.Append(new IrCall(IrType.Void, mark, [new IrBlockAddress(normal), new IrBlockAddress(handler)]));
    normal.Append(new IrRet());
    handler.Append(new IrCall(IrType.Void, mark, [new IrBlockAddress(handler), new IrBlockAddress(continuation)]));
    handler.Append(new IrBr(continuation));
    continuation.Append(new IrRet());

    Assert.That(ExceptionHandlerOutlining.Classify(function), Is.EquivalentTo(new[] { handler, continuation }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void GivenHandler_WhenMachineLowered_ThenOnlyOptimizedModeMarksTheLanding(bool optimize) {
    var module = new IrModule("T");
    var arm = module.AddFunction(new IrFunction("rt_onerr_arm", IrType.Void, [new IrArgument(IrType.Ptr, 0)]));
    var function = module.AddFunction(new IrFunction("main", IrType.Void) { HasErrorHandler = true });
    var entry = function.CreateBlock("entry");
    var handler = function.CreateBlock("handler");
    var normal = function.CreateBlock("normal");
    entry.Append(new IrCall(IrType.Void, arm, [new IrBlockAddress(handler)]));
    entry.Append(new IrCondBr(new IrConstantInt(IrType.I1, 0), handler, normal));
    handler.Append(new IrRet());
    normal.Append(new IrRet());

    var target = new SelectionTarget(Optimize: optimize);
    Assert.That(IrMachinePipeline.TryLowerFunction(function, target, out var lowered, out var reason),
      Is.True, reason);
    var machine = lowered!.Function;
    Assert.Multiple(() => {
      Assert.That(machine.Blocks[0].Label, Is.EqualTo(entry.Label));
      Assert.That(machine.Blocks.Single(block => block.Label == handler.Label).IsExceptionCold, Is.EqualTo(optimize));
      Assert.That(machine.AllInstructions.SelectMany(instruction => instruction.Operands)
        .OfType<MOperand.BlockOffset>().Select(offset => offset.Block), Does.Contain(handler.Label));
      if (optimize)
        Assert.That(machine.Blocks[^1].Label, Is.EqualTo(handler.Label));
    });
  }

  [Test]
  public void GivenConditionalRaise_WhenClassified_ThenOnlyTheTrapIsCold() {
    var raise = new IrFunction("rt_error", IrType.Void, [new IrArgument(IrType.I32, 0)]);
    var flag = new IrArgument(IrType.I1, 0);
    var function = new IrFunction("main", IrType.Void, [flag]);
    var entry = function.CreateBlock("entry");
    var trap = function.CreateBlock("not_named_like_a_trap");
    var normal = function.CreateBlock("normal");
    entry.Append(new IrCondBr(flag, trap, normal));
    trap.Append(new IrCall(IrType.Void, raise, [new IrConstantInt(IrType.I32, 9)]));
    trap.Append(new IrUnreachable());
    normal.Append(new IrRet());

    Assert.That(ExceptionHandlerOutlining.Classify(function), Is.EquivalentTo(new[] { trap }));
  }

  [Test]
  public void GivenColdChain_WhenPlaced_ThenLabelsAndFallthroughRemainAndRepeatedPlacementIsStable() {
    var function = new X86MachineFunction("main");
    var entry = new MBlock("entry");
    var cold = new MBlock("cold") { IsExceptionCold = true };
    var coldTail = new MBlock("cold.tail") { IsExceptionCold = true };
    var normal = new MBlock("normal");
    entry.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(normal.Label)], MInstrEffect.None));
    entry.Successors.Add(normal.Label);
    cold.Successors.Add(coldTail.Label); // implicit fallthrough
    coldTail.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    normal.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.AddRange([entry, cold, coldTail, normal]);

    Assert.That(ExceptionHandlerOutlining.Place(function), Is.GreaterThan(0));
    Assert.Multiple(() => {
      Assert.That(function.Blocks, Is.EqualTo(new[] { entry, normal, cold, coldTail }));
      Assert.That(cold.Instructions, Is.Empty);
      Assert.That(cold.Successors, Is.EqualTo(new[] { coldTail.Label }));
      Assert.That(ExceptionHandlerOutlining.Place(function), Is.Zero);
    });
  }

  [Test]
  public void GivenResumeNext_WhenOptimized_ThenExactOutputMatchesUnoptimizedExecution() {
    const string source = """
      ON ERROR GOTO Trap
      PRINT "before"
      ERROR 7
      PRINT "after"
      END
      Trap:
      PRINT "caught"
      RESUME NEXT
      """;
    var baseline = Run(source, false);
    Assert.That(baseline.Trim().Replace("\r\n", "|"), Is.EqualTo("before|caught|after"));
    Assert.That(Run(source, true), Is.EqualTo(baseline));
  }

  [Test]
  public void GivenSharedFinally_WhenOptimized_ThenNormalAndExceptionalCleanupStillRun() {
    const string source = """
      TRY
        PRINT "normal"
      FINALLY
        PRINT "cleanup"
      END TRY
      TRY
        ERROR 7
      CATCH
        PRINT "caught"
      FINALLY
        PRINT "cleanup"
      END TRY
      END
      """;
    var baseline = Run(source, false);
    Assert.That(baseline.Trim().Replace("\r\n", "|"), Is.EqualTo("normal|cleanup|caught|cleanup"));
    Assert.That(Run(source, true), Is.EqualTo(baseline));
  }

  private static string Run(string source, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty);
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty);
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    return Cpu8086.Run(image).Output;
  }
}
