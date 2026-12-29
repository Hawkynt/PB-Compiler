using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// The binary strings of QUAD, FIX and BCD values: MKQ$/CVQ, MKF$/CVF and MKB$/CVB, their bytes read off
/// PBC 3.50 (#1017). A QUAD and a FIX, which is a scaled QUAD, are their eight bytes; a BCD is the ten of
/// <see cref="DecimalRecordHelpers"/>, because its variable is an x87 extended here. A string that does not
/// hold them all from the start on is error 5 (#1016).
/// </summary>
public sealed partial class IrLowering {

  private const int _DECIMAL_BYTES = 10;

  private IrValue LowerWideRecordConversion(CallOrIndexExpr call, string name) {
    var mark = this.WideMark();
    try {
      switch (name) {
        case "MKQ$":
          return this.LowerBitString(call, name);
        case "MKF$": {
          var cell = this.QuadCell();
          this._b.Store(this.RecordOperand(call, PbType.Fix), cell);
          return this.StringOfBytes(cell, 8);
        }
        case "MKB$": {
          var value = this.RecordOperand(call, PbType.Bcd);
          var cell = this.WideTemp(new WideIntType(16, Signed: false));
          this._b.Call(IrType.Void, DecimalRecordHelpers.Encode(this._module!), cell, value);
          return this.StringOfBytes(cell, _DECIMAL_BYTES);
        }
        case "CVB": {
          var cell = this.WideTemp(new WideIntType(16, Signed: false));
          this.ReadRecord(call, cell, _DECIMAL_BYTES);
          return this._b.Call(IrType.F80, DecimalRecordHelpers.Decode(this._module!), cell);
        }
        default: {
          var cell = this.QuadCell();
          this.ReadRecord(call, cell, 8);
          return this._b.Load(IrType.I64, cell);
        }
      }
    } finally {
      this.WideRelease(mark);
    }
  }

  private IrValue RecordOperand(CallOrIndexExpr call, PbType type)
    => this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), type);

  private IrValue StringOfBytes(IrValue cell, int bytes)
    => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_from_fixed", IrType.Ptr, IrType.Ptr, IrType.I32),
      cell, new IrConstantInt(IrType.I32, bytes));

  /// <summary>The string of a CVx call, from its start argument on where it has one.</summary>
  private IrValue RecordBytes(CallOrIndexExpr call, int size) {
    var source = this.LowerStringExpr(call.Arguments[0]);
    return call.Arguments.Count < 2
      ? source
      : this._b.Call(IrType.Ptr,
        this.RuntimeFn("rt_str_mid", IrType.Ptr, IrType.Ptr, IrType.I32, IrType.I32),
        source,
        this.Coerce(this.LowerExpr(call.Arguments[1]), this._model.TypeOf(call.Arguments[1]), PbType.Long),
        new IrConstantInt(IrType.I32, size));
  }

  /// <summary>The first <paramref name="size"/> bytes of a CVx call's string in <paramref name="cell"/>, error 5 when it has fewer.</summary>
  private void ReadRecord(CallOrIndexExpr call, IrValue cell, int size) {
    var bytes = new IrConstantInt(IrType.I32, size);
    var handle = this.RecordBytes(call, size);
    // every runtime entry consumes the handle it is given: the length is read off a copy, and both are
    // gone before the error
    var copy = this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_dup", IrType.Ptr, IrType.Ptr), handle);
    var length = this._b.Call(IrType.I32, this.RuntimeFn("rt_str_len", IrType.I32, IrType.Ptr), copy);
    this._b.Call(IrType.Void, this.RuntimeFn("rt_str_to_fixed", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
      cell, bytes, handle);
    this.RaiseWhen(this._b.Cmp(IrCmpPred.Slt, length, bytes), 5, "record.short");
  }
}
