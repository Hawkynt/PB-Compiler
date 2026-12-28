using PowerBasic.Compiler.Hir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// The MEMORY-MODEL array classes: <c>DIM HUGE</c>, <c>DIM VIRTUAL</c>, and the pb36 <c>EMS</c> /
/// <c>XMS</c> spellings that ride the same paged machinery. An array of one of these classes does not
/// live in the far array heap every other dynamic array comes out of - HUGE takes a block from DOS
/// (int 21h/48h) and VIRTUAL takes EMS pages (int 67h) - and neither is reachable through one segment.
///
/// <para>
/// What makes them lowerable at all is that the ADDRESSING is arithmetic and the STORAGE is already a
/// runtime service. HUGE normalizes a 32-bit byte offset into <c>base + (offset &gt;&gt; 4)</c> and
/// <c>offset &amp; 15</c>, which is a segment value and a displacement - exactly the pair
/// <see cref="IrFarPtr"/> carries, and it never required the segment to be a constant. VIRTUAL splits
/// the same offset into a 16 KiB logical page and an in-page displacement, maps the page pair into the
/// EMS frame, and then addresses the frame segment the same far way. Everything else - the DOS block,
/// the EMS handle, the page mapper, the zero fill - is a routine the DOS runtime already exports and
/// the direct emitter already calls, so this lowering calls the identical entries with the identical
/// arguments (see <c>RuntimeAbi</c>, and <c>DosRuntime.Ems.cs</c> for the conventions).
/// </para>
///
/// <para>
/// The window cache is the one piece of shared state, and it is deliberately shared: the frame holds
/// ONE page pair for the whole program, so <c>rt_ems_curhnd</c> / <c>rt_ems_curpage</c> are named
/// runtime cells rather than anything this lowering invents. A routed access reads and writes the very
/// words a directly emitted one does, which is what lets the two paths coexist in one image at all.
/// A remap only happens when the cache disagrees, and the ordering is the direct emitter's: the cells
/// are updated BEFORE the mapping call, so a call that never returns cannot leave them claiming a
/// window that was never mapped.
/// </para>
///
/// <para>
/// What it deliberately refuses, each because lowering it would be a guess rather than a translation:
/// </para>
/// <list type="bullet">
///   <item>elements other than scalars and inline records; their storage requirements differ;</item>
///   <item><c>REDIM PRESERVE</c> above rank one; the prefix copy is defined for rank one only;</item>
///   <item><c>ERASE</c> of an <c>EMS</c> or <c>XMS</c> array. HUGE and VIRTUAL have their own arms in
///   the direct emitter's <c>EmitErase</c> and EMS/XMS do not, so one falls through to the
///   conventional path and reclaims a heap block out of a descriptor that is not one. Reproducing
///   that is not fidelity, it is copying a defect into a second place - so it declines, and the
///   program keeps the direct emitter's behaviour whatever that turns out to be;</item>
///   <item>the ADDRESS of an element, as opposed to a read or a write of one. That is
///   <see cref="IrFarPtr"/>'s own rule and it applies unchanged: a far pointer handed to a BYREF
///   parameter or to VARPTR loses its segment silently.</item>
/// </list>
///
/// <para>
/// An array whose storage is shared with a procedure keeps both words, and the bounds, in module
/// globals (<see cref="SharedPagedDescriptor"/>), the boundary <see cref="SharedDynDescriptor"/> draws
/// for a conventional dynamic array; <c>SharedDynArrayUsersRouteTogether</c> keeps every user of it on
/// the routed path, since a directly emitted procedure reads the direct emitter's own descriptor.
/// </para>
///
/// <para>
/// No bounds check is emitted, and that is fidelity rather than an omission: the direct emitter's
/// <c>EmitHugeOrVirtualElementPlace</c> has none either, so <c>$ERROR BOUNDS ON</c> does not reach
/// these classes on either path.
/// </para>
/// </summary>
public sealed partial class IrLowering {

