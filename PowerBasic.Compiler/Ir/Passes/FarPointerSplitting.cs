namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Gives every pointer into a dynamic array its segment, for the 16-bit DOS back end (#954).
///
/// <para>
/// The middle end sees a dynamic array as a block <c>rt_arr_alloc</c> answered and a
/// <see cref="IrType.FarPtr"/> to it, and proves what it proves about blocks, not about segments. On
/// DOS each block is a DOS block of its own, so such a pointer is two words. This pass runs once
/// behind the middle end and takes every one apart: the allocator answers a segment, an offset grows
/// along the address arithmetic, and an access names both halves through an <see cref="IrFarPtr"/>.
/// </para>
/// <para>
/// A block starts at offset 0 of its segment, so a cell that only ever holds blocks - a descriptor's
/// <c>.data</c> - is the segment word alone. Only an arena's array, which lives inside the one segment
/// at <c>rt_arrseg</c>, needs a second cell for its offset. A pointer read through an address this pass
/// cannot see to its cell (an unwind record's) is a block by the same rule.
/// </para>
/// </summary>
public sealed class FarPointerSplitting {

  /// <summary><c>rt_arr_segment(ptr) -> i16</c>: the segment a dynamic array's block is in.</summary>
  public const string SegmentOf = "rt_arr_segment";

  /// <summary><c>rt_arr_block(i16) -> ptr</c>: the block a segment names, offset 0.</summary>
  public const string BlockAt = "rt_arr_block";

  private readonly record struct Halves(IrValue Segment, IrValue Offset);
  private readonly record struct Cell(IrValue Segment, IrValue? Offset);

  private readonly IrModule _module;
  private readonly HashSet<IrValue> _displaced = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrValue, Halves> _halves = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrValue, Cell> _cells = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// What each rewritten value became. A recorded half may name a value rewritten after it was
  /// recorded, as the segment of <c>rt_arr_block(rt_arr_segment(p))</c> does.
  /// </summary>
  private readonly Dictionary<IrValue, IrValue> _replacements = new(ReferenceEqualityComparer.Instance);

  private FarPointerSplitting(IrModule module) => this._module = module;

  /// <summary>Splits every far pointer of <paramref name="module"/>; false with a reason for a shape it has no split for.</summary>
  public static bool TryRun(IrModule module, out string? reason) {
    ArgumentNullException.ThrowIfNull(module);
    try {
      new FarPointerSplitting(module).Run();
      reason = null;
      return true;
    } catch (NotSupportedException e) {
      reason = e.Message;
      return false;
    }
  }

  private static IrConstantInt Zero => new(IrType.I16, 0);
  private static bool IsFar(IrValue value) => value.Type.IsFarPointer;
  private static bool IsFarCell(IrValue value)
    => value is IrAlloca { Allocated.IsFarPointer: true } or IrGlobalVariable { ValueType.IsFarPointer: true };
  private static string? NameOf(IrInstruction instruction) => instruction is IrCall { Callee: IrFunction callee } ? callee.Name : null;

  private void Run() {
    var functions = this._module.Functions.Where(function => !function.IsDeclaration).ToList();
    foreach (var function in functions)
      if (function.Parameters.Any(IsFar) || function.ReturnType.IsFarPointer)
        throw new NotSupportedException($"{function.Name} passes a dynamic array's address in its signature");

    var instructions = functions.SelectMany(function => function.AllInstructions).ToList();
    this.FindDisplaced(instructions);
    foreach (var cell in instructions.OfType<IrAlloca>().Concat<IrValue>(this._module.Globals).Where(IsFarCell).ToList())
      this._cells[cell] = this.SplitCell(cell);

    var far = instructions.Where(IsFar).ToList();
    foreach (var value in far)
      this.HalvesOf(value);
    foreach (var user in instructions)
      if (!IsFar(user))
        this.RewriteUser(user);

    foreach (var value in far)
      value.DropOperandUses();
    foreach (var value in far)
      value.Parent!.Remove(value);
    foreach (var cell in this._cells.Keys)
      switch (cell) {
        case IrAlloca alloca:
          alloca.ReplaceAllUsesWith(this._cells[cell].Segment);      // its address, held in an unwind record
          alloca.Parent!.Remove(alloca);
          break;
        case IrGlobalVariable global:
          global.ReplaceAllUsesWith(this._cells[cell].Segment);
          this._module.RemoveGlobal(global);
          break;
      }
    foreach (var name in new[] { SegmentOf, BlockAt, "rt_arr_alloc", "rt_arr_alloc_nz", "rt_arr_alloc_ptr", "rt_arr_realloc",
        "rt_arr_realloc_ptr", "rt_arr_free", "rt_arr_free_ptr" })
      if (this._module.FindFunction(name) is { IsDeclaration: true, HasNoUsers: true } unused)
        this._module.RemoveFunction(unused);
  }

  /// <summary>Finds the pointers, and the cells holding them, that need not be the start of a block.</summary>
  private void FindDisplaced(List<IrInstruction> instructions) {
    var work = new Stack<IrValue>();
    void Mark(IrValue value) {
      if (this._displaced.Add(value))
        work.Push(value);
    }
    foreach (var instruction in instructions)
      if (IsFar(instruction) && (instruction is IrGep or IrCast || NameOf(instruction) == "rt_arena_alloc"))
        Mark(instruction);
    while (work.TryPop(out var value))
      foreach (var user in value.Users)
        switch (user) {
          case IrPhi or IrSelect:
            Mark(user);
            break;
          case IrStore store when ReferenceEquals(store.Value, value):
            if (!IsFarCell(store.Pointer))
              throw new NotSupportedException("an address inside a dynamic array is stored outside its descriptor");
            Mark(store.Pointer);
            break;
          case IrLoad load when IsFarCell(value) && ReferenceEquals(load.Pointer, value):
            Mark(load);
            break;
        }
  }

  private Cell SplitCell(IrValue cell) {
    var displaced = this._displaced.Contains(cell);
    if (cell is IrAlloca alloca) {
      IrAlloca Word(string? name) => alloca.Parent!.InsertBefore(
        new IrAlloca(IrType.I16) { Count = alloca.Count, IsSourceVariable = alloca.IsSourceVariable, Name = name }, alloca);
      return new(Word(alloca.Name), displaced ? Word(alloca.Name + ".ofs") : null);
    }

    var global = (IrGlobalVariable)cell;
    IrGlobalVariable Named(string name)
      => new(name, IrType.I16) { Count = global.Count, IsZeroInitialized = global.IsZeroInitialized };
    // the old cell goes once its last user is rewritten; until then both carry the name
    return new(this._module.AddGlobal(Named(global.Name)), displaced ? this._module.AddGlobal(Named(global.Name + ".ofs")) : null);
  }

  private Halves HalvesOf(IrValue value) {
    if (value is IrNullPtr or IrConstantInt { IsZero: true })
      return new(Zero, Zero);
    if (this._halves.TryGetValue(value, out var known))
      return new(this.Current(known.Segment), this.Current(known.Offset));
    if (value is IrPhi phi)
      return this.SplitPhi(phi);
    var at = value as IrInstruction ?? throw new NotSupportedException($"a far pointer that is a {value.GetType().Name}");
    return this._halves[value] = this.Split(at);
  }

  private IrValue Current(IrValue value) {
    while (this._replacements.TryGetValue(value, out var replacement))
      value = replacement;
    return value;
  }

  private Halves SplitPhi(IrPhi phi) {
    var segment = phi.Parent!.AppendPhi(new IrPhi(IrType.I16));
    var offset = this._displaced.Contains(phi) ? phi.Parent!.AppendPhi(new IrPhi(IrType.I16)) : null;
    var halves = this._halves[phi] = new(segment, offset ?? (IrValue)Zero);
    for (var i = 0; i < phi.IncomingBlocks.Count; ++i) {
      var incoming = this.HalvesOf(phi.Operands[i]);
      segment.AddIncoming(incoming.Segment, phi.IncomingBlocks[i]);
      offset?.AddIncoming(incoming.Offset, phi.IncomingBlocks[i]);
    }
    return halves;
  }

  private Halves Split(IrInstruction value) {
    var block = value.Parent!;
    T Before<T>(T instruction) where T : IrInstruction => block.InsertBefore(instruction, value);
    IrValue HeapSegment() => Before(new IrLoad(IrType.I16,
      this._module.FindGlobal("rt_arrseg") ?? this._module.AddGlobal(new IrGlobalVariable("rt_arrseg", IrType.I16))));

    switch (value) {
      case IrLoad load when this._cells.TryGetValue(load.Pointer, out var cell):
        return new(Before(new IrLoad(IrType.I16, cell.Segment)),
          cell.Offset is null ? Zero : Before(new IrLoad(IrType.I16, cell.Offset)));
      case IrLoad load:
        return new(Before(new IrLoad(IrType.I16, load.Pointer)), Zero);
      case IrSelect select: {
        var (whenTrue, whenFalse) = (this.HalvesOf(select.IfTrue), this.HalvesOf(select.IfFalse));
        return new(Before(new IrSelect(select.Condition, whenTrue.Segment, whenFalse.Segment)),
          this._displaced.Contains(select) ? Before(new IrSelect(select.Condition, whenTrue.Offset, whenFalse.Offset)) : Zero);
      }
      case IrGep gep: {
        var start = this.HalvesOf(gep.BasePtr);
        IrValue step = AddressOffsetNarrowing.Narrowed(gep.ByteOffset, value, IrType.I16, new(ReferenceEqualityComparer.Instance));
        var stride = gep.ElementType is { } element ? element.IsPointer ? 2 : (element.Bits + 7) / 8 : 1;
        if (stride != 1)
          step = step is IrConstantInt index
            ? new IrConstantInt(IrType.I16, unchecked((short)(index.Value * stride)))
            : Before(new IrBinary(IrBinaryOp.Mul, step, new IrConstantInt(IrType.I16, stride)));
        if (start.Offset is IrConstantInt { IsZero: true })
          return start with { Offset = step };
        return step is IrConstantInt { IsZero: true } ? start : start with { Offset = Before(new IrBinary(IrBinaryOp.Add, start.Offset, step)) };
      }
      case IrCast { Op: IrCastOp.BitCast } same when IsFar(same.Value):
        return this.HalvesOf(same.Value);
      case IrCall call:
        return this.SplitCall(call, NameOf(call), Before, HeapSegment);
      default:
        throw new NotSupportedException($"a far pointer made by {value.GetType().Name}");
    }
  }

  private Halves SplitCall(IrCall call, string? name, Func<IrInstruction, IrInstruction> before, Func<IrValue> heapSegment) {
    IrValue Bytes(IrValue count) => name!.EndsWith("_ptr", StringComparison.Ordinal)
      ? count is IrConstantInt known
        ? new IrConstantInt(IrType.I32, known.Value * 2)
        : before(new IrBinary(IrBinaryOp.Mul, count, new IrConstantInt(IrType.I32, 2)))
      : count;

    switch (name) {
      case "rt_arr_alloc" or "rt_arr_alloc_ptr" or "rt_arr_alloc_nz":
        return new(before(new IrCall(IrType.I16,
          this.Runtime(name == "rt_arr_alloc_nz" ? "rt_blk_alloc_nz" : "rt_blk_alloc", IrType.I16, IrType.I32), [Bytes(call.GetOperand(1))])), Zero);
      case "rt_arr_realloc" or "rt_arr_realloc_ptr": {
        var old = this.HalvesOf(call.GetOperand(1));
        return new(before(new IrCall(IrType.I16,
          this.Runtime("rt_blk_resize", IrType.I16, IrType.I16, IrType.I16, IrType.I32, IrType.I32),
          [old.Segment, old.Offset, Bytes(call.GetOperand(2)), Bytes(call.GetOperand(3))])), Zero);
      }
      case BlockAt:
        return new(call.GetOperand(1), Zero);
      case "rt_arena_alloc": {
        var offset = before(new IrCall(IrType.I16, call.Callee, [call.GetOperand(1)]));
        return new(heapSegment(), offset);
      }
      default:
        throw new NotSupportedException($"a far pointer answered by {name ?? "an indirect call"}");
    }
  }

  private void RewriteUser(IrInstruction user) {
    var block = user.Parent!;
    T Before<T>(T instruction) where T : IrInstruction => block.InsertBefore(instruction, user);
    void Replace(IrValue replacement) {
      user.ReplaceAllUsesWith(replacement);
      this._replacements.Add(user, replacement);
      Drop();
    }
    void Drop() {
      user.DropOperandUses();
      block.Remove(user);
    }

    switch (user) {
      case IrStore store when this._cells.TryGetValue(store.Pointer, out var cell): {
        var halves = this.HalvesOf(store.Value);
        Before(new IrStore(halves.Segment, cell.Segment));
        if (cell.Offset is not null)
          Before(new IrStore(halves.Offset, cell.Offset));
        Drop();
        return;
      }
      case IrStore store when IsFar(store.Value):
        store.SetOperand(0, this.HalvesOf(store.Value).Segment);
        break;                                       // its address may be far as well
      case IrCmp compare when IsFar(compare.Lhs) || IsFar(compare.Rhs): {
        var (left, right) = (this.HalvesOf(compare.Lhs), this.HalvesOf(compare.Rhs));
        IrValue result = Before(new IrCmp(compare.Pred, left.Segment, right.Segment));
        if (!(left.Offset is IrConstantInt { IsZero: true } && right.Offset is IrConstantInt { IsZero: true }))
          result = Before(new IrBinary(compare.Pred == IrCmpPred.Eq ? IrBinaryOp.And
              : compare.Pred == IrCmpPred.Ne ? IrBinaryOp.Or : throw new NotSupportedException("an ordering of far pointers"),
            result, Before(new IrCmp(compare.Pred, left.Offset, right.Offset))));
        Replace(result);
        return;
      }
      case IrCast { Op: IrCastOp.PtrToInt } cast when IsFar(cast.Value): {
        var offset = this.HalvesOf(cast.Value).Offset;
        Replace(offset is IrConstantInt constant ? new IrConstantInt(cast.Type, (ushort)constant.Value)
          : cast.Type.Bits == 16 ? Before(new IrCast(IrCastOp.BitCast, offset, cast.Type))
          : Before(new IrCast(IrCastOp.ZExt, offset, cast.Type)));
        return;
      }
      case IrCall call when NameOf(call) == SegmentOf:
        Replace(this.HalvesOf(call.GetOperand(1)).Segment);
        return;
      case IrCall call when NameOf(call) is "rt_arr_free" or "rt_arr_free_ptr": {
        var segment = this.HalvesOf(call.GetOperand(1)).Segment;
        if (segment is not IrConstantInt { IsZero: true })
          Before(new IrCall(IrType.Void, this.Runtime("rt_blk_free", IrType.Void, IrType.I16), [segment]));
        Drop();
        return;
      }
    }

    for (var index = 0; index < user.Operands.Count; ++index)
      if (IsFar(user.Operands[index]) && user.Operands[index] is not IrNullPtr) {
        var halves = this.HalvesOf(user.Operands[index]);
        user.SetOperand(index, Before(new IrFarPtr(halves.Segment, halves.Offset)));
      }
  }

  private IrFunction Runtime(string name, IrType returns, params IrType[] parameters)
    => this._module.FindFunction(name)
      ?? this._module.AddFunction(new IrFunction(name, returns, parameters.Select((type, index) => new IrArgument(type, index))));
}
