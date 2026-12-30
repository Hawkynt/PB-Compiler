using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Emit;

/// <summary>
/// Lifting the pb36 integer types pb35 lacks, so the lifted program prints what the native build
/// prints. pb36 integers wrap (two's complement) at their declared width.
/// <list type="bullet">
/// <item><b>INT8</b> lives in a BYTE holding its bit pattern, so TYPE layouts, arrays, BYREF
/// parameters and PUT/GET keep its size; a read goes through <c>pbS8</c> (the signed value), a store
/// through <c>pbU8</c> (the wrap).</item>
/// <item><b>QWORD</b> lives in a QUAD holding its bit pattern; +, -, * and the logical operators are
/// the same bits, while the comparisons, <c>\</c>, <c>MOD</c>, the conversion to a float and the decimal
/// text go through unsigned helpers.</item>
/// <item><b>INT128..UINT512</b> live in a UNION of 16-bit words (the native layout), and every
/// operation is a helper SUB writing into a temporary of the operation's width, computed before the
/// statement that uses it, the way a ternary is hoisted.</item>
/// </list>
/// </summary>
public sealed partial class PowerBasic35Emitter {

  // expressions rendered as storage rather than read: an INT8 there is its BYTE, not pbS8 of it
  private readonly HashSet<Expression> _places = new(ReferenceEqualityComparer.Instance);
  // arguments a wide parameter receives as a converted (or BYVAL) temporary: argument -> parameter type
  private readonly Dictionary<Expression, WideIntType> _wideArgTarget = new(ReferenceEqualityComparer.Instance);
  // inside a wide-result FUNCTION lifted to a SUB: EXIT FUNCTION becomes EXIT SUB
  private bool _inWideFunction;

  private const string _wideResult = "pbres";
  // nodes substituted while a sized statement computed its operands; cleared after the statement
  private readonly List<Expression> _sizedHoisted = [];

  private static bool IsSByte(PbType t) => t is ScalarType { Kind: ScalarKind.SByte };
  private static bool IsQWord(PbType t) => t is ScalarType { Kind: ScalarKind.QWord };

  /// <summary>
  /// A QUAD the source dialect prints with every digit (pb36's ExactIntegerText), where PB 3.5 prints
  /// one through its DOUBLE formatter: its text is lifted through a helper so both print the same.
  /// </summary>
  private bool IsExactQuad(PbType t) => t is ScalarType { Kind: ScalarKind.Quad }
    && Syntax.DialectFacts.IsAvailable(Syntax.LanguageFeature.ExactIntegerText, this._model.EffectiveDialect);
  private static bool IsIntegralScalar(PbType t) => t is ScalarType { IsFloat: false };
  private static int Bits(WideIntType t) => t.ByteSize * 8;

  private static bool IsComparison(BinaryOp op)
    => op is BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.Greater
      or BinaryOp.LessEqual or BinaryOp.GreaterEqual;

  /// <summary>The node the writer actually renders: the binder's desugaring and index rewrite followed.</summary>
  private Expression Resolve(Expression e) {
    for (var guard = 0; guard < 64; guard++) {
      if (this._model.Desugared.TryGetValue(e, out var d))
        e = d;
      else if (this._model.RewrittenIndex.TryGetValue(e, out var r))
        e = r;
      else if (e is ParenArgExpr p)
        e = p.Value;
      else
        break;
    }
    return e;
  }

  /// <summary>
  /// Storage a value lives in (a variable, element, field or a user FUNCTION's result), as opposed to
  /// a computed value.
  /// </summary>
  private bool IsStorage(Expression e) => e switch {
    NameExpr or CallOrIndexExpr => this._model.VariableBindings.ContainsKey(e) || this._model.CallBindings.ContainsKey(e),
    MemberExpr or IndexExpr or PtrDerefExpr => true,
    _ => false,
  };

  /// <summary>Addressable wide storage, or a temporary already holding the value.</summary>
  private bool IsWidePlace(Expression e) {
    if (this._exprSubst.ContainsKey(e))
      return true;
    return e switch {
      NameExpr => this._model.VariableBindings.ContainsKey(e) && !this._model.CallBindings.ContainsKey(e),
      CallOrIndexExpr => this._model.VariableBindings.TryGetValue(e, out var v) && v.Type is ArrayType,
      MemberExpr or IndexExpr or PtrDerefExpr => true,
      _ => false,
    };
  }

  /// <summary>Whether Expr() of this node reads an INT8 out of its BYTE (wraps it in pbS8).</summary>
  private bool IsSByteRead(Expression e)
    => !this._places.Contains(e) && IsSByte(this._model.TypeOf(e)) && this.IsStorage(e);

