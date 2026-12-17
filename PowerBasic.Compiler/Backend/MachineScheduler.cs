using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// Stage 6 of the x86-16 back end (docs/X86-BACKEND.md): instruction scheduling on the machine IR.
/// This is the payoff of the whole backend - run immediately before register allocation, the
/// dependency-driven list scheduler can interleave independent chains and cluster memory/ALU work,
/// the reordering the AX-centric byte-level scheduler could never reach. It reuses the shared
/// <see cref="InlineAsmScheduler.ScheduleByDependency"/> core,
/// reading each instruction's explicit def/use descriptor (registers - virtual or physical - plus
/// flags and memory) rather than re-deriving it from bytes. The block terminator stays pinned last.
/// </summary>
public static class MachineScheduler {

  /// <summary>
  /// How many values the register file can hold at once - <c>AX CX DX BX SI DI</c>, the pool
  /// <see cref="LinearScanAllocator"/> allocates from (BP/SP are the frame). Above this a block needs
  /// the spiller, and the spiller cannot always oblige, so it is the line the scheduler will not push
  /// a block across.
  /// </summary>
  private const int _registerFile = 6;

  /// <summary>Runs optimizer-gated combines for the conservative baseline target, then schedules.</summary>
  public static void Schedule(X86MachineFunction function) => Schedule(function, SelectionTarget.Baseline);

  /// <summary>Runs optimizer-gated target combines, then reorders non-terminators by their dependencies.</summary>
  public static void Schedule(X86MachineFunction function, SelectionTarget target) {
    if (MachineOptimizationState.IsMarked(function)) {
      // O0348/O0349 live here rather than in selection: only after all IR instructions have become
      // one machine stream can a private TBYTE spill/reload pair be recognized. Run before any
      // reordering so the x87 stack proof describes the selector's source-order expression tree.
      X87StackOptimizer.Run(function);
      MachineCombiner.Run(function, target);
      SuperoptimizedPeepholes.Run(function);
    }
    var independent = target.Optimize && target.OptimizeSpeed && MachineOptimizationState.IsMarked(function);
    var frameSlots = independent && HasBoundedFrame(function.StackSlots) ? function.StackSlots : null;
    var wordCells = independent ? target.IndependentWordCells : null;
    var cost = target is { Optimize: true, OptimizeSpeed: true, OptimizeSize: false }
      ? target.Cost ?? TargetCost.For(target.CpuLevel, true, false)
      : null;
    var intervals = target.Optimize && target.OptimizeSpeed && target.Cpu386OrLater
      ? LivenessAnalysis.Compute(function)
      : null;
    var offset = 0;
    foreach (var block in function.Blocks) {
      ScheduleBlock(block, frameSlots, wordCells, cost, intervals, offset);
      offset += block.Instructions.Count;
    }
  }

