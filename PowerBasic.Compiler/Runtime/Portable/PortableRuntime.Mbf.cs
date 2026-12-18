using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Runtime.Portable;

/// <summary>
/// Microsoft Binary Format cells (<see cref="Ir.Passes.MbfStorageConversion"/>): the DOS runtime's
/// <c>rt_mbfld</c>, <c>rt_mbfld8</c>, <c>rt_mbfst</c>, <c>rt_mbfst8</c> and <c>rt_mbfsng</c>, bit for
/// bit, written against an EXTENDED value's memory image - a 64-bit significand with its leading one
/// and a sign-and-exponent word with the x87's bias - which every flat target stores the same way.
/// An MBF cell is its significand without the leading one, the sign above it and an exponent byte
/// biased by 129 on top; exponent zero is zero.
/// </summary>
public static partial class PortableRuntime {

  /// <summary>An MBF exponent plus this is the x87 exponent of the same value.</summary>
  private const int MbfExponentOffset = 0x3F7E;

  private sealed partial class Definer {

    private Action<IrWriter>? MbfRoutine(string name) => name switch {
      "rt_mbf32_load" => w => this.LoadMbf(w, 32),
      "rt_mbf64_load" => w => this.LoadMbf(w, 64),
      "rt_mbf32_store" => this.StoreMbf32,
      "rt_mbf64_store" => this.StoreMbf64,
      "rt_mbf32_narrow" => NarrowMbf32,
      _ => null,
    };

    private static IrValue Shr(IrWriter w, IrValue value, long count)
      => w.B.Binary(IrBinaryOp.LShr, value, IrBuilder.ConstInt(value.Type, count));

    private static IrValue Mask(IrWriter w, IrValue value, long mask)
      => w.B.And(value, IrBuilder.ConstInt(value.Type, mask));

    /// <summary>An EXTENDED value from its significand and sign-and-exponent word (an i32 here).</summary>
    private static IrValue FromImage(IrWriter w, IrValue image, IrValue significand, IrValue signExponent) {
      w.B.Store(significand, image);
      w.B.Store(w.B.Trunc(signExponent, IrType.I16), w.B.Gep(image, w.I32(8)));
      return w.B.Load(IrType.F80, image);
    }

    /// <summary>The significand and the sign-and-exponent word (zero-extended to i32) of <paramref name="value"/>.</summary>
    private static (IrValue Significand, IrValue SignExponent) Image(IrWriter w, IrValue image, IrValue value) {
      w.B.Store(value, image);
      return (w.B.Load(IrType.I64, image), w.B.ZExt(w.B.Load(IrType.I16, w.B.Gep(image, w.I32(8))), IrType.I32));
    }

    /// <summary><c>rt_mbf32_load(cell)</c> / <c>rt_mbf64_load(cell)</c>: the cell's exact value.</summary>
    private void LoadMbf(IrWriter w, int bits) {
      var cell = w.Function.Parameters[0];
      var precision = bits - 8;                                  // significand bits, the leading one included
      IrValue raw = bits == 64 ? w.B.Load(IrType.I64, cell) : w.B.ZExt(w.B.Load(IrType.I32, cell), IrType.I64);
      var exponent = w.B.Trunc(Mask(w, Shr(w, raw, precision), 0xFF), IrType.I32);
      w.If(w.Cmp(IrCmpPred.Eq, exponent, w.I32(0)), () => w.Return(w.Extended(0)));
      var signBit = 1L << (precision - 1);
      var significand = w.B.Shl(w.B.Or(Mask(w, raw, signBit - 1), w.I64(signBit)), w.I64(64 - precision));
      var negative = w.B.Trunc(Mask(w, Shr(w, raw, precision - 1), 1), IrType.I32);
      var signExponent = w.B.Or(w.B.Add(exponent, w.I32(MbfExponentOffset)), w.B.Shl(negative, w.I32(15)));
      w.B.Ret(FromImage(w, w.Buffer(10), significand, signExponent));
    }

