using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// What an error releases on its way out of a procedure (#984). A handler in a caller is reached by
/// restoring that caller's frame, so the procedures in between never return and never give their strings
/// and arrays back - where PBC 3.50 does. In a program with a handler, each procedure that owns any
/// links a record on its frame: the previous record, the address of a function that releases what the
/// frame owns, and the cells that function reads. The runtime walks the records below the handler's
/// stack pointer (DosRuntime.Unwind).
///
/// <para>
/// The cells live IN the record (#1009): a string or array cell of this frame is moved into it, so the
/// releasing function finds it at a fixed word, and linking the record is one store of the function's
/// address and the push. Only a cell that is not a slot of this frame - a lambda's capture, a shared
/// global - is listed by its address. Listing every cell by address cost a store per cell at every
/// entry, 60 to 230 bytes a procedure.
/// </para>
///
/// <para>
/// The releasing function is ordinary IR, so it frees every kind of array the return path frees, by the
/// same code. It takes no argument - it finds its record in a runtime cell - because the runtime calls
/// it and no pass may settle on another calling convention for it.
/// </para>
/// </summary>
public sealed partial class IrLowering {

  private const string UnwindSuffix = ".unwind";

  /// <summary>Whether this procedure has linked a record, which every return then unlinks.</summary>
  private bool _unwindLinked;

  /// <summary>Whether the program can leave a procedure by a jump to a handler, and has a procedure that owns something to release.</summary>
  internal static bool NeedsUnwindRecords(SemanticModel model)
    => AllProgramBodies(model).Any(body => AstWalker.DescendantNodes(body).Any(node => node
        is OnErrorStmt { Target: not (null or "0") } or OnErrorStmt { ResumeNext: true } or TryStmt or ArenaStmt or HandlerArmStmt or ExitFarStmt))
      && model.ProcedureList.Any(proc => proc.Body is not null
        && (proc.Parameters.Any(parameter => parameter is { ByVal: true, Type: StringType })
          || proc.Variables.Values.Any(symbol => symbol.Type is StringType or ArrayType)));

