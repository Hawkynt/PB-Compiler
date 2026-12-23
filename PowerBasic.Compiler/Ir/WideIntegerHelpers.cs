using PowerBasic.Compiler.Runtime.Portable;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// The wide-integer operations too long to write out at every use: multiply, divide, compare, shift
/// and the decimal form of an <c>INT128</c> .. <c>UINT512</c>. Each is an ordinary IR function, defined
/// in the module the first time a program needs it, so every back end - x86-16, x86-32, x64, the
/// 6502, C and LLVM - compiles it exactly as it compiles the program's own procedures, and no runtime
/// has to carry it.
///
/// <para>
/// A value is a run of 16-bit words, low word first, as <see cref="IrLowering"/> lays it out; the
/// width is an argument, so one function serves all three. Every routine works through buffers of its
/// own, so a destination may be one of its operands. Arithmetic on words is done in 32 bits, where a
/// carry is bit 16 and a borrow the sign, which every target can do.
/// </para>
/// </summary>
internal static class WideIntegerHelpers {

  /// <summary>The widest value there is: <c>INT512</c>, 32 words.</summary>
  private const int MaxWords = 32;

  private static IrFunction Define(IrModule module, string name, IrType result, IrType[] parameters, Action<IrWriter, IReadOnlyList<IrArgument>> body) {
    if (module.FindFunction(name) is { } existing)
      return existing;
    // one body for every width and every call: inlined or specialized on a call's constant width, the
    // word loops would be unrolled into a copy per caller, and an INT256's sixteen-word loops nested in a
    // multiply unroll into more code than a 6502 has memory for
    var function = module.AddFunction(new IrFunction(name, result, parameters.Select((type, i) => new IrArgument(type, i))) { NoInline = true });
    function.MayGainCallers = true;
    var writer = new IrWriter(function, IrType.I16);
    body(writer, function.Parameters);
    return function;
  }

  // --- word access ----------------------------------------------------------------------------

  private static IrValue Word(IrWriter w, IrValue buffer, IrValue index) => w.B.Load(IrType.I16, w.B.Gep(buffer, index, IrType.I16));
  private static void SetWord(IrWriter w, IrValue buffer, IrValue index, IrValue value) => w.B.Store(value, w.B.Gep(buffer, index, IrType.I16));
  private static IrValue U32(IrWriter w, IrValue word) => w.B.ZExt(word, IrType.I32);
  private static IrValue Low(IrWriter w, IrValue u32) => w.B.Trunc(u32, IrType.I16);
  private static IrValue High(IrWriter w, IrValue u32) => w.B.Trunc(w.B.Binary(IrBinaryOp.LShr, u32, w.I32(16)), IrType.I16);
  private static IrValue W16(long value) => IrBuilder.ConstInt(IrType.I16, value);

  private static IrValue NewBuffer(IrWriter w, int count) => w.Buffer(count * 2);

