using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0331 — packs private, initialized INTEGER arrays with a proven sub-byte domain.</summary>
public static class BitsetSubstitution {

  private const int _MIN_ELEMENTS = 8;
  private const string _MEMSET = "llvm.memset.p0.i32";

  private sealed record Access(IrInstruction Instruction, IrGep? Gep) {
    public IrValue Index => this.Gep?.ByteOffset ?? new IrConstantInt(IrType.I16, 0);
    public bool IsByteOffset => this.Gep is { ElementType: null };
  }

  private sealed record Layout(int Width, bool Signed, int Count) {
    public int PerByte => 8 / this.Width;
    public int Bytes => (this.Count - 1) / this.PerByte + 1;
    public int Mask => (1 << this.Width) - 1;
  }

  private sealed record Plan(Layout Layout, List<Access> Accesses, List<IrGep> Geps, List<IrCall> Fills);

  /// <summary>Packs qualifying globals and initialized private frame arrays; returns the number packed.</summary>
  public static int Run(IrModule module) => Run(module, preserveSourceGlobalLayout: false);

  /// <summary>Packs arrays while optionally retaining source-bound storage allocated outside the IR.</summary>
  public static int Run(IrModule module, bool preserveSourceGlobalLayout) {
    ArgumentNullException.ThrowIfNull(module);
    var packed = 0;
    var opaqueGlobalAccess = module.Functions.Any(fn => fn.HasInlineAsm);
    foreach (var global in module.Globals.ToList()) {
      if (opaqueGlobalAccess || (preserveSourceGlobalLayout && IsSourceGlobal(global.Name))
          || !global.ValueType.SameStorage(IrType.I16) || global.HasConstantInitializer
          || !global.IsZeroInitialized || global.Name.StartsWith("rt_", StringComparison.Ordinal)
          || MakePlan(global, global.Count, module.OptimizeForSpeed) is not { } plan)
        continue;
      var replacement = new IrGlobalVariable(global.Name, IrType.I8) {
        Count = plan.Layout.Bytes,
        IsZeroInitialized = true,
      };
      Rewrite(plan, replacement);
      System.Diagnostics.Debug.Assert(global.HasNoUsers);
      module.RemoveGlobal(global);
      module.AddGlobal(replacement);
      ++packed;
    }

    foreach (var fn in module.Functions)
      packed += PackLocals(fn, module.OptimizeForSpeed);
    return packed;
  }

  // DOS source globals and STATIC locals resolve to cells allocated by the direct emitter.
  // Their IR layout cannot be changed independently of that emitter.
  private static bool IsSourceGlobal(string name)
    => name.StartsWith("g.", StringComparison.Ordinal) || name.StartsWith("static.", StringComparison.Ordinal);

