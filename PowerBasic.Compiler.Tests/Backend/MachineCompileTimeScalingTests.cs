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
