using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Semantics;

/// <summary>
/// pb36's bit intrinsics (<see cref="Syntax.LanguageFeature.BitIntrinsics"/>). Every one works at the
/// width of its argument's own static type, INT8 .. UINT512, so <c>POPCNT(-1 AS INT8)</c> is 8: the
/// counts answer an INTEGER, PDEP its mask's type, PEXT, BSWAP, BITREV and SHUFFLE their first
/// argument's type, and the converters and decoders the type they name.
/// </summary>
public sealed partial class Binder {

  /// <summary>The type a sized converter, or CVQWD, produces.</summary>
  private static PbType? BitConverterType(string name) => name.ToUpperInvariant() switch {
    "CINT8" => PbType.SByte,
    "CQWD" or "CVQWD" => PbType.QWord,
    "CINT128" => new WideIntType(16, Signed: true),
    "CINT256" => new WideIntType(32, Signed: true),
    "CINT512" => new WideIntType(64, Signed: true),
    "CUINT128" => new WideIntType(16, Signed: false),
    "CUINT256" => new WideIntType(32, Signed: false),
    "CUINT512" => new WideIntType(64, Signed: false),
    _ => null,
  };

  /// <summary>
  /// The integer type a bare type name stands for in <c>CVBITS(type, s$)</c>: every sized and classic
  /// integer name, or null when the argument is not one (a variable of that name wins, as in SIZEOF).
  /// </summary>
  internal static PbType? IntegerTypeNamed(string name) => name.ToUpperInvariant() switch {
    "INT8" => PbType.SByte,
    "BYTE" or "UINT8" => PbType.Byte,
    "INTEGER" or "INT16" => PbType.Integer,
    "WORD" or "UINT16" => PbType.Word,
    "LONG" or "INT32" => PbType.Long,
    "DWORD" or "UINT32" => PbType.Dword,
    "QUAD" or "INT64" => PbType.Quad,
    "QWORD" or "UINT64" => PbType.QWord,
    "INT128" => new WideIntType(16, Signed: true),
    "INT256" => new WideIntType(32, Signed: true),
    "INT512" => new WideIntType(64, Signed: true),
    "UINT128" => new WideIntType(16, Signed: false),
    "UINT256" => new WideIntType(32, Signed: false),
    "UINT512" => new WideIntType(64, Signed: false),
    _ => null,
  };

  private static bool IsIntegral(PbType? type) => type is ScalarType { IsFloat: false } or WideIntType;

  private static bool IsNumeric(PbType? type) => type is ScalarType or WideIntType or BcdType or MbfType;

  /// <summary>Binds a bit intrinsic's arguments, checks their kinds and answers its type.</summary>
  private PbType BindBitIntrinsic(CallOrIndexExpr call, IntrinsicInfo intrinsic, Scope scope) {
    var name = intrinsic.Name.ToUpperInvariant();
    if (name == "CVBITS")
      return this.BindCvBits(call, scope);

    var types = call.Arguments.Select(argument => this.BindExpression(argument, scope)).ToList();
    if (types.Count != intrinsic.MinArgs)
      return BitConverterType(name) ?? (types.Count > 0 ? types[0] : PbType.Integer);

    switch (name) {
      case "CVQWD":
        if (types[0] is not (StringType or FixedStringType or AsciizType))
          this.Error(call.Arguments[0].Position, $"{name} expects a string argument");
        return PbType.QWord;
      case "MKQWD$": {
        if (!IsNumeric(types[0]))
          this.Error(call.Arguments[0].Position, $"{name} expects a numeric argument");
        this.NarrowStoredArithmetic(call.Arguments[0], PbType.QWord);
        return PbType.String;
      }
      case "MKBITS$":
        if (!IsIntegral(types[0]))
          this.Error(call.Arguments[0].Position, "MKBITS$ expects an integer argument (its width is the argument's own type)");
        return PbType.String;
    }

    if (BitConverterType(name) is { } converted) {
      if (!IsNumeric(types[0]))
        this.Error(call.Arguments[0].Position, $"{name} expects a numeric argument");
      this.NarrowStoredArithmetic(call.Arguments[0], converted);
      return converted;
    }

    for (var i = 0; i < types.Count; ++i)
      if (!IsIntegral(types[i]))
        this.Error(call.Arguments[i].Position,
          $"{name} expects an integer argument (the width is the argument's own type; a float, string or TYPE has none)");
    if (!IsIntegral(types[0]) || types.Count == 2 && !IsIntegral(types[1]))
      return Intrinsics.BitCountNames.Contains(name) ? PbType.Integer : PbType.Long;

    switch (name) {
      case "PDEP":
        // the source is converted to the mask's type: its low bits are what gets deposited
        this.NarrowStoredArithmetic(call.Arguments[0], types[1]);
        return types[1];
      case "PEXT" or "SHUFFLE":
        this.NarrowStoredArithmetic(call.Arguments[1], types[0]);
        return types[0];
      case "BSWAP" or "BITREV":
        return types[0];
      default:
        return PbType.Integer;    // the counts
    }
  }

  /// <summary>MKQ$, MKF$ and MKB$ take a number, CVQ, CVF and CVB a string and, from 3.5 on, the byte to start at.</summary>
  private PbType BindWideRecordConversion(CallOrIndexExpr call, IntrinsicInfo intrinsic, Scope scope) {
    var name = intrinsic.Name.ToUpperInvariant();
    var types = call.Arguments.Select(argument => this.BindExpression(argument, scope)).ToList();
    var encodes = name.EndsWith('$');
    if (types.Count > 0 && encodes && !IsNumeric(types[0]))
      this.Error(call.Arguments[0].Position, $"{name} expects a numeric argument");
    if (types.Count > 0 && !encodes && types[0] is not (StringType or FixedStringType or AsciizType))
      this.Error(call.Arguments[0].Position, $"{name} expects a string argument");
    if (types.Count == 2) {
      this.Require(LanguageFeature.CvStartOffset, call.Position);
      if (!IsNumeric(types[1]))
        this.Error(call.Arguments[1].Position, $"{name} expects a numeric start");
    }
    if (types.Count > 0 && name == "MKQ$")
      this.NarrowStoredArithmetic(call.Arguments[0], PbType.Quad);
    return this.ReturnTypeOf(intrinsic, types.FirstOrDefault());
  }

  /// <summary><c>CVBITS(type, s$)</c>: the first W/8 bytes of the string, low byte first, as the named integer type.</summary>
  private PbType BindCvBits(CallOrIndexExpr call, Scope scope) {
    PbType? target = null;
    if (call.Arguments is [NameExpr { Suffix: TypeSuffix.None } typeName, ..]
        && this.ResolveVariable(typeName.Name, typeName.Suffix, scope, create: false) is null)
      target = IntegerTypeNamed(typeName.Name);
    if (target is null) {
      this.Error(call.Arguments[0].Position, "CVBITS expects an integer type name first (CVBITS(INT128, s$))");
      target = PbType.Long;
    } else {
      this._model.ExpressionTypes[call.Arguments[0]] = target;
      this._model.BitTypeArguments.Add(call.Arguments[0]);
    }
    if (call.Arguments.Count > 1 && this.BindExpression(call.Arguments[1], scope) is not (StringType or FixedStringType or AsciizType))
      this.Error(call.Arguments[1].Position, "CVBITS expects a string second");
    return target;
  }
}
