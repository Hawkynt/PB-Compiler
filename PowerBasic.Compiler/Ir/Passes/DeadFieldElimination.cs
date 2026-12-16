using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Semantics;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0163 — removes unread components of a private record type from every fixed instance.</summary>
public static class DeadFieldElimination {

  private sealed record Access(IrInstruction Instruction, int Field);
  private sealed record FieldAddress(IrGep Address, int Field);
  private sealed record Stride(IrGep Address, IrBinary Offset);
  private sealed record Instance(IrValue Slot, bool IsArray) {
    public int Count => Slot switch { IrAlloca a => a.Count, IrGlobalVariable g => g.Count, _ => 0 };
    public List<Access> Accesses { get; } = [];
    public List<FieldAddress> Fields { get; } = [];
    public List<Stride> Strides { get; } = [];
  }

  /// <summary>Prepares scalar SSA for index proofs and compacts complete non-escaping type groups;
  /// returns the number of record types changed.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    if (module.RecordStorage.Count == 0 || !(module.OwnsProcedureAbi || module.OwnsGlobalStorageLayout)
        || module.ProcedureLoweringDeclines.Count != 0
        || module.Functions.Any(f => f.HasInlineAsm || f.HasErrorHandler)
        || !module.OwnsGlobalStorageLayout && module.Functions.Any(StorageNarrowing.HasRawAddressObservation))
      return 0;

    // Establish the SSA form of counters before the range proof. Faithful promotion leaves
    // write-only source slots alone; the regular optimizing pipeline still handles them later.
    foreach (var function in module.RecordStorage.Where(p => p.Value.IsArray)
        .SelectMany(p => p.Key.Users).Select(u => u.Parent?.Parent).OfType<IrFunction>()
        .Distinct().ToArray())
      Mem2Reg.RunForFaithfulSelection(function);

    var changed = 0;
    foreach (var group in module.RecordStorage.GroupBy(p => p.Value.Layout).ToArray()) {
      var layout = group.Key;
      if (layout.Size <= 0 || !IsPacked(layout))
        continue;
      var instances = group.Select(p => new Instance(p.Key, p.Value.IsArray)).ToArray();
      // Preflight every instance before modifying any instruction or allocation.
      if (instances.Any(i => !Describe(module, i, layout)))
        continue;

      var live = new bool[layout.Fields.Count];
      foreach (var access in instances.SelectMany(i => i.Accesses))
        if (access.Instruction is IrLoad)
          live[access.Field] = true;
      if (live.All(x => x))
        continue;

      var offsets = new int[live.Length];
      var size = 0;
      for (var i = 0; i < live.Length; ++i) {
        offsets[i] = size;
        if (live[i])
          size += layout.Fields[i].TotalSize;
      }
      foreach (var instance in instances)
        Rewrite(module, instance, layout, live, offsets, size);
      ++changed;
    }
    // Provenance is valid only for the original MIR representation.
    module.RecordStorage.Clear();
    module.CheckedRecordElements.Clear();
    return changed;
  }

  private static bool IsPacked(UdtType layout) {
    if (layout.IsUnion || layout.ExplicitTotalSize != 0)
      return false;
    long offset = 0;
    foreach (var field in layout.Fields) {
      if (field.Offset != offset || field.Type is not ScalarType || field.ElementCount != 1
          || field.Bounds is not null || field.TotalSize <= 0)
        return false;
      offset += field.TotalSize;
    }
    return offset == layout.Size;
  }

  private static bool Describe(IrModule module, Instance instance, UdtType layout) {
    var slot = instance.Slot;
    var isOwned = slot switch {
      IrAlloca a => a.Parent?.Parent?.Module == module && a.Allocated == IrType.I8,
      IrGlobalVariable g => module.OwnsGlobalStorageLayout && module.Globals.Contains(g)
        && g.ValueType == IrType.I8 && g.IsZeroInitialized && !g.HasConstantInitializer,
      _ => false,
    };
    var count = instance.Count;
    if (!isOwned || count <= 0 || !module.FlatArrayDescriptors && count > ushort.MaxValue
        || count % layout.Size != 0 || !instance.IsArray && count != layout.Size)
      return false;
    if (!instance.IsArray)
      return DescribeRecord(instance, layout, slot);

    var analyses = new Dictionary<IrFunction, IrRangeAnalysis>();
    var elementCount = count / layout.Size;
    foreach (var user in slot.Users) {
      // This is the exact static array element address produced by ElementAddress, before
      // address canonicalization. The flattened index remains intact, including its checks.
      if (user is not IrGep { ElementType: null, ByteOffset: IrBinary {
            Op: IrBinaryOp.Mul, Rhs: IrConstantInt factor } offset } gep
          || !ReferenceEquals(gep.BasePtr, slot) || offset.Type != IrType.I32
          || factor.Type != IrType.I32 || factor.Value != layout.Size || gep.Parent is not { } block)
        return false;
      if (!module.CheckedRecordElements.Contains(gep)) {
        if (block.Parent is not { } function || function.Module != module)
          return false;
        if (!analyses.TryGetValue(function, out var ranges)) {
          if (IrRangeAnalysis.Build(function) is not { } facts)
            return false;
          analyses.Add(function, ranges = facts);
        }
        var range = ranges.RangeAt(offset.Lhs, block);
        if (range.IsEmpty || range.IsTop || range.Lo < 0 || range.Hi >= elementCount)
          return false;
      }
      if (!DescribeRecord(instance, layout, gep))
        return false;
      instance.Strides.Add(new(gep, offset));
    }
    return true;
  }

  private static bool DescribeRecord(Instance instance, UdtType layout, IrValue record) {
    foreach (var user in record.Users) {
      if (user is IrGep { ElementType: null, ByteOffset: IrConstantInt displacement } field
          && ReferenceEquals(field.BasePtr, record)) {
        var index = -1;
        for (var i = 0; i < layout.Fields.Count; ++i)
          if (layout.Fields[i].Offset == displacement.Value) {
            index = i;
            break;
          }
        if (index < 0 || field.Users.Any(u => !DescribeAccess(instance, layout, field, u, index)))
          return false;
        instance.Fields.Add(new(field, index));
      } else if (!DescribeAccess(instance, layout, record, user, 0))
        return false;
    }
    return true;
  }

  private static bool DescribeAccess(Instance instance, UdtType layout, IrValue pointer,
      IrInstruction instruction, int field) {
    var type = instruction switch {
      IrLoad load when ReferenceEquals(load.Pointer, pointer) && !load.IsDeviceRead => load.Type,
      IrStore store when ReferenceEquals(store.Pointer, pointer) && !ReferenceEquals(store.Value, pointer)
        && !store.IsPackedMode13Write && !store.IsPackedPrivateWrite => store.Value.Type,
      _ => null,
    };
    if (type is null || IrAliasAnalysis.StorageBytes(type) != layout.Fields[field].TotalSize)
      return false;
    instance.Accesses.Add(new(instruction, field));
    return true;
  }

  private static void Rewrite(IrModule module, Instance instance, UdtType layout, bool[] live,
      int[] offsets, int size) {
    foreach (var access in instance.Accesses)
      if (!live[access.Field])
        access.Instruction.EraseFromParent(); // Only stores: keep value and subscript evaluation for DCE.

    foreach (var field in instance.Fields)
      if (field.Address.HasNoUsers)
        field.Address.EraseFromParent();
      else
        field.Address.SetOperand(1, new IrConstantInt(field.Address.ByteOffset.Type, offsets[field.Field]));

    foreach (var stride in instance.Strides) {
      var address = stride.Address;
      if (address.HasNoUsers) {
        address.EraseFromParent();
        continue;
      }
      var scaled = address.Parent!.InsertBefore(new IrBinary(IrBinaryOp.Mul, stride.Offset.Lhs,
        new IrConstantInt(stride.Offset.Rhs.Type, size)), address);
      address.SetOperand(1, scaled);
    }

    RewriteStorage(module, instance, instance.Count / layout.Size * size, size);
  }

  private static void RewriteStorage(IrModule module, Instance instance, int count, int size) {
    if (instance.Slot is IrGlobalVariable global) {
      if (!global.HasNoUsers) {
        var replacement = new IrGlobalVariable(global.Name, IrType.I8) { Count = count };
        global.ReplaceAllUsesWith(replacement);
        module.RemoveGlobal(global);
        module.AddGlobal(replacement);
      } else
        module.RemoveGlobal(global);
      return;
    }

    var slot = (IrAlloca)instance.Slot;
    if (!slot.HasNoUsers) {
      var replacement = slot.Parent!.InsertBefore(new IrAlloca(IrType.I8) {
        Name = slot.Name,
        Count = count,
        IsSourceVariable = slot.IsSourceVariable,
        AggregateScalarBytes = instance.IsArray ? [] : [(0, size)],
      }, slot);
      slot.ReplaceAllUsesWith(replacement);
    }
    slot.EraseFromParent();
  }
}