  /// <summary>Renders storage as itself: an INT8's BYTE, not its value.</summary>
  private string RawExpr(Expression e) {
    var added = this._places.Add(e);
    var resolved = this.Resolve(e);
    var addedResolved = this._places.Add(resolved);
    try {
      return this.Expr(e);
    } finally {
      if (added)
        this._places.Remove(e);
      if (addedResolved)
        this._places.Remove(resolved);
    }
  }

  // ---- values converted to a destination type ------------------------------------------------

  /// <summary>
  /// The pb35 text of <paramref name="value"/> as the representation <paramref name="target"/> keeps:
  /// the BYTE pattern of an INT8, the low words of a wide value, the unsigned value of a QWORD in a
  /// float. Anything else is the value as it stands.
  /// </summary>
  private string ValueAs(Expression value, PbType target) {
    var resolved = this.Resolve(value);
    var type = this._model.TypeOf(resolved);
    if (IsSByte(target)) {
      if (IsSByte(type) && this.IsStorage(resolved))
        return this.RawExpr(value);
      if (type is WideIntType)
        return this.Expr(value) + ".b";
      if (resolved is WideIntegerLiteralExpr literal)
        return ((int)(literal.Value & 255)).ToString(System.Globalization.CultureInfo.InvariantCulture);
      if (this.ConstInt(resolved) is { } c)
        return ((int)(c & 255)).ToString(System.Globalization.CultureInfo.InvariantCulture);
      if (type is ScalarType { IsFloat: false, ByteSize: 8 })
        return $"{this.Need("U64NB")}({this.Expr(value)})";
      return $"{this.Need("U8")}({this.Expr(value)})";
    }
    // the 8086 back end cannot narrow a QUAD by a store yet: the UNION hands over the low bits
    if (this._model.Dialect == Syntax.Dialect.Pb36 && type is ScalarType { IsFloat: false, ByteSize: 8 }
        && target is ScalarType { IsFloat: false, ByteSize: < 8 } low && this.ConstInt(resolved) is null)
      return $"{this.Need("U64N" + WideView(low)[..1].ToUpperInvariant())}({this.Expr(value)})";
    if (resolved is WideIntegerLiteralExpr wideLiteral && target is ScalarType { IsFloat: false } narrowTarget)
      return this.TruncatedLiteral(wideLiteral.Value, narrowTarget);
    if (type is WideIntType && target is ScalarType { IsFloat: false } narrow)
      return this.Expr(value) + "." + WideView(narrow);
    if (IsQWord(type) && target is ScalarType { IsFloat: true })
      return $"{this.Need("U64F")}({this.QuadArg(value)})";
    return this.Expr(value);
  }

  /// <summary>The UNION view of a wide value that a narrow integer takes: its low byte, word(s) or quad.</summary>
  private static string WideView(ScalarType narrow) => narrow.Kind switch {
    ScalarKind.Byte or ScalarKind.SByte => "b",
    ScalarKind.Word => "w(0)",
    ScalarKind.Integer => "i",
    ScalarKind.Long => "l",
    ScalarKind.Dword => "d",
    _ => "q",
  };

