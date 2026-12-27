using System.Diagnostics;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// The copy coalescer measured liveness again after every merge and walked the whole function per
/// candidate pair, which made one long procedure cubic (#922). The incremental form must merge exactly
/// the pairs the measurement per merge merged - the equivalence test runs both on random functions -
/// and the timed one pins that a procedure of thousands of statements no longer takes minutes.
/// </summary>
[TestFixture]
public sealed class CopyCoalescerTests {

  private static MInstr Copy(int destination, int source, MRegSize size = MRegSize.Word, MRegSize? sourceSize = null)
    => new(MOpcode.Mov, [new MOperand.Register(MReg.Virtual(destination, size)), new MOperand.Register(MReg.Virtual(source, sourceSize ?? size))],
      new MInstrEffect([0], [1], false, false, false, false));

  private static MInstr Load(int destination, long value)
    => new(MOpcode.Mov, [new MOperand.Register(MReg.Virtual(destination)), new MOperand.Immediate(value)],
      new MInstrEffect([0], [], false, false, false, false));

  private static MInstr Add(int destination, int source)
    => new(MOpcode.Add, [new MOperand.Register(MReg.Virtual(destination)), new MOperand.Register(MReg.Virtual(source))],
      new MInstrEffect([0], [0, 1], false, true, false, false));

  private static MInstr Store(int source)
    => new(MOpcode.Mov, [new MOperand.StackSlot(0, MRegSize.Word), new MOperand.Register(MReg.Virtual(source))],
      new MInstrEffect([], [1], false, false, false, true));

  private static MInstr StoreThrough(int address, int source)
    => new(MOpcode.Mov, [new MOperand.Memory(MReg.Virtual(address), null, 1, 0, MRegSize.Word), new MOperand.Register(MReg.Virtual(source))],
      new MInstrEffect([], [0, 1], false, false, false, true));

  private static MInstr Asm(int named)
    => new(MOpcode.InlineAsm, [new MOperand.Register(MReg.Virtual(named))], MInstrEffect.None);

  private static MInstr Ret() => new(MOpcode.Ret, [], MInstrEffect.None);

  /// <summary>A random function over a few registers: copies, loads, adds, stores, now and then an asm block, branches back and forth.</summary>
  private static X86MachineFunction RandomFunction(Random random) {
    const int registers = 8;
    var function = new X86MachineFunction("r") { VirtualRegisterCount = registers };
    function.StackSlots.Add(2);
    var blocks = Enumerable.Range(0, 1 + random.Next(5)).Select(i => new MBlock($"b{i}")).ToList();
    foreach (var block in blocks) {
      for (var count = 2 + random.Next(14); count > 0; --count) {
        int R() => random.Next(registers);
        block.Instructions.Add(random.Next(20) switch {
          < 9 => Copy(R(), R()),
          9 => Copy(R(), R(), MRegSize.Byte, random.Next(2) == 0 ? MRegSize.Word : MRegSize.Byte),
          < 13 => Load(R(), random.Next(100)),
          < 16 => Add(R(), R()),
          < 18 => Store(R()),
          18 => StoreThrough(R(), R()),
          _ => random.Next(4) == 0 ? Asm(R()) : Store(R()),
        });
      }
      for (var edges = random.Next(3); edges > 0; --edges)
        block.Successors.Add(blocks[random.Next(blocks.Count)].Label);
    }
    blocks[^1].Instructions.Add(Ret());
    if (random.Next(3) == 0)
      function.ArgumentLoads.Add((random.Next(registers), 0, 0));
    for (var moved = random.Next(3); moved > 0; --moved)
      function.MovedValues.Add(random.Next(registers));
    function.Blocks.AddRange(blocks);
    return function;
  }

  private static string Shape(X86MachineFunction function)
    => string.Join("\n", function.Blocks.Select(block => block.Label + ": " + string.Join("; ", block.Instructions)))
       + " moved " + string.Join(",", function.MovedValues.Order());

  [Test]
  public void Run_GivenRandomFunctions_ThenMergesWhatAMeasurementPerMergeMerged() {
    var random = new Random(922);
    var merged = 0;
    for (var round = 0; round < 3000; ++round) {
      var function = RandomFunction(random);
      var expected = function.Clone();
      var original = Shape(function);
      var removedExpected = Reference.Run(expected);
      var removed = CopyCoalescer.Run(function);
      Assert.That(Shape(function), Is.EqualTo(Shape(expected)), $"round {round}\n{original}\nexpected\n{Shape(expected)}\nactual\n{Shape(function)}\n");
      Assert.That(removed, Is.EqualTo(removedExpected), $"round {round}");
      merged += removed;
    }
    Assert.That(merged, Is.GreaterThan(1000), "precondition: the functions give the coalescer work");
  }

