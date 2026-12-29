using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Syntax;

/// <summary>Expression parsing: PowerBASIC operator precedence, atoms and postfix chains.</summary>
public sealed partial class Parser {

  /// <summary>
  /// PB 3.6 short-circuit boolean operators, lowered to the ternary (so they reuse
  /// its short-circuit codegen and stay sound in the optimizer):
  /// <c>a ANDALSO b</c> = <c>IF(a, b &lt;&gt; 0, 0)</c> (b skipped when a is false);
  /// <c>a ORELSE b</c> = <c>IF(a, -1, b &lt;&gt; 0)</c> (b skipped when a is true).
  /// The result is the normalized PB truth value (-1 / 0).
  /// </summary>
  private Expression MakeShortCircuit(SourcePosition pos, bool isAnd, Expression left, Expression right) {
    this.Require(LanguageFeature.ShortCircuitOps);
    var rightTruth = new BinaryExpr(pos, BinaryOp.NotEqual, right, new IntegerLiteralExpr(pos, 0, TypeSuffix.None));
    return isAnd
      ? new IfExpr(pos, left, rightTruth, new IntegerLiteralExpr(pos, 0, TypeSuffix.None))
      : new IfExpr(pos, left, new IntegerLiteralExpr(pos, -1, TypeSuffix.None), rightTruth);
  }

  /// <summary>An optional IS-pattern payload binding (IS Case v): records DIM v AS Union_Case + v = subject.$Case for the enclosing statement to hoist.</summary>
  private void CollectPatternBinding(SourcePosition pos, Expression subject, DuCase duCase) {
    if (this.Current.Kind != TokenKind.Identifier || _patternStopWords.Contains(this.Current.Text))
      return;
    this._patternBindings.AddRange(this.BuildPatternBinding(this.Advance(), subject, duCase));
  }

  /// <summary>The two hoisted statements of a payload binding: DIM v AS Union_Case and the unconditional payload copy v = subject.$Case.</summary>
  private IEnumerable<Statement> BuildPatternBinding(Token bindVar, Expression subject, DuCase duCase) {
    if (!this._patternBindingAllowed)
      throw this.Error("an IS payload binding is not allowed in a loop condition (the copy would be taken once, not per pass)");
    if (duCase.Fields.Count == 0)
      throw this.Error($"union case {duCase.CaseName} carries no payload to bind");
    var viewName = $"{duCase.UnionName}_{duCase.CaseName}";
    yield return new DimStmt(bindVar.Position, StorageClass.Dim, false,
      [new VariableDecl(bindVar.Position, bindVar.Text, TypeSuffix.None, null, new TypeName(bindVar.Position, BuiltinType.None, viewName))]);
    yield return new AssignStmt(bindVar.Position,
      new NameExpr(bindVar.Position, bindVar.Text, TypeSuffix.None),
      new MemberExpr(bindVar.Position, subject, "$" + duCase.CaseName, TypeSuffix.None));
  }

  private static readonly HashSet<string> _patternStopWords = new(StringComparer.OrdinalIgnoreCase)
    { "THEN", "GOTO", "AND", "OR", "XOR", "EQV", "IMP", "ELSE" };

  /// <summary>
  /// The right side of a membership test: a collection literal (OR chain of per-element tests,
  /// a range element testing its bounds) or a bare <c>lo TO hi</c> range (bounds AND). The tested
  /// value is reused per element, so it should be side-effect-free.
  /// </summary>
  private Expression ParseMembership(SourcePosition pos, Expression value) {
    if (this.Current.Kind is TokenKind.LBrace or TokenKind.LBracket) {
      var literal = (ArrayLiteralExpr)this.ParseAtom();
      Expression? result = null;
      foreach (var element in literal.Elements) {
        var test = element switch {
          ValueElement v => new BinaryExpr(pos, BinaryOp.Equal, value, v.Value),
          RangeElement r => new BinaryExpr(pos, BinaryOp.And,
            new BinaryExpr(pos, BinaryOp.GreaterEqual, value, r.Lo),
            new BinaryExpr(pos, BinaryOp.LessEqual, value, r.Hi)),
          _ => throw this.Error("a spread cannot appear in a membership test"),
        };
        result = result == null ? test : new BinaryExpr(pos, BinaryOp.Or, result, test);
      }
      return result ?? throw this.Error("a membership list cannot be empty");
    }

    var lo = this.ParseTruth();
    this.ExpectKeyword("TO");
    var hi = this.ParseTruth();
    return new BinaryExpr(pos, BinaryOp.And,
      new BinaryExpr(pos, BinaryOp.GreaterEqual, value, lo),
      new BinaryExpr(pos, BinaryOp.LessEqual, value, hi));
  }

