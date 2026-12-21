using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// pb36's exact integer text (<see cref="Syntax.LanguageFeature.ExactIntegerText"/>): a 64-bit value
/// read from text keeps every digit, and HEX$/OCT$/BIN$ and PRINT USING render a value at its own
/// width. The digit work is done by <see cref="WideIntegerHelpers"/>, whose routines take any run of
/// words - four for a QUAD or QWORD - so a 64-bit value is simply the narrowest wide one.
/// </summary>
public sealed partial class IrLowering {

  /// <summary>pb36's exact integer text: 64-bit digits, radix and USING at the value's own width, BIT() over 64 bits.</summary>
  private bool ExactIntegerText => DialectFacts.IsAvailable(LanguageFeature.ExactIntegerText, this._model.EffectiveDialect);

  /// <summary>Whether a 64-bit target reads its text exactly: always for a QWORD, which PB 3.5 never had; in pb36 for a QUAD too.</summary>
  private bool ReadsQuadExactly(PbType type)
    => type is ScalarType { IsFloat: false, ByteSize: 8 } scalar && (!scalar.Signed || this.ExactIntegerText);

  /// <summary>
  /// The number a string handle spells, as a 64-bit integer of <paramref name="type"/>. The digits
  /// are read exactly - VAL's DOUBLE keeps only 53 bits of them - and wrap to the width as any store
  /// does; <c>&amp;H</c>, <c>&amp;O</c> and <c>&amp;B</c> spell the bit pattern. Text that goes on as
  /// a REAL number does (<c>1.5</c>, <c>1E3</c>) is read by VAL after all and rounded as a DOUBLE
  /// stored into the type is, so only the integers change.
  /// </summary>
  private IrValue QuadFromText(IrValue text, ScalarType type) {
    const int length = 192;
    this.WidePoolForThisFunction();
    var buffer = this._wideTextCell ??= this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I8) { Count = length, Name = "wide.text" });
    this._b.Call(IrType.Void, this.RuntimeFn("rt_str_to_fixed", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
      buffer, new IrConstantInt(IrType.I32, length), text);
    var cell = this.QuadCell();
    var whole = this._b.Call(IrType.I16, WideIntegerHelpers.Val(this._module!), cell, buffer,
      new IrConstantInt(IrType.I16, length), new IrConstantInt(IrType.I16, 4));
    var real = this.NewBlock("val.real");
    var done = this.NewBlock("val.done");
    this._b.CondBr(this._b.Cmp(IrCmpPred.Eq, whole, new IrConstantInt(IrType.I16, 0)), real, done);
    this._b.Position(real);
    var again = this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_from_fixed", IrType.Ptr, IrType.Ptr, IrType.I32),
      buffer, new IrConstantInt(IrType.I32, length));
    var number = this._b.Call(IrType.F64, this.RuntimeFn("rt_str_val", IrType.F64, IrType.Ptr), again);
    this._b.Store(this.Coerce(number, PbType.Double, type), cell);
    this._b.Br(done);
    this._b.Position(done);
    return this._b.Load(MapType(type), cell);
  }

  /// <summary>
  /// HEX$/OCT$/BIN$ at the argument's own width, or null where the classic routine already answers
  /// it. A wide value always comes here; under pb36 an INT8 shows its own eight bits (the classic
  /// routine sees it widened to an INTEGER, so -128 was FF80), and a 32- or 64-bit value all of its
  /// bits (the classic routine takes a LONG, reads one whose top half is all ones as a sign-extended
  /// INTEGER, and drops the top half of a QUAD).
  /// </summary>
  private IrValue? LowerOwnWidthRadix(CallOrIndexExpr ci, string name) {
    var argumentType = this._model.TypeOf(ci.Arguments[0]);
    var exact = this.ExactIntegerText;
    if (argumentType is not WideIntType
        && !(exact && argumentType is ScalarType { IsFloat: false, ByteSize: 4 or 8 } or ScalarType { IsFloat: false, ByteSize: 1, Signed: true }))
      return null;
    // a 32-bit constant whose pattern is not one of -32768..-1, the only values the classic routine
    // cuts to 16 bits, already prints at its own width there - without bringing in the word routine
    if (argumentType is ScalarType { ByteSize: 4 } && this._folder.TryFold(ci.Arguments[0]) is { Integer: { } constant }
        && (int)(uint)(ulong)constant is not (>= -32768 and <= -1))
      return null;
    if (ci.Arguments.Count > 1 && ci.Arguments[1] is not IntegerLiteralExpr)
      throw new IrLoweringException($"{name} with a non-constant digit count");
    var bitsPerDigit = name.ToUpperInvariant() switch { "HEX$" => 4, "OCT$" => 3, _ => 1 };
    var digits = ci.Arguments.Count > 1 ? Math.Clamp((int)((IntegerLiteralExpr)ci.Arguments[1]).Value, 1, 255) : 1;
    var packed = new IrConstantInt(IrType.I32, (digits << 8) | bitsPerDigit);

    if (argumentType is ScalarType { ByteSize: 1 } small) {
      // eight bits: the classic routine, given the byte zero-extended, prints exactly them
      var byteValue = this.Coerce(this.LowerExpr(ci.Arguments[0]), small, small);
      return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_radix", IrType.Ptr, IrType.I32, IrType.I32),
        this._b.ZExt(byteValue, IrType.I32), ci.Arguments.Count > 1
          ? new IrConstantInt(IrType.I32, (Math.Clamp(digits, 1, 32) << 8) | bitsPerDigit)
          : new IrConstantInt(IrType.I32, (1 << 8) | bitsPerDigit));
    }
    if (argumentType is ScalarType { ByteSize: 4 } four)
      return this.OwnWidthRadix32(ci, four, bitsPerDigit, ci.Arguments.Count > 1 ? Math.Clamp(digits, 1, 32) : null);
    return this.WithIntegerWords(ci.Arguments[0], (words, count, _) =>
      this._b.Call(IrType.Ptr, WideIntegerHelpers.Radix(this._module!), words, count, packed));
  }

  /// <summary>
  /// HEX$/OCT$/BIN$ of a LONG or DWORD at 32 bits, through the classic routine. That routine prints
  /// every bit of a 32-bit value except one whose top 17 bits are all set (-32768..-1 as a LONG),
  /// which it cuts to 16 bits. For those the value is printed one digit short - shifted right
  /// logically by a digit, its top bits are no longer all set - and its last digit after it; the
  /// digit count, less one for that digit, still pads the front. No word routine and no cell are
  /// involved, so a program keeps rendering as PB 3.5 source.
  /// </summary>
  private IrValue OwnWidthRadix32(CallOrIndexExpr ci, ScalarType type, int bitsPerDigit, int? digits) {
    IrValue I32(long v) => new IrConstantInt(IrType.I32, v);
    // the one-argument form keeps its own entry (rt_str_hex and the others), the counted one the
    // packed routine, exactly as the classic lowering calls them
    var single = this.RuntimeFn(bitsPerDigit switch { 4 => "rt_str_hex", 3 => "rt_str_oct", _ => "rt_str_bin" }, IrType.Ptr, IrType.I32);
    var value = this.Coerce(this.LowerExpr(ci.Arguments[0]), type, PbType.Long);
    var cut = this._b.And(
      this._b.Cmp(IrCmpPred.Eq, this._b.Binary(IrBinaryOp.LShr, value, I32(16)), I32(0xFFFF)),
      this._b.Cmp(IrCmpPred.Ne, this._b.And(value, I32(0x8000)), I32(0)));
    var front = this._b.Select(cut, this._b.Binary(IrBinaryOp.LShr, value, I32(bitsPerDigit)), value);
    var text = digits is { } count
      ? this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_radix", IrType.Ptr, IrType.I32, IrType.I32), front,
          count > 1
            ? this._b.SExt(this._b.Select(cut, new IrConstantInt(IrType.I16, ((count - 1) << 8) | bitsPerDigit),
                new IrConstantInt(IrType.I16, (count << 8) | bitsPerDigit)), IrType.I32)   // a WORD, as the ABI passes it
            : I32((1 << 8) | bitsPerDigit))
      : this._b.Call(IrType.Ptr, single, front);
    var last = this._b.Call(IrType.Ptr, single, this._b.And(value, I32((1 << bitsPerDigit) - 1)));
    // LEFT$'s count is a WORD, widened as every count is (WordArg)
    var keep = this._b.SExt(this._b.Select(cut, new IrConstantInt(IrType.I16, 1), new IrConstantInt(IrType.I16, 0)), IrType.I32);
    var kept = this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_left", IrType.Ptr, IrType.Ptr, IrType.I32), last, keep);
    return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_concat", IrType.Ptr, IrType.Ptr, IrType.Ptr), text, kept);
  }


  /// <summary>
  /// A numeric PRINT USING field rendered exactly, or null where the classic scaled-LONG field already
  /// renders the value right: a wide value always, and under pb36 a QUAD, a QWORD and a DWORD (the
  /// classic field rounds the value into a LONG, so a DWORD of 2^31 or more printed negative and a
  /// QUAD above 2^31 printed nonsense).
  /// </summary>
  private IrValue? ExactUsingField(Expression value, IrValue spec) {
    var type = this._model.TypeOf(value);
    if (type is not WideIntType
        && !(this.ExactIntegerText && type is ScalarType { IsFloat: false } s && (s.ByteSize == 8 || s is { ByteSize: 4, Signed: false })))
      return null;
    return this.WithIntegerWords(value, (words, count, signed) =>
      this._b.Call(IrType.Ptr, WideIntegerHelpers.Using(this._module!), words, count, signed, spec));
  }

  /// <summary>
  /// Runs <paramref name="use"/> with an integer expression laid out as words, low first: a wide
  /// value where it stands or in a temporary, a narrower one in the function's QUAD cell, zero- or
  /// sign-extended to the four words of a QUAD.
  /// </summary>
  private IrValue WithIntegerWords(Expression value, Func<IrValue, IrValue, IrValue, IrValue> use) {
    var type = this._model.TypeOf(value);
    if (type is WideIntType wide) {
      var mark = this.WideMark();
      var words = this.WideTemp(wide);
      this.LowerWideInto(value, words, wide);
      var answer = use(words, new IrConstantInt(IrType.I16, wide.Words), new IrConstantInt(IrType.I16, wide.Signed ? 1 : 0));
      this.WideRelease(mark);
      return answer;
    }
    var scalar = (ScalarType)type;
    var lowered = this.Coerce(this.LowerExpr(value), type, scalar);
    var quad = lowered.Type.Bits == 64 ? lowered
      : scalar.Signed ? this._b.SExt(lowered, IrType.I64) : this._b.ZExt(lowered, IrType.I64);
    var cell = this.QuadCell();
    this._b.Store(quad, cell);
    // a narrower value's top words are its extension, so 32 bits are two words and show as two
    var count = scalar.ByteSize == 8 ? 4 : 2;
    return use(cell, new IrConstantInt(IrType.I16, count), new IrConstantInt(IrType.I16, scalar.Signed ? 1 : 0));
  }
}
