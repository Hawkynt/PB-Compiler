using PowerBasic.Compiler.Runtime.Portable;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// The ten bytes PBC 3.50 keeps a BCD (<c>@@</c>) value in, between an x87 extended and memory: a signed
/// 64-bit mantissa of 18 decimal digits, then a signed 16-bit exponent, worth mantissa * 10^(exponent-17).
/// 12.5 is 125000000000000000 and 1, and zero is ten zero bytes; a mantissa of fewer digits reads the same
/// way. The power of ten is built up exactly and applied once, so the digits are rounded once.
/// </summary>
internal static class DecimalRecordHelpers {

  private const int _DIGITS = 17;

  /// <summary><c>pb_bcd_put(d, x)</c>: the value's ten bytes at d.</summary>
  public static IrFunction Encode(IrModule module) => Define(module, "pb_bcd_put", IrType.Void, [IrType.Ptr, IrType.F80], (w, p) => {
    var (d, x) = (p[0], p[1]);
    w.If(w.Cmp(IrCmpPred.Foeq, x, w.Extended(0)), () => {
      for (var i = 0; i < 10; ++i)
        w.SetByte(d, w.Ix(i), w.I8(0));
      w.Return();
    });
    var size = w.Variable(IrType.F80, x);
    w.If(w.Cmp(IrCmpPred.Folt, x, w.Extended(0)), () => size.Set(w.B.Binary(IrBinaryOp.FSub, w.Extended(0), x)));
    var exponent = w.Variable(IrType.I16, W16(_DIGITS));
    // far from 18 digits: 16 at a time
    w.While(() => w.Cmp(IrCmpPred.Foge, size.Get(), w.Extended(1e34)), () => Step(w, size, IrBinaryOp.FDiv, 1e16, exponent, 16));
    w.While(() => w.Cmp(IrCmpPred.Folt, size.Get(), w.Extended(1)), () => Step(w, size, IrBinaryOp.FMul, 1e16, exponent, -16));
    var power = w.Variable(IrType.F80, w.Extended(1));
    var scaled = w.Variable(IrType.F80, size.Get());
    w.While(() => w.Cmp(IrCmpPred.Foge, scaled.Get(), w.Extended(1e18)), () => {
      Step(w, power, IrBinaryOp.FMul, 10, exponent, 1);
      scaled.Set(w.B.Binary(IrBinaryOp.FDiv, size.Get(), power.Get()));
    });
    w.While(() => w.Cmp(IrCmpPred.Folt, scaled.Get(), w.Extended(1e17)), () => {
      Step(w, power, IrBinaryOp.FMul, 10, exponent, -1);
      scaled.Set(w.B.Binary(IrBinaryOp.FMul, size.Get(), power.Get()));
    });
    w.If(w.Cmp(IrCmpPred.Folt, x, w.Extended(0)), () => scaled.Set(w.B.Binary(IrBinaryOp.FSub, w.Extended(0), scaled.Get())));
    w.B.Store(w.B.Cast(IrCastOp.FPToSIRound, scaled.Get(), IrType.I64), d);
    w.B.Store(exponent.Get(), w.B.Gep(d, w.Ix(8)));
    w.B.Ret();
  });

  /// <summary><c>pb_bcd_get(s)</c>: the value of the ten bytes at s.</summary>
  public static IrFunction Decode(IrModule module) => Define(module, "pb_bcd_get", IrType.F80, [IrType.Ptr], (w, p) => {
    var mantissa = w.B.Cast(IrCastOp.SIToFP, w.B.Load(IrType.I64, p[0]), IrType.F80);
    var value = w.Variable(IrType.F80, mantissa);
    var exponent = w.Variable(IrType.I16, w.B.Sub(w.B.Load(IrType.I16, w.B.Gep(p[0], w.Ix(8))), W16(_DIGITS)));
    w.While(() => w.Cmp(IrCmpPred.Sgt, exponent.Get(), W16(27)), () => Step(w, value, IrBinaryOp.FMul, 1e16, exponent, -16));
    w.While(() => w.Cmp(IrCmpPred.Slt, exponent.Get(), W16(-27)), () => Step(w, value, IrBinaryOp.FDiv, 1e16, exponent, 16));
    var power = w.Variable(IrType.F80, w.Extended(1));   // exact up to 10^27
    var up = w.Cmp(IrCmpPred.Sgt, exponent.Get(), W16(0));
    w.While(() => w.Cmp(IrCmpPred.Sgt, exponent.Get(), W16(0)), () => Step(w, power, IrBinaryOp.FMul, 10, exponent, -1));
    w.If(up, () => w.Return(w.B.Binary(IrBinaryOp.FMul, value.Get(), power.Get())));
    w.While(() => w.Cmp(IrCmpPred.Slt, exponent.Get(), W16(0)), () => Step(w, power, IrBinaryOp.FMul, 10, exponent, 1));
    w.B.Ret(w.B.Binary(IrBinaryOp.FDiv, value.Get(), power.Get()));
  });

  private static void Step(IrWriter w, IrWriter.Local value, IrBinaryOp operation, double factor, IrWriter.Local exponent, int by) {
    value.Set(w.B.Binary(operation, value.Get(), w.Extended(factor)));
    exponent.Set(w.B.Add(exponent.Get(), W16(by)));
  }

  private static IrValue W16(long value) => IrBuilder.ConstInt(IrType.I16, value);

  private static IrFunction Define(IrModule module, string name, IrType result, IrType[] parameters, Action<IrWriter, IReadOnlyList<IrArgument>> body) {
    if (module.FindFunction(name) is { } existing)
      return existing;
    var function = module.AddFunction(new IrFunction(name, result, parameters.Select((type, i) => new IrArgument(type, i))) { NoInline = true });
    function.MayGainCallers = true;
    body(new IrWriter(function, IrType.I16), function.Parameters);
    return function;
  }
}
