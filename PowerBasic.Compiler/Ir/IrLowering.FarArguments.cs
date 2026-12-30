using PowerBasic.Compiler.Semantics;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// A BYREF argument that is an element of a dynamic array. A BASIC BYREF parameter is a near offset
/// on DOS and the element lives in another segment, so the callee gets a near copy, which goes back
/// into the element once the call returns - genuine PBC 3.50 changes the element too, for numbers,
/// strings and elements of an array parameter alike.
/// </summary>
public sealed partial class IrLowering {

  private readonly record struct FarArgument(IrValue Copy, IrValue Address, PbType Type, IrValue? Before);

  /// <summary>The far arguments of the calls being built, the innermost call's last.</summary>
  private readonly List<FarArgument> _farArguments = [];

  /// <summary>The address a BYREF parameter can take for storage at <paramref name="address"/>.</summary>
  private IrValue NearArgument(IrValue address, PbType type, bool byValue = false) {
    if (address is not IrFarPtr && !address.Type.IsFarPointer)
      return address;
    if (this.IsFlat)
      return address.Type.IsFarPointer ? this._b.Cast(IrCastOp.BitCast, address, IrType.Ptr) : address;

    if (type is UdtType record) {
      var storage = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I8) { Count = record.Size, Name = "byref.record" });
      this.CopyBlock(storage, address, record);
      if (!byValue)
        this._farArguments.Add(new(storage, address, type, null));
      return storage;
    }

    var element = type is StringType ? IrType.Ptr : MapType(type);
    var copy = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(element) { Name = "byref.element" });
    var before = this._b.Load(element, address);
    if (type is StringType)
      // the copy is the callee's to replace while the element keeps its own string until the call is over
      this._b.Store(this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_dup", IrType.Ptr, IrType.Ptr), before), copy);
    else
      this._b.Store(before, copy);
    this._farArguments.Add(new(copy, address, type, element.IsInteger ? before : null));
    return copy;
  }

  private static IrValue BlockOf(IrValue address) => address is IrGep gep ? BlockOf(gep.BasePtr) : address;

  /// <summary>
  /// Stores the copies of the arguments recorded since <paramref name="first"/> into their elements. A
  /// callee may have given the array another block or none, which leaves nothing to write to; and an
  /// integer it did not change is left alone, so a write to the element under its own name stands.
  /// </summary>
  private void WriteBackFarArguments(int first) {
    for (var index = first; index < this._farArguments.Count; ++index) {
      var argument = this._farArguments[index];
      var next = this.NewBlock("byref.next");
      IrValue? unwanted = null;
      if (argument.Address is IrFarPtr { Segment: IrLoad { Pointer: var segmentCell } } held)
        unwanted = this._b.Cmp(IrCmpPred.Ne, this._b.Load(IrType.I16, segmentCell), held.Segment);
      else if (BlockOf(argument.Address) is IrLoad { Pointer: var dataCell } block)
        unwanted = this._b.Cmp(IrCmpPred.Ne, this._b.Load(IrType.FarPtr, dataCell), block);
      var after = argument.Type is UdtType ? null : this._b.Load(argument.Type is StringType ? IrType.Ptr : MapType(argument.Type), argument.Copy);
      if (argument.Before is { } before) {
        var unchanged = this._b.Cmp(IrCmpPred.Eq, after!, before);
        unwanted = unwanted is null ? unchanged : this._b.Or(unwanted, unchanged);
      }
      if (unwanted is not null) {
        var write = this.NewBlock("byref.write");
        var skip = argument.Type is StringType ? this.NewBlock("byref.drop") : next;
        this._b.CondBr(unwanted, skip, write);
        if (!ReferenceEquals(skip, next)) {
          this._b.Position(skip);
          this.FreeOwnedStringSlot(argument.Copy);
          this._b.Br(next);
        }
        this._b.Position(write);
      }

      // the address is formed again: it is an operand of the access, not a value that crosses blocks
      var target = argument.Address is IrFarPtr far ? this._b.FarPtr(far.Segment, far.Offset) : argument.Address;
      if (argument.Type is UdtType record)
        this.CopyBlock(target, argument.Copy, record);
      else {
        if (argument.Type is StringType)
          this.FreeOwnedStringSlot(target);
        this._b.Store(after!, target);
      }
      this._b.Br(next);
      this._b.Position(next);
    }
    this._farArguments.RemoveRange(first, this._farArguments.Count - first);
  }
}