  /// <summary>
  /// Default type of a bare FP literal (verified against genuine PBC 3.50):
  /// more than seven significant mantissa digits make it DOUBLE (PRINT
  /// 123456.789 keeps all nine digits), otherwise SINGLE (PRINT 1E7 shows the
  /// SINGLE exponent threshold "1E+7"). A D exponent does not change that in
  /// PB 3.5 (#899): PBC 3.50 prints <c>Y# = .1D0 : PRINT Y#</c> as
  /// .100000001490116, the SINGLE .1 widened. The Microsoft dialects read D as
  /// DOUBLE, and so do the older PowerBASIC releases, which nobody has probed yet.
  /// </summary>
  private TypeSuffix InferFloatSuffix(Token token) {
    if (token.Suffix != TypeSuffix.None)
      return token.Suffix;
    // Turbo Basic has no SINGLE expression semantics - every bare FP literal
    // lives in its 16-digit double runtime
    if (this._dialect.IsTurboBasic())
      return TypeSuffix.Double;
    // PBC promotes magnitudes outside IEEE SINGLE's normal range. Historic Microsoft SINGLE has an MBF
    // exponent range instead, so a tiny E literal must retain its source precision when widened.
    var magnitude = Math.Abs(token.FloatValue);
    if (magnitude > float.MaxValue
        || !this._dialect.HasMbfStorage() && magnitude != 0 && magnitude < float.Epsilon * (1 << 23))
      return TypeSuffix.Double;
    var significant = 0;
    var seenNonZero = false;
    foreach (var c in token.Text) {
      if (c is 'E' or 'e' or 'D' or 'd')
        return c is 'D' or 'd' && !this._dialect.IsPbAtLeast(Dialect.Pb35) || significant > 7
          ? TypeSuffix.Double
          : TypeSuffix.Single;
      if (!char.IsAsciiDigit(c))
        continue;
      if (c != '0')
        seenNonZero = true;
      if (seenNonZero)
        ++significant;
    }
    return significant > 7 ? TypeSuffix.Double : TypeSuffix.Single;
  }

  /// <summary>
  /// The primaries <see cref="DescendToPrimary"/> does not take apart itself: literals, lambdas,
  /// pointers, collection literals, WITH members and NOTHING.
  /// </summary>
  private Expression ParseAtom() {
    var token = this.Current;
    switch (token.Kind) {
      case TokenKind.IntegerLiteral:
        return new IntegerLiteralExpr(this.Advance().Position, token.IntegerValue, token.Suffix);
      case TokenKind.WideIntegerLiteral:
        return new WideIntegerLiteralExpr(this.Advance().Position, token.WideIntegerValue,
          token.WideIntegerBits, token.WideIntegerSigned);
      case TokenKind.FloatLiteral:
        return new FloatLiteralExpr(this.Advance().Position, token.FloatValue, this.InferFloatSuffix(token), token.Text);
      case TokenKind.StringLiteral:
        return new StringLiteralExpr(this.Advance().Position, token.StringValue!);
      case TokenKind.InterpString:
        return this.ParseInterpString();
      case TokenKind.NamedConstant:
        return new NamedConstantExpr(this.Advance().Position, token.Text);
      case TokenKind.At:
        return this.ParsePtrDeref();
      case TokenKind.LBrace:    // PB 3.6 collection literal { ... }
        return this.ParseArrayLiteral();
      case TokenKind.LBracket when DialectFacts.IsAvailable(LanguageFeature.ArrayInitializer, this._dialect):
        throw this.Error("'[ ]' collection literals were removed in pb36: write { ... }");
      // PB 3.6 WITH: a leading '.member' binds to the innermost WITH subject
      case TokenKind.Period when this.Peek().Kind == TokenKind.Identifier && this._withSubjects.Count > 0:
        return this.ParseImplicitWithMember();
      case TokenKind.Identifier when this.IsNothingAhead():
        return new NothingExpr(this.Advance().Position);
      default:
        throw this.Error($"unexpected '{token.Text}' in expression");
    }
  }

  /// <summary>pb36 NOTHING: the empty value of a nullable type (only when the dialect has nullables, so it stays a usable identifier elsewhere).</summary>
  private bool IsNothingAhead()
    => this.Current is { Kind: TokenKind.Identifier, Suffix: TypeSuffix.None }
       && this.Current.Text.Equals("NOTHING", StringComparison.OrdinalIgnoreCase)
       && DialectFacts.IsAvailable(LanguageFeature.NullableTypes, this._dialect);

  private Expression ParseImplicitWithMember() {
    var dot = this.Advance(); // '.'
    var member = this.Advance(); // member name
    Expression expr = new MemberExpr(dot.Position, this._withSubjects[^1], member.Text, member.Suffix);
    return this.ParsePostfix(expr);
  }