  /// <summary>A literal beyond 64 bits stored into a narrow integer: its low bits, as that type's literal.</summary>
  private string TruncatedLiteral(System.Numerics.BigInteger value, ScalarType narrow) {
    var bits = narrow.ByteSize * 8;
    var low = value & ((System.Numerics.BigInteger.One << bits) - 1);
    if (narrow.Signed && low >= System.Numerics.BigInteger.One << (bits - 1))
      low -= System.Numerics.BigInteger.One << bits;
    if (bits == 64)
      return QuadLiteral((long)(ulong)(value & ulong.MaxValue));
    return low.ToString(System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>A 64-bit pattern as a QUAD literal pb35 reads back exactly.</summary>
  private static string QuadLiteral(long v)
    => v == long.MinValue ? "&H8000000000000000&&"
      : v.ToString(System.Globalization.CultureInfo.InvariantCulture) + "&&";

  // ---- expressions ----------------------------------------------------------------------------

  /// <summary>
  /// An operator whose pb35 spelling differs for a QWORD operand, or for pb36's exact integer
  /// arithmetic; null when the plain form is right.
  /// </summary>
  private string? SizedBinary(BinaryExpr x, int parentPrec) {
    var lt = this.LoweredType(x.Left);
    var rt = this.LoweredType(x.Right);
    if (lt is WideIntType || rt is WideIntType)
      return null;   // hoisted (see HoistWide); what reaches here has no wide form to give
    var anyQWord = IsQWord(lt) || IsQWord(rt);
    if (IsComparison(x.Op) && anyQWord) {
      if (lt is ScalarType { IsFloat: true } || rt is ScalarType { IsFloat: true })
        return Paren(parentPrec, 3, $"{this.FloatOperand(x.Left, 4)} {OperatorText(x.Op)} {this.FloatOperand(x.Right, 4)}");
      return Paren(parentPrec, 3, $"{this.Need("U64C")}({this.QuadArg(x.Left)}, {this.QuadArg(x.Right)}) {OperatorText(x.Op)} 0");
    }
    var type = this.LoweredType(x);
    if (x.Op is BinaryOp.IntegerDivide or BinaryOp.Modulo && IsQWord(type))
      return $"{this.Need(x.Op == BinaryOp.IntegerDivide ? "U64Q" : "U64R")}({this.QuadArg(x.Left)}, {this.QuadArg(x.Right)})";
    if (anyQWord && type is ScalarType { IsFloat: true }) {
      var prec = Precedence(x.Op);
      var left = this.FloatOperand(x.Left, prec);
      return Paren(parentPrec, prec, $"{left} {OperatorText(x.Op)} {this.FloatOperand(x.Right, prec + 1)}");
    }
    // the 8086 multiplies a QUAD at run time through the FPU, which gives &H8000000000000000 for a
    // product beyond 2^63 instead of wrapping: a QWORD product goes through the word helper
    if (x.Op == BinaryOp.Multiply && IsQWord(type))
      return $"{this.Need("U64M")}({this.QuadArg(x.Left)}, {this.QuadArg(x.Right)})";
    // pb36's exact integer arithmetic gives `a + b` of two 32-bit-or-narrower integers a 64-bit
    // type; pb35 would compute it in floating point, so the QUAD conversion makes it an integer
    // operation there too
    if (x.Op is BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply && type is ScalarType { IsFloat: false, ByteSize: 8 }
        && lt is ScalarType { IsFloat: false, ByteSize: <= 4 } && rt is ScalarType { IsFloat: false, ByteSize: <= 4 }) {
      var prec = Precedence(x.Op);
      return Paren(parentPrec, prec, $"CQUD({this.Expr(x.Left)}) {OperatorText(x.Op)} {this.Expr(x.Right, prec + 1)}");
    }
    return null;
  }

  /// <summary>An integer handed to a BYREF QUAD helper parameter: a QUAD or QWORD as it is, anything else through CQUD.</summary>
  private string QuadArg(Expression e)
    => this.LoweredType(e) is ScalarType { IsFloat: false, ByteSize: 8 } ? this.Expr(e) : $"CQUD({this.Expr(e)})";

  /// <summary>An operand of a floating-point operation: a QWORD by its unsigned value.</summary>
  private string FloatOperand(Expression e, int prec)
    => IsQWord(this.LoweredType(e)) ? $"{this.Need("U64F")}({this.QuadArg(e)})" : this.Expr(e, prec);

  private static readonly HashSet<string> _floatArgumentIntrinsics = new(StringComparer.OrdinalIgnoreCase) {
    "CSNG", "CDBL", "CEXT", "CFIX", "CBCD", "SQR", "SIN", "COS", "TAN", "ATN", "LOG", "EXP", "INT", "FIX",
  };

  private static readonly HashSet<string> _addressIntrinsics = new(StringComparer.OrdinalIgnoreCase) {
    "VARPTR", "VARPTR32", "VARSEG", "STRPTR", "STRPTR32", "STRSEG", "LEN", "SIZEOF",
  };

  /// <summary>An intrinsic call whose argument is a QWORD or a wide value; null when the plain form is right.</summary>
  private string? SizedIntrinsic(CallOrIndexExpr x) {
    if (x.Arguments.Count == 0 || this._model.CallBindings.ContainsKey(x) || this._model.VariableBindings.ContainsKey(x))
      return null;
    var name = x.Name + Suffix(x.Suffix);
    var argType = this.LoweredType(x.Arguments[0]);
    if (name.Equals("STR$", StringComparison.OrdinalIgnoreCase) && x.Arguments.Count == 1) {
      if (IsQWord(argType))
        return $"{this.Need("U64S")}({this.QuadArg(x.Arguments[0])})";
      if (this.IsExactQuad(argType))
        return $"{this.Need("I64S")}({this.QuadArg(x.Arguments[0])})";
      if (this.Resolve(x.Arguments[0]) is WideIntegerLiteralExpr literal)
        return Quote(StrText(literal.Value));
      if (argType is WideIntType wt)
        return $"{this.Need("S", Bits(wt))}({this.Expr(x.Arguments[0])}, {(wt.Signed ? 1 : 0)})";
    }
    if (_addressIntrinsics.Contains(x.Name) && x.Arguments.Count == 1)
      return $"{x.Name}{Suffix(x.Suffix)}({this.RawExpr(x.Arguments[0])})";
    if (IsQWord(argType) && _floatArgumentIntrinsics.Contains(x.Name) && x.Arguments.Count == 1)
      return $"{x.Name}{Suffix(x.Suffix)}({this.Need("U64F")}({this.QuadArg(x.Arguments[0])}))";
    if (!x.Arguments.Any(a => this.LoweredType(a) is WideIntType))
      return null;
    // an integer intrinsic of a wide value reads its low 32 bits
    // but MKQ$, MKF$ and MKB$, which write 64 bits
    var view = x.Name.TrimEnd('$').ToUpperInvariant() is "MKQ" or "MKF" or "MKB" ? ".q" : ".l";
    var args = x.Arguments.Select(a => this.LoweredType(a) is WideIntType ? this.Expr(a) + view : this.Expr(a));
    return $"{this.CallName(x, x.Name, x.Suffix)}({string.Join(", ", args)})";
  }

  /// <summary>A constant as STR$ writes it: a sign or a space, then every digit.</summary>
  private static string StrText(System.Numerics.BigInteger value)
    => (value.Sign < 0 ? "" : " ") + value.ToString(System.Globalization.CultureInfo.InvariantCulture);

  /// <summary>
  /// The arguments of a call, each in the form its parameter takes: an INT8 by its BYTE (BYREF passes
  /// the BYTE itself), a float parameter given a QWORD by the unsigned value, a narrow parameter given
  /// a wide value by its low words. Wide arguments were already made into places (see HoistWide).
  /// </summary>
  private string RenderArgs(object site, IReadOnlyList<Expression> original) {
    var args = this.CallArguments(site, original);
    if (!this._model.CallBindings.TryGetValue(site, out var proc))
      return this.JoinExprs(args);
    var parts = new List<string>(args.Count);
    for (var i = 0; i < args.Count; i++) {
      var arg = args[i];
      var parameter = i < proc.Parameters.Count ? proc.Parameters[i] : null;
      if (parameter is null || arg is ByValArgExpr) {
        parts.Add(this.Expr(arg));
        continue;
      }
      var argType = this.LoweredType(arg);
      if (IsSByte(parameter.Type) && !parameter.ByVal && IsSByte(argType) && this.IsStorage(this.Resolve(arg)))
        parts.Add(this.RawExpr(arg));
      else if (parameter.Type is ScalarType && (IsSByte(parameter.Type) || argType is WideIntType || IsQWord(argType)))
        parts.Add(this.ValueAs(arg, parameter.Type));
      else
        parts.Add(this.Expr(arg));
    }
    return string.Join(", ", parts);
  }

  /// <summary>A PRINT item a pb35 PRINT would not write as the native build does; null when the plain form is right.</summary>
  private string? SizedPrintItem(Expression value) {
    var type = this.LoweredType(value);
    if (IsQWord(type))
      return $"{this.Need("U64S")}({this.QuadArg(value)}) + \" \"";
    if (this.IsExactQuad(type))
      return $"{this.Need("I64S")}({this.QuadArg(value)}) + \" \"";
    if (this.Resolve(value) is WideIntegerLiteralExpr literal)   // a constant prints as its digits
      return Quote(StrText(literal.Value) + " ");
    if (type is WideIntType wt)
      return $"{this.Need("S", Bits(wt))}({this.Expr(value)}, {(wt.Signed ? 1 : 0)}) + \" \"";
    return null;
  }

  // ---- statements -----------------------------------------------------------------------------

  /// <summary>Statements with a sized-integer form of their own; false when the ordinary path writes them.</summary>
  private bool TryWriteSizedStatement(Statement statement) {
    switch (statement) {
      case AssignStmt a when this.LoweredType(a.Target) is WideIntType wt: {
        var target = this.RawExpr(a.Target);
        if (this.Resolve(a.Value) is CallOrIndexExpr call && this.WideResultProc(call) is not null) {
          // a call writes its result while its arguments may still alias the target: compute apart
          var temp = this.NewWideTemp(wt);
          this.ComputeWideInto(a.Value, temp, wt);
          this.Line($"{target} = {temp}");
        } else {
          this.ComputeWideInto(a.Value, target, wt);
        }
        return true;
      }
      case IncrDecrStmt d when this.LoweredType(d.Target) is WideIntType wt: {
        var target = this.RawExpr(d.Target);
        var amount = this.NewWideTemp(wt);
        if (d.Amount is { } a)
          this.ComputeWideInto(a, amount, wt);
        else
          this.WriteWideConstant(amount, 1, wt);
        this.Line($"CALL {this.Need(d.Increment ? "Add" : "Sub", Bits(wt))}({target}, {target}, {amount})");
        return true;
      }
      case IncrDecrStmt d when IsSByte(this.LoweredType(d.Target)): {
        var raw = this.RawExpr(d.Target);
        var amount = d.Amount is { } a ? this.PrepareNarrow(a) : "1";
        this.Line($"{raw} = {this.Need("U8")}({this.Need("S8")}({raw}) {(d.Increment ? "+" : "-")} {amount})");
        return true;
      }
      case ForStmt f when IsSByte(this.LoweredType(f.Variable)): {
        // an INT8 counter counts in an INTEGER shadow (the BYTE cannot hold a negative bound) and
        // is set from it on every pass and once more after the loop, where the native counter ends
        var raw = this.RawExpr(f.Variable);
        var counter = "pbtmp" + (++this._tempCounter);
        this.Line($"DIM {counter} AS INTEGER");
        var step = f.Step is { } st ? $" STEP {this.Expr(st)}" : "";
        this.Line($"FOR {counter} = {this.Expr(f.From)} TO {this.Expr(f.To)}{step}");
        ++this._indent;
        this.Line($"{raw} = {this.Need("U8")}({counter})");
        --this._indent;
        this.Block(f.Body);
        this.Line("NEXT");
        this.Line($"{raw} = {this.Need("U8")}({counter})");
        return true;
      }
      case InputStmt i when i.Targets.Any(t => IsSByte(this.LoweredType(t))):
        this.WriteSByteTargets(i.Targets, targets => {
          var kw = i.IsLineInput ? "LINE INPUT " : "INPUT ";
          var prompt = i.Prompt is { } p ? $"\"{p}\"{(i.PromptSemicolon ? "; " : ", ")}" : "";
          this.Line($"{kw}{FilesPrefix(i.FileNumber, this)}{prompt}{targets}");
        });
        return true;
      case ReadStmt r when r.Targets.Any(t => IsSByte(this.LoweredType(t))):
        this.WriteSByteTargets(r.Targets, targets => this.Line($"READ {targets}"));
        return true;
    }
    return false;
  }

  /// <summary>INPUT/READ into INT8 targets: each reads into an INTEGER, then wraps into its BYTE.</summary>
  private void WriteSByteTargets(IReadOnlyList<Expression> targets, Action<string> write) {
    var texts = new List<string>();
    var stores = new List<string>();
    foreach (var t in targets) {
      if (!IsSByte(this.LoweredType(t))) {
        texts.Add(this.Expr(t));
        continue;
      }
      var temp = "pbtmp" + (++this._tempCounter);
      this.Line($"DIM {temp} AS INTEGER");
      texts.Add(temp);
      stores.Add($"{this.RawExpr(t)} = {this.Need("U8")}({temp})");
    }
    write(string.Join(", ", texts));
    foreach (var store in stores)
      this.Line(store);
  }

  // ---- wide values ----------------------------------------------------------------------------

  /// <summary>The user FUNCTION a call reaches when it returns a wide value (lifted to a SUB with a result parameter).</summary>
  private ProcedureSymbol? WideResultProc(Expression call)
    => this._model.CallBindings.TryGetValue(call, out var proc)
       && proc is { IsFunction: true, HasSretParam: false, ReturnType: WideIntType } ? proc : null;

  /// <summary>
  /// A node the hoister computes before its statement: a wide value that is not storage, a comparison
  /// with a wide side, or a converted wide argument.
  /// </summary>
  private bool IsWideHoist(Expression r) {
    if (this._wideArgTarget.ContainsKey(r))
      return true;
    if (r is WideIntegerLiteralExpr)   // written in place: digits, a narrow literal, or a wide computation's words
      return false;
    if (r is BinaryExpr b && IsComparison(b.Op))
      return this.LoweredType(b.Left) is WideIntType || this.LoweredType(b.Right) is WideIntType;
    return this._model.TypeOf(r) is WideIntType && !this.IsWidePlace(r);
  }

  /// <summary>Registers the arguments a call's wide parameters take as converted temporaries.</summary>
  private void RegisterWideArguments(object site, IReadOnlyList<Expression> arguments) {
    if (!this._model.CallBindings.TryGetValue(site, out var proc))
      return;
    for (var i = 0; i < arguments.Count && i < proc.Parameters.Count; i++) {
      if (proc.Parameters[i].Type is not WideIntType parameterType)
        continue;
      var arg = this.Resolve(arguments[i]);
      var argType = this._model.TypeOf(arg);
      if (!Equals(argType, parameterType) || (proc.Parameters[i].ByVal && this.IsWidePlace(arg)))
        this._wideArgTarget[arg] = parameterType;
    }
  }

  /// <summary>Computes a wide hoistable into a temporary (or a comparison into its helper call) and substitutes it.</summary>
  private void HoistWide(Expression node) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.HoistWide(node));
      return;
    }
    if (this._wideArgTarget.TryGetValue(node, out var parameterType)) {
      var temp = this.NewWideTemp(parameterType);
      this.ComputeWideInto(node, temp, parameterType);
      this._exprSubst[node] = temp;
      return;
    }
    if (node is BinaryExpr b && IsComparison(b.Op)) {
      var type = WiderOf(this.LoweredType(b.Left), this.LoweredType(b.Right));
      var left = this.WideOperand(b.Left, type);
      var right = this.WideOperand(b.Right, type);
      this._exprSubst[node] = $"({this.Need("C", Bits(type))}({left}, {right}, {(type.Signed ? 1 : 0)}) {OperatorText(b.Op)} 0)";
      return;
    }
    var own = (WideIntType)this._model.TypeOf(node);
    var result = this.NewWideTemp(own);
    this.ComputeWideInto(node, result, own);
    this._exprSubst[node] = result;
  }

  /// <summary>The type a binary with a wide side computes at: the wider wide type, the left one when both are as wide.</summary>
  private static WideIntType WiderOf(PbType left, PbType right) => (left, right) switch {
    (WideIntType l, WideIntType r) => r.ByteSize > l.ByteSize ? r : l,
    (WideIntType l, _) => l,
    (_, WideIntType r) => r,
    _ => throw new InvalidOperationException("one side is wide"),
  };

  private string NewWideTemp(WideIntType type) {
    var temp = "pbtmp" + (++this._tempCounter);
    this.Line($"DIM {temp} AS {WideTypeName(Bits(type))}");
    return temp;
  }

  /// <summary>
  /// Storage holding the value at <paramref name="type"/>'s width: the operand itself when it already
  /// is, else a temporary.
  /// </summary>
  private string WideOperand(Expression e, WideIntType type) {
    var resolved = this.Resolve(e);
    if (this._model.TypeOf(resolved) is WideIntType own && own.Words == type.Words && this.IsWidePlace(resolved))
      return this.Expr(e);
    var temp = this.NewWideTemp(type);
    this.ComputeWideInto(e, temp, type);
    return temp;
  }

  /// <summary>A narrow operand used inside a wide computation: its own hoistables first, then its text.</summary>
  private string PrepareNarrow(Expression e) {
    List<Expression>? inner = null;
    this.CollectHoistable(e, ref inner);
    foreach (var node in inner ?? [])
      this.HoistNode(node, this._sizedHoisted);   // their substitutions end with the statement
    return this.Expr(e);
  }

  /// <summary>
  /// Any integer expression into the words of <paramref name="destination"/> as a <paramref name="type"/>,
  /// with the native rules: a constant writes its words (sign fill only into a signed destination), a
  /// narrow value extends by its own signedness, a wide value copies its common words and extends
  /// by its own, and an operation is computed at its own type first.
  /// </summary>
  private void ComputeWideInto(Expression e, string destination, WideIntType type) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.ComputeWideInto(e, destination, type));
      return;
    }
    var resolved = this.Resolve(e);
    var bits = Bits(type);
    if (resolved is WideIntegerLiteralExpr literal) {
      this.WriteWideConstant(destination, literal.Value, type);
      return;
    }
    var sourceType = this._model.TypeOf(resolved);
    // an integer constant (whatever type the binder gave it: -7 is a SINGLE in PB) writes its words
    if (sourceType is ScalarType && this.ConstInt(resolved) is { } constant) {
      var fill = constant < 0 && type.Signed ? System.Numerics.BigInteger.MinusOne << 64 : System.Numerics.BigInteger.Zero;
      this.WriteWideConstant(destination, fill | unchecked((ulong)constant), type);
      return;
    }
    if (sourceType is ScalarType { IsFloat: false } narrow) {
      this.PrepareNarrow(e);
      var zeroExtend = IsQWord(narrow) || !narrow.Signed ? 1 : 0;
      this.Line($"CALL {this.Need("Q", bits)}({destination}, {this.QuadArg(e)}, {zeroExtend})");
      return;
    }
    if (sourceType is ScalarType { IsFloat: true } or BcdType or MbfType) {
      this.PrepareNarrow(e);
      this.WriteWideFromFloat(e, destination, type);
      return;
    }
    if (sourceType is not WideIntType source) {
      this.Line($"' [unsupported: a wide value from {sourceType}]");
      return;
    }
    if (this.IsWidePlace(resolved)) {
      this.CopyWide(destination, this.Expr(e), type, source);
      return;
    }
    if (source.Words == type.Words) {
      this.ComputeWideOperation(resolved, destination, source);
      return;
    }
    var temp = this.NewWideTemp(source);
    this.ComputeWideOperation(resolved, temp, source);
    this.CopyWide(destination, temp, type, source);
  }

  /// <summary><c>wide = wide</c>: a plain copy at the same width, else the common words and the source's extension.</summary>
  private void CopyWide(string destination, string source, WideIntType type, WideIntType sourceType) {
    if (destination == source)
      return;
    if (sourceType.Words == type.Words) {
      this.Line($"{destination} = {source}");
      return;
    }
    this.Line($"CALL {this.Need("X", Bits(type), Bits(sourceType))}({destination}, {source}, {(sourceType.Signed ? 1 : 0)})");
  }

  /// <summary>A constant's words, modulo 2^width: a fill word, then every word that differs from it.</summary>
  private void WriteWideConstant(string destination, System.Numerics.BigInteger value, WideIntType type) {
    var words = type.Words;
    var pattern = value & ((System.Numerics.BigInteger.One << (words * 16)) - 1);
    var wordValues = new int[words];
    for (var k = 0; k < words; k++)
      wordValues[k] = (int)((pattern >> (16 * k)) & 0xFFFF);
    var fill = wordValues[words - 1] == 0xFFFF ? 0xFFFF : 0;
    this.Line($"CALL {this.Need("F", Bits(type))}({destination}, {fill})");
    for (var k = 0; k < words; k++)
      if (wordValues[k] != fill)
        this.Line($"{destination}.w({k}) = {wordValues[k]}");
  }

  /// <summary>An operation whose type is <paramref name="type"/>, computed into <paramref name="destination"/>.</summary>
  private void ComputeWideOperation(Expression e, string destination, WideIntType type) {
    var bits = Bits(type);
    switch (e) {
      case UnaryExpr { Op: UnaryOp.Negate } negation:
        this.ComputeWideInto(negation.Operand, destination, type);
        this.Line($"CALL {this.Need("Neg", bits)}({destination}, {destination})");
        return;
      case UnaryExpr { Op: UnaryOp.Not } inversion:
        this.ComputeWideInto(inversion.Operand, destination, type);
        this.Line($"CALL {this.Need("Not", bits)}({destination}, {destination})");
        return;
      case BinaryExpr { Op: BinaryOp.ShiftLeft or BinaryOp.ShiftRightArith or BinaryOp.ShiftRightLogical } shift: {
        var value = this.WideOperand(shift.Left, type);
        var count = this.PrepareNarrow(shift.Right);
        var kind = shift.Op switch { BinaryOp.ShiftLeft => 0, BinaryOp.ShiftRightArith when type.Signed => 1, _ => 2 };
        this.Line($"CALL {this.Need("Sh", bits)}({destination}, {value}, {count}, {kind})");
        return;
      }
      case BinaryExpr { Op: BinaryOp.RotateLeft or BinaryOp.RotateRight } rotate: {
        var value = this.WideOperand(rotate.Left, type);
        var count = this.PrepareNarrow(rotate.Right);
        var right = rotate.Op == BinaryOp.RotateLeft ? 0 : 1;
        this.Line($"CALL {this.Need("Rot", bits)}({destination}, {value}, {count}, {right})");
        return;
      }
      case BinaryExpr binary: {
        var left = this.WideOperand(binary.Left, type);
        var right = this.WideOperand(binary.Right, type);
        switch (binary.Op) {
          case BinaryOp.Add: this.Line($"CALL {this.Need("Add", bits)}({destination}, {left}, {right})"); return;
          case BinaryOp.Subtract: this.Line($"CALL {this.Need("Sub", bits)}({destination}, {left}, {right})"); return;
          case BinaryOp.Multiply: this.Line($"CALL {this.Need("Mul", bits)}({destination}, {left}, {right})"); return;
          case BinaryOp.And or BinaryOp.Or or BinaryOp.Xor or BinaryOp.Eqv or BinaryOp.Imp: {
            var op = binary.Op switch { BinaryOp.And => 0, BinaryOp.Or => 1, BinaryOp.Xor => 2, BinaryOp.Eqv => 3, _ => 4 };
            this.Line($"CALL {this.Need("Bit", bits)}({destination}, {left}, {right}, {op})");
            return;
          }
          case BinaryOp.IntegerDivide or BinaryOp.Modulo: {
            var other = this.NewWideTemp(type);
            var (quotient, remainder) = binary.Op == BinaryOp.IntegerDivide ? (destination, other) : (other, destination);
            this.Line($"CALL {this.Need("DM", bits)}({quotient}, {remainder}, {left}, {right}, {(type.Signed ? 1 : 0)})");
            return;
          }
        }
        break;
      }
      case CallOrIndexExpr when this.TryComputeWideBitIntrinsic(e, destination, type):
        return;
      case CallOrIndexExpr call when this.WideResultProc(call) is { } proc: {
        var args = this.CallArguments(call, call.Arguments);
        var parts = new List<string>(args.Count + 1);
        for (var i = 0; i < args.Count; i++) {
          var parameter = i < proc.Parameters.Count ? proc.Parameters[i] : null;
          if (parameter?.Type is WideIntType parameterType) {
            var arg = this.Resolve(args[i]);
            var direct = Equals(this._model.TypeOf(arg), parameterType) && !parameter.ByVal && this.IsWidePlace(arg);
            parts.Add(direct ? this.Expr(args[i]) : this.WideCopy(args[i], parameterType));
          } else if (parameter is { ByVal: false } && IsSByte(parameter.Type) && this.IsStorage(this.Resolve(args[i]))) {
            parts.Add(this.RawExpr(args[i]));
          } else {
            this.PrepareNarrow(args[i]);
            parts.Add(parameter is not null ? this.ValueAs(args[i], parameter.Type) : this.Expr(args[i]));
          }
        }
        parts.Add(destination);
        this.Line($"CALL {this.CallName(call, call.Name, call.Suffix)}({string.Join(", ", parts)})");
        return;
      }
    }
    this.Line($"' [unsupported: this wide-integer expression ({e.GetType().Name})]");
  }

  /// <summary>A fresh temporary holding the value at <paramref name="type"/> (a BYVAL or converted wide argument).</summary>
  private string WideCopy(Expression e, WideIntType type) {
    var temp = this.NewWideTemp(type);
    this.ComputeWideInto(e, temp, type);
    return temp;
  }

  /// <summary>The parameter list of a wide-result FUNCTION lifted to a SUB: its own, then the result.</summary>
  private string WideResultParameters(Statement? decl, ProcedureSymbol proc, WideIntType result) {
    var parameters = decl is FunctionDecl f
      ? f.Parameters.Select(this.FormatParam).ToList()
      : proc.Parameters.Take(proc.VisibleParameterCount).Select(this.FormatParamSymbol).ToList();
    parameters.Add($"{_wideResult} AS {WideTypeName(Bits(result))}");
    return string.Join(", ", parameters);
  }

  /// <summary>
  /// A rotate by a run-time count, which pb35 refuses as ROTATE: the count reduced modulo the width,
  /// and the pair of logical shifts ORed together. A count of zero shifts the second copy by zero
  /// too, so the OR gives the value back with no branch (a QUAD cannot cross one on the 8086 yet).
  /// </summary>
  private void WriteRotateByShifts(string target, BinaryOp op, string count, ScalarType type) {
    var bits = type.ByteSize * 8;
    var amount = "pbtmp" + (++this._tempCounter);
    var other = "pbtmp" + (++this._tempCounter);
    this.Line($"DIM {amount} AS INTEGER");
    this.Line($"DIM {other} AS {StorageText(type)}");
    this.Line($"{amount} = ({count}) AND {bits - 1}");
    this.Line($"{other} = {target}");
    var (first, second) = op == BinaryOp.RotateLeft ? ("SHIFT LEFT", "SHIFT RIGHT") : ("SHIFT RIGHT", "SHIFT LEFT");
    this.Line($"{first} {target}, {amount}");
    this.Line($"{second} {other}, ({bits} - {amount}) AND {bits - 1}");
    this.Line($"{target} = {target} OR {other}");
  }
}
