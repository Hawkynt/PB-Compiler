using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Runtime.Portable;

/// <summary>
/// Dynamic arrays: blocks from the same heap as strings, zeroed on allocation because BASIC's arrays
/// start zeroed, with running out as error 7. The IR types an array block as a far-heap pointer - on
/// DOS it lives outside the data segment - and on a flat machine that is simply a pointer, so these
/// routines cast between the two at their edges. The <c>_ptr</c> variants count elements of the
/// target's pointer width, which only the back end knows: an element-typed GEP says it.
/// </summary>
public static partial class PortableRuntime {

  private sealed partial class Definer {

    private IrFunction? _allocateArray;
    private IrGlobalVariable? _arenaUsed;
    private IrGlobalVariable ArenaUsed => this._arenaUsed ??= this.Shared(
      new IrGlobalVariable("rt.arenaUsed", IrType.I16) { IsZeroInitialized = true });

    private IrValue ArenaLimit(IrWriter w) => w.B.Sub(w.Ix(heapBytes & ~7),
      w.ToIndex(w.B.Load(IrType.I16, this.ArenaUsed)));

    private void AllocateArena(IrWriter w) {
      var requested = w.Function.Parameters[0];
      w.If(w.B.Or(w.Cmp(IrCmpPred.Slt, requested, w.I32(1)),
        w.Cmp(IrCmpPred.Sgt, requested, w.I32(32752))),
        () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(7)));
      var bytes = w.ToIndex(requested);
      var aligned = w.B.And(w.B.Add(bytes, w.Ix(7)), w.Ix(-8));
      var used = w.ToIndex(w.B.Load(IrType.I16, this.ArenaUsed));
      var remaining = w.B.Sub(w.Ix(32752), used);
      var room = w.B.Sub(this.ArenaLimit(w), w.B.Load(w.Index, this.HeapTop));
      w.If(w.B.Or(w.Cmp(IrCmpPred.Sgt, aligned, remaining), w.Cmp(IrCmpPred.Sgt, aligned, room)),
        () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(7)));
      var offset = w.B.Sub(this.ArenaLimit(w), aligned);
      w.B.Store(w.FromIndex(w.B.Add(used, aligned), IrType.I16), this.ArenaUsed);
      var block = w.B.Gep(this.Heap, offset);
      var i = w.Variable(w.Index, w.Ix(0));
      w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), bytes), () => {
        w.SetByte(block, i.Get(), w.I8(0));
        i.Set(w.B.Add(i.Get(), w.Ix(1)));
      });
      w.B.Ret(this.Far(w, block));
    }

    private Action<IrWriter>? ArrayRoutine(string name) => name switch {
      "rt_arena_mark" => w => w.B.Ret(w.B.Load(IrType.I16, this.ArenaUsed)),
      "rt_arena_reset" => w => {
        w.B.Store(w.Function.Parameters[0], this.ArenaUsed);
        w.B.Ret();
      },
      "rt_arena_alloc" => this.AllocateArena,
      "rt_arr_alloc" => w => w.B.Ret(this.Far(w, w.B.Call(IrType.Ptr, this.AllocateArray, this.Fitting(w, w.Function.Parameters[0]), IrBuilder.ConstBool(true)))),
      "rt_arr_alloc_nz" => w => w.B.Ret(this.Far(w, w.B.Call(IrType.Ptr, this.AllocateArray, this.Fitting(w, w.Function.Parameters[0]), IrBuilder.ConstBool(false)))),
      "rt_arr_alloc_ptr" => w => w.B.Ret(this.Far(w, w.B.Call(IrType.Ptr, this.AllocateArray,
        this.PointerBytes(w, w.Function.Parameters[0]), IrBuilder.ConstBool(true)))),
      "rt_arr_realloc" => w => w.B.Ret(this.Reallocate(w, w.ToIndex(w.Function.Parameters[1]), this.Fitting(w, w.Function.Parameters[2]))),
      "rt_arr_realloc_ptr" => w => w.B.Ret(this.Reallocate(w, this.PointerBytes(w, w.Function.Parameters[1]),
        this.PointerBytes(w, w.Function.Parameters[2]))),
      "rt_arr_free" or "rt_arr_free_ptr" => w => {
        w.B.Call(IrType.Void, this.Release, this.Near(w, w.Function.Parameters[0]));
        w.B.Ret();
      },
      "rt_mem_copy" => w => {
        w.B.Call(IrType.Void, this.CopyBytes, this.Near(w, w.Function.Parameters[0]), this.Near(w, w.Function.Parameters[1]),
          this.NonNegative(w, w.ToIndex(w.Function.Parameters[2])));
        w.B.Ret();
      },
      "rt_mem_compare" => this.MemoryCompare,
      _ => null,
    };

    /// <summary>The flat pointer as the declaration's pointer type, far-heap or not.</summary>
    private IrValue Far(IrWriter w, IrValue pointer)
      => pointer.Type.Equals(w.Function.ReturnType) ? pointer : w.B.Cast(IrCastOp.BitCast, pointer, w.Function.ReturnType);

    private IrValue Near(IrWriter w, IrValue pointer)
      => pointer.Type.Equals(IrType.Ptr) ? pointer : w.B.Cast(IrCastOp.BitCast, pointer, IrType.Ptr);

    private IrValue NonNegative(IrWriter w, IrValue count) => w.B.Select(w.Cmp(IrCmpPred.Slt, count, w.Ix(0)), w.Ix(0), count);

    /// <summary><c>count</c> target pointers, in bytes: the width of a pointer is the back end's to say.</summary>
    private IrValue PointerBytes(IrWriter w, IrValue count) {
      var end = w.B.Gep(new IrNullPtr(), this.NonNegative(w, this.Fitting(w, count, scale: 2)), IrType.Ptr);
      return w.B.Cast(IrCastOp.PtrToInt, end, w.Index);
    }

    /// <summary>
    /// A LONG size as the runtime's index - or error 7 when the index is narrower and the size does
    /// not fit it, which on a 16-bit machine is any array past 32 KB (<paramref name="scale"/> times
    /// smaller for a count of that many bytes each). Truncating it instead would allocate a sliver
    /// and let the program write past it.
    /// </summary>
    private IrValue Fitting(IrWriter w, IrValue size, int scale = 1) {
      if (size.Type.Bits <= this.Index.Bits)
        return w.ToIndex(size);
      var limit = ((1L << (this.Index.Bits - 1)) - 1) / scale;
      w.If(w.Cmp(IrCmpPred.Sgt, size, IrBuilder.ConstInt(size.Type, limit)),
        () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(7)));
      return w.ToIndex(size);
    }

    /// <summary><c>rt.allocateArray(bytes, zero)</c>: at least one byte, zeroed when asked; out of room is error 7.</summary>
    private IrFunction AllocateArray => this._allocateArray ??= this.Internal("rt.allocateArray", IrType.Ptr, [this.Index, IrType.I1], w => {
      var bytes = w.B.Select(w.Cmp(IrCmpPred.Slt, w.Function.Parameters[0], w.Ix(1)), w.Ix(1), w.Function.Parameters[0]);
      var block = w.B.Call(IrType.Ptr, this.Allocate, bytes, w.Ix(7));
      w.If(w.Function.Parameters[1], () => {
        var i = w.Variable(w.Index, w.Ix(0));
        w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), bytes), () => {
          w.SetByte(block, i.Get(), w.I8(0));
          i.Set(w.B.Add(i.Get(), w.Ix(1)));
        });
      });
      w.B.Ret(block);
    });

    /// <summary>REDIM PRESERVE: a new zeroed block, the kept bytes copied over, the old block released.</summary>
    private IrValue Reallocate(IrWriter w, IrValue oldBytes, IrValue newBytes) {
      var old = this.Near(w, w.Function.Parameters[0]);
      var fresh = w.B.Call(IrType.Ptr, this.AllocateArray, newBytes, IrBuilder.ConstBool(true));
      var keep = this.NonNegative(w, oldBytes);
      var want = this.NonNegative(w, newBytes);
      w.If(w.Cmp(IrCmpPred.Ne, old, new IrNullPtr()),
        () => w.B.Call(IrType.Void, this.CopyBytes, fresh, old, w.B.Select(w.Cmp(IrCmpPred.Sgt, keep, want), want, keep)));
      w.B.Call(IrType.Void, this.Release, old);
      return this.Far(w, fresh);
    }

    private void MemoryCompare(IrWriter w) {
      var (a, b) = (this.Near(w, w.Function.Parameters[0]), this.Near(w, w.Function.Parameters[1]));
      var count = this.NonNegative(w, w.ToIndex(w.Function.Parameters[2]));
      var i = w.Variable(w.Index, w.Ix(0));
      w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), count), () => {
        var (x, y) = (w.ByteAt(a, i.Get()), w.ByteAt(b, i.Get()));
        w.If(w.Cmp(IrCmpPred.Ne, x, y), () => w.Return(w.B.Select(w.Cmp(IrCmpPred.Ult, x, y),
          IrBuilder.ConstI32(-1), IrBuilder.ConstI32(1))));
        i.Set(w.B.Add(i.Get(), w.Ix(1)));
      });
      w.B.Ret(IrBuilder.ConstI32(0));
    }
  }
}