  /// <summary>
  /// Pointer dereference <c>@p</c> / <c>@p(i)</c> array-of-pointer element /
  /// indexed <c>@p[i]</c> (PB 3.5); member access binds to the target
  /// (<c>@p.field</c> reads the field of the pointed-to TYPE).
  /// </summary>
  private Expression ParsePtrDeref() {
    this.Require(LanguageFeature.Pointers);
    var pos = this.Advance().Position; // @
    var token = this.Expect(TokenKind.Identifier, "pointer variable");
    Expression pointer = this.Current.Kind == TokenKind.LParen
      ? new CallOrIndexExpr(token.Position, token.Text, token.Suffix, this.ParseArgumentList())
      : new NameExpr(token.Position, token.Text, token.Suffix);

    Expression? index = null;
    if (this.Current.Kind == TokenKind.LBracket) {
      this.Require(LanguageFeature.IndexedPointers);
      this.Advance();
      index = this.ParseExpression();
      this.Expect(TokenKind.RBracket, "']'");
    }
    return this.ParsePostfix(new PtrDerefExpr(pos, pointer, index));
  }

  private Expression ParseNameExpression() {
    if (this.ParseSpecialName(out var token) is { } special)
      return special;
    Expression expr = this.Current.Kind == TokenKind.LParen
      ? new CallOrIndexExpr(token.Position, token.Text, token.Suffix, this.ParseArgumentList())
      : new NameExpr(token.Position, token.Text, token.Suffix);
    return this.ParsePostfix(expr);
  }

  /// <summary>
  /// The name-led forms that are more than a name or a call: IF(), NEW, lambdas, segmented PEEK and
  /// generic calls. Returns null, with the name consumed into <paramref name="token"/>, for a plain
  /// name, call or array element.
  /// </summary>
  private Expression? ParseSpecialName(out Token token) {
    token = default;
    // PB 3.6 ternary: IF(condition, whenTrue, whenFalse) in expression position.
    // IF is a reserved statement keyword (no valid program has a function named IF),
    // so intercepting IF( here never shadows existing code; statement-leading IF is
    // dispatched before expression parsing.
    if (this.Current is { Suffix: TypeSuffix.None } && this.IsKeyword(0, "IF") && this.Peek().Kind == TokenKind.LParen)
      return this.ParseTernaryIf();

    // PB 3.6 object initializer: NEW type { .field = value, ... }
    // PB 3.6 object initializer: NEW type { .field = value, ... }; NEW { ... } is an anonymous type
    if (this.IsKeyword(0, "NEW") && (this.Peek().Kind == TokenKind.Identifier && this.Peek(2).Kind == TokenKind.LBrace || this.Peek().Kind == TokenKind.LBrace))
      return this.ParseNewExpr();

    // pb36 Outcome propagation: PROPAGATE(expr) yields the payload, or returns the error code from
    // the enclosing Outcome FUNCTION. A reserved word in pb36, like NOTHING and NEW.
    if (this.IsKeyword(0, "PROPAGATE") && this.Peek().Kind == TokenKind.LParen
        && DialectFacts.IsAvailable(LanguageFeature.OutcomePropagation, this._dialect)) {
      var propagate = this.Advance().Position;
      this.Advance(); // '('
      var operand = this.ParseExpression();
      this.Expect(TokenKind.RParen, "')'");
      return this.ParsePostfix(new OutcomePropagationExpr(propagate, operand));
    }

    // PB 3.6 inline lambda: FUNCTION(params) [AS type] = expr (in expression position)
    if (this.IsKeyword(0, "FUNCTION") && this.Peek().Kind == TokenKind.LParen)
      return this.ParseLambda();

    // PB 3.6 statement-bodied SUB lambda: SUB(params) statement (in expression position)
    if (this.IsKeyword(0, "SUB") && this.Peek().Kind == TokenKind.LParen)
      return this.ParseSubLambda();

    token = this.Advance();
    // pb36 segmented PEEK[I|L]: PEEK(seg:offset) reads at seg:off for that one access (the program's DEF SEG is unchanged), emitted
    // as a 2-argument [seg, offset] intrinsic call. The ':' is only special inside a PEEK argument.
    if (token.Suffix == TypeSuffix.None && token.Text.ToUpperInvariant() is "PEEK" or "PEEKI" or "PEEKL" && this.Current.Kind == TokenKind.LParen) {
      this.Advance(); // '('
      var first = this.ParseExpression();
      if (this.Current.Kind == TokenKind.Colon) {
        this.Require(LanguageFeature.SegmentedPeekPoke);
        this.Advance();
        var off = this.ParseExpression();
        this.Expect(TokenKind.RParen, "')'");
        return this.ParsePostfix(new CallOrIndexExpr(token.Position, token.Text, token.Suffix, [first, off]));
      }
      this.Expect(TokenKind.RParen, "')'");
      return this.ParsePostfix(new CallOrIndexExpr(token.Position, token.Text, token.Suffix, [first]));
    }
    // pb36 generics: explicit type arguments on a call, Name OF type(args) / Name OF (T1, T2)(args)
    if (token.Suffix == TypeSuffix.None && this.IsKeyword(0, "OF")) {
      var typeArgs = this.TryParseTypeArguments();
      return this.ParsePostfix(new CallOrIndexExpr(token.Position, token.Text, token.Suffix, this.ParseArgumentList(), typeArgs));
    }
    return null;
  }

