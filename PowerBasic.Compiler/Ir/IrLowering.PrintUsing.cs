using PowerBasic.Compiler.Runtime.Portable;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  /// <summary>Interpret a snapshot of a runtime mask; values and output remain in the caller.</summary>
  private void LowerRuntimePrintUsing(Expression expression, IrValue? file, Expression[] values) {
    var mask = this.LowerStringExpr(expression);
    var length = this._b.Call(IrType.I32, this.RuntimeFn("rt_str_len_borrow", IrType.I32, IrType.Ptr), mask);
    var scan = this.UsingLiteralScanner();
    var field = this.UsingFieldScanner();
    var zero = new IrConstantInt(IrType.I32, 0);
    var one = new IrConstantInt(IrType.I32, 1);
    var cursor = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Name = "using.cursor" });
    this._b.Store(zero, cursor);

    IrValue Next(IrValue start) => this._b.Call(IrType.I32, scan, mask, length, start);
    void Print(IrValue start, IrValue end) => this.EmitIo(file, "print", "strview", IrType.Void,
      [IrType.Ptr, IrType.I32, IrType.I32], mask, this._b.Add(start, one), this._b.Sub(end, start));
    void Free() => this._b.Call(IrType.Void, this.RuntimeFn("rt_str_free", IrType.Void, IrType.Ptr), mask);

    var first = Next(zero);
    if (values.Length > 0) {
      this.UsingMaskGuard(this._b.Cmp(IrCmpPred.Eq, first, length), Free);
      foreach (var value in values) {
        var start = this._b.Load(IrType.I32, cursor);
        var next = Next(start);
        Print(start, next);
        var wrap = this._b.Cmp(IrCmpPred.Eq, next, length);
        var restart = this.NewBlock("using.restart");
        var ready = this.NewBlock("using.ready");
        this._b.CondBr(wrap, restart, ready);
        this._b.Position(restart);
        Print(zero, first);
        this._b.Br(ready);
        this._b.Position(ready);
        var at = this._b.Select(wrap, first, next);
        var spec = this._b.Call(IrType.I32, field, mask, length, at, cursor);
        this.UsingMaskGuard(this._b.Cmp(IrCmpPred.Slt, spec, zero), Free);
        this.EmitRuntimeUsingValue(file, value, spec);
      }
    }

    var tail = this._b.Load(IrType.I32, cursor);
    Print(tail, Next(tail));
    Free();
  }

  private void UsingMaskGuard(IrValue invalid, Action release) {
    var bad = this.NewBlock("using.invalid");
    var ok = this.NewBlock("using.valid");
    this._b.CondBr(invalid, bad, ok);
    this._b.Position(bad);
    release();
    this.Raise(new IrConstantInt(IrType.I32, 5));
    this._b.Position(ok);
  }

  private void EmitRuntimeUsingValue(IrValue? file, Expression value, IrValue spec) {
    var type = this._model.TypeOf(value);
    if (type is StringType or FlexType or FixedStringType or AsciizType) {
      this.EmitIo(file, "print", "strvar", IrType.Void, [IrType.Ptr], this.LowerStringExpr(value));
      return;
    }
    if (this.ExactUsingField(value, spec) is { } exactField) {
      this.EmitIo(file, "print", "strvar", IrType.Void, [IrType.Ptr], exactField);
      return;
    }
    if ((type is MbfType mbf ? IeeeFormOf(mbf) : type) is not ScalarType)
      throw new IrLoweringException("PRINT USING of a non-numeric, non-string value");

    var number = this.Coerce(this.LowerExpr(value), type, PbType.Ext);
    var scaled = this.ScaleRuntimeUsingValue(number, this._b.And(spec, new IrConstantInt(IrType.I32, 0x7F)));
    this.EmitIo(file, "using", "field", IrType.Void, [IrType.I32, IrType.I32], scaled, spec);
  }

  /// <summary>Checked, non-consuming mask byte access; -1 is outside the format.</summary>
  private IrFunction UsingMaskCharacter() {
    var fn = this.RuntimeFn("pbc.using.character", IrType.I16, IrType.Ptr, IrType.I32, IrType.I32);
    if (!fn.IsDeclaration)
      return fn;
    var w = new IrWriter(fn, IrType.I32);
    var (mask, length, index) = (fn.Parameters[0], fn.Parameters[1], fn.Parameters[2]);
    var result = w.Variable(IrType.I16, IrBuilder.ConstInt(IrType.I16, -1));
    w.If(w.Cmp(IrCmpPred.Ult, index, length), () => result.Set(w.B.Call(IrType.I16,
      this.RuntimeFn("rt_str_char_at_borrow", IrType.I16, IrType.Ptr, IrType.I16), mask,
      w.B.Trunc(index, IrType.I16))));
    w.B.Ret(result.Get());
    return fn;
  }

  /// <summary>Skip literal text until the next numeric field or the end of the mask.</summary>
  private IrFunction UsingLiteralScanner() {
    var fn = this.RuntimeFn("pbc.using.literal", IrType.I32, IrType.Ptr, IrType.I32, IrType.I32);
    if (!fn.IsDeclaration)
      return fn;
    var w = new IrWriter(fn, IrType.I32);
    var (mask, length, start) = (fn.Parameters[0], fn.Parameters[1], fn.Parameters[2]);
    var character = this.UsingMaskCharacter();
    var pos = w.Variable(IrType.I32, start);
    w.While(() => w.B.And(w.Cmp(IrCmpPred.Ult, pos.Get(), length),
      w.Cmp(IrCmpPred.Ne, w.B.Call(IrType.I16, character, mask, length, pos.Get()),
        IrBuilder.ConstInt(IrType.I16, '#'))), () => pos.Set(w.B.Add(pos.Get(), w.Ix(1))));
    w.B.Ret(pos.Get());
    return fn;
  }

  /// <summary>Read a numeric field, advancing its cursor and returning the existing packed ABI spec.</summary>
  private IrFunction UsingFieldScanner() {
    var fn = this.RuntimeFn("pbc.using.field", IrType.I32, IrType.Ptr, IrType.I32, IrType.I32, IrType.Ptr);
    if (!fn.IsDeclaration)
      return fn;
    var w = new IrWriter(fn, IrType.I32);
    var (mask, length, start, cursor) = (fn.Parameters[0], fn.Parameters[1], fn.Parameters[2], fn.Parameters[3]);
    var character = this.UsingMaskCharacter();
    var pos = w.Variable(IrType.I32, start);
    var group = w.Variable(IrType.I32, w.Ix(0));
    var decimals = w.Variable(IrType.I32, w.Ix(0));
    IrValue Is(IrValue i, char c) => w.Cmp(IrCmpPred.Eq,
      w.B.Call(IrType.I16, character, mask, length, i), IrBuilder.ConstInt(IrType.I16, c));
    IrValue Following() => w.B.Add(pos.Get(), w.Ix(1));
    void Advance() => pos.Set(Following());
    IrValue Comma() => w.B.And(Is(pos.Get(), ','), Is(Following(), '#'));

    w.While(() => w.B.Or(Is(pos.Get(), '#'), Comma()), () => {
      w.If(Is(pos.Get(), ','), () => group.Set(w.Ix(0x80)));
      Advance();
    });
    w.If(w.B.And(Is(pos.Get(), '.'), Is(Following(), '#')), () => {
      Advance();
      w.While(() => Is(pos.Get(), '#'), () => {
        decimals.Set(w.B.Add(decimals.Get(), w.Ix(1)));
        Advance();
      });
    });
    w.B.Store(pos.Get(), cursor);
    var width = w.B.Sub(pos.Get(), start);
    // The packed ABI has an eight-bit width; the smallest renderer's digit scratch is 24 bytes.
    var tooWide = w.B.Or(w.Cmp(IrCmpPred.Ugt, width, w.Ix(255)),
      w.Cmp(IrCmpPred.Ugt, decimals.Get(), w.Ix(23)));
    var spec = w.B.Or(w.B.Shl(width, w.Ix(8)), w.B.Or(group.Get(), decimals.Get()));
    w.B.Ret(w.B.Select(tooWide, w.Ix(-1), spec));
    return fn;
  }

  /// <summary>Scale in the caller: routed x86-16 procedures cannot pass an F80 by value.</summary>
  private IrValue ScaleRuntimeUsingValue(IrValue number, IrValue decimals) {
    var value = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.F80) { Name = "using.scaled" });
    var remaining = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Name = "using.decimals" });
    this._b.Store(number, value);
    this._b.Store(decimals, remaining);

    var test = this.NewBlock("using.scale.test");
    var multiply = this.NewBlock("using.scale.multiply");
    var done = this.NewBlock("using.scale.done");
    this._b.Br(test);
    this._b.Position(test);
    var count = this._b.Load(IrType.I32, remaining);
    this._b.CondBr(this._b.Cmp(IrCmpPred.Sgt, count, new IrConstantInt(IrType.I32, 0)), multiply, done);
    this._b.Position(multiply);
    this._b.Store(this._b.Binary(IrBinaryOp.FMul, this._b.Load(IrType.F80, value),
      new IrConstantFloat(IrType.F80, 10)), value);
    this._b.Store(this._b.Sub(count, new IrConstantInt(IrType.I32, 1)), remaining);
    this._b.Br(test);
    this._b.Position(done);
    return this._b.Cast(IrCastOp.FPToSIRound, this._b.Load(IrType.F80, value), IrType.I32);
  }
}
