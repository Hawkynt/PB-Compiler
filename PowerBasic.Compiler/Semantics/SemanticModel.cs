using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Semantics;

/// <summary>
/// Result of binding a compilation unit: every name resolved to a symbol, every
/// expression typed, all declarations collected. Codegen consumes this together
/// with the original AST (side-table design - nodes are keyed by reference).
/// </summary>
public sealed class SemanticModel {

  public required string FileName { get; init; }

  /// <summary>Dialect the unit was bound under; code generation gates quirk emulation on it.</summary>
  public Dialect Dialect { get; set; } = Dialect.Pb35;

  /// <summary>
  /// <c>$COMPAT &lt;dialect&gt;</c> override: the dialect whose runtime behavior to replicate
  /// (numeric PRINT formatting and float-to-integer rounding), independent of the compile
  /// <see cref="Dialect"/>. Set by the back-emitter so a transpiled-to-pb35 program still prints
  /// floats and rounds the way its source dialect did. Null = behave like <see cref="Dialect"/>.
  /// </summary>
  public Dialect? CompatDialect { get; set; }

  /// <summary>The dialect that governs runtime quirk emulation: the <c>$COMPAT</c> override when set, else the compile dialect.</summary>
  public Dialect EffectiveDialect => this.CompatDialect ?? this.Dialect;