  private static void ScheduleBlock(MBlock block, IReadOnlyList<int>? frameSlots,
      IReadOnlyDictionary<string, int>? wordCells, TargetCost? cost,
      IReadOnlyList<LivenessAnalysis.LiveInterval>? intervals, int offset) {
    var instrs = block.Instructions;
    var n = instrs.Count;
    while (n > 0 && instrs[n - 1].IsTerminator)
      --n;                                       // keep trailing terminators where they are
    if (n < 3)
      return;

    var keys = new (HashSet<int> Reads, HashSet<int> Writes)[n];
    for (var i = 0; i < n; ++i)
      keys[i] = RegisterKeys(instrs[i]);
    var ordering = WithCopyPartners(instrs, keys, n);
    // Direct accesses implicitly read BP/SS or DS. Opaque assembly and explicit base
    // changes invalidate the corresponding storage identities for this block.
    var accesses = (frameSlots is not null || wordCells is not null) && !instrs.Any(ChangesMemoryBase)
      ? instrs.Take(n).Select(i => DirectAccess.TryOf(i, frameSlots, wordCells)).ToArray()
      : null;

    var order = cost is { Objective: CostObjective.Speed }
      ? InlineAsmScheduler.ScheduleByDependency(n,
        (a, b) => Conflicts(instrs[a], ordering[a], instrs[b], ordering[b],
          accesses?[a], accesses?[b]),
        i => GetScheduleCost(instrs[i], cost))
      : InlineAsmScheduler.ScheduleByDependency(n,
        (a, b) => Conflicts(instrs[a], ordering[a], instrs[b], ordering[b],
          accesses?[a], accesses?[b]),
        i => instrs[i].Effect.ReadsMemory || instrs[i].Effect.WritesMemory);
    if (order == null)
      return;
    if (intervals is null) {
      if (CostsRegisters(keys, order))
        return;
    } else {
      var mentions = keys.Select(key => key.Reads.Concat(key.Writes).Where(v => v >= 0).Distinct().ToArray()).ToArray();
      // Liveness marks entry arguments and other live-ins at the first instruction even if their
      // first actual use is later. A write-only definition there is the exception: it is not live in.
      var incoming = intervals.Where(v => v.End >= offset
          && (v.Start < offset || v.Start == offset
            && (!keys[0].Writes.Contains(v.VirtualId) || keys[0].Reads.Contains(v.VirtualId))))
        .Select(v => v.VirtualId).ToArray();
      var outgoing = intervals.Where(v => v.Start < offset + n && v.End >= offset + n)
        .Select(v => v.VirtualId).ToHashSet();
      var budget = Math.Max(_registerFile, MeasurePressure(mentions, incoming, outgoing, Enumerable.Range(0, n)));
      if (MeasurePressure(mentions, incoming, outgoing, order) > budget) {
        var pressure = new PressureTracker(mentions, incoming, outgoing);
        order = InlineAsmScheduler.ScheduleByDependency(n,
          (a, b) => Conflicts(instrs[a], ordering[a], instrs[b], ordering[b],
            accesses?[a], accesses?[b]),
          i => instrs[i].Effect.ReadsMemory || instrs[i].Effect.WritesMemory,
          i => Math.Max(0, pressure.At(i) - budget), pressure.Issue);
        if (order is null || MeasurePressure(mentions, incoming, outgoing, order) > budget)
          return;
      }
    }

    var scheduled = new List<MInstr>(instrs.Count);
    foreach (var idx in order)
      scheduled.Add(instrs[idx]);
    for (var i = n; i < instrs.Count; ++i)
      scheduled.Add(instrs[i]);
    instrs.Clear();
    instrs.AddRange(scheduled);
  }

  private static InstructionScheduleCost GetScheduleCost(MInstr instruction, TargetCost target) {
    var operation = instruction.Opcode switch {
      MOpcode.Lea => ScheduleOperation.Address,
      MOpcode.Imul => ScheduleOperation.Multiply,
      _ when UsesX87(instruction) => ScheduleOperation.X87,
      _ => ScheduleOperation.Integer,
    };
    return target.GetScheduleCost(operation, instruction.Effect.ReadsMemory, instruction.Effect.WritesMemory);
  }

  private static int MeasurePressure(int[][] mentions, int[] incoming, HashSet<int> outgoing,
      IEnumerable<int> order) {
    var tracker = new PressureTracker(mentions, incoming, outgoing);
    var peak = 0;
    foreach (var index in order) {
      peak = Math.Max(peak, tracker.At(index));
      tracker.Issue(index);
    }
    return peak;
  }

  /// <summary>Inclusive live hulls, as used by linear scan, across a scheduling window.</summary>
  private sealed class PressureTracker {
    private readonly int[][] _mentions;
    private readonly HashSet<int> _outgoing;
    private readonly HashSet<int> _live;
    private readonly Dictionary<int, int> _remaining = [];

    public PressureTracker(int[][] mentions, int[] incoming, HashSet<int> outgoing) {
      this._mentions = mentions;
      this._outgoing = outgoing;
      this._live = new(incoming);
      foreach (var values in mentions)
        foreach (var value in values)
          this._remaining[value] = this._remaining.GetValueOrDefault(value) + 1;
    }

    public int At(int index) {
      var count = this._live.Count;
      foreach (var value in this._mentions[index])
        if (!this._live.Contains(value))
          ++count;
      return count;
    }

    public void Issue(int index) {
      foreach (var value in this._mentions[index])
        if (--this._remaining[value] == 0 && !this._outgoing.Contains(value))
          this._live.Remove(value);
        else
          this._live.Add(value);
    }
  }

