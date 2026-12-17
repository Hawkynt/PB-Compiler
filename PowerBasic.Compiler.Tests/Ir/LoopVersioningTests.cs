using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// O0306 — guarded loop versioning. The original checked loop remains the fallback while the cloned
/// fast path may drop generated bounds/overflow checks and consume alias/alignment facts only after
/// the shared preheader guard proves them for the complete induction range.
/// </summary>
[TestFixture]
public sealed class LoopVersioningTests {

  private static IrFunction Lowered(string source) {
    var model = Binder.Bind(
      Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36),
      Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    var fn = module!.Functions.First(f => f.Name.Equals("Work", StringComparison.OrdinalIgnoreCase));
    Mem2Reg.Run(fn);
    // PB computes integral +/-/* in floating point for display precision, so a subscript such as
    // i + 1 lowers to fptosi.round(fadd(sitofp i, 1.0)) whatever the integer width. The routing runs
    // IntegerRecovery before the optimizer for exactly that reason (see CodeGenerator.Backend), and
    // it leaves the float form standing beside the recovered integer one - so DCE has to follow, or
    // the loop still holds the float shadow this pass is not asked to reason about.
    IntegerRecovery.Run(fn);
    Dce.Run(fn);
    Licm.Run(fn);
    return fn;
  }

  private static IEnumerable<IrCondBr> ErrorGuards(IrFunction fn, int errorCode, bool fast) {
    foreach (var block in fn.Blocks) {
      if (block.Label.StartsWith("ver.fast.", StringComparison.Ordinal) != fast
          || block.Terminator is not IrCondBr branch)
        continue;
      if (branch.IfTrue.Instructions.OfType<IrCall>().Any(call =>
            call.Callee is IrFunction { Name: "rt_error" }
            && call.Args.SingleOrDefault() is IrConstantInt code
            && code.ZeroExtended == (ulong)errorCode))
        yield return branch;
    }
  }

  private static (IrFunction Function, IrLoad Load, IrStore Store) RuntimeAliasingLoop(bool repeatLoad = false, bool checkAlignment = false, bool headerRead = false, bool singleRoot = false) {
    var source = new IrArgument(IrType.Ptr, 0, "source");
    var destination = new IrArgument(IrType.Ptr, 1, "destination");
    var limit = new IrArgument(IrType.I16, 2, "limit");
    var fn = new IrFunction("work", IrType.Void, [source, destination, limit]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("loop.head");
    var body = fn.CreateBlock("loop.body");
    var latch = fn.CreateBlock("loop.latch");
    var exit = fn.CreateBlock("loop.exit");

    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16) { Name = "i" });
    if (headerRead) {
      var headerOffset = header.Append(new IrBinary(IrBinaryOp.Mul, counter, new IrConstantInt(IrType.I16, 2)));
      var headerAddress = header.Append(new IrGep(source, headerOffset));
      header.Append(new IrLoad(IrType.I16, headerAddress));
    }
    var inRange = header.Append(new IrCmp(IrCmpPred.Sle, counter, limit));
    header.Append(new IrCondBr(inRange, body, exit));

    var byteOffset = body.Append(new IrBinary(
      IrBinaryOp.Mul,
      counter,
      new IrConstantInt(IrType.I16, 2)));
    var sourceAddress = body.Append(new IrGep(source, byteOffset));
    var load = body.Append(new IrLoad(IrType.I16, sourceAddress));
    var destinationAddress = body.Append(new IrGep(singleRoot ? source : destination, byteOffset));
    var store = body.Append(new IrStore(load, destinationAddress));
    if (repeatLoad)
      body.Append(new IrLoad(IrType.I16, sourceAddress));
    if (checkAlignment) {
      var address = body.Append(new IrCast(IrCastOp.PtrToInt, sourceAddress, IrType.U16));
      var masked = body.Append(new IrBinary(IrBinaryOp.And, address, new IrConstantInt(IrType.U16, 1)));
      var aligned = body.Append(new IrCmp(IrCmpPred.Eq, masked, new IrConstantInt(IrType.U16, 0)));
      var unaligned = fn.CreateBlock("unaligned");
      unaligned.Append(new IrBr(latch));
      body.Append(new IrCondBr(aligned, latch, unaligned));
    } else
      body.Append(new IrBr(latch));