  private Expression ParseNewExpr() {
    this.Require(LanguageFeature.ObjectInitializer);
    var pos = this.Advance().Position; // NEW
    // NEW { ... } with no type name is an anonymous type - the binder synthesizes a UDT from the fields
    var typeName = this.Current.Kind == TokenKind.Identifier ? this.Advance().Text : "";
    this.Expect(TokenKind.LBrace, "'{'");
    var fields = new List<(string Field, Expression Value)>();
    if (this.Current.Kind != TokenKind.RBrace)
      do {
        this.Expect(TokenKind.Period, "'.' before field name");
        var field = this.Expect(TokenKind.Identifier, "field name").Text;
        this.Expect(TokenKind.Equals, "'='");
        fields.Add((field, this.ParseExpression()));
      } while (this.Match(TokenKind.Comma));
    this.Expect(TokenKind.RBrace, "'}'");
    return new NewExpr(pos, typeName, fields);
  }

  /// <summary>
  /// PB 3.6 inline lambda <c>FUNCTION(params) [AS type] = expr</c>, the <c>=</c> of DEF FN and of an
  /// expression-bodied FUNCTION. The result type and the parameter types may be omitted when the
  /// delegate the lambda is assigned to supplies them (the binder fills them in).
  /// </summary>
  private Expression ParseLambda() {
    this.Require(LanguageFeature.Lambdas);
    var pos = this.Advance().Position; // FUNCTION
    var parameters = this.ParseParameterList();
    var returnType = this.TryMatchKeyword("AS") ? this.ParseTypeName() : null;
    if (this.IsRetiredArrow())
      throw this.Error("'=>' was removed from lambdas in pb36: write FUNCTION(<params>) [AS <type>] = <expression>");
    this.Expect(TokenKind.Equals, "'=' before the lambda's expression");
    return new LambdaExpr(pos, parameters, returnType, this.ParseExpression());
  }

  /// <summary>
  /// PB 3.6 statement-bodied SUB lambda: <c>SUB(params) statement</c> in expression position - the
  /// body is one statement (ending at ':' or end of line). The value is the lifted anonymous SUB's
  /// code pointer.
  /// </summary>
  private Expression ParseSubLambda() {
    this.Require(LanguageFeature.Lambdas);
    var pos = this.Advance().Position; // SUB
    var parameters = this.ParseParameterList();
    if (this.IsRetiredArrow())
      throw this.Error("'=>' was removed from SUB lambdas in pb36: write SUB(<params>) <statement>, with no arrow");
    var body = this.ParseStatement();
    if (body is StatementGroup)
      throw this.Error("an IS payload binding is not allowed in a lambda body statement");
    return new LambdaExpr(pos, parameters, null, new IntegerLiteralExpr(pos, 0, TypeSuffix.None)) { StatementBody = body };
  }

  /// <summary>
  /// True at a <c>=&gt;</c> in a pb36 position only a retired lambda or expression-body arrow could
  /// take. pb36 has no arrow: <c>=&gt;</c> is <c>&gt;=</c>, as in pb35, so these spots get a diagnostic
  /// naming the <c>=</c> form instead of a puzzling comparison error.
  /// </summary>
  private bool IsRetiredArrow()
    => this.Current is { Kind: TokenKind.GreaterEquals, Text: "=>" } && DialectFacts.IsAvailable(LanguageFeature.Lambdas, this._dialect);

  /// <summary>The diagnostic for a retired concise lambda <c>(a, b) =&gt; e</c> / <c>() =&gt; e</c>, naming the keyword-led form.</summary>
  private ParserException RetiredConciseLambda(IReadOnlyList<Expression> parameters) {
    var names = parameters.All(p => p is NameExpr) ? string.Join(", ", parameters.Select(p => ((NameExpr)p).Name)) : "<params>";
    return this.Error($"'({names}) => expression' lambdas were removed in pb36 ('=>' is '>=' again): write FUNCTION({names}) = <expression>");
  }

