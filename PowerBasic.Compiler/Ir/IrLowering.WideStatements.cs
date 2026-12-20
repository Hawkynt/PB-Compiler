using PowerBasic.Compiler.Hir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// The statements that take a pb36 wide integer (<c>INT128</c> .. <c>UINT512</c>) as their subject:
/// <c>SELECT CASE</c>, <c>FOR</c>, <c>BIT</c>, <c>SWAP</c>, <c>INCR</c>/<c>DECR</c>, <c>GET</c>/<c>PUT</c>
/// and <c>INPUT</c>, and the result of a <c>FUNCTION</c> that returns one. Each works on the words in
/// memory through the routines in <see cref="WideIntegerHelpers"/>, as the expressions in
/// <c>IrLowering.WideIntegers</c> do.
/// </summary>
public sealed partial class IrLowering {

  /// <summary>
  /// A FUNCTION returning a wide integer writes its result through the hidden trailing pointer its
  /// caller passes (see <see cref="IsWideResultProcedure"/>). The result variable IS that cell, and it
  /// starts at zero like every other variable.
  /// </summary>
  private void BindWideResult(ProcedureSymbol? proc, IrFunction fn) {
    if (proc is null || !IsWideResultProcedure(proc) || this._resultVar is not { Type: WideIntType wide } result)
      return;
    var cell = fn.Parameters[^1];
    this._addr[result] = cell;
    this.FillWords(cell, 0, wide.Words, new IrConstantInt(IrType.I16, 0));
  }

  /// <summary>
  /// <c>SELECT CASE</c> on a wide subject: the subject is computed once into a cell of its own, and
  /// each selector is a wide comparison against it. The block structure is the scalar one's.
  /// </summary>
  private void LowerWideSelect(HirSelectStatement s, WideIntType type) {
    var subject = this.WideTemp(type);
    this.LowerWideInto(s.Subject, subject, type);

    var endsel = this.NewBlock("sel.end");
    HirCaseArm? elseArm = null;
    var arms = new List<HirCaseArm>();
    foreach (var arm in s.Arms) {
      if (arm.Selectors.Count == 0)
        elseArm = arm;
      else
        arms.Add(arm);
    }

    this._loops.Push(new LoopContext(ExitKind.Select, endsel, endsel));
    foreach (var arm in arms) {
      var body = this.NewBlock("sel.case");
      var next = this.NewBlock("sel.next");
      IrValue? cond = null;
      foreach (var selector in arm.Selectors) {
        var test = this.WideSelectorTest(subject, type, selector);
        cond = cond is null ? test : this._b.Or(cond, test);
      }
      this._b.CondBr(cond!, body, next);
      this._b.Position(body);
      this.LowerHirStatements(arm.Body);
      if (!this.Terminated)
        this._b.Br(endsel);
      this._b.Position(next);
    }

    if (elseArm is not null)
      this.LowerHirStatements(elseArm.Body);
    this._loops.Pop();
    if (!this.Terminated)
      this._b.Br(endsel);
    this._b.Position(endsel);
  }

  private IrValue WideSelectorTest(IrValue subject, WideIntType type, CaseSelector selector) {
    if (selector.IsComparison is { } cmp)
      return this.WideCaseCompare(subject, type, cmp, selector.Value!);
    if (selector.RangeUpper is { } upper)
      return this._b.And(this.WideCaseCompare(subject, type, CaseComparison.GreaterEqual, selector.Value!),
        this.WideCaseCompare(subject, type, CaseComparison.LessEqual, upper));
    if (selector.Value is { } value)
      return this.WideCaseCompare(subject, type, CaseComparison.Equal, value);
    throw new IrLoweringException("empty CASE selector");
  }

  /// <summary>
  /// A CASE test of a native subject against a wide value - <c>SELECT CASE q&amp;&amp;</c> with a
  /// literal past QUAD's range: the subject is extended to the value's width and compared there.
  /// </summary>
  private IrValue WideCaseTest(IrValue subject, PbType subjectPb, CaseComparison op, Expression rightExpr) {
    if (subjectPb is not ScalarType { IsFloat: false } narrow || this._model.TypeOf(rightExpr) is not WideIntType type)
      throw new IrLoweringException("comparison of non-scalar operands");
    var mark = this.WideMark();
    var cell = this.WideTemp(type);
    this.ExtendIntoWide(cell, type, narrow, subject);
    var test = this.WideCaseCompare(cell, type, op, rightExpr);
    this.WideRelease(mark);
    return test;
  }

