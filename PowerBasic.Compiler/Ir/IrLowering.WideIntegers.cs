using PowerBasic.Compiler.Hir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// pb36's <c>INT128</c>/<c>INT256</c>/<c>INT512</c> and their unsigned spellings: fixed-size integers
/// emulated as a run of 16-bit words, low word first.
///
/// <para>
/// The storage is an <c>i16 x Words</c> alloca, so source conversions and decimal formatting can
/// access the same words on all targets. Modular binary arithmetic is expressed as typed SSA
/// loads, operations and stores. The portable backend boundary legalizes these using the same
/// word routines; LLVM can retain the types and operations directly.
/// </para>
/// <para>
/// <see cref="WideIntegerHelpers"/> implements arithmetic, compare, shift, copy with extension
/// and decimal formatting for targets without native wide arithmetic. BASIC division and shifts
/// retain their explicit helper calls for their language-specific exceptional cases. They are ordinary IR functions defined in the module, so x86-16,
/// x86-32, x64, the 6502, C and LLVM compile them like the program's own procedures and no runtime
/// carries them; one loop per operation, rather than one store per word, is what keeps a program that
/// uses an INT512 inside a 6502's memory. Wide integers are pb36-only, so no genuine compiler is an
/// oracle for them and the golden gate has nothing to say about the shape; <c>BigInteger</c> is the
/// oracle the tests hold every target to.
/// </para>
/// </summary>
public sealed partial class IrLowering {

  /// <summary>The address of word <paramref name="index"/> - the words run low to high from the base.</summary>
  private IrValue WideWordAddress(IrValue basePtr, int index) => this.OffsetWithin(basePtr, index * 2);

  /// <summary>Whether the binder resolved an expression to addressable storage.</summary>
  private bool IsWidePlace(Expression expression) => expression switch {
    NameExpr => this._model.VariableBindings.ContainsKey(expression),
    CallOrIndexExpr ci => this._model.VariableBindings.TryGetValue(ci, out var array) && array.Type is ArrayType,
    MemberExpr => true,
    IndexExpr { Target: MemberExpr } => true,
    PtrDerefExpr => true,
    _ => false,
  };

  /// <summary>Address of the words, independent of the kind of source storage.</summary>
  private IrValue WideAddress(Expression expression) {
    var address = expression switch {
      NameExpr => this.SlotFor(this.SymbolOf(expression)),
      CallOrIndexExpr ci => this.ElementAddress(ci, farAllowed: true).Address,
      MemberExpr m => this.MemberFieldAddress(m).Address,
      IndexExpr ix => this.FieldElementAddress(ix, this._model.TypeOf(ix)),
      PtrDerefExpr deref => this.DerefAddress(deref),
      _ => throw new IrLoweringException("wide-integer value without a memory location"),
    };
    return address;
  }

  /// <summary>A wide expression computed into a cell of its own type, for a reader that needs its words.</summary>
  private IrValue WideValue(Expression expression) {
    var type = (WideIntType)this._model.TypeOf(expression);
    var cell = this.WideTemp(type);
    this.LowerWideInto(expression, cell, type);
    return cell;
  }

  /// <summary>Whether this assignment is one the wide-integer lowering owns.</summary>
  private bool IsWideAssignment(AssignStmt a, out WideIntType target)
    => (target = (this.TargetTypeOf(a.Target) as WideIntType)!) is not null;

  /// <summary>The declared type of an assignment target.</summary>
  private PbType TargetTypeOf(Expression target) => this._model.TypeOf(target);

  /// <summary><c>wide = …</c>: the value computed into the target's words.</summary>
  private void LowerWideAssign(AssignStmt a, WideIntType wt) {
    if (a.Target is NameExpr) {
      this.LowerWideInto(a.Value, this.WideAddress(a.Target), wt);
      return;
    }
    // Compute before addressing the destination: a second EMS access may remap the window.
    var mark = this.WideMark();
    var value = this.WideTemp(wt);
    this.LowerWideInto(a.Value, value, wt);
    this.CopyWide(this.WideAddress(a.Target), value, wt, wt);
    this.WideRelease(mark);
  }

