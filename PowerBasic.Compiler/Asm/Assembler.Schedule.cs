using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Asm;

public sealed partial class Assembler {

  /// <summary>
  /// When set, the instruction methods record a def/use descriptor so <see cref="RunSchedule"/> can
  /// reorder the final instruction stream (after loop unrolling, inlining and const-folding - this runs
  /// on the emitted bytes, downstream of every codegen transform) to group memory and ALU operations and
  /// interleave independent dependency chains for better execution-port utilization. Off by default;
  /// the optimizer turns it on for the optimized standalone image (the historic dialects keep the
  /// faithful, unscheduled stream).
  /// </summary>
  public bool EnableSchedule { get; set; }

  /// <summary>Optional target profitability policy for the final instruction schedule (O0109 fusion,
  /// O0175 latency/port costs, O0245 decode placement); null retains the targetless scheduler's
  /// historical policy.</summary>
  public TargetCost? ScheduleCost { get; set; }

  /// <summary>
  /// A recorded instruction's data dependencies: which word registers, flags, and memory it reads
  /// and writes.
  /// </summary>
  private readonly record struct SchedInstr(
    int Start, int Length, ushort Reads, ushort Writes, bool ReadsFlags, bool WritesFlags,
    bool MemRead, bool MemWrite, MemoryCell? MemBase, int MemDisp, int MemBytes,
    ScheduleOperation Operation = ScheduleOperation.Integer) {
    public bool TouchesMemory => this.MemRead || this.MemWrite;

    public InstructionScheduleCost Cost(TargetCost target) => target.GetScheduleCost(
      ((this.Reads | this.Writes) & _FPUSTACK) != 0 ? ScheduleOperation.X87 : this.Operation,
      this.MemRead, this.MemWrite);
  }

  /// <summary>
  /// What a memory operand is known to address, for aliasing: a labelled cell or a frame slot
  /// (<c>[BP+disp]</c>). An operand that is neither - indexed, or through BX/SI/DI - has no identity
  /// (null), and may alias anything.
  /// </summary>
  private readonly record struct MemoryCell(Label? Label, bool IsFrame) {
    public static MemoryCell Frame => new(null, true);
    public static MemoryCell At(Label label) => new(label, false);
  }

  private List<SchedInstr>? _schedInstrs;
  private bool _scheduleRan;

  // C3: pseudo-resource bit (beyond the 8 register slots) serializing all x87 instructions
  // among themselves while letting integer work interleave around them
  private const ushort _FPUSTACK = 0x8000;

  private static ushort RegBit(Reg r) => (ushort)(1 << r.WordSlot());

  /// <summary>True when an instruction stream consumer needs the def/use records.</summary>
  private bool RecordingSched => this.EnableSchedule || this.EnableLoadForwarding
    || this.EncodingCost is { Objective: CostObjective.Size or CostObjective.Speed };

  private void RecordSchedReg(int start, ushort reads, ushort writes, bool readsFlags, bool writesFlags,
      ScheduleOperation operation = ScheduleOperation.Integer) {
    if (this.RecordingSched)
      (this._schedInstrs ??= []).Add(new(start, this.Position - start, reads, writes, readsFlags,
        writesFlags, false, false, null, 0, 0, operation));
  }

  private void RecordSchedMem(int start, ushort reads, ushort writes, bool readsFlags, bool writesFlags,
      bool memRead, bool memWrite, Mem mem, ScheduleOperation operation = ScheduleOperation.Integer) {
    // A segment override depends on hidden segment-register state. Do not let the late
    // scheduler or load forwarder treat it as an ordinary DS/SS access (O0071).
    if (!this.RecordingSched || mem.Segment is not null)
      return;
    // address registers are read to form the effective address
    if (mem.Base is { } b)
      reads |= RegBit(b);
    if (mem.Index is { } x)
      reads |= RegBit(x);
    // aliasing identity: a direct [label] or a [BP+disp] stack slot is a distinct cell; anything indexed is unknown
    MemoryCell? memBase = mem.Index is null
      ? (mem.Label is { } l ? MemoryCell.At(l) : mem.Base is Reg.BP ? MemoryCell.Frame : null)
      : null;
    if (mem.Index is null && mem.Base is { } onlyBase && onlyBase is not Reg.BP)
      memBase = null;        // [BX]/[SI]/[DI] without a label: unknown
    // An unsized operand gets its width from the opcode. Use the largest scalar width rather than
    // inventing a narrow one that could make two overlapping accesses appear independent.
    var bytes = mem.Size == OperandSize.None ? (int)OperandSize.Tbyte : (int)mem.Size;
    (this._schedInstrs ??= []).Add(new(start, this.Position - start, reads, writes, readsFlags,
      writesFlags, memRead, memWrite, memBase, mem.Displacement, bytes, operation));
  }

