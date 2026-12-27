using System.Diagnostics;
using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// One spiller round used to cost a walk of the whole function per candidate value - the spill test asked
/// every instruction about every value it considered - and a walk of every clobber per live range, and it
/// measured liveness again for each of the copies one round looks at (#970). A long procedure takes about
/// one round per value, so the rounds together were cubic. The verdicts now come from one walk, the
/// crossings from two binary searches, and an unchanged function's liveness from the last measurement.
/// Each must answer exactly what it replaced; the old forms are kept below as the reference.
/// </summary>
[TestFixture]
public sealed class SpillerRoundsTests {

  private static readonly MOpcode[] _opcodes = [
    MOpcode.Mov, MOpcode.Add, MOpcode.Cmp, MOpcode.Push, MOpcode.Cmovcc, MOpcode.Imul, MOpcode.Movzx,
    MOpcode.Idiv, MOpcode.Shl, MOpcode.Sar, MOpcode.Lea, MOpcode.Xchg, MOpcode.Call,
  ];

  private static MOperand RandomOperand(Random random, int registers) => random.Next(12) switch {
    < 6 => new MOperand.Register(MReg.Virtual(random.Next(registers), random.Next(4) == 0 ? MRegSize.Byte : MRegSize.Word)),
    6 => new MOperand.Immediate(random.Next(100)),
    7 => new MOperand.StackSlot(0, MRegSize.Word),
    8 => new MOperand.Memory(MReg.Virtual(random.Next(registers)), null, 1, 0, MRegSize.Word),
    9 => new MOperand.Memory(null, MReg.Virtual(random.Next(registers)), 2, 4, MRegSize.Word),
    10 => new MOperand.Memory(null, null, 1, 8, MRegSize.Word, MReg.Virtual(random.Next(registers))),
    _ => new MOperand.ParamCell(0, 0),
  };

  /// <summary>A random instruction: any opcode the spill test distinguishes, one to three operands of every kind, a clobber now and then.</summary>
  private static MInstr RandomInstruction(Random random, int registers) {
    var operands = Enumerable.Range(0, 1 + random.Next(3)).Select(_ => RandomOperand(random, registers)).ToArray();
    var written = random.Next(3) == 0 ? (IReadOnlyList<int>)[] : [0];
    var read = Enumerable.Range(0, operands.Length).Where(i => i > 0 || random.Next(2) == 0).ToArray();
    IReadOnlyList<Reg>? clobbers = random.Next(8) == 0 ? [Reg.AX, Reg.CX, Reg.DX] : null;
    return new(_opcodes[random.Next(_opcodes.Length)], operands,
      new MInstrEffect(written, read, false, random.Next(2) == 0, false, false), null, clobbers);
  }