  /// <summary>PB 3.6 collection literal <c>{ v, lo TO hi, ..arr, ..arr(lo TO hi) }</c>: array initializers, IN sets, spreads.</summary>
  private Expression ParseArrayLiteral() {
    this.Require(LanguageFeature.ArrayInitializer);
    var pos = this.Advance().Position; // '{'
    var elements = new List<CollectionElement>();
    if (this.Current.Kind != TokenKind.RBrace)
      do {
        if (this.Match(TokenKind.DotDot)) { // ..arr / ..arr() spread | ..arr(lo TO hi) slice spread
          var srcName = this.Expect(TokenKind.Identifier, "array name");
          var source = new NameExpr(srcName.Position, srcName.Text, srcName.Suffix);
          if (this.Current.Kind == TokenKind.LParen && this.Peek(1).Kind == TokenKind.RParen) {
            this.Advance(); // '('
            this.Advance(); // ')' - arr() names the whole array, as it does when passed to a procedure
            elements.Add(new SpreadElement(pos, source));
          } else if (this.Current.Kind == TokenKind.LParen) {
            this.Advance(); // '('
            Expression? ParseSliceBound() {
              if (this.IsKeyword(0, "TO") || this.Current.Kind == TokenKind.RParen)
                return null;   // omitted bound = the source's LBOUND/UBOUND
              if (this.Match(TokenKind.Caret))
                return new FromEndExpr(srcName.Position, this.ParseExpression());
              return this.ParseExpression();
            }
            var lo = ParseSliceBound();
            this.ExpectKeyword("TO");
            var hi = ParseSliceBound();
            this.Expect(TokenKind.RParen, "')'");
            elements.Add(new SpreadElement(pos, source) { SliceLo = lo, SliceHi = hi, IsSlice = true });
          } else
            elements.Add(new SpreadElement(pos, source));
          continue;
        }
        var first = this.ParseExpression();
        if (this.Current.Kind == TokenKind.DotDot)
          throw this.Error("a range element is written 'lo TO hi'");   // the terse 'lo..hi' form was dropped for the wordy BASIC spelling
        elements.Add(this.TryMatchKeyword("TO")
          ? new RangeElement(first.Position, first, this.ParseExpression()) // lo TO hi range
          : new ValueElement(first.Position, first));
      } while (this.Match(TokenKind.Comma));
    this.Expect(TokenKind.RBrace, "'}'");
    return new ArrayLiteralExpr(pos, elements);
  }

  /// <summary>
  /// PB 3.6 interpolated string: splits the raw inner text of the <c>$"..."</c> token into
  /// literal runs and <c>{expr[:fmt]}</c> holes (with <c>{{</c>/<c>}}</c> de-escaped in the
  /// literal runs), parsing each hole's expression with the active dialect. The binder
  /// turns the resulting <see cref="InterpolatedStringExpr"/> into a concatenation.
  /// </summary>
  private Expression ParseInterpString() {
    this.Require(LanguageFeature.StringInterpolation);
    var token = this.Advance();
    var raw = token.StringValue!;
    var parts = new List<InterpolationPart>();
    var literal = new System.Text.StringBuilder();

    void FlushLiteral() {
      if (literal.Length == 0)
        return;
      if (literal.Length > Lexer.MaxStringLength)
        throw new ParserException(Lexer.StringTooLongMessage("interpolated string text", literal.Length), token.Position);
      parts.Add(new InterpolationPart(token.Position, literal.ToString(), null, null));
      literal.Clear();
    }

    for (var i = 0; i < raw.Length;) {
      var c = raw[i];
      if (c == '{') {
        if (i + 1 < raw.Length && raw[i + 1] == '{') { // '{{' -> literal '{'
          literal.Append('{');
          i += 2;
          continue;
        }
        FlushLiteral();
        i = this.ParseInterpHole(raw, i + 1, token.Position, parts);
        continue;
      }
      if (c == '}') {
        if (i + 1 < raw.Length && raw[i + 1] == '}') { // '}}' -> literal '}'
          literal.Append('}');
          i += 2;
          continue;
        }
        throw new ParserException("unmatched '}' in interpolated string (use '}}' for a literal brace)", token.Position);
      }
      literal.Append(c);
      ++i;
    }
    FlushLiteral();
    return new InterpolatedStringExpr(token.Position, parts);
  }