  /// <summary>
  /// Records a conditional jump: it reads the flags and clobbers nothing at all. That makes it
  /// transparent to <see cref="RunLoadForwarding"/>, which may then look across it - reaching the
  /// load in a branch's fall-through path is still reaching it from the store, because that pass
  /// separately requires no bound label in between, so nothing can enter the range from anywhere
  /// else. The scheduler never sees these: a jump carries a fixup, which excludes it from every
  /// permutation window.
  /// </summary>
  private void RecordSchedJump(int start) => this.RecordSchedReg(start, 0, 0, readsFlags: true, writesFlags: false);

  private void TrimSched(int position) => this._schedInstrs?.RemoveAll(r => r.Start >= position);

  /// <summary>
  /// Reorders contiguous, fixup-free, label-free windows of recorded instructions to group memory/ALU
  /// work, preserving every register/flags/memory dependency (the schedule is a topological order, so
  /// the program is semantically identical). Permuting whole instruction byte-blocks inside such a
  /// window needs no position fixups - the window length is unchanged and nothing inside is referenced.
  /// </summary>
  public void RunSchedule() {
    // The scheduler is the first pass that may reorder instructions, so every shrink-only rewrite
    // must have consumed and repaired its records before we inspect them. RunLoadForwarding invokes
    // the peephole too; this call covers assembler users that enable scheduling without forwarding.
    this.RunPeephole();
    if (this._scheduleRan || !this.EnableSchedule
        && this.EncodingCost is not { Objective: CostObjective.Size or CostObjective.Speed })
      return;

    // O0092 is a shrink-only canonicalization over these same def/use records. Run it before any
    // permutation so its flag-liveness walk follows emitted fall-through order and so the scheduler
    // consumes the repaired instruction lengths/effects (INC/DEC and XOR-zero forms).
    this.RunEncodingSelection();

    if (!this.EnableSchedule)
      return;
    this._scheduleRan = true;
    if (this._schedInstrs is not { Count: > 1 } recs)
      return;

    recs.Sort((a, b) => a.Start.CompareTo(b.Start));
    var labels = this.BoundLabelPositions();
    var fixupPositions = new HashSet<int>(this._fixups.Select(f => f.Position));
    fixupPositions.UnionWith(this._segmentRelocations); // relocating a word is also position-sensitive

    var i = 0;
    while (i < recs.Count) {
      // grow a maximal window: byte-adjacent recorded instructions (a gap = an unrecorded instruction
      // such as a CALL/jump = a barrier), no bound label except at the window's own start, no fixup inside
      if (RangeHasFixup(fixupPositions, recs[i].Start, recs[i].Length)) {
        ++i;
        continue;
      }
      var j = i + 1;
      while (j < recs.Count
          && recs[j].Start == recs[j - 1].Start + recs[j - 1].Length
          && !labels.Contains(recs[j].Start)
          && !RangeHasFixup(fixupPositions, recs[j].Start, recs[j].Length))
        ++j;

      var count = j - i;
      var fusion = this.FindFusionProducer(recs, i, j, labels);
      if (count >= 2 || fusion >= 0) {
        var window = recs.GetRange(i, count);
        // O0109 reserves the last slot for a macro-fusion producer; O0141 clustering may not
        // move it away from its branch, so it refines only an unreserved schedule. O0175 prices
        // the unreserved schedule by target latency and resources under SPEED.
        var order = fusion >= 0
          ? ScheduleWithLast(window, fusion - i)
          : this.ScheduleWindow(window);
        if (order != null)
          this.PermuteWindow(window, order);
      }
      i = j;
    }
  }

