using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class RelationalRangePropagationTests {

  [TestCase(true)]
  [TestCase(false)]
  public void GivenDominatingOrderChain_WhenQueried_ThenRelationsAndEndpointsCompose(bool signed) {
    var type = IrType.Integer(16, signed);
    var x = new IrArgument(type, 0, "x");
    var y = new IrArgument(type, 1, "y");
    var z = new IrArgument(type, 2, "z");
    var fn = new IrFunction("f", IrType.Void, [x, y, z]);
    var entry = fn.CreateBlock("entry");
    var first = fn.CreateBlock("first");
    var second = fn.CreateBlock("second");
    var body = fn.CreateBlock("body");
    var join = fn.CreateBlock("join");
    var lt = signed ? IrCmpPred.Slt : IrCmpPred.Ult;
    var le = signed ? IrCmpPred.Sle : IrCmpPred.Ule;
    var ge = signed ? IrCmpPred.Sge : IrCmpPred.Uge;
    var e = new IrBuilder(entry);
    e.CondBr(e.Cmp(lt, x, y), first, join);
    var f = new IrBuilder(first);
    f.CondBr(f.Cmp(lt, y, z), second, join);
    var s = new IrBuilder(second);
    s.CondBr(s.Cmp(le, z, new IrConstantInt(type, 99)), body, join);
    var bb = new IrBuilder(body);
    var less = bb.Cmp(lt, x, z);
    var opposite = bb.Cmp(ge, x, z);
    var unequal = bb.Cmp(IrCmpPred.Ne, x, z);
    bb.Br(join);
    var j = new IrBuilder(join);
    var after = j.Cmp(lt, x, z);
    j.Ret();

    var facts = new IrAnalysisManager(fn).Get(IrAnalyses.Facts);
    Assert.Multiple(() => {
      Assert.That(facts.Decide(less, body), Is.True);
      Assert.That(facts.Decide(opposite, body), Is.False);
      Assert.That(facts.Decide(unequal, body), Is.True);
      Assert.That(facts.RangeAt(x, body).Hi, Is.EqualTo(97));
      Assert.That(facts.RangeAt(z, body).Lo, Is.EqualTo(signed ? -32766 : 2));
      Assert.That(facts.Decide(after, join), Is.Null);
      Assert.That(facts.RangeAt(x, join), Is.EqualTo(ValueRange.OfType(type)));
    });
  }

  [Test]
  public void GivenEqualityAndFalseEdge_WhenQueried_ThenOnlyThatEdgeContributes() {
    var x = new IrArgument(IrType.I16, 0, "x");
    var y = new IrArgument(IrType.I16, 1, "y");
    var z = new IrArgument(IrType.I16, 2, "z");
    var fn = new IrFunction("f", IrType.Void, [x, y, z]);
    var entry = new IrBuilder(fn.CreateBlock("entry"));
    var equal = new IrBuilder(fn.CreateBlock("equal"));
    var different = new IrBuilder(fn.CreateBlock("different"));
    var body = new IrBuilder(fn.CreateBlock("body"));
    var join = new IrBuilder(fn.CreateBlock("join"));
    entry.CondBr(entry.Cmp(IrCmpPred.Ne, x, y), different.Block!, equal.Block!);
    equal.CondBr(equal.Cmp(IrCmpPred.Slt, y, z), join.Block!, body.Block!);
    var ne = different.Cmp(IrCmpPred.Eq, x, y);
    different.Br(join.Block!);
    var eq = body.Cmp(IrCmpPred.Eq, x, y);
    var ge = body.Cmp(IrCmpPred.Sge, x, z);
    var strict = body.Cmp(IrCmpPred.Sgt, x, z);
    var unsigned = body.Cmp(IrCmpPred.Uge, x, z);
    body.Br(join.Block!);
    join.Ret();

    var facts = new IrAnalysisManager(fn).Get(IrAnalyses.Facts);
    Assert.Multiple(() => {
      Assert.That(facts.Decide(eq, body.Block!), Is.True);
      Assert.That(facts.Decide(ne, different.Block!), Is.False);
      Assert.That(facts.Decide(ge, body.Block!), Is.True);
      Assert.That(facts.Decide(strict, body.Block!), Is.Null);
      Assert.That(facts.Decide(unsigned, body.Block!), Is.Null);
    });
  }

  [Test]
  public void GivenPossiblyWrappingAdd_WhenQueried_ThenTheOldRelationDoesNotTransfer() {
    var x = new IrArgument(IrType.I16, 0, "x");
    var y = new IrArgument(IrType.I16, 1, "y");
    var fn = new IrFunction("f", IrType.Void, [x, y]);
    var entry = new IrBuilder(fn.CreateBlock("entry"));
    var body = new IrBuilder(fn.CreateBlock("body"));
    var exit = new IrBuilder(fn.CreateBlock("exit"));
    entry.CondBr(entry.Cmp(IrCmpPred.Sge, x, y), body.Block!, exit.Block!);
    var next = body.Add(x, new IrConstantInt(IrType.I16, 1));
    var cmp = body.Cmp(IrCmpPred.Sgt, next, y);
    body.Br(exit.Block!);
    exit.Ret();

    var facts = new IrAnalysisManager(fn).Get(IrAnalyses.Facts);
    Assert.That(facts.Decide(cmp, body.Block!), Is.Null);
  }

  [TestCase(true)]
  [TestCase(false)]
  public void GivenUnknownLoopLimit_WhenOptimized_ThenOnlyGuardedBoundsCheckDisappears(bool guarded) {
    var source = """
      $ERROR BOUNDS ON
      DIM a%(0 TO 99), i%, n%
      INPUT n%
      """ + "\n" + (guarded ? "IF n% <= 99 THEN\n" : "") + """
      FOR i% = 0 TO n%
        a%(i%) = i%
      NEXT i%
      """ + "\n" + (guarded ? "END IF\n" : "");
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    IrMiddleEndPipeline.Standard(optimizeForSpeed: true).RunOnModule(module!);
    var raises = module!.Functions.SelectMany(f => f.Blocks).SelectMany(b => b.Instructions)
      .OfType<IrCall>().Count(c => (c.Callee as IrFunction)?.Name == "rt_error"
        && c.Args.FirstOrDefault() is IrConstantInt k && k.Value == 9);
    if (guarded)
      Assert.That(raises, Is.Zero);
    else
      Assert.That(raises, Is.GreaterThan(0));
  }
}
