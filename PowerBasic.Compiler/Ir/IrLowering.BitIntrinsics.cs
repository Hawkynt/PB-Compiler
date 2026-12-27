using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// pb36's bit intrinsics (<see cref="Syntax.LanguageFeature.BitIntrinsics"/>). Each operand is written
/// into a cell of 16-bit words at its own type's width and handed to one of the
/// <see cref="BitIntrinsicHelpers"/>, which answer for INT8 .. UINT512 alike; a result of a narrow
/// type is read back out of its cell, a wide one is written straight into the destination's words.
/// The converters are the conversions a store makes (wrap to the width, round a real half to even),
/// and the MKx$/CVx forms move the cell's bytes to and from a string, low byte first.
/// </summary>
public sealed partial class IrLowering {

  /// <summary>The width of an integer type in bits.</summary>
  private static int BitWidth(PbType type) => type switch {
    WideIntType wide => wide.Words * 16,
    ScalarType scalar => scalar.ByteSize * 8,
    _ => throw new IrLoweringException($"bit intrinsic of {type}"),
  };

  /// <summary>A frame cell of words for a value of <paramref name="type"/>: a wide-pool cell, at least one word.</summary>
  private IrValue BitCell(PbType type)
    => this.WideTemp(new WideIntType(Math.Max(2, type is WideIntType wide ? wide.ByteSize : ((ScalarType)type).ByteSize), Signed: false));

  /// <summary>
  /// <paramref name="expression"/> converted to <paramref name="type"/> (a store's conversion: wrapped,
  /// or extended by the source's own signedness) and written into a cell of words, which is returned.
  /// An 8-bit value fills the low byte of its word and leaves the high byte zero.
  /// </summary>
  private IrValue BitOperand(Expression expression, PbType type) {
    var cell = this.BitCell(type);
    if (type is WideIntType wide) {
      this.LowerWideInto(expression, cell, wide);
      return cell;
    }
    var scalar = (ScalarType)type;
    var value = this.Coerce(this.LowerExpr(expression), this._model.TypeOf(expression), scalar);
    if (scalar.ByteSize == 1) {
      this._b.Store(this._b.ZExt(value, IrType.I16), cell);
    } else if (scalar.ByteSize == 8) {
      // a 64-bit value reaches its words through the QUAD cell, as ExtendIntoWide moves one
      var quad = this.QuadCell();
      this._b.Store(value, quad);
      for (var k = 0; k < 4; ++k)
        this._b.Store(this._b.Load(IrType.I16, this.OffsetWithin(quad, k * 2)), this.WideWordAddress(cell, k));
    } else if (scalar.ByteSize == 4) {
      this._b.Store(this._b.Trunc(value, IrType.I16), this.WideWordAddress(cell, 0));
      this._b.Store(this._b.Trunc(this._b.Binary(IrBinaryOp.LShr, value, new IrConstantInt(value.Type, 16)), IrType.I16),
        this.WideWordAddress(cell, 1));
    } else {
      this._b.Store(value, cell);
    }
    return cell;
  }

  /// <summary>The value of a narrow <paramref name="type"/> held in the words of <paramref name="cell"/>.</summary>
  private IrValue BitResult(IrValue cell, ScalarType type) {
    var irType = MapType(type);
    switch (type.ByteSize) {
      case 1:
        return this._b.Trunc(this._b.Load(IrType.I16, cell), irType);
      case 2:
        return this._b.Load(irType, cell);
      case 4: {
        var low = this._b.ZExt(this._b.Load(IrType.I16, this.WideWordAddress(cell, 0)), irType);
        var high = this._b.ZExt(this._b.Load(IrType.I16, this.WideWordAddress(cell, 1)), irType);
        return this._b.Or(low, this._b.Shl(high, new IrConstantInt(irType, 16)));
      }
      default: {
        var quad = this.QuadCell();
        for (var k = 0; k < 4; ++k)
          this._b.Store(this._b.Load(IrType.I16, this.WideWordAddress(cell, k)), this.OffsetWithin(quad, k * 2));
        return this._b.Load(irType, quad);
      }
    }
  }