  /// <summary>
  /// O0141: refine the memory/ALU schedule by ordering neighboring independent frame accesses by
  /// signed displacement. Swapping adjacent independent nodes preserves the dependency order.
  /// Non-frame memory and instructions that cannot move act as boundaries, not sorting keys.
  /// </summary>
  private int[]? ClusterMemoryAccesses(List<SchedInstr> window, int[]? order) {
    for (var i = 1; i < window.Count; ++i)
      for (var j = i; j > 0; --j) {
        var left = window[order?[j - 1] ?? j - 1];
        var right = window[order?[j] ?? j];
        if (left.MemDisp <= right.MemDisp
            || !this.IsClusterableFrameAccess(left) || !this.IsClusterableFrameAccess(right)
            || Conflicts(left, right))
          break;

        order ??= Enumerable.Range(0, window.Count).ToArray();
        (order[j - 1], order[j]) = (order[j], order[j - 1]);
      }

    return order;
  }

  private bool IsClusterableFrameAccess(SchedInstr instr) =>
    instr.TouchesMemory && IsFrameCell(instr) && !this.HasSegmentOverride(instr)
    && instr.MemBytes > 0 && instr.MemDisp >= short.MinValue
    && (long)instr.MemDisp + instr.MemBytes <= short.MaxValue + 1;

  // Jcc itself is a fixup barrier. Reserve the last slot of the preceding window for its eligible
  // producer, rather than trying to schedule the branch or adding an artificial forward-only edge.
  private int FindFusionProducer(List<SchedInstr> recs, int start, int end, HashSet<int> labels) {
    if (this.ScheduleCost is not { MacroFusionMatters: true } cost || end == recs.Count)
      return -1;
    var branch = recs[end];
    if (recs[end - 1].Start + recs[end - 1].Length != branch.Start || labels.Contains(branch.Start)
        || !branch.ReadsFlags || branch.WritesFlags)
      return -1;
    var opcode = this._buffer[branch.Start];
    var condition = opcode is >= 0x70 and <= 0x7F ? opcode & 15
      : opcode == 0x0F && branch.Length >= 4 && this._buffer[branch.Start + 1] is >= 0x80 and <= 0x8F
        ? this._buffer[branch.Start + 1] & 15 : -1;
    if (condition < 0)
      return -1;

    var producer = end - 1;
    while (producer >= start && !recs[producer].WritesFlags)
      --producer;
    if (producer < start || !this.IsFusibleCompare(recs[producer], cost, (Condition)condition))
      return -1;
    for (var k = producer + 1; k < end; ++k)
      if (Conflicts(recs[producer], recs[k]))
        return -1;
    return producer;
  }

  // Inspect only the opcode of a known def/use record, after shrink-only canonicalization.
  // This also recognizes CMP reg,0 rewritten to TEST by the existing peephole.
  private bool IsFusibleCompare(SchedInstr instruction, TargetCost cost, Condition condition) {
    if (instruction.ReadsFlags || instruction.Writes != 0 || instruction.MemWrite)
      return false;
    var pos = instruction.Start;
    var end = pos + instruction.Length;
    while (pos < end && this._buffer[pos] is 0x26 or 0x2E or 0x36 or 0x3E or 0x64 or 0x65 or 0x66 or 0x67)
      ++pos;
    if (pos == end)
      return false;
    var opcode = this._buffer[pos++];
    var extension = pos < end ? (this._buffer[pos] >> 3) & 7 : -1;
    var isTest = opcode is 0x84 or 0x85 or 0xA8 or 0xA9
      || (opcode is 0xF6 or 0xF7 && extension == 0);
    var isCompare = opcode is >= 0x38 and <= 0x3D
      || (opcode is 0x80 or 0x81 or 0x83 && extension == 7);
    var immediate = opcode is 0x3C or 0x3D or 0x80 or 0x81 or 0x83 or 0xA8 or 0xA9 or 0xF6 or 0xF7;
    return (isTest || isCompare) && cost.CanMacroFuse(isTest, instruction.MemRead, immediate, condition);
  }