  /// <summary>
  /// Scans one <c>{expr[:fmt]}</c> hole starting just past the <c>{</c>; the format is
  /// everything after the first top-level <c>:</c> up to the matching <c>}</c>. Returns the
  /// index just past the closing <c>}</c>.
  /// </summary>
  private int ParseInterpHole(string raw, int start, SourcePosition position, List<InterpolationPart> parts) {
    var depth = 0;
    var colon = -1;
    var i = start;
    for (; i < raw.Length; ++i) {
      var c = raw[i];
      if (c == '"') { // skip a nested string expression literally
        for (++i; i < raw.Length && raw[i] != '"'; ++i) { }
        continue;
      }
      if (c is '(' or '[' or '{')
        ++depth;
      else if (c is ')' or ']')
        --depth;
      else if (c == '}') {
        if (depth == 0)
          break;
        --depth;
      } else if (c == ':' && depth == 0 && colon < 0)
        colon = i;
    }
    if (i >= raw.Length)
      throw new ParserException("unterminated '{' in interpolated string", position);

    var exprText = (colon < 0 ? raw[start..i] : raw[start..colon]).Trim();
    var format = colon < 0 ? null : raw[(colon + 1)..i];
    if (exprText.Length == 0)
      throw new ParserException("empty '{}' hole in interpolated string", position);

    var hole = ParseSubExpression(exprText, position, this._dialect);
    parts.Add(new InterpolationPart(position, null, hole, format));
    return i + 1; // past '}'
  }

  /// <summary>Parses a standalone expression from source text (used for interpolation holes).</summary>
  private static Expression ParseSubExpression(string text, SourcePosition position, Dialect dialect) {
    var tokens = Lexer.Tokenize(text, position.File, dialect).ToList();
    var sub = new Parser(tokens, dialect);
    var expr = sub.ParseExpression();
    if (sub.Current.Kind is not (TokenKind.EndOfLine or TokenKind.EndOfFile))
      throw new ParserException($"unexpected '{sub.Current.Text}' in interpolated expression", position);
    return expr;
  }

  private Expression ParseTernaryIf() {
    this.Require(LanguageFeature.TernaryIf);
    var pos = this.Advance().Position; // IF
    this.Expect(TokenKind.LParen, "'('");
    var condition = this.ParseExpression();
    this.Expect(TokenKind.Comma, "','");
    var whenTrue = this.ParseExpression();
    this.Expect(TokenKind.Comma, "','");
    var whenFalse = this.ParseExpression();
    this.Expect(TokenKind.RParen, "')'");
    return this.ParsePostfix(new IfExpr(pos, condition, whenTrue, whenFalse));
  }

  private Expression ParsePostfix(Expression expr) {
    for (;;) {
      // pb36 null-conditional access: expr?.member / expr?[index] (the '?' lexes as its own token here,
      // the lexer having declined to glue it as a BYTE suffix before '.'/'[').
      if (this.Current.Kind == TokenKind.Question && this.Peek().Kind is TokenKind.Period or TokenKind.LBracket) {
        this.Require(LanguageFeature.NullConditional);
        var qpos = this.Advance().Position; // '?'
        if (this.Match(TokenKind.Period)) {
          var member = this.Expect(TokenKind.Identifier, "member name");
          expr = new NullConditionalExpr(qpos, expr, member.Text, null);
        } else {
          this.Advance(); // '['
          var index = this.ParseExpression();
          this.Expect(TokenKind.RBracket, "']'");
          expr = new NullConditionalExpr(qpos, expr, null, index);
        }
        continue;
      }

      // the retired postfix Outcome propagation 'expr ?' (a glued '?' after a name is a BYTE suffix)
      if (this.Current.Kind == TokenKind.Question) {
        this.Require(LanguageFeature.OutcomePropagation);
        throw this.Error("postfix '?' was removed in pb36: write PROPAGATE(<expression>)");
      }

      if (this.Current.Kind == TokenKind.Period && this.Peek().Kind == TokenKind.Identifier) {
        this.Advance();
        var member = this.Advance();
        expr = new MemberExpr(member.Position, expr, member.Text, member.Suffix);
        continue;
      }

      // rec.@field: what a pointer field points at; PBC takes no [i] here (Error 415)
      if (this.Current.Kind == TokenKind.Period && this.Peek().Kind == TokenKind.At) {
        this.Require(LanguageFeature.Pointers);
        this.Advance();
        var at = this.Advance().Position;
        var member = this.Expect(TokenKind.Identifier, "pointer field");
        expr = new PtrDerefExpr(at, new MemberExpr(member.Position, expr, member.Text, member.Suffix), null);
        continue;
      }

      // array UDT fields: ctx.NamedTimers(i)
      if (this.Current.Kind == TokenKind.LParen && expr is MemberExpr) {
        expr = new IndexExpr(this.Current.Position, expr, this.ParseArgumentList());
        continue;
      }

      return expr;
    }
  }

  /// <summary>Parses a parenthesized argument list including both parens; may be empty.</summary>
  private List<Expression> ParseArgumentList() {
    this.Expect(TokenKind.LParen, "'('");
    var arguments = new List<Expression>();
    if (this.Match(TokenKind.RParen))
      return arguments;

    do
      arguments.Add(this.ParseArgument());
    while (this.Match(TokenKind.Comma));
    this.Expect(TokenKind.RParen, "')'");
    return arguments;
  }