  /// <summary>A bit intrinsic whose result is not wide: a count, a narrow PDEP .. SHUFFLE, a converter or a decoder.</summary>
  private IrValue LowerBitIntrinsic(CallOrIndexExpr call, string name) {
    var upper = name.ToUpperInvariant();
    var resultType = this._model.TypeOf(call);
    var mark = this.WideMark();
    try {
      switch (upper) {
        case "POPCNT" or "ZEROCNT" or "LZCNT" or "TZCNT" or "LOCNT" or "TOCNT": {
          var type = this._model.TypeOf(call.Arguments[0]);
          var cell = this.BitOperand(call.Arguments[0], type);
          var count = this._b.Call(IrType.I16, BitIntrinsicHelpers.Count(this._module!), cell,
            new IrConstantInt(IrType.I16, BitWidth(type)), new IrConstantInt(IrType.I16, (int)BitIntrinsicHelpers.KindOf(upper)));
          return this.Coerce(count, PbType.Integer, resultType);
        }
        case "CINT8" or "CQWD":
          return this.LowerBitConversion(call.Arguments[0], (ScalarType)resultType);
        case "CVQ" or "CVQWD" or "CVBITS":
          return this.BitResult(this.BitsFromString(call.Arguments[^1], resultType), (ScalarType)resultType);
      }
      var result = (ScalarType)resultType;
      var destination = this.BitCell(result);
      this.ComputeBitValue(call, upper, destination, result);
      return this.BitResult(destination, result);
    } finally {
      this.WideRelease(mark);
    }
  }

  /// <summary>
  /// PDEP, PEXT, BSWAP, BITREV or SHUFFLE at <paramref name="type"/>, written into the words at
  /// <paramref name="destination"/> (a near cell; the helpers write through it).
  /// </summary>
  private void ComputeBitValue(CallOrIndexExpr call, string upper, IrValue destination, PbType type) {
    var bits = new IrConstantInt(IrType.I16, BitWidth(type));
    var bytes = new IrConstantInt(IrType.I16, BitWidth(type) / 8);
    switch (upper) {
      case "PDEP" or "PEXT": {
        var source = this.BitOperand(call.Arguments[0], type);
        var mask = this.BitOperand(call.Arguments[1], type);
        var helper = upper == "PDEP" ? BitIntrinsicHelpers.Deposit(this._module!) : BitIntrinsicHelpers.Extract(this._module!);
        this._b.Call(IrType.Void, helper, destination, source, mask, bits);
        return;
      }
      case "SHUFFLE": {
        var source = this.BitOperand(call.Arguments[0], type);
        var selector = this.BitOperand(call.Arguments[1], type);
        this._b.Call(IrType.Void, BitIntrinsicHelpers.Shuffle(this._module!), destination, source, selector, bytes);
        return;
      }
      case "BSWAP":
        this._b.Call(IrType.Void, BitIntrinsicHelpers.ByteSwap(this._module!), destination, this.BitOperand(call.Arguments[0], type), bytes);
        return;
      case "BITREV":
        this._b.Call(IrType.Void, BitIntrinsicHelpers.Reverse(this._module!), destination, this.BitOperand(call.Arguments[0], type), bits);
        return;
    }
    throw new IrLoweringException($"bit intrinsic {upper}");
  }

  /// <summary>
  /// A wide-result bit intrinsic computed into <paramref name="result"/>: false when the call is not
  /// one. The converters CINT128 .. CUINT512 are a wide store of their argument.
  /// </summary>
  private bool TryComputeWideBitIntrinsic(Expression expression, IrValue result, WideIntType type) {
    if (expression is not CallOrIndexExpr call || !this._model.IntrinsicBindings.TryGetValue(call, out var info)
        || !Intrinsics.IsBitIntrinsic(info.Name))
      return false;
    var upper = info.Name.ToUpperInvariant();
    var near = IsFarWideAddress(result) ? this.WideTemp(type) : result;
    switch (upper) {
      case "CINT128" or "CINT256" or "CINT512" or "CUINT128" or "CUINT256" or "CUINT512":
        this.LowerWideInto(call.Arguments[0], near, type);
        break;
      case "CVBITS": {
        var cell = this.BitsFromString(call.Arguments[^1], type);
        this.CopyWide(near, cell, type, type);
        break;
      }
      default:
        this.ComputeBitValue(call, upper, near, type);
        break;
    }
    if (!ReferenceEquals(near, result))
      this.CopyWide(result, near, type, type);
    return true;
  }