  /// <summary>The words at <paramref name="subject"/> against a CASE value, at the wider of the two types.</summary>
  private IrValue WideCaseCompare(IrValue subject, WideIntType subjectType, CaseComparison op, Expression value) {
    var mark = this.WideMark();
    var type = this._model.TypeOf(value) is WideIntType w && w.ByteSize > subjectType.ByteSize ? w : subjectType;
    var left = subject;
    if (type != subjectType) {
      left = this.WideTemp(type);
      this.CopyWide(left, subject, type, subjectType);
    }
    var right = this.WideTemp(type);
    this.LowerWideInto(value, right, type);
    var order = this.WideOrder(left, right, type);
    this.WideRelease(mark);
    var pred = op switch {
      CaseComparison.Equal => IrCmpPred.Eq,
      CaseComparison.NotEqual => IrCmpPred.Ne,
      CaseComparison.Less => IrCmpPred.Slt,
      CaseComparison.LessEqual => IrCmpPred.Sle,
      CaseComparison.Greater => IrCmpPred.Sgt,
      CaseComparison.GreaterEqual => IrCmpPred.Sge,
      _ => throw new IrLoweringException($"case comparison {op}"),
    };
    return this._b.Cmp(pred, order, new IrConstantInt(IrType.I16, 0));
  }

  /// <summary>
  /// <c>FOR</c> over a wide counter. The limit and step are computed once into cells of their own.
  ///
  /// <para>
  /// The step's sign picks the direction: a negative step counts down. A step of a signed type whose
  /// top bit is set is negative even when the counter is unsigned - <c>STEP -1</c> on a
  /// <c>UINT256</c> counts down by one rather than up by 2^256 - 1. The loop ends when the distance
  /// left to the limit is smaller than the step, which is asked BEFORE the counter moves: at the top of
  /// the type's range the counter would otherwise wrap past the limit and never reach the test. The
  /// counter still takes the step on the way out, so it holds the first value past the limit
  /// afterwards, as every FOR counter does.
  /// </para>
  /// </summary>
  private void LowerWideFor(HirForStatement f, VariableSymbol symbol, WideIntType type) {
    var counter = this.SlotFor(symbol);
    var words = new IrConstantInt(IrType.I16, type.Words);
    var limit = this.WideTemp(type);
    var step = this.WideTemp(type);
    var magnitude = this.WideTemp(type);
    var left = this.WideTemp(type);

    this.LowerWideInto(f.From, counter, type);
    this.LowerWideInto(f.To, limit, type);
    if (f.Step is { } stepExpression)
      this.LowerWideInto(stepExpression, step, type);
    else
      this.WriteWideConstant(step, 1, type);

    // the direction: only a step whose own type is signed can be negative
    var stepSigned = f.Step is null ? false : this._model.TypeOf(f.Step) switch {
      WideIntType w => w.Signed,
      ScalarType scalar => scalar.Signed || scalar.IsFloat,
      _ => true,
    };
    IrValue descending = IrBuilder.ConstBool(false);
    if (stepSigned)
      descending = this._b.Cmp(IrCmpPred.Slt,
        this._b.Load(IrType.I16, this.WideWordAddress(step, type.Words - 1)), new IrConstantInt(IrType.I16, 0));
    var directionSlot = this.CaptureAcrossEventPoll(descending, symbol.Name + ".down");
    IrValue Descending() => this.ReloadAcrossEventPoll(descending, directionSlot);
    // |step|, which the distance to the limit is measured against
    this.CopyWide(magnitude, step, type, type);
    if (stepSigned) {
      var negate = this.NewBlock("wfor.neg");
      var ready = this.NewBlock("wfor.ready");
      this._b.CondBr(Descending(), negate, ready);
      this._b.Position(negate);
      this._b.Call(IrType.Void, WideIntegerHelpers.Neg(this._module!), magnitude, magnitude, words);
      this._b.Br(ready);
      this._b.Position(ready);
    }

    var header = this.NewBlock("for.head");
    header.IsSourceEmptyLoopHeader = f.IsSourceEmpty;
    var body = this.NewBlock("for.body");
    var inc = this.NewBlock("for.inc");
    var exit = this.NewBlock("for.exit");
    this._b.Br(header);

    this._b.Position(header);
    this.PollEventTraps();
    var order = this.WideOrder(counter, limit, type);
    var zero = new IrConstantInt(IrType.I16, 0);
    var inRange = this._b.Select(Descending(),
      this._b.Cmp(IrCmpPred.Sge, order, zero), this._b.Cmp(IrCmpPred.Sle, order, zero));
    this._b.CondBr(inRange, body, exit);

    this._b.Position(body);
    this._loops.Push(new LoopContext(ExitKind.For, exit, inc));
    this.LowerHirStatements(f.Body);
    this._loops.Pop();
    if (!this.Terminated)
      this._b.Br(inc);

    this._b.Position(inc);
    // the distance left: limit - counter going up, counter - limit going down, both unsigned
    var up = this.NewBlock("wfor.up");
    var down = this.NewBlock("wfor.down");
    var measured = this.NewBlock("wfor.measured");
    this._b.CondBr(Descending(), down, up);
    this._b.Position(up);
    this.WideAddSub(left, limit, counter, type, subtract: true);
    this._b.Br(measured);
    this._b.Position(down);
    this.WideAddSub(left, counter, limit, type, subtract: true);
    this._b.Br(measured);
    this._b.Position(measured);
    var last = this._b.Cmp(IrCmpPred.Slt, this.WideOrder(left, magnitude, type, signed: false), zero);
    this.WideAddSub(counter, counter, step, type, subtract: false);
    this._b.CondBr(last, exit, header);

    this._b.Position(exit);
  }

