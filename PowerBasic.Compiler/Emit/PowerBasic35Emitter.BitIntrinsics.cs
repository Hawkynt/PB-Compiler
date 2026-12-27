using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Emit;

/// <summary>
/// Lifting pb36's bit intrinsics, which pb35 has none of. Every call is hoisted ahead of its
/// statement: its operands go into the word UNION of their width (<c>pbW64</c> for the types up to
/// 64 bits, <c>pbW128</c>..<c>pbW512</c> for the wide ones) and a generated helper works on the words
/// with the width in bits as an argument, so one helper per (function, UNION) serves INT8 to QWORD.
/// A count is the helper FUNCTION's INTEGER; any other result is read out of a result UNION through
/// the view its type takes, or written straight into a wide destination.
/// </summary>
public sealed partial class PowerBasic35Emitter {

  /// <summary>An intrinsic-bound call of a pb36 bit intrinsic whose result is not wide (those hoist as wide values).</summary>
  private bool IsBitIntrinsicHoist(Expression r)
    => r is CallOrIndexExpr call && this._model.IntrinsicBindings.TryGetValue(call, out var info)
      && Intrinsics.IsBitIntrinsic(info.Name) && this._model.TypeOf(call) is not WideIntType;

  /// <summary>The UNION width a bit intrinsic's operand of <paramref name="type"/> travels in.</summary>
  private static int CarrierBits(PbType type) => type is WideIntType wide ? Bits(wide) : 64;

  private static int OperandBits(PbType type) => type is WideIntType wide ? Bits(wide) : ((ScalarType)type).ByteSize * 8;

  /// <summary>A UNION of the carrier width holding <paramref name="e"/> converted to <paramref name="type"/>.</summary>
  private string BitOperand(Expression e, PbType type) {
    if (type is WideIntType wide)
      return this.WideOperand(e, wide);
    var temp = this.NewWideTempBits(64);
    var scalar = (ScalarType)type;
    var sourceType = this.LoweredType(e);
    string quad;
    if (sourceType is ScalarType { IsFloat: true } or BcdType or MbfType)
      quad = $"CQUD({this.Expr(e)})";
    else if (scalar.ByteSize == 8 && sourceType is ScalarType { IsFloat: false, ByteSize: 8 })
      quad = this.Expr(e);
    else if (sourceType is WideIntType)
      quad = this.Expr(e) + ".q";
    else
      quad = $"CQUD({this.ValueAs(e, scalar)})";
    this.Line($"{temp}.q = {quad}");
    return temp;
  }

  private string NewWideTempBits(int bits) {
    var temp = "pbtmp" + (++this._tempCounter);
    this.Line($"DIM {temp} AS {WideTypeName(bits)}");
    return temp;
  }

  /// <summary>The value of a narrow <paramref name="type"/> held in the UNION <paramref name="union"/>.</summary>
  private string BitView(string union, ScalarType type)
    => IsSByte(type) ? $"{this.Need("S8")}({union}.b)" : $"{union}.{WideView(type)}";

  /// <summary>Hoists a narrow-result bit intrinsic and answers the text that stands for it.</summary>
  private string WriteBitIntrinsic(CallOrIndexExpr call) {
    var name = this._model.IntrinsicBindings[call].Name.ToUpperInvariant();
    var result = this._model.TypeOf(call);
    switch (name) {
      case "POPCNT" or "ZEROCNT" or "LZCNT" or "TZCNT" or "LOCNT" or "TOCNT": {
        var type = this.LoweredType(call.Arguments[0]);
        var operand = this.BitOperand(call.Arguments[0], type);
        var kind = (int)Ir.BitIntrinsicHelpers.KindOf(name);
        return $"{this.Need("BitCnt", CarrierBits(type))}({operand}, {OperandBits(type)}, {kind})";
      }
      case "CINT8": {
        var argument = call.Arguments[0];
        var sourceType = this.LoweredType(argument);
        if (sourceType is ScalarType { IsFloat: true } or BcdType or MbfType) {
          var cell = this.NewWideTempBits(64);
          this.Line($"{cell}.q = CQUD({this.Expr(argument)})");
          return this.BitView(cell, PbType.SByte);
        }
        return $"{this.Need("S8")}({this.ValueAs(argument, PbType.SByte)})";
      }
      case "CQWD": {
        var argument = call.Arguments[0];
        var sourceType = this.LoweredType(argument);
        if (sourceType is WideIntType)
          return this.Expr(argument) + ".q";
        return sourceType is ScalarType { IsFloat: false, ByteSize: 8 } ? this.Expr(argument) : $"CQUD({this.Expr(argument)})";
      }
      case "MKQ$" or "MKQWD$" or "MKBITS$": {
        var type = name switch { "MKQ$" => PbType.Quad, "MKQWD$" => PbType.QWord, _ => this.LoweredType(call.Arguments[0]) };
        var operand = this.BitOperand(call.Arguments[0], type);
        return $"{this.Need("BitMk", CarrierBits(type))}({operand}, {OperandBits(type) / 8})";
      }
      case "CVQ" or "CVQWD" or "CVBITS": {
        var cell = this.NewWideTempBits(CarrierBits(result));
        this.Line($"CALL {this.Need("BitCv", CarrierBits(result))}({cell}, {this.Expr(call.Arguments[^1])}, {OperandBits(result) / 8})");
        return this.BitView(cell, (ScalarType)result);
      }
    }
    var scalarResult = (ScalarType)result;
    var destination = this.NewWideTempBits(64);
    this.WriteBitValue(call, name, destination, scalarResult);
    return this.BitView(destination, scalarResult);
  }

