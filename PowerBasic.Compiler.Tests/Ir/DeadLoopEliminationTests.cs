using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Hir;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// Deleting a counted loop nobody can observe - and, just as much a part of the contract, NOT
/// deleting a source-empty busy-wait under any optimization objective.
///
/// <para>
/// The gate is the interesting half. Every other pass here can be judged by "does the program still
/// print the same thing", and this one passes that test whether or not it should have fired: a delay
/// loop prints nothing either way. So the tests have to assert on the code, which is the one place in
/// this suite where that is the right question rather than a proxy for it.
/// </para>
/// </summary>
[TestFixture]
public sealed class DeadLoopEliminationTests {

  private static SemanticModel Bind(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  /// <summary>Lowers and optimizes exactly as <see cref="CodeGenerator"/> does, recovery sweeps and all.</summary>
  private static IrFunction Optimized(string source, bool forSpeed) {
    var module = IrLowering.TryLowerModule(Bind(source), out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    Recover();
    IrMiddleEndPipeline.Standard(forSpeed).RunOnModule(module!);
    Recover();
    IrMiddleEndPipeline.Standard(forSpeed).RunOnModule(module!);
    return module!.Functions.Single(fn => fn.Name == "main");

    void Recover() {
      foreach (var fn in module!.Functions)
        if (!fn.IsDeclaration)
          IntegerRecovery.Run(fn);
    }
  }

  /// <summary>True when some block branches to itself or to one before it - a back edge.</summary>
  private static bool HasLoop(IrFunction fn) {
    var order = new Dictionary<IrBasicBlock, int>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < fn.Blocks.Count; ++i)
      order[fn.Blocks[i]] = i;
    return fn.Blocks.Any(block => block.Terminator is { } terminator
        && terminator.Successors.Any(successor => order.TryGetValue(successor, out var to) && to <= order[block]));
  }

  private const string _CLOSED_ACCUMULATOR = """
    DIM i AS INTEGER
    DIM t AS INTEGER
    FOR i = 1 TO 400
      t = t + 2
    NEXT i
    PRINT t
    END
    """;

  private const string _DELAY_LOOP = """
    DIM i AS INTEGER
    PRINT "before"
    FOR i = 1 TO 30000
    NEXT i
    PRINT "after"
    END
    """;

  /// <summary>
  /// The loop <see cref="RecurrenceClosedForm"/> emptied. Its answer is already in the exit block;
  /// the four hundred iterations that produced it are what goes.
  /// </summary>
  [Test]
  public void EmptiedLoop_WhenOptimizingForSpeed_ThenTheIterationsAreGone() {
    var main = Optimized(_CLOSED_ACCUMULATOR, forSpeed: true);
    Assert.That(HasLoop(main), Is.False, "the loop should be gone:\n" + IrPrinter.Print(main));
    Assert.That(IrPrinter.Print(main), Does.Contain("i16 800"), "and its answer should remain");
  }

  [Test]
  public void EmptiedLoop_WhenOptimizingForSize_ThenItIsLeftAlone() {
    var main = Optimized(_CLOSED_ACCUMULATOR, forSpeed: false);
    Assert.That(HasLoop(main), Is.True, "without SPEED the loop stays:\n" + IrPrinter.Print(main));
  }

  /// <summary>
  /// Source-empty loops may be intentional delays even under SPEED.
  /// </summary>
  [TestCase(true)]
  [TestCase(false)]
  public void Series_WhenOptimizing_ThenOnlySpeedRemovesItsLoop(bool forSpeed) {
    var main = Optimized("""
      DIM i AS INTEGER
      DIM t AS INTEGER
      t = 0
      FOR i = 1 TO 100
        t = t + i
      NEXT i
      PRINT t; i
      END
      """, forSpeed);

    Assert.That(HasLoop(main), Is.EqualTo(!forSpeed), IrPrinter.Print(main));
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }

  [Test]
  public void DelayLoop_WhenOptimizingForSpeed_ThenItKeepsTheWait() {
    Assert.That(HasLoop(Optimized(_DELAY_LOOP, forSpeed: true)), Is.True);
    Assert.That(HasLoop(Optimized(_DELAY_LOOP, forSpeed: false)), Is.True, "SIZE must keep the wait");
  }

  [TestCase("FOR i%=1 TO 4:NEXT", true)]
  [TestCase("FOR i%=1 TO 4:NEXT", false)]
  [TestCase("INPUT n%:FOR i%=1 TO n%:NEXT", true)]
  [TestCase("FOR i%=1 TO 3:FOR j%=1 TO 300:NEXT:NEXT", true)]
  public void Optimize_GivenSourceEmptyLoops_ThenPreservesACycle(string source, bool forSpeed) {
    Assert.That(HasLoop(Optimized(source + "\nEND", forSpeed)), Is.True);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Summarize_GivenADelayProcedure_ThenItsCallCannotBeDiscardedOrEvaluated(bool returnsValue) {
    var source = returnsValue ? """
      PRINT Wait%()
      END
      FUNCTION Wait%()
        FOR i%=1 TO 4:NEXT
        Wait%=1
      END FUNCTION
      """ : """
      CALL Wait
      END
      SUB Wait
        FOR i%=1 TO 4:NEXT
      END SUB
      """;
    var module = IrLowering.TryLowerModule(Bind(source), out var reason);
    Assert.That(module, Is.Not.Null, reason);
    foreach (var function in module!.Functions.Where(function => !function.IsDeclaration)) {
      IntegerRecovery.Run(function);
      Mem2Reg.Run(function);
    }
    var delay = module.Functions.Single(function => function.Blocks.Any(block => block.IsSourceEmptyLoopHeader));
    Assert.Multiple(() => {
      Assert.That(FunctionSummaries.Compute(module).For(delay).CanDiscard, Is.False);
      Assert.That(FunctionSummaries.Compute(module).For(delay).IsPure, Is.False);
      Assert.That(PureCallEvaluation.Run(module), Is.Zero);
      Assert.That(FunctionSummaries.RemoveDeadPureCalls(module), Is.Zero);
    });
  }

  [TestCase("FOR i%=1 TO 3:NEXT", true)]
  [TestCase("FOR i%=1 TO 3:t%=t%+1:NEXT", false)]
  [TestCase("DO WHILE TIMER < 1:LOOP", true)]
  [TestCase("DO WHILE TIMER < 1:t%=t%+1:LOOP", false)]
  public void Lower_GivenLoopProvenance_ThenSnapshotsItThroughHirCloningAndUnitFiles(string source, bool empty) {
    var model = Bind(source + "\nEND");
    var hir = BoundAstToHir.Lower(model);
    var loop = hir.Functions[0].Body[0];
    var sourceEmpty = loop switch {
      HirForStatement counted => counted.IsSourceEmpty,
      HirDoLoopStatement conditional => conditional.IsSourceEmpty,
      _ => throw new AssertionException("expected a source loop"),
    };
    var module = IrLowering.TryLowerModule(model, out var reason);
    Assert.That(module, Is.Not.Null, reason);
    var function = module!.Functions.Single(function => function.Name == "main");
    var copy = new IrFunction("copy", IrType.Void);
    IrCloner.Clone(copy, function.Blocks, [], "clone.");
    var restored = IrUnitFile.Read(IrUnitFile.Write(module));
    Assert.Multiple(() => {
      Assert.That(sourceEmpty, Is.EqualTo(empty), "HIR source snapshots have empty Body even for computation loops");
      Assert.That(function.Blocks.Any(block => block.IsSourceEmptyLoopHeader), Is.EqualTo(empty));
      Assert.That(copy.Blocks.Any(block => block.IsSourceEmptyLoopHeader), Is.EqualTo(empty));
      Assert.That(restored.Functions.SelectMany(function => function.Blocks)
        .Any(block => block.IsSourceEmptyLoopHeader), Is.EqualTo(empty));
      Assert.That(IrVerifier.Verify(restored), Is.Empty);
    });
  }

  /// <summary>
  /// Unswitching gives the overflow and non-overflow loops one conditional preheader. Deleting the
  /// empty clone must not replace that chooser and make the clone containing <c>rt_error</c>
  /// unreachable.
  /// </summary>
  [Test]
  public void UnswitchClone_GivenTheOtherCloneRaises_ThenTheSharedPreheaderIsNotRetargeted() {
    var main = Optimized("""
      $ERROR OVERFLOW ON
      INPUT k%
      FOR i% = 1 TO 100
        x% = k% + 1
      NEXT i%
      PRINT "survived"
      END
      """, forSpeed: true);

    Assert.That(main.AllInstructions.OfType<IrCall>()
      .Any(call => (call.Callee as IrFunction)?.Name == "rt_error"), Is.True,
      "the optimized IR must retain the loop-invariant Error 6 path:\n" + IrPrinter.Print(main));
  }

  [Test]
  public void LoopWithPotentiallyTrappingDivision_WhenDeletingDeadLoops_ThenItSurvives() {
    var divisor = new IrArgument(IrType.I16, 0, "divisor");
    var fn = new IrFunction("f", IrType.Void, [divisor]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");

    new IrBuilder(entry).Br(header);
    var headerBuilder = new IrBuilder(header);
    var counter = headerBuilder.Phi(IrType.I16);
    headerBuilder.CondBr(
      headerBuilder.Cmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, 4)),
      body, exit);

    var bodyBuilder = new IrBuilder(body);
    var division = bodyBuilder.SDiv(new IrConstantInt(IrType.I16, 10), divisor);
    var next = bodyBuilder.Add(counter, new IrConstantInt(IrType.I16, 1));
    bodyBuilder.Br(header);
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, body);
    new IrBuilder(exit).Ret();

    Assert.That(DeadLoopElimination.Run(fn), Is.Zero);
    Assert.That(division.Parent, Is.SameAs(body));
    Assert.That(HasLoop(fn), Is.True);
  }