  /// <summary>
  /// The two words a memory-model array is addressed through, beside the bounds every dynamic array
  /// already keeps in its <see cref="DynArr"/>. HUGE uses <paramref name="Segment"/> alone - the base
  /// of its DOS block; the paged classes use both - the EMS page-frame segment and the handle whose
  /// pages are mapped into it.
  /// </summary>
  private readonly record struct PagedArr(IrValue Segment, IrValue Handle);

  private readonly Dictionary<VariableSymbol, PagedArr> _pagedArrays = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// The descriptor slots, created on first use and explicitly ZEROED in the entry block. The zero is
  /// load-bearing: an allocation frees whatever the slot already held, and the direct emitter's
  /// equivalent is a DGROUP cell that starts at zero - which both <c>rt_hugefree</c> and
  /// <c>rt_emsfree</c> read as "nothing to release". An alloca left uninitialised would hand them a
  /// frame leftover to free.
  /// </summary>
  private PagedArr PagedDescriptor(VariableSymbol symbol) {
    if (this._pagedArrays.TryGetValue(symbol, out var existing))
      return existing;
    if (this.NeedsSharedStorage(symbol))
      return this._pagedArrays[symbol] = this.SharedPagedDescriptor(symbol);
    var segment = this._entry.InsertAt(this._entryAllocaCount++,
      new IrAlloca(IrType.I16) { Name = symbol.Name + ".seg" });
    this._entry.InsertAt(this._entryAllocaCount++, new IrStore(new IrConstantInt(IrType.I16, 0), segment));
    var handle = this._entry.InsertAt(this._entryAllocaCount++,
      new IrAlloca(IrType.I16) { Name = symbol.Name + ".hnd" });
    this._entry.InsertAt(this._entryAllocaCount++, new IrStore(new IrConstantInt(IrType.I16, 0), handle));
    var descriptor = new PagedArr(segment, handle);
    this._pagedArrays[symbol] = descriptor;
    return descriptor;
  }

  /// <summary>
  /// The same two words for an array whose storage is SHARED - a module-level array a procedure also
  /// reaches, or a STATIC one - held in module globals beside the bounds <see cref="SharedDynDescriptor"/>
  /// already keeps there and under the same <c>.dyn.</c> names, which give them the routed path's own
  /// zeroed cells and the rule that every user of the array routes together, so that a <c>REDIM PRESERVE</c> in a <c>SUB</c> moves the block for every
  /// procedure at once. A global starts at zero, which is the "nothing to release" the entry-block
  /// store gives a frame slot; and the names derive from the symbol, so every <see cref="IrLowering"/>
  /// instance resolves to the identical cells.
  /// </summary>
  private PagedArr SharedPagedDescriptor(VariableSymbol symbol) {
    var stem = ".dyn." + (symbol.Storage == VariableStorage.Static
      ? StaticGlobalName(this._proc, symbol)
      : "g." + symbol.Name);

    IrValue Cell(string field)
      => this._module!.FindGlobal($"{stem}.{field}")
        ?? this._module.AddGlobal(new IrGlobalVariable($"{stem}.{field}", IrType.I16) { Count = 1 });

    return new PagedArr(Cell("pagedseg"), Cell("pagedhnd"));
  }

  /// <summary>The shape both paths agree on; anything else declines rather than being approximated.</summary>
  private void RequirePagedArrayShape(VariableSymbol symbol, ArrayType arr) {
    if (arr.Rank < 1)
      throw new IrLoweringException($"a {symbol.ArrayClass} array without dimensions");
    if (arr.Element is StringType or FlexType)
      throw new IrLoweringException($"dynamic strings inside a {symbol.ArrayClass} array");
    // A RECORD element is addressed exactly as a scalar one is - the element address is a far pointer
    // either way, and a field of it is that pointer plus the field's own offset, which is what the
    // member path already does over any base. What it must NOT be is a shape with storage of its own
    // to manage: a dynamic string inside the window is a handle the runtime owns, refused above.
    if (arr.Element is not (ScalarType or UdtType))
      throw new IrLoweringException($"a {arr.Element} element of a {symbol.ArrayClass} array");
  }

  /// <summary>True when the class is addressed through the EMS page frame rather than by stepping a segment.</summary>
  private static bool IsEmsPaged(ArrayClass arrayClass) => arrayClass is not ArrayClass.Huge;