  /// <summary>PDEP, PEXT, BSWAP, BITREV or SHUFFLE at <paramref name="type"/> into the UNION <paramref name="destination"/>.</summary>
  private void WriteBitValue(CallOrIndexExpr call, string name, string destination, PbType type) {
    var carrier = CarrierBits(type);
    var bits = OperandBits(type);
    switch (name) {
      case "PDEP" or "PEXT" or "SHUFFLE": {
        var first = this.BitOperand(call.Arguments[0], type);
        var second = this.BitOperand(call.Arguments[1], type);
        var (kind, size) = name switch { "PDEP" => ("BitDep", bits), "PEXT" => ("BitExt", bits), _ => ("BitShf", bits / 8) };
        this.Line($"CALL {this.Need(kind, carrier)}({destination}, {first}, {second}, {size})");
        return;
      }
      case "BSWAP":
        this.Line($"CALL {this.Need("BitSwp", carrier)}({destination}, {this.BitOperand(call.Arguments[0], type)}, {bits / 8})");
        return;
      case "BITREV":
        this.Line($"CALL {this.Need("BitRev", carrier)}({destination}, {this.BitOperand(call.Arguments[0], type)}, {bits})");
        return;
    }
    this.Line($"' [unsupported: bit intrinsic {name}]");
  }

  /// <summary>A wide-result bit intrinsic computed into <paramref name="destination"/>; false when the call is not one.</summary>
  private bool TryComputeWideBitIntrinsic(Expression e, string destination, WideIntType type) {
    if (e is not CallOrIndexExpr call || !this._model.IntrinsicBindings.TryGetValue(call, out var info)
        || !Intrinsics.IsBitIntrinsic(info.Name))
      return false;
    var name = info.Name.ToUpperInvariant();
    switch (name) {
      case "CINT128" or "CINT256" or "CINT512" or "CUINT128" or "CUINT256" or "CUINT512":
        this.ComputeWideInto(call.Arguments[0], destination, type);
        return true;
      case "CVBITS":
        this.PrepareNarrow(call.Arguments[^1]);
        this.Line($"CALL {this.Need("BitCv", Bits(type))}({destination}, {this.Expr(call.Arguments[^1])}, {Bits(type) / 8})");
        return true;
      default:
        this.WriteBitValue(call, name, destination, type);
        return true;
    }
  }

  /// <summary>
  /// A real into the words of a wide value: rounded half to even through CQUD while it fits a QUAD,
  /// and taken apart sixteen bits at a time beyond that, where every EXT is a whole number anyway.
  /// </summary>
  private void WriteWideFromFloat(Expression e, string destination, WideIntType type)
    => this.Line($"CALL {this.Need("FE", Bits(type))}({destination}, {this.Expr(e)})");