  /// <summary>
  /// After <c>c := a</c> was refused, merging <c>a</c> into <c>b</c> makes it mergeable: a scan that went
  /// on past the merge would miss it, the one a fresh measurement starts reaches it first.
  /// </summary>
  [Test]
  public void Run_GivenACopyThatAMergeLaterAllows_ThenItIsMergedAsWell() {
    var function = new X86MachineFunction("f") { VirtualRegisterCount = 4 };
    function.StackSlots.Add(2);
    var block = new MBlock("entry");
    block.Instructions.AddRange([Load(0, 1), Copy(2, 0), Copy(1, 0), Load(0, 2), Store(1), Store(2), Store(0), Ret()]);
    function.Blocks.Add(block);
    var expected = function.Clone();
    Assert.That(CopyCoalescer.Run(function), Is.EqualTo(Reference.Run(expected)));
    Assert.That(Shape(function), Is.EqualTo(Shape(expected)));
  }

  /// <summary>
  /// <c>s = s + a * k - j</c> a few thousand times, as selection leaves it: a two-address copy in front of
  /// every ADD and a copy back into the variable after it.
  /// </summary>
  private static X86MachineFunction LongProcedure(int statements) {
    var function = new X86MachineFunction("long") { VirtualRegisterCount = 2 + 2 * statements };
    function.StackSlots.Add(2);
    var block = new MBlock("entry");
    block.Instructions.AddRange([Load(0, 0), Load(1, 3)]);
    for (var i = 0; i < statements; ++i) {
      var (t, u) = (2 + 2 * i, 3 + 2 * i);
      block.Instructions.AddRange([Copy(t, 0), Add(t, 1), Load(u, i), Add(t, u), Copy(0, t)]);
    }
    block.Instructions.AddRange([Store(0), Ret()]);
    function.Blocks.Add(block);
    return function;
  }

  [Test]
  public void Run_GivenALongProcedure_ThenEveryCopyOfTheChainGoes() {
    var function = LongProcedure(300);
    var expected = function.Clone();
    Assert.That(CopyCoalescer.Run(function), Is.EqualTo(600).And.EqualTo(Reference.Run(expected)));
    Assert.That(Shape(function), Is.EqualTo(Shape(expected)));
  }