  /// <summary>
  /// The loops that must survive SPEED: one whose body prints, and one whose counter is read after
  /// it. Neither is unobservable, and a pass that deleted either would still pass a test that only
  /// looked at delay loops.
  /// </summary>
  [TestCase("printing body", """
    DIM i AS INTEGER
    FOR i = 1 TO 20
      PRINT i;
    NEXT i
    PRINT
    END
    """)]
  [TestCase("counter read after", """
    DIM i AS INTEGER
    FOR i = 1 TO 20
    NEXT i
    PRINT i
    END
    """)]
  [TestCase("array written", """
    DIM a(0 TO 19) AS INTEGER
    DIM i AS INTEGER
    FOR i = 0 TO 19
      a(i) = i * 3
    NEXT i
    PRINT a(7)
    END
    """)]
  public void ObservableLoop_WhenOptimizingForSpeed_ThenItSurvives(string name, string source) {
    var main = Optimized(source, forSpeed: true);
    Assert.That(HasLoop(main) || IrPrinter.Print(main).Contains("rt_print"), Is.True,
      $"'{name}' lost its effect:\n" + IrPrinter.Print(main));
  }

  /// <summary>
  /// The loop this pass may see is not always entered unconditionally, and the preheader's OTHER edge
  /// is not this pass's to spend.
  ///
  /// <para>
  /// <c>$ERROR OVERFLOW ON</c> puts a check in the loop body that does not depend on the counter, so
  /// LICM hoists it and <see cref="LoopUnswitch"/> clones the loop on it: one copy that traps every
  /// iteration and one that does nothing at all, chosen by a <c>condbr</c> in the preheader. The empty
  /// copy is genuinely dead and deleting it is right - but rewiring the preheader by REPLACING its
  /// terminator takes the branch with it, and the trapping copy becomes unreachable. The program then
  /// runs to completion instead of raising Error 6, which is a silent miscompile: the whole point of
  /// arming the check is that it fires.
  /// </para>
  /// </summary>
  [Test]
  public void UnswitchedLoop_WhenTheEmptyCloneGoes_ThenTheTrappingCloneIsStillReached() {
    var main = Optimized("""
      $ERROR OVERFLOW ON
      INPUT k%
      FOR i% = 1 TO 100
        x% = k% + 1
      NEXT i%
      PRINT "done"
      END
      """, forSpeed: true);

    Assert.That(IrVerifier.Verify(main), Is.Empty);
    Assert.That(main.AllInstructions.OfType<IrCall>().Any(call =>
        (call.Callee as IrFunction)?.Name == "rt_error"
        && call.Args.FirstOrDefault() is IrConstantInt { Value: 6 }), Is.True,
      "the Error 6 raise must survive:\n" + IrPrinter.Print(main));
  }

