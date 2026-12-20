using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Syntax;

/// <summary>
/// Operator precedence without recursion. A recursive-descent parser spends a dozen stack frames on
/// every parenthesis, call argument or sign, so nesting deep enough overflowed the stack. This one keeps
/// what a recursive descent would keep in its frames - a left operand waiting for its right one, a sign
/// waiting for its operand, an open parenthesis or argument list - on an explicit stack instead, and
/// builds the very same tree, consuming tokens in the very same order, so diagnostics stay identical.
/// </summary>
/// <remarks>
/// The rarer forms (tuples, IN, lambdas, IF(), literals, named or BYVAL arguments, ...) still parse
/// through their own methods, which call <see cref="ParseExpression"/> again; that entry point moves to
/// a fresh stack when the current one runs low (<see cref="StackGuard"/>).
/// </remarks>
public sealed partial class Parser {

  /// <summary>The binding levels, loosest first. Each binary level's operands sit one level tighter.</summary>
  private enum Level {
    Coalesce, Imp, Eqv, Xor, Or, And, Not, Comparison, Truth, Shift, Additive, Modulo, IntegerDivision,
    Multiplicative, Unary, Power, Exponent, Primary,
  }

  private enum PendingKind { Binary, Coalesce, ShortCircuitAnd, ShortCircuitOr, Prefix, FileNumber, Parenthesis, Arguments }

  /// <summary>
  /// What a recursive descent would hold in a frame while the operand under the cursor is parsed: a
  /// left operand and its operator (binary), a sign or NOT (prefix), an open parenthesis or argument list.
  /// </summary>
  private sealed class Pending(PendingKind kind, Level level, SourcePosition position) {
    public PendingKind Kind { get; set; } = kind;

    /// <summary>Binary: the level the operator belongs to. Prefix: the level of the operand it waits for.</summary>
    public Level Level { get; } = level;

    /// <summary>The operator's position (binary: the latest operator of the chain).</summary>
    public SourcePosition Position { get; set; } = position;

    public Expression? Left { get; set; }
    public BinaryOp Op { get; set; }
    public UnaryOp Unary { get; init; }

    /// <summary>Comparison chaining (pb36 a &lt; b &lt; c): the previous right operand and the links so far.</summary>
    public Expression? PreviousRight { get; set; }
    public int Links { get; set; }

    public Token Name { get; init; }
    public List<Expression> Arguments { get; } = [];
    public bool IsParenthesized { get; set; }
    public int ParenEnd { get; set; }
  }

  private readonly Stack<Pending> _pending = new();

  // precedence low -> high: ??, IMP, EQV, XOR, OR, AND, NOT, comparisons, ISTRUE/ISFALSE, shifts,
  // + -, MOD, \, * /, unary -, ^, atom
  private Expression ParseExpression() => this.ParseOperators(Level.Coalesce);

  private Expression ParseTruth() => this.ParseOperators(Level.Truth);

