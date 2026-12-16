using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Runtime.Portable;

public static partial class PortableRuntime {

  private sealed partial class Definer {

    /// <summary><c>llvm.memcpy(dst, src, n, volatile)</c>: the lowering's block copy, a byte at a time.</summary>
    private void MemoryCopy(IrWriter w) {
      var (destination, source, length) = (w.Function.Parameters[0], w.Function.Parameters[1], w.Function.Parameters[2]);
      w.B.Call(IrType.Void, this.CopyBytes, destination, source, w.ToIndex(length));
      w.B.Ret();
    }

    /// <summary><c>llvm.memset(dst, byte, n, volatile)</c>.</summary>
    private void MemorySet(IrWriter w) {
      var (destination, value, length) = (w.Function.Parameters[0], w.Function.Parameters[1], w.ToIndex(w.Function.Parameters[2]));
      var i = w.Variable(w.Index, w.Ix(0));
      w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), length), () => {
        w.SetByte(destination, i.Get(), value);
        i.Set(w.B.Add(i.Get(), w.Ix(1)));
      });
      w.B.Ret();
    }

    /// <summary>First matching byte's index, or the bounded length when no byte matches.</summary>
    private void MemoryScan(IrWriter w) {
      var (source, needle, length) = (w.Function.Parameters[0], w.Function.Parameters[1],
        w.ToIndex(w.Function.Parameters[2]));
      var i = w.Variable(w.Index, w.Ix(0));
      w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), length), () => {
        w.If(w.Cmp(IrCmpPred.Eq, w.ByteAt(source, i.Get()), needle),
          () => w.Return(w.FromIndex(i.Get(), IrType.I32)));
        i.Set(w.B.Add(i.Get(), w.Ix(1)));
      });
      w.B.Ret(w.FromIndex(i.Get(), IrType.I32));
    }

    /// <summary>Reverse traversal of a range proved safe for backward copying.</summary>
    private void MemoryMoveBackward(IrWriter w) {
      var (destination, source, length) = (w.Function.Parameters[0], w.Function.Parameters[1],
        w.ToIndex(w.Function.Parameters[2]));
      var i = w.Variable(w.Index, length);
      w.While(() => w.Cmp(IrCmpPred.Sgt, i.Get(), w.Ix(0)), () => {
        i.Set(w.B.Sub(i.Get(), w.Ix(1)));
        w.SetByte(destination, i.Get(), w.ByteAt(source, i.Get()));
      });
      w.B.Ret();
    }

    private IrFunction? _copyBytes;

    /// <summary>
    /// <c>rt.copy(dst, src, n)</c>: copies <c>n</c> bytes forwards. A back end with a faster block
    /// copy of its own may call that instead (<see cref="NativeCopy"/>); this body is the fallback.
    /// </summary>
    private IrFunction CopyBytes => this._copyBytes ??= this.Internal("rt.copy", IrType.Void, [IrType.Ptr, IrType.Ptr, this.Index], w => {
      var (destination, source, length) = (w.Function.Parameters[0], w.Function.Parameters[1], w.Function.Parameters[2]);
      var i = w.Variable(w.Index, w.Ix(0));
      w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), length), () => {
        w.SetByte(destination, i.Get(), w.ByteAt(source, i.Get()));
        i.Set(w.B.Add(i.Get(), w.Ix(1)));
      });
      w.B.Ret();
    });
  }
}
