using PowerBasic.Compiler.Numerics;

namespace PowerBasic.Compiler.Ir.Passes;

internal static partial class IrCompileTimeEvaluator {

  // MBF is a storage encoding, never an arithmetic format. Keep its raw bytes in the
  // low bits of the interpreter value so the extended guard-cell operations remain exact.
  private const int _MBF_EXPONENT_OFFSET = 0x3f7e;

  private static bool IsMbfNarrow(IrCall call, IrFunction callee)
    => callee.IsDeclaration && callee.Name == "rt_mbf32_narrow"
      && call.Type.Equals(IrType.F80) && call.ArgCount == 1
      && call.Args.Single().Type.Equals(IrType.F80)
      && SupportedCall(call, callee, true);

  private static bool TryMbfNarrow(Int128 input, out Int128 result) {
    var bits = ExtendedBits(input);
    return TryEncodeExtended(RoundMbfPrecision(bits, 24, tiesAway: true), out result);
  }

  private static Extended80 RoundMbfPrecision(IrFloat80 bits, int precision, bool tiesAway) {
    if (!bits.IsFinite || bits.IsZero || bits.Exponent == 0)
      return Extended80.FromBits(bits.SignExponent, bits.Significand);
    var discard = 64 - precision;
    var retained = bits.Significand >> discard;
    var remainder = bits.Significand & ((1UL << discard) - 1);
    var halfway = 1UL << (discard - 1);
    var exponent = (int)bits.Exponent;
    if (remainder > halfway || remainder == halfway && (tiesAway || (retained & 1) != 0)) {
      ++retained;
      if (retained == (1UL << precision)) {
        retained >>= 1;
        ++exponent;
      }
    }
    if (exponent >= 0x7fff)
      return bits.Sign ? Extended80.NegativeInfinity : Extended80.PositiveInfinity;
    return Extended80.FromBits((ushort)(exponent | (bits.Sign ? 0x8000 : 0)), retained << discard);
  }

  private static bool TryMbfCast(IrCastOp op, IrType from, IrType to, Int128 value, out Int128 result) {
    result = 0;
    if (op == IrCastOp.MbfToFP) {
      if (!from.IsMbf || from.Bits is not (32 or 64) || !SupportedFloat(to))
        return false;
      var raw = unchecked((ulong)value);
      var precision = from.Bits - 8;
      var exponent = (int)(raw >> precision) & 255;
      if (exponent == 0)
        return TryEncodeConversion(to, Extended80.Zero, out result, true);
      var sign = (raw & (1UL << (precision - 1))) != 0;
      var fraction = raw & ((1UL << (precision - 1)) - 1);
      var significand = (fraction | (1UL << (precision - 1))) << (64 - precision);
      var decoded = Extended80.FromBits((ushort)((exponent + _MBF_EXPONENT_OFFSET) | (sign ? 0x8000 : 0)), significand);
      return TryEncodeConversion(to, decoded, out result, true);
    }
    if (!SupportedFloat(from) || !to.IsMbf || to.Bits is not (32 or 64))
      return false;
    var (signExponent, significand80) = DecodeFloat(from, value).GetBits();
    var bits = new IrFloat80(signExponent, significand80);
    if (!bits.IsFinite)
      return false;
    if (bits.IsZero || to.Bits == 32 && bits.Exponent <= _MBF_EXPONENT_OFFSET)
      return true;
    var targetPrecision = to.Bits - 8;
    var (roundedExponent, roundedSignificand) = RoundMbfPrecision(bits, targetPrecision, false).GetBits();
    var mbfExponent = (roundedExponent & 0x7fff) - _MBF_EXPONENT_OFFSET;
    if (mbfExponent <= 0)
      return true;
    if (mbfExponent > 255)
      return false;                                   // the runtime would raise Error 6
    var pattern = roundedSignificand >> (64 - targetPrecision);
    pattern &= (1UL << (targetPrecision - 1)) - 1;
    if (bits.Sign)
      pattern |= 1UL << (targetPrecision - 1);
    result = (Int128)(pattern | ((ulong)mbfExponent << targetPrecision));
    return true;
  }

  // At most ten bytes per allocation. Every address must stay within one entry-block
  // scalar scratch allocation; an initialized-byte mask prevents folding undefined reads.
  private readonly record struct ScratchValue(UInt128 Bits, int Initialized);

