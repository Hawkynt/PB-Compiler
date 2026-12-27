using PowerBasic.Compiler.Runtime.Portable;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// pb36's bit intrinsics as IR functions over a value's 16-bit words, low word first - the layout
/// <see cref="WideIntegerHelpers"/> works on. The width in bits is an argument, so one function serves
/// INT8 (one word, of which the low byte counts) up to INT512 (32 words), and the value always crosses
/// through memory: the 8086 and the 6502 never see a 64-bit register operation here, and every back end
/// compiles them as it compiles the program's own procedures.
///
/// <para>
/// A destination may be one of the operands: each routine builds its result in a buffer of its own
/// and copies it out at the end. Bits above the width in the destination's last word are zero.
/// </para>
/// <para>
/// The x86-32 and x64 back ends replace a call whose width is a native one by the instruction itself
/// (POPCNT, LZCNT, TZCNT, BSWAP, PDEP, PEXT) when the target and the <c>$ISA</c> policy allow it; these
/// bodies are the portable answer everywhere else. The names below are that contract.
/// </para>
/// </summary>
internal static class BitIntrinsicHelpers {

  /// <summary><c>pb_bits_count(a, bits, kind)</c>; kind is a <see cref="CountKind"/>.</summary>
  public const string CountName = "pb_bits_count";
  /// <summary><c>pb_bits_dep(d, s, m, bits)</c>: PDEP.</summary>
  public const string DepositName = "pb_bits_dep";
  /// <summary><c>pb_bits_ext(d, s, m, bits)</c>: PEXT.</summary>
  public const string ExtractName = "pb_bits_ext";
  /// <summary><c>pb_bits_bswap(d, s, bytes)</c>: BSWAP.</summary>
  public const string ByteSwapName = "pb_bits_bswap";

  /// <summary>What <c>pb_bits_count</c> counts.</summary>
  public enum CountKind { PopCount = 0, ZeroCount = 1, LeadingZeros = 2, TrailingZeros = 3, LeadingOnes = 4, TrailingOnes = 5 }

  /// <summary>The count kind of a count intrinsic's name.</summary>
  public static CountKind KindOf(string name) => name.ToUpperInvariant() switch {
    "POPCNT" => CountKind.PopCount,
    "ZEROCNT" => CountKind.ZeroCount,
    "LZCNT" => CountKind.LeadingZeros,
    "TZCNT" => CountKind.TrailingZeros,
    "LOCNT" => CountKind.LeadingOnes,
    _ => CountKind.TrailingOnes,
  };

  private const int MaxWords = 32;

  private static IrFunction Define(IrModule module, string name, IrType result, IrType[] parameters, Action<IrWriter, IReadOnlyList<IrArgument>> body) {
    if (module.FindFunction(name) is { } existing)
      return existing;
    // one body for every width, never inlined: an INT512's loops unrolled at every call site would not
    // fit a 6502, and the native back ends recognise the call itself
    var function = module.AddFunction(new IrFunction(name, result, parameters.Select((type, i) => new IrArgument(type, i))) { NoInline = true });
    function.MayGainCallers = true;
    var writer = new IrWriter(function, IrType.I16);
    body(writer, function.Parameters);
    return function;
  }

  private static IrValue W16(long value) => IrBuilder.ConstInt(IrType.I16, value);
  private static IrValue Word(IrWriter w, IrValue buffer, IrValue index) => w.B.Load(IrType.I16, w.B.Gep(buffer, index, IrType.I16));
  private static void SetWord(IrWriter w, IrValue buffer, IrValue index, IrValue value) => w.B.Store(value, w.B.Gep(buffer, index, IrType.I16));
  private static IrValue Words(IrWriter w, IrValue bits) => w.B.Binary(IrBinaryOp.LShr, w.B.Add(bits, W16(15)), W16(4));

  /// <summary>Bit <paramref name="i"/> of the value at <paramref name="buffer"/>, as 0 or 1.</summary>
  private static IrValue Bit(IrWriter w, IrValue buffer, IrValue i)
    => w.B.And(w.B.Binary(IrBinaryOp.LShr, Word(w, buffer, w.B.Binary(IrBinaryOp.LShr, i, W16(4))), w.B.And(i, W16(15))), W16(1));

  /// <summary>Sets bit <paramref name="i"/> of the value at <paramref name="buffer"/>.</summary>
  private static void SetBit(IrWriter w, IrValue buffer, IrValue i) {
    var index = w.B.Binary(IrBinaryOp.LShr, i, W16(4));
    SetWord(w, buffer, index, w.B.Or(Word(w, buffer, index), w.B.Shl(W16(1), w.B.And(i, W16(15)))));
  }

