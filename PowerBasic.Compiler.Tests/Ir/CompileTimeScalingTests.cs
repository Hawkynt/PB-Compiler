using System.Diagnostics;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// The middle end on shapes ordinary programs grow large: a long chain of IFs, a loop header carrying
/// a phi per enclosing loop, loops nested hundreds deep. Each pass named here walked the graph or
/// compared the phis once per block or per phi, which made those programs take minutes. The faster
/// forms must decide exactly what the walks decided - the equivalence tests pin that, the timed ones
/// that the quadratic walk does not come back.
/// </summary>
[TestFixture]
public sealed class CompileTimeScalingTests {

  /// <summary>
  /// <c>IF x = i THEN acc = acc + i</c>, <paramref name="count"/> times: every join carries a phi and
  /// branches on a comparison of its own, so it is a candidate for every pass under test. With
  /// <paramref name="withElse"/> the false side runs through an ELSE block of its own, so each join has
  /// two predecessors that are not tests.
  /// </summary>
  private static (IrModule Module, IrFunction Function) IfChain(int count, bool withElse = false) {
    var module = new IrModule("chain");
    var x = new IrArgument(IrType.I32, 0, "x");
    var fn = module.AddFunction(new IrFunction("chain", IrType.I32, [x]));
    var entry = fn.CreateBlock("entry");
    var tests = Enumerable.Range(0, count + 1).Select(i => fn.CreateBlock($"if{i}")).ToList();
    var thens = Enumerable.Range(0, count).Select(i => fn.CreateBlock($"then{i}")).ToList();
    var elses = withElse ? Enumerable.Range(0, count).Select(i => fn.CreateBlock($"else{i}")).ToList() : null;
    new IrBuilder(entry).Br(tests[0]);
    IrValue accumulated = IrBuilder.ConstI32(0);
    IrBasicBlock? previousTest = null;
    IrValue? previousSum = null;
    for (var i = 0; i <= count; ++i) {
      var b = new IrBuilder(tests[i]);
      IrValue current = accumulated;
      if (previousTest is not null) {
        var phi = b.Phi(IrType.I32);
        phi.AddIncoming(previousSum!, thens[i - 1]);
        phi.AddIncoming(accumulated, elses?[i - 1] ?? previousTest);
        current = phi;
      }
      if (i == count) {
        b.Ret(current);
        break;
      }
      b.CondBr(b.Cmp(IrCmpPred.Eq, x, IrBuilder.ConstI32(i)), thens[i], elses?[i] ?? tests[i + 1]);
      if (elses is not null)
        new IrBuilder(elses[i]).Br(tests[i + 1]);
      var t = new IrBuilder(thens[i]);
      previousSum = t.Add(current, IrBuilder.ConstI32(i));
      t.Br(tests[i + 1]);
      previousTest = tests[i];
      accumulated = current;
    }
    Assert.That(IrVerifier.Verify(fn), Is.Empty, "precondition: the chain is valid IR");
    return (module, fn);
  }

  private static bool Reaches(IrBasicBlock from, IrBasicBlock to) {
    var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var work = new Stack<IrBasicBlock>([from]);
    while (work.TryPop(out var block)) {
      if (ReferenceEquals(block, to))
        return true;
      if (seen.Add(block))
        foreach (var successor in block.Successors)
          work.Push(successor);
    }
    return false;
  }