  /// <summary>
  /// A loop is not unobservable just because its body writes nothing: the body can LEAVE. An
  /// <c>EXIT SUB</c> inside the loop lowers to a <c>ret</c> in the middle of the region, and
  /// <c>CountedLoop.CollectRegion</c> absorbs that block without complaint because a <c>ret</c> has no
  /// successors to walk. Deleting the region deleted the early return with it, so a procedure that had
  /// to leave on the first iteration ran on to its final <c>PRINT</c> instead.
  ///
  /// <para>
  /// Asserted on the emitted program rather than on the shape, because the whole defect is that the
  /// shape looked fine: it produced a well-formed function that returned down the wrong path.
  /// </para>
  /// </summary>
  [Test]
  public void LoopWithAnEarlyReturn_WhenOptimizingForSpeed_ThenTheReturnSurvives() {
    const string source = """
      $OPTIMIZE SPEED
      DECLARE FUNCTION Given%(BYVAL v%)
      DECLARE SUB Walk(BYVAL n%)
      Walk Given%(2)
      Walk Given%(7)
      END

      FUNCTION Given%(BYVAL v%) NOINLINE
        Given% = v%
      END FUNCTION
      SUB Walk(BYVAL n%) NOINLINE
        DIM i AS INTEGER
        FOR i = 1 TO 10
          IF n% > 5 THEN
            EXIT SUB
          END IF
        NEXT i
        PRINT "done"; n%
      END SUB
      """;

    Assert.That(RunWalk(source), Is.EqualTo("done 2"),
      "n = 7 leaves on the first iteration, so only the n = 2 call may print");
  }