  /// <summary><c>d = a + b</c> or <c>a - b</c> at the type's width.</summary>
  private void WideAddSub(IrValue destination, IrValue left, IrValue right, WideIntType type, bool subtract)
    => this._b.Call(IrType.Void, WideIntegerHelpers.AddSub(this._module!), this.NearWide(destination, type), this.NearWide(left, type),
      this.NearWide(right, type), new IrConstantInt(IrType.I16, type.Words), new IrConstantInt(IrType.I16, subtract ? 1 : 0));

  /// <summary>
  /// The word holding bit <paramref name="index"/> and the bit's mask in it. A bit number outside the
  /// value - negative or at least the width - answers word 0 with an empty mask, so a BIT statement
  /// leaves the value alone and BIT() reads zero, as for the native types.
  /// </summary>
  private (IrValue Word, IrValue Mask) WideBitPosition(IrValue words, IrValue index, WideIntType type) {
    var inRange = this._b.Cmp(IrCmpPred.Ult, index, new IrConstantInt(IrType.I32, type.Words * 16));
    var low = this._b.Trunc(index, IrType.I16);
    var wordIndex = this._b.Select(inRange, this._b.Binary(IrBinaryOp.LShr, low, new IrConstantInt(IrType.I16, 4)),
      new IrConstantInt(IrType.I16, 0));
    var mask = this._b.Select(inRange,
      this._b.Shl(new IrConstantInt(IrType.I16, 1), this._b.And(low, new IrConstantInt(IrType.I16, 15))),
      new IrConstantInt(IrType.I16, 0));
    return (this._b.Gep(words, wordIndex, IrType.I16), mask);
  }

  /// <summary><c>BIT SET</c> / <c>RESET</c> / <c>TOGGLE</c> of one bit of a wide variable.</summary>
  private void LowerWideBitStmt(BitStmt bit, IrValue index, WideIntType type) {
    var place = this.WideAddress(bit.Target);
    var words = this.NearWide(place, type);
    var (address, mask) = this.WideBitPosition(words, index, type);
    var value = this._b.Load(IrType.I16, address);
    this._b.Store(bit.Op switch {
      BitOp.Set => this._b.Or(value, mask),
      BitOp.Reset => this._b.And(value, this._b.Xor(mask, new IrConstantInt(IrType.I16, -1))),
      _ => this._b.Xor(value, mask),
    }, address);
    if (!ReferenceEquals(words, place))
      this.CopyWide(place, words, type, type);
  }

  /// <summary><c>BIT(w, n)</c>: bit n of a wide value, 0 or 1.</summary>
  private IrValue LowerWideBit(CallOrIndexExpr call, WideIntType type) {
    var mark = this.WideMark();
    var value = this.NearWide(this.LowerWideAsValue(call.Arguments[0], type), type);
    var index = this.Coerce(this.LowerExpr(call.Arguments[1]), this._model.TypeOf(call.Arguments[1]), PbType.Long);
    var (address, mask) = this.WideBitPosition(value, index, type);
    var set = this._b.Cmp(IrCmpPred.Ne, this._b.And(this._b.Load(IrType.I16, address), mask), new IrConstantInt(IrType.I16, 0));
    this.WideRelease(mark);
    return this.Coerce(this._b.ZExt(set, IrType.I16), PbType.Integer, this._model.TypeOf(call));
  }