    /// <summary>
    /// <c>rt_mbf32_store(value, cell)</c>: rounded to a SINGLE, whose exponent plus two is MBF's; below
    /// SINGLE's normal range the value is scaled by four first, and below MBF's own range it is zero.
    /// Past MBF's range is error 6, and the cell zero should a handler resume.
    /// </summary>
    private void StoreMbf32(IrWriter w) {
      var (value, cell) = (w.Function.Parameters[0], w.Function.Parameters[1]);
      var single = w.Buffer(4);
      var image = w.Buffer(10);
      var bits = w.Variable(IrType.I32);
      var bias = w.Variable(IrType.I32, w.I32(2));
      void Round(IrValue extended) {
        w.B.Store(w.B.Cast(IrCastOp.FPTrunc, extended, IrType.F32), single);
        bits.Set(w.B.Load(IrType.I32, single));
      }
      IrValue Exponent() => Mask(w, Shr(w, bits.Get(), 23), 0xFF);
      void Zero() {
        w.B.Store(w.I32(0), cell);
        w.Return();
      }
      Round(value);
      w.If(w.Cmp(IrCmpPred.Ule, Exponent(), w.I32(1)), () => {
        var (_, signExponent) = Image(w, image, value);
        w.If(w.Cmp(IrCmpPred.Ult, Mask(w, signExponent, 0x7FFF), w.I32(MbfExponentOffset + 1)), Zero);
        Round(w.B.Binary(IrBinaryOp.FMul, value, w.Extended(4)));
        bias.Set(w.I32(0));
      });
      var exponent = Exponent();
      w.If(w.Cmp(IrCmpPred.Eq, exponent, w.I32(0)), Zero);
      w.If(w.Cmp(IrCmpPred.Ugt, exponent, w.I32(253)), () => {
        w.B.Call(IrType.Void, this.ErrorFunction, w.I32(6));
        Zero();
      });
      var sign = w.B.Shl(Shr(w, bits.Get(), 31), w.I32(23));
      var mbf = w.B.Or(w.B.Or(Mask(w, bits.Get(), 0x7FFFFF), sign), w.B.Shl(w.B.Add(exponent, bias.Get()), w.I32(24)));
      w.B.Store(mbf, cell);
      w.B.Ret();
    }

    /// <summary>
    /// <c>rt_mbf64_store(value, cell)</c>: the significand rounded to 56 bits, ties to even, the carry
    /// into the exponent; below MBF's range zero, past it error 6 (and zero, should a handler resume).
    /// </summary>
    private void StoreMbf64(IrWriter w) {
      var (value, cell) = (w.Function.Parameters[0], w.Function.Parameters[1]);
      var (significand, signExponent) = Image(w, w.Buffer(10), value);
      var exponent = w.Variable(IrType.I32, Mask(w, signExponent, 0x7FFF));
      void Zero() {
        w.B.Store(w.I64(0), cell);
        w.Return();
      }
      w.If(w.Cmp(IrCmpPred.Eq, exponent.Get(), w.I32(0)), Zero);
      var rounded = w.Variable(IrType.I64, w.B.Add(significand, w.I64(0x80)));
      w.If(w.Cmp(IrCmpPred.Ult, rounded.Get(), w.I64(0x80)), () => {
        rounded.Set(w.I64(long.MinValue));
        exponent.Set(w.B.Add(exponent.Get(), w.I32(1)));
      });
      w.If(w.Cmp(IrCmpPred.Eq, Mask(w, rounded.Get(), 0xFF), w.I64(0)),
        () => rounded.Set(Mask(w, rounded.Get(), ~0x100L)));
      w.If(w.Cmp(IrCmpPred.Ule, exponent.Get(), w.I32(MbfExponentOffset)), Zero);
      var mbfExponent = w.B.Sub(exponent.Get(), w.I32(MbfExponentOffset));
      w.If(w.Cmp(IrCmpPred.Ugt, mbfExponent, w.I32(255)), () => {
        w.B.Call(IrType.Void, this.ErrorFunction, w.I32(6));
        Zero();
      });
      var sign = w.B.Shl(w.B.ZExt(Shr(w, signExponent, 15), IrType.I64), w.I64(55));
      var mbf = w.B.Or(w.B.Or(Mask(w, Shr(w, rounded.Get(), 8), 0x7F_FFFF_FFFF_FFFF), sign),
        w.B.Shl(w.B.ZExt(mbfExponent, IrType.I64), w.I64(56)));
      w.B.Store(mbf, cell);
      w.B.Ret();
    }

    /// <summary>
    /// <c>rt_mbf32_narrow(value)</c>: the BASICA/GW-BASIC DOUBLE-to-SINGLE conversion, 24 significand
    /// bits with an exact halfway case rounded away from zero; a non-finite value passes through.
    /// </summary>
    private static void NarrowMbf32(IrWriter w) {
      var value = w.Function.Parameters[0];
      var image = w.Buffer(10);
      var (significand, signExponent) = Image(w, image, value);
      w.If(w.Cmp(IrCmpPred.Eq, Mask(w, signExponent, 0x7FFF), w.I32(0x7FFF)), () => w.Return(value));
      var high = w.Variable(IrType.I64, Shr(w, significand, 40));
      var exponent = w.Variable(IrType.I32, signExponent);
      w.If(w.Cmp(IrCmpPred.Ne, Mask(w, significand, 1L << 39), w.I64(0)), () => {
        high.Set(w.B.Add(high.Get(), w.I64(1)));
        w.If(w.Cmp(IrCmpPred.Eq, high.Get(), w.I64(0x1000000)), () => {
          high.Set(w.I64(0x800000));
          exponent.Set(w.B.Add(exponent.Get(), w.I32(1)));
        });
      });
      w.B.Ret(FromImage(w, image, w.B.Shl(high.Get(), w.I64(40)), exponent.Get()));
    }
  }
}