  /// <summary>for (i = from; i &lt; to; ++i) body(i).</summary>
  private static void For(IrWriter w, IrValue from, IrValue to, Action<IrValue> body) {
    var i = w.Variable(IrType.I16, from);
    w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), to), () => {
      body(i.Get());
      i.Set(w.B.Add(i.Get(), W16(1)));
    });
  }

  /// <summary>A cleared result buffer of the widest value.</summary>
  private static IrValue Cleared(IrWriter w) {
    var t = w.Buffer(IrType.I16, MaxWords);
    For(w, W16(0), W16(MaxWords), k => SetWord(w, t, k, W16(0)));
    return t;
  }

  private static void CopyOut(IrWriter w, IrValue d, IrValue t, IrValue words)
    => For(w, W16(0), words, k => SetWord(w, d, k, Word(w, t, k)));

  /// <summary>
  /// <c>pb_bits_count(a, bits, kind)</c>: POPCNT, ZEROCNT, LZCNT, TZCNT, LOCNT or TOCNT of the low
  /// <c>bits</c> bits. The "ones" and ZEROCNT forms count the complement. A leading or trailing count of
  /// a value with no bit to stop at is the width.
  /// </summary>
  public static IrFunction Count(IrModule module) => Define(module, CountName, IrType.I16,
      [IrType.Ptr, IrType.I16, IrType.I16], (w, p) => {
    var (a, bits, kind) = (p[0], p[1], p[2]);
    var invert = w.B.Select(w.B.Or(w.Cmp(IrCmpPred.Eq, kind, W16(1)),
      w.Cmp(IrCmpPred.Sge, kind, W16(4))), W16(1), W16(0));
    var result = w.Variable(IrType.I16, W16(0));
    w.If(w.Cmp(IrCmpPred.Ule, kind, W16(1)), () => {
      // a population count, sixteen bits at a time (the classic halving sums)
      var words = Words(w, bits);
      For(w, W16(0), words, k => {
        var x = w.B.Xor(Word(w, a, k), w.B.Sub(W16(0), invert));
        // bits past the width in the last word do not count (INT8: the high byte)
        var past = w.B.Sub(w.B.Mul(w.B.Add(k, W16(1)), W16(16)), bits);
        var mask = w.B.Select(w.Cmp(IrCmpPred.Sgt, past, W16(0)), w.B.Binary(IrBinaryOp.LShr, W16(-1), past), W16(-1));
        x = w.B.And(x, mask);
        x = w.B.Sub(x, w.B.And(w.B.Binary(IrBinaryOp.LShr, x, W16(1)), W16(0x5555)));
        x = w.B.Add(w.B.And(x, W16(0x3333)), w.B.And(w.B.Binary(IrBinaryOp.LShr, x, W16(2)), W16(0x3333)));
        x = w.B.And(w.B.Add(x, w.B.Binary(IrBinaryOp.LShr, x, W16(4))), W16(0x0F0F));
        x = w.B.And(w.B.Add(x, w.B.Binary(IrBinaryOp.LShr, x, W16(8))), W16(0x1F));
        result.Set(w.B.Add(result.Get(), x));
      });
      // ZEROCNT counted the complement's ones, which are the value's zeros: nothing more to do
    }, () => {
      // a run from one end: LZCNT/LOCNT from the top bit down, TZCNT/TOCNT from bit 0 up
      var leading = w.B.Or(w.Cmp(IrCmpPred.Eq, kind, W16(2)), w.Cmp(IrCmpPred.Eq, kind, W16(4)));
      // the run stops at the first bit that ends it, or at the width: result counts the bits passed
      var running = w.Variable(IrType.I16, W16(1));
      w.While(() => w.B.And(w.Cmp(IrCmpPred.Ne, running.Get(), W16(0)), w.Cmp(IrCmpPred.Slt, result.Get(), bits)), () => {
        var n = result.Get();
        var i = w.B.Select(leading, w.B.Sub(w.B.Sub(bits, W16(1)), n), n);
        w.If(w.Cmp(IrCmpPred.Eq, w.B.Xor(Bit(w, a, i), invert), W16(0)),
          () => result.Set(w.B.Add(result.Get(), W16(1))),
          () => running.Set(W16(0)));
      });
    });
    w.B.Ret(result.Get());
  });

  /// <summary>
  /// <c>pb_bits_dep(d, s, m, bits)</c>, PDEP ("stuffing"): the low bits of s, in order, placed at the
  /// 1 bits of m from the lowest up; every other bit of the result is 0.
  /// </summary>
  public static IrFunction Deposit(IrModule module) => Define(module, DepositName, IrType.Void,
      [IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.I16], (w, p) => {
    var (d, s, m, bits) = (p[0], p[1], p[2], p[3]);
    var t = Cleared(w);
    var j = w.Variable(IrType.I16, W16(0));
    For(w, W16(0), bits, i => {
      w.If(w.Cmp(IrCmpPred.Ne, Bit(w, m, i), W16(0)), () => {
        w.If(w.Cmp(IrCmpPred.Ne, Bit(w, s, j.Get()), W16(0)), () => SetBit(w, t, i));
        j.Set(w.B.Add(j.Get(), W16(1)));
      });
    });
    CopyOut(w, d, t, Words(w, bits));
    w.B.Ret();
  });

  /// <summary>
  /// <c>pb_bits_ext(d, s, m, bits)</c>, PEXT ("selecting"): the bits of s at the 1 bits of m, lowest
  /// first, gathered into the low bits of the result; the bits above them are 0.
  /// </summary>
  public static IrFunction Extract(IrModule module) => Define(module, ExtractName, IrType.Void,
      [IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.I16], (w, p) => {
    var (d, s, m, bits) = (p[0], p[1], p[2], p[3]);
    var t = Cleared(w);
    var j = w.Variable(IrType.I16, W16(0));
    For(w, W16(0), bits, i => {
      w.If(w.Cmp(IrCmpPred.Ne, Bit(w, m, i), W16(0)), () => {
        w.If(w.Cmp(IrCmpPred.Ne, Bit(w, s, i), W16(0)), () => SetBit(w, t, j.Get()));
        j.Set(w.B.Add(j.Get(), W16(1)));
      });
    });
    CopyOut(w, d, t, Words(w, bits));
    w.B.Ret();
  });

  /// <summary><c>pb_bits_rev(d, s, bits)</c>, BITREV: bit i goes to bit bits-1-i.</summary>
  public static IrFunction Reverse(IrModule module) => Define(module, "pb_bits_rev", IrType.Void,
      [IrType.Ptr, IrType.Ptr, IrType.I16], (w, p) => {
    var (d, s, bits) = (p[0], p[1], p[2]);
    var t = Cleared(w);
    For(w, W16(0), bits, i =>
      w.If(w.Cmp(IrCmpPred.Ne, Bit(w, s, i), W16(0)), () => SetBit(w, t, w.B.Sub(w.B.Sub(bits, W16(1)), i))));
    CopyOut(w, d, t, Words(w, bits));
    w.B.Ret();
  });

  private static IrValue ByteOf(IrWriter w, IrValue buffer, IrValue index)
    => w.B.ZExt(w.ByteAt(buffer, index), IrType.I16);

  /// <summary><c>pb_bits_bswap(d, s, bytes)</c>, BSWAP: byte i goes to byte bytes-1-i.</summary>
  public static IrFunction ByteSwap(IrModule module) => Define(module, ByteSwapName, IrType.Void,
      [IrType.Ptr, IrType.Ptr, IrType.I16], (w, p) => {
    var (d, s, bytes) = (p[0], p[1], p[2]);
    var t = Cleared(w);
    For(w, W16(0), bytes, i =>
      w.SetByte(t, w.B.Sub(w.B.Sub(bytes, W16(1)), i), w.B.Trunc(ByteOf(w, s, i), IrType.I8)));
    CopyOut(w, d, t, w.B.Binary(IrBinaryOp.LShr, w.B.Add(bytes, W16(1)), W16(1)));
    w.B.Ret();
  });

  /// <summary>
  /// <c>pb_bits_shuf(d, s, sel, bytes)</c>, SHUFFLE (the PSHUFB rule): byte i of the result is 0 when
  /// bit 7 of byte i of sel is set, else byte (sel.byte[i] AND bytes-1) of s.
  /// </summary>
  public static IrFunction Shuffle(IrModule module) => Define(module, "pb_bits_shuf", IrType.Void,
      [IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.I16], (w, p) => {
    var (d, s, sel, bytes) = (p[0], p[1], p[2], p[3]);
    var t = Cleared(w);
    For(w, W16(0), bytes, i => {
      var c = ByteOf(w, sel, i);
      w.If(w.Cmp(IrCmpPred.Eq, w.B.And(c, W16(0x80)), W16(0)),
        () => w.SetByte(t, i, w.B.Trunc(ByteOf(w, s, w.B.And(c, w.B.Sub(bytes, W16(1)))), IrType.I8)));
    });
    CopyOut(w, d, t, w.B.Binary(IrBinaryOp.LShr, w.B.Add(bytes, W16(1)), W16(1)));
    w.B.Ret();
  });

  /// <summary><c>pb_bits_zero(d, from, to)</c>: bytes from..to-1 set to 0 (a CVx string shorter than its type).</summary>
  public static IrFunction ZeroBytes(IrModule module) => Define(module, "pb_bits_zero", IrType.Void,
      [IrType.Ptr, IrType.I16, IrType.I16], (w, p) => {
    var (d, from, to) = (p[0], p[1], p[2]);
    For(w, from, to, i => w.SetByte(d, i, w.I8(0)));
    w.B.Ret();
  });
}