  private static int ScratchWidth(IrType type)
    => type.IsMbf && type.Bits is 32 or 64 || type.Equals(IrType.F80)
      || type.IsInteger && type.Bits is 8 or 16 or 32 or 64 ? type.Bits / 8 : 0;

  private static bool IsPrivateScratch(IrAlloca slot)
    => slot.Count == 1 && !slot.IsSourceVariable && slot.EnvRole == ClosureEnvRole.None
      && (slot.Allocated.IsMbf && slot.Allocated.Bits is 32 or 64 || slot.Allocated.Equals(IrType.F80))
      && slot.Parent is { } block && ReferenceEquals(block.Parent?.Entry, block);

  private static bool ScratchAddress(IrValue pointer, out IrAlloca slot, out int offset) {
    offset = 0;
    if (pointer is IrAlloca direct && IsPrivateScratch(direct)) {
      slot = direct;
      return true;
    }
    slot = null!;
    if (pointer is not IrGep { BasePtr: IrAlloca baseSlot, ByteOffset: IrConstantInt index } gep
        || !IsPrivateScratch(baseSlot))
      return false;
    var stride = gep.ElementType is { } element ? ScratchWidth(element) : 1;
    if (stride == 0 || index.ZeroExtended >= (ulong)ScratchWidth(baseSlot.Allocated))
      return false;
    offset = (int)index.ZeroExtended * stride;
    slot = baseSlot;
    return offset < ScratchWidth(slot.Allocated);
  }

  private static bool ScratchAccess(IrValue pointer, IrType type, out IrAlloca slot, out int offset, out int width) {
    width = ScratchWidth(type);
    if (!ScratchAddress(pointer, out slot, out offset) || width == 0
        || offset + width > ScratchWidth(slot.Allocated))
      return false;
    // Raw integer access is only needed for the extended guard cell. MBF storage
    // remains typed so an arbitrary byte pattern cannot accidentally become a number.
    return slot.Allocated.Equals(IrType.F80) && type.IsInteger
      || offset == 0 && type.Equals(slot.Allocated);
  }

  private static bool ScratchUsers(IrValue pointer) {
    foreach (var user in pointer.Users)
      switch (user) {
        case IrLoad load when ReferenceEquals(load.Pointer, pointer) && !load.IsDeviceRead
                              && ScratchAccess(pointer, load.Type, out _, out _, out _):
          break;
        case IrStore store when ReferenceEquals(store.Pointer, pointer)
                                && ScratchAccess(pointer, store.Value.Type, out _, out _, out _):
          break;
        case IrGep gep when pointer is IrAlloca && ReferenceEquals(gep.BasePtr, pointer)
                            && ScratchAddress(gep, out _, out _) && ScratchUsers(gep):
          break;
        default:
          return false;
      }
    return true;
  }

  private static UInt128 ScratchMask(int width) => ((UInt128)1 << (width * 8)) - 1;

  private static bool WriteScratch(IrStore store, Int128 value, Dictionary<IrAlloca, ScratchValue> scratch) {
    if (!ScratchAccess(store.Pointer, store.Value.Type, out var slot, out var offset, out var width)
        || !scratch.TryGetValue(slot, out var cell))
      return false;
    var mask = ScratchMask(width);
    var shift = offset * 8;
    scratch[slot] = new((cell.Bits & ~(mask << shift)) | ((unchecked((UInt128)value) & mask) << shift),
      cell.Initialized | (((1 << width) - 1) << offset));
    return true;
  }

  private static bool ReadScratch(IrLoad load, Dictionary<IrAlloca, ScratchValue> scratch, out Int128 result) {
    result = 0;
    if (!ScratchAccess(load.Pointer, load.Type, out var slot, out var offset, out var width)
        || !scratch.TryGetValue(slot, out var cell))
      return false;
    var required = ((1 << width) - 1) << offset;
    if ((cell.Initialized & required) != required)
      return false;
    result = (Int128)((cell.Bits >> (offset * 8)) & ScratchMask(width));
    if (load.Type.Equals(IrType.F80)) {
      var bits = ExtendedBits(result);
      return TryEncodeExtended(Extended80.FromBits(bits.SignExponent, bits.Significand), out result);
    }
    result = Wrap(load.Type, result);
    return true;
  }
}