  /// <summary>
  /// One call argument; <c>BYVAL expr</c> overrides the default by-reference passing,
  /// <c>ANY set$</c> flags a match-any character set (INSTR/EXTRACT$/...).
  /// </summary>
  private Expression ParseArgument() {
    if (this.ParseSpecialArgument() is { } special)
      return special;
    var parenEnd = this._pos;
    var parenthesized = this.Current.Kind == TokenKind.LParen && this.TrySkipBalancedParens(ref parenEnd);
    return this.FinishArgument(this.ParseExpression(), parenthesized, parenEnd);
  }

  /// <summary>A from-end index, a slice, a named, BYVAL or ANY argument; null for an ordinary one.</summary>
  private Expression? ParseSpecialArgument() {
    // from-end array index (PB 3.6): arr(^n) - the binder validates it is an index;
    // followed by TO it opens a slice instead: a(^3 TO), a(^5 TO ^2)
    if (this.Current.Kind == TokenKind.Caret) {
      this.Require(LanguageFeature.FromEndIndex);
      var pos = this.Advance().Position; // '^'
      var fromEnd = new FromEndExpr(pos, this.ParseExpression());
      if (this.IsKeyword(0, "IS") || !this.IsKeyword(0, "TO"))
        return fromEnd;
      this.Require(LanguageFeature.ArraySlices);
      this.Advance(); // TO
      return new RangeArgExpr(pos, fromEnd, this.ParseSliceUpperBound());
    }
    // slice with omitted lower bound: a(TO hi)
    if (this.IsKeyword(0, "TO")) {
      this.Require(LanguageFeature.ArraySlices);
      var pos = this.Advance().Position;
      return new RangeArgExpr(pos, null, this.ParseSliceUpperBound());
    }
    // named argument (PB 3.6): name := value
    if (this.Current.Kind == TokenKind.Identifier && this.Peek().Kind == TokenKind.Colon && this.Peek(2).Kind == TokenKind.Equals) {
      this.Require(LanguageFeature.NamedArguments);
      var nameToken = this.Advance(); // name
      this.Advance(); // ':'
      this.Advance(); // '='
      return new NamedArgExpr(nameToken.Position, nameToken.Text, this.ParseExpression());
    }
    if (this.IsKeyword(0, "BYVAL")) {
      this.Require(LanguageFeature.ByValArgument);
      var pos = this.Advance().Position;
      return new ByValArgExpr(pos, this.ParseExpression());
    }
    if (this.IsKeyword(0, "ANY") && !this.IsStatementEnd() && this.Peek().Kind is not (TokenKind.Comma or TokenKind.RParen)) {
      var pos = this.Advance().Position;
      return new AnyMatchExpr(pos, this.ParseExpression());
    }
    return null;
  }

  /// <summary>
  /// An ordinary argument after its expression: a slice when TO follows, a value when the whole
  /// argument was one parenthesised variable (<paramref name="parenthesized"/> up to <paramref name="parenEnd"/>).
  /// </summary>
  private Expression FinishArgument(Expression argument, bool parenthesized, int parenEnd) {
    // pb36 slice: a(lo TO hi) / a(lo TO) - the binder validates the context
    if (this.IsKeyword(0, "TO")) {
      this.Require(LanguageFeature.ArraySlices);
      this.Advance();
      return new RangeArgExpr(argument.Position, argument, this.ParseSliceUpperBound());
    }
    // (X!) as a whole argument is a value, not the variable: keep the parentheses the inner parse drops
    return parenthesized && parenEnd == this._pos && argument is NameExpr or CallOrIndexExpr or MemberExpr or PtrDerefExpr
      ? new ParenArgExpr(argument.Position, argument)
      : argument;
  }

  /// <summary>A slice's upper bound: omitted (UBOUND), a from-end ^n, or an expression.</summary>
  private Expression? ParseSliceUpperBound() {
    if (this.Current.Kind is TokenKind.RParen or TokenKind.Comma)
      return null;
    if (this.Current.Kind == TokenKind.Caret) {
      var pos = this.Advance().Position;
      return new FromEndExpr(pos, this.ParseExpression());
    }
    return this.ParseExpression();
  }

  /// <summary>Parses an assignable expression: name, array element, member chain, indexed member or pointer target.</summary>
  private Expression ParseLValue() {
    if (this.Current.Kind == TokenKind.At)
      return this.ParsePtrDeref();
    if (this.Current.Kind == TokenKind.Period && this.Peek().Kind == TokenKind.Identifier && this._withSubjects.Count > 0)
      return this.ParseImplicitWithMember(); // PB 3.6 WITH: .member = value
    if (this.Current.Kind != TokenKind.Identifier)
      throw this.Error($"expected variable, found '{this.Current.Text}'");
    return this.ParseNameExpression();
  }