  /// <summary>
  /// The keys the dependency test orders by: each instruction's own, plus - for one that defines the
  /// source of a later <c>MOV d,s</c> between virtuals - a write of <c>d</c> as well. That copy is the
  /// allocator's to delete by giving <c>d</c> and <c>s</c> one register, which it can only do while
  /// <c>s</c> is born after <c>d</c>'s last read. A loop's stepped pointer is the case: hoisting
  /// <c>LEA s,[d+2]</c> above the <c>ADD acc,[d]</c> that reads the element cost a register and a MOV
  /// every iteration, and on this machine no reordering buys that back. The pressure estimate keeps
  /// the plain keys: the extra one is an ordering, not a value.
  /// </summary>
  private static (HashSet<int> Reads, HashSet<int> Writes)[] WithCopyPartners(
      List<MInstr> instrs, (HashSet<int> Reads, HashSet<int> Writes)[] keys, int n) {
    var ordering = keys;
    for (var copy = 0; copy < n; ++copy) {
      if (instrs[copy] is not {
            Opcode: MOpcode.Mov, Condition: null, Clobbers.Count: 0,
            Operands: [MOperand.Register { Reg: { IsVirtual: true } destination },
                       MOperand.Register { Reg: { IsVirtual: true } source }]
          } || destination.Equals(source))
        continue;
      var sourceKey = Key(source);
      for (var definition = copy - 1; definition >= 0; --definition) {
        if (!keys[definition].Writes.Contains(sourceKey))
          continue;
        if (ReferenceEquals(ordering, keys))
          ordering = [.. keys.Select(key => (new HashSet<int>(key.Reads), new HashSet<int>(key.Writes)))];
        ordering[definition].Writes.Add(Key(destination));
        break;
      }
    }
    return ordering;
  }

  /// <summary>
  /// Whether the proposed order would keep more values alive at once than the register file holds,
  /// having kept fewer in program order - in which case the block is left as the selector wrote it.
  ///
  /// <para>
  /// A list scheduler maximizes independence, and independence IS register pressure: every chain it
  /// interleaves is one more value waiting for its consumer. The selector emits a 32-bit accumulation
  /// over an array as ten serial steps - load an element, sign-extend it, add the pair, move on - which
  /// needs four registers at a time whatever the array's length. All ten loads are ready at the top of
  /// the block, though, and nothing but this stops them being issued there: ten live values on a
  /// six-register machine, and the accumulation then declines at allocation instead of compiling.
  /// </para>
  ///
  /// <para>
  /// Spilling cannot rescue that shape. A loaded element's definition already carries a memory operand,
  /// so it cannot become one itself, and with the whole loop unrolled there is no CALL between the load
  /// and its use for live-range splitting to split around. The pressure has to not be created.
  /// </para>
  ///
  /// <para>
  /// The gate is the register file rather than "no increase at all": below six, reordering is free and
  /// the scheduler keeps every schedule it used to pick, so this only ever refuses one that could not
  /// have been allocated as written. Physical registers are excluded because they are already pinned -
  /// an ABI setup window is a scheduling barrier via its clobbers.
  /// </para>
  /// </summary>
  private static bool CostsRegisters((HashSet<int> Reads, HashSet<int> Writes)[] keys, int[] order) {
    var scheduled = PeakPressure(keys, order);
    if (scheduled <= _registerFile)
      return false;
    var written = new int[order.Length];
    for (var i = 0; i < written.Length; ++i)
      written[i] = i;
    return scheduled > PeakPressure(keys, written);
  }

  /// <summary>
  /// The largest number of virtual values live at one point of a linear order, each value counted from
  /// where the order first mentions it to where it last does. Values live across the whole block
  /// contribute the same to every order of it, so the two figures are comparable even though neither is
  /// the function's true pressure.
  /// </summary>
  private static int PeakPressure((HashSet<int> Reads, HashSet<int> Writes)[] keys, int[] order) {
    var first = new Dictionary<int, int>();
    var last = new Dictionary<int, int>();
    for (var at = 0; at < order.Length; ++at) {
      var (reads, writes) = keys[order[at]];
      foreach (var value in reads.Concat(writes)) {
        if (value < 0)
          continue;                              // a physical register: pinned, not allocated
        if (!first.ContainsKey(value))
          first[value] = at;
        last[value] = at;
      }
    }

    var delta = new int[order.Length + 1];
    foreach (var (value, from) in first) {
      ++delta[from];
      --delta[last[value] + 1];
    }
    int live = 0, peak = 0;
    for (var at = 0; at < order.Length; ++at) {
      live += delta[at];
      if (live > peak)
        peak = live;
    }
    return peak;
  }