  /// <summary>Emits <see cref="UnlinkUnwindRecord"/>'s counterpart: the record of what this frame owns, linked once its cells are initialised.</summary>
  private void LinkUnwindRecord(IrFunction fn) {
    if (this._proc is null || this._module is not { UnwindRecords: true } module)
      return;

    var strings = this.OwnedStrings().ToList();
    // the result is the caller's once the procedure returns, and nobody's when it does not
    if (this._resultVar is { Type: StringType } result && this.SlotFor(result) is var slot && this._nullInitialisedStrings.Contains(slot))
      strings.Add((slot, 1));
    if (strings.Count == 0 && this._releasedArrays.Count == 0)
      return;

    foreach (var (symbol, _) in this._releasedArrays) {
      var handed = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.Ptr) { Name = symbol.Name + ".handed" });
      this._entry.InsertAt(this._entryAllocaCount++, new IrStore(new IrNullPtr(), handed));
      this._handedArrays.Add(symbol, handed);
    }

    var release = module.AddFunction(new IrFunction(fn.Name + UnwindSuffix, IrType.Void, []) { NoInline = true, MayGainCallers = true, CalledByRuntime = true });
    // only the cells' own slots move: a slot the name merely resolves to, such as a lambda's capture
    // record holding a captured string at offset 0, stays where the rest of the lowering points
    var movable = new HashSet<IrValue>(strings.Select(owned => owned.Slot), ReferenceEqualityComparer.Instance);
    foreach (var (symbol, live) in this._releasedArrays) {
      movable.Add(live);
      movable.Add(this._handedArrays[symbol]);
      if (this._dynArrays.TryGetValue(symbol, out var descriptor))
        movable.UnionWith([descriptor.Data, .. descriptor.Size]);
    }
    if (this._captureRecord is { } captures)
      movable.Remove(captures);
    var cells = new UnwindCells(this._entry, movable);
    new IrLowering(this._model, this._procMap, module, this._sharedStorage, this._escapesToProcedures)
      .LowerUnwindInto(release, cells, strings, this._releasedArrays, this._dynArrays, this._handedArrays);

    // The record goes first in the frame's entry, where every use of a cell it takes over follows it.
    var record = this._entry.InsertAt(0,
      new IrAlloca(IrType.Ptr) { Count = UnwindCells.First + cells.Words, Name = "unwind.record", IsUnwindRecord = true });
    var at = 1;
    foreach (var (address, word, inPlace) in cells.Listed) {
      var index = new IrConstantInt(IrType.I32, UnwindCells.First + word);
      if (inPlace && address is IrAlloca moved) {
        var cell = this._entry.InsertAt(at++, new IrGep(record, index, IrType.I16));
        moved.ReplaceAllUsesWith(cell);
        this._entry.Remove(moved);
        this.Remap(moved, cell);
      } else {
        this._b.Store(address, this._b.Gep(record, index, IrType.I16));
      }
    }
    ++this._entryAllocaCount;   // the record; each cell moved into it took its slot's place
    this._b.Store(this._b.Cast(IrCastOp.PtrToInt, release, IrType.I16), this._b.Gep(record, new IrConstantInt(IrType.I32, 1), IrType.Ptr));
    this._b.Call(IrType.Void, this.RuntimeFn("rt_unwind_push", IrType.Void, IrType.Ptr), record);
    this._unwindLinked = true;
  }

  private void UnlinkUnwindRecord() {
    if (this._unwindLinked)
      this._b.Call(IrType.Void, this.RuntimeFn("rt_unwind_pop", IrType.Void));
  }

  /// <summary>Releases the frames a jump to the stack pointer in <paramref name="stackCell"/> abandons.</summary>
  private void UnwindTo(string stackCell) {
    if (this._module is { UnwindRecords: true })
      this._b.Call(IrType.Void, this.RuntimeFn("rt_unwind_to", IrType.Void, IrType.I16),
        this._b.Load(IrType.I16, this.RuntimeCell(stackCell, IrType.I16)));
  }

  /// <summary>
  /// Points every record of a cell at the word of the unwind record it moved to, so the statements
  /// lowered after the link use it as they would have used the slot.
  /// </summary>
  private void Remap(IrAlloca moved, IrValue word) {
    foreach (var symbol in this._addr.Where(entry => ReferenceEquals(entry.Value, moved)).Select(entry => entry.Key).ToList())
      this._addr[symbol] = word;
    if (this._nullInitialisedStrings.Remove(moved))
      this._nullInitialisedStrings.Add(word);
    foreach (var (symbol, descriptor) in this._dynArrays.ToList()) {
      Replace(descriptor.Lo);
      Replace(descriptor.Size);
      if (ReferenceEquals(descriptor.Data, moved))
        this._dynArrays[symbol] = descriptor with { Data = word };
    }
    for (var index = 0; index < this._releasedArrays.Count; ++index)
      if (ReferenceEquals(this._releasedArrays[index].Live, moved))
        this._releasedArrays[index] = (this._releasedArrays[index].Symbol, word);
    foreach (var (symbol, handed) in this._handedArrays.ToList())
      if (ReferenceEquals(handed, moved))
        this._handedArrays[symbol] = word;

    void Replace(IrValue[] cells) {
      for (var index = 0; index < cells.Length; ++index)
        if (ReferenceEquals(cells[index], moved))
          cells[index] = word;
    }
  }

  /// <summary>
  /// The cells a record holds, in the order the releasing function reads them back: each a slot of the
  /// frame moved into the record, or the address of a cell elsewhere.
  /// </summary>
  private sealed class UnwindCells(IrBasicBlock frameEntry, IReadOnlySet<IrValue> movable) {
    /// <summary>The words before the cells: the previous record and the releasing function.</summary>
    internal const int First = 2;
    internal readonly List<(IrValue Address, int Word, bool InPlace)> Listed = [];
    internal int Words { get; private set; }

    /// <summary>Lists a cell; it moves into the record when it is a movable slot of the frame's entry.</summary>
    internal (int Word, bool InPlace) Add(IrValue address) {
      var slot = address as IrAlloca;
      var inPlace = slot is not null && ReferenceEquals(slot.Parent, frameEntry) && movable.Contains(slot);
      var word = this.Words;
      this.Listed.Add((address, word, inPlace));
      this.Words += inPlace ? WordsOf(slot!) : 1;
      return (word, inPlace);
    }

    /// <summary>The frame words a slot takes on the x86-16 target, the only one that links records: a pointer, near or far-heap, is one.</summary>
    private static int WordsOf(IrAlloca slot)
      => slot.Count * Math.Max(1, ((slot.Allocated.IsPointer ? 2 : (slot.Allocated.Bits + 7) / 8) + 1) / 2);
  }

  private void LowerUnwindInto(IrFunction fn, UnwindCells cells, IReadOnlyList<(IrValue Slot, int Count)> strings,
      IReadOnlyList<(VariableSymbol Symbol, IrValue Live)> arrays, IReadOnlyDictionary<VariableSymbol, DynArr> descriptors,
      IReadOnlyDictionary<VariableSymbol, IrValue> handedArrays) {
    this._fn = fn;
    this._entry = fn.CreateBlock("entry");
    this._b = new IrBuilder(this._entry);
    var record = this._b.Load(IrType.Ptr, this.RuntimeCell("rt_unwind_record", IrType.Ptr));

    IrValue Cell(IrValue address) {
      var (word, inPlace) = cells.Add(address);
      var at = this._b.Gep(record, new IrConstantInt(IrType.I32, UnwindCells.First + word), IrType.I16);
      return inPlace ? at : this._b.Load(IrType.Ptr, at);
    }

    foreach (var (slot, count) in strings)
      if (count == 1)
        this.FreeOwnedStringSlot(Cell(slot));
      else
        this.ReleaseStaticElements(Cell(slot), count);
    foreach (var (symbol, live) in arrays) {
      var frame = descriptors[symbol];
      // the bounds matter only as extents here, so the lower ones stay behind
      var size = frame.Size.Select(Cell).ToArray();
      this._dynArrays[symbol] = new DynArr(Cell(frame.Data), size, size);
      this._releasedArrays.Add((symbol, Cell(live)));

      // an array a call was still holding is described by the block it was handed over in (#1003)
      var block = this._b.Load(IrType.Ptr, Cell(handedArrays[symbol]));
      var held = this.NewBlock("unwind.handed");
      var own = this.NewBlock("unwind.own");
      this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, block, new IrNullPtr()), held, own);
      this._b.Position(held);
      this.ReadBackArrayDescriptor(block, symbol, (ArrayType)symbol.Type);
      this._b.Br(own);
      this._b.Position(own);
    }
    this.ReleaseOwnedProcedureArrays();
    this._b.Ret();
  }
}