  /// <summary>Parses a graphics coordinate pair <c>(x, y)</c>.</summary>
  private (Expression X, Expression Y) ParsePoint() {
    this.Expect(TokenKind.LParen, "'('");
    var x = this.ParseExpression();
    this.Expect(TokenKind.Comma, "','");
    var y = this.ParseExpression();
    this.Expect(TokenKind.RParen, "')'");
    return (x, y);
  }

  #region lookahead

  /// <summary>True when the current identifier starts an assignment: name {(args) | .member}* '='.</summary>
  /// <summary>
  /// True when the statement is a tuple destructuring <c>a, b = expr</c>: a comma-separated list of two
  /// or more lvalues (each an identifier with optional <c>()</c> index and <c>.member</c> chains) followed
  /// by <c>=</c> (pb36). Precise, so a command like <c>PRINT #1, 1 = 1</c> is not mistaken for one.
  /// </summary>
  private bool IsDestructuringAhead() {
    var i = this._pos;
    var lvalues = 0;
    for (;;) {
      if (this.TokenAt(i).Kind != TokenKind.Identifier)
        return false;                              // each target starts with a name
      ++i;
      for (;;) {                                    // optional (index) and .member chains
        var k = this.TokenAt(i).Kind;
        if (k == TokenKind.LParen) {
          if (!this.TrySkipBalancedParens(ref i))
            return false;
        } else if (k == TokenKind.Period && this.TokenAt(i + 1).Kind == TokenKind.Identifier) {
          i += 2;
        } else {
          break;
        }
      }
      ++lvalues;
      switch (this.TokenAt(i).Kind) {
        case TokenKind.Comma: ++i; continue;        // another target
        case TokenKind.Equals: return lvalues >= 2; // need at least two targets to be a destructuring
        default: return false;
      }
    }
  }

  private bool IsAssignmentAhead() {
    var i = this._pos + 1;
    for (;;) {
      var kind = this.TokenAt(i).Kind;
      if (kind == TokenKind.LParen) {
        if (!this.TrySkipBalancedParens(ref i))
          return false;
        continue;
      }
      if (kind == TokenKind.Period && this.TokenAt(i + 1).Kind == TokenKind.Identifier) {
        i += 2;
        continue;
      }
      if (kind == TokenKind.Period && this.TokenAt(i + 1).Kind == TokenKind.At && this.TokenAt(i + 2).Kind == TokenKind.Identifier) {
        i += 3;                                      // rec.@field
        continue;
      }
      // plain '=' assignment, or a compound 'OP=' (PB 3.6: += -= *= /= \= ^= &=)
      return kind == TokenKind.Equals
        || (CompoundOp(kind) != null && this.TokenAt(i + 1).Kind == TokenKind.Equals);
    }
  }

  /// <summary>True when the current <c>(</c> opens a coordinate pair (top-level comma inside).</summary>
  private bool IsPointAhead() {
    if (this.Current.Kind != TokenKind.LParen)
      return false;

    var i = this._pos;
    var depth = 0;
    do {
      var kind = this.TokenAt(i).Kind;
      if (kind == TokenKind.LParen)
        ++depth;
      else if (kind == TokenKind.RParen)
        --depth;
      else if (kind == TokenKind.Comma && depth == 1)
        return true;
      else if (kind is TokenKind.EndOfLine or TokenKind.EndOfFile)
        return false;
      ++i;
    } while (depth > 0);

    return false;
  }

  /// <summary>True when the current <c>(</c> closes exactly at the end of the statement (whole-call parens).</summary>
  private bool ParenthesesEndStatement() {
    var i = this._pos;
    if (!this.TrySkipBalancedParens(ref i))
      return false;

    var next = this.TokenAt(i);
    return next.Kind is TokenKind.EndOfLine or TokenKind.Colon or TokenKind.EndOfFile
      || next is { Kind: TokenKind.Identifier, Suffix: TypeSuffix.None } && next.Text.Equals("ELSE", StringComparison.OrdinalIgnoreCase);
  }

  private bool TrySkipBalancedParens(ref int index) {
    var depth = 0;
    do {
      var kind = this.TokenAt(index).Kind;
      if (kind == TokenKind.LParen)
        ++depth;
      else if (kind == TokenKind.RParen)
        --depth;
      else if (kind is TokenKind.EndOfLine or TokenKind.EndOfFile)
        return false;
      ++index;
    } while (depth > 0);

    return true;
  }

  #endregion
}