  // a < b in program order: does b depend on a (so their order must be preserved)?
  private static bool Conflicts(MInstr a, (HashSet<int> Reads, HashSet<int> Writes) ka,
                                MInstr b, (HashSet<int> Reads, HashSet<int> Writes) kb,
                                DirectAccess? accessA, DirectAccess? accessB) {
    // A CALL is a barrier. Nothing is gained by moving work across one on this target - there is no
    // renaming to hide a latency behind - and something is lost: hoisting a value's definition above a
    // call stretches its live range across the whole caller-saved file, which is precisely what the
    // allocator cannot satisfy. Scheduling ran before allocation and was making the pressure it then
    // failed on.
    if (a.Opcode is MOpcode.Call or MOpcode.CallFar || b.Opcode is MOpcode.Call or MOpcode.CallFar)
      return true;
    // Explicit physical clobbers also delimit pinned-register sequences. Allocation has not happened
    // yet, so an otherwise independent virtual instruction moved into such a sequence could later be
    // assigned the pinned register and overwrite a prepared runtime argument or implicit result.
    if (a.Clobbers.Count > 0 || b.Clobbers.Count > 0)
      return true;
    // The x87 stack is a resource no ordinary register effect descriptor names.
    if (UsesX87(a) && UsesX87(b))
      return true;
    // register RAW / WAR / WAW
    if (ka.Writes.Overlaps(kb.Reads) || ka.Writes.Overlaps(kb.Writes) || ka.Reads.Overlaps(kb.Writes))
      return true;
    // flags
    if ((a.Effect.WritesFlags && (b.Effect.ReadsFlags || b.Effect.WritesFlags))
        || a.Effect.ReadsFlags && b.Effect.WritesFlags)
      return true;
    // Memory writes order every other access unless both are proven disjoint direct cells.
    var aMem = a.Effect.ReadsMemory || a.Effect.WritesMemory;
    var bMem = b.Effect.ReadsMemory || b.Effect.WritesMemory;
    if (!(a.Effect.WritesMemory && bMem) && !(aMem && b.Effect.WritesMemory))
      return false;
    return accessA is not { } left || accessB is not { } right || left.MayAlias(right);
  }

  // A 16-bit frame must not wrap; each declared slot is rounded up to a word at emission.
  private static bool HasBoundedFrame(IReadOnlyList<int> slots) {
    long bytes = 0;
    foreach (var size in slots) {
      if (size <= 0)
        return false;
      bytes += ((long)size + 1) & ~1L;
      if (bytes > short.MaxValue)
        return false;
    }
    return true;
  }

  private static bool ChangesMemoryBase(MInstr instruction) {
    if (instruction.Opcode == MOpcode.InlineAsm)
      return true;
    return instruction.Effect.WrittenRegs.Any(i => instruction.Operands[i] is MOperand.Register {
      Reg: { IsVirtual: false, Physical: Asm.Reg.BP or Asm.Reg.SP or Asm.Reg.EBP or Asm.Reg.ESP or Asm.Reg.SS or Asm.Reg.DS }
    }) || instruction.Clobbers.Any(r => r is Asm.Reg.BP or Asm.Reg.SP or Asm.Reg.EBP or Asm.Reg.ESP or Asm.Reg.SS or Asm.Reg.DS);
  }