  [Test]
  public void Components_GivenRandomGraphs_ThenAgreeWithWalkingTheEdges() {
    var random = new Random(908);
    for (var round = 0; round < 300; ++round) {
      var fn = new IrFunction("g", IrType.Void, [new IrArgument(IrType.I1, 0, "c")]);
      var blocks = Enumerable.Range(0, 2 + random.Next(12)).Select(i => fn.CreateBlock($"b{i}")).ToList();
      foreach (var block in blocks) {
        var b = new IrBuilder(block);
        switch (random.Next(3)) {
          case 0: b.Ret(); break;
          case 1: b.Br(blocks[random.Next(blocks.Count)]); break;
          default:
            b.CondBr(fn.Parameters[0], blocks[random.Next(blocks.Count)], blocks[random.Next(blocks.Count)]);
            break;
        }
      }

      var components = IrCfgComponents.Of(fn);
      foreach (var a in blocks) {
        Assert.That(components.OnCycle(a), Is.EqualTo(a.Successors.Any(s => Reaches(s, a))), $"round {round}: {a.Name} on a cycle");
        foreach (var b in blocks)
          Assert.That(components.SameComponent(a, b), Is.EqualTo(Reaches(a, b) && Reaches(b, a)),
            $"round {round}: {a.Name} and {b.Name}");
      }
    }
  }

  [Test]
  public void Components_GivenAChainDeeperThanTheStack_ThenNoRecursion() {
    var (_, fn) = IfChain(20000);
    var components = IrCfgComponents.Of(fn);
    Assert.That(fn.Blocks.Any(components.OnCycle), Is.False);
  }

  private static void Within(TimeSpan budget, Action action, string what) {
    var watch = Stopwatch.StartNew();
    action();
    Assert.That(watch.Elapsed, Is.LessThan(budget), what);
  }

  [Test]
  public void DropOperandUses_GivenAUserTwiceAmongOthers_ThenTheOthersKeepTheirOrder() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var first = new IrBinary(IrBinaryOp.Add, x, IrBuilder.ConstI32(1));
    var twice = new IrBinary(IrBinaryOp.Mul, x, x);
    var last = new IrBinary(IrBinaryOp.Sub, x, IrBuilder.ConstI32(1));

    twice.DropOperandUses();

    Assert.That(x.Users, Is.EqualTo(new IrInstruction[] { first, last }));
  }

  [Test, Category("Performance")]
  public void DropOperandUses_GivenAValueWithManyUsers_ThenDroppingTheNewestIsCheap() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var users = Enumerable.Range(0, 100_000).Select(i => new IrBinary(IrBinaryOp.Add, x, IrBuilder.ConstI32(i))).ToList();
    Within(TimeSpan.FromSeconds(20), () => {
      for (var i = users.Count - 1; i >= 0; --i)
        users[i].DropOperandUses();
    }, "dropping 100000 uses newest first");
    Assert.That(x.HasNoUsers, Is.True);
  }

  [Test, Category("Performance")]
  public void SimplifyCfg_GivenALongIfChain_ThenNoWalkPerJoin() {
    var (_, fn) = IfChain(20000);
    Within(TimeSpan.FromSeconds(20), () => SimplifyCfg.Run(fn), "SimplifyCfg on 20000 IFs");
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test, Category("Performance")]
  public void ColdCodeOutlining_GivenALongIfChain_ThenSidesThatRejoinAreRefusedAtOnce() {
    var (module, _) = IfChain(20000);
    Within(TimeSpan.FromSeconds(20), () => ColdCodeOutlining.Run(module), "outlining on 20000 IFs");
  }

  [Test, Category("Performance")]
  public void SpeculativeIntegerNarrowing_GivenALongIfChain_ThenNoLoopWalkFromAJoin() {
    var (_, fn) = IfChain(20000, withElse: true);
    Within(TimeSpan.FromSeconds(20), () => SpeculativeIntegerNarrowing.Run(fn), "narrowing on 20000 IFs");
  }

  /// <summary>Block versioning keys its regions by this number, which it used to rebuild per join.</summary>
  [Test]
  public void ReversePostorderIndex_GivenAnIfChain_ThenEachBlocksPositionInTheOrder() {
    var (_, fn) = IfChain(50, withElse: true);
    var dominators = IrDominators.Build(fn)!;
    for (var i = 0; i < dominators.ReversePostorder.Count; ++i)
      Assert.That(dominators.ReversePostorderIndex(dominators.ReversePostorder[i]), Is.EqualTo(i));
  }
}