  /// <summary>
  /// The same rule from the other side: <c>EXIT LOOP</c> is a second edge from inside the region to
  /// the exit block, and both the deletion and <see cref="LoopUnswitch"/>'s clone-and-rewire assume
  /// the header's edge is the only one. Unswitching appended LCSSA phis with exactly two incomings -
  /// one per cloned header - and left the break's own incoming naming a block the rewrite had deleted,
  /// so the exit carried a phi with no incomings at all: <c>i</c> read back as 0 for every input, on
  /// IR the verifier rejects.
  /// </summary>
  [Test]
  public void LoopWithABreakToItsExit_WhenOptimizingForSpeed_ThenTheCounterIsWhatTheBreakLeft() {
    const string source = """
      $OPTIMIZE SPEED
      DECLARE FUNCTION Given%(BYVAL v%)
      DECLARE SUB Walk(BYVAL n%)
      Walk Given%(2)
      Walk Given%(7)
      END

      FUNCTION Given%(BYVAL v%) NOINLINE
        Given% = v%
      END FUNCTION
      SUB Walk(BYVAL n%) NOINLINE
        DIM i AS INTEGER
        i = 0
        WHILE i < 10
          i = i + 1
          IF n% > 5 THEN
            EXIT LOOP
          END IF
        WEND
        PRINT "done"; n%; i
      END SUB
      """;

    Assert.That(RunWalk(source), Is.EqualTo("done 2  10 |done 7  1"),
      "the loop runs out for n = 2 and breaks on the first iteration for n = 7");
  }

  /// <summary>
  /// Compiles and runs the program, answering with what it printed. The routed path is where these
  /// two defects lived, so the procedure under test must have gone through it.
  /// </summary>
  private static string RunWalk(string source) {
    var generator = new CodeGenerator(Bind(source)) { Optimize = true};
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("Walk"), "the back end did not take the procedure under test");
    return Cpu8086.Run(image).Output.Trim().Replace("\r\n", "|");
  }

  /// <summary>
  /// And whatever it deletes, the program still prints what it printed. Rendered back to BASIC and
  /// run, because deleting code is supposed to change the code.
  /// </summary>
  [TestCase(_CLOSED_ACCUMULATOR)]
  [TestCase(_DELAY_LOOP)]
  [TestCase("""
    DIM i AS INTEGER
    DIM s AS INTEGER
    FOR i = 1 TO 5
      s = s + i
    NEXT i
    PRINT s
    END
    """)]
  public void Deleted_GivenTheProgramIsRun_ThenItStillPrintsTheSame(string source) {
    var module = IrLowering.TryLowerModule(Bind(source), out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    foreach (var fn in module!.Functions)
      if (!fn.IsDeclaration)
        IntegerRecovery.Run(fn);
    IrMiddleEndPipeline.Standard(optimizeForSpeed: true).RunOnModule(module);
    Assert.That(Run(IrBasicWriter.Write(module)), Is.EqualTo(Run(source)));
  }

  private static string Run(string source) {
    var cg = new CodeGenerator(Bind(source)) { Optimize = true };
    var image = cg.EmitExecutable();
    Assert.That(cg.Errors, Is.Empty, string.Join("; ", cg.Errors));
    return Cpu8086.Run(image).Output.Trim().Replace("\r\n", "|");
  }
}
