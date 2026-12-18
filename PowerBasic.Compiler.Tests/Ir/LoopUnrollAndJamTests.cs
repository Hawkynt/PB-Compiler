using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopUnrollAndJamTests {

  private sealed record Fixture(IrFunction Fn, IrBasicBlock Body, IrPhi Outer, IrBasicBlock Exit);

  private static Fixture CreateNest(int trips, int step = 1, bool alias = false, bool reuse = true) {
    var sink = new IrArgument(IrType.Ptr, 0, "sink");
    var fn = new IrFunction("f", IrType.Void, [sink]);
    var entry = fn.CreateBlock("entry");
    var outer = fn.CreateBlock("outer.head");
    var pre = fn.CreateBlock("inner.pre");
    var inner = fn.CreateBlock("inner.head");
    var body = fn.CreateBlock("inner.body");
    var latch = fn.CreateBlock("outer.latch");
    var exit = fn.CreateBlock("exit");

    var source = entry.Append(new IrAlloca(IrType.I8) { Count = 128 });
    var dest = alias ? source : entry.Append(new IrAlloca(IrType.I8) { Count = 128 });
    entry.Append(new IrBr(outer));
    var i = outer.AppendPhi(new IrPhi(IrType.I16) { Name = "i" });
    var jExit = outer.AppendPhi(new IrPhi(IrType.I16) { Name = "j.exit" });
    var start = step > 0 ? 0 : trips - 1;
    var limit = step > 0 ? trips : -1;
    var test = outer.Append(new IrCmp(step > 0 ? IrCmpPred.Slt : IrCmpPred.Sgt, i, C(limit)));
    outer.Append(new IrCondBr(test, pre, exit));
    pre.Append(new IrBr(inner));
    var j = inner.AppendPhi(new IrPhi(IrType.I16) { Name = "j" });
    var innerTest = inner.Append(new IrCmp(IrCmpPred.Slt, j, C(8)));
    inner.Append(new IrCondBr(innerTest, body, latch));

    var bb = new IrBuilder(body);
    var index = bb.Add(bb.Mul(i, C(8)), j);
    var loaded = bb.Load(IrType.I8, bb.Gep(source, reuse ? j : index));
    bb.Store(loaded, bb.Gep(dest, index));
    var nextJ = bb.Add(j, C(1));
    bb.Br(inner);

    var lb = new IrBuilder(latch);
    var nextI = lb.Add(i, C(step));
    lb.Br(outer);
    i.AddIncoming(C(start), entry);
    i.AddIncoming(nextI, latch);
    j.AddIncoming(C(0), pre);
    j.AddIncoming(nextJ, body);
    jExit.AddIncoming(C(0), entry);
    jExit.AddIncoming(j, latch);
    var eb = new IrBuilder(exit);
    eb.Store(i, sink);
    eb.Store(jExit, sink);
    eb.Ret();

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return new(fn, body, i, exit);
  }

  private static IrConstantInt C(int value) => new(IrType.I16, value);

  [TestCase(4, 1)]
  [TestCase(5, 1)]
  [TestCase(5, -1)]
  public void Nest_GivenIndependentRows_ThenOneLoadFeedsTwoLanesAndCountersSurvive(int trips, int step) {
    var fixture = CreateNest(trips, step);
    Assert.That(LoopUnrollAndJam.Run(fixture.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    var load = fixture.Body.Instructions.OfType<IrLoad>().Single();
    var stores = fixture.Body.Instructions.OfType<IrStore>().ToArray();
    Assert.That(stores, Has.Length.EqualTo(2));
    Assert.That(stores.All(s => ReferenceEquals(s.Value, load)), Is.True);
    Assert.That(stores[0].Pointer, Is.Not.SameAs(stores[1].Pointer));
    var exitStores = fixture.Exit.Instructions.OfType<IrStore>().ToArray();
    Assert.That(((IrConstantInt)exitStores[0].Value).Value, Is.EqualTo(step > 0 ? trips : -1));
    Assert.That(((IrConstantInt)exitStores[1].Value).Value, Is.EqualTo(8));
    Assert.That(fixture.Fn.Blocks.Where(b => b.Label.StartsWith("jam.remainder", StringComparison.Ordinal))
      .SelectMany(b => b.Instructions).OfType<IrStore>().Count(), Is.EqualTo(trips % 2));
    Assert.That(LoopUnrollAndJam.Run(fixture.Fn), Is.Zero);
  }

  [TestCase(1, false, true)]
  [TestCase(4, true, true)]
  [TestCase(4, false, false)]
  public void Nest_GivenUnsafeOrUnprofitableShape_ThenItIsUnchanged(int trips, bool alias, bool reuse) {
    var fixture = CreateNest(trips, alias: alias, reuse: reuse);
    var before = fixture.Fn.AllInstructions.ToArray();
    Assert.That(LoopUnrollAndJam.Run(fixture.Fn), Is.Zero);
    Assert.That(fixture.Fn.AllInstructions, Is.EqualTo(before));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Execute_GivenOddRectangularNest_ThenBothOptimizerModesPrintTheSameBytes(Dialect dialect) {
    const string source = """
      10 DIM A%(7, 7), B%(7)
      20 FOR J% = 0 TO 7
      30 B%(J%) = J% + 10
      40 NEXT J%
      50 FOR I% = 0 TO 4
      60 FOR J% = 0 TO 7
      70 A%(I%, J%) = B%(J%) + I%
      80 NEXT J%
      90 NEXT I%
      100 PRINT I%; J%
      110 FOR I% = 0 TO 4
      120 PRINT A%(I%, 0); A%(I%, 7)
      130 NEXT I%
      140 END
      """;

    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }

    var expected = Run(false);
    Assert.That(expected, Does.Contain("21"));
    Assert.That(Run(true), Is.EqualTo(expected));
  }

  [Test]
  public void LoweredNest_GivenCommonInnerIndexedSource_ThenItJams() {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize("""
      DIM a%(0 TO 7, 0 TO 7), b%(0 TO 7), i%, j%
      FOR i% = 0 TO 7
        FOR j% = 0 TO 7
          a%(i%, j%) = b%(j%)
        NEXT j%
      NEXT i%
      """, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    var fn = module!.Functions.First(f => f.Name.Equals("main", StringComparison.OrdinalIgnoreCase));
    Mem2Reg.Run(fn);
    IntegerRecovery.Run(fn);
    Dce.Run(fn);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(LoopUnrollAndJam.Run(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
