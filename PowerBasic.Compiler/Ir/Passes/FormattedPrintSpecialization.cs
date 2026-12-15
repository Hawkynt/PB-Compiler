using System.Globalization;
using System.Text;
using PowerBasic.Compiler.Runtime.Portable;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0303 — specializes formatted output whose packed USING specification is constant.
/// Constant values become pooled bytes; dynamic values use a private field-specific converter.
/// </summary>
public static class FormattedPrintSpecialization {

  private const string _USING_FIELD = "rt_using_field";
  private const string _FILE_USING_FIELD = "rt_fusing_field";
  private const string _PRINT_STRING = "rt_print_str";
  private const string _FILE_PRINT_STRING = "rt_fprint_str";

  /// <summary>Specializes literal-format numeric fields in-place; returns the number of formatter calls replaced.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var specialized = 0;
    var converters = new Dictionary<(bool IsFile, ushort Spec), IrFunction>();
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList()) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var call in function.AllInstructions.OfType<IrCall>().ToList())
        specialized += TrySpecialize(module, call, converters) ? 1 : 0;
    }
    return specialized;
  }

  private static bool TrySpecialize(IrModule module, IrCall call,
      Dictionary<(bool IsFile, ushort Spec), IrFunction> converters) {
    if (call.Callee is not IrFunction callee)
      return false;

    var args = call.Args.ToArray();
    var isFile = callee.Name == _FILE_USING_FIELD;
    if ((!isFile && (callee.Name != _USING_FIELD || args.Length != 2)) || (isFile && args.Length != 3))
      return false;

    var valueIndex = isFile ? 1 : 0;
    if (args[valueIndex].Type.Bits != 32
        || args[valueIndex + 1] is not IrConstantInt { Type.Bits: 32 } packedSpec)
      return false;

    var spec = unchecked((ushort)packedSpec.ZeroExtended);
    if (args[valueIndex] is not IrConstantInt scaled) {
      // The portable generic formatter has 24 scratch digits and a 64-byte output buffer.
      if ((spec >> 8) > StringStackPromotion.MaxStackBytes || (spec & 0x7f) > 23)
        return false;
      if (!converters.TryGetValue((isFile, spec), out var converter)) {
        converter = DefineConverter(module, isFile, spec);
        converters.Add((isFile, spec), converter);
      }
      IrValue[] operands = isFile ? [args[0], args[1]] : [args[0]];
      call.Parent!.InsertBefore(new IrCall(IrType.Void, converter, operands), call);
      call.EraseFromParent();
      return true;
    }

    var bytes = FormatField(unchecked((int)(uint)scaled.ZeroExtended), spec);
    var literal = module.AddStringConstant(bytes);
    var print = isFile
      ? Declare(module, _FILE_PRINT_STRING, IrType.I32, IrType.Ptr, IrType.I32)
      : Declare(module, _PRINT_STRING, IrType.Ptr, IrType.I32);
    IrValue[] printArgs = isFile
      ? [args[0], literal, new IrConstantInt(IrType.I32, bytes.Length)]
      : [literal, new IrConstantInt(IrType.I32, bytes.Length)];

    call.Parent!.InsertBefore(new IrCall(IrType.Void, print, printArgs), call);
    call.EraseFromParent();
    return true;
  }

  private static IrFunction DefineConverter(IrModule module, bool isFile, ushort spec) {
    var stem = $"pb_o0303_{(isFile ? "file" : "print")}_{spec:x4}";
    var name = stem;
    for (var ordinal = 1; module.Functions.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); ++ordinal)
      name = stem + "_" + ordinal;
    IrType[] types = isFile ? [IrType.I32, IrType.I32] : [IrType.I32];
    var function = module.AddFunction(new IrFunction(name, IrType.Void,
      types.Select((type, index) => new IrArgument(type, index))) { NoInline = true });
    var w = new IrWriter(function, IrType.I16);
    var scaled = function.Parameters[isFile ? 1 : 0];
    var buffer = StringStackPromotion.StagingBuffer(module);
    var end = w.Ix(StringStackPromotion.MaxStackBytes);
    var cursor = w.Variable(IrType.I16, end);
    var magnitude = w.Variable(IrType.I32, scaled);
    // Unsigned two's complement magnitude also represents abs(INT32_MIN) exactly.
    w.If(w.Cmp(IrCmpPred.Slt, scaled, w.I32(0)),
      () => magnitude.Set(w.B.Sub(w.I32(0), scaled)));

    void Prepend(IrValue character) {
      var index = w.B.Sub(cursor.Get(), w.Ix(1));
      cursor.Set(index);
      w.SetByte(buffer, index, character);
    }

    void Digit() {
      var value = magnitude.Get();
      var quotient = w.B.Binary(IrBinaryOp.UDiv, value, w.I32(10));
      var remainder = w.B.Sub(value, w.B.Mul(quotient, w.I32(10)));
      Prepend(w.B.Add(w.B.Trunc(remainder, IrType.I8), w.I8('0')));
      magnitude.Set(quotient);
    }

    EmitFraction(w, spec & 0x7f, Digit, Prepend);
    EmitInteger(w, magnitude, (spec & 0x80) != 0, Digit, Prepend);
    w.If(w.Cmp(IrCmpPred.Slt, scaled, w.I32(0)), () => Prepend(w.I8('-')));
    var start = w.Ix(StringStackPromotion.MaxStackBytes - (spec >> 8));
    w.While(() => w.Cmp(IrCmpPred.Sgt, cursor.Get(), start), () => Prepend(w.I8(' ')));

    var address = w.B.Gep(buffer, cursor.Get());
    var length = w.B.ZExt(w.B.Sub(end, cursor.Get()), IrType.I32);
    var print = isFile
      ? Declare(module, _FILE_PRINT_STRING, IrType.I32, IrType.Ptr, IrType.I32)
      : Declare(module, _PRINT_STRING, IrType.Ptr, IrType.I32);
    IrValue[] arguments = isFile ? [function.Parameters[0], address, length] : [address, length];
    w.B.Call(IrType.Void, print, arguments);
    w.B.Ret();
    return function;
  }

  private static void EmitFraction(IrWriter w, int decimals, Action digit, Action<IrValue> prepend) {
    if (decimals == 0)
      return;
    var left = w.Variable(IrType.I16, w.Ix(decimals));
    w.While(() => w.Cmp(IrCmpPred.Sgt, left.Get(), w.Ix(0)), () => {
      digit();
      left.Set(w.B.Sub(left.Get(), w.Ix(1)));
    });
    prepend(w.I8('.'));
  }

  private static void EmitInteger(IrWriter w, IrWriter.Local magnitude, bool group,
      Action digit, Action<IrValue> prepend) {
    // At least one integer digit even when the fraction consumed the entire magnitude.
    digit();
    var inGroup = group ? w.Variable(IrType.I16, w.Ix(1)) : null;
    w.While(() => w.Cmp(IrCmpPred.Ne, magnitude.Get(), w.I32(0)), () => {
      if (inGroup is not null) {
        w.If(w.Cmp(IrCmpPred.Eq, inGroup.Get(), w.Ix(3)), () => {
          prepend(w.I8(','));
          inGroup.Set(w.Ix(0));
        });
        inGroup.Set(w.B.Add(inGroup.Get(), w.Ix(1)));
      }
      digit();
    });
  }

  private static IrFunction Declare(IrModule module, string name, params IrType[] parameterTypes) {
    if (module.FindFunction(name) is { } existing)
      return existing;
    return module.AddFunction(new IrFunction(name, IrType.Void,
      parameterTypes.Select((type, index) => new IrArgument(type, index)).ToArray()));
  }

  /// <summary>
  /// Renders the DOS runtime's current numeric USING contract: right-aligned fixed point, optional
  /// thousands separators, sign inside the field, and no truncation when the value exceeds the width.
  /// The value is already decimal-scaled and rounded before O0303 sees it.
  /// </summary>
  private static byte[] FormatField(int scaled, ushort packedSpec) {
    var width = packedSpec >> 8;
    var decimals = packedSpec & 0x7f;
    var group = (packedSpec & 0x80) != 0;
    var negative = scaled < 0;
    var magnitude = negative ? -(long)scaled : scaled;
    var digits = magnitude.ToString(CultureInfo.InvariantCulture);

    if (digits.Length <= decimals)
      digits = new string('0', decimals + 1 - digits.Length) + digits;

    var integerLength = digits.Length - decimals;
    var integer = digits[..integerLength];
    if (group)
      integer = GroupThousands(integer);

    var rendered = negative ? "-" + integer : integer;
    if (decimals > 0)
      rendered += "." + digits[integerLength..];

    return Encoding.ASCII.GetBytes(rendered.PadLeft(width));
  }

  private static string GroupThousands(string digits) {
    var firstGroup = digits.Length % 3;
    if (firstGroup == 0)
      firstGroup = 3;
    var result = digits[..firstGroup];
    for (var i = firstGroup; i < digits.Length; i += 3)
      result += "," + digits.Substring(i, 3);
    return result;
  }
}