  [Test, Category("Performance")]
  public void Run_GivenAProcedureOfFiveThousandStatements_ThenNoMeasurementPerMerge() {
    var function = LongProcedure(5000);
    var watch = Stopwatch.StartNew();
    var removed = CopyCoalescer.Run(function);
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "coalescing 5000 statements");
    Assert.That(removed, Is.EqualTo(10000));
  }

  /// <summary>The coalescer as it was before #922: one merge per measurement, a walk of the function per pair.</summary>
  private static class Reference {

    internal static int Run(X86MachineFunction function) {
      var removed = 0;
      // one merge invalidates every liveness fact, so each round re-measures; the bound is the number of
      // copies, since each round removes at least one
      for (var again = true; again;) {
        again = false;
        var pinned = ArgumentRegisters(function);
        var liveness = LivenessAnalysis.Analyze(function);
        foreach (var (_, instr) in Numbered(function)) {
          if (!IsPlainCopy(instr, out var destination, out var source))
            continue;
          if (destination.VirtualId == source.VirtualId
              || pinned.Contains(destination.VirtualId) || pinned.Contains(source.VirtualId))
            continue;
          if (!CanMerge(function, liveness, destination.VirtualId, source.VirtualId))
            continue;
          removed += Merge(function, destination.VirtualId, source.VirtualId);
          again = true;
          break;
        }
      }
      return removed;
    }

    private static bool IsPlainCopy(MInstr instr, out MReg destination, out MReg source) {
      destination = default;
      source = default;
      if (instr.Opcode != MOpcode.Mov || instr.Clobbers.Count > 0)
        return false;
      if (instr.Operands is not [MOperand.Register { Reg: { IsVirtual: true } d }, MOperand.Register { Reg: { IsVirtual: true } s }])
        return false;
      // the descriptor has to say what the shape implies - a hand-built MOV whose effect claims
      // something else is not a copy, and reading it as one would rewrite the wrong register
      if (instr.Effect.WrittenRegs is not [0] || instr.Effect.ReadRegs is not [1])
        return false;
      if (d.Size != s.Size)
        return false;
      (destination, source) = (d, s);
      return true;
    }

    private static HashSet<int> ArgumentRegisters(X86MachineFunction function) {
      var pinned = new HashSet<int>();
      foreach (var (virtualId, _, _) in function.ArgumentLoads)
        pinned.Add(virtualId);
      return pinned;
    }

    private static bool CanMerge(X86MachineFunction function, LivenessAnalysis.Liveness liveness, int a, int b) {
      var after = liveness.LiveAfter;
      foreach (var (index, instr) in Numbered(function)) {
        // an inline-asm block's operands ARE its BASIC names' machine locations, so two names sharing a
        // register would resolve to one place; and it declares no def/use the rule could read anyway
        if (instr.Opcode == MOpcode.InlineAsm && Mentions(instr, a, b))
          return false;
        if (IsCopyBetween(instr, a, b))
          continue;
        var (_, writes) = LivenessAnalysis.RegistersOf(instr);
        if (index >= after.Count)
          continue;
        foreach (var written in writes)
          if ((written == a && after[index].Contains(b)) || (written == b && after[index].Contains(a)))
            return false;
      }
      return true;
    }

    private static bool IsCopyBetween(MInstr instr, int a, int b)
      => IsPlainCopy(instr, out var destination, out var source)
         && ((destination.VirtualId == a && source.VirtualId == b)
             || (destination.VirtualId == b && source.VirtualId == a));

    private static bool Mentions(MInstr instr, int a, int b) {
      foreach (var operand in instr.Operands)
        switch (operand) {
          case MOperand.Register { Reg: { IsVirtual: true, VirtualId: var v } } when v == a || v == b:
            return true;
          case MOperand.Memory memory when Names(memory.Base, a, b) || Names(memory.Index, a, b) || Names(memory.Segment, a, b):
            return true;
        }
      return false;
    }

    private static bool Names(MReg? register, int a, int b)
      => register is { IsVirtual: true, VirtualId: var v } && (v == a || v == b);

    private static int Merge(X86MachineFunction function, int from, int to) {
      var removed = 0;
      foreach (var block in function.Blocks) {
        for (var i = block.Instructions.Count - 1; i >= 0; --i) {
          var rewritten = Rewrite(block.Instructions[i], from, to);
          if (IsPlainCopy(rewritten, out var destination, out var source)
              && destination.VirtualId == source.VirtualId && destination.Size == source.Size) {
            block.Instructions.RemoveAt(i);
            ++removed;
            continue;
          }
          block.Instructions[i] = rewritten;
        }
      }
      // ArgumentLoads needs no rewriting: a value the prologue loads is never a merge candidate
      if (function.MovedValues.Remove(from))
        function.MovedValues.Add(to);
      return removed;
    }

    private static MInstr Rewrite(MInstr instr, int from, int to) {
      List<MOperand>? rewritten = null;
      for (var i = 0; i < instr.Operands.Count; ++i) {
        var replacement = RewriteOperand(instr.Operands[i], from, to);
        if (ReferenceEquals(replacement, instr.Operands[i]))
          continue;
        rewritten ??= [.. instr.Operands];
        rewritten[i] = replacement;
      }
      return rewritten is null ? instr
        : new(instr.Opcode, rewritten, instr.Effect, instr.Condition, instr.Clobbers);
    }

    private static MOperand RewriteOperand(MOperand operand, int from, int to) => operand switch {
      MOperand.Register register when register.Reg is { IsVirtual: true, VirtualId: var v } && v == from
        => register with { Reg = register.Reg with { VirtualId = to } },
      MOperand.Memory memory => memory with {
        Base = RewriteRegister(memory.Base, from, to),
        Index = RewriteRegister(memory.Index, from, to),
        Segment = RewriteRegister(memory.Segment, from, to),
      },
      _ => operand,
    };

    private static MReg? RewriteRegister(MReg? register, int from, int to)
      => register is { IsVirtual: true, VirtualId: var v } && v == from ? register.Value with { VirtualId = to } : register;

    private static IEnumerable<(int Index, MInstr Instr)> Numbered(X86MachineFunction function) {
      var index = 0;
      foreach (var block in function.Blocks)
        foreach (var instr in block.Instructions)
          yield return (index++, instr);
    }
  }
}
