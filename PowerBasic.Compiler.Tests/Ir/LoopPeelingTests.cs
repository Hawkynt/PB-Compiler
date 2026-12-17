using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopPeelingTests {

  [TestCase(0, 40, 1, IrCmpPred.Slt, IrCmpPred.Eq)]
  [TestCase(40, 0, -2, IrCmpPred.Sgt, IrCmpPred.Ne)]
  [TestCase(0, 1, 1, IrCmpPred.Slt, IrCmpPred.Eq)]
  [TestCase(0, 40, 1, IrCmpPred.Slt, IrCmpPred.Sle)]
  [TestCase(40, 0, -2, IrCmpPred.Sgt, IrCmpPred.Sge)]
  public void Loop_GivenFirstIterationSpecialCase_ThenBothCopiesAreSpecialized(
      int start, int limit, int step, IrCmpPred test, IrCmpPred special) {
    var fn = Build(start, limit, step, test, special, start);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(LoopPeeling.Run(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var branches = fn.Blocks.Select(b => b.Terminator).OfType<IrCondBr>().ToArray();
    Assert.That(branches.Count(b => b.Condition is IrConstantInt), Is.EqualTo(2));
    Assert.That(branches.Where(b => b.Condition is IrConstantInt)
      .Select(b => ((IrConstantInt)b.Condition).Value), Is.EquivalentTo(new long[] { 0, 1 }));
    Assert.That(LoopPeeling.Run(fn), Is.Zero, "must not peel the same test again");
    SimplifyCfg.Run(fn);
    Dce.Run(fn);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(fn.Blocks.Count(b => b.Terminator is IrCondBr), Is.LessThanOrEqualTo(1));
  }

  [TestCase(0, 0, 1, IrCmpPred.Slt, 0)]
  [TestCase(0, 40, 1, IrCmpPred.Slt, 20)]
  [TestCase(32766, 32767, 1, IrCmpPred.Sle, 32766)]
  public void Loop_GivenNoProofOfFirstOnlyBranch_ThenItIsUnchanged(
      int start, int limit, int step, IrCmpPred test, int special) {
    var fn = Build(start, limit, step, test, IrCmpPred.Eq, special);
    var count = fn.Blocks.Count;
    Assert.That(LoopPeeling.Run(fn), Is.Zero);
    Assert.That(fn.Blocks.Count, Is.EqualTo(count));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Loop_GivenDynamicLimit_ThenItIsUnchanged() {
    var fn = Build(0, 40, 1, IrCmpPred.Slt, IrCmpPred.Eq, 0);
    var header = fn.Blocks.Single(b => b.Label == "header");
    var test = (IrCmp)((IrCondBr)header.Terminator!).Condition;
    // The accumulator is a header phi, not an invariant literal limit.
    test.SetOperand(1, header.Phis.Last());
    Assert.That(LoopPeeling.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Loop_GivenAnEarlyExit_ThenItIsUnchanged() {
    var fn = Build(0, 40, 1, IrCmpPred.Slt, IrCmpPred.Eq, 0);
    var first = fn.Blocks.Single(b => b.Label == "first");
    var exit = fn.Blocks.Single(b => b.Label == "exit");
    var latch = fn.Blocks.Single(b => b.Label == "latch");
    ((IrBr)first.Terminator!).Target = exit;
    latch.Phis.Single().RemoveIncoming(first);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(LoopPeeling.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Loop_GivenHiddenControlFlow_ThenItIsUnchanged() {
    var fn = Build(0, 40, 1, IrCmpPred.Slt, IrCmpPred.Eq, 0);
    fn.HasErrorHandler = true;
    Assert.That(LoopPeeling.Run(fn), Is.Zero);
  }

  [Test]
  public void Loop_GivenLoweredBasic_ThenPeelingPreservesObservableOutput() {
    const string source = """
      DIM i AS INTEGER
      DIM s AS INTEGER
      s = 0
      FOR i = 1 TO 40
        IF i = 1 THEN
          s = s + 2
        ELSE
          s = s + 3
        END IF
      NEXT i
      PRINT s; i
      END
      """;
    var module = IrLowering.TryLowerModule(Bind(source, Dialect.Pb36), out var why);
    Assert.That(module, Is.Not.Null, why);
    var fn = module!.FindFunction("main")!;
    Mem2Reg.Run(fn);
    InstCombine.Run(fn);
    Sccp.Run(fn);
    Assert.That(LoopPeeling.Run(fn), Is.EqualTo(1), "the actual lowered FOR/IF must match");
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    SimplifyCfg.Run(fn);
    Dce.Run(fn);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(Run(IrBasicWriter.Write(module), Dialect.Pb36, false),
      Is.EqualTo(Run(source, Dialect.Pb36, false)));
  }

  private static IrFunction Build(int start, int limit, int step, IrCmpPred test, IrCmpPred special, int value) {
    var fn = new IrFunction("peel", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var first = fn.CreateBlock("first");
    var rest = fn.CreateBlock("rest");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var sum = header.AppendPhi(new IrPhi(IrType.I16));
    counter.AddIncoming(C(start), entry);
    sum.AddIncoming(C(0), entry);
    header.Append(new IrCondBr(header.Append(new IrCmp(test, counter, C(limit))), body, exit));
    body.Append(new IrCondBr(body.Append(new IrCmp(special, counter, C(value))), first, rest));
    var a = first.Append(new IrBinary(IrBinaryOp.Add, sum, C(2)));
    first.Append(new IrBr(latch));
    var b = rest.Append(new IrBinary(IrBinaryOp.Add, sum, C(3)));
    rest.Append(new IrBr(latch));
    var joined = latch.AppendPhi(new IrPhi(IrType.I16));
    joined.AddIncoming(a, first);
    joined.AddIncoming(b, rest);
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, C(step)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(next, latch);
    sum.AddIncoming(joined, latch);
    exit.Append(new IrRet(sum));
    return fn;
  }

  private static IrConstantInt C(int value) => new(IrType.I16, value);

  private const string _PORTABLE_PROGRAM = """
    10 S% = 0
    20 FOR I% = 1 TO 40
    30 IF I% = 1 THEN S% = S% + 2 ELSE S% = S% + 3
    40 NEXT I%
    50 PRINT S%; I%
    60 END
    """;

  private static IEnumerable<TestCaseData> DialectModes() {
    foreach (var dialect in Enum.GetValues<Dialect>())
      foreach (var optimize in new[] { false, true })
        yield return new TestCaseData(dialect, optimize);
  }

  [TestCaseSource(nameof(DialectModes))]
  [Category("Slow")]
  public void Program_GivenAnyDialectAndOptimizerMode_ThenOutputAndFinalCounterAgree(Dialect dialect, bool optimize) {
    var output = Run(_PORTABLE_PROGRAM, dialect, optimize);
    Assert.That(output, Is.EqualTo(Run(_PORTABLE_PROGRAM, dialect, false)));
    Assert.That(output, Does.Contain("119").And.Contain("41"));
  }

  private static SemanticModel Bind(string source, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect),
      "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return model;
  }

  private static string Run(string source, Dialect dialect, bool optimize) {
    var generator = new CodeGenerator(Bind(source, dialect)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    return run.Output;
  }
}
