using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Runtime.Portable;

/// <summary>Virtual DOS word handles for assembly operating on the portable string heap.</summary>
public static partial class PortableRuntime {

  private const int AsmHandleCount = 256;
  private const int AsmSegmentBase = 0xF000;

  private sealed partial class Definer {

    private bool UsesAsmHandles => module.FindFunction("rt_asm_handle") is not null || module.FindFunction("rt_asm_alloc") is not null;

    private IrGlobalVariable AsmHandles => this.Shared(new IrGlobalVariable("rt.asmHandles", IrType.Ptr) {
      Count = AsmHandleCount, IsZeroInitialized = true,
    });

    private IrValue AsmHandleCell(IrWriter w, IrValue handle) => w.B.Gep(this.AsmHandles, handle, IrType.Ptr);

    private IrFunction ExportAsmHandle => this.Internal("rt.asmExport", IrType.I16, [IrType.Ptr], w => {
      var handle = w.Function.Parameters[0];
      var zero = IrBuilder.ConstInt(IrType.I16, 0);
      w.If(w.Cmp(IrCmpPred.Eq, handle, new IrNullPtr()), () => w.Return(zero));
      var i = w.Variable(w.Index, w.Ix(1));
      var free = w.Variable(w.Index, w.Ix(0));
      w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), w.Ix(AsmHandleCount)), () => {
        var found = w.B.Load(IrType.Ptr, this.AsmHandleCell(w, i.Get()));
        w.If(w.Cmp(IrCmpPred.Eq, found, handle), () => w.Return(w.FromIndex(i.Get(), IrType.I16)));
        w.If(w.B.And(w.Cmp(IrCmpPred.Eq, found, new IrNullPtr()), w.Cmp(IrCmpPred.Eq, free.Get(), w.Ix(0))),
          () => free.Set(i.Get()));
        i.Set(w.B.Add(i.Get(), w.Ix(1)));
      });
      w.If(w.Cmp(IrCmpPred.Eq, free.Get(), w.Ix(0)), () => {
        w.B.Call(IrType.Void, this.ErrorFunction, w.I32(14));
        w.Return(zero);
      });
      w.B.Store(handle, this.AsmHandleCell(w, free.Get()));
      w.B.Ret(w.FromIndex(free.Get(), IrType.I16));
    });

    private IrFunction ImportAsmHandle => this.Internal("rt.asmImport", IrType.Ptr, [IrType.I16], w => {
      var token = w.Function.Parameters[0];
      w.If(w.Cmp(IrCmpPred.Eq, token, IrBuilder.ConstInt(IrType.I16, 0)), () => w.Return(new IrNullPtr()));
      w.If(w.Cmp(IrCmpPred.Uge, token, IrBuilder.ConstInt(IrType.I16, AsmHandleCount)), () => {
        w.B.Call(IrType.Void, this.ErrorFunction, w.I32(5));
        w.Return(new IrNullPtr());
      });
      var handle = w.B.Load(IrType.Ptr, this.AsmHandleCell(w, w.ToIndex(token)));
      w.If(w.Cmp(IrCmpPred.Eq, handle, new IrNullPtr()), () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(5)));
      w.B.Ret(handle);
    });

    private void ForgetAsmHandle(IrWriter w, IrValue handle) {
      var forget = this.Internal("rt.asmForget", IrType.Void, [IrType.Ptr], body => {
        var i = body.Variable(body.Index, body.Ix(1));
        body.While(() => body.Cmp(IrCmpPred.Slt, i.Get(), body.Ix(AsmHandleCount)), () => {
          var cell = this.AsmHandleCell(body, i.Get());
          body.If(body.Cmp(IrCmpPred.Eq, body.B.Load(IrType.Ptr, cell), body.Function.Parameters[0]), () => {
            body.B.Store(new IrNullPtr(), cell);
            body.Return();
          });
          i.Set(body.B.Add(i.Get(), body.Ix(1)));
        });
        body.B.Ret();
      });
      w.B.Call(IrType.Void, forget, handle);
    }

    private void AsmAddress(IrWriter w) {
      var (segment, offset, width) = (w.Function.Parameters[0], w.Function.Parameters[1], w.Function.Parameters[2]);
      var token = w.B.Sub(segment, IrBuilder.ConstInt(IrType.I16, AsmSegmentBase));
      w.If(w.B.And(w.Cmp(IrCmpPred.Ne, token, IrBuilder.ConstInt(IrType.I16, 0)),
          w.Cmp(IrCmpPred.Ult, token, IrBuilder.ConstInt(IrType.I16, AsmHandleCount))), () => {
        var handle = w.B.Call(IrType.Ptr, this.ImportAsmHandle, token);
        var end = w.B.Add(w.B.ZExt(offset, IrType.I32), w.B.ZExt(width, IrType.I32));
        var length = this.Length(w, handle);
        IrValue limit = this.Index.Bits == 16 ? w.B.ZExt(length, IrType.I32) : length;
        w.If(w.Cmp(IrCmpPred.Ugt, end, limit), () => {
          w.B.Call(IrType.Void, this.ErrorFunction, w.I32(5));
          w.Return(new IrNullPtr());
        });
        w.Return(w.B.Gep(Bytes(w, handle), w.ToIndex(offset)));
      });
      w.B.Ret(w.B.FarPtr(segment, offset));
    }
  }
}