  /// <summary>
  /// <c>SWAP a, b</c> of wide variables, through a cell: correct when both name the same storage, and
  /// when the two widths differ each side is fitted to its own as an assignment would fit it.
  /// </summary>
  private void LowerWideSwap(SwapStmt sw) {
    if (this._model.TypeOf(sw.Left) is not WideIntType leftType || this._model.TypeOf(sw.Right) is not WideIntType rightType
        || !this.IsWidePlace(sw.Left) || !this.IsWidePlace(sw.Right))
      throw new IrLoweringException("SWAP of a wide integer with a value of another kind");
    var mark = this.WideMark();
    var saved = this.WideTemp(leftType);
    var left = this.WideAddress(sw.Left);
    this.CopyWide(saved, left, leftType, leftType);
    var right = this.WideAddress(sw.Right);
    this.CopyWide(left, right, leftType, rightType);
    this.CopyWide(right, saved, rightType, leftType);
    this.WideRelease(mark);
  }

  /// <summary><c>INCR w</c> / <c>DECR w [, amount]</c>: the amount at the variable's width, added in place.</summary>
  private void LowerWideIncrDecr(IncrDecrStmt id, WideIntType type) {
    var mark = this.WideMark();
    var amount = this.WideTemp(type);
    if (id.Amount is { } amountExpression)
      this.LowerWideInto(amountExpression, amount, type);
    else
      this.WriteWideConstant(amount, 1, type);
    var place = this.WideAddress(id.Target);
    var near = this.NearWide(place, type);
    this.WideAddSub(near, near, amount, type, subtract: !id.Increment);
    if (!ReferenceEquals(near, place))
      this.CopyWide(place, near, type, type);
    this.WideRelease(mark);
  }

  /// <summary>
  /// <c>SHIFT LEFT|RIGHT w, n</c> and <c>ROTATE LEFT|RIGHT w, n</c> on a wide variable, in place. SHIFT
  /// RIGHT is logical, as it is for every type; a ROTATE count may be any value, taken modulo the width.
  /// </summary>
  private void LowerWideShiftStatement(CommandStmt cmd, Expression target, Expression count, WideIntType type, bool rotate) {
    var mark = this.WideMark();
    var place = this.WideAddress(target);
    var near = this.NearWide(place, type);
    var left = cmd.Keyword.EndsWith("LEFT", StringComparison.Ordinal);
    if (rotate)
      this.WideRotate(near, near, count, type, left);
    else
      this._b.Call(IrType.Void, WideIntegerHelpers.Shift(this._module!), near, near, this.WideShiftCount(count, type),
        new IrConstantInt(IrType.I16, type.Words), new IrConstantInt(IrType.I16, left ? 0 : 2));
    if (!ReferenceEquals(near, place))
      this.CopyWide(place, near, type, type);
    this.WideRelease(mark);
  }

  /// <summary>The words a GET or PUT moves: the variable's own storage, which is its record.</summary>
  private IrValue WideRecordAddress(Expression target) {
    if (!this.IsWidePlace(target))
      throw new IrLoweringException("GET/PUT of a wide value without storage");
    var address = this.WideAddress(target);
    if (IsFarWideAddress(address))
      throw new IrLoweringException("GET/PUT of a far wide-integer element");
    return address;
  }

  /// <summary>
  /// <c>INPUT [#n,] w</c>: the field read as text, as a string target reads it, and its number parsed
  /// into the words. The text passes through a fixed buffer long enough for an INT512's 155 digits, a
  /// sign and the blanks PRINT puts around a number.
  /// </summary>
  private void LowerWideInput(IrValue? file, Expression target, WideIntType type)
    => this.WideFromText(this.EmitIo(file, "input", "str", IrType.Ptr, []), target, type);

  private IrAlloca? _wideTextCell;

  /// <summary>
  /// The decimal text of a string handle into a wide place (INPUT, READ): the text goes into one
  /// fixed buffer of the function's - longer than any INT512 in digits - and is parsed exactly there.
  /// </summary>
  private void WideFromText(IrValue text, Expression target, WideIntType type) {
    var mark = this.WideMark();
    this.WideFromTextInto(text, this.WideAddress(target), type);
    this.WideRelease(mark);
  }

  private void WideFromTextInto(IrValue text, IrValue place, WideIntType type) {
    const int length = 192;
    this.WidePoolForThisFunction();
    var buffer = this._wideTextCell ??= this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I8) { Count = length, Name = "wide.text" });
    this._b.Call(IrType.Void, this.RuntimeFn("rt_str_to_fixed", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
      buffer, new IrConstantInt(IrType.I32, length), text);
    var near = IsFarWideAddress(place) ? this.WideTemp(type) : place;
    this._b.Call(IrType.Void, WideIntegerHelpers.Val(this._module!), near, buffer,
      new IrConstantInt(IrType.I16, length), new IrConstantInt(IrType.I16, type.Words));
    if (!ReferenceEquals(near, place))
      this.CopyWide(place, near, type, type);
  }
}
