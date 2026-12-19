using System.Diagnostics;
using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// The machine passes on a long chain of IFs, the shape <c>IF x = 1 ... IF x = 3000</c> leaves after
/// selection: each asked a reachability or dominance question once per block by walking the whole
/// function. The faster forms must answer exactly as before - the equivalence test pins that, the
/// timed ones that the walk per block does not come back.
/// </summary>
[TestFixture]
public sealed class MachineCompileTimeScalingTests {

  private static readonly MReg _x = MReg.Virtual(0);

  private static MInstr Jump(string target) => new(MOpcode.Jmp, [new MOperand.LabelRef(target)], MInstrEffect.None);

  /// <summary><paramref name="count"/> compare blocks, each branching to a THEN block and on to the next.</summary>
  private static X86MachineFunction IfChain(int count) {
    var function = new X86MachineFunction("main") { VirtualRegisterCount = 1 };
    for (var i = 0; i < count; ++i) {
      var test = new MBlock($"if{i}");
      var next = i + 1 < count ? $"if{i + 1}" : "exit";
      test.Instructions.AddRange([
        new MInstr(MOpcode.Cmp, [new MOperand.Register(_x), new MOperand.Immediate(i)],
          new MInstrEffect([], [0], false, true, false, false)),
        new MInstr(MOpcode.Jcc, [new MOperand.LabelRef($"then{i}")],
          new MInstrEffect([], [], true, false, false, false), Condition.Equal),
        Jump(next)]);
      test.Successors.AddRange([$"then{i}", next]);
      var then = new MBlock($"then{i}");
      then.Instructions.AddRange([
        new MInstr(MOpcode.Add, [new MOperand.Register(_x), new MOperand.Immediate(1)],
          new MInstrEffect([0], [0], false, true, false, false)),
        Jump(next)]);
      then.Successors.Add(next);
      function.Blocks.AddRange([test, then]);
    }
    var exit = new MBlock("exit");
    exit.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.Add(exit);
    return function;
  }

  private static void Within(TimeSpan budget, Action action, string what) {
    var watch = Stopwatch.StartNew();
    action();
    Assert.That(watch.Elapsed, Is.LessThan(budget), what);
  }

  /// <summary>The dominator sets the x87 flow graph used to keep, as the reference for its tree.</summary>
  private static Dictionary<MBlock, HashSet<MBlock>> DominatorSets(MBlock entry, HashSet<MBlock> reachable,
      IReadOnlyDictionary<MBlock, List<MBlock>> predecessors) {
    var result = new Dictionary<MBlock, HashSet<MBlock>>();
    foreach (var block in reachable)
      result[block] = ReferenceEquals(block, entry) ? [entry] : new HashSet<MBlock>(reachable);
    for (var changed = true; changed;) {
      changed = false;
      foreach (var block in reachable) {
        var incoming = predecessors[block].Where(reachable.Contains).ToList();
        if (ReferenceEquals(block, entry) || incoming.Count == 0)
          continue;
        var next = new HashSet<MBlock>(result[incoming[0]]);
        foreach (var predecessor in incoming.Skip(1))
          next.IntersectWith(result[predecessor]);
        next.Add(block);
        if (!result[block].SetEquals(next)) {
          result[block] = next;
          changed = true;
        }
      }
    }
    return result;
  }

  [Test]
  public void X87FlowGraph_GivenRandomGraphs_ThenDominatesAsTheDominatorSetsSay() {
    var random = new Random(87);
    for (var round = 0; round < 300; ++round) {
      var function = new X86MachineFunction("g");
      var blocks = Enumerable.Range(0, 2 + random.Next(12)).Select(i => new MBlock($"b{i}")).ToList();
      foreach (var block in blocks)
        for (var edges = random.Next(3); edges > 0; --edges)
          block.Successors.Add(blocks[random.Next(blocks.Count)].Label);
      function.Blocks.AddRange(blocks);

      var graph = X87StackOptimizer.FlowGraph.Build(function);
      var sets = DominatorSets(blocks[0], graph.Reachable, graph.Predecessors);
      foreach (var dominator in blocks)
        foreach (var block in blocks)
          Assert.That(graph.Dominates(dominator, block),
            Is.EqualTo(sets.TryGetValue(block, out var set) && set.Contains(dominator)),
            $"round {round}: {dominator.Label} dominates {block.Label}");
    }
  }

  [Test, Category("Performance")]
  public void X87FlowGraph_GivenALongIfChain_ThenNoDominatorSetPerBlock() {
    var function = IfChain(8000);
    Within(TimeSpan.FromSeconds(20), () => X87StackOptimizer.FlowGraph.Build(function), "x87 flow graph of 8000 IFs");
  }

  [Test, Category("Performance")]
  public void MachineLoopRotation_GivenALongIfChain_ThenNoWalkPerCompare() {
    var function = IfChain(20000);
    Within(TimeSpan.FromSeconds(20), () => MachineLoopRotation.Run(function), "loop rotation on 20000 IFs");
  }

  [Test, Category("Performance")]
  public void HotPathBlockChaining_GivenALongIfChain_ThenNoWalkPerBranchEdge() {
    var function = IfChain(20000);
    Within(TimeSpan.FromSeconds(20), () => HotPathBlockChaining.Run(function), "block chaining on 20000 IFs");
  }
}
