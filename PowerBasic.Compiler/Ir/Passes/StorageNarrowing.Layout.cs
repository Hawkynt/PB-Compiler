using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

public static partial class StorageNarrowing {

  private sealed record ElementAccess(IrGep Address, IrValue Index);

  private sealed record StorageLayout(List<ElementAccess> Elements, List<IrInstruction> Accesses);

  /// <summary>Narrows shared storage only under the explicit whole-module layout contract.</summary>
  public static int RunGlobals(IrModule module, int minimumIntegerBits = 16) {
    ArgumentNullException.ThrowIfNull(module);
    if (minimumIntegerBits is not (8 or 16 or 32 or 64))
      throw new ArgumentOutOfRangeException(nameof(minimumIntegerBits));
    if (!module.OwnsGlobalStorageLayout || module.ProcedureLoweringDeclines.Count != 0
        || module.Functions.Any(fn => fn.HasInlineAsm || fn.HasErrorHandler))
      return 0;

    var changed = 0;
    foreach (var global in module.Globals.ToArray()) {
      if (!global.IsZeroInitialized || global.HasConstantInitializer || global.HasNoUsers
          || IsRuntimeName(global.Name)
          || global.Name.StartsWith(".", StringComparison.Ordinal)
          || !CanNarrowLayout(global.ValueType, global.Count, minimumIntegerBits))
        continue;

      // A new cache per candidate: an earlier rewrite may have replaced operands in this function.
      var analyses = new Dictionary<IrFunction, IrRangeAnalysis>();
      IrRangeAnalysis? Ranges(IrInstruction instruction) {
        if (instruction.Parent?.Parent is not { } fn || !ReferenceEquals(fn.Module, module))
          return null;
        if (analyses.TryGetValue(fn, out var cached))
          return cached;
        if (IrRangeAnalysis.Build(fn) is not { } ranges)
          return null;
        analyses.Add(fn, ranges);
        return ranges;
      }

      if (!TryLayout(global, global.ValueType, global.Count, Ranges, out var layout))
        continue;
      var type = ProveStorage(global.ValueType, layout, Ranges, minimumIntegerBits);
      if (type.SameStorage(global.ValueType))
        continue;

      var replacement = new IrGlobalVariable(global.Name, type) { Count = global.Count };
      RewriteLayout(global, replacement, type, layout);
      module.RemoveGlobal(global);
      module.AddGlobal(replacement);
      ++changed;
    }
    return changed;
  }

  private static int NarrowArrays(IrFunction fn, IrRangeAnalysis ranges, int minimumIntegerBits) {
    if (HasRawAddressObservation(fn))
      return 0;
    var changed = 0;
    foreach (var array in fn.Entry!.Instructions.OfType<IrAlloca>().ToArray()) {
      if (array.Count <= 1 || array.EnvRole != ClosureEnvRole.None || array.HasNoUsers
          || !CanNarrowLayout(array.Allocated, array.Count, minimumIntegerBits))
        continue;

      // Range facts are invalidated by each rewrite, including newly inserted load extensions.
      var facts = changed == 0 ? ranges : IrRangeAnalysis.Build(fn);
      IrRangeAnalysis? Ranges(IrInstruction instruction)
        => ReferenceEquals(instruction.Parent?.Parent, fn) ? facts : null;

      if (!TryLayout(array, array.Allocated, array.Count, Ranges, out var layout))
        continue;
      var type = ProveStorage(array.Allocated, layout, Ranges, minimumIntegerBits);
      if (type.SameStorage(array.Allocated))
        continue;

      var replacement = array.Parent!.InsertBefore(new IrAlloca(type) {
        Count = array.Count, Name = array.Name, IsSourceVariable = array.IsSourceVariable,
      }, array);
      RewriteLayout(array, replacement, type, layout);
      array.EraseFromParent();
      ++changed;
    }
    return changed;
  }

  internal static bool IsRuntimeName(string name)
    => name.StartsWith("rt_", StringComparison.OrdinalIgnoreCase)
       || name.StartsWith("rt.", StringComparison.OrdinalIgnoreCase);

  // The use-list proof is insufficient when the program can form an independent physical address.
  internal static bool HasRawAddressObservation(IrFunction fn)
    => fn.HasInlineAsm || fn.HasErrorHandler || fn.AllInstructions.Any(instruction =>
      instruction is IrFarPtr or IrCast { Op: IrCastOp.IntToPtr or IrCastOp.PtrToInt }
      || instruction is IrCall call && (call.Callee is not IrFunction callee
        || IsRawMemoryRoutine(callee.Name)));

  private static bool IsRawMemoryRoutine(string name)
    => name.StartsWith("rt_peek", StringComparison.OrdinalIgnoreCase)
       || name.StartsWith("rt_poke", StringComparison.OrdinalIgnoreCase)
       || name.StartsWith("rt_reg_", StringComparison.OrdinalIgnoreCase)
       || name.Equals("rt_interrupt", StringComparison.OrdinalIgnoreCase)
       || name.Equals("rt_varseg", StringComparison.OrdinalIgnoreCase);