  /// <summary>for (i = from; i &lt; to; ++i) body(i), over 16-bit counters.</summary>
  private static void For(IrWriter w, IrValue from, IrValue to, Action<IrValue> body) {
    var i = w.Variable(IrType.I16, from);
    w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), to), () => {
      body(i.Get());
      i.Set(w.B.Add(i.Get(), W16(1)));
    });
  }

  /// <summary>for (i = from; i &gt;= 0; --i) body(i).</summary>
  private static void Down(IrWriter w, IrValue from, Action<IrValue> body) {
    var i = w.Variable(IrType.I16, from);
    w.While(() => w.Cmp(IrCmpPred.Sge, i.Get(), W16(0)), () => {
      body(i.Get());
      i.Set(w.B.Sub(i.Get(), W16(1)));
    });
  }

  private static void Copy(IrWriter w, IrValue to, IrValue from, IrValue words)
    => For(w, W16(0), words, k => SetWord(w, to, k, Word(w, from, k)));

  /// <summary>Whether the top bit of the value is set.</summary>
  private static IrValue Negative(IrWriter w, IrValue buffer, IrValue words)
    => w.Cmp(IrCmpPred.Slt, Word(w, buffer, w.B.Sub(words, W16(1))), W16(0));

  // Inside the routines a copy, a clear or a negation is a call of the routine that does it, not
  // another loop of its own: each loop is a few hundred bytes of 6502 code, and a program that uses
  // INT256 or INT512 has to fit below $C000 together with its runtime.
  private static void CopyCall(IrModule module, IrWriter w, IrValue to, IrValue from, IrValue words)
    => w.B.Call(IrType.Void, CopyWords(module), to, from, words, words, W16(0));

  private static void ClearCall(IrModule module, IrWriter w, IrValue buffer, IrValue words)
    => w.B.Call(IrType.Void, Fill(module), buffer, W16(0), words, W16(0));

  private static void NegateCall(IrModule module, IrWriter w, IrValue buffer, IrValue words)
    => w.B.Call(IrType.Void, Neg(module), buffer, buffer, words);

  // --- the routines ---------------------------------------------------------------------------

  /// <summary><c>pb_wide_addsub(d, a, b, words, subtract)</c>: d = a + b, or a - b, carried word by word.</summary>
  public static IrFunction AddSub(IrModule module) => Define(module, "pb_wide_addsub", IrType.Void,
      [IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.I16, IrType.I16], (w, p) => {
    var (d, a, b, words, subtract) = (p[0], p[1], p[2], p[3], p[4]);
    // word k of the result depends only on word k of each operand, so d may be a or b
    var subtracting = w.Cmp(IrCmpPred.Ne, subtract, W16(0));
    var carry = w.Variable(IrType.I32, w.I32(0));
    For(w, W16(0), words, k => {
      var x = U32(w, Word(w, a, k));
      var y = U32(w, Word(w, b, k));
      // a sum's carry is bit 16; a difference of zero-extended words borrows exactly when it is negative
      var sum = w.B.Add(w.B.Add(x, y), carry.Get());
      var difference = w.B.Sub(w.B.Sub(x, y), carry.Get());
      var combined = w.B.Select(subtracting, difference, sum);
      SetWord(w, d, k, Low(w, combined));
      carry.Set(w.B.Select(subtracting, w.B.Binary(IrBinaryOp.LShr, difference, w.I32(31)),
        w.B.Binary(IrBinaryOp.LShr, sum, w.I32(16))));
    });
    w.B.Ret();
  });

  /// <summary>
  /// <c>pb_wide_bitop(d, a, b, words, op)</c>: op 0 is AND, 1 OR, 2 XOR, 3 NOT of a alone, 4 EQV and 5
  /// IMP. EQV and IMP are XOR and OR with the left word inverted first and, for EQV, the result.
  /// </summary>
  public static IrFunction BitOp(IrModule module) => Define(module, "pb_wide_bitop", IrType.Void,
      [IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.I16, IrType.I16], (w, p) => {
    var (d, a, b, words, op) = (p[0], p[1], p[2], p[3], p[4]);
    // EQV is NOT (a XOR b) and IMP is (NOT a) OR b: one inversion before and one after
    var invertLeft = w.B.Select(w.Cmp(IrCmpPred.Eq, op, W16(5)), W16(-1), W16(0));
    var invertResult = w.B.Select(w.B.Or(w.Cmp(IrCmpPred.Eq, op, W16(3)), w.Cmp(IrCmpPred.Eq, op, W16(4))), W16(-1), W16(0));
    For(w, W16(0), words, k => {
      var x = w.B.Xor(Word(w, a, k), invertLeft);
      var y = Word(w, b, k);
      var result = w.B.Select(w.Cmp(IrCmpPred.Eq, op, W16(0)), w.B.And(x, y),
        w.B.Select(w.B.Or(w.Cmp(IrCmpPred.Eq, op, W16(1)), w.Cmp(IrCmpPred.Eq, op, W16(5))), w.B.Or(x, y),
          w.B.Select(w.Cmp(IrCmpPred.Eq, op, W16(3)), x, w.B.Xor(x, y))));
      SetWord(w, d, k, w.B.Xor(result, invertResult));
    });
    w.B.Ret();
  });

  /// <summary>
  /// <c>pb_wide_copy(d, a, to, from, signed)</c>: the words the two widths share, then the sign or zero
  /// fill above them - a wide assignment, which truncates and extends as a narrow one does.
  /// </summary>
  public static IrFunction CopyWords(IrModule module) => Define(module, "pb_wide_copy", IrType.Void,
      [IrType.Ptr, IrType.Ptr, IrType.I16, IrType.I16, IrType.I16], (w, p) => {
    var (d, a, to, from, signed) = (p[0], p[1], p[2], p[3], p[4]);
    var common = w.B.Select(w.Cmp(IrCmpPred.Slt, to, from), to, from);
    Copy(w, d, a, common);
    var fill = w.B.Select(w.B.And(w.Cmp(IrCmpPred.Ne, signed, W16(0)), Negative(w, a, from)), W16(-1), W16(0));
    For(w, common, to, k => SetWord(w, d, k, fill));
    w.B.Ret();
  });

  /// <summary><c>pb_wide_fill(d, from, to, word)</c>: the words from..to-1 set to one value - the sign fill of a constant or an extended native value.</summary>
  public static IrFunction Fill(IrModule module) => Define(module, "pb_wide_fill", IrType.Void,
      [IrType.Ptr, IrType.I16, IrType.I16, IrType.I16], (w, p) => {
    For(w, p[1], p[2], k => SetWord(w, p[0], k, p[3]));
    w.B.Ret();
  });

  /// <summary><c>pb_wide_neg(d, a, words)</c>: d = -a.</summary>
  public static IrFunction Neg(IrModule module) => Define(module, "pb_wide_neg", IrType.Void, [IrType.Ptr, IrType.Ptr, IrType.I16], (w, p) => {
    // word by word from the bottom, each read before it is written, so d may be a
    var (d, a, words) = (p[0], p[1], p[2]);
    var carry = w.Variable(IrType.I32, w.I32(1));
    For(w, W16(0), words, k => {
      var sum = w.B.Add(U32(w, w.B.Xor(Word(w, a, k), W16(-1))), carry.Get());
      SetWord(w, d, k, Low(w, sum));
      carry.Set(w.B.Binary(IrBinaryOp.LShr, sum, w.I32(16)));
    });
    w.B.Ret();
  });

  /// <summary><c>pb_wide_mul(d, a, b, words)</c>: d = a * b, kept to the width - the low half of the product, which is the same for signed and unsigned.</summary>
  public static IrFunction Mul(IrModule module) => Define(module, "pb_wide_mul", IrType.Void, [IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.I16], (w, p) => {
    var (d, a, b, words) = (p[0], p[1], p[2], p[3]);
    var r = NewBuffer(w, MaxWords);
    ClearCall(module, w, r, words);
    For(w, W16(0), words, i => {
      var ai = U32(w, Word(w, a, i));
      w.If(w.Cmp(IrCmpPred.Ne, ai, w.I32(0)), () => {
        var carry = w.Variable(IrType.I32, w.I32(0));
        // a word product plus a word plus a carry stays below 2^32
        For(w, W16(0), w.B.Sub(words, i), j => {
          var at = w.B.Add(i, j);
          var t = w.B.Add(w.B.Add(w.B.Mul(ai, U32(w, Word(w, b, j))), U32(w, Word(w, r, at))), carry.Get());
          SetWord(w, r, at, Low(w, t));
          carry.Set(w.B.Binary(IrBinaryOp.LShr, t, w.I32(16)));
        });
      });
    });
    CopyCall(module, w, d, r, words);
    w.B.Ret();
  });

  /// <summary>
  /// <c>pb_wide_cmp(a, b, words, signed)</c>: -1, 0 or 1 as a is below, equal to or above b. The top
  /// words decide first, compared with sign when the values have one; every word below unsigned.
  /// </summary>
  public static IrFunction Cmp(IrModule module) => Define(module, "pb_wide_cmp", IrType.I16, [IrType.Ptr, IrType.Ptr, IrType.I16, IrType.I16], (w, p) => {
    var (a, b, words, signed) = (p[0], p[1], p[2], p[3]);
    var top = w.B.Sub(words, W16(1));
    var x = Word(w, a, top);
    var y = Word(w, b, top);
    w.If(w.Cmp(IrCmpPred.Ne, x, y), () => {
      var below = w.B.Select(w.Cmp(IrCmpPred.Ne, signed, W16(0)), w.Cmp(IrCmpPred.Slt, x, y), w.Cmp(IrCmpPred.Ult, x, y));
      w.Return(w.B.Select(below, W16(-1), W16(1)));
    });
    Down(w, w.B.Sub(top, W16(1)), k => {
      var u = Word(w, a, k);
      var v = Word(w, b, k);
      w.If(w.Cmp(IrCmpPred.Ne, u, v), () => w.Return(w.B.Select(w.Cmp(IrCmpPred.Ult, u, v), W16(-1), W16(1))));
    });
    w.B.Ret(W16(0));
  });

  /// <summary>
  /// <c>pb_wide_count(a, words, signed)</c>: the value as an INTEGER, saturated - 32767 for anything
  /// above it, -32768 for anything below - rather than its low word. A string count or position that
  /// no INTEGER holds is past every string's end, and saturating keeps it there: STRING$ then raises
  /// "String too long" and LEFT$ takes the whole string, where the low word of 65537 would be 1.
  /// </summary>
  public static IrFunction Count(IrModule module) => Define(module, "pb_wide_count", IrType.I16,
      [IrType.Ptr, IrType.I16, IrType.I16], (w, p) => {
    var (a, words, signed) = (p[0], p[1], p[2]);
    var negative = w.B.And(w.Cmp(IrCmpPred.Ne, signed, W16(0)), Negative(w, a, words));
    var fill = w.B.Select(negative, W16(-1), W16(0));
    var limit = w.B.Select(negative, W16(-32768), W16(32767));
    // every word above the low one must be the sign fill, and the low word's top bit must agree
    For(w, W16(1), words, k => w.If(w.Cmp(IrCmpPred.Ne, Word(w, a, k), fill), () => w.Return(limit)));
    var low = Word(w, a, W16(0));
    w.If(w.B.Xor(w.Cmp(IrCmpPred.Slt, low, W16(0)), negative), () => w.Return(limit));
    w.B.Ret(low);
  });

  /// <summary>
  /// <c>pb_wide_divmod(q, r, a, b, words, signed)</c>: the quotient truncated toward zero and the
  /// remainder with the dividend's sign, as BASIC's <c>\</c> and <c>MOD</c> give them; a zero divisor
  /// is error 11. Long division one bit at a time from the dividend's highest nonzero word.
  /// </summary>
  public static IrFunction DivMod(IrModule module) => Define(module, "pb_wide_divmod", IrType.Void,
      [IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.I16, IrType.I16], (w, p) => {
    var (q, rem, a, b, words, signed) = (p[0], p[1], p[2], p[3], p[4], p[5]);
    var n = NewBuffer(w, MaxWords);
    var d = NewBuffer(w, MaxWords);
    var quotient = NewBuffer(w, MaxWords);
    var r = NewBuffer(w, MaxWords);
    CopyCall(module, w, n, a, words);
    CopyCall(module, w, d, b, words);
    var isSigned = w.Cmp(IrCmpPred.Ne, signed, W16(0));
    var negativeN = w.Variable(IrType.I1, IrBuilder.ConstBool(false));
    var negativeD = w.Variable(IrType.I1, IrBuilder.ConstBool(false));
    w.If(isSigned, () => {
      negativeN.Set(Negative(w, n, words));
      negativeD.Set(Negative(w, d, words));
      w.If(negativeN.Get(), () => NegateCall(module, w, n, words));
      w.If(negativeD.Get(), () => NegateCall(module, w, d, words));
    });

    // a zero divisor is BASIC's error 11
    var any = w.Variable(IrType.I16, W16(0));
    For(w, W16(0), words, k => any.Set(w.B.Or(any.Get(), Word(w, d, k))));
    w.If(w.Cmp(IrCmpPred.Eq, any.Get(), W16(0)), () => {
      var error = module.FindFunction("rt_error") ?? module.AddFunction(new IrFunction("rt_error", IrType.Void, [new IrArgument(IrType.I32, 0)]));
      w.B.Call(IrType.Void, error, w.I32(11));
      w.B.Unreachable();
      w.B.Position(w.Block("after"));
    });

    ClearCall(module, w, quotient, words);
    ClearCall(module, w, r, words);
    // the dividend's highest nonzero word: the bits above it would only shift zeros into r
    var top = w.Variable(IrType.I16, w.B.Sub(words, W16(1)));
    w.While(() => w.B.And(w.Cmp(IrCmpPred.Sgt, top.Get(), W16(0)), w.Cmp(IrCmpPred.Eq, Word(w, n, top.Get()), W16(0))),
      () => top.Set(w.B.Sub(top.Get(), W16(1))));

    Down(w, w.B.Add(w.B.Mul(top.Get(), W16(16)), W16(15)), bit => {
      var wordIndex = w.B.Binary(IrBinaryOp.LShr, bit, W16(4));
      var shift = w.B.And(bit, W16(15));
      var incoming = w.B.And(w.B.Binary(IrBinaryOp.LShr, Word(w, n, wordIndex), shift), W16(1));
      // r = r << 1 | the dividend's bit
      var carry = w.Variable(IrType.I16, incoming);
      For(w, W16(0), words, k => {
        var word = Word(w, r, k);
        SetWord(w, r, k, w.B.Or(w.B.Shl(word, W16(1)), carry.Get()));
        carry.Set(w.B.Binary(IrBinaryOp.LShr, word, W16(15)));
      });
      // r >= d, unsigned: then r -= d and the quotient gets the bit
      var order = w.B.Call(IrType.I16, Cmp(module), r, d, words, W16(0));
      w.If(w.Cmp(IrCmpPred.Sge, order, W16(0)), () => {
        w.B.Call(IrType.Void, AddSub(module), r, r, d, words, W16(1));
        SetWord(w, quotient, wordIndex, w.B.Or(Word(w, quotient, wordIndex), w.B.Shl(W16(1), shift)));
      });
    });

    w.If(w.B.Xor(negativeN.Get(), negativeD.Get()), () => NegateCall(module, w, quotient, words));
    w.If(negativeN.Get(), () => NegateCall(module, w, r, words));
    CopyCall(module, w, q, quotient, words);
    CopyCall(module, w, rem, r, words);
    w.B.Ret();
  });

  /// <summary>
  /// <c>pb_wide_shift(d, a, count, words, kind)</c>: kind 0 shifts left, 1 right with the sign, 2 right
  /// with zeros. A count at or past the width leaves only the fill.
  /// </summary>
  public static IrFunction Shift(IrModule module) => Define(module, "pb_wide_shift", IrType.Void,
      [IrType.Ptr, IrType.Ptr, IrType.I16, IrType.I16, IrType.I16], (w, p) => {
    var (d, a, count, words, kind) = (p[0], p[1], p[2], p[3], p[4]);
    var t = NewBuffer(w, MaxWords);
    var fill = w.B.Select(w.B.And(w.Cmp(IrCmpPred.Eq, kind, W16(1)), Negative(w, a, words)), W16(-1), W16(0));
    var bits = w.B.Mul(words, W16(16));
    var amount = w.B.Select(w.Cmp(IrCmpPred.Ugt, count, bits), bits, count);
    var wordShift = w.B.Binary(IrBinaryOp.LShr, amount, W16(4));
    var bitShift = U32(w, w.B.And(amount, W16(15)));
    // the source word at k - offset, or the fill outside the value
    IrValue SourceWord(IrValue index) {
      var inside = w.B.And(w.Cmp(IrCmpPred.Sge, index, W16(0)), w.Cmp(IrCmpPred.Slt, index, words));
      var safe = w.B.Select(inside, index, W16(0));
      return w.B.Select(inside, Word(w, a, safe), fill);
    }
    For(w, W16(0), words, k => {
      w.If(w.Cmp(IrCmpPred.Eq, kind, W16(0)), () => {
        // left: the word wordShift below, with the high bits of the one below that
        var near = SourceWord(w.B.Sub(k, wordShift));
        var far = SourceWord(w.B.Sub(w.B.Sub(k, wordShift), W16(1)));
        var pair = w.B.Or(w.B.Shl(U32(w, near), w.I32(16)), U32(w, far));
        SetWord(w, t, k, High(w, w.B.Shl(pair, bitShift)));
      }, () => {
        var near = SourceWord(w.B.Add(k, wordShift));
        var far = SourceWord(w.B.Add(w.B.Add(k, wordShift), W16(1)));
        var pair = w.B.Or(w.B.Shl(U32(w, far), w.I32(16)), U32(w, near));
        SetWord(w, t, k, Low(w, w.B.Binary(IrBinaryOp.LShr, pair, bitShift)));
      });
    });
    CopyCall(module, w, d, t, words);
    w.B.Ret();
  });

  /// <summary>
  /// <c>pb_wide_tof(r, a, words, signed)</c>: the value as an EXT in the cell at r, accumulated from the top word down,
  /// sixteen bits at a time - every product and sum is exact until the value outgrows the x87's 64-bit
  /// significand, and from there each step rounds as the FPU does.
  /// </summary>
  public static IrFunction ToFloat(IrModule module) => Define(module, "pb_wide_tof", IrType.Void, [IrType.Ptr, IrType.Ptr, IrType.I16, IrType.I16], (w, p) => {
    var (real, a, words, signed) = (p[0], p[1], p[2], p[3]);
    var t = NewBuffer(w, MaxWords);
    CopyCall(module, w, t, a, words);
    var negative = w.B.And(w.Cmp(IrCmpPred.Ne, signed, W16(0)), Negative(w, t, words));
    w.If(negative, () => NegateCall(module, w, t, words));
    var sum = w.Variable(IrType.F80, w.Extended(0));
    Down(w, w.B.Sub(words, W16(1)), k => sum.Set(w.B.Binary(IrBinaryOp.FAdd,
      w.B.Binary(IrBinaryOp.FMul, sum.Get(), w.Extended(65536)),
      w.B.Cast(IrCastOp.SIToFP, U32(w, Word(w, t, k)), IrType.F80))));
    var result = w.Variable(IrType.F80, sum.Get());
    w.If(negative, () => result.Set(w.B.FNeg(sum.Get())));
    w.B.Store(result.Get(), real);
    w.B.Ret();
  });

  /// <summary>
  /// <c>pb_wide_fromf(d, x, words)</c>: the EXT in the cell at x stored into a wide integer, rounded to the nearest
  /// integer with ties to even as a store into any integer is. The words are peeled from the top: the
  /// value over 65536^k truncates to word k, and taking that back off is exact, because both are
  /// multiples of the same power of two. What is left at the end is the fraction the rounding reads.
  /// A magnitude past the width saturates to all ones rather than wrapping. The EXT crosses through
  /// memory in both directions because the 8086's routed ABI has no slot for an eighty-bit argument.
  /// </summary>
  public static IrFunction FromFloat(IrModule module) => Define(module, "pb_wide_fromf", IrType.Void, [IrType.Ptr, IrType.Ptr, IrType.I16], (w, p) => {
    var (d, real, words) = (p[0], p[1], p[2]);
    var x = w.B.Load(IrType.F80, real);
    var t = NewBuffer(w, MaxWords);
    var negative = w.Cmp(IrCmpPred.Folt, x, w.Extended(0));
    var m = w.Variable(IrType.F80, x);
    w.If(negative, () => m.Set(w.B.FNeg(x)));
    var scale = w.Variable(IrType.F80, w.Extended(1));
    For(w, W16(1), words, _ => scale.Set(w.B.Binary(IrBinaryOp.FMul, scale.Get(), w.Extended(65536))));
    Down(w, w.B.Sub(words, W16(1)), k => {
      var q = w.Variable(IrType.F80, w.B.Binary(IrBinaryOp.FDiv, m.Get(), scale.Get()));
      w.If(w.Cmp(IrCmpPred.Foge, q.Get(), w.Extended(65536)), () => q.Set(w.Extended(65535)));
      var word = w.B.Cast(IrCastOp.FPToSI, q.Get(), IrType.I32);
      SetWord(w, t, k, Low(w, word));
      m.Set(w.B.Binary(IrBinaryOp.FSub, m.Get(),
        w.B.Binary(IrBinaryOp.FMul, w.B.Cast(IrCastOp.SIToFP, word, IrType.F80), scale.Get())));
      scale.Set(w.B.Binary(IrBinaryOp.FDiv, scale.Get(), w.Extended(65536)));
    });
    var odd = w.Cmp(IrCmpPred.Ne, w.B.And(Word(w, t, W16(0)), W16(1)), W16(0));
    var up = w.B.Or(w.Cmp(IrCmpPred.Fogt, m.Get(), w.Extended(0.5)),
      w.B.And(w.Cmp(IrCmpPred.Foeq, m.Get(), w.Extended(0.5)), odd));
    w.If(up, () => Increment(w, t, words));
    w.If(negative, () => NegateCall(module, w, t, words));
    CopyCall(module, w, d, t, words);
    w.B.Ret();
  });

  /// <summary>One added to the value, in place.</summary>
  private static void Increment(IrWriter w, IrValue buffer, IrValue words) {
    var carry = w.Variable(IrType.I32, w.I32(1));
    For(w, W16(0), words, k => {
      var sum = w.B.Add(U32(w, Word(w, buffer, k)), carry.Get());
      SetWord(w, buffer, k, Low(w, sum));
      carry.Set(w.B.Binary(IrBinaryOp.LShr, sum, w.I32(16)));
    });
  }

  /// <summary>
  /// <c>pb_wide_val(d, text, length, words)</c>: the number at the start of a text, as INPUT reads one -
  /// leading blanks, an optional sign, then decimal digits up to the first character that is not one.
  /// Each digit is the value times ten plus the digit, carried word by word; digits past the width
  /// wrap, as every other store into the type does. An <c>&amp;H</c>, <c>&amp;O</c> (or bare
  /// <c>&amp;</c>) or <c>&amp;B</c> prefix reads the digits in that base instead, as the plain bit
  /// pattern they spell. The answer is 0 when the text goes on as a REAL number does - a point or an
  /// exponent letter right after the digits - so a caller that cares can read it as one instead, and
  /// 1 otherwise.
  /// </summary>
  public static IrFunction Val(IrModule module) => Define(module, "pb_wide_val", IrType.I16, [IrType.Ptr, IrType.Ptr, IrType.I16, IrType.I16], (w, p) => {
    var (d, text, length, words) = (p[0], p[1], p[2], p[3]);
    var t = NewBuffer(w, MaxWords);
    ClearCall(module, w, t, words);
    var at = w.Variable(IrType.I16, W16(0));
    IrValue More() => w.Cmp(IrCmpPred.Slt, at.Get(), length);
    IrValue Character() => w.B.Select(More(), w.B.ZExt(w.ByteAt(text, w.B.Select(More(), at.Get(), W16(0))), IrType.I16), W16(0));
    void Next() => at.Set(w.B.Add(at.Get(), W16(1)));
    IrValue Upper(IrValue c) => w.B.Select(w.B.And(w.Cmp(IrCmpPred.Uge, c, W16('a')), w.Cmp(IrCmpPred.Ule, c, W16('z'))),
      w.B.Sub(c, W16(32)), c);
    var blank = w.Variable(IrType.I1, IrBuilder.ConstBool(true));
    w.While(() => w.B.And(More(), blank.Get()), () => {
      var c = Character();
      blank.Set(w.B.Or(w.Cmp(IrCmpPred.Eq, c, W16(' ')), w.Cmp(IrCmpPred.Eq, c, W16(9))));
      w.If(blank.Get(), Next);
    });
    var negative = w.Variable(IrType.I1, IrBuilder.ConstBool(false));
    w.If(More(), () => {
      var c = Character();
      negative.Set(w.Cmp(IrCmpPred.Eq, c, W16('-')));
      w.If(w.B.Or(negative.Get(), w.Cmp(IrCmpPred.Eq, c, W16('+'))), Next);
    });
    var radix = w.Variable(IrType.I32, w.I32(10));
    w.If(w.Cmp(IrCmpPred.Eq, Character(), W16('&')), () => {
      Next();
      var letter = Upper(Character());
      radix.Set(w.I32(8));
      w.If(w.Cmp(IrCmpPred.Eq, letter, W16('H')), () => { radix.Set(w.I32(16)); Next(); },
        () => w.If(w.Cmp(IrCmpPred.Eq, letter, W16('B')), () => { radix.Set(w.I32(2)); Next(); },
          () => w.If(w.Cmp(IrCmpPred.Eq, letter, W16('O')), Next)));
    });
    var digits = w.Variable(IrType.I1, IrBuilder.ConstBool(true));
    w.While(() => w.B.And(More(), digits.Get()), () => {
      var c = Upper(Character());
      var value = w.B.Select(w.Cmp(IrCmpPred.Uge, c, W16('A')), w.B.Sub(c, W16('A' - 10)), w.B.Sub(c, W16('0')));
      var digit = w.B.Select(w.B.And(w.Cmp(IrCmpPred.Uge, c, W16('0')),
        w.B.Or(w.Cmp(IrCmpPred.Ule, c, W16('9')), w.Cmp(IrCmpPred.Uge, c, W16('A')))), value, W16(99));
      digits.Set(w.Cmp(IrCmpPred.Ult, U32(w, digit), radix.Get()));
      w.If(digits.Get(), () => {
        var carry = w.Variable(IrType.I32, U32(w, digit));
        For(w, W16(0), words, k => {
          var v = w.B.Add(w.B.Mul(U32(w, Word(w, t, k)), radix.Get()), carry.Get());
          SetWord(w, t, k, Low(w, v));
          carry.Set(w.B.Binary(IrBinaryOp.LShr, v, w.I32(16)));
        });
        Next();
      });
    });
    w.If(negative.Get(), () => NegateCall(module, w, t, words));
    CopyCall(module, w, d, t, words);
    var stop = Upper(Character());
    var real = w.B.And(w.Cmp(IrCmpPred.Eq, radix.Get(), w.I32(10)),
      w.B.Or(w.Cmp(IrCmpPred.Eq, stop, W16('.')), w.B.Or(w.Cmp(IrCmpPred.Eq, stop, W16('E')), w.Cmp(IrCmpPred.Eq, stop, W16('D')))));
    w.B.Ret(w.B.Select(real, W16(0), W16(1)));
  });

  /// <summary>
  /// <c>pb_wide_str(a, words, signed)</c>: the value as <c>STR$</c> writes a number - a minus sign or a
  /// space, then the digits. The digits come four at a time, dividing by 10000 from the top word down.
  /// </summary>
  public static IrFunction Str(IrModule module) => Define(module, "pb_wide_str", IrType.Ptr, [IrType.Ptr, IrType.I16, IrType.I16], (w, p) => {
    var (a, words, signed) = (p[0], p[1], p[2]);
    var t = NewBuffer(w, MaxWords);
    CopyCall(module, w, t, a, words);
    var negative = w.B.And(w.Cmp(IrCmpPred.Ne, signed, W16(0)), Negative(w, t, words));
    w.If(negative, () => NegateCall(module, w, t, words));
    // 155 digits are enough for 2^512, and one more for the sign
    const int digits = 160;
    var text = w.Buffer(digits);
    var at = w.Variable(IrType.I16, W16(digits));
    var more = w.Variable(IrType.I1, IrBuilder.ConstBool(true));
    w.While(() => more.Get(), () => {
      var remainder = w.Variable(IrType.I32, w.I32(0));
      Down(w, w.B.Sub(words, W16(1)), k => {
        var current = w.B.Or(w.B.Shl(remainder.Get(), w.I32(16)), U32(w, Word(w, t, k)));
        var quotient = w.B.Binary(IrBinaryOp.UDiv, current, w.I32(10000));
        SetWord(w, t, k, Low(w, quotient));
        // the remainder from the quotient: one divide where a URem would ask for a second
        remainder.Set(w.B.Sub(current, w.B.Mul(quotient, w.I32(10000))));
      });
      var any = w.Variable(IrType.I16, W16(0));
      For(w, W16(0), words, k => any.Set(w.B.Or(any.Get(), Word(w, t, k))));
      more.Set(w.Cmp(IrCmpPred.Ne, any.Get(), W16(0)));
      // four digits, or as many as the last group has when nothing is left above it
      var group = w.Variable(IrType.I32, remainder.Get());
      var written = w.Variable(IrType.I16, W16(0));
      w.While(() => w.B.Or(w.Cmp(IrCmpPred.Ne, group.Get(), w.I32(0)),
          w.B.And(more.Get(), w.Cmp(IrCmpPred.Slt, written.Get(), W16(4)))), () => {
        at.Set(w.B.Sub(at.Get(), W16(1)));
        var tenth = w.B.Binary(IrBinaryOp.UDiv, group.Get(), w.I32(10));
        w.SetByte(text, at.Get(), w.B.Trunc(w.B.Add(w.B.Sub(group.Get(), w.B.Mul(tenth, w.I32(10))), w.I32('0')), IrType.I8));
        group.Set(tenth);
        written.Set(w.B.Add(written.Get(), W16(1)));
      });
    });
    // zero has no digit yet
    w.If(w.Cmp(IrCmpPred.Eq, at.Get(), W16(digits)), () => {
      at.Set(w.B.Sub(at.Get(), W16(1)));
      w.SetByte(text, at.Get(), w.I8('0'));
    });
    at.Set(w.B.Sub(at.Get(), W16(1)));
    w.SetByte(text, at.Get(), w.B.Select(negative, w.I8('-'), w.I8(' ')));
    var fromFixed = module.FindFunction("rt_str_from_fixed")
      ?? module.AddFunction(new IrFunction("rt_str_from_fixed", IrType.Ptr, [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var length = w.B.SExt(w.B.Sub(W16(digits), at.Get()), IrType.I32);
    w.B.Ret(w.B.Call(IrType.Ptr, fromFixed, w.B.Gep(text, at.Get()), length));
  });

  /// <summary>The string handle of <paramref name="length"/> bytes at <paramref name="text"/>.</summary>
  private static IrValue MakeString(IrModule module, IrWriter w, IrValue text, IrValue length) {
    var fromFixed = module.FindFunction("rt_str_from_fixed")
      ?? module.AddFunction(new IrFunction("rt_str_from_fixed", IrType.Ptr, [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    return w.B.Call(IrType.Ptr, fromFixed, text, w.B.SExt(length, IrType.I32));
  }

  /// <summary>
  /// <c>pb_wide_radix(a, words, packed)</c>: <c>HEX$</c>, <c>OCT$</c> or <c>BIN$</c> of the value at its
  /// own width - the two's-complement pattern of all <c>16 * words</c> bits, so a negative value shows
  /// every bit of its type and no more. <paramref name="packed"/> is <c>(minimum digits &lt;&lt; 8) |
  /// bits per digit</c>, the runtime's own packing: leading zeros are dropped down to the minimum,
  /// which pads and never truncates. A digit straddling two words reads both.
  /// </summary>
  public static IrFunction Radix(IrModule module) => Define(module, "pb_wide_radix", IrType.Ptr, [IrType.Ptr, IrType.I16, IrType.I32], (w, p) => {
    var (a, words, packed) = (p[0], p[1], p[2]);
    var bits = w.B.Trunc(w.B.And(packed, w.I32(0xFF)), IrType.I16);
    var least = w.B.Trunc(w.B.And(w.B.Binary(IrBinaryOp.LShr, packed, w.I32(8)), w.I32(0xFF)), IrType.I16);
    var mask = w.B.Sub(w.B.Shl(w.I32(1), w.B.ZExt(bits, IrType.I32)), w.I32(1));
    // the digits the whole width takes, counted rather than divided: a word division the optimizer
    // proves small is one the 16-bit selector has no form for
    var allDigits = w.Variable(IrType.I16, W16(0));
    var covered = w.Variable(IrType.I16, W16(0));
    w.While(() => w.Cmp(IrCmpPred.Slt, covered.Get(), w.B.Mul(words, W16(16))), () => {
      covered.Set(w.B.Add(covered.Get(), bits));
      allDigits.Set(w.B.Add(allDigits.Get(), W16(1)));
    });
    var all = allDigits.Get();
    // digit k counted from the low end; past the value's own digits it is a zero of padding
    IrValue Digit(IrValue k) {
      var result = w.Variable(IrType.I32, w.I32(0));
      w.If(w.Cmp(IrCmpPred.Slt, k, all), () => {
        var position = w.B.Mul(k, bits);
        var index = w.B.Binary(IrBinaryOp.LShr, position, W16(4));
        var window = w.Variable(IrType.I32, U32(w, Word(w, a, index)));
        var above = w.B.Add(index, W16(1));
        w.If(w.Cmp(IrCmpPred.Slt, above, words), () => window.Set(w.B.Or(window.Get(), w.B.Shl(U32(w, Word(w, a, above)), w.I32(16)))));
        result.Set(w.B.And(w.B.Binary(IrBinaryOp.LShr, window.Get(), w.B.ZExt(w.B.And(position, W16(15)), IrType.I32)), mask));
      });
      return result.Get();
    }
    var count = w.Variable(IrType.I16, all);
    w.While(() => w.B.And(w.Cmp(IrCmpPred.Sgt, count.Get(), W16(1)),
        w.Cmp(IrCmpPred.Eq, Digit(w.B.Sub(count.Get(), W16(1))), w.I32(0))),
      () => count.Set(w.B.Sub(count.Get(), W16(1))));
    w.If(w.Cmp(IrCmpPred.Slt, count.Get(), least), () => count.Set(least));
    var text = w.Buffer(512);
    var at = w.Variable(IrType.I16, W16(0));
    w.While(() => w.Cmp(IrCmpPred.Slt, at.Get(), count.Get()), () => {
      var digit = w.B.Trunc(Digit(w.B.Sub(w.B.Sub(count.Get(), W16(1)), at.Get())), IrType.I8);
      w.SetByte(text, at.Get(), w.B.Select(w.Cmp(IrCmpPred.Ult, digit, w.I8(10)),
        w.B.Add(digit, w.I8('0')), w.B.Add(digit, w.I8('A' - 10))));
      at.Set(w.B.Add(at.Get(), W16(1)));
    });
    w.B.Ret(MakeString(module, w, text, count.Get()));
  });

  /// <summary>
  /// <c>pb_wide_using(a, words, signed, spec)</c>: one numeric <c>PRINT USING</c> field of an integer,
  /// exactly - the runtime's own field rendering (right-aligned in the width, a minus sign, optional
  /// thousands commas, the decimals as zeros) over every digit of the value instead of over a
  /// 32-bit integer. <paramref name="spec"/> is the field's packed word: the width in its second byte,
  /// the decimals in the low seven bits and grouping in bit 7.
  /// </summary>
  public static IrFunction Using(IrModule module) => Define(module, "pb_wide_using", IrType.Ptr, [IrType.Ptr, IrType.I16, IrType.I16, IrType.I32], (w, p) => {
    var (a, words, signed, spec) = (p[0], p[1], p[2], p[3]);
    var width = w.B.Trunc(w.B.And(w.B.Binary(IrBinaryOp.LShr, spec, w.I32(8)), w.I32(0xFF)), IrType.I16);
    var decimals = w.B.Trunc(w.B.And(spec, w.I32(0x7F)), IrType.I16);
    var group = w.Cmp(IrCmpPred.Ne, w.B.And(spec, w.I32(0x80)), w.I32(0));
    var t = NewBuffer(w, MaxWords);
    CopyCall(module, w, t, a, words);
    var negative = w.B.And(w.Cmp(IrCmpPred.Ne, signed, W16(0)), Negative(w, t, words));
    w.If(negative, () => NegateCall(module, w, t, words));
    // the digits, least significant first: one division by ten per digit, from the top word down
    var digits = w.Buffer(160);
    var count = w.Variable(IrType.I16, W16(0));
    var more = w.Variable(IrType.I1, IrBuilder.ConstBool(true));
    w.While(() => more.Get(), () => {
      var remainder = w.Variable(IrType.I32, w.I32(0));
      Down(w, w.B.Sub(words, W16(1)), k => {
        var current = w.B.Or(w.B.Shl(remainder.Get(), w.I32(16)), U32(w, Word(w, t, k)));
        var quotient = w.B.Binary(IrBinaryOp.UDiv, current, w.I32(10));
        SetWord(w, t, k, Low(w, quotient));
        remainder.Set(w.B.Sub(current, w.B.Mul(quotient, w.I32(10))));
      });
      w.SetByte(digits, count.Get(), w.B.Add(w.B.Trunc(remainder.Get(), IrType.I8), w.I8('0')));
      count.Set(w.B.Add(count.Get(), W16(1)));
      var any = w.Variable(IrType.I16, W16(0));
      For(w, W16(0), words, k => any.Set(w.B.Or(any.Get(), Word(w, t, k))));
      more.Set(w.Cmp(IrCmpPred.Ne, any.Get(), W16(0)));
    });
    // the groups of three, counted rather than divided (see pb_wide_radix): phase is the number of
    // digits still to come, modulo three
    var commas = w.Variable(IrType.I16, W16(0));
    var phase = w.Variable(IrType.I16, count.Get());
    w.While(() => w.Cmp(IrCmpPred.Sge, phase.Get(), W16(3)), () => {
      phase.Set(w.B.Sub(phase.Get(), W16(3)));
      w.If(group, () => commas.Set(w.B.Add(commas.Get(), W16(1))));
    });
    w.If(w.B.And(group, w.Cmp(IrCmpPred.Eq, phase.Get(), W16(0))), () => commas.Set(w.B.Sub(commas.Get(), W16(1))));
    var fraction = w.B.Select(w.Cmp(IrCmpPred.Sgt, decimals, W16(0)), w.B.Add(decimals, W16(1)), W16(0));
    var printed = w.B.Add(w.B.Add(count.Get(), commas.Get()), w.B.Add(w.B.Select(negative, W16(1), W16(0)), fraction));
    var output = w.Buffer(512);
    var length = w.Variable(IrType.I16, W16(0));
    void Emit(IrValue character) {
      w.SetByte(output, length.Get(), character);
      length.Set(w.B.Add(length.Get(), W16(1)));
    }
    var pad = w.Variable(IrType.I16, w.B.Sub(width, printed));
    w.While(() => w.Cmp(IrCmpPred.Sgt, pad.Get(), W16(0)), () => {
      Emit(w.I8(' '));
      pad.Set(w.B.Sub(pad.Get(), W16(1)));
    });
    w.If(negative, () => Emit(w.I8('-')));
    var left = w.Variable(IrType.I16, count.Get());
    w.While(() => w.Cmp(IrCmpPred.Sgt, left.Get(), W16(0)), () => {
      left.Set(w.B.Sub(left.Get(), W16(1)));
      Emit(w.ByteAt(digits, left.Get()));
      phase.Set(w.B.Select(w.Cmp(IrCmpPred.Eq, phase.Get(), W16(0)), W16(2), w.B.Sub(phase.Get(), W16(1))));
      w.If(w.B.And(group, w.B.And(w.Cmp(IrCmpPred.Sgt, left.Get(), W16(0)), w.Cmp(IrCmpPred.Eq, phase.Get(), W16(0)))),
        () => Emit(w.I8(',')));
    });
    w.If(w.Cmp(IrCmpPred.Sgt, decimals, W16(0)), () => {
      Emit(w.I8('.'));
      var zeros = w.Variable(IrType.I16, decimals);
      w.While(() => w.Cmp(IrCmpPred.Sgt, zeros.Get(), W16(0)), () => {
        Emit(w.I8('0'));
        zeros.Set(w.B.Sub(zeros.Get(), W16(1)));
      });
    });
    w.B.Ret(MakeString(module, w, output, length.Get()));
  });
}
