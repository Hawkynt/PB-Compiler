using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Tests.Exec;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopSkewingTests {

  private static (IrFunction Fn, IrBasicBlock Outer, IrBasicBlock Inner, IrBasicBlock Exit) CreateNest(
      int readOffset, bool independent = false, int? secondReadOffset = null,
      bool unequalStride = false, int innerStart = 1, int innerLimit = 6, int innerStep = 1) {
    var fn = new IrFunction("f", IrType.Void, []);
    var entry = fn.CreateBlock("entry");
    var outer = fn.CreateBlock("outer");
    var pre = fn.CreateBlock("inner.pre");
    var inner = fn.CreateBlock("inner");
    var bodyBlock = fn.CreateBlock("body");
    var latch = fn.CreateBlock("outer.latch");
    var exit = fn.CreateBlock("exit");
    var array = entry.Append(new IrAlloca(IrType.I8) { Count = 64 });
    var source = independent ? entry.Append(new IrAlloca(IrType.I8) { Count = 64 }) : array;
    var sink = entry.Append(new IrAlloca(IrType.I16) { Count = 2 });
    entry.Append(new IrBr(outer));

    var i = outer.AppendPhi(new IrPhi(IrType.I16));
    var jExit = outer.AppendPhi(new IrPhi(IrType.I16));
    var testI = outer.Append(new IrCmp(IrCmpPred.Slt, i, new IrConstantInt(IrType.I16, 5)));
    outer.Append(new IrCondBr(testI, pre, exit));
    pre.Append(new IrBr(inner));
    var j = inner.AppendPhi(new IrPhi(IrType.I16));
    var testJ = inner.Append(new IrCmp(innerStep > 0 ? IrCmpPred.Slt : IrCmpPred.Sgt, j, new IrConstantInt(IrType.I16, innerLimit)));
    inner.Append(new IrCondBr(testJ, bodyBlock, latch));

    var body = new IrBuilder(bodyBlock);
    var index = body.Add(i, body.Mul(j, new IrConstantInt(IrType.I16, 8)));
    var previous = body.Add(index, new IrConstantInt(IrType.I16, readOffset));
    var value = body.Load(IrType.I8, body.Gep(source, previous));
    IrValue stored = value;
    if (secondReadOffset is { } offset) {
      var other = body.Add(unequalStride ? body.Add(index, i) : index,
        new IrConstantInt(IrType.I16, offset));
      stored = body.Add(value, body.Load(IrType.I8, body.Gep(source, other)));
    }
    body.Store(stored, body.Gep(array, index));
    var nextJ = body.Add(j, new IrConstantInt(IrType.I16, innerStep));
    body.Br(inner);
    var advance = new IrBuilder(latch);
    var nextI = advance.Add(i, new IrConstantInt(IrType.I16, 1));
    advance.Br(outer);

    i.AddIncoming(new IrConstantInt(IrType.I16, 1), entry);
    i.AddIncoming(nextI, latch);
    j.AddIncoming(new IrConstantInt(IrType.I16, innerStart), pre);
    j.AddIncoming(nextJ, bodyBlock);
    jExit.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    jExit.AddIncoming(j, latch);
    var finish = new IrBuilder(exit);
    finish.Store(i, sink);
    finish.Store(jExit, finish.Gep(sink, new IrConstantInt(IrType.I16, 2)));
    finish.Ret();
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return (fn, outer, inner, exit);
  }

  [Test]
  public void Nest_GivenInnerCarriedDependence_ThenWavefrontAndExitValuesArePreserved() {
    var (fn, outer, inner, exit) = CreateNest(-8);
    Assert.That(LoopSkewing.Run(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(outer.Phis.Count(), Is.EqualTo(1));
    Assert.That(inner.Phis.Count(), Is.EqualTo(1));
    Assert.That(((IrConstantInt)((IrCmp)((IrCondBr)outer.Terminator!).Condition).Rhs).Value, Is.EqualTo(8));
    Assert.That(exit.Instructions.OfType<IrStore>().Select(s => ((IrConstantInt)s.Value).Value),
      Is.EqualTo(new long[] { 5, 6 }));
    Assert.That(LoopSkewing.Run(fn), Is.Zero);
  }

  [TestCase(7, false)] // No original inner-carried dependence.
  [TestCase(-8, true)] // Independent objects require no skew.
  public void Nest_GivenNoLegalProfitableWavefront_ThenItIsUnchanged(int offset, bool independent) {
    var (fn, outer, inner, _) = CreateNest(offset, independent);
    var original = outer.Phis.First();
    Assert.That(LoopSkewing.Run(fn), Is.Zero);
    Assert.That(outer.Phis.First(), Is.SameAs(original));
    Assert.That(inner.Phis.Count(), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Nest_GivenMixedDirections_ThenFactorTwoSeparatesTheWavefronts() {
    var (fn, outer, _, _) = CreateNest(-8, secondReadOffset: 7);
    Assert.That(LoopSkewing.Run(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var test = (IrCmp)((IrCondBr)outer.Terminator!).Condition;
    Assert.That(((IrConstantInt)test.Rhs).Value, Is.EqualTo(11));
  }

  [Test]
  public void Nest_GivenUnequalAffineStrides_ThenExactConflictsDetermineFactor() {
    var (fn, outer, _, _) = CreateNest(-8, secondReadOffset: -8, unequalStride: true);
    Assert.That(LoopSkewing.Run(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var test = (IrCmp)((IrCondBr)outer.Terminator!).Condition;
    Assert.That(((IrConstantInt)test.Rhs).Value, Is.EqualTo(11));
  }

  [TestCase(2, 7, 2, -16, 8)]
  [TestCase(5, 0, -2, 16, -1)]
  public void Nest_GivenNonUnitSignedStep_ThenNormalizedSchedulePreservesExit(
      int start, int limit, int step, int offset, int final) {
    var (fn, outer, _, exit) = CreateNest(offset, innerStart: start, innerLimit: limit, innerStep: step);
    Assert.That(LoopSkewing.Run(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var test = (IrCmp)((IrCondBr)outer.Terminator!).Condition;
    Assert.That(((IrConstantInt)test.Rhs).Value, Is.EqualTo(6));
    Assert.That(exit.Instructions.OfType<IrStore>().Select(s => ((IrConstantInt)s.Value).Value),
      Is.EqualTo(new long[] { 5, final }));
  }

  [Test]
  public void LoweredNest_GivenNorthAndWestDependences_ThenItSkews() {
    const string source = """
      DIM g%(0 TO 7, 0 TO 7), i%, j%
      FOR i% = 1 TO 5
        FOR j% = 1 TO 6
          g%(i%, j%) = g%(i% - 1, j%) + g%(i%, j% - 1) + 1
        NEXT j%
      NEXT i%
      PRINT i%; j%; g%(5, 6)
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    var fn = module!.Functions.First(f => f.Name.Equals("main", StringComparison.OrdinalIgnoreCase));
    Mem2Reg.Run(fn);
    IntegerRecovery.Run(fn);
    Dce.Run(fn);
    Assert.That(LoopSkewing.Run(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Program_GivenAnyDialect_ThenBothOptimizerModesPrintTheSameWavefront(Dialect dialect) {
    const string source = """
      10 DIM G%(7, 7)
      20 FOR I% = 1 TO 5
      30 FOR J% = 1 TO 6
      40 G%(I%, J%) = G%(I% - 1, J%) + G%(I%, J% - 1) + 1
      50 NEXT J%
      60 NEXT I%
      70 PRINT I%
      80 PRINT J%
      90 PRINT G%(5, 6)
      100 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect),
        "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }

    var baseline = Run(false);
    Assert.That(Run(true), Is.EqualTo(baseline));
    Assert.That(baseline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "6", "7", "461" }));
  }
}