  /// <summary>Effective <c>OPTION BASE</c> at each source array declaration/REDIM, captured in source order.</summary>
  public Dictionary<VariableDecl, int> ArrayOptionBases { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>Returns the implicit lower bound in effect at <paramref name="declaration"/> (zero when none was specified).</summary>
  public int OptionBaseOf(VariableDecl declaration)
    => this.ArrayOptionBases.TryGetValue(declaration, out var optionBase) ? optionBase : 0;

  /// <summary>Returns array bounds with an omitted lower bound materialized from the declaration's <c>OPTION BASE</c>.</summary>
  public IReadOnlyList<(Expression? Lower, Expression Upper)> ArrayBoundsOf(VariableDecl declaration) {
    if (declaration.ArrayBounds is not { } bounds || this.OptionBaseOf(declaration) == 0)
      return declaration.ArrayBounds ?? [];
    return [.. bounds.Select(bound => (bound.Lower ?? new IntegerLiteralExpr(declaration.Position, 1, TypeSuffix.None), bound.Upper))];
  }

  /// <summary>Folded named constants (%equates).</summary>
  public Dictionary<string, ConstantValue> Equates { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>PB 3.6 ENUM members: bare name -> integer value (their own namespace, variable reads win).</summary>
  public Dictionary<string, long> EnumMembers { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>PB 3.6 ENUM members: bare name -> the enum's underlying integer type.</summary>
  public Dictionary<string, PbType> EnumMemberTypes { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>PB 3.6 ENUM names -> the integer type they alias (so DIM c AS Color works).</summary>
  public Dictionary<string, PbType> EnumTypes { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Expression nodes the binder resolved to a compile-time integer (an ENUM member reference); codegen emits the literal.</summary>
  public Dictionary<Expression, long> ResolvedConstants { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>TYPE/UNION definitions with resolved layout.</summary>
  public Dictionary<string, UdtType> Udts { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Source-declared plain numeric TYPEs without an explicit layout contract.</summary>
  internal HashSet<string> CompactableRecordTypes { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>pb36 type aliases (<c>TYPE Name AS type</c>): alias name → aliased surface type. The binder resolves them away; the back-emitter substitutes the target wherever a surface type name is printed.</summary>
  public Dictionary<string, TypeName> TypeAliases { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>pb36 $RESOURCE: embedded file bytes per resource array symbol; codegen emits them as the array's initialized data.</summary>
  public Dictionary<VariableSymbol, byte[]> ResourceData { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>R1 $OPTION VIDEO: console PRINT writes glyphs straight into B800 text memory (fast path in the runtime); explicit opt-in - direct video ignores DOS handle redirection, like genuine PB screen writes.</summary>
  public bool FastVideo { get; set; }

  /// <summary>
  /// The <c>$ERROR</c> trap state before the first metastatement: what PBC.EXE's <c>-EB</c>, <c>-EN</c>,
  /// <c>-EO</c> and <c>-ES</c> switches preset. A <c>$ERROR ... ON|OFF</c> in the source overrides it.
  /// </summary>
  public RuntimeChecks DefaultRuntimeChecks { get; set; }

  /// <summary>
  /// PB36 <c>$OPTION ASCII</c>: the program promises that every string byte remains in the 7-bit
  /// ASCII repertoire. This is a compile-time contract, not a run-time validator; the IR may select
  /// ASCII-only implementations whose correctness relies on the promise.
  /// </summary>
  public bool AsciiOnly => this.MetaStatements.Any(meta =>
    meta.Command.Equals("OPTION", StringComparison.OrdinalIgnoreCase)
    && meta.Arguments is [{ } option, ..]
    && option.Text.Equals("ASCII", StringComparison.OrdinalIgnoreCase));

  /// <summary>
  /// PB36 $OPTION VRAMPACK ON|OFF: only controls widening of certified VGA
  /// pixel stores. Generic optimization and RAM packing remain independent.
  /// The last directive in the compilation unit wins.
  /// </summary>
  public bool PackVideoStores {
    get {
      var option = this.MetaStatements.LastOrDefault(meta =>
        meta.Command.Equals("OPTION", StringComparison.OrdinalIgnoreCase)
        && meta.Arguments is [{ } name, { } state]
        && name.Text.Equals("VRAMPACK", StringComparison.OrdinalIgnoreCase));
      return option is null
        || !option.Arguments[1].Text.Equals("OFF", StringComparison.OrdinalIgnoreCase);
    }
  }

  /// <summary>pb36 nullable types (<c>T?</c>): maps a synthesized nullable UDT's name to its underlying value type. A UDT in this set carries a <c>Value</c> field and a <c>HasValue</c> presence flag.</summary>
  public Dictionary<string, PbType> NullableUnderlying { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>True for <c>STRING?</c>, whose value and flag are variables of their own (<see cref="StringNullablePartName"/>).</summary>
  public bool IsStringNullable(PbType? type)
    => type is UdtType u && this.NullableUnderlying.TryGetValue(u.Name, out var value) && value is StringType;

  /// <summary>The name of the variable holding the value or the presence flag of a <c>STRING?</c>.</summary>
  public static string StringNullablePartName(string nullable, bool flag) => (flag ? "$has." : "$val.") + nullable;

  public static bool IsStringNullablePart(string name)
    => name.StartsWith("$has.", StringComparison.Ordinal) || name.StartsWith("$val.", StringComparison.Ordinal);

  /// <summary>Payload types of the compiler-synthesized Outcome UDTs.</summary>
  public Dictionary<string, PbType> OutcomeUnderlying { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Bound materialization and early-return guard, evaluated at the propagation expression's use site.</summary>
  public Dictionary<OutcomePropagationExpr, (Statement Materialize, Expression Error, AssignStmt SetError, Expression Value)> OutcomePropagations { get; }
    = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// First (primary) SUB/FUNCTION of each name - kept for "does a proc named X exist /
  /// is it a function" lookups. With PB 3.6 overloading a name may have several
  /// definitions; <see cref="Overloads"/> holds them all and <see cref="ProcedureList"/>
  /// is the flat emission/analysis order.
  /// </summary>
  public Dictionary<string, ProcedureSymbol> Procedures { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Every defined/DECLAREd procedure in source order, including all overloads (the iteration set for binding and codegen).</summary>
  public List<ProcedureSymbol> ProcedureList { get; } = [];

  /// <summary>All overloads of each name (PB 3.6); a non-overloaded name maps to a single-element list.</summary>
  public Dictionary<string, List<ProcedureSymbol>> Overloads { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Module-level variables (globals, shared, statics of main).</summary>
  public Dictionary<string, VariableSymbol> ModuleVariables { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Module-level executable statements (main program), declarations filtered out.</summary>
  public List<Statement> MainBody { get; } = [];

  /// <summary>Resolved type of every bound expression node.</summary>
  public Dictionary<Expression, PbType> ExpressionTypes { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>The type-name first arguments of pb36 <c>CVBITS(type, s$)</c>: a type, not a value, so nothing evaluates them.</summary>
  public HashSet<Expression> BitTypeArguments { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>Variable symbol behind every name/index/member expression that refers to storage.</summary>
  public Dictionary<Expression, VariableSymbol> VariableBindings { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>Array symbol behind every REDIM'd variable declaration (the REDIM target has no expression node).</summary>
  public Dictionary<VariableDecl, VariableSymbol> RedimBindings { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// PB 3.6 DIM-initializer lowering: the bound assignment(s) a DIM-with-initializer
  /// produces, in variable order. After binding, a splice pass inserts these right
  /// after their DIM so codegen and every optimizer pass see a real write.
  /// </summary>
  public Dictionary<DimStmt, List<AssignStmt>> DimInitializers { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>PB 3.6 named arguments: a call site's arguments reordered to positional order (defaults filled); codegen and IPCP use this when present.</summary>
  public Dictionary<object, IReadOnlyList<Expression>> ReorderedArguments { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>PB 3.6 from-end index (<c>arr(^n)</c>): the FromEndExpr node mapped to its bound rewrite <c>UBOUND(arr) - n + 1</c>, which codegen emits in its place.</summary>
  public Dictionary<Expression, Expression> RewrittenIndex { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// pb36 nullable auto-unwrap: each synthesized <c>x.Value</c> read (a nullable in arithmetic, a
  /// comparison, or assigned to a plain variable) mapped to its bound <c>x.HasValue</c> test. Codegen
  /// raises error 5 (illegal function call) when the test fails, so an empty nullable is never read
  /// as a silent 0 or "". An explicit <c>x.Value</c> written in the source is not in this table.
  /// </summary>
  public Dictionary<Expression, Expression> NullableUnwrapChecks { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>PB 3.6 interpolated string (<c>$"..."</c>): the InterpolatedStringExpr node mapped to the bound concatenation it desugars to, which codegen emits in its place.</summary>
  public Dictionary<Expression, Expression> Desugared { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>PB 3.6 statement-level desugar (member-call statement, property-set assignment): the surface statement mapped to the bound statement codegen emits in its place.</summary>
  public Dictionary<Statement, Statement> DesugaredStatements { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>PB 3.6 inline lambdas: each LambdaExpr mapped to the anonymous proc it was lifted to; codegen emits the lambda value as that proc's code pointer.</summary>
  public Dictionary<Expression, ProcedureSymbol> LambdaProcs { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// PB 3.6 lifted lambda mapped to the procedure it was WRITTEN INSIDE - null for one written in the
  /// module body. A capturing lambda reads that procedure's locals through its environment pointer,
  /// so the two have to agree about where those locals are; the binder knows the pairing while it is
  /// lifting and nothing downstream could recover it, because the lifted procedure is top-level by
  /// then and its captures name symbols without saying whose they are.
  /// </summary>
  public Dictionary<ProcedureSymbol, ProcedureSymbol?> LambdaEnclosing { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>PB 3.6 typed procedure-pointer calls: a call through a FUNCTION/SUB-pointer variable, mapped to its signature (codegen coerces args to it and calls through the pointer).</summary>
  public Dictionary<Expression, ProcPtrType> ProcPtrCalls { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// PB 3.6 first-class invocation of a delegate variable in STATEMENT position (<c>x 15</c>,
  /// <c>CALL x(15)</c>): the CallStmt mapped to a synthesized, fully-bound call expression (which is
  /// in <see cref="ProcPtrCalls"/>); codegen emits it through the typed pointer-call path and
  /// discards any result.
  /// </summary>
  public Dictionary<Statement, CallOrIndexExpr> ProcPtrStatementCalls { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>Procedure symbol behind every user call site (CallStmt / CallOrIndexExpr).</summary>
  public Dictionary<object, ProcedureSymbol> CallBindings { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>Intrinsic behind every built-in call site.</summary>
  public Dictionary<Expression, IntrinsicInfo> IntrinsicBindings { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>Label name behind CODEPTR/CODEPTR32 arguments that reference a label instead of a procedure.</summary>
  public Dictionary<Expression, string> LabelBindings { get; } = new(ReferenceEqualityComparer.Instance);

  /// <summary>Labels defined in module-level code and per procedure (scope key: "" = main).</summary>
  public Dictionary<string, HashSet<string>> Labels { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Metastatements seen ($CPU, $STACK, $COMPILE, $LINK, ...) in source order.</summary>
  public List<MetaStmt> MetaStatements { get; } = [];

  public List<Diagnostic> Errors { get; } = [];
  public List<Diagnostic> Warnings { get; } = [];

  public bool Success => this.Errors.Count == 0;

  public PbType TypeOf(Expression e) => this.ExpressionTypes.TryGetValue(e, out var t) ? t : PbType.Integer;
}
