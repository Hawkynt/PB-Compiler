using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>Dominator tree and dominance frontiers over the IR CFG.</summary>
[TestFixture]
public sealed class IrDominatorsTests {

  /// <summary>entry -> {a, b} -> merge (a classic diamond).</summary>
  private static (IrFunction Fn, IrBasicBlock Entry, IrBasicBlock A, IrBasicBlock B, IrBasicBlock Merge) Diamond() {
    var fn = new IrFunction("d", IrType.Void);
    var entry = fn.CreateBlock("entry");
    var a = fn.CreateBlock("a");
    var b = fn.CreateBlock("b");
    var merge = fn.CreateBlock("merge");
    new IrBuilder(entry).CondBr(IrBuilder.ConstBool(true), a, b);
    new IrBuilder(a).Br(merge);
    new IrBuilder(b).Br(merge);
    new IrBuilder(merge).Ret();
    return (fn, entry, a, b, merge);
  }

  /// <summary>
  /// A module body of thousands of single-line IFs is a chain of diamonds. Dominators used to ask every
  /// block for its predecessors, which scans the whole function each time, so they were quadratic in the
  /// block count and the unoptimized build of a thousand such lines took minutes.
  /// </summary>
  [Test]
  [Category("Performance")]
  public void Build_OverThousandsOfDiamondsInARow_IsLinearEnoughToFinishInSeconds() {
    const int diamonds = 4000;
    var fn = new IrFunction("chain", IrType.Void);
    var head = fn.CreateBlock("entry");
    var heads = new List<IrBasicBlock> { head };
    for (var i = 0; i < diamonds; ++i) {
      var a = fn.CreateBlock($"a{i}");
      var b = fn.CreateBlock($"b{i}");
      var merge = fn.CreateBlock($"m{i}");
      new IrBuilder(head).CondBr(IrBuilder.ConstBool(true), a, b);
      new IrBuilder(a).Br(merge);
      new IrBuilder(b).Br(merge);
      heads.Add(head = merge);
    }
    new IrBuilder(head).Ret();

    var clock = System.Diagnostics.Stopwatch.StartNew();
    var dom = IrDominators.Build(fn)!;
    clock.Stop();

    Assert.Multiple(() => {
      for (var i = 1; i < heads.Count; ++i)
        Assert.That(dom.ImmediateDominatorOf(heads[i]), Is.SameAs(heads[i - 1]));
      Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)), $"{diamonds * 3 + 1} blocks");
    });
  }

  [Test]
  public void Idom_OverDiamond_AllArmsDominatedByEntry() {
    var (fn, entry, a, b, merge) = Diamond();
    var dom = IrDominators.Build(fn)!;

    Assert.That(dom.ImmediateDominatorOf(a), Is.SameAs(entry));
    Assert.That(dom.ImmediateDominatorOf(b), Is.SameAs(entry));
    Assert.That(dom.ImmediateDominatorOf(merge), Is.SameAs(entry));
    Assert.That(dom.ImmediateDominatorOf(entry), Is.SameAs(entry));
  }

  [Test]
  public void Dominates_OverDiamond_ReflectsReachabilityThroughChokePoints() {
    var (fn, entry, a, _, merge) = Diamond();
    var dom = IrDominators.Build(fn)!;

    Assert.That(dom.Dominates(entry, merge), Is.True);
    Assert.That(dom.Dominates(entry, a), Is.True);
    Assert.That(dom.Dominates(a, merge), Is.False);    // the b arm bypasses a
    Assert.That(dom.Dominates(a, a), Is.True);         // a block dominates itself
  }

  [Test]
  public void Frontier_OverDiamond_IsTheMergeForBothArms() {
    var (fn, _, a, b, merge) = Diamond();
    var dom = IrDominators.Build(fn)!;

    Assert.That(dom.FrontierOf(a), Is.EquivalentTo(new[] { merge }));
    Assert.That(dom.FrontierOf(b), Is.EquivalentTo(new[] { merge }));
    Assert.That(dom.FrontierOf(merge), Is.Empty);
  }

  [Test]
  public void Frontier_OverLoop_HeaderIsItsOwnFrontier() {
    // entry -> header -> body -> header (back-edge) ; header -> exit
    var fn = new IrFunction("loop", IrType.Void);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    new IrBuilder(entry).Br(header);
    new IrBuilder(header).CondBr(IrBuilder.ConstBool(true), body, exit);
    new IrBuilder(body).Br(header);
    new IrBuilder(exit).Ret();
    var dom = IrDominators.Build(fn)!;

    Assert.That(dom.FrontierOf(body), Is.EquivalentTo(new[] { header }));
    Assert.That(dom.ImmediateDominatorOf(body), Is.SameAs(header));
    Assert.That(dom.ImmediateDominatorOf(exit), Is.SameAs(header));
  }

  [Test]
  public void Frontier_GivenTheCfgEditedAfterTheBuild_ThenStillDescribesTheBuiltCfg() {
    var (fn, _, a, b, merge) = Diamond();
    var dom = IrDominators.Build(fn)!;

    ((IrBr)a.Terminator!).Target = b;              // a -> b: merge loses a predecessor

    Assert.That(dom.FrontierOf(a), Is.EquivalentTo(new[] { merge }));
    Assert.That(dom.FrontierOf(b), Is.EquivalentTo(new[] { merge }));
  }

  /// <summary>Dominance as defined: <paramref name="a"/> lies on <paramref name="b"/>'s immediate-dominator chain.</summary>
  private static bool OnIdomChain(IrDominators dom, IrBasicBlock a, IrBasicBlock b) {
    if (!dom.IsReachable(b))
      return false;
    for (var cur = b; ; cur = dom.ImmediateDominatorOf(cur)!) {
      if (ReferenceEquals(cur, a))
        return true;
      if (ReferenceEquals(cur, dom.ImmediateDominatorOf(cur)))
        return false;
    }
  }

  [Test]
  public void Dominates_GivenRandomCfgs_ThenAgreesWithTheIdomChain() {
    var random = new Random(903);
    for (var round = 0; round < 60; ++round) {
      var fn = new IrFunction("r", IrType.Void);
      var blocks = Enumerable.Range(0, 3 + random.Next(14)).Select(i => fn.CreateBlock($"b{i}")).ToList();
      IrBasicBlock Any() => blocks[random.Next(blocks.Count)];
      foreach (var block in blocks)
        switch (random.Next(4)) {
          case 0: new IrBuilder(block).Br(Any()); break;
          case 1: new IrBuilder(block).Ret(); break;
          default: new IrBuilder(block).CondBr(IrBuilder.ConstBool(true), Any(), Any()); break;
        }
      var dom = IrDominators.Build(fn)!;

      foreach (var a in blocks)
        foreach (var b in blocks)
          Assert.That(dom.Dominates(a, b), Is.EqualTo(OnIdomChain(dom, a, b)), $"round {round}: {a} dom {b}");
    }
  }
}