  private static int PackLocals(IrFunction fn, bool optimizeForSpeed) {
    if (fn.Entry is not { } entry || fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;
    var changed = 0;
    foreach (var slot in entry.Instructions.OfType<IrAlloca>().ToList()) {
      if (!slot.Allocated.SameStorage(IrType.I16) || slot.EnvRole != ClosureEnvRole.None
          || MakePlan(slot, slot.Count, optimizeForSpeed) is not { } plan
          || !InitializedLocal(fn, plan))
        continue;

      var replacement = entry.InsertBefore(new IrAlloca(IrType.I8) {
        Count = plan.Layout.Bytes,
        Name = slot.Name,
        IsSourceVariable = slot.IsSourceVariable,
      }, slot);
      Rewrite(plan, replacement);
      System.Diagnostics.Debug.Assert(slot.HasNoUsers);
      slot.EraseFromParent();
      ++changed;
    }
    return changed;
  }

  private static bool InitializedLocal(IrFunction fn, Plan plan) {
    // Read-modify-write observes neighboring bits, even on a logical first store.
    // Require an explicit full initialization before every access on every invocation.
    if (fn.Entry is not { } entry || IrDominators.Build(fn) is not { } dominators)
      return false;
    var firstFill = entry.Instructions.OfType<IrCall>().FirstOrDefault(plan.Fills.Contains);
    if (firstFill is null)
      return false;
    var before = entry.Instructions.TakeWhile(i => !ReferenceEquals(i, firstFill)).ToHashSet();
    return plan.Accesses.All(a => a.Instruction.Parent is { } block
      && ReferenceEquals(block.Parent, fn) && dominators.Dominates(entry, block)
      && !before.Contains(a.Instruction));
  }

  private static Plan? MakePlan(IrValue root, int count, bool optimizeForSpeed) {
    if (count < _MIN_ELEMENTS)
      return null;

    List<Access> accesses = [];
    List<IrGep> geps = [];
    List<IrCall> fills = [];
    var knownBits = new IrKnownBitsAnalysis();
    var range = ValueRange.Of(0);
    foreach (var user in root.Users.ToList()) {
      if (Opaque(user))
        return null;
      switch (user) {
        case IrGep gep when ReferenceEquals(gep.BasePtr, root) && ValidIndex(gep, count, knownBits):
          geps.Add(gep);
          foreach (var indexed in gep.Users.ToList()) {
            if (!TryAccess(indexed, gep, accesses))
              return null;
          }
          break;
        case IrCall call when WholeArrayFill(call, root, count):
          fills.Add(call);
          if (!((IrConstantInt)call.GetOperand(2)).IsZero)
            range = range.Join(ValueRange.Of(-1));
          break;
        default:
          if (!TryAccess(user, root, accesses))
            return null;
          break;
      }
    }

    if (accesses.Count == 0)
      return null;
    var ranges = new Dictionary<IrFunction, IrRangeAnalysis?>();
    foreach (var access in accesses)
      if (access.Instruction is IrStore store)
        range = range.Join(StoreRange(store, ranges));

    var layout = ChooseLayout(range, count);
    return layout is not null && Profitable(layout, accesses, optimizeForSpeed)
      ? new(layout, accesses, geps, fills)
      : null;
  }

  private static bool ValidIndex(IrGep gep, int count, IrKnownBitsAnalysis knownBits) {
    var offset = gep.ByteOffset;
    if (!offset.Type.IsInteger || offset.Type.Bits < 8)
      return false;
    if (gep.ElementType is { } element && !element.SameStorage(IrType.I16))
      return false;
    if (gep.ElementType is null && !knownBits.For(offset).AreZero(1))
      return false;
    if (offset is IrConstantInt constant) {
      var index = constant.ZeroExtended >> (gep.ElementType is null ? 1 : 0);
      return index < (ulong)count;
    }
    return true;
  }

  private static bool TryAccess(IrInstruction instruction, IrValue pointer, List<Access> accesses) {
    if (Opaque(instruction))
      return false;
    switch (instruction) {
      case IrLoad load when ReferenceEquals(load.Pointer, pointer) && load.Type.SameStorage(IrType.I16):
      case IrStore { Value.Type: var type } store when ReferenceEquals(store.Pointer, pointer)
                                                        && type.SameStorage(IrType.I16):
        accesses.Add(new(instruction, pointer as IrGep));
        return true;
      default:
        return false;
    }
  }

  internal static bool BooleanStore(IrStore store, Dictionary<IrFunction, IrRangeAnalysis?> ranges) {
    if (!store.Value.Type.SameStorage(IrType.I16))
      return false;
    if (store.Value is IrConstantInt constant)
      return constant.ZeroExtended is 0 or 0xffff;

    var block = store.Parent;
    var function = block?.Parent;
    if (block is null || function is null)
      return false;
    if (!ranges.TryGetValue(function, out var analysis)) {
      analysis = IrRangeAnalysis.Build(function);
      ranges.Add(function, analysis);
    }
    if (analysis is null)
      return false;

    var range = analysis.RangeAt(store.Value, block);
    return !range.IsEmpty && range.Lo >= -1 && range.Hi <= 0;
  }

  private static ValueRange StoreRange(IrStore store, Dictionary<IrFunction, IrRangeAnalysis?> ranges) {
    if (store.Value is IrConstantInt constant)
      return ValueRange.Of(unchecked((short)constant.ZeroExtended));

    var block = store.Parent;
    var fn = block?.Parent;
    if (block is null || fn is null)
      return ValueRange.Top;
    if (!ranges.TryGetValue(fn, out var analysis)) {
      analysis = IrRangeAnalysis.Build(fn);
      ranges.Add(fn, analysis);
    }
    if (analysis is null)
      return ValueRange.Top;

    var range = analysis.RangeAt(store.Value, block);
    if (range.IsEmpty || range.IsTop)
      return ValueRange.Top;
    if (store.Value.Type.Signed || range.Hi <= short.MaxValue)
      return range;
    // Signedness of the store is not a storage distinction. Normalize the complete
    // unsigned interval only when it does not cross the word's sign boundary.
    return range.Lo >= 32768 && range.Hi <= ushort.MaxValue
      ? new(range.Lo - 65536, range.Hi - 65536)
      : ValueRange.Top;
  }

  private static Layout? ChooseLayout(ValueRange range, int count) {
    var signed = range.Lo < 0;
    foreach (var width in new[] { 1, 2, 4 }) {
      var limit = 1 << (signed ? width - 1 : width);
      if (range.Lo >= (signed ? -limit : 0) && range.Hi < limit)
        return new(width, signed, count);
    }
    return null;
  }

  private static bool Profitable(Layout layout, List<Access> accesses, bool optimizeForSpeed) {
    var saved = (long)layout.Count * 2 - layout.Bytes;
    var loops = new Dictionary<IrFunction, IrLoopAnalysis>();
    foreach (var access in accesses) {
      var block = access.Instruction.Parent!;
      var fn = block.Parent!;
      if (!loops.TryGetValue(fn, out var analysis)) {
        analysis = IrLoopAnalysis.Build(fn, IrDominators.Build(fn));
        loops.Add(fn, analysis);
      }
      var depth = analysis.LoopFor(block)?.Depth ?? 0;
      var charge = access.Index is IrConstantInt
        ? access.Instruction is IrStore ? 4 : 2
        : access.Instruction is IrStore ? 10 : 6;
      saved -= (long)charge * (1 << (Math.Min(depth, 4) * 2)) * (optimizeForSpeed ? 2 : 1);
      if (saved < 0)
        return false;
    }
    return true;
  }

  internal static bool WholeArrayZero(IrCall call, IrValue global, int count) {
    if (call.Callee is not IrFunction { Name: _MEMSET } || !call.Type.IsVoid || call.ArgCount != 4)
      return false;

    var args = call.Args.ToArray();
    return ReferenceEquals(args[0], global)
           && args[1] is IrConstantInt fill && fill.Type.SameStorage(IrType.I8) && fill.IsZero
           && args[2] is IrConstantInt bytes && bytes.Type.SameStorage(IrType.I32)
              && bytes.ZeroExtended == (ulong)count * 2UL
           && args[3] is IrConstantInt volatility && volatility.Type.IsBool && volatility.IsZero;
  }

  private static bool WholeArrayFill(IrCall call, IrValue root, int count) {
    if (call.Callee is not IrFunction { Name: _MEMSET } || !call.Type.IsVoid || call.ArgCount != 4)
      return false;

    var args = call.Args.ToArray();
    return ReferenceEquals(args[0], root)
           && args[1] is IrConstantInt fill && fill.Type.SameStorage(IrType.I8)
              && fill.ZeroExtended is 0 or 255
           && args[2] is IrConstantInt bytes && bytes.Type.SameStorage(IrType.I32)
              && bytes.ZeroExtended == (ulong)count * 2UL
           && args[3] is IrConstantInt volatility && volatility.Type.IsBool && volatility.IsZero;
  }

  private static bool Opaque(IrInstruction instruction)
    => instruction.Parent?.Parent is null or { HasErrorHandler: true } or { HasInlineAsm: true };

  private static void Rewrite(Plan plan, IrValue packed) {
    foreach (var access in plan.Accesses) {
      var index = LogicalIndex(access);
      var layout = plan.Layout;
      switch (access.Instruction) {
        case IrLoad load when layout is { Width: 1, Signed: true }:
          RewriteBooleanLoad(load, packed, index);
          break;
        case IrStore store when layout is { Width: 1, Signed: true }:
          RewriteBooleanStore(store, packed, index);
          break;
        case IrLoad load:
          RewriteLoad(load, packed, index, layout);
          break;
        case IrStore store:
          RewriteStore(store, packed, index, layout);
          break;
      }
    }

    foreach (var fill in plan.Fills) {
      fill.SetOperand(1, packed);
      fill.SetOperand(3, new IrConstantInt(fill.GetOperand(3).Type, plan.Layout.Bytes));
    }
    foreach (var gep in plan.Geps)
      if (gep.HasNoUsers)
        gep.EraseFromParent();
  }

  private static IrValue LogicalIndex(Access access) {
    var index = access.Index;
    if (!access.IsByteOffset)
      return index;
    if (index is IrConstantInt constant)
      return new IrConstantInt(index.Type, (long)(constant.ZeroExtended >> 1));
    return access.Instruction.Parent!.InsertBefore(
      new IrBinary(IrBinaryOp.LShr, index, new IrConstantInt(index.Type, 1)), access.Instruction);
  }

  private static void RewriteLoad(IrLoad load, IrValue packed, IrValue index, Layout layout) {
    var block = load.Parent!;
    var (address, shift) = AddressAndShift(block, load, packed, index, layout);
    var bits = block.InsertBefore(new IrLoad(IrType.I8, address), load);
    var widened = block.InsertBefore(new IrCast(IrCastOp.ZExt, bits, load.Type), load);
    var shifted = block.InsertBefore(new IrBinary(IrBinaryOp.LShr, widened, shift), load);
    IrValue decoded = block.InsertBefore(
      new IrBinary(IrBinaryOp.And, shifted, new IrConstantInt(load.Type, layout.Mask)), load);
    if (layout.Signed) {
      // (field xor sign) - sign extends the low field to a full word without an odd-width IR type.
      var sign = new IrConstantInt(load.Type, 1 << (layout.Width - 1));
      decoded = block.InsertBefore(new IrBinary(IrBinaryOp.Xor, decoded, sign), load);
      decoded = block.InsertBefore(new IrBinary(IrBinaryOp.Sub, decoded, sign), load);
    }
    load.ReplaceAllUsesWith(decoded);
    load.EraseFromParent();
  }

  private static void RewriteStore(IrStore store, IrValue packed, IrValue index, Layout layout) {
    var block = store.Parent!;
    var (address, shift) = AddressAndShift(block, store, packed, index, layout);
    var type = store.Value.Type;
    var mask = new IrConstantInt(type, layout.Mask);
    var shiftedMask = block.InsertBefore(new IrBinary(IrBinaryOp.Shl, mask, shift), store);
    var clearMask = block.InsertBefore(
      new IrBinary(IrBinaryOp.Xor, shiftedMask, new IrConstantInt(type, 255)), store);
    var old = block.InsertBefore(new IrLoad(IrType.I8, address), store);
    var widened = block.InsertBefore(new IrCast(IrCastOp.ZExt, old, type), store);
    var cleared = block.InsertBefore(new IrBinary(IrBinaryOp.And, widened, clearMask), store);
    var selected = block.InsertBefore(new IrBinary(IrBinaryOp.And, store.Value, mask), store);
    var shifted = block.InsertBefore(new IrBinary(IrBinaryOp.Shl, selected, shift), store);
    var merged = block.InsertBefore(new IrBinary(IrBinaryOp.Or, cleared, shifted), store);
    var narrowed = block.InsertBefore(new IrCast(IrCastOp.Trunc, merged, IrType.I8), store);
    block.InsertBefore(new IrStore(narrowed, address), store);
    store.EraseFromParent();
  }

  private static (IrValue Address, IrValue Shift) AddressAndShift(IrBasicBlock block, IrInstruction anchor,
      IrValue packed, IrValue index, Layout layout) {
    var type = anchor is IrLoad load ? load.Type : ((IrStore)anchor).Value.Type;
    if (index is IrConstantInt constant) {
      var element = constant.ZeroExtended;
      var offset = element / (ulong)layout.PerByte;
      return (
        offset == 0 ? packed : block.InsertBefore(
          new IrGep(packed, new IrConstantInt(index.Type, (long)offset), IrType.I8), anchor),
        new IrConstantInt(type, (long)(element % (ulong)layout.PerByte) * layout.Width)
      );
    }

    var byteShift = layout.Width switch { 1 => 3, 2 => 2, _ => 1 };
    var byteIndex = block.InsertBefore(
      new IrBinary(IrBinaryOp.LShr, index, new IrConstantInt(index.Type, byteShift)), anchor);
    IrValue field = block.InsertBefore(
      new IrBinary(IrBinaryOp.And, index, new IrConstantInt(index.Type, layout.PerByte - 1)), anchor);
    if (layout.Width > 1)
      field = block.InsertBefore(new IrBinary(
        IrBinaryOp.Shl, field, new IrConstantInt(index.Type, layout.Width == 2 ? 1 : 2)), anchor);
    if (!field.Type.SameStorage(type))
      field = block.InsertBefore(new IrCast(
        field.Type.Bits > type.Bits ? IrCastOp.Trunc : IrCastOp.ZExt, field, type), anchor);
    return (block.InsertBefore(new IrGep(packed, byteIndex, IrType.I8), anchor), field);
  }

  // O0155 bit planes reuse the Boolean packing at their own word or byte storage width.
  internal static void RewriteLoad(IrLoad load, IrValue packed, IrValue index)
    => RewriteBooleanLoad(load, packed, index);

  internal static void RewriteStore(IrStore store, IrValue packed, IrValue index)
    => RewriteBooleanStore(store, packed, index);

  internal static void RewriteZeroFill(IrCall call, IrValue packed) {
    call.SetOperand(1, packed);                       // operand zero is the callee
    call.SetOperand(3, new IrConstantInt(call.GetOperand(3).Type, (long)PackedCount(packed) * (PackedType(packed).Bits / 8)));
  }

  private static IrType PackedType(IrValue packed) => packed switch {
    IrGlobalVariable global => global.ValueType,
    IrAlloca slot => slot.Allocated,
    _ => throw new ArgumentException("expected packed array storage", nameof(packed)),
  };

  private static int PackedCount(IrValue packed) => packed switch {
    IrGlobalVariable global => global.Count,
    IrAlloca slot => slot.Count,
    _ => throw new ArgumentException("expected packed array storage", nameof(packed)),
  };

  private static void RewriteBooleanLoad(IrLoad load, IrValue packed, IrValue index) {
    var block = load.Parent!;
    var (address, mask) = AddressAndMask(block, load, packed, index);
    var type = PackedType(packed);
    var bits = block.InsertBefore(new IrLoad(type, address), load);
    var selected = block.InsertBefore(new IrBinary(IrBinaryOp.And, bits, mask), load);
    var set = block.InsertBefore(new IrCmp(IrCmpPred.Ne, selected, new IrConstantInt(type, 0)), load);
    var widened = block.InsertBefore(new IrCast(IrCastOp.ZExt, set, load.Type), load);
    var boolean = block.InsertBefore(new IrBinary(IrBinaryOp.Sub, new IrConstantInt(load.Type, 0), widened), load);
    load.ReplaceAllUsesWith(boolean);
    load.EraseFromParent();
  }

  private static void RewriteBooleanStore(IrStore store, IrValue packed, IrValue index) {
    var block = store.Parent!;
    var (address, mask) = AddressAndMask(block, store, packed, index);
    var type = PackedType(packed);
    var old = block.InsertBefore(new IrLoad(type, address), store);
    IrValue value;
    if (store.Value is IrConstantInt constant) {
      value = constant.ZeroExtended != 0
        ? block.InsertBefore(new IrBinary(IrBinaryOp.Or, old, mask), store)
        : block.InsertBefore(new IrBinary(IrBinaryOp.And, old,
            block.InsertBefore(new IrBinary(IrBinaryOp.Xor, mask, new IrConstantInt(type, (1L << type.Bits) - 1)), store)), store);
    } else {
      var invertedMask = block.InsertBefore(
        new IrBinary(IrBinaryOp.Xor, mask, new IrConstantInt(type, (1L << type.Bits) - 1)), store);
      var cleared = block.InsertBefore(new IrBinary(IrBinaryOp.And, old, invertedMask), store);
      IrValue narrowed = store.Value.Type == type
        ? store.Value
        : store.Value.Type.Bits == type.Bits
          ? block.InsertBefore(new IrCast(IrCastOp.BitCast, store.Value, type), store)
          : block.InsertBefore(new IrCast(IrCastOp.Trunc, store.Value, type), store);
      var selected = block.InsertBefore(new IrBinary(IrBinaryOp.And, narrowed, mask), store);
      value = block.InsertBefore(new IrBinary(IrBinaryOp.Or, cleared, selected), store);
    }
    block.InsertBefore(new IrStore(value, address), store);
    store.EraseFromParent();
  }

  private static (IrValue Address, IrValue Mask) AddressAndMask(IrBasicBlock block, IrInstruction anchor,
      IrValue packed, IrValue index) {
    var type = PackedType(packed);
    var width = type.Bits;
    var shift = width == 16 ? 4 : 3;
    if (index is IrConstantInt constant) {
      var element = constant.ZeroExtended;
      return (
        element < (ulong)width ? packed : block.InsertBefore(new IrGep(packed,
          new IrConstantInt(index.Type, (long)(element >> shift)), type), anchor),
        new IrConstantInt(type, 1 << (int)(element & (ulong)(width - 1)))
      );
    }

    var wordIndex = block.InsertBefore(new IrBinary(IrBinaryOp.LShr, index, new IrConstantInt(index.Type, shift)), anchor);
    var bitIndex = block.InsertBefore(new IrBinary(IrBinaryOp.And, index, new IrConstantInt(index.Type, width - 1)), anchor);
    var wideMask = block.InsertBefore(new IrBinary(IrBinaryOp.Shl, new IrConstantInt(index.Type, 1), bitIndex), anchor);
    IrValue mask = index.Type.Bits == width
      ? wideMask
      : block.InsertBefore(new IrCast(IrCastOp.Trunc, wideMask, type), anchor);
    return (block.InsertBefore(new IrGep(packed, wordIndex, type), anchor), mask);
  }
}
