using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// What an error releases on its way out of a procedure (#984). A handler in a caller is reached by
/// restoring that caller's frame, so the procedures in between never return and never give their strings
/// and arrays back - where PBC 3.50 does. In a program with a handler, each procedure that owns any
/// links a record on its frame: the previous record, a static table of what the frame owns, and its BP.
/// The table lists, for each thing owned, a function that releases it and the BP offsets of the cells that
/// function reads, so a procedure costs a link and data, not code (#1009). The runtime walks the records
/// below the handler's stack pointer (DosRuntime.Unwind).
///
/// <para>
/// A releasing function is ordinary IR, so it frees every kind of array the return path frees, by the
/// same code; the procedures share one for each kind. It takes no argument - it finds its cells through
/// runtime cells - because the runtime calls it and no pass may settle on another calling convention for it.
/// </para>
/// </summary>
public sealed partial class IrLowering {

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

    var table = new List<IrValue>();
    foreach (var (cell, count) in strings) {
      table.Add(this.ReleaseFunction($"unwind.strings.{count}", (release, cells) => {
        if (count == 1)
          release.FreeOwnedStringSlot(cells.Next());
        else
          release.ReleaseStaticElements(cells.Next(), count);
      }));
      table.Add(cell);
    }
    // the last made first, as at a return
    foreach (var (symbol, live) in this._releasedArrays.AsEnumerable().Reverse()) {
      var (array, frame) = ((ArrayType)symbol.Type, this._dynArrays[symbol]);
      table.Add(this.ReleaseFunction($"unwind.array.{(array.Element is StringType ? "strings" : array.Element.Size)}.{array.Rank}",
        (release, cells) => release.ReleaseAbandonedArray(cells, symbol, array)));
      table.AddRange([.. frame.Size, frame.Data, live, this._handedArrays[symbol]]);
    }

    var record = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.Ptr) { Count = 3, Name = "unwind.record" });
    var link = module.FindFunction("rt_unwind_link")
      ?? module.AddFunction(new IrFunction("rt_unwind_link", IrType.Void, [new IrArgument(IrType.Ptr, 0)]) { IsVarArgs = true });
    this._b.Call(IrType.Void, link, [record, .. table]);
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

  /// <summary>The module's function of that name, which releases one thing an abandoned frame owned.</summary>
  private IrFunction ReleaseFunction(string name, Action<IrLowering, AbandonedCells> body) {
    if (this._module!.FindFunction(name) is { } existing)
      return existing;
    var function = this._module.AddFunction(new IrFunction(name, IrType.Void, []) { NoInline = true, MayGainCallers = true, CalledByRuntime = true });
    var lowering = new IrLowering(this._model, this._procMap, this._module, this._sharedStorage, this._escapesToProcedures) {
      _fn = function, _entry = function.CreateBlock("entry"),
    };
    lowering._b = new IrBuilder(lowering._entry);
    var cells = new AbandonedCells(lowering);
    body(lowering, cells);
    cells.Finish();
    lowering._b.Ret();
    return function;
  }

  /// <summary>The cells a releasing function is for, read out of the abandoned frame's table in order.</summary>
  private sealed class AbandonedCells {
    private readonly IrLowering _lowering;
    private readonly IrValue _cursor;
    private readonly IrLoad _offsets;
    private readonly IrLoad _frame;
    private int _count;

    internal AbandonedCells(IrLowering lowering) {
      this._lowering = lowering;
      this._cursor = lowering.RuntimeCell("rt_unwind_cells", IrType.Ptr);
      this._offsets = lowering._b.Load(IrType.Ptr, this._cursor);
      this._frame = lowering._b.Load(IrType.I16, lowering.RuntimeCell("rt_unwind_frame", IrType.I16));
    }

    internal IrValue Next() {
      var b = this._lowering._b;
      var offset = b.Load(IrType.I16, b.Gep(this._offsets, new IrConstantInt(IrType.I32, this._count++), IrType.I16));
      return b.Cast(IrCastOp.IntToPtr, b.Add(this._frame, offset), IrType.Ptr);
    }

    /// <summary>Moves the runtime's walk over the cells taken.</summary>
    internal void Finish() {
      var b = this._lowering._b;
      b.Store(b.Gep(this._offsets, new IrConstantInt(IrType.I32, this._count), IrType.I16), this._cursor);
    }
  }

  /// <summary>Releases a dynamic array by its extents, block, live flag and the call that may still hold it.</summary>
  private void ReleaseAbandonedArray(AbandonedCells cells, VariableSymbol symbol, ArrayType array) {
    // the bounds matter only as extents here, so the lower ones stay behind
    var size = Enumerable.Range(0, array.Rank).Select(_ => cells.Next()).ToArray();
    this._dynArrays[symbol] = new DynArr(cells.Next(), size, size);
    this._releasedArrays.Add((symbol, cells.Next()));

    // an array a call was still holding is described by the block it was handed over in (#1003)
    var block = this._b.Load(IrType.Ptr, cells.Next());
    var held = this.NewBlock("unwind.handed");
    var own = this.NewBlock("unwind.own");
    this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, block, new IrNullPtr()), held, own);
    this._b.Position(held);
    this.ReadBackArrayDescriptor(block, symbol, array);
    this._b.Br(own);
    this._b.Position(own);
    this.ReleaseOwnedProcedureArrays();
  }
}