  private static int[] ScheduleWithLast(List<SchedInstr> window, int last) {
    // All original dependencies into the producer remain satisfied, and FindFusionProducer proved
    // it has no dependency on a later instruction that requires it to remain earlier.
    var remaining = Enumerable.Range(0, window.Count).Where(k => k != last).ToArray();
    var order = InlineAsmScheduler.ScheduleByDependency(remaining.Length,
      (a, b) => Conflicts(window[remaining[a]], window[remaining[b]]),
      a => window[remaining[a]].TouchesMemory);
    return order is null ? [.. remaining, last] : [.. order.Select(k => remaining[k]), last];
  }

  private int[]? ScheduleWindow(List<SchedInstr> window) {
    bool Depends(int a, int b) => Conflicts(window[a], window[b]);
    bool TouchesMemory(int a) => window[a].TouchesMemory;

    var order = this.ClusterMemoryAccesses(window, this.ScheduleCost is { Objective: CostObjective.Speed } target
      ? InlineAsmScheduler.ScheduleByDependency(window.Count, Depends, a => window[a].Cost(target))
      : InlineAsmScheduler.ScheduleByDependency(window.Count, Depends, TouchesMemory));
    // O0245 consumes O0092's hardware DecodeWidth only for a superscalar SPEED target.
    if (this.ScheduleCost is not { Objective: CostObjective.Speed, DecodeWidth: > 1 } cost)
      return order;

    var shapes = window.Select(w => DecodePlacement.Classify(cost, this._buffer[w.Start], w.Length,
      w.MemRead, w.MemWrite)).ToArray();
    return DecodePlacement.PreferSchedule(cost, shapes, Depends, TouchesMemory, order);
  }

  private static bool RangeHasFixup(HashSet<int> fixups, int start, int length) {
    for (var p = start; p < start + length; ++p)
      if (fixups.Contains(p))
        return true;
    return false;
  }

  // moving SP changes which stack memory is safe: everything below SP belongs to whatever
  // interrupt lands next, whose pushed frame overwrites it. So no memory access may be reordered
  // across an SP update - a frame store hoisted above its own SUB SP is one timer tick from
  // being overwritten. (PUSH/POP both move SP and touch memory, so this also keeps them ordered.)
  private static readonly ushort _SPBIT = RegBit(Reg.SP);

  private static bool Conflicts(SchedInstr a, SchedInstr b) {
    if ((a.Writes & _SPBIT) != 0 && b.TouchesMemory)
      return true;
    if ((b.Writes & _SPBIT) != 0 && a.TouchesMemory)
      return true;
    if ((a.Writes & (b.Reads | b.Writes)) != 0 || (a.Reads & b.Writes) != 0)
      return true;
    if ((a.WritesFlags && (b.ReadsFlags || b.WritesFlags)) || (a.ReadsFlags && b.WritesFlags))
      return true;
    if ((a.MemWrite && (b.MemRead || b.MemWrite)) || (a.MemRead && b.MemWrite))
      return MemMayAlias(a, b);
    return false;
  }

  private static bool MemMayAlias(SchedInstr a, SchedInstr b) {
    if (a.MemBase is null || b.MemBase is null)
      return true;                                  // an indexed/unknown reference aliases everything
    if (a.MemBase != b.MemBase)
      return false;                                 // distinct cells (different label / stack base)
    var aStart = (long)a.MemDisp;
    var bStart = (long)b.MemDisp;
    return aStart < bStart + b.MemBytes && bStart < aStart + a.MemBytes;
  }

  /// <summary>
  /// Rewrites the bytes of a window in the scheduled order. The window has no internal labels or
  /// fixups, so positions outside it are untouched.
  /// </summary>
  private void PermuteWindow(List<SchedInstr> window, int[] order) {
    var start = window[0].Start;
    var blocks = window.Select(w => this._buffer.GetRange(w.Start, w.Length)).ToList();
    var pos = start;
    foreach (var idx in order) {
      var block = blocks[idx];
      for (var k = 0; k < block.Count; ++k)
        this._buffer[pos + k] = block[k];
      pos += block.Count;
    }
  }
}