  /// <summary>A bounded direct access backed by frame layout or codegen-proven global identity.</summary>
  private readonly record struct DirectAccess(bool IsFrame, int Identity, int Start, int End) {
    public static DirectAccess? TryOf(MInstr instruction, IReadOnlyList<int>? slots,
        IReadOnlyDictionary<string, int>? wordCells) {
      // Only a plain MOV between a virtual register and a direct cell has no hidden memory access.
      if (instruction.Opcode != MOpcode.Mov || instruction.Clobbers.Count != 0)
        return null;
      var operand = instruction.Operands switch {
        [MOperand.Register { Reg.IsVirtual: true }, var source]
          when instruction.Effect.ReadsMemory && !instruction.Effect.WritesMemory => source,
        [var destination, MOperand.Register { Reg.IsVirtual: true }]
          when instruction.Effect.WritesMemory && !instruction.Effect.ReadsMemory => destination,
        _ => null
      };
      if (operand is MOperand.DataCell { Size: MRegSize.Word, Disp: 0 } cell
          && wordCells is not null && wordCells.TryGetValue(cell.Name, out var identity))
        return new(false, identity, 0, 2);
      if (operand is not MOperand.StackSlot slot || slots is null
          || slot.Index < 0 || slot.Index >= slots.Count || slot.Disp < 0)
        return null;
      var bytes = slot.Size switch {
        MRegSize.Byte => 1,
        MRegSize.Word => 2,
        MRegSize.Dword => 4,
        _ => 0
      };
      if (bytes == 0 || slot.Disp > slots[slot.Index] - bytes)
        return null;
      return new(true, slot.Index, slot.Disp, slot.Disp + bytes);
    }

    // Frame and data identities belong to different layout domains; do not infer cross-domain aliasing.
    public bool MayAlias(DirectAccess other)
      => this.IsFrame != other.IsFrame
        || this.Identity == other.Identity && this.Start < other.End && other.Start < this.End;
  }

  private static bool UsesX87(MInstr instruction) {
    if (MOpcodes.UsesX87(instruction.Opcode))
      return true;
    if (instruction is not { Opcode: MOpcode.InlineAsm,
        Operands: [MOperand.InlineAsmText { Names: { Count: 0 }, Text: var text }] })
      return false;
    return text.Length == 9 && text.StartsWith("FLD ST(", StringComparison.Ordinal)
      && text[7] is >= '0' and <= '7' && text[8] == ')';
  }

  // the registers an instruction reads/writes as scheduler keys (virtual id, or a distinct key per physical register)
  private static (HashSet<int> Reads, HashSet<int> Writes) RegisterKeys(MInstr instr) {
    var reads = new HashSet<int>();
    var writes = new HashSet<int>();
    foreach (var i in instr.Effect.ReadRegs)
      if (instr.Operands[i] is MOperand.Register r)
        reads.Add(Key(r.Reg));
    foreach (var i in instr.Effect.WrittenRegs)
      if (instr.Operands[i] is MOperand.Register w)
        writes.Add(Key(w.Reg));
    // a clobber is a write the operands do not name - a CALL destroying the caller-saved set, an IDIV
    // overwriting DX:AX. Without it the scheduler sees no dependency at all between the clobberer and
    // the MOV that reads the result out of AX, and is free to hoist that MOV above it.
    foreach (var clobbered in instr.Clobbers)
      writes.Add(Key(MReg.Physical_(clobbered)));
    foreach (var operand in instr.Operands)
      if (operand is MOperand.Memory mem) {
        if (mem.Base is { } b)
          reads.Add(Key(b));
        if (mem.Index is { } x)
          reads.Add(Key(x));
        if (mem.Segment is { } s)
          reads.Add(Key(s));
      }
    return (reads, writes);
  }

  /// <summary>
  /// One scheduler key per resource: a virtual register's id, or a physical register's WORD.
  ///
  /// <para>
  /// The word matters. <c>AL</c>, <c>AH</c> and <c>AX</c> are three different <see cref="Asm.Reg"/>
  /// values and one resource, and keying them apart hid the dependency in the byte-widening staging:
  /// <c>XOR AH, AH</c> then <c>MOV AL, v</c> then <c>MOV w, AX</c> reads a word two earlier
  /// instructions built between them, and with three keys the scheduler saw no reason not to hoist the
  /// read above both. It did, and <c>SCREEN(3, 2)</c> answered whatever was left in the register.
  /// </para>
  /// <para>
  /// Merging them is an OVER-approximation and safe in the direction that matters: a scheduler that
  /// sees a dependency which is not there loses a reordering, while one that misses a real dependency
  /// emits the wrong program.
  /// </para>
  /// </summary>
  private static int Key(MReg reg) => reg.IsVirtual
    ? reg.VirtualId
    : -((int)Asm.AsmRegisterEffect.WordOf(reg.Physical) + 1);
}
