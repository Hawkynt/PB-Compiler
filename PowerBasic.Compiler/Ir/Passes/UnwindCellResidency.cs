using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Load forwarding (O0047) and dead-store elimination (O0048) for the cells of an unwind record (#1020).
/// The record's address is linked into the runtime's chain, so to the general passes every call may read
/// and write every cell. What the runtime does is narrower:
///
/// <list type="bullet">
/// <item>it never writes a cell while the procedure still runs: the releasing function does, and the
/// procedure does not come back from that;</item>
/// <item>it reads the cells only when an error leaves the procedure, which takes an instruction that can
/// raise while the record is linked.</item>
/// </list>
///
/// <para>
/// So a cell known to hold a constant is that constant behind any call, storing the same constant again
/// is nothing, and a store no load and no raising instruction can observe is dead. At every instruction
/// that can raise, each cell holds in memory exactly what it held before the pass. A cell whose address goes
/// anywhere else is left alone, and so is a function with control flow the graph does not show.
/// A value that is not a constant is carried only up to the next call: behind it the register allocator
/// would have to spill it, and the cell is where it already is. For the same reason
/// a load stays inside a loop without calls: hoisted, an array's segment was spilled to a slot of its own
/// and reloaded on every pass, 4 bytes more and no access fewer.
/// </para>
/// </summary>
public static class UnwindCellResidency {

  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "unwind-cells", Run);
  }

  internal static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return IrPassResult.Unchanged;
    var records = fn.AllInstructions.OfType<IrAlloca>().Where(alloca => alloca.IsUnwindRecord).ToList();
    if (records.Count == 0 || fn.AddressTakenBlocks().Count != 0)
      return IrPassResult.Unchanged;

    var changes = 0;
    foreach (var record in records) {
      var cells = TrackedCells(record);
      if (cells.Count == 0)
        continue;
      var count = cells.Values.Max() + 1;
      changes += ForwardKnownValues(fn, cells, count);
      changes += RemoveUnobservableStores(fn, cells, count, new Link(record, IsOnly: records.Count == 1));
    }
    return changes == 0 ? IrPassResult.Unchanged : IrPassResult.ChangedPreservingSets(changes, IrAnalysisSets.Cfg);
  }

  /// <summary>
  /// When a record is in the runtime's chain. <c>rt_unwind_pop</c> does not name the record it unlinks, so
  /// next to the record of an inlined procedure it is not taken to be this one.
  /// </summary>
  private readonly record struct Link(IrAlloca Record, bool IsOnly) {
    /// <summary>Whether the record may be linked behind <paramref name="instruction"/>.</summary>
    internal bool Behind(bool before, IrInstruction instruction) => RuntimeName(instruction) switch {
      "rt_unwind_push" => before || instruction.Operands.Contains(this.Record, ReferenceEqualityComparer.Instance),
      "rt_unwind_pop" => before && !this.IsOnly,
      _ => before,
    };
  }

  /// <summary>
  /// The record's cells that only loads and stores of one width reach, each GEP with its cell's number.
  /// A cell ends where the next one starts, so an access that reaches further belongs to no cell alone.
  /// </summary>
  private static Dictionary<IrValue, int> TrackedCells(IrAlloca record) {
    var tracked = new Dictionary<IrValue, int>(ReferenceEqualityComparer.Instance);
    if (IrSlotInitialization.UnwindRecordCells(record) is not { } geps)
      return tracked;
    var cells = geps.GroupBy(cell => cell.Word, cell => cell.Gep).OrderBy(cell => cell.Key).ToList();
    var reached = 0;                             // the first word no access of an earlier cell touches
    var number = 0;
    for (var index = 0; index < cells.Count; ++index) {
      var start = cells[index].Key;
      var next = index + 1 < cells.Count ? cells[index + 1].Key : Math.Max(1, record.Count);
      var widths = cells[index].SelectMany(gep => gep.Users, (gep, user) => AccessedWords(user, gep)).Distinct().ToList();
      var isAlone = start >= reached;
      reached = Math.Max(reached, start + (widths.Max() ?? 0));
      if (!isAlone || reached > next || widths is not [{ } _])
        continue;
      foreach (var gep in cells[index])
        tracked.Add(gep, number);
      ++number;
    }
    return tracked;
  }

  /// <summary>The words a load or store through <paramref name="cell"/> covers; null for any other use of the address.</summary>
  private static int? AccessedWords(IrInstruction user, IrGep cell) => user switch {
    IrLoad load => (IrSlotInitialization.WordBytes(load.Type) + 1) / 2,
    IrStore store when !ReferenceEquals(store.Value, cell) => (IrSlotInitialization.WordBytes(store.Value.Type) + 1) / 2,
    _ => null,
  };

  /// <summary>Replaces loads of known cells and drops stores of what a cell already holds.</summary>
  private static int ForwardKnownValues(IrFunction fn, Dictionary<IrValue, int> cells, int count) {
    // the constant each cell holds at the end of a block, null where it is not one; a block without an
    // entry has not been reached yet and agrees with everything
    var atExit = new Dictionary<IrBasicBlock, IrConstant?[]>(ReferenceEqualityComparer.Instance);
    for (var changed = true; changed;) {
      changed = false;
      foreach (var block in fn.Blocks) {
        // Not reached yet is not the same as nothing known: a cell may only ever go from a constant to
        // unknown, or facts chase each other round a loop.
        if (!ReferenceEquals(block, fn.Entry) && !block.Predecessors.Any(atExit.ContainsKey))
          continue;
        var known = AtEntry(block);
        foreach (var instruction in block.Instructions)
          if (instruction is IrStore store && cells.TryGetValue(store.Pointer, out var cell))
            known[cell] = AsKnown(store.Value);
        if (atExit.TryGetValue(block, out var before) && before.AsSpan().SequenceEqual(known, _sameConstant))
          continue;
        atExit[block] = known;
        changed = true;
      }
    }

    var changes = 0;
    foreach (var block in fn.Blocks) {
      var known = AtEntry(block);
      var current = new IrValue?[count];         // what a register holds of the cell since the last call
      foreach (var instruction in block.Instructions.ToList())
        switch (instruction) {
          case IrLoad load when cells.TryGetValue(load.Pointer, out var cell):
            if ((known[cell] ?? current[cell]) is { } value && value.Type.Equals(load.Type)) {
              load.ReplaceAllUsesWith(value);
              load.EraseFromParent();
              ++changes;
            } else
              current[cell] = load;
            break;
          case IrStore store when cells.TryGetValue(store.Pointer, out var cell):
            if (ReferenceEquals(store.Value, current[cell]) || AsKnown(store.Value) is { } constant && _sameConstant.Equals(constant, known[cell])) {
              store.EraseFromParent();
              ++changes;
              break;
            }
            known[cell] = AsKnown(store.Value);
            current[cell] = store.Value;
            break;
          case IrCall:
            Array.Clear(current);
            break;
        }
    }
    return changes;

    IrConstant?[] AtEntry(IrBasicBlock block) {
      IrConstant?[]? meet = null;
      if (!ReferenceEquals(block, fn.Entry))
        foreach (var predecessor in block.Predecessors)
          if (atExit.TryGetValue(predecessor, out var incoming)) {
            if (meet is null)
              meet = (IrConstant?[])incoming.Clone();
            else
              for (var cell = 0; cell < count; ++cell)
                if (!_sameConstant.Equals(meet[cell], incoming[cell]))
                  meet[cell] = null;
          }
      return meet ?? new IrConstant?[count];
    }
  }

  private static IrConstant? AsKnown(IrValue value) => value is IrConstantInt or IrNullPtr ? (IrConstant)value : null;

  private static readonly IEqualityComparer<IrConstant?> _sameConstant = EqualityComparer<IrConstant?>.Create((first, second) =>
    ReferenceEquals(first, second) || first is not null && second is not null && first.Type.Equals(second.Type) && (first, second) switch {
      (IrConstantInt one, IrConstantInt other) => one.ZeroExtended == other.ZeroExtended,
      (IrNullPtr, IrNullPtr) => true,
      _ => false,
    });

  /// <summary>Removes the stores that neither a load nor an error leaving the procedure can observe.</summary>
  private static int RemoveUnobservableStores(IrFunction fn, Dictionary<IrValue, int> cells, int count, Link link) {
    var linkedAtExit = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    for (var changed = true; changed;) {
      changed = false;
      foreach (var block in fn.Blocks)
        if (block.Instructions.Aggregate(LinkedAtEntry(block), link.Behind))
          changed |= linkedAtExit.Add(block);
    }

    // the cells some path from a block's start observes before writing them
    var liveAtEntry = fn.Blocks.ToDictionary(block => block, _ => new bool[count], (IEqualityComparer<IrBasicBlock>)ReferenceEqualityComparer.Instance);
    for (var changed = true; changed;) {
      changed = false;
      foreach (var block in fn.Blocks.Reverse()) {
        var live = Observed(block, null);
        if (live.AsSpan().SequenceEqual(liveAtEntry[block]))
          continue;
        liveAtEntry[block] = live;
        changed = true;
      }
    }
    var dead = new List<IrStore>();
    foreach (var block in fn.Blocks)
      Observed(block, dead);
    foreach (var store in dead)
      store.EraseFromParent();
    return dead.Count;

    bool LinkedAtEntry(IrBasicBlock block) => block.Predecessors.Any(linkedAtExit.Contains);

    bool[] Observed(IrBasicBlock block, List<IrStore>? unobserved) {
      var live = new bool[count];
      foreach (var successor in block.Successors)
        for (var cell = 0; cell < count; ++cell)
          live[cell] |= liveAtEntry[successor][cell];
      var linked = LinkedAtEntry(block);
      var linkedBefore = new bool[block.Instructions.Count];
      for (var index = 0; index < linkedBefore.Length; ++index) {
        linkedBefore[index] = linked;
        linked = link.Behind(linked, block.Instructions[index]);
      }
      for (var index = linkedBefore.Length - 1; index >= 0; --index)
        switch (block.Instructions[index]) {
          case IrLoad load when cells.TryGetValue(load.Pointer, out var cell):
            live[cell] = true;
            break;
          case IrStore store when cells.TryGetValue(store.Pointer, out var cell):
            if (!live[cell])
              unobserved?.Add(store);
            live[cell] = false;
            break;
          case var instruction when linkedBefore[index] && CanRaise(instruction):
            Array.Fill(live, true);
            break;
        }
      return live;
    }
  }

  private static string? RuntimeName(IrInstruction instruction)
    => instruction is IrCall { Callee: IrFunction { IsDeclaration: true } callee } ? callee.Name : null;

  /// <summary>
  /// Whether an error can leave the procedure at <paramref name="instruction"/>. Anything not known to be
  /// quiet can: floating point may fault in the coprocessor or in a helper of the runtime.
  /// </summary>
  internal static bool CanRaise(IrInstruction instruction) => instruction switch {
    IrAlloca or IrLoad or IrStore or IrGep or IrFarPtr or IrPhi or IrSelect => false,
    IrBinary or IrCmp or IrCast => HasFloat(instruction) || MayTrap(instruction),
    IrCall when RuntimeName(instruction) is "rt_unwind_push" or "rt_unwind_pop" => false,
    IrCall => HasFloat(instruction) || MayTrap(instruction),
    IrRet or IrBr or IrCondBr or IrSwitch or IrIndirectBr or IrUnreachable => false,
    _ => true,
  };

  private static bool HasFloat(IrInstruction instruction)
    => instruction.Type.IsFloat || instruction.Operands.Any(operand => operand.Type.IsFloat);

  private static bool MayTrap(IrInstruction instruction)
    => (IrEffects.ForInstruction(instruction).Effects & (IrEffectKind.MayTrap | IrEffectKind.MayThrow)) != 0;
}
