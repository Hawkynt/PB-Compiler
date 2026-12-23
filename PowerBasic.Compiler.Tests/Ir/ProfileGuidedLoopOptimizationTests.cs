using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0272 profile-guided loop policy: distribution-aware small-trip peeling with fallback.</summary>
[TestFixture]
public sealed class ProfileGuidedLoopOptimizationTests {

  private static SemanticModel Bind(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static IrModule Lowered(string source) {
    var module = IrLowering.TryLowerModule(Bind(source), out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    foreach (var fn in module!.Functions)
      if (!fn.IsDeclaration)
        Mem2Reg.Run(fn);
    return module;
  }

  private static string Run(string source, bool optimize = true) {
    var cg = new CodeGenerator(Bind(source)) { Optimize = optimize };
    var image = cg.EmitExecutable();
    Assert.That(cg.Errors, Is.Empty, string.Join("; ", cg.Errors));
    return Cpu8086.Run(image).Output;
  }

  // the loop the profile describes; a pb36 loop that could step past its counter's range end also
  // has an "edge." copy for a limit at that end, which no pass is asked to optimize
  private static IrBasicBlock LoopHeader(IrFunction fn) => fn.Blocks.Single(block =>
    block.Phis.Any() && block.Terminator is IrCondBr { Condition: IrCmp }
    && !block.Label.StartsWith("edge.", StringComparison.Ordinal));

  private static string RuntimeBoundProgram(int bound) => $$"""
    DIM i AS INTEGER
    DIM s AS INTEGER
    s = 0
    FOR i = 1 TO Bound%()
      s = s + i
    NEXT i
    PRINT s
    END
    FUNCTION Bound%()
      Bound% = {{bound}}
    END FUNCTION
    """;

  private static void Attach(IrBasicBlock header, params (long Trips, ulong Samples)[] histogram)
    => IrProfileMetadata.SetLoopTripCounts(header, new(histogram));

  [Test]
  public void Profile_GivenASourceEmptyWait_ThenDoesNotPeelIt() {
    var module = Lowered("INPUT n%\nFOR i%=1 TO n%:NEXT\nEND");
    var main = module.FindFunction("main")!;
    var header = LoopHeader(main);
    Attach(header, (3, 100));

    Assert.Multiple(() => {
      Assert.That(header.IsSourceEmptyLoopHeader, Is.True);
      Assert.That(ProfileGuidedLoopOptimization.Run(main), Is.Zero);
      Assert.That(LoopUnroll.Run(main), Is.Zero);
      Assert.That(IrVerifier.Verify(main), Is.Empty);
    });
  }

  [Test]
  public void Profile_GivenDominantSmallTripCount_ThenThePrefixIsPeeledAndTheLoopRemainsAsFallback() {
    var module = Lowered(RuntimeBoundProgram(3));
    var main = module.FindFunction("main")!;
    var header = LoopHeader(main);
    Attach(header, (3, 95), (3000, 5));

    Assert.That(ProfileGuidedLoopOptimization.Run(main), Is.EqualTo(1));

    Assert.That(main.Blocks.Any(block => block.Label.StartsWith("pgo.peel0.", StringComparison.Ordinal)), Is.True);
    Assert.That(main.Blocks.Contains(header), Is.True, "the original loop is the correctness fallback");
    Assert.That(IrProfileMetadata.TryGetLoopTripCounts(header, out _), Is.False,
      "consuming the profile prevents another fixpoint sweep from peeling it again");
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }

  [Test]
  public void Profile_GivenBimodalDistribution_ThenItDoesNotOptimizeTheAverage() {
    var module = Lowered(RuntimeBoundProgram(4));
    var main = module.FindFunction("main")!;
    var header = LoopHeader(main);
    Attach(header, (0, 50), (8, 50)); // average 4, but almost nobody actually runs four trips

    Assert.That(ProfileGuidedLoopOptimization.Run(main), Is.Zero);
    Assert.That(main.Blocks.Any(block => block.Label.StartsWith("pgo.peel", StringComparison.Ordinal)), Is.False);
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }

  [Test]
  public void Profile_GivenTooFewSamples_ThenItDeclines() {
    var module = Lowered(RuntimeBoundProgram(3));
    var main = module.FindFunction("main")!;
    var header = LoopHeader(main);
    Attach(header, (3, 31));

    Assert.That(ProfileGuidedLoopOptimization.Run(main), Is.Zero);
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }

  [Test]
  public void Profile_GivenZeroTripMode_ThenItDoesNotCloneAColdBody() {
    var module = Lowered(RuntimeBoundProgram(0));
    var main = module.FindFunction("main")!;
    var header = LoopHeader(main);
    Attach(header, (0, 95), (1, 5));

    Assert.That(ProfileGuidedLoopOptimization.Run(main), Is.Zero);
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }

  [Test]
  public void Pipeline_GivenAProfiledRuntimeBound_ThenTheEarlyLoopSlotConsumesO0272() {
    var module = Lowered(RuntimeBoundProgram(3));
    var main = module.FindFunction("main")!;
    var header = LoopHeader(main);
    Attach(header, (3, 100));

    Assert.That(LoopUnroll.Run(main), Is.GreaterThanOrEqualTo(1));
    Assert.That(IrProfileMetadata.TryGetLoopTripCounts(header, out _), Is.False);
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }

  [TestCase(0)]
  [TestCase(1)]
  [TestCase(3)]
  [TestCase(12)]
  public void Profile_GivenAStaleOrAccurateHistogram_ThenObservableBehaviourIsStillExact(int actualBound) {
    var source = RuntimeBoundProgram(actualBound);
    var expected = Run(source);
    var module = Lowered(source);
    var main = module.FindFunction("main")!;
    var header = LoopHeader(main);

    // Deliberately claim three trips for every test case. 0/1/12 are stale profiles; the runtime
    // guards and original-loop fallback must still reproduce the source exactly.
    Attach(header, (3, 100));
    Assert.That(ProfileGuidedLoopOptimization.Run(main), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(main), Is.Empty);

    var got = Run(IrBasicWriter.Write(module));
    Assert.That(got, Is.EqualTo(expected));
  }

  [Test]
  public void Profile_GivenPersistedTripCounts_ThenTheLoopPassConsumesThemOnlyOnce() {
    var module = Lowered(RuntimeBoundProgram(3));
    var main = module.FindFunction("main")!;
    var header = LoopHeader(main);
    var profile = new IrProfile();
    profile.RecordLoopTrips(header, 3, 95);
    profile.RecordLoopTrips(header, 0, 5);
    using var stream = new MemoryStream();
    profile.Save(stream);
    stream.Position = 0;
    module.Profile = IrProfile.Load(stream);

    Assert.That(ProfileGuidedLoopOptimization.Run(main), Is.EqualTo(1));
    Assert.That(ProfileGuidedLoopOptimization.Run(main), Is.Zero);
    Assert.That(IrProfileMetadata.TryGetLoopTripCounts(header, out _), Is.False);
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }

  [TestCase(0, 100, 0)]
  [TestCase(1, 100, 0)]
  [TestCase(2, 100, 2)]
  [TestCase(4, 100, 4)]
  [TestCase(32, 100, 8)]
  [TestCase(32, 31, 4)]
  public void Policy_GivenTripObservations_ThenTheRuntimeFactorMatchesThePopulation(
      int trips, int samples, int factor) {
    var module = Lowered(RuntimeBoundProgram(12));
    var main = module.FindFunction("main")!;
    var header = LoopHeader(main);
    Attach(header, (trips, (ulong)samples));
    Assert.That(ProfileGuidedLoopOptimization.ChooseRuntimeUnrollFactor(header, 8), Is.EqualTo(factor));
  }

  [TestCase(0)]
  [TestCase(1)]
  [TestCase(3)]
  [TestCase(12)]
  [TestCase(33)]
  public void RuntimeUnroll_GivenLargeProfileAndAnyActualBound_ThenOutputIsUnchanged(int actualBound) {
    var source = RuntimeBoundProgram(actualBound);
    var module = Lowered(source);
    var main = module.FindFunction("main")!;
    Attach(LoopHeader(main), (32, 50), (100, 50));

    Assert.That(LoopUnroll.Run(main), Is.GreaterThanOrEqualTo(1));
    Assert.That(main.Blocks.Any(block => block.Label.StartsWith("unroll8.c7.", StringComparison.Ordinal)), Is.True);
    Assert.That(IrVerifier.Verify(main), Is.Empty);
    foreach (var optimize in new[] { false, true })
      Assert.That(Run(IrBasicWriter.Write(module), optimize), Is.EqualTo(Run(source, optimize)));
  }

  [TestCase(0)]
  [TestCase(1)]
  [TestCase(7)]
  [TestCase(8)]
  [TestCase(33)]
  public void RuntimeUnroll_GivenBimodalZeroAndLargeTrips_ThenItVersionsWithExactFallback(int actualBound) {
    var source = RuntimeBoundProgram(actualBound);
    var module = Lowered(source);
    var main = module.FindFunction("main")!;
    Attach(LoopHeader(main), (0, 50), (32, 50));

    Assert.That(LoopUnroll.Run(main), Is.EqualTo(1));
    Assert.That(main.Blocks.Any(block => block.Label.StartsWith("unroll8.scalar.", StringComparison.Ordinal)), Is.True);
    Assert.That(IrVerifier.Verify(main), Is.Empty);
    foreach (var optimize in new[] { false, true })
      Assert.That(Run(IrBasicWriter.Write(module), optimize), Is.EqualTo(Run(source, optimize)));
  }

  [Test]
  public void RuntimeUnroll_GivenBimodalProfileInBalancedMode_ThenItDoesNotVersion() {
    var module = Lowered(RuntimeBoundProgram(12));
    var main = module.FindFunction("main")!;
    Attach(LoopHeader(main), (0, 50), (32, 50));
    Assert.That(LoopUnroll.Run(main, runtimeUnrolling: false), Is.Zero);
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }

  [TestCase(0, 100, 0)]
  [TestCase(7, 100, 0)]
  [TestCase(8, 100, 16)]
  [TestCase(16, 100, 32)]
  [TestCase(32, 100, 64)]
  [TestCase(8, 31, 64)]
  public void VectorPolicy_GivenTripObservations_ThenWidthMatchesPopulation(int trips, int samples, int width) {
    var module = Lowered(RuntimeBoundProgram(12));
    var header = LoopHeader(module.FindFunction("main")!);
    Attach(header, (trips, (ulong)samples));
    Assert.That(ProfileGuidedLoopOptimization.ChooseVectorWidth(header, 64, 100, false), Is.EqualTo(width));
  }

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(true, true)]
  public void Vectorizer_GivenAProfileFavoringNarrowerVectors_ThenOnlyLegalLoopsUseTheNarrowKernel(
      bool runtime, bool shiftedAlias) {
    var module = new IrModule("test");
    var bound = new IrArgument(IrType.I16, 0, "bound");
    var fn = module.AddFunction(new IrFunction("main", IrType.I16, runtime ? [bound] : []));
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var a = entry.Append(new IrAlloca(IrType.I16) { Count = 100 });
    var b = entry.Append(new IrAlloca(IrType.I16) { Count = 100 });
    var c = entry.Append(new IrAlloca(IrType.I16) { Count = 100 });
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, runtime ? bound : new IrConstantInt(IrType.I16, 100)));
    header.Append(new IrCondBr(test, body, exit));
    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, counter, new IrConstantInt(IrType.I16, 2)));
    var pa = body.Append(new IrGep(a, offset));
    var pb = body.Append(new IrGep(b, offset));
    var destinationOffset = shiftedAlias
      ? body.Append(new IrBinary(IrBinaryOp.Add, offset, new IrConstantInt(IrType.I16, 2))) : offset;
    var pc = body.Append(new IrGep(shiftedAlias ? a : c, destinationOffset));
    var left = body.Append(new IrLoad(IrType.I16, pa));
    var right = body.Append(new IrLoad(IrType.I16, pb));
    var sum = body.Append(new IrBinary(IrBinaryOp.Add, left, right));
    body.Append(new IrStore(sum, pc));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(header));
    counter.AddIncoming(next, body);
    exit.Append(new IrRet(counter));
    Attach(header, (8, 95), (100, 5));
    if (shiftedAlias) {
      Assert.That(PackedLoopVectorization.Run(fn, 64), Is.Zero, "shifted in-place accesses may overlap across lanes");
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      return;
    }

    Assert.That(PackedLoopVectorization.Run(fn, 64), Is.EqualTo(1));
    Assert.That(module.FindFunction("rt_packed16_add_w16"), Is.Not.Null);
    Assert.That(fn.Blocks.Contains(header), Is.EqualTo(runtime), "runtime counts need the original scalar fallback");
    if (runtime) {
      Assert.That(fn.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>().Single().Args.ElementAt(3),
        Is.Not.InstanceOf<IrConstantInt>(), "the kernel must receive the actual trip count");
      Assert.That(fn.Blocks.SelectMany(block => block.Instructions).OfType<IrCmp>().Any(cmp =>
        cmp.Pred == IrCmpPred.Sge && cmp.Rhs is IrConstantInt { Value: 8 }), Is.True);
      Assert.That(fn.Blocks.SelectMany(block => block.Instructions).OfType<IrCmp>().Any(cmp =>
        cmp.Pred == IrCmpPred.Sle && cmp.Rhs is IrConstantInt { Value: 100 }), Is.True);
      Assert.That(exit.Phis.Single().IncomingBlocks, Has.Count.EqualTo(2), "publish the final counter on both paths");
      Assert.That(PackedLoopVectorization.Run(fn, 64), Is.Zero, "the fallback must not be versioned twice");
    }
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(0, 100, true)]
  [TestCase(1, 100, true)]
  [TestCase(2, 100, false)]
  [TestCase(0, 31, false)]
  public void Alignment_GivenTripProfile_ThenMachineSelectionCarriesColdLoopHint(
      int trips, int samples, bool suppress) {
    var condition = new IrArgument(IrType.I16, 0);
    var fn = new IrFunction("alignment", IrType.Void, [condition]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var test = header.Append(new IrCmp(IrCmpPred.Ne, condition, new IrConstantInt(IrType.I16, 0)));
    header.Append(new IrCondBr(test, header, exit));
    exit.Append(new IrRet());
    Attach(header, (trips, (ulong)samples));

    var machine = InstructionSelector.TrySelect(fn);
    Assert.That(machine, Is.Not.Null);
    var selected = machine!.Blocks.Single(block => block.Label == header.Label);
    Assert.That(selected.SuppressLoopAlignment, Is.EqualTo(suppress));
    Assert.That(machine.Clone().Blocks.Single(block => block.Label == header.Label).SuppressLoopAlignment,
      Is.EqualTo(suppress));
  }
}
