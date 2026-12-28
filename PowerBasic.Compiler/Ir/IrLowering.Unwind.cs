using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// What an error releases on its way out of a procedure (#984). A handler in a caller is reached by
/// restoring that caller's frame, so the procedures in between never return and never give their strings
/// and arrays back - where PBC 3.50 does. In a program with a handler, each procedure that owns any
/// links a record on its frame: the previous record, the address of a function that releases what the
/// frame owns, and the addresses of the cells that function reads. The runtime walks the records below
/// the handler's stack pointer (DosRuntime.Unwind).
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
    var cells = new UnwindCells();
    new IrLowering(this._model, this._procMap, module, this._sharedStorage, this._escapesToProcedures)
      .LowerUnwindInto(release, cells, strings, this._releasedArrays, this._dynArrays, this._handedArrays);

    var record = this._entry.InsertAt(this._entryAllocaCount++,
      new IrAlloca(IrType.Ptr) { Count = UnwindCells.First + cells.Addresses.Count, Name = "unwind.record" });
    this._b.Store(this._b.Cast(IrCastOp.PtrToInt, release, IrType.I16), this._b.Gep(record, new IrConstantInt(IrType.I32, 1), IrType.Ptr));
    for (var index = 0; index < cells.Addresses.Count; ++index)
      this._b.Store(cells.Addresses[index],
        this._b.Gep(record, new IrConstantInt(IrType.I32, UnwindCells.First + index), IrType.Ptr));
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

  /// <summary>The frame cells a record lists, in the order the releasing function reads them back.</summary>
  private sealed class UnwindCells {
    /// <summary>The words before the addresses: the previous record and the releasing function.</summary>
    internal const int First = 2;
    internal readonly List<IrValue> Addresses = [];
  }

  private void LowerUnwindInto(IrFunction fn, UnwindCells cells, IReadOnlyList<(IrValue Slot, int Count)> strings,
      IReadOnlyList<(VariableSymbol Symbol, IrValue Live)> arrays, IReadOnlyDictionary<VariableSymbol, DynArr> descriptors,
      IReadOnlyDictionary<VariableSymbol, IrValue> handedArrays) {
    this._fn = fn;
    this._entry = fn.CreateBlock("entry");
    this._b = new IrBuilder(this._entry);
    var record = this._b.Load(IrType.Ptr, this.RuntimeCell("rt_unwind_record", IrType.Ptr));

    IrValue Cell(IrValue address) {
      cells.Addresses.Add(address);
      return this._b.Load(IrType.Ptr,
        this._b.Gep(record, new IrConstantInt(IrType.I32, UnwindCells.First + cells.Addresses.Count - 1), IrType.Ptr));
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