    var next = latch.Append(new IrBinary(
      IrBinaryOp.Add,
      counter,
      new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    exit.Append(new IrRet());

    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, latch);
    return (fn, load, store);
  }

  private const string _ascending = """
    $ERROR BOUNDS ON
    SUB Work(BYVAL n%)
      DIM a%(0 TO 31), i%
      FOR i% = 0 TO n%
        a%(i%) = i%
      NEXT
    END SUB
    """;

  [Test]
  public void Loop_GivenRuntimeUpperBoundAndBoundsCheck_ThenItIsVersioned() {
    var fn = Lowered(_ascending);
    var originalBlocks = fn.Blocks.ToHashSet();

    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    Assert.That(originalBlocks.All(fn.Blocks.Contains), Is.True,
      "the original checked loop is the fallback and must not be replaced");
    Assert.That(fn.Blocks.Any(block => block.Label.StartsWith("ver.fast.", StringComparison.Ordinal)), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty, "versioning must leave valid SSA/CFG");
  }

  [Test]
  public void FastLoop_GivenTheGuardProvesItsRange_ThenBoundsBranchesAreSpecializedFalse() {
    var fn = Lowered(_ascending);
    Assume.That(LoopVersioning.Run(fn), Is.EqualTo(1));

    Assert.That(ErrorGuards(fn, 9, fast: true).Any(branch => branch.Condition is IrConstantInt { IsZero: true }), Is.True,
      "at least one cloned Error 9 branch must be disabled by the preheader proof");
    Assert.That(ErrorGuards(fn, 9, fast: false).Any(branch => branch.Condition is not IrConstantInt { IsZero: true }), Is.True,
      "the checked fallback must retain its generated bounds branch");
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Loop_GivenDescendingUnitStep_ThenItIsVersioned() {
    var fn = Lowered("""
      $ERROR BOUNDS ON
      SUB Work(BYVAL n%)
        DIM a%(0 TO 31), i%
        FOR i% = n% TO 0 STEP -1
          a%(i%) = i%
        NEXT
      END SUB
      """);

    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Loop_GivenEscapingCounter_ThenTheVersionsAreJoinedAtTheExit() {
    var fn = Lowered("""
      $ERROR BOUNDS ON
      SUB Work(BYVAL n%)
        DIM a%(0 TO 31), i%
        FOR i% = 0 TO n%
          a%(i%) = i%
        NEXT
        PRINT i%
      END SUB
      """);
    var phisBefore = fn.AllInstructions.OfType<IrPhi>().ToHashSet();

    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty,
      "a counter read after the loop needs an exit join for the checked and fast definitions");
    Assert.That(fn.AllInstructions.OfType<IrPhi>().Any(phi =>
        !phisBefore.Contains(phi)
        && phi.Parent is { } parent
        && !parent.Label.StartsWith("ver.fast.", StringComparison.Ordinal)), Is.True,
      "versioning must create a non-clone phi that joins an escaping value from both loop versions");
  }

  [Test]
  public void Loop_GivenTheFastGuardIsCompileTimeFalse_ThenItIsNotVersioned() {
    var fn = Lowered("""
      $ERROR BOUNDS ON
      SUB Work()
        DIM a%(0 TO 31), i%
        FOR i% = 0 TO 40
          a%(i%) = i%
        NEXT
      END SUB
      """);

    Assert.That(LoopVersioning.Run(fn), Is.Zero,
      "a statically unreachable fast path would only be cloned and removed again on every fixpoint sweep");
    Assert.That(fn.Blocks.Any(block => block.Label.StartsWith("ver.fast.", StringComparison.Ordinal)), Is.False);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Loop_GivenOneBoundsGuardWasAlreadyProvedSafe_ThenTheRemainingGuardCanStillBeVersioned() {
    var fn = Lowered("""
      $ERROR BOUNDS ON
      SUB Work(BYVAL n%)
        DIM a%(0 TO 31), i%
        FOR i% = 0 TO n%
          a%(i%) = i%
          a%(0) = 1
        NEXT
      END SUB
      """);

    Assert.That(RangeCheckElim.Run(fn), Is.GreaterThan(0),
      "the earlier range pass should decide at least the constant subscript guard");
    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1),
      "an already-false Error 9 guard is residue for CFG cleanup, not a reason to reject the loop");
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Loop_GivenSourceError9Branch_ThenItIsNotTreatedAsACompilerBoundsCheck() {
    var fn = Lowered("""
      SUB Work(BYVAL n%)
        DIM i%
        FOR i% = 0 TO n%
          IF i% < 0 THEN ERROR 9
        NEXT
      END SUB
      """);

    Assert.That(LoopVersioning.Run(fn), Is.Zero,
      "source control flow carries IsSourceCondition and must not be reclassified as a generated guard");
  }

  [Test]
  public void Loop_GivenNonUnitStep_ThenEndpointProofVersionsIt() {
    var fn = Lowered("""
      $ERROR BOUNDS ON
      SUB Work(BYVAL n%)
        DIM a%(0 TO 31), i%
        FOR i% = 0 TO n% STEP 2
          a%(i%) = i%
        NEXT
      END SUB
      """);

    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    Assert.That(ErrorGuards(fn, 9, fast: true).Any(branch => branch.Condition is IrConstantInt { IsZero: true }), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Loop_GivenRuntimeStep_ThenDirectionAndNoWrapJoinTheCombinedGuard() {
    var fn = Lowered("""
      $ERROR BOUNDS ON
      SUB Work(BYVAL n%, BYVAL stride%)
        DIM a%(0 TO 31), i%
        FOR i% = 0 TO n% STEP stride%
          a%(i%) = i%
        NEXT
      END SUB
      """);

    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    Assert.That(ErrorGuards(fn, 9, fast: true).Any(branch => branch.Condition is IrConstantInt { IsZero: true }), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty,
      "runtime-step direction and no-wrap predicates must still leave the versioned CFG in valid SSA");
  }

  [Test]
  public void Loop_GivenAffineSubscript_ThenEndpointProofVersionsIt() {
    // LONG so the recovered integer tree is i32 throughout: the shape O0306 proves is
    // counter + invariant constant over one width.
    var fn = Lowered("""
      $ERROR BOUNDS ON
      SUB Work(BYVAL n&)
        DIM a%(0 TO 31), i&
        FOR i& = 0 TO n&
          a%(i& + 1) = 1
        NEXT
      END SUB
      """);

    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    Assert.That(ErrorGuards(fn, 9, fast: true).Any(branch => branch.Condition is IrConstantInt { IsZero: true }), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void FastLoop_GivenAffineOverflowCheck_ThenError6IsGuardedOnceAndSpecializedAway() {
    var fn = Lowered("""
      $ERROR OVERFLOW ON
      SUB Work(BYVAL n%, BYVAL bias%)
        DIM i%, value%
        FOR i% = 0 TO n%
          value% = i% + bias%
        NEXT
      END SUB
      """);

    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    Assert.That(ErrorGuards(fn, 6, fast: true).Any(branch => branch.Condition is IrConstantInt { IsZero: true }), Is.True,
      "the fast clone may remove Error 6 only after its endpoint range guard succeeds");
    Assert.That(ErrorGuards(fn, 6, fast: false).Any(branch => branch.Condition is not IrConstantInt { IsZero: true }), Is.True,
      "the fallback retains the original per-iteration overflow trap");
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void FastMemoryAccesses_GivenAliasAndAlignmentGuard_ThenLoadsAndStoresReceiveFacts() {
    var (fn, originalLoad, originalStore) = RuntimeAliasingLoop();
    Assert.That(IrVerifier.Verify(fn), Is.Empty, "the hand-built loop must be valid before versioning");

    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));

    var fastInstructions = fn.Blocks
      .Where(block => block.Label.StartsWith("ver.fast.", StringComparison.Ordinal))
      .SelectMany(block => block.Instructions)
      .ToList();
    var fastLoad = fastInstructions.OfType<IrLoad>().Single();
    var fastStore = fastInstructions.OfType<IrStore>().Single();

    Assert.Multiple(() => {
      Assert.That(LoopVersioningMemoryFacts.AlignmentOf(originalLoad), Is.EqualTo(1),
        "guard facts belong to the clone, never the fallback");
      Assert.That(LoopVersioningMemoryFacts.AlignmentOf(originalStore), Is.EqualTo(1));
      Assert.That(LoopVersioningMemoryFacts.NoAliasGroupOf(originalLoad), Is.Zero);
      Assert.That(LoopVersioningMemoryFacts.NoAliasGroupOf(originalStore), Is.Zero);

      Assert.That(LoopVersioningMemoryFacts.AlignmentOf(fastLoad), Is.EqualTo(2));
      Assert.That(LoopVersioningMemoryFacts.AlignmentOf(fastStore), Is.EqualTo(2),
        "void stores must participate in IrCloner's source-to-clone map so guarded facts reach them");
      Assert.That(LoopVersioningMemoryFacts.NoAliasGroupOf(fastLoad), Is.GreaterThan(0));
      Assert.That(LoopVersioningMemoryFacts.NoAliasGroupOf(fastStore), Is.GreaterThan(0));
      Assert.That(LoopVersioningMemoryFacts.NoAliasGroupOf(fastLoad),
        Is.Not.EqualTo(LoopVersioningMemoryFacts.NoAliasGroupOf(fastStore)),
        "the runtime disjoint-range check assigns different roots different no-alias groups");
    });
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Loop_GivenItWasAlreadyVersioned_ThenASecondRunDoesNothing() {
    var fn = Lowered(_ascending);
    Assume.That(LoopVersioning.Run(fn), Is.EqualTo(1));

    Assert.That(LoopVersioning.Run(fn), Is.Zero,
      "the chooser is now the preheader, so neither clone may recursively version itself");
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
  private static IrFunction ArithmeticGuardLoop(bool overflow, int factor) {
    var fn = new IrFunction("work", IrType.Void, []);
    var error = new IrFunction("rt_error", IrType.Void, [new IrArgument(IrType.I16, 0)]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var trap = fn.CreateBlock("trap");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");

    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var endpoint = new IrConstantInt(IrType.I16, 2);
    var test = header.Append(new IrCmp(IrCmpPred.Sle, counter, endpoint));
    header.Append(new IrCondBr(test, body, exit));

    IrValue condition;
    if (overflow) {
      // This is a source predicate, not the signed overflow sign-bit test.
      var sum = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
      condition = body.Append(new IrCmp(IrCmpPred.Sgt, sum, endpoint));
    } else {
      var product = body.Append(new IrBinary(IrBinaryOp.Mul, counter, new IrConstantInt(IrType.I16, factor)));
      var wide = body.Append(new IrCast(IrCastOp.SExt, product, IrType.I32));
      var index = body.Append(new IrBinary(IrBinaryOp.Sub, wide, new IrConstantInt(IrType.I32, factor * 2)));
      condition = body.Append(new IrCmp(IrCmpPred.Slt, index, new IrConstantInt(IrType.I32, 0)));
    }

    body.Append(new IrCondBr(condition, trap, latch));
    trap.Append(new IrCall(IrType.Void, error, [new IrConstantInt(IrType.I16, overflow ? 6 : 9)]));
    trap.Append(new IrUnreachable());
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    exit.Append(new IrRet());
    counter.AddIncoming(endpoint, entry);
    counter.AddIncoming(next, latch);
    return fn;
  }

  [TestCase(16383, 1)]
  [TestCase(16384, 0)]
  [TestCase(32767, 0)]
  public void Loop_GivenNarrowProductBeforeWidening_ThenOnlyNonWrappingEndpointsCanBeVersioned(
      int factor, int expectedVersions) {
    var fn = ArithmeticGuardLoop(overflow: false, factor);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(expectedVersions),
      "a wide final expression cannot hide overflow of the original narrow multiplication");
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Loop_GivenError6PredicateMerelyDependingOnAddition_ThenItIsNotRemoved() {
    var fn = ArithmeticGuardLoop(overflow: true, factor: 0);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(LoopVersioning.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void FastMemory_GivenGuardedDisjointRoots_ThenOnlyFastLoadIsForwarded() {
    var (fn, originalLoad, _) = RuntimeAliasingLoop(repeatLoad: true);
    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    var fastBody = fn.Blocks.Single(block => block.Label.StartsWith("ver.fast.loop.body", StringComparison.Ordinal));
    var fastLoad = fastBody.Instructions.OfType<IrLoad>().First();
    var analyses = new IrAnalysisManager(fn);
    var alignment = analyses.Get(IrAnalyses.Alignment);

    Assert.That(alignment.MinimumAt(fastLoad.Pointer, fastBody), Is.EqualTo(2));
    Assert.That(alignment.MinimumAt(originalLoad.Pointer, originalLoad.Parent!), Is.EqualTo(1));
    Assert.That(RedundantMemory.Run(fn), Is.EqualTo(1));
    Assert.That(fastBody.Instructions.OfType<IrLoad>().Count(), Is.EqualTo(1));
    Assert.That(originalLoad.Parent!.Instructions.OfType<IrLoad>().Count(), Is.EqualTo(2));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void FastMemory_GivenChangedSelectingCondition_ThenGuardFactsAreUnavailable() {
    var (fn, _, _) = RuntimeAliasingLoop(repeatLoad: true);
    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    var fastBody = fn.Blocks.Single(block => block.Label.StartsWith("ver.fast.loop.body", StringComparison.Ordinal));
    var fastLoad = fastBody.Instructions.OfType<IrLoad>().First();
    var chooser = (IrCondBr)fn.Entry!.Terminator!;
    chooser.SetOperand(0, new IrConstantInt(IrType.I1, 1));
    var analyses = new IrAnalysisManager(fn);
    Assert.That(analyses.Get(IrAnalyses.Alignment).MinimumAt(fastLoad.Pointer, fastBody), Is.EqualTo(1));
    Assert.That(RedundantMemory.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
  // Evaluate the emitted preheader expression, independently of its compile-time matcher.
  private static IrConstantInt EvaluateGuard(IrValue value, IReadOnlyDictionary<IrValue, long> arguments) {
    if (value is IrConstantInt constant)
      return constant;
    if (arguments.TryGetValue(value, out var argument) && value.Type.IsInteger)
      return new IrConstantInt(value.Type, argument);
    if (value is IrCast { Op: IrCastOp.PtrToInt } address && arguments.TryGetValue(address.Value, out var pointer))
      return new IrConstantInt(address.Type, pointer);
    if (value is IrSelect select)
      return EvaluateGuard(EvaluateGuard(select.Condition, arguments).IsZero ? select.IfFalse : select.IfTrue, arguments);

    IrInstruction folded = value switch {
      IrBinary binary => new IrBinary(binary.Op, EvaluateGuard(binary.Lhs, arguments), EvaluateGuard(binary.Rhs, arguments)),
      IrCmp comparison => new IrCmp(comparison.Pred, EvaluateGuard(comparison.Lhs, arguments),
        EvaluateGuard(comparison.Rhs, arguments)),
      IrCast cast => new IrCast(cast.Op, EvaluateGuard(cast.Value, arguments), cast.Type),
      _ => throw new InvalidOperationException("unexpected guard expression: " + value.GetType().Name),
    };
    return IrConstFold.TryFold(folded) as IrConstantInt
           ?? throw new InvalidOperationException("guard expression could not be evaluated");
  }

  [TestCase(4096, 4104, 3, true)]   // exactly adjacent half-open ranges
  [TestCase(4104, 4096, 3, true)]   // either range may come first
  [TestCase(4096, 4102, 3, false)]  // one element overlaps
  [TestCase(4096, 4096, 3, false)]  // identical pointers
  [TestCase(4097, 8192, 3, false)]  // misaligned
  [TestCase(65534, 4096, 1, false)] // crosses the segment end
  [TestCase(4096, 8192, 32767, false)] // inclusive counter wraps
  public void MemoryGuard_GivenConcreteRanges_ThenOnlySafeRangesSelectFastPath(
      int source, int destination, int limit, bool expectedFast) {
    var (fn, _, _) = RuntimeAliasingLoop();
    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    var chooser = (IrCondBr)fn.Entry!.Terminator!;
    var arguments = new Dictionary<IrValue, long>(ReferenceEqualityComparer.Instance) {
      [fn.Parameters[0]] = source, [fn.Parameters[1]] = destination, [fn.Parameters[2]] = limit,
    };
    Assert.That(!EvaluateGuard(chooser.Condition, arguments).IsZero, Is.EqualTo(expectedFast));
  }
  private static IrFunction CheckedProductLoop(int bits, int factor) {
    var narrow = IrType.Integer(bits, signed: true);
    var wide = IrType.Integer(bits * 2, signed: true);
    var limit = new IrArgument(narrow, 0, "limit");
    var fn = new IrFunction("work", IrType.Void, [limit]);
    var error = new IrFunction("rt_error", IrType.Void, [new IrArgument(IrType.I16, 0)]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var trap = fn.CreateBlock("trap");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(narrow));
    var test = header.Append(new IrCmp(IrCmpPred.Sle, counter, limit));
    header.Append(new IrCondBr(test, body, exit));

    var extended = body.Append(new IrCast(IrCastOp.SExt, counter, wide));
    var product = body.Append(new IrBinary(IrBinaryOp.Mul, extended, new IrConstantInt(wide, factor)));
    var low = body.Append(new IrCmp(IrCmpPred.Slt, product, new IrConstantInt(wide, -(1L << (bits - 1)))));
    var high = body.Append(new IrCmp(IrCmpPred.Sgt, product, new IrConstantInt(wide, (1L << (bits - 1)) - 1)));
    var outside = body.Append(new IrBinary(IrBinaryOp.Or, low, high));
    body.Append(new IrCondBr(outside, trap, latch));
    trap.Append(new IrCall(IrType.Void, error, [new IrConstantInt(IrType.I16, 6)]));
    trap.Append(new IrUnreachable());
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(narrow, 1)));
    latch.Append(new IrBr(header));
    exit.Append(new IrRet());
    counter.AddIncoming(new IrConstantInt(narrow, 0), entry);
    counter.AddIncoming(next, latch);
    return fn;
  }

  [TestCase(16, 2, 16383, true)]
  [TestCase(16, 2, 16384, false)]
  [TestCase(16, -2, 16384, true)]
  [TestCase(16, -2, 16385, false)]
  [TestCase(32, 2, 1073741823, true)]
  [TestCase(32, 2, 1073741824, false)]
  public void OverflowGuard_GivenWidenedConstantProduct_ThenNativeSignedRangeSelectsVersion(
      int bits, int factor, int limit, bool expectedFast) {
    var fn = CheckedProductLoop(bits, factor);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    var chooser = (IrCondBr)fn.Entry!.Terminator!;
    var arguments = new Dictionary<IrValue, long>(ReferenceEqualityComparer.Instance) {
      [fn.Parameters[0]] = limit,
    };
    Assert.That(!EvaluateGuard(chooser.Condition, arguments).IsZero, Is.EqualTo(expectedFast));
    Assert.That(ErrorGuards(fn, 6, fast: true).Single().Condition, Is.TypeOf<IrConstantInt>());
    Assert.That(ErrorGuards(fn, 6, fast: false).Single().Condition, Is.TypeOf<IrBinary>());
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
  [Test]
  public void FastMemory_GivenAlignmentComparison_ThenOnlyFastBranchIsSpecialized() {
    var (fn, originalLoad, _) = RuntimeAliasingLoop(checkAlignment: true);
    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    var fastBody = fn.Blocks.Single(block => block.Label.StartsWith("ver.fast.loop.body", StringComparison.Ordinal));
    var fastBranch = (IrCondBr)fastBody.Terminator!;
    var fallbackBranch = (IrCondBr)originalLoad.Parent!.Terminator!;
    Assert.That(fastBranch.Condition, Is.TypeOf<IrConstantInt>());
    Assert.That(((IrConstantInt)fastBranch.Condition).IsZero, Is.False);
    Assert.That(fallbackBranch.Condition, Is.TypeOf<IrCmp>());
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void FastMemory_GivenHeaderAccess_ThenNoBodyRangeProofIsAttachedToIt() {
    var (fn, _, _) = RuntimeAliasingLoop(headerRead: true);
    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    var fastHeader = fn.Blocks.Single(block => block.Label.StartsWith("ver.fast.loop.head", StringComparison.Ordinal));
    var load = fastHeader.Instructions.OfType<IrLoad>().Single();
    Assert.That(LoopVersioningMemoryFacts.NoAliasGroupOf(load), Is.Zero);
    Assert.That(LoopVersioningMemoryFacts.AlignmentOf(load), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
  [Test]
  public void FastMemory_GivenSingleRootAlignmentCheck_ThenItIsVersionedWithoutAliasFacts() {
    var (fn, originalLoad, _) = RuntimeAliasingLoop(checkAlignment: true, singleRoot: true);
    Assert.That(LoopVersioning.Run(fn), Is.EqualTo(1));
    var fastBody = fn.Blocks.Single(block => block.Label.StartsWith("ver.fast.loop.body", StringComparison.Ordinal));
    var fastLoad = fastBody.Instructions.OfType<IrLoad>().Single();
    Assert.That(LoopVersioningMemoryFacts.AlignmentOf(fastLoad), Is.EqualTo(2));
    Assert.That(LoopVersioningMemoryFacts.NoAliasGroupOf(fastLoad), Is.Zero);
    Assert.That(((IrCondBr)fastBody.Terminator!).Condition, Is.TypeOf<IrConstantInt>());
    Assert.That(((IrCondBr)originalLoad.Parent!.Terminator!).Condition, Is.TypeOf<IrCmp>());
    var chooser = (IrCondBr)fn.Entry!.Terminator!;
    var arguments = new Dictionary<IrValue, long>(ReferenceEqualityComparer.Instance) {
      [fn.Parameters[0]] = 4096, [fn.Parameters[1]] = 4096, [fn.Parameters[2]] = 3,
    };
    Assert.That(EvaluateGuard(chooser.Condition, arguments).IsZero, Is.False, "no disjointness test is required");
    arguments[fn.Parameters[0]] = 4097;
    Assert.That(EvaluateGuard(chooser.Condition, arguments).IsZero, Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
  [Test]
  public void FastMemory_GivenPreviouslyCachedDominators_ThenAlignmentUsesTheVersionedCfg() {
    var (fn, originalLoad, _) = RuntimeAliasingLoop(checkAlignment: true);
    var analyses = new IrAnalysisManager(fn);
    var originalDominators = analyses.Get(IrAnalyses.Dominators);
    var originalAlignment = analyses.Get(IrAnalyses.Alignment);
    Assert.That(originalAlignment.MinimumAt(originalLoad.Pointer, originalLoad.Parent!), Is.EqualTo(1));

    var result = LoopVersioning.Run(fn, analyses);
    Assert.That(result.Changes, Is.EqualTo(1));
    Assert.That(result.PreservedAnalyses.IsPreserved(IrAnalyses.Dominators), Is.False);
    Assert.That(analyses.Get(IrAnalyses.Dominators), Is.Not.SameAs(originalDominators));
    Assert.That(analyses.Get(IrAnalyses.Alignment), Is.Not.SameAs(originalAlignment));

    var fastBody = fn.Blocks.Single(block => block.Label == "ver.fast.loop.body");
    Assert.That(((IrCondBr)fastBody.Terminator!).Condition, Is.TypeOf<IrConstantInt>());
    Assert.That(((IrCondBr)originalLoad.Parent!.Terminator!).Condition, Is.TypeOf<IrCmp>());
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