  /// <summary>A wide argument crosses as a pointer; BYVAL is copied on entry.</summary>
  private IrValue WideArgument(Expression value, WideIntType type, bool byVal) {
    if (!byVal && this._model.TypeOf(value) == type && this.IsWidePlace(value)) {
      var address = this.WideAddress(value);
      if (!IsFarWideAddress(address))
        return address;
      // The near BYREF ABI cannot carry a segment: copy in, with no writeback.
      var copy = this.WideTemp(type);
      this.CopyWide(copy, address, type, type);
      return copy;
    }
    var temp = this.WideTemp(type);
    this.LowerWideInto(value, temp, type);
    return temp;
  }

  // The frame cells intermediate wide values pass through. A cell is reused once the value in it is
  // dead, so a procedure's frame holds as many cells as one statement needs at a time rather than one
  // per operation it contains: an unoptimized INT512 program of twenty operations otherwise asks the
  // 8086 for a frame of several kilobytes, which the DOS stack does not have.
  private readonly List<IrAlloca> _wideFree = [];
  private readonly List<IrAlloca> _wideBusy = [];
  private IrBasicBlock? _widePoolEntry;

  /// <summary>A frame cell for an intermediate wide value: a free one at least as wide, or a new one.</summary>
  private IrValue WideTemp(WideIntType wt) {
    this.WidePoolForThisFunction();
    IrAlloca? best = null;
    foreach (var cell in this._wideFree)
      if (cell.Count >= wt.Words && (best is null || cell.Count < best.Count))
        best = cell;
    if (best is null)
      best = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I16) { Count = wt.Words, Name = "wide.t" });
    else
      this._wideFree.Remove(best);
    this._wideBusy.Add(best);
    return best;
  }

  /// <summary>How many cells are in use: <see cref="WideRelease"/> frees those taken after it.</summary>
  private int WideMark() {
    this.WidePoolForThisFunction();
    return this._wideBusy.Count;
  }

  /// <summary>Frees the cells taken since <paramref name="mark"/>; the values in them are dead.</summary>
  private void WideRelease(int mark) {
    this.WidePoolForThisFunction();
    for (var k = this._wideBusy.Count - 1; k >= mark; --k) {
      this._wideFree.Add(this._wideBusy[k]);
      this._wideBusy.RemoveAt(k);
    }
  }

  /// <summary>The pool belongs to one function's frame; a new function starts an empty one.</summary>
  private void WidePoolForThisFunction() {
    if (ReferenceEquals(this._widePoolEntry, this._entry))
      return;
    this._widePoolEntry = this._entry;
    this._wideQuadCell = null;
    this._wideExtCell = null;
    this._wideTextCell = null;
    this._wideFree.Clear();
    this._wideBusy.Clear();
  }

  /// <summary>
  /// Any numeric expression into the words at <paramref name="destination"/>, as a
  /// <paramref name="wt"/>: a constant writes its words, a native integer is extended, a real rounded,
  /// a wide variable copied, and an operation computed at its own type and then fitted the way an
  /// assignment fits it. The cells the computation takes are free again once the value is in place.
  /// </summary>
  private void LowerWideInto(Expression expression, IrValue destination, WideIntType wt) {
    var mark = this.WideMark();
    this.LowerWideIntoCore(expression, destination, wt);
    this.WideRelease(mark);
  }

  private void LowerWideIntoCore(Expression expression, IrValue destination, WideIntType wt) {
    if (this._model.Desugared.TryGetValue(expression, out var rewritten)) {
      this.LowerWideIntoCore(rewritten, destination, wt);
      return;
    }
    if (expression is WideIntegerLiteralExpr literal) {
      this.WriteWideConstant(destination, literal.Value, wt);
      return;
    }

    // a compile-time integer constant writes its own words and a fill above them, which covers any
    // literal or equate up to 64 bits whatever type the binder gave the expression; the fill is the
    // sign of the constant read at the SOURCE type, as an extension reads it
    if (this._folder.TryFold(expression) is { Integer: { } constant }) {
      var value = this._model.TypeOf(expression) is ScalarType { Signed: false, IsFloat: false }
        ? new System.Numerics.BigInteger(unchecked((ulong)constant))
        : new System.Numerics.BigInteger(constant);
      this.WriteWideConstant(destination, value, wt);
      return;
    }

    // VAL into a wide place reads the digits exactly instead of through a DOUBLE, which keeps only
    // 53 bits of them
    if (expression is CallOrIndexExpr { Arguments.Count: 1 } valCall
        && this._model.IntrinsicBindings.TryGetValue(valCall, out var valInfo) && valInfo.Name == "VAL") {
      this.WideFromTextInto(this.LowerStringExpr(valCall.Arguments[0]), destination, wt);
      return;
    }

    switch (this._model.TypeOf(expression)) {
      case ScalarType { IsFloat: false, ByteSize: <= 8 } narrow:
        this.ExtendIntoWide(destination, wt, narrow, this.LowerExpr(expression));
        return;
      case ScalarType { IsFloat: true } or BcdType or MbfType: {
        var real = this.Coerce(this.LowerExpr(expression), this._model.TypeOf(expression), PbType.Ext);
        this.WideFromFloat(destination, real, wt);
        return;
      }
      case WideIntType source when this.IsWidePlace(expression):
        this.CopyWide(destination, this.WideAddress(expression), wt, source);
        return;
      case WideIntType source: {
        var result = source == wt ? destination : this.WideTemp(source);
        this.ComputeWide(expression, result, source);
        if (!ReferenceEquals(result, destination))
          this.CopyWide(destination, result, wt, source);
        return;
      }
      default:
        throw new IrLoweringException("wide-integer assignment from this value");
    }
  }

  /// <summary>
  /// A constant's words. Only the words that differ from the fill above them are data - an INT512
  /// holding 5 is one word - and they are copied in by the same routine a wide assignment uses, so a
  /// constant costs one call wherever it appears instead of a store per word.
  /// </summary>
  private void WriteWideConstant(IrValue destination, System.Numerics.BigInteger value, WideIntType wt) {
    var bits = wt.Words * 16;
    var modulus = System.Numerics.BigInteger.One << bits;
    value %= modulus;
    if (value.Sign < 0)
      value += modulus;
    // read as signed at the destination width: a negative value is stored as its shortest sign run
    var negative = !(value >> (bits - 1)).IsZero;
    var significant = negative ? modulus - 1 - value : value;
    var words = 1;
    while (words < wt.Words && !(significant >> (words * 16 - (negative ? 1 : 0))).IsZero)
      ++words;
    if (words == 1) {
      this._b.Store(new IrConstantInt(IrType.I16, unchecked((short)(ushort)(value & 0xFFFF))), this.WideWordAddress(destination, 0));
      if (wt.Words > 1)
        this.FillWords(destination, 1, wt.Words, new IrConstantInt(IrType.I16, negative ? -1 : 0));
      return;
    }
    var bytes = new byte[words * 2];
    for (var k = 0; k < bytes.Length; ++k)
      bytes[k] = (byte)((value >> (8 * k)) & 0xFF);
    var data = this._module!.AddStringConstant(bytes);
    if (IsFarWideAddress(destination)) {
      this.CopyBlock(destination, data, bytes.Length);
      for (var k = words; k < wt.Words; ++k)
        this._b.Store(new IrConstantInt(IrType.I16, negative ? -1 : 0), this.WideWordAddress(destination, k));
      return;
    }
    this._b.Call(IrType.Void, WideIntegerHelpers.CopyWords(this._module!), destination, data,
      new IrConstantInt(IrType.I16, wt.Words), new IrConstantInt(IrType.I16, words),
      new IrConstantInt(IrType.I16, negative ? 1 : 0));
  }

  /// <summary>An EXT into the words of a wide integer, rounded as a store into an integer rounds.</summary>
  private void WideFromFloat(IrValue destination, IrValue real, WideIntType wt) {
    var near = IsFarWideAddress(destination) ? this.WideTemp(wt) : destination;
    var cell = this.ExtCell();
    this._b.Store(real, cell);
    this._b.Call(IrType.Void, WideIntegerHelpers.FromFloat(this._module!), near, cell, new IrConstantInt(IrType.I16, wt.Words));
    if (!ReferenceEquals(near, destination))
      this.CopyWide(destination, near, wt, wt);
  }

  /// <summary>The words at <paramref name="source"/> as an EXT.</summary>
  private IrValue WideToFloat(IrValue source, WideIntType type) {
    var cell = this.ExtCell();
    this._b.Call(IrType.Void, WideIntegerHelpers.ToFloat(this._module!), cell, this.NearWide(source, type),
      new IrConstantInt(IrType.I16, type.Words), new IrConstantInt(IrType.I16, type.Signed ? 1 : 0));
    return this._b.Load(IrType.F80, cell);
  }

  private IrAlloca? _wideExtCell;

  /// <summary>The ten-byte cell an EXT crosses to and from the float helpers through; each use stores and reloads it at once.</summary>
  private IrAlloca ExtCell() {
    this.WidePoolForThisFunction();
    return this._wideExtCell ??= this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.F80) { Name = "wide.ext" });
  }

  /// <summary>A near copy of the words when they are behind a far pointer, which a helper argument cannot carry.</summary>
  private IrValue NearWide(IrValue address, WideIntType type) {
    if (!IsFarWideAddress(address))
      return address;
    var copy = this.WideTemp(type);
    this.CopyWide(copy, address, type, type);
    return copy;
  }

  /// <summary>An operation whose type is <paramref name="type"/>, computed into <paramref name="result"/>.</summary>
  private void ComputeWide(Expression expression, IrValue result, WideIntType type) {
    var words = new IrConstantInt(IrType.I16, type.Words);
    switch (expression) {
      case UnaryExpr { Op: UnaryOp.Negate } negation:
        this.LowerWideInto(negation.Operand, result, type);
        this._b.Call(IrType.Void, WideIntegerHelpers.Neg(this._module!), result, result, words);
        return;
      case UnaryExpr { Op: UnaryOp.Not } inversion:
        this.LowerWideInto(inversion.Operand, result, type);
        this._b.Call(IrType.Void, WideIntegerHelpers.BitOp(this._module!), result, result, result, words, new IrConstantInt(IrType.I16, 3));
        return;
      case BinaryExpr { Op: BinaryOp.ShiftLeft or BinaryOp.ShiftRightArith or BinaryOp.ShiftRightLogical } shift: {
        var value = this.WideTemp(type);
        this.LowerWideInto(shift.Left, value, type);
        var count = this.WideShiftCount(shift.Right, type);
        // >> fills with the sign, which an unsigned value does not have
        var kind = shift.Op switch { BinaryOp.ShiftLeft => 0, BinaryOp.ShiftRightArith when type.Signed => 1, _ => 2 };
        this._b.Call(IrType.Void, WideIntegerHelpers.Shift(this._module!), result, value, count, words, new IrConstantInt(IrType.I16, kind));
        return;
      }
      case BinaryExpr { Op: BinaryOp.RotateLeft or BinaryOp.RotateRight } rotate: {
        // a rotate is the two shifts ORed: by n one way and by the width minus n the other. n is
        // the count modulo the width - a power of two, so the low bits of the count, negative or
        // not - and a count of zero shifts the second half by the whole width, which the shift
        // routine answers with zero rather than leaving to a target's count masking
        var value = this.WideTemp(type);
        this.LowerWideInto(rotate.Left, value, type);
        this.WideRotate(result, value, rotate.Right, type, rotate.Op == BinaryOp.RotateLeft);
        return;
      }
      case BinaryExpr { Op: BinaryOp.Eqv or BinaryOp.Imp } logic: {
        var left = this.WideTemp(type);
        var right = this.WideTemp(type);
        this.LowerWideInto(logic.Left, left, type);
        this.LowerWideInto(logic.Right, right, type);
        this._b.Call(IrType.Void, WideIntegerHelpers.BitOp(this._module!), result, left, right, words,
          new IrConstantInt(IrType.I16, logic.Op == BinaryOp.Eqv ? 4 : 5));
        return;
      }
      case BinaryExpr binary: {
        var left = this.WideTemp(type);
        var right = this.WideTemp(type);
        this.LowerWideInto(binary.Left, left, type);
        this.LowerWideInto(binary.Right, right, type);
        switch (binary.Op) {
          case BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply
              or BinaryOp.And or BinaryOp.Or or BinaryOp.Xor: {
            var irType = IrType.Integer(type.ByteSize * 8, type.Signed);
            var op = binary.Op switch {
              BinaryOp.Add => IrBinaryOp.Add,
              BinaryOp.Subtract => IrBinaryOp.Sub,
              BinaryOp.Multiply => IrBinaryOp.Mul,
              BinaryOp.And => IrBinaryOp.And,
              BinaryOp.Or => IrBinaryOp.Or,
              _ => IrBinaryOp.Xor,
            };
            var a = this._b.Load(irType, left);
            var b = this._b.Load(irType, right);
            this._b.Store(this._b.Binary(op, a, b), result);
            return;
          }
          case BinaryOp.IntegerDivide or BinaryOp.Modulo: {
            var other = this.WideTemp(type);
            var (quotient, remainder) = binary.Op == BinaryOp.IntegerDivide ? (result, other) : (other, result);
            this._b.Call(IrType.Void, WideIntegerHelpers.DivMod(this._module!), quotient, remainder, left, right, words,
              new IrConstantInt(IrType.I16, type.Signed ? 1 : 0));
            return;
          }
        }
        break;
      }
      // IF(c, a, b): only the arm taken is evaluated, straight into the result
      case IfExpr ternary: {
        var whenTrue = this.NewBlock("wiif.true");
        var whenFalse = this.NewBlock("wiif.false");
        var done = this.NewBlock("wiif.done");
        this._b.CondBr(this.LowerCondition(ternary.Condition), whenTrue, whenFalse);
        this._b.Position(whenTrue);
        this.LowerWideInto(ternary.WhenTrue, result, type);
        this._b.Br(done);
        this._b.Position(whenFalse);
        this.LowerWideInto(ternary.WhenFalse, result, type);
        this._b.Br(done);
        this._b.Position(done);
        return;
      }
      case CallOrIndexExpr when this.TryComputeWideBitIntrinsic(expression, result, type):
        return;
      case CallOrIndexExpr or NameExpr when this.TryLowerWideCall(expression, result, type):
        return;
    }
    throw new IrLoweringException("this wide-integer expression");
  }

  /// <summary>
  /// <paramref name="value"/> rotated by <paramref name="countExpression"/> into <paramref name="result"/>,
  /// which may be the same cell: the two shifts read the value before the second one writes.
  /// </summary>
  private void WideRotate(IrValue result, IrValue value, Expression countExpression, WideIntType type, bool left) {
    var words = new IrConstantInt(IrType.I16, type.Words);
    var bits = type.Words * 16;
    var other = this.WideTemp(type);
    var count = this._b.And(this.Coerce(this.LowerExpr(countExpression), this._model.TypeOf(countExpression), PbType.Integer),
      new IrConstantInt(IrType.I16, bits - 1));
    var back = this._b.Sub(new IrConstantInt(IrType.I16, bits), count);
    var (first, second) = left ? (count, back) : (back, count);
    this._b.Call(IrType.Void, WideIntegerHelpers.Shift(this._module!), other, value, first, words, new IrConstantInt(IrType.I16, 0));
    this._b.Call(IrType.Void, WideIntegerHelpers.Shift(this._module!), result, value, second, words, new IrConstantInt(IrType.I16, 2));
    this._b.Call(IrType.Void, WideIntegerHelpers.BitOp(this._module!), result, result, other, words, new IrConstantInt(IrType.I16, 1));
  }

  /// <summary>
  /// A shift count as the helper takes it: sixteen bits, clamped to the width first, so a LONG count
  /// past 65535 still shifts everything out rather than wrapping to a small one.
  /// </summary>
  private IrValue WideShiftCount(Expression countExpression, WideIntType type) {
    var count = this.Coerce(this.LowerExpr(countExpression), this._model.TypeOf(countExpression), PbType.Long);
    var bits = new IrConstantInt(IrType.I32, type.Words * 16);
    return this._b.Trunc(this._b.Select(this._b.Cmp(IrCmpPred.Ult, count, bits), count, bits), IrType.I16);
  }

  /// <summary>
  /// A call of a FUNCTION that returns a wide integer. The result comes back through a hidden trailing
  /// pointer (see <see cref="IsWideResultProcedure"/>): a cell of the caller's, always a fresh one,
  /// because the callee writes its result as it goes and the destination may be one of its BYREF
  /// arguments.
  /// </summary>
  private bool TryLowerWideCall(Expression expression, IrValue result, WideIntType type) {
    if (expression is CallOrIndexExpr intrinsic && this._model.IntrinsicBindings.ContainsKey(intrinsic))
      return false;
    var written = expression is CallOrIndexExpr call ? call.Arguments : [];
    if (!HirDirectCallBuilder.TryBuild(this._model, expression, written, out var directCall, out _)
        || !directCall.IsFunction || directCall.Target.ReturnType is not WideIntType returned)
      return false;
    if (this._procMap is null || !this._procMap.TryGetValue(directCall.Target, out var callee))
      throw new IrLoweringException($"call to {directCall.Target.Name} outside the modelled subset");
    var cell = this.WideTemp(returned);
    this.EmitCall(callee, directCall, cell);
    this.CopyWide(result, cell, type, returned);
    return true;
  }

  /// <summary>
  /// Whether a procedure returns a wide integer through a hidden trailing result pointer. Only the
  /// BASIC and PASCAL conventions of procedures defined here: a foreign one has no such parameter.
  /// </summary>
  internal static bool IsWideResultProcedure(ProcedureSymbol proc)
    => proc is { IsFunction: true, HasSretParam: false, IsExternal: false, ReturnType: WideIntType }
      && proc.CallConv is CallConvention.Basic or CallConvention.Pascal;

  /// <summary>
  /// A wide value where the rest of the lowering expects one IR value: the address of its words. Only
  /// <see cref="Coerce"/> reads such a value, through <see cref="CoerceWide"/>, so a wide operand of a
  /// floating operator, a conversion intrinsic or a narrowing store all arrive at the same place.
  /// </summary>
  private IrValue LowerWideAsValue(Expression expression, WideIntType type)
    => this.IsWidePlace(expression) ? this.WideAddress(expression) : this.WideValue(expression);

  /// <summary>
  /// A conversion with a wide integer on either side. A wide value is the address of its words (see
  /// <see cref="LowerWideAsValue"/>), and so is the answer when the target is wide.
  /// </summary>
  private IrValue CoerceWide(IrValue value, PbType from, PbType to) {
    switch (from, to) {
      case (WideIntType source, WideIntType target): {
        if (source == target)
          return value;
        var cell = this.WideTemp(target);
        this.CopyWide(cell, value, target, source);
        return cell;
      }
      case (WideIntType source, ScalarType { IsFloat: false } narrow):
        return this.TruncateWide(value, narrow);
      case (WideIntType source, ScalarType { IsFloat: true } or BcdType or MbfType):
        return this.Coerce(this.WideToFloat(value, source), PbType.Ext, to);
      case (ScalarType { IsFloat: false } narrow, WideIntType target): {
        var cell = this.WideTemp(target);
        this.ExtendIntoWide(cell, target, narrow, value);
        return cell;
      }
      case (ScalarType { IsFloat: true } or BcdType or MbfType, WideIntType target): {
        var cell = this.WideTemp(target);
        this.WideFromFloat(cell, this.Coerce(value, from, PbType.Ext), target);
        return cell;
      }
      default:
        throw new IrLoweringException($"conversion from {from} to {to}");
    }
  }

  /// <summary>
  /// A comparison with a wide integer on either side: both computed at the wider type, ordered by
  /// <c>pb_wide_cmp</c>, and answered as BASIC's -1 or 0.
  /// </summary>
  private IrValue LowerWideComparison(BinaryExpr expr, PbType resultPb) {
    var (leftPb, rightPb) = (this._model.TypeOf(expr.Left), this._model.TypeOf(expr.Right));
    var type = (leftPb, rightPb) switch {
      (WideIntType l, WideIntType r) => r.ByteSize > l.ByteSize ? r : l,
      (WideIntType l, _) => l,
      (_, WideIntType r) => r,
      _ => throw new IrLoweringException("a wide comparison without a wide operand"),
    };
    var mark = this.WideMark();
    var left = this.WideTemp(type);
    var right = this.WideTemp(type);
    this.LowerWideInto(expr.Left, left, type);
    this.LowerWideInto(expr.Right, right, type);
    var order = this.WideOrder(left, right, type);
    this.WideRelease(mark);
    var pred = expr.Op switch {
      BinaryOp.Equal => IrCmpPred.Eq,
      BinaryOp.NotEqual => IrCmpPred.Ne,
      BinaryOp.Less => IrCmpPred.Slt,
      BinaryOp.LessEqual => IrCmpPred.Sle,
      BinaryOp.Greater => IrCmpPred.Sgt,
      _ => IrCmpPred.Sge,
    };
    return this._b.SExt(this._b.Cmp(pred, order, new IrConstantInt(IrType.I16, 0)), MapType(resultPb));
  }

  /// <summary>-1, 0 or 1 as the words at <paramref name="left"/> are below, equal to or above those at <paramref name="right"/>.</summary>
  private IrValue WideOrder(IrValue left, IrValue right, WideIntType type, bool? signed = null)
    => this._b.Call(IrType.I16, WideIntegerHelpers.Cmp(this._module!), this.NearWide(left, type), this.NearWide(right, type),
      new IrConstantInt(IrType.I16, type.Words), new IrConstantInt(IrType.I16, signed ?? type.Signed ? 1 : 0));

  /// <summary><c>STR$</c> of a wide value, and what <c>PRINT</c> writes before its trailing space.</summary>
  private IrValue LowerWideStr(Expression expression, WideIntType type) {
    var mark = this.WideMark();
    var value = this.WideTemp(type);
    this.LowerWideInto(expression, value, type);
    var text = this._b.Call(IrType.Ptr, WideIntegerHelpers.Str(this._module!), value,
      new IrConstantInt(IrType.I16, type.Words), new IrConstantInt(IrType.I16, type.Signed ? 1 : 0));
    this.WideRelease(mark);
    return text;
  }

  /// <summary>
  /// <c>wide = wide</c>: the words the two have in common, then a fill above them. A SIGNED source fills
  /// from the sign of its own top word; an unsigned one fills with zeros, and a narrower destination
  /// simply stops - a wide assignment truncates exactly as a narrow one does.
  /// </summary>
  private static bool IsFarWideAddress(IrValue address) => address is IrFarPtr || address.Type.IsFarPointer;

  private void CopyWide(IrValue destination, IrValue source, WideIntType wt, WideIntType sourceType) {
    if (!IsFarWideAddress(destination) && !IsFarWideAddress(source)) {
      this._b.Call(IrType.Void, WideIntegerHelpers.CopyWords(this._module!), destination, source,
        new IrConstantInt(IrType.I16, wt.Words), new IrConstantInt(IrType.I16, sourceType.Words),
        new IrConstantInt(IrType.I16, sourceType.Signed ? 1 : 0));
      return;
    }

    // Block copies preserve the segment, unlike ordinary procedure pointer arguments.
    var common = Math.Min(wt.Words, sourceType.Words);
    this.CopyBlock(destination, source, common * 2);
    if (common == wt.Words)
      return;
    IrValue fill = new IrConstantInt(IrType.I16, 0);
    if (sourceType.Signed)
      fill = this._b.Binary(IrBinaryOp.AShr,
        this._b.Load(IrType.I16, this.WideWordAddress(destination, common - 1)), new IrConstantInt(IrType.I16, 15));
    if (!IsFarWideAddress(destination)) {
      this.FillWords(destination, common, wt.Words, fill);
      return;
    }
    for (var k = common; k < wt.Words; ++k)
      this._b.Store(fill, this.WideWordAddress(destination, k));
  }

  /// <summary>
  /// <c>wide = narrowExpr</c>: the native value's own words, then the extension. <c>WORD</c> and the
  /// other unsigned spellings fill with zeros where <c>INTEGER</c>, <c>LONG</c> and <c>QUAD</c> fill
  /// with their sign, which is the whole difference between the two and is read off the SOURCE type
  /// rather than the destination's. A <c>QUAD</c> brings four words.
  /// </summary>
  private void ExtendIntoWide(IrValue destination, WideIntType wt, ScalarType narrow, IrValue value) {
    var words = narrow.ByteSize switch { <= 2 => 1, <= 4 => 2, _ => 4 };
    if (words == 1) {
      this._b.Store(this.NarrowToWord(value, narrow), this.WideWordAddress(destination, 0));
    } else if (words == 2) {
      var asLong = value.Type.Bits == 32
        ? value
        : this._b.Cast(narrow.Signed ? IrCastOp.SExt : IrCastOp.ZExt, value, IrType.I32);
      this._b.Store(this._b.Trunc(asLong, IrType.I16), this.WideWordAddress(destination, 0));
      this._b.Store(this._b.Trunc(this._b.Binary(IrBinaryOp.LShr, asLong, new IrConstantInt(IrType.I32, 16)), IrType.I16),
        this.WideWordAddress(destination, 1));
    } else {
      // a QUAD's words are moved through memory: a 64-bit value is a cell on a 16-bit target, not
      // something it can shift, and the four words are where the cell already keeps them
      var cell = this.QuadCell();
      this._b.Store(value, cell);
      for (var k = 0; k < words && k < wt.Words; ++k)
        this._b.Store(this._b.Load(IrType.I16, this.OffsetWithin(cell, k * 2)), this.WideWordAddress(destination, k));
    }
    if (wt.Words <= words)
      return;

    IrValue fill = new IrConstantInt(IrType.I16, 0);
    if (narrow.Signed)
      fill = this._b.Binary(IrBinaryOp.AShr,
        this._b.Load(IrType.I16, this.WideWordAddress(destination, words - 1)), new IrConstantInt(IrType.I16, 15));
    this.FillWords(destination, words, wt.Words, fill);
  }

  /// <summary>
  /// The words from..to-1 set to <paramref name="fill"/>. This and every other run over the words is a
  /// loop in <see cref="WideIntegerHelpers"/> rather than one store per word, which keeps a program
  /// that uses an INT512 small enough for a machine with 64 KB.
  /// </summary>
  private void FillWords(IrValue destination, int from, int to, IrValue fill)
    => this._b.Call(IrType.Void, WideIntegerHelpers.Fill(this._module!), destination,
      new IrConstantInt(IrType.I16, from), new IrConstantInt(IrType.I16, to), fill);

  private IrAlloca? _wideQuadCell;

  /// <summary>
  /// The eight-byte frame cell a QUAD's words pass through. One per function serves every use: each
  /// stores and reloads it before the next one starts.
  /// </summary>
  private IrAlloca QuadCell() {
    this.WidePoolForThisFunction();
    return this._wideQuadCell ??= this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I64) { Name = "wide.quad" });
  }

  /// <summary>The low word of a native value, whatever width the expression arrived in.</summary>
  private IrValue NarrowToWord(IrValue value, ScalarType narrow) {
    if (value.Type.Bits == 16)
      return value;
    return value.Type.Bits > 16
      ? this._b.Trunc(value, IrType.I16)
      : this._b.Cast(narrow.Signed ? IrCastOp.SExt : IrCastOp.ZExt, value, IrType.I16);
  }

  /// <summary>
  /// <c>narrow = wide</c>: the low word or words, and nothing above them. The destination's own type
  /// decides how much is kept, so a <c>LONG</c> takes two words and an <c>INTEGER</c> one - which is
  /// truncation and never a range check, exactly as the emitter has it.
  /// </summary>
  private IrValue LowerWideTruncation(Expression wideValue, ScalarType narrow) {
    var mark = this.WideMark();
    var source = this.IsWidePlace(wideValue) ? this.WideAddress(wideValue) : this.WideValue(wideValue);
    var value = this.TruncateWide(source, narrow);
    this.WideRelease(mark);
    return value;
  }

  /// <summary>The low words at <paramref name="source"/> as a native integer of the narrow type.</summary>
  private IrValue TruncateWide(IrValue source, ScalarType narrow) {
    var low = this._b.Load(IrType.I16, this.WideWordAddress(source, 0));
    if (narrow.ByteSize <= 2)
      return narrow.ByteSize == 1 ? this._b.Trunc(low, IrType.I8) : low;

    if (narrow.ByteSize == 8) {
      // a QUAD takes four words, assembled in a cell for the reason ExtendIntoWide gives
      var cell = this.QuadCell();
      for (var k = 0; k < 4; ++k)
        this._b.Store(this._b.Load(IrType.I16, this.WideWordAddress(source, k)), this.OffsetWithin(cell, k * 2));
      return this._b.Load(IrType.Integer(64, narrow.Signed), cell);
    }

    var high = this._b.Load(IrType.I16, this.WideWordAddress(source, 1));
    return this._b.Or(
      this._b.ZExt(low, IrType.I32),
      this._b.Binary(IrBinaryOp.Shl, this._b.ZExt(high, IrType.I32), new IrConstantInt(IrType.I32, 16)));
  }
}