  /// <summary>Parses an expression of binding <paramref name="start"/> or tighter.</summary>
  private Expression ParseOperators(Level start) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => this.ParseOperators(start));

    var floor = this._pending.Count;
    try {
      for (var level = start; ;) {
        var primary = this.DescendToPrimary(level);
        if (this.Climb(primary, floor, start, out level) is { } expression)
          return expression;
      }
    } finally {
      while (this._pending.Count > floor)
        this._pending.Pop();
    }
  }

  /// <summary>
  /// From <paramref name="level"/> down to an atom: takes signs, NOTs, open parentheses and argument
  /// lists on the way, and returns the first complete primary.
  /// </summary>
  private Expression DescendToPrimary(Level level) {
    for (;;)
      switch (level) {
        case Level.Not when this.IsKeyword(0, "NOT"):
          this.PushPrefix(UnaryOp.Not, Level.Not);
          break;
        case Level.Truth when this.TryMatchKeyword("ISTRUE"):
          break;                                          // ISTRUE x is the identity in boolean context
        case Level.Truth when this.IsKeyword(0, "ISFALSE"):
          this.PushPrefix(UnaryOp.Not, Level.Truth);
          break;
        case Level.Unary when this.Current.Kind == TokenKind.Minus:
          this.PushPrefix(UnaryOp.Negate, Level.Unary);
          break;
        case Level.Unary when this.Current.Kind == TokenKind.Plus:
          this.Advance();
          while (this.Current.Kind == TokenKind.Plus)    // a run of unary pluses changes nothing
            this.Advance();
          break;
        case Level.Exponent when this.Current.Kind == TokenKind.Minus:   // the exponent may carry its own sign: 2 ^ -3
          this.PushPrefix(UnaryOp.Negate, Level.Exponent);
          break;
        case Level.Primary when this.Current.Kind == TokenKind.Hash:     // file number in I/O argument position, e.g. INPUT$(2, #1)
          this._pending.Push(new Pending(PendingKind.FileNumber, Level.Primary, this.Advance().Position));
          break;
        case Level.Primary when this.Current.Kind == TokenKind.LParen:
          if (this.Peek().Kind == TokenKind.RParen && this.Peek(2) is { Kind: TokenKind.GreaterEquals, Text: "=>" }
              && DialectFacts.IsAvailable(LanguageFeature.Lambdas, this._dialect))
            throw this.RetiredConciseLambda([]);
          this._pending.Push(new Pending(PendingKind.Parenthesis, Level.Coalesce, this.Advance().Position));
          level = Level.Coalesce;
          break;
        case Level.Primary when this.Current.Kind == TokenKind.Identifier && !this.IsNothingAhead(): {
          if (this.ParseSpecialName(out var name) is { } special)
            return special;
          if (this.Current.Kind != TokenKind.LParen)
            return this.ParsePostfix(new NameExpr(name.Position, name.Text, name.Suffix));
          this.Expect(TokenKind.LParen, "'('");
          if (this.Match(TokenKind.RParen))
            return this.ParsePostfix(new CallOrIndexExpr(name.Position, name.Text, name.Suffix, new List<Expression>()));
          this._pending.Push(new Pending(PendingKind.Arguments, Level.Coalesce, name.Position) { Name = name });
          if (this.StartArguments() is { } call)
            return call;
          level = Level.Coalesce;
          break;
        }
        case Level.Primary:
          return this.ParseAtom();
        default:
          ++level;
          break;
      }
  }

  private void PushPrefix(UnaryOp op, Level operand)
    => this._pending.Push(new Pending(PendingKind.Prefix, operand, this.Advance().Position) { Unary = op });

  /// <summary>
  /// From a complete primary back up: applies waiting signs, joins waiting left operands, closes
  /// parentheses and argument lists. Returns the finished expression once it is complete at
  /// <paramref name="start"/>; otherwise returns null when an operator or argument wants an operand
  /// parsed from <paramref name="next"/>.
  /// </summary>
  private Expression? Climb(Expression value, int floor, Level start, out Level next) {
    for (var level = Level.Primary; ;) {
      var top = this._pending.Count > floor ? this._pending.Peek() : null;
      if (top is { Kind: PendingKind.Prefix or PendingKind.FileNumber } && top.Level == level) {
        this._pending.Pop();
        value = top.Kind == PendingKind.FileNumber ? new FileNumberExpr(top.Position, value) : new UnaryExpr(top.Position, top.Unary, value);
        continue;
      }
      if (top is null && level == start) {
        next = start;
        return value;
      }
      if (top is { Kind: PendingKind.Parenthesis or PendingKind.Arguments } && level == Level.Coalesce) {
        if ((top.Kind == PendingKind.Parenthesis ? this.CloseParenthesis(value) : this.NextArgument(value)) is not { } primary) {
          next = Level.Coalesce;
          return null;
        }
        value = primary;
        level = Level.Primary;
        continue;
      }

      var outer = level - 1;
      var waiting = top is { Kind: PendingKind.Binary or PendingKind.Coalesce or PendingKind.ShortCircuitAnd or PendingKind.ShortCircuitOr }
                    && top.Level == outer ? top : null;
      if (waiting is not null)
        value = this.Join(waiting, value);
      if (this.TryOperator(outer, ref value, waiting)) {
        next = level;
        return null;
      }
      if (waiting is not null)
        this._pending.Pop();
      level = outer;
    }
  }

  /// <summary>The right operand of <paramref name="waiting"/> is complete: the joined left operand.</summary>
  private Expression Join(Pending waiting, Expression right) {
    switch (waiting.Kind) {
      case PendingKind.Coalesce:
        return new CoalesceExpr(waiting.Position, waiting.Left!, right);
      case PendingKind.ShortCircuitAnd or PendingKind.ShortCircuitOr:
        return this.MakeShortCircuit(waiting.Position, waiting.Kind == PendingKind.ShortCircuitAnd, waiting.Left!, right);
      case PendingKind.Binary when waiting.Level == Level.Comparison:
        // pb36 chained comparison: a < b < c is (a < b) AND (b < c), reusing the middle operand as the
        // next link's left. The first comparison is emitted as usual; each subsequent one ANDs a new
        // link. (The reused middle operand should be side-effect-free - it is read once per link.)
        var joined = DialectFacts.IsAvailable(LanguageFeature.ChainedComparison, this._dialect) && ++waiting.Links >= 2
          ? new BinaryExpr(waiting.Position, BinaryOp.And, waiting.Left!, new BinaryExpr(waiting.Position, waiting.Op, waiting.PreviousRight!, right))
          : new BinaryExpr(waiting.Position, waiting.Op, waiting.Left!, right);
        waiting.PreviousRight = right;
        return joined;
      default:
        return new BinaryExpr(waiting.Position, waiting.Op, waiting.Left!, right);
    }
  }

  /// <summary>
  /// Takes the next operator of <paramref name="level"/> after <paramref name="left"/>, if there is one,
  /// and records it with <paramref name="left"/> on <paramref name="waiting"/> (or a new pending entry).
  /// </summary>
  private bool TryOperator(Level level, ref Expression left, Pending? waiting) {
    var (kind, op, position) = level == Level.Comparison ? this.TakeComparison(ref left) : this.TakeOperator(level);
    if (kind is not { } taken)
      return false;
    if (waiting is null) {
      waiting = new Pending(taken, level, position);
      this._pending.Push(waiting);
    }
    waiting.Kind = taken;
    waiting.Position = position;
    waiting.Left = left;
    waiting.Op = op;
    return true;
  }

  /// <summary>Consumes the operator of <paramref name="level"/> under the cursor, if there is one.</summary>
  private (PendingKind? Kind, BinaryOp Op, SourcePosition Position) TakeOperator(Level level) {
    var (kind, op) = this.MatchOperator(level);
    return kind is null ? default : (kind, op, this.Advance().Position);
  }

  /// <summary>The operator of <paramref name="level"/> under the cursor, its dialect checked but not yet consumed.</summary>
  private (PendingKind? Kind, BinaryOp Op) MatchOperator(Level level) {
    switch (level) {
      case Level.Coalesce when this.Current.Kind == TokenKind.QuestionQuestion:   // pb36 null-coalescing, left-associative
        this.Require(LanguageFeature.NullableTypes);
        return (PendingKind.Coalesce, default);
      case Level.Imp when this.IsKeyword(0, "IMP"):
        return (PendingKind.Binary, BinaryOp.Imp);
      case Level.Eqv when this.IsKeyword(0, "EQV"):
        return (PendingKind.Binary, BinaryOp.Eqv);
      case Level.Xor when this.IsKeyword(0, "XOR"):
        return (PendingKind.Binary, BinaryOp.Xor);
      case Level.Or when this.IsKeyword(0, "OR"):
        return (PendingKind.Binary, BinaryOp.Or);
      case Level.Or when this.Current.Kind == TokenKind.Pipe:                     // PB 3.6 bitwise OR operator
        this.Require(LanguageFeature.ShiftRotateOps);
        return (PendingKind.Binary, BinaryOp.Or);
      case Level.Or when this.IsKeyword(0, "ORELSE"):
        return (PendingKind.ShortCircuitOr, default);
      case Level.And when this.IsKeyword(0, "AND"):
        return (PendingKind.Binary, BinaryOp.And);
      case Level.And when this.IsKeyword(0, "ANDALSO"):
        return (PendingKind.ShortCircuitAnd, default);
      case Level.Shift:
        // PB 3.6 shift/rotate operators, binding looser than +/- but tighter than comparison
        BinaryOp? shift = this.Current.Kind switch {
          TokenKind.ShiftLeft or TokenKind.ShiftLeftLogical => BinaryOp.ShiftLeft,
          TokenKind.ShiftRight => BinaryOp.ShiftRightArith,
          TokenKind.ShiftRightLogical => BinaryOp.ShiftRightLogical,
          TokenKind.RotateLeft => BinaryOp.RotateLeft,
          TokenKind.RotateRight => BinaryOp.RotateRight,
          _ => null,
        };
        if (shift is null)
          return (null, default);
        this.Require(LanguageFeature.ShiftRotateOps);
        return (PendingKind.Binary, shift.Value);
      case Level.Additive:
        BinaryOp? additive = this.Current.Kind switch {
          TokenKind.Plus => BinaryOp.Add,
          TokenKind.Minus => BinaryOp.Subtract,
          TokenKind.Ampersand => BinaryOp.Concat,
          TokenKind.PlusStar => BinaryOp.PointerAdd,
          TokenKind.MinusStar => BinaryOp.PointerSub,
          _ => null,
        };
        if (additive == BinaryOp.Concat)
          this.Require(LanguageFeature.ConcatOperator);
        if (additive is BinaryOp.PointerAdd or BinaryOp.PointerSub)
          this.Require(LanguageFeature.PointerArithmetic);
        return additive is { } op ? (PendingKind.Binary, op) : (null, default);
      case Level.Modulo when this.IsKeyword(0, "MOD"):
        return (PendingKind.Binary, BinaryOp.Modulo);
      case Level.IntegerDivision when this.Current.Kind == TokenKind.Backslash:
        return (PendingKind.Binary, BinaryOp.IntegerDivide);
      case Level.Multiplicative when this.Current.Kind is TokenKind.Star or TokenKind.Slash:
        return (PendingKind.Binary, this.Current.Kind == TokenKind.Star ? BinaryOp.Multiply : BinaryOp.Divide);
      case Level.Power when this.Current.Kind == TokenKind.Caret:
        return (PendingKind.Binary, BinaryOp.Power);
      default:
        return (null, default);
    }
  }

  /// <summary>
  /// The comparison level: applies IS pattern tests and IN membership tests to <paramref name="left"/>
  /// right away, and consumes the next relational operator, if any.
  /// </summary>
  private (PendingKind? Kind, BinaryOp Op, SourcePosition Position) TakeComparison(ref Expression left) {
    for (;;) {
      // pb36 discriminated-union pattern test: subject IS Case [bindVar] - a tag comparison,
      // plus an optional payload binding the enclosing IF hoists as a DIM + copy
      if (this.IsKeyword(0, "IS") && this.Peek(1).Kind == TokenKind.Identifier && this._duCases.TryGetValue(this.Peek(1).Text, out var duCase)) {
        this.Require(LanguageFeature.DiscriminatedUnions);
        var isPos = this.Advance().Position; // IS
        this.Advance();                      // case name
        this.CollectPatternBinding(isPos, left, duCase);
        left = new BinaryExpr(isPos, BinaryOp.Equal,
          new MemberExpr(isPos, left, "$tag", TypeSuffix.None),
          new IntegerLiteralExpr(isPos, duCase.Index, TypeSuffix.None));
        continue;
      }

      // pb36 membership test: x IN lo TO hi / x IN {a, b, lo TO hi} - desugared right here
      // to plain comparisons (like chained comparison), so nothing downstream ever sees IN
      if (!this._suppressInOperator && this.IsKeyword(0, "IN")) {
        this.Require(LanguageFeature.InOperator);
        var inPos = this.Advance().Position;
        left = this.ParseMembership(inPos, left);
        continue;
      }
      BinaryOp? op = this.Current.Kind switch {
        TokenKind.Equals => BinaryOp.Equal,
        TokenKind.NotEquals => BinaryOp.NotEqual,
        TokenKind.Less => BinaryOp.Less,
        TokenKind.Greater => BinaryOp.Greater,
        TokenKind.LessEquals => BinaryOp.LessEqual,
        TokenKind.GreaterEquals => BinaryOp.GreaterEqual,
        _ => null,
      };
      if (op == null)
        return default;

      var position = this.Advance().Position;
      // PB tolerates whitespace inside two-character relations: "> =", "< =", "< >"
      op = (op, this.Current.Kind) switch {
        (BinaryOp.Greater, TokenKind.Equals) => BinaryOp.GreaterEqual,
        (BinaryOp.Less, TokenKind.Equals) => BinaryOp.LessEqual,
        (BinaryOp.Less, TokenKind.Greater) => BinaryOp.NotEqual,
        _ => op,
      };
      if (op is BinaryOp.GreaterEqual or BinaryOp.LessEqual or BinaryOp.NotEqual && this.Current.Kind is TokenKind.Equals or TokenKind.Greater)
        this.Advance();
      return (PendingKind.Binary, op.Value, position);
    }
  }

  /// <summary>The parenthesised expression <paramref name="inner"/> is complete: the primary it forms.</summary>
  private Expression CloseParenthesis(Expression inner) {
    var parenPos = this._pending.Pop().Position;
    // pb36 tuple literal: (e1, e2, ...) - a comma after the first value makes it a tuple
    if (this.Current.Kind == TokenKind.Comma) {
      this.Require(LanguageFeature.Tuples);
      var elements = new List<Expression> { inner };
      while (this.Match(TokenKind.Comma))
        elements.Add(this.ParseExpression());
      this.Expect(TokenKind.RParen, "')'");
      if (this.IsRetiredArrow())
        throw this.RetiredConciseLambda(elements);
      return new TupleExpr(parenPos, elements);
    }
    this.Expect(TokenKind.RParen, "')'");
    return this.Current.Kind == TokenKind.Question && DialectFacts.IsAvailable(LanguageFeature.OutcomePropagation, this._dialect)
      ? this.ParsePostfix(inner) : inner;
  }

  /// <summary>
  /// An argument of the call on top of the pending stack is complete: starts the next one, or closes
  /// the call. Returns the call once it is a complete primary, null while an argument is under way.
  /// </summary>
  private Expression? NextArgument(Expression argument) {
    var call = this._pending.Peek();
    call.Arguments.Add(this.FinishArgument(argument, call.IsParenthesized, call.ParenEnd));
    return this.Match(TokenKind.Comma) ? this.StartArguments() : this.CloseArguments();
  }

  /// <summary>
  /// Parses the special argument forms at the cursor (BYVAL, named, slices, ...) one after another;
  /// stops at an ordinary argument (null: the operator parser takes it) or the closing parenthesis.
  /// </summary>
  private Expression? StartArguments() {
    var call = this._pending.Peek();
    for (;;) {
      if (this.ParseSpecialArgument() is not { } special) {
        var parenEnd = this._pos;
        call.IsParenthesized = this.Current.Kind == TokenKind.LParen && this.TrySkipBalancedParens(ref parenEnd);
        call.ParenEnd = parenEnd;
        return null;
      }
      call.Arguments.Add(special);
      if (!this.Match(TokenKind.Comma))
        return this.CloseArguments();
    }
  }

  private Expression CloseArguments() {
    this.Expect(TokenKind.RParen, "')'");
    var call = this._pending.Pop();
    return this.ParsePostfix(new CallOrIndexExpr(call.Name.Position, call.Name.Text, call.Name.Suffix, call.Arguments));
  }
}