  /// <summary>
  /// CINT8 / CQWD: an integer wraps to the width, a wide value keeps its low bits, and a real is
  /// rounded half to even into a QUAD first - the conversion a store makes - then wrapped, so no value
  /// raises an overflow.
  /// </summary>
  private IrValue LowerBitConversion(Expression argument, ScalarType target) {
    var source = this._model.TypeOf(argument);
    var value = this.LowerExpr(argument);
    if (source is ScalarType { IsFloat: true } or BcdType or MbfType && target.ByteSize < 8) {
      value = this.Coerce(value, source, PbType.Quad);
      source = PbType.Quad;
    }
    return this.Coerce(value, source, target);
  }

  /// <summary>
  /// The first W/8 bytes of a string, low byte first, in a cell of <paramref name="type"/>'s words: what
  /// CVQ, CVQWD and CVBITS decode. A shorter string leaves the bytes it does not have zero.
  /// </summary>
  private IrValue BitsFromString(Expression text, PbType type) {
    var bytes = BitWidth(type) / 8;
    var cell = this.BitCell(type);
    var handle = this.LowerStringExpr(text);
    // every runtime entry consumes the handle it is given: the length is read off a copy
    var copy = this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_dup", IrType.Ptr, IrType.Ptr), handle);
    var length = this._b.Call(IrType.I32, this.RuntimeFn("rt_str_len", IrType.I32, IrType.Ptr), copy);
    this._b.Call(IrType.Void, this.RuntimeFn("rt_str_to_fixed", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
      cell, new IrConstantInt(IrType.I32, bytes), handle);
    // to_fixed pads with spaces; the bytes past the string's end are zero instead
    var have = this._b.Trunc(this._b.Select(this._b.Cmp(IrCmpPred.Slt, length, new IrConstantInt(IrType.I32, bytes)),
      length, new IrConstantInt(IrType.I32, bytes)), IrType.I16);
    this._b.Call(IrType.Void, BitIntrinsicHelpers.ZeroBytes(this._module!), cell, have,
      new IrConstantInt(IrType.I16, Math.Max(2, bytes)));
    return cell;
  }

  /// <summary>MKQ$, MKQWD$ and MKBITS$: the value's W/8 bytes, low byte first, as a string.</summary>
  private IrValue LowerBitString(CallOrIndexExpr call, string upper) {
    var argument = call.Arguments[0];
    var type = upper switch {
      "MKQ$" => PbType.Quad,
      "MKQWD$" => PbType.QWord,
      _ => this._model.TypeOf(argument),
    };
    var mark = this.WideMark();
    IrValue cell;
    if (type is ScalarType { ByteSize: 8 } && this._model.TypeOf(argument) is ScalarType { IsFloat: true } or BcdType or MbfType) {
      cell = this.BitCell(type);
      var quad = this.QuadCell();
      this._b.Store(this.LowerBitConversion(argument, (ScalarType)type), quad);
      for (var k = 0; k < 4; ++k)
        this._b.Store(this._b.Load(IrType.I16, this.OffsetWithin(quad, k * 2)), this.WideWordAddress(cell, k));
    } else {
      cell = this.BitOperand(argument, type);
    }
    var text = this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_from_fixed", IrType.Ptr, IrType.Ptr, IrType.I32),
      cell, new IrConstantInt(IrType.I32, BitWidth(type) / 8));
    this.WideRelease(mark);
    return text;
  }
}