  /// <summary>The pb35 source of a bit-intrinsic helper, or null when <paramref name="h"/> is not one.</summary>
  private string? BitHelperText(SizedHelper h) {
    var top = h.Bits / 16 - 1;
    var t = WideTypeName(h.Bits);
    var name = HelperName(h);
    switch (h.Kind) {
      case "BitSet":   // sets bit i
        return $$"""
          SUB {{name}}(BYREF x AS {{t}}, BYVAL i AS INTEGER)
            LOCAL m AS WORD
            m = 1
            SHIFT LEFT m, i AND 15
            x.w(i \ 16) = x.w(i \ 16) OR m
          END SUB

          """;
      case "BitGB":    // byte k
        return $$"""
          FUNCTION {{name}}(BYREF a AS {{t}}, BYVAL k AS INTEGER) AS INTEGER
            IF (k AND 1) = 0 THEN
              {{name}} = a.w(k \ 2) AND 255
            ELSE
              {{name}} = a.w(k \ 2) \ 256
            END IF
          END FUNCTION

          """;
      case "BitSB":    // byte k of a cleared value set to c
        return $$"""
          SUB {{name}}(BYREF x AS {{t}}, BYVAL k AS INTEGER, BYVAL c AS INTEGER)
            LOCAL y AS LONG
            y = x.w(k \ 2)
            IF (k AND 1) = 0 THEN
              y = y + c
            ELSE
              y = y + c * 256&
            END IF
            x.w(k \ 2) = y
          END SUB

          """;
      case "BitCnt": { // kind 0 POPCNT, 1 ZEROCNT, 2 LZCNT, 3 TZCNT, 4 LOCNT, 5 TOCNT of the low nb bits
        return $$"""
          FUNCTION {{name}}(BYREF a AS {{t}}, BYVAL nb AS INTEGER, BYVAL kind AS INTEGER) AS INTEGER
            LOCAL i AS INTEGER, s AS INTEGER, c AS INTEGER, inv AS INTEGER, v AS INTEGER
            inv = 0
            IF kind = 1 OR kind >= 4 THEN inv = 1
            c = 0
            FOR s = 0 TO nb - 1
              IF kind = 2 OR kind = 4 THEN
                i = nb - 1 - s
              ELSE
                i = s
              END IF
              v = BIT(a.w(i \ 16), i AND 15)
              IF v <> 0 THEN v = 1
              v = v XOR inv
              IF kind <= 1 THEN
                c = c + v
              ELSEIF v = 0 THEN
                c = c + 1
              ELSE
                EXIT FOR
              END IF
            NEXT
            {{name}} = c
          END FUNCTION

          """;
      }
      case "BitDep" or "BitExt": {
        this.Need("F", h.Bits);
        var set = this.Need("BitSet", h.Bits);
        var (test, place) = h.Kind == "BitDep" ? ("j", "i") : ("i", "j");
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF s AS {{t}}, BYREF m AS {{t}}, BYVAL nb AS INTEGER)
            LOCAL x AS {{t}}, i AS INTEGER, j AS INTEGER
            CALL pbWF{{h.Bits}}(x, 0)
            j = 0
            FOR i = 0 TO nb - 1
              IF BIT(m.w(i \ 16), i AND 15) THEN
                IF BIT(s.w({{test}} \ 16), {{test}} AND 15) THEN CALL {{set}}(x, {{place}})
                j = j + 1
              END IF
            NEXT
            r = x
          END SUB

          """;
      }
      case "BitRev": {
        this.Need("F", h.Bits);
        var set = this.Need("BitSet", h.Bits);
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF s AS {{t}}, BYVAL nb AS INTEGER)
            LOCAL x AS {{t}}, i AS INTEGER
            CALL pbWF{{h.Bits}}(x, 0)
            FOR i = 0 TO nb - 1
              IF BIT(s.w(i \ 16), i AND 15) THEN CALL {{set}}(x, nb - 1 - i)
            NEXT
            r = x
          END SUB

          """;
      }
      case "BitSwp" or "BitShf": {
        this.Need("F", h.Bits);
        var get = this.Need("BitGB", h.Bits);
        var put = this.Need("BitSB", h.Bits);
        var body = h.Kind == "BitSwp"
          ? $"    CALL {put}(x, nbytes - 1 - k, {get}(s, k))\n"
          : $"    c = {get}(sel, k)\n    IF c < 128 THEN CALL {put}(x, k, {get}(s, c AND (nbytes - 1)))\n";
        var selector = h.Kind == "BitSwp" ? "" : $"BYREF sel AS {t}, ";
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF s AS {{t}}, {{selector}}BYVAL nbytes AS INTEGER)
            LOCAL x AS {{t}}, k AS INTEGER, c AS INTEGER
            CALL pbWF{{h.Bits}}(x, 0)
            FOR k = 0 TO nbytes - 1
          {{body}}  NEXT
            r = x
          END SUB

          """;
      }
      case "BitMk": {
        var get = this.Need("BitGB", h.Bits);
        return $$"""
          FUNCTION {{name}}(BYREF a AS {{t}}, BYVAL nbytes AS INTEGER) AS STRING
            LOCAL k AS INTEGER, s AS STRING
            s = ""
            FOR k = 0 TO nbytes - 1
              s = s + CHR$({{get}}(a, k))
            NEXT
            {{name}} = s
          END FUNCTION

          """;
      }
      case "BitCv": {
        this.Need("F", h.Bits);
        var put = this.Need("BitSB", h.Bits);
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, s AS STRING, BYVAL nbytes AS INTEGER)
            LOCAL k AS INTEGER, n AS INTEGER
            CALL pbWF{{h.Bits}}(r, 0)
            n = LEN(s)
            IF n > nbytes THEN n = nbytes
            FOR k = 0 TO n - 1
              CALL {{put}}(r, k, ASC(MID$(s, k + 1, 1)))
            NEXT
          END SUB

          """;
      }
      case "FE": {     // r = a real, rounded half to even, modulo 2^width
        this.Need("Q", h.Bits);
        this.Need("Neg", h.Bits);
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYVAL x AS EXT)
            LOCAL k AS INTEGER, ng AS INTEGER, d AS EXT, q AS QUAD
            IF ABS(x) < 9.2E+18 THEN
              q = CQUD(x)
              CALL pbWQ{{h.Bits}}(r, q, 0)
              EXIT SUB
            END IF
            ng = 0
            IF x < 0 THEN
              ng = 1
              x = -x
            END IF
            FOR k = 0 TO {{top}}
              d = x - INT(x / 65536) * 65536
              r.w(k) = d
              x = INT(x / 65536)
            NEXT
            IF ng THEN CALL pbWNeg{{h.Bits}}(r, r)
          END SUB

          """;
      }
    }
    return null;
  }
}