  private static X86MachineFunction RandomFunction(Random random) {
    var registers = 2 + random.Next(10);
    var function = new X86MachineFunction("r") { VirtualRegisterCount = registers };
    function.StackSlots.Add(2);
    var blocks = Enumerable.Range(0, 1 + random.Next(4)).Select(i => new MBlock($"b{i}")).ToList();
    foreach (var block in blocks) {
      for (var count = random.Next(12); count > 0; --count)
        block.Instructions.Add(RandomInstruction(random, registers));
      for (var edges = random.Next(3); edges > 0; --edges)
        block.Successors.Add(blocks[random.Next(blocks.Count)].Label);
    }
    blocks[^1].Instructions.Add(new(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.AddRange(blocks);
    return function;
  }

  [Test]
  public void SpillVerdicts_GivenRandomFunctions_ThenAnswerWhatTheWalkPerValueAnswered() {
    var random = new Random(970);
    for (var round = 0; round < 3000; ++round) {
      var function = RandomFunction(random);
      var verdicts = Spiller.SpillVerdicts.Of(function);
      for (var value = 0; value < function.VirtualRegisterCount + 1; ++value)
        foreach (var isArgument in new[] { false, true })
          Assert.That(verdicts.CanSpill(value, isArgument), Is.EqualTo(Reference.CanSpill(function, value, isArgument)),
            $"round {round}, v{value}, argument {isArgument}\n" + string.Join("\n", function.AllInstructions));
    }
  }

  [Test]
  public void SpillVerdicts_GivenAValueNamedTwiceInOneInstruction_ThenItStaysInARegister() {
    var function = new X86MachineFunction("twice") { VirtualRegisterCount = 1 };
    var block = new MBlock("entry");
    block.Instructions.Add(new(MOpcode.Add, [new MOperand.Register(MReg.Virtual(0)), new MOperand.Register(MReg.Virtual(0))],
      new MInstrEffect([0], [0, 1], false, true, false, false)));
    function.Blocks.Add(block);
    Assert.That(Spiller.SpillVerdicts.Of(function).CanSpill(0, isArgument: false), Is.False);
  }

  [Test]
  public void SpillVerdicts_GivenAParameterWrittenInPlace_ThenOnlyTheParameterIsRefused() {
    var function = new X86MachineFunction("written") { VirtualRegisterCount = 1 };
    var block = new MBlock("entry");
    block.Instructions.Add(new(MOpcode.Mov, [new MOperand.Register(MReg.Virtual(0)), new MOperand.Immediate(1)],
      new MInstrEffect([0], [], false, false, false, false)));
    function.Blocks.Add(block);
    var verdicts = Spiller.SpillVerdicts.Of(function);
    Assert.That((verdicts.CanSpill(0, isArgument: false), verdicts.CanSpill(0, isArgument: true)), Is.EqualTo((true, false)));
  }

  [Test]
  public void CrossingsOf_GivenEveryIntervalAroundTheClobbers_ThenCountsThoseStrictlyInside() {
    var random = new Random(970);
    for (var round = 0; round < 2000; ++round) {
      var clobbers = Enumerable.Range(0, 30).Where(_ => random.Next(3) == 0).ToList();
      var start = random.Next(-2, 32);
      var interval = new LivenessAnalysis.LiveInterval(0, start, start + random.Next(-2, 12));
      Assert.That(Spiller.CrossingsOf(clobbers, interval),
        Is.EqualTo(clobbers.Count(at => interval.Start < at && at < interval.End)), $"{interval} over {string.Join(",", clobbers)}");
    }
  }

  [TestCase(4, 6, 1)]   // the clobber at 5 lies inside
  [TestCase(5, 6, 0)]   // an interval's ends never count
  [TestCase(4, 5, 0)]
  [TestCase(5, 5, 0)]
  [TestCase(6, 4, 0)]   // empty
  [TestCase(3, 10, 2)]
  [TestCase(5, 9, 0)]
  [TestCase(6, 10, 1)]
  public void CrossingsOf_GivenTheBoundariesOfTheClobbers_ThenCountsOnlyThoseStrictlyInside(int start, int end, int expected)
    => Assert.That(Spiller.CrossingsOf([5, 9], new(0, start, end)), Is.EqualTo(expected));

  [Test]
  public void Analyze_GivenAnUnchangedCopy_ThenAnswersTheLastMeasurement() {
    var function = RandomFunction(new Random(1));
    var first = LivenessAnalysis.Analyze(function);
    Assert.That(LivenessAnalysis.Analyze(function.Clone()), Is.SameAs(first));
  }

  /// <summary>Every way a spiller move changes a function must be seen: the answer equals that of an identical function built afresh.</summary>
  [Test]
  public void Analyze_GivenAChangedFunction_ThenMeasuresAgain() {
    var random = new Random(970);
    for (var round = 0; round < 2000; ++round) {
      var function = RandomFunction(random);
      LivenessAnalysis.Analyze(function);
      var block = function.Blocks[random.Next(function.Blocks.Count)];
      switch (block.Instructions.Count == 0 ? 0 : random.Next(5)) {
        case 0:
          block.Instructions.Insert(random.Next(block.Instructions.Count + 1), RandomInstruction(random, function.VirtualRegisterCount));
          break;
        case 1:
          block.Instructions[random.Next(block.Instructions.Count)] = RandomInstruction(random, function.VirtualRegisterCount);
          break;
        case 2:
          block.Instructions.RemoveAt(random.Next(block.Instructions.Count));
          break;
        case 3:
          block.Successors.Add(function.Blocks[random.Next(function.Blocks.Count)].Label);
          break;
        default:
          function.Blocks.Add(new MBlock("extra") { Instructions = { RandomInstruction(random, function.VirtualRegisterCount) } });
          break;
      }
      Assert.That(Describe(LivenessAnalysis.Analyze(function)), Is.EqualTo(Describe(LivenessAnalysis.Analyze(Rebuilt(function)))), $"round {round}");
    }
  }

  [Test]
  public void Analyze_GivenAnInstructionReplacedByAnEqualOne_ThenTheAnswerIsTheSame() {
    var function = RandomFunction(new Random(2));
    var first = Describe(LivenessAnalysis.Analyze(function));
    Assert.That(Describe(LivenessAnalysis.Analyze(Rebuilt(function))), Is.EqualTo(first));
  }

  private static X86MachineFunction Rebuilt(X86MachineFunction function) {
    var copy = new X86MachineFunction(function.Name) { VirtualRegisterCount = function.VirtualRegisterCount };
    foreach (var block in function.Blocks) {
      var rebuilt = new MBlock(block.Label);
      rebuilt.Instructions.AddRange(block.Instructions.Select(i => new MInstr(i.Opcode, [.. i.Operands], i.Effect, i.Condition, i.Clobbers)));
      rebuilt.Successors.AddRange(block.Successors);
      copy.Blocks.Add(rebuilt);
    }
    return copy;
  }

  private static string Describe(LivenessAnalysis.Liveness liveness)
    => string.Join(" ", liveness.Intervals) + " | "
       + string.Join(";", liveness.LiveAt.Select(set => string.Join(",", set.Order()))) + " | "
       + string.Join(";", liveness.LiveAfter.Select(set => string.Join(",", set.Order())));

  /// <summary>
  /// Many parameters that cannot move to their cells - the body writes each one - in front of values
  /// that can, with a call after each: parameters are offered first, so every spill used to ask each
  /// refused one about the whole function before reaching a value it could move, and every progress
  /// measure walked every call per live range.
  /// </summary>
  private static X86MachineFunction RefusedValuesFirst(int refused, int spillable) {
    var function = new X86MachineFunction("pressure") { VirtualRegisterCount = refused + spillable };
    var block = new MBlock("entry");
    for (var v = 0; v < refused + spillable; ++v) {
      if (v < refused)
        function.ArgumentLoads.Add((v, v, 0));
      block.Instructions.Add(new(MOpcode.Mov, [new MOperand.Register(MReg.Virtual(v)), new MOperand.Immediate(v)],
        new MInstrEffect([0], [], false, false, false, false)));
      block.Instructions.Add(new(MOpcode.Call, [new MOperand.LabelRef("f")], MInstrEffect.None, null, [Reg.AX, Reg.CX, Reg.DX]));
      block.Instructions.Add(new(MOpcode.Push, [new MOperand.Register(MReg.Virtual(v))],
        new MInstrEffect([], [0], false, false, false, true)));
    }
    block.Instructions.Add(new(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.Add(block);
    return function;
  }

  [Test]
  public void SpillOne_GivenRefusedValuesFirst_ThenSpillsEachOfTheOthers() {
    var function = RefusedValuesFirst(20, 5);
    var spilled = 0;
    while (Spiller.SpillOne(function))
      ++spilled;
    Assert.That(spilled, Is.EqualTo(5));
    Assert.That(function.StackSlots, Has.Count.EqualTo(5));
  }

  [Test, Category("Performance")]
  public void SpillRounds_GivenTwoThousandRefusedValues_ThenNoWalkPerCandidate() {
    var function = RefusedValuesFirst(2000, 300);
    var watch = Stopwatch.StartNew();
    var spilled = 0;
    while (Spiller.SpillOne(function)) {
      Spiller.Progress.Of(function);
      ++spilled;
    }
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "300 spiller rounds over 2300 values");
    Assert.That(spilled, Is.EqualTo(300));
  }

  /// <summary>The spill test as it was before #970: a walk of the whole function per value asked about.</summary>
  private static class Reference {
    private static readonly HashSet<MOpcode> _memoryCapable = [
      MOpcode.Mov, MOpcode.Add, MOpcode.Sub, MOpcode.And, MOpcode.Or, MOpcode.Xor,
      MOpcode.Adc, MOpcode.Sbb, MOpcode.Cmp,
    ];

    internal static bool CanSpill(X86MachineFunction function, int virtualId, bool isArgument) {
      foreach (var instr in function.AllInstructions) {
        foreach (var operand in instr.Operands)
          if (operand is MOperand.Memory mem
              && ((mem.Base is { IsVirtual: true } b && b.VirtualId == virtualId)
                  || (mem.Index is { IsVirtual: true } x && x.VirtualId == virtualId)
                  || (mem.Segment is { IsVirtual: true } s && s.VirtualId == virtualId)))
            return false;

        var positions = Positions(instr, virtualId);
        if (positions.Count == 0)
          continue;
        if (positions.Count > 1)
          return false;

        if (isArgument && LivenessAnalysis.RegistersOf(instr).Writes.Contains(virtualId))
          return false;

        var at = positions[0];
        var legal = instr.Opcode switch {
          var op when _memoryCapable.Contains(op) => true,
          MOpcode.Push => at == 0,
          MOpcode.Cmovcc => at == 1,
          MOpcode.Imul => at == 1,
          MOpcode.Movzx or MOpcode.Movsx => at == 1,
          MOpcode.Idiv => at == 0,
          MOpcode.Shl or MOpcode.Shr or MOpcode.Sar => at == 0,
          _ => false,
        };
        if (!legal || instr.Operands.Where((o, i) => i != at).Any(o => o.IsMemoryAccess()))
          return false;
      }
      return true;
    }

    private static List<int> Positions(MInstr instr, int virtualId) {
      var positions = new List<int>();
      for (var i = 0; i < instr.Operands.Count; ++i)
        if (instr.Operands[i] is MOperand.Register { Reg: { IsVirtual: true } r } && r.VirtualId == virtualId)
          positions.Add(i);
      return positions;
    }
  }
}