  private void LowerPagedDim(DimStmt d) {
    foreach (var v in d.Variables) {
      if (v.ArrayBounds is not { } dims)
        throw new IrLoweringException($"DIM {d.Class} {v.Name} without array bounds");
      if (this.ArrayVariable(v) is not { Type: ArrayType arr } symbol)
        throw new IrLoweringException($"DIM {d.Class}: no array symbol for {v.Name}");
      this.LowerPagedAllocation(symbol, arr, this._model.ArrayBoundsOf(v));
    }
  }

  /// <summary>
  /// <c>DIM HUGE/VIRTUAL a(lo TO hi)</c> and the <c>REDIM</c> that repeats it: release, measure,
  /// allocate, zero - the direct emitter's order, statement for statement
  /// (<c>EmitHugeAllocation</c> / <c>EmitVirtualAllocation</c>). The bounds go into the same
  /// descriptor slots a conventional dynamic array uses, so LBOUND and UBOUND need no case of their
  /// own.
  /// </summary>
  private void LowerPagedAllocation(VariableSymbol symbol, ArrayType arr,
      IReadOnlyList<(Expression? Lower, Expression Upper)> dims) {
    this.RequirePagedArrayShape(symbol, arr);
    if (dims.Count != arr.Rank)
      throw new IrLoweringException($"{symbol.ArrayClass} array rank mismatch");

    var descriptor = this.PagedDescriptor(symbol);
    var bounds = this.DynDescriptor(symbol, arr.Rank);
    var paged = IsEmsPaged(symbol.ArrayClass);

    // the previous allocation goes back BEFORE the new bounds are written, because the bounds about to
    // be overwritten are the ones that block was measured by
    if (paged) {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_ems_free", IrType.Void, IrType.I16),
        this._b.Load(IrType.I16, descriptor.Handle));
      this._b.Store(new IrConstantInt(IrType.I16, 0), descriptor.Handle);
    } else {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_huge_free", IrType.Void, IrType.I16),
        this._b.Load(IrType.I16, descriptor.Segment));
      this._b.Store(new IrConstantInt(IrType.I16, 0), descriptor.Segment);
    }

    IrValue? count = null;
    for (var k = 0; k < dims.Count; ++k) {
      var (lower, upper) = dims[k];
      var lo = lower is null
        ? new IrConstantInt(IrType.I32, 0)
        : this.Coerce(this.LowerExpr(lower), this._model.TypeOf(lower), PbType.Long);
      var hi = this.Coerce(this.LowerExpr(upper), this._model.TypeOf(upper), PbType.Long);
      var size = this._b.Add(this._b.Sub(hi, lo), new IrConstantInt(IrType.I32, 1));
      this._b.Store(lo, bounds.Lo[k]);
      this._b.Store(size, bounds.Size[k]);
      count = count is null ? size : this._b.Mul(count, size);
    }
    var bytes = this.ArrayBytes(count!, arr);

    if (!paged) {
      var block = this._b.Call(IrType.I16, this.RuntimeFn("rt_huge_alloc", IrType.I16, IrType.I32), bytes);
      this._b.Store(block, descriptor.Segment);
      this._b.Call(IrType.Void, this.RuntimeFn("rt_huge_zero", IrType.Void, IrType.I16, IrType.I32), block, bytes);
      return;
    }
    var handle = this._b.Call(IrType.I16, this.RuntimeFn("rt_ems_alloc", IrType.I16, IrType.I32), bytes);
    this._b.Store(handle, descriptor.Handle);
    this._b.Store(this._b.Call(IrType.I16, this.RuntimeFn("rt_ems_frame", IrType.I16)), descriptor.Segment);
    // rt_emszero remaps the frame as it goes and invalidates the window cache itself, so nothing here
    // has to - which is also why the first element access after a DIM always remaps
    this._b.Call(IrType.Void, this.RuntimeFn("rt_ems_zero", IrType.Void, IrType.I16, IrType.I32), handle, bytes);
  }

  /// <summary>Allocate a zeroed replacement, retain its shared byte prefix, then release the old block.</summary>
  private void LowerPagedPreserve(VariableSymbol symbol, ArrayType arr,
      IReadOnlyList<(Expression? Lower, Expression Upper)> dims) {
    this.RequirePagedArrayShape(symbol, arr);
    if (dims.Count != 1)
      throw new IrLoweringException($"{symbol.ArrayClass} array rank mismatch");

    var descriptor = this.PagedDescriptor(symbol);
    var bounds = this.DynDescriptor(symbol, 1);
    var paged = IsEmsPaged(symbol.ArrayClass);
    var storage = paged ? descriptor.Handle : descriptor.Segment;
    var old = this._b.Load(IrType.I16, storage);
    var hasOld = this._b.Cmp(IrCmpPred.Ne, old, new IrConstantInt(IrType.I16, 0));
    var (lower, upper) = dims[0];
    var lo = lower is null
      ? new IrConstantInt(IrType.I32, 0)
      : this.Coerce(this.LowerExpr(lower), this._model.TypeOf(lower), PbType.Long);
    var hi = this.Coerce(this.LowerExpr(upper), this._model.TypeOf(upper), PbType.Long);
    var size = this._b.Add(this._b.Sub(hi, lo), new IrConstantInt(IrType.I32, 1));
    this.RaiseWhen(this._b.Or(this._b.Cmp(IrCmpPred.Slt, hi, lo),
      this._b.Cmp(IrCmpPred.Sle, size, new IrConstantInt(IrType.I32, 0))), 9, "paged.preserve.bounds");
    // Prevent overflow of the byte count and the DOS paragraph/EMS page count.
    var maxBytes = paged ? 0x3FFF7FFF : 0xFFFF0;
    this.RaiseWhen(this._b.Cmp(IrCmpPred.Ugt, size,
      new IrConstantInt(IrType.I32, maxBytes / System.Math.Max(arr.Element.Size, 1))),
      7, "paged.preserve.size");

    var check = this.NewBlock("paged.preserve.check");
    var allocate = this.NewBlock("paged.preserve.allocate");
    this._b.CondBr(hasOld, check, allocate);
    this._b.Position(check);
    this.RaiseWhen(this._b.Cmp(IrCmpPred.Ne, lo, this._b.Load(IrType.I32, bounds.Lo[0])),
      9, "paged.preserve.shape");
    this._b.Br(allocate);
    this._b.Position(allocate);

    var bytes = this.ArrayBytes(size, arr);
    var prefix = paged ? "rt_ems_" : "rt_huge_";
    var fresh = this._b.Call(IrType.I16, this.RuntimeFn(prefix + "alloc", IrType.I16, IrType.I32), bytes);
    this._b.Call(IrType.Void, this.RuntimeFn(prefix + "zero", IrType.Void, IrType.I16, IrType.I32), fresh, bytes);

    var copy = this.NewBlock("paged.preserve.copy");
    var done = this.NewBlock("paged.preserve.done");
    this._b.CondBr(hasOld, copy, done);
    this._b.Position(copy);
    var oldSize = this._b.Load(IrType.I32, bounds.Size[0]);
    var kept = this._b.Select(this._b.Cmp(IrCmpPred.Ult, oldSize, size), oldSize, size);
    this._b.Call(IrType.Void, this.RuntimeFn(prefix + "copy", IrType.Void, IrType.I16, IrType.I16, IrType.I32),
      old, fresh, this.ArrayBytes(kept, arr));
    this._b.Call(IrType.Void, this.RuntimeFn(prefix + "free", IrType.Void, IrType.I16), old);
    this._b.Br(done);
    this._b.Position(done);

    this._b.Store(fresh, storage);
    if (paged)
      this._b.Store(this._b.Call(IrType.I16, this.RuntimeFn("rt_ems_frame", IrType.I16)), descriptor.Segment);
    this._b.Store(lo, bounds.Lo[0]);
    this._b.Store(size, bounds.Size[0]);
  }

  /// <summary>
  /// <c>ERASE</c> gives the storage back and leaves the descriptor empty - it does not zero-fill, as
  /// erasing a static array does, because the memory is no longer the program's.
  /// </summary>
  private void LowerPagedErase(VariableSymbol symbol, ArrayType arr) {
    this.RequirePagedArrayShape(symbol, arr);
    var descriptor = this.PagedDescriptor(symbol);
    switch (symbol.ArrayClass) {
      case ArrayClass.Huge:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_huge_free", IrType.Void, IrType.I16),
          this._b.Load(IrType.I16, descriptor.Segment));
        this._b.Store(new IrConstantInt(IrType.I16, 0), descriptor.Segment);
        return;
      case ArrayClass.Virtual:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_ems_free", IrType.Void, IrType.I16),
          this._b.Load(IrType.I16, descriptor.Handle));
        this._b.Store(new IrConstantInt(IrType.I16, 0), descriptor.Handle);
        this._b.Store(new IrConstantInt(IrType.I16, 0), descriptor.Segment);
        return;
      default:
        // EMS/XMS have no arm in the direct emitter's EmitErase and fall through to the conventional
        // reclaim, which reads an HV descriptor as a heap block. See the type comment.
        throw new IrLoweringException(
          $"ERASE of the {symbol.ArrayClass} array {symbol.Name} (the direct path reclaims it as a heap block)");
    }
  }

  /// <summary>
  /// One element of a memory-model array, as the far pointer a load or a store goes straight through.
  ///
  /// <para>
  /// The 32-bit byte offset is taken apart into its two 16-bit halves and recombined exactly as the
  /// direct emitter's <c>SHR AX,n / SHL DX,16-n / OR AX,DX</c> does. Doing the shift at 32 bits would
  /// be the same value and would not select: a pair shift is one bit per step and the selector caps it
  /// at eight, which a shift of fourteen is not. Both spellings drop everything above bit 19 (HUGE) or
  /// bit 17 (paged), which is the wrap the machine has and no allocation can reach anyway.
  /// </para>
  /// </summary>
  private (IrValue Address, PbType Element) PagedElementAddress(HirArrayElementAccess access) {
    var symbol = access.Target;
    var arr = access.Type;
    this.RequirePagedArrayShape(symbol, arr);
    if (access.BoundsSource != HirArrayBoundsSource.Descriptor || access.Subscripts.Count != arr.Rank)
      throw new IrLoweringException($"{symbol.ArrayClass} array HIR rank mismatch");
    if (access.CheckBounds)
      throw new IrLoweringException($"{symbol.ArrayClass} array HIR unexpectedly requests a bounds check");

    // The descriptor is this function's own storage, so an access the declaration has not reached -
    // a use before the DIM, or an array declared in another function - has no segment to name.
    if (!this._pagedArrays.ContainsKey(symbol) && !this.NeedsSharedStorage(symbol))
      throw new IrLoweringException($"element of {symbol.Name} before its DIM was lowered");

    var descriptor = this.PagedDescriptor(symbol);
    var bounds = this.DynDescriptor(symbol, arr.Rank);
    var byteOffset = this.ArrayBytes(this.DescriptorFlatIndex(access, bounds), arr);
    var low = this._b.Trunc(byteOffset, IrType.I16);
    var high = this._b.Trunc(
      this._b.Binary(IrBinaryOp.LShr, byteOffset, new IrConstantInt(IrType.I32, 16)), IrType.I16);

    if (symbol.ArrayClass == ArrayClass.Huge) {
      var step = this._b.Or(
        this._b.Binary(IrBinaryOp.LShr, low, new IrConstantInt(IrType.I16, 4)),
        this._b.Shl(high, new IrConstantInt(IrType.I16, 12)));
      var segment = this._b.Add(step, this._b.Load(IrType.I16, descriptor.Segment));
      return (this._b.FarPtr(segment, this._b.And(low, new IrConstantInt(IrType.I16, 15))), arr.Element);
    }

    var page = this._b.Or(
      this._b.Binary(IrBinaryOp.LShr, low, new IrConstantInt(IrType.I16, 14)),
      this._b.Shl(high, new IrConstantInt(IrType.I16, 2)));
    var inPage = this._b.And(low, new IrConstantInt(IrType.I16, 0x3FFF));
    this.MapEmsWindow(this._b.Load(IrType.I16, descriptor.Handle), page);
    return (this._b.FarPtr(this._b.Load(IrType.I16, descriptor.Segment), inPage), arr.Element);
  }

  /// <summary>
  /// Brings the 16 KiB page pair holding the element into the EMS frame, unless it is already there.
  ///
  /// <para>
  /// The cache is GLOBAL because the frame is: every paged array in the image shares one window, so
  /// the test has to cover which HANDLE is mapped as well as which page. Skipping the remap when both
  /// agree is sound in either direction - the only things that change the window are these two cells'
  /// own writers and the runtime routines that reset them, and a call between two accesses
  /// invalidates every cached load the optimizer holds.
  /// </para>
  /// </summary>
  private void MapEmsWindow(IrValue handle, IrValue page) {
    var currentPage = this.RuntimeCell("rt_ems_curpage", IrType.I16);
    var currentHandle = this.RuntimeCell("rt_ems_curhnd", IrType.I16);
    var stale = this._b.Or(
      this._b.Cmp(IrCmpPred.Ne, page, this._b.Load(IrType.I16, currentPage)),
      this._b.Cmp(IrCmpPred.Ne, handle, this._b.Load(IrType.I16, currentHandle)));

    var remap = this.NewBlock("ems.remap");
    var mapped = this.NewBlock("ems.mapped");
    this._b.CondBr(stale, remap, mapped);
    this._b.Position(remap);
    this._b.Store(page, currentPage);
    this._b.Store(handle, currentHandle);
    this._b.Call(IrType.Void, this.RuntimeFn("rt_ems_map2", IrType.Void, IrType.I16, IrType.I16), handle, page);
    this._b.Br(mapped);
    this._b.Position(mapped);
  }

  /// <summary>
  /// <c>FRE(-11)</c>: how many EMS bytes are unallocated, which only the EMM can say. It is here
  /// rather than with the other intrinsics because it is the same subject - it is how a program checks
  /// that a VIRTUAL array really went to EMS, which is exactly what DIFF17 asserts.
  ///
  /// <para>
  /// Every OTHER spelling asks <c>rt_fre</c> about pbc's own memory: -1 the array heap, -2 the stack,
  /// any other number the string space. A STRING argument is a handle the call RELEASES, which is
  /// what <c>FRE("")</c> means: compact the heap and report the string space. The figures are pbc's,
  /// not PBC 3.50's (docs/QUIRKS.md), because a program uses them to decide whether an allocation fits.
  /// </para>
  /// </summary>
  private IrValue LowerFre(CallOrIndexExpr call) {
    // the same shape the direct emitter matches on: a literal, or a negated literal
    var isEms = call.Arguments is [{ } argument]
      && argument is IntegerLiteralExpr { Value: -11 }
        or UnaryExpr { Op: UnaryOp.Negate, Operand: IntegerLiteralExpr { Value: 11 } };
    if (isEms)
      return this.Coerce(this._b.Call(IrType.I32, this.RuntimeFn("rt_ems_fre", IrType.I32)),
        PbType.Long, this._model.TypeOf(call));

    // pbc's own memory, not PBC 3.50's figures (#973, docs/QUIRKS.md): -1 the array heap, -2 the
    // stack, anything else - a string among it - the free string space
    IrValue kind = new IrConstantInt(IrType.I16, 0);
    foreach (var other in call.Arguments)
      if (this._model.TypeOf(other) is StringType or FlexType)
        this._b.Call(IrType.Void, this.RuntimeFn("rt_str_free", IrType.Void, IrType.Ptr),
          this.LowerStringExpr(other));               // FRE(s$) consumes the handle it is given
      else
        kind = this.Coerce(this.LowerExpr(other), this._model.TypeOf(other), PbType.Integer);
    return this.Coerce(this._b.Call(IrType.I32, this.RuntimeFn("rt_fre", IrType.I32, IrType.I16), kind),
      PbType.Long, this._model.TypeOf(call));
  }
}