  private static bool CanNarrowLayout(IrType type, int count, int minimumIntegerBits)
    => (type.IsInteger && type.Bits > minimumIntegerBits && type.Bits is 16 or 32 or 64
        || type.IsIeeeFloat && type.Bits is 64 or 80)
       && count > 0 && IrAliasAnalysis.StorageBytes(type) is { } width
       // Keep both old and new object sizes representable even on a 16-bit address target.
       && (long)count * width <= ushort.MaxValue;

  private static bool TryLayout(IrValue root, IrType type, int count,
      Func<IrInstruction, IrRangeAnalysis?> ranges, out StorageLayout layout) {
    layout = new([], []);
    var width = IrAliasAnalysis.StorageBytes(type)!.Value;
    foreach (var user in root.Users) {
      if (user is IrGep gep && ReferenceEquals(gep.BasePtr, root)) {
        if (ranges(gep) is not { } facts || !TryIndex(gep, type, width, count, facts, out var index))
          return false;
        layout.Elements.Add(new(gep, index));
        foreach (var access in gep.Users) {
          if (!IsElementAccess(access, gep, type) || ranges(access) is null)
            return false;
          layout.Accesses.Add(access);
        }
      } else {
        if (!IsElementAccess(user, root, type) || ranges(user) is null)
          return false;
        layout.Accesses.Add(user);
      }
    }
    return layout.Accesses.Count > 0;
  }

  private static bool IsElementAccess(IrInstruction instruction, IrValue address, IrType type)
    => instruction switch {
      IrLoad load => ReferenceEquals(load.Pointer, address) && load.Type.SameStorage(type) && !load.IsDeviceRead,
      IrStore store => ReferenceEquals(store.Pointer, address) && !ReferenceEquals(store.Value, address)
        && store.Value.Type.SameStorage(type) && !store.IsPackedMode13Write && !store.IsPackedPrivateWrite,
      _ => false,
    };

  private static bool TryIndex(IrGep gep, IrType type, int width, int count, IrRangeAnalysis ranges,
      out IrValue index) {
    index = gep.ByteOffset;
    if (gep.Parent is not { } block || !index.Type.IsInteger)
      return false;
    if (gep.ElementType is { } element) {
      if (!element.SameStorage(type))
        return false;
    } else if (index is IrConstantInt) {
      var offset = ranges.RangeAt(index, block);
      if (offset.IsEmpty || offset.Lo != offset.Hi || offset.Lo < 0 || offset.Lo % width != 0
          || offset.Lo / width >= count)
        return false;
      index = new IrConstantInt(IrType.I32, offset.Lo / width);
    } else if (index is IrBinary { Op: IrBinaryOp.Mul, Rhs: IrConstantInt scale } mul
        && mul.Type == IrType.I32 && scale.Type == IrType.I32 && scale.Value == width) {
      // Recover the original element index, not a division of an already wrapped byte offset.
      // The bounds and object size proofs also prove this i32 multiply cannot wrap.
      index = mul.Lhs;
    } else
      return false;

    var range = ranges.RangeAt(index, block);
    return !range.IsEmpty && !range.IsTop && range.Lo >= 0 && range.Hi < count
      && index.Type.Bits is 8 or 16 or 32 or 64
      && range.Hi <= (index.Type.Bits == 64 ? long.MaxValue : (1L << (index.Type.Bits - 1)) - 1);
  }

  private static IrType ProveStorage(IrType original, StorageLayout layout,
      Func<IrInstruction, IrRangeAnalysis?> ranges, int minimumIntegerBits) {
    var joined = ValueRange.Of(0);
    foreach (var store in layout.Accesses.OfType<IrStore>()) {
      if (store.Parent is not { } block || ranges(store) is not { } facts)
        return original;
      if (original.IsIeeeFloat) {
        if (!ExactlyRepresentableAsSingle(store.Value, facts, block, []))
          return original;
      } else {
        var range = facts.RangeAt(store.Value, block);
        // Reject unreachable/unknown stores instead of relying on the absence of a CFG edge.
        if (range.IsEmpty || range.IsTop)
          return original;
        joined = joined.Join(range);
      }
    }
    return original.IsIeeeFloat ? IrType.F32 : NarrowestInteger(original, joined, minimumIntegerBits);
  }

  private static void RewriteLayout(IrValue root, IrValue replacement, IrType type, StorageLayout layout) {
    // Rebuild every address before replacing loads: a later element index may use an earlier load.
    foreach (var element in layout.Elements) {
      var address = element.Address;
      var narrowed = address.Parent!.InsertBefore(new IrGep(replacement, element.Index, type), address);
      address.ReplaceAllUsesWith(narrowed);
      address.EraseFromParent();
    }
    foreach (var access in layout.Accesses) {
      var pointer = access is IrLoad load ? load.Pointer : ((IrStore)access).Pointer;
      RewriteAccess(access, ReferenceEquals(pointer, root) ? replacement : pointer, type);
    }
  }
}
