using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Semantics;

/// <summary>
/// Binds a parsed compilation unit: resolves every name to a symbol, types every
/// expression, lays out UDTs, folds equates, classifies call-or-index expressions
/// and validates labels. Errors are collected, not thrown (the driver decides).
/// </summary>
public sealed partial class Binder {

  private readonly SemanticModel _model;
  private CompilationUnit _unit;
  private readonly Dialect _dialect;

  /// <summary>
  /// The dialect that governs runtime-observable numeric SEMANTICS (integer-arithmetic width and
  /// promotion, VAL radix wrapping): the <c>$COMPAT</c> override when set, else the compile dialect.
  /// Distinct from <see cref="_dialect"/>, which keeps gating syntax/feature availability - a
  /// transpiled-to-pb35 program is written in pb35 syntax but must compute like its source dialect.
  /// </summary>
  private Dialect EffectiveDialect => this._model.CompatDialect ?? this._dialect;
  private readonly Dictionary<char, PbType> _defaultTypes = [];
  private readonly HashSet<string> _redimmedArrays = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>pb36 generators (FUNCTION with YIELD): names whose call constructs an enumerator instance rather than calling a procedure.</summary>
  private readonly HashSet<string> _generatorNames = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Each generator's parameter names (in order), so a construction call seeds the enumerator's captured-parameter fields.</summary>
  private readonly Dictionary<string, IReadOnlyList<string>> _generatorParams = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Inside a generator, a FOR EACH over another generator that itself contains a YIELD: the enumerator field ($fe&lt;n&gt;) in THIS that holds the inner iterator (so its state persists across the outer YIELDs), and the inner generator's name. Keyed by AST node identity, populated before MoveNext lowering.</summary>
  private readonly Dictionary<ForEachStmt, (string Field, CallOrIndexExpr Call)> _foreachEnumField = new(ReferenceEqualityComparer.Instance);

  /// <summary>pb36 TYPEs with a constructor (a member SUB named like the TYPE): <c>p = Type(args)</c> calls it with the target as the BYREF THIS, after zeroing the instance.</summary>
  private readonly HashSet<string> _typeConstructors = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>pb36 READONLY TYPEs: their fields may be written only inside the type's own constructor.</summary>
  private readonly HashSet<string> _readonlyTypes = new(StringComparer.OrdinalIgnoreCase);
  // pb36 type aliases (TYPE Name AS type): resolved lazily by ResolveTypeName; the stack detects cycles
  private readonly Dictionary<string, TypeName> _typeAliases = new(StringComparer.OrdinalIgnoreCase);
  private int _sliceCounter;
  private readonly HashSet<string> _aliasResolutionStack = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>pb36 bit-fields: "Udt.field" (case-insensitive) -> the hidden container it lives in, its bit offset, width and container size in bits. Member access desugars to shift/mask on the container.</summary>
  private readonly Dictionary<string, (string Storage, int Offset, int Width, int ContainerBits)> _bitFields = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>pb36 generic procedures: name -> the template declaration (SUB/FUNCTION ... OF T). A call infers the type arguments and instantiates a concrete procedure named with the mangle.</summary>
  private readonly Dictionary<string, Statement> _genericProcs = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>pb36 events: name -> the backing handler-array/count module-variable names and the delegate's parameters (types + BYVAL flags, used to pass the arguments of a raising call correctly). <c>+=</c>/<c>-=</c> and the raising call <c>name(args)</c> desugar against these.</summary>
  private readonly Dictionary<string, (string Array, string Count, IReadOnlyList<VariableSymbol> Params)> _events = new(StringComparer.OrdinalIgnoreCase);
  /// <summary>Fixed handler capacity per event (a resizable list is a later increment).</summary>
  private const int EventCapacity = 32;
  private int _eventTemp;
  /// <summary>pb36 generic procedure instantiations already created (mangled name -> symbol), to instantiate each once.</summary>
  private readonly Dictionary<string, ProcedureSymbol> _genericProcInstances = new(StringComparer.OrdinalIgnoreCase);
  /// <summary>pb36 generic procedure instances whose bodies still need binding (drained after the main body-binding pass, so adding them never mutates the loop being iterated).</summary>
  private readonly Queue<ProcedureSymbol> _genericBindQueue = new();
  /// <summary>Generic-procedure instance symbols (bound only via the drain, skipped by the main proc-body loop).</summary>
  private readonly HashSet<ProcedureSymbol> _genericInstanceProcs = new(ReferenceEqualityComparer.Instance);
  private ConstantFolder _folder;
  private bool _dynamicMode;
  /// <summary>The code segment the next procedure goes to: the module-level <c>$SEGMENT</c>s seen so far (#891).</summary>
  private int _codeSegment;
  private bool _optionSigned;
  private bool _checkedArithmetic;
  private bool _warnedAsm30;
  private int _optionBase;

  // PB 3.6 nested procedures: outer proc -> (nested name -> lifted top-level proc)
  private readonly Dictionary<ProcedureSymbol, Dictionary<string, ProcedureSymbol>> _nestedProcs = new(ReferenceEqualityComparer.Instance);
  // lifted nested proc -> the outer proc it is nested in, and its body to bind later
  private readonly List<(ProcedureSymbol Lifted, ProcedureSymbol Outer, bool IsFunction)> _nestedToBind = [];
  // lifted nested proc -> the outer locals it captures (in BYREF-param order)
  private readonly Dictionary<ProcedureSymbol, List<VariableSymbol>> _nestedCaptures = new(ReferenceEqualityComparer.Instance);
  // lifted nested proc -> the call sites (CallStmt / CallOrIndexExpr) to append capture args to
  private readonly Dictionary<ProcedureSymbol, List<(object Call, IReadOnlyList<Expression> Args)>> _nestedCallSites = new(ReferenceEqualityComparer.Instance);
  // lifted nested proc -> its original (unmangled) name, for the function-result variable alias
  private readonly Dictionary<ProcedureSymbol, string> _nestedOriginalName = new(ReferenceEqualityComparer.Instance);
  // PB 3.6 inline lambdas lifted to anonymous procs, to bind (capture-checked) after the main bodies
  private readonly List<(ProcedureSymbol Lifted, ProcedureSymbol? Enclosing, SourcePosition Position)> _pendingLambdas = [];
  private int _lambdaCounter;
  // PB 3.6: the delegate type an expression is being bound against (assignment/DIM target), so a lambda can infer omitted parameter and result types from it
  private ProcPtrType? _expectedSignature;

  private Binder(CompilationUnit unit, Dialect dialect) {
    this._unit = unit;
    this._dialect = dialect;
    this._model = new() { FileName = unit.FileName, Dialect = dialect };
    // pb36 equates are exact integers of any width (a sum past QUAD becomes a wide constant)
    this._folder = new(this._model.Equates, this._model.EnumMembers, this.FoldDesugared,
      exactIntegers: DialectFacts.IsAvailable(LanguageFeature.WideIntegers, dialect));
  }

  public static SemanticModel Bind(CompilationUnit unit, Dialect dialect = Dialect.Pb35) {
    var binder = new Binder(unit, dialect);
    binder.ExpandGenerics();
    binder.SeedInternalVariables();
    binder.CollectRedims(binder._unit.Statements);
    binder.CaptureArrayOptionBases();
    binder.ScanModule();
    binder.BindAllBodies();
    binder.ValidateArenaReferences();
    binder.SpliceDimInitializers();
    return binder._model;
  }

  /// <summary>
  /// PB 3.6: inserts each DIM-initializer's lowered assignment(s) right after its
  /// DIM in the executable stream (main body and every procedure body, recursing
  /// nested blocks). Codegen and the optimizer passes then see a normal
  /// declaration-then-assignment pair - no hidden writes.
  /// </summary>
  private void SpliceDimInitializers() {
    if (this._model.DimInitializers.Count == 0 && this._model.DesugaredStatements.Count == 0)
      return;

    var spliced = this.SpliceBody(this._model.MainBody);
    this._model.MainBody.Clear();
    this._model.MainBody.AddRange(spliced);

    foreach (var proc in this._model.ProcedureList.Where(p => !p.IsExternal))
      proc.Body = this.SpliceBody(proc.Body!);
  }

  private List<Statement> SpliceBody(IReadOnlyList<Statement> statements) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => this.SpliceBody(statements));
    var result = new List<Statement>(statements.Count);
    foreach (var statement in statements) {
      // pb36: a statement-level desugar (member call/property set, generator construct, FOR EACH)
      // is spliced into the real AST here so every analysis (reachability, dead-globals, ...) sees
      // the lowered form, not the opaque surface statement
      if (this._model.DesugaredStatements.TryGetValue(statement, out var desugared)) {
        result.AddRange(this.SpliceBody([desugared]));
        continue;
      }
      // a synthesized statement group flattens inline - codegen and the back-emitter see plain statements
      if (statement is GroupStmt group) {
        result.AddRange(this.SpliceBody(group.Body));
        continue;
      }
      var rewritten = RewriteChildBlocks(statement, b => this.SpliceBody(b));
      result.Add(rewritten);
      if (statement is DimStmt dim && this._model.DimInitializers.TryGetValue(dim, out var inits))
        result.AddRange(this.SpliceBody(inits));
    }
    return result;
  }

  /// <summary>
  /// Rebuilds a block-bearing statement with each child block replaced by
  /// <paramref name="map"/>(block); non-block statements are returned unchanged.
  /// The mirror of <see cref="ChildBlocks"/> for rewriting.
  /// </summary>
  private static Statement RewriteChildBlocks(Statement s, Func<IReadOnlyList<Statement>, List<Statement>> map) => s switch {
    IfStmt i => i with {
      Then = map(i.Then),
      ElseIfs = [.. i.ElseIfs.Select(e => (e.Condition, (IReadOnlyList<Statement>)map(e.Body)))],
      Else = i.Else == null ? null : map(i.Else),
    },
    SelectStmt sel => sel with {
      Arms = [.. sel.Arms.Select(a => a with { Body = map(a.Body) })],
    },
    ForStmt f => f with { Body = map(f.Body) },
    DoLoopStmt d => d with { Body = map(d.Body) },
    ArenaStmt a => a with { Body = map(a.Body) },
    TryStmt t => t with {
      Body = map(t.Body),
      Catch = t.Catch == null ? null : map(t.Catch),
      Finally = t.Finally == null ? null : map(t.Finally),
    },
    _ => s,
  };

  /// <summary>
  /// PB internal variables (pbvScrnCols, pbvScrnRows, pbvDefSeg, ...) resolve
  /// like SHARED module variables; codegen maps them onto runtime data cells.
  /// </summary>
  private void SeedInternalVariables() {
    foreach (var (name, info) in Runtime.DosRuntime.InternalVariables)
      this._model.ModuleVariables[name] = new(name, info.Size == 1 ? PbType.Byte : PbType.Word, VariableStorage.Global) { IsShared = true };
  }

  /// <summary>Adds a dialect-gate error when <paramref name="feature"/> is unavailable; true when usable.</summary>
  private bool Require(LanguageFeature feature, SourcePosition position) {
    if (DialectFacts.IsAvailable(feature, this._dialect))
      return true;
    this.Error(position, DialectFacts.RequirementMessage(feature, this._dialect));
    return false;
  }

  /// <summary>
  /// PB treats every array that appears in a REDIM anywhere as $DYNAMIC, even when
  /// its DIM has constant bounds - collect those names before declaring anything.
  /// </summary>
  private void CollectRedims(IReadOnlyList<Statement> statements) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.CollectRedims(statements));
      return;
    }
    foreach (var statement in statements)
      switch (statement) {
        case RedimStmt redim:
          foreach (var v in redim.Variables)
            this._redimmedArrays.Add(VariableKey(v.Name, v.Suffix, isArray: true));
          break;
        case SubDecl s:
          this.CollectRedims(s.Body);
          break;
        case FunctionDecl f:
          this.CollectRedims(f.Body);
          break;
        default:
          foreach (var block in ChildBlocks(statement))
            this.CollectRedims(block);
          break;
      }
  }

  /// <summary>pb36 generics: each monomorphized TYPE instance mapped to its (template name, concrete type arguments), for inferring a generic procedure's type parameters from a generic-typed argument (s AS Stack OF T).</summary>
  private IReadOnlyDictionary<string, (string Template, IReadOnlyList<TypeName> Args)> _instanceArgs = new Dictionary<string, (string, IReadOnlyList<TypeName>)>();

  private readonly Dictionary<string, TypeDecl> _genericTypeTemplates = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>pb36 generics: vivify every generic instantiation into a concrete TYPE before binding, so the binder only ever sees concrete types (see <see cref="Monomorphizer"/>).</summary>
  private void ExpandGenerics() {
    foreach (var template in this._unit.Statements.OfType<TypeDecl>().Where(t => t.TypeParameters.Count > 0))
      this._genericTypeTemplates[template.Name] = template;
    var (statements, any, instances) = Monomorphizer.Expand(this._unit, this.Error);
    this._instanceArgs = instances;
    if (any)
      this._unit = this._unit with { Statements = statements };
  }

  private void Error(SourcePosition position, string message) => this._model.Errors.Add(new(position, message));
  private void Warn(SourcePosition position, string message) => this._model.Warnings.Add(new(position, message));

  /// <summary>
  /// Commands this runtime parses and binds in full and then emits nothing for.
  ///
  /// They are not errors: the genuine compiler accepts every one of them, and refusing them would
  /// turn programs that compile today into programs that do not - the sibling graphics corpus alone
  /// uses PALETTE and WIDTH. But accepting them in silence is its own bug, because the program then
  /// runs with its colours, screen width and viewport quietly not applied and nothing anywhere says
  /// so. A warning is the honest middle: no bytes change, nothing is rejected, and the gap is on the
  /// record at the point it matters.
  ///
  /// Strike a name from here when it gains a code generator - the test over this set insists on it.
  /// </summary>
  public static readonly IReadOnlySet<string> CommandsWithNoEffect = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
    "WIDTH", "KEY", "VIEW", "VIEW TEXT", "VIEW PRINT", "VIEW SCREEN",
    "WINDOW", "PALETTE", "PALETTE USING", "PLAY",
  };

  /// <summary>
  /// Checks a constant PLAY or DRAW string against its macro grammar.
  ///
  /// Both languages are otherwise read byte by byte at run time, where a typo is a runtime error at
  /// best. PLAY is the worse of the two today: it binds, warns that it does nothing, and compiles,
  /// so a malformed tune reaches the executable with nothing said about it at all. When the string
  /// is a constant the grammar is knowable here, and there is no reason to wait for a run that will
  /// not happen.
  ///
  /// A computed string is left alone - there is nothing to check - and so is one the folder cannot
  /// reduce whole. It is a warning rather than an error because the genuine compiler accepts these
  /// strings and finds out later, and refusing a program it takes would be the larger bug.
  /// </summary>
  private void CheckMacroString(CommandStmt cmd, Scope scope) {
    if (cmd.Keyword is not ("PLAY" or "DRAW") || cmd.Arguments is not [{ } argument])
      return;
    if (this._folder.TryFold(argument) is not { Text: { } text })
      return;

    var complaint = cmd.Keyword == "PLAY"
      ? MacroStringValidator.ValidatePlay(text)
      : MacroStringValidator.ValidateDraw(text);
    if (complaint is not null)
      this.Warn(cmd.Position, $"{cmd.Keyword} string: {complaint}");
  }

  /// <summary>
  /// The argument counts each command accepts, MEASURED against the genuine compilers rather than
  /// read off a manual. Every entry below was probed at its boundary - the largest accepted count and
  /// the first rejected one - because a limit invented here is worse than no limit: it would reject
  /// programs the real compiler compiles.
  ///
  /// The two families disagree, which is why they are separate columns rather than one number. PBC
  /// 3.5 takes <c>BEEP 1</c> and BC 4.50 refuses it; BC takes a bare <c>COLOR</c> and <c>LOCATE</c>
  /// where PBC demands at least one argument. A single table would have been wrong for one of them
  /// whichever way it was written.
  ///
  /// PALETTE is why these are SETS and not a min/max pair: 0 and 2 are accepted, 1 and 3 refused, by
  /// both families. A range would have admitted <c>PALETTE 1</c>.
  ///
  /// <c>null</c> means unmeasured, and unmeasured means unchecked. Most of the Microsoft column is
  /// null because only COLOR, LOCATE and PALETTE were bounded on that side; the rest keep the old
  /// behaviour of accepting any count until someone probes them.
  /// </summary>
  private static readonly Dictionary<string, (int[]? Borland, int[]? Microsoft)> _commandArities =
    new(StringComparer.OrdinalIgnoreCase) {
      ["BEEP"] = ([0, 1], null),          // PBC: 0,1 ok / 2 refused.  BC refuses even BEEP 1
      ["CLS"] = ([0, 1], null),           // PBC: 0,1 ok / 2 refused
      ["COLOR"] = ([1, 2, 3], [0, 1, 2, 3]),   // PBC refuses a bare COLOR; BC accepts it. 4 refused by both
      ["LOCATE"] = ([1, 2, 3, 4, 5], [0, 1, 2, 3, 4, 5]),  // same split; 6 refused by both
      ["RANDOMIZE"] = ([0, 1], null),     // PBC: 0,1 ok / 2 refused
      ["SLEEP"] = ([0, 1], null),         // PBC: 0,1 ok / 2 refused
      ["WIDTH"] = ([1, 2], null),         // PBC refuses a bare WIDTH; 2 ok / 3 refused
      ["PALETTE"] = ([0, 2], [0, 2]),     // 0 and 2 ok, 1 and 3 refused - not a range
      ["SCREEN"] = ([0, 1, 2, 3, 4], null),    // PBC accepts a bare SCREEN; 4 ok / 5 refused
      ["FILES"] = (null, [0, 1]),          // BC 4.50 accepts the optional filespec; 2 refused
    };

  /// <summary>
  /// Rejects a command given a number of arguments its dialect's compiler does not accept. Only the
  /// counts in <see cref="_commandArities"/> are enforced, and only for the family they were measured
  /// on - everything else is left alone.
  /// </summary>
  private void CheckCommandArity(CommandStmt cmd) {
    if (!_commandArities.TryGetValue(cmd.Keyword, out var arity))
      return;
    var allowed = this._dialect.Family() == DialectFamily.Microsoft ? arity.Microsoft : arity.Borland;
    if (allowed == null || Array.IndexOf(allowed, cmd.Arguments.Count) >= 0)
      return;
    var counts = allowed.Length == 1
      ? allowed[0].ToString()
      : string.Join(", ", allowed[..^1]) + " or " + allowed[^1];
    this.Error(cmd.Position, $"{cmd.Keyword} takes {counts} argument(s), not {cmd.Arguments.Count}");
  }

  /// <summary>Reports a command that binds but does nothing, and the one that binds in the wrong place.</summary>
  private void NoteCommandWithNoEffect(CommandStmt cmd) {
    // A module-level OPTION BASE never reaches here - the pre-pass consumes the valid spellings and
    // refuses the rest - so one that does is inside a procedure, where it would be read after the
    // arrays it is meant to govern have already been bound. Silently ignoring it there would undo
    // the point of implementing it at all.
    if (cmd.Keyword == "OPTION BASE") {
      this.Error(cmd.Position, "OPTION BASE must appear at module level, before the arrays it affects");
      return;
    }

    if (cmd.Keyword == "COLOR") {
      this.Warn(cmd.Position,
        "COLOR foreground and text background are implemented; graphics background/palette and border behavior remain partial");
      return;
    }

    if (CommandsWithNoEffect.Contains(cmd.Keyword))
      this.Warn(cmd.Position, $"{cmd.Keyword} is accepted but has no effect: this runtime does not implement it");
  }

  /// <summary>Folder hook: folds what the surface tree alone cannot - bind-time desugars recorded in the model (e.g. compile-time reflection calls already replaced by literals).</summary>
  private ConstantValue? FoldDesugared(Expression e)
    => this._model.Desugared.TryGetValue(e, out var d) ? this._folder.TryFold(d) : null;

  /// <summary>
  /// Captures the lexical OPTION BASE at every source DIM/REDIM before procedure bodies are bound.
  /// PowerBASIC permits OPTION BASE to appear between declarations, so using the binder's final
  /// module value later would retroactively change arrays that appeared before it.
  /// </summary>
  private void CaptureArrayOptionBases() {
    var optionBase = 0;
    foreach (var statement in this._unit.Statements) {
      if (statement is CommandStmt { Keyword: "OPTION BASE", Arguments: [IntegerLiteralExpr { Value: 0 or 1 } b] }) {
        optionBase = (int)b.Value;
        continue;
      }
      this.CaptureArrayOptionBases([statement], optionBase);
    }
  }

  private void CaptureArrayOptionBases(IReadOnlyList<Statement> statements, int optionBase) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.CaptureArrayOptionBases(statements, optionBase));
      return;
    }
    foreach (var statement in statements)
      switch (statement) {
        case DimStmt dim:
          this.CaptureArrayOptionBases(dim.Variables, optionBase);
          break;
        case RedimStmt redim:
          this.CaptureArrayOptionBases(redim.Variables, optionBase);
          break;
        case SubDecl sub:
          this.CaptureArrayOptionBases(sub.Body, optionBase);
          break;
        case FunctionDecl function:
          this.CaptureArrayOptionBases(function.Body, optionBase);
          break;
        case DefFnDecl { BlockBody: { } body }:
          this.CaptureArrayOptionBases(body, optionBase);
          break;
        default:
          foreach (var block in ChildBlocks(statement))
            this.CaptureArrayOptionBases(block, optionBase);
          break;
      }
  }

  private void CaptureArrayOptionBases(IReadOnlyList<VariableDecl> variables, int optionBase) {
    foreach (var variable in variables)
      if (variable.ArrayBounds != null)
        this._model.ArrayOptionBases[variable] = optionBase;
  }

  private int ArrayOptionBase(VariableDecl declaration)
    => this._model.OptionBaseOf(declaration);

  #region pass 1 - module scan

  private void ScanModule() {
    foreach (var statement in this._unit.Statements)
      switch (statement) {
        case EquateStmt e:
          this.DefineEquate(e);
          break;

        case EnumDecl e:
          this.DefineEnum(e);
          break;

        case TypeDecl t: {
          if (this._instanceArgs.TryGetValue(t.Name, out var origin)
              && this._genericTypeTemplates.TryGetValue(origin.Template, out var template))
            this.CheckGenericConstraints(origin.Template, template.TypeParameters, template.TypeConstraints,
              origin.Args, t.Position);
          // pb36 bit-fields: pack runs of AS BIT * n fields densely into hidden $bits<k> containers
          // (BYTE/WORD/DWORD/QWORD, see PackBitFields), recording each field's (storage, offset,
          // width, container bits) so member access desugars to shift/mask on its container
          var packed = this.PackBitFields(t);
          // pb36: each property gets a hidden backing field ($Prop) so FIELD / auto accessors have storage
          var backing = PropertyBackingFields(t);
          var fields = backing.Count == 0 ? packed
            : [.. packed, .. backing.Select(b => new TypeField(t.Position, b.Field, b.Type, null))];
          if (t.IsReadonly)
            this._readonlyTypes.Add(t.Name);
          this.DefineUdt(t.Name, fields, isUnion: false, t.Position, t.Alignment, t.ExplicitSize);
          if (t.Alignment == 0 && t.ExplicitSize is null && t.Members.Count == 0
              && t.TypeParameters.Count == 0 && !t.IsReadonly && t.Fields.All(f => f.ExplicitOffset is null
                && f.BitWidth == 0 && f.ArrayBounds is null)
              && this._model.Udts.TryGetValue(t.Name, out var layout)
              && layout.Fields.Count > 0 && layout.Fields.All(f => f.Type is ScalarType))
            this._model.CompactableRecordTypes.Add(t.Name);
          this.DefineTypeMembers(t, backing.ToDictionary(b => b.Prop, b => b, StringComparer.OrdinalIgnoreCase));
          break;
        }

        case ResourceStmt res: {
          // $RESOURCE name, "file": read the bytes now (relative to the source file) and declare
          // the static BYTE array; codegen bakes the bytes into the array's data slot
          var dir = System.IO.Path.GetDirectoryName(this._unit.FileName) ?? "";
          var path = System.IO.Path.Combine(dir, res.FileName);
          byte[] bytes;
          try {
            bytes = System.IO.File.ReadAllBytes(path);
          } catch (System.IO.IOException) {
            this.Error(res.Position, $"$RESOURCE: cannot read '{res.FileName}'");
            break;
          } catch (UnauthorizedAccessException) {
            this.Error(res.Position, $"$RESOURCE: cannot read '{res.FileName}'");
            break;
          }
          if (bytes.Length == 0) {
            this.Error(res.Position, $"$RESOURCE: '{res.FileName}' is empty");
            break;
          }
          var resKey = VariableKey(res.Name, TypeSuffix.None, isArray: true);
          if (this._model.ModuleVariables.ContainsKey(resKey)) {
            this.Error(res.Position, $"duplicate variable {res.Name}");
            break;
          }
          var resSymbol = new VariableSymbol(res.Name, new ArrayType(PbType.Byte, [(0, bytes.Length - 1)], 1), VariableStorage.Global);
          this._model.ModuleVariables[resKey] = resSymbol;
          this._model.ResourceData[resSymbol] = bytes;
          this._model.MainBody.Add(res);   // codegen skips it (data-only); the back-emitter renders the DATA reconstruction
          break;
        }

        case TypeAliasDecl a:
          if (this._model.Udts.ContainsKey(a.Name) || this._model.EnumTypes.ContainsKey(a.Name) || !this._typeAliases.TryAdd(a.Name, a.Target))
            this.Error(a.Position, $"duplicate type name '{a.Name}'");
          else
            this._model.TypeAliases[a.Name] = a.Target;
          break;

        case UnionDecl u:
          this.DefineUdt(u.Name, u.Fields, isUnion: true, u.Position);
          break;

        case DefTypeStmt d:
          foreach (var (from, to) in d.Ranges)
            for (var c = char.ToUpperInvariant(from); c <= char.ToUpperInvariant(to); ++c)
              this._defaultTypes[c] = MapBuiltin(d.Type) ?? PbType.Integer;
          break;

        case DeclareStmt d:
          this.DeclareProcedure(d);
          break;

        case SubDecl { TypeParameters.Count: > 0 } gs:
          this._genericProcs[gs.Name] = gs;   // pb36 generics: a template, instantiated per call (not a callable proc)
          break;

        case SubDecl s:
          this.DefineProcedure(s.Name, isFunction: false, TypeSuffix.None, null, s.Parameters, s.IsStatic, s.Body, s.Position, s.Convention, s.NoInline, s.Alias, s.ForceInline);
          break;

        case FunctionDecl { TypeParameters.Count: > 0 } gf:
          this._genericProcs[gf.Name] = gf;   // pb36 generics: a template, instantiated per call
          break;

        case FunctionDecl f:
          if (ContainsYield(f.Body))
            this.SynthesizeGenerator(f);   // pb36 generator: lower to an enumerator TYPE, not a callable function
          else
            this.DefineProcedure(f.Name, isFunction: true, f.Suffix, f.ReturnType, f.Parameters, f.IsStatic, f.Body, f.Position, f.Convention, f.NoInline, f.Alias, f.ForceInline);
          break;

        case DefFnDecl fn: {
          var proc = this.DefineProcedure(fn.Name, isFunction: true, fn.Suffix, null, fn.Parameters, isStatic: false,
            fn.BlockBody ?? [new AssignStmt(fn.Position, new NameExpr(fn.Position, fn.Name, fn.Suffix), fn.Body!)], fn.Position);
          proc.IsStatic = false;
          break;
        }

        case MetaStmt m:
          this._model.MetaStatements.Add(m);
          switch (m.Command) {
            case "SEGMENT": ++this._codeSegment; break;
            case "DYNAMIC": this._dynamicMode = true; break;
            case "STATIC": this._dynamicMode = false; break;
            case "ERROR" when m.Arguments.Count >= 2
                && m.Arguments[0].Text.ToUpperInvariant() is "NUMERIC" or "OVERFLOW" or "ALL"
                && m.Arguments[^1].Text.Equals("ON", StringComparison.OrdinalIgnoreCase):
              // checked arithmetic disables the FPU promotion: genuine PBC
              // raises error 6 at the integral boundary instead
              this._checkedArithmetic = true;
              break;
            case "OPTION" when m.Arguments is [{ } opt, ..] && opt.Text.Equals("SIGNED", StringComparison.OrdinalIgnoreCase):
              // $OPTION SIGNED: the *PTR/*SEG functions return signed INTEGER
              this._optionSigned = m.Arguments is [_] || !m.Arguments[^1].Text.Equals("OFF", StringComparison.OrdinalIgnoreCase);
              break;
            case "OPTION" when m.Arguments is [{ } opt, ..] && opt.Text.Equals("VIDEO", StringComparison.OrdinalIgnoreCase):
              this._model.FastVideo = true;   // R1: direct-video console PRINT
              break;
            case "COMPAT" when m.Arguments is [{ } compat, ..] && DialectFacts.TryParse(compat.Text, out var fmt):
              // $COMPAT <dialect>: replicate that dialect's runtime quirks (numeric PRINT formatting,
              // float-to-integer rounding) - emitted by the back-emitter so a transpiled-to-pb35
              // program prints and rounds like its source dialect
              this._model.CompatDialect = fmt;
              break;
          }
          this._model.MainBody.Add(m);
          break;

        case DimStmt dim:
          this.DeclareModuleVariables(dim);
          this._model.MainBody.Add(dim); // dynamic arrays allocate at run time
          break;

        case EventDeclStmt ev:
          this.SynthesizeEvent(ev);
          break;

        case CommandStmt { Keyword: "OPTION BASE" } ob when ob.Arguments is [IntegerLiteralExpr { Value: 0 or 1 } b]:
          this._optionBase = (int)b.Value;
          break;

        // Anything else is not a base the language has. Letting it through silently would be the
        // worst of the three answers: OPTION BASE decides the implicit lower bound of every array
        // declared after it, so a value that does not take effect shifts an entire program's
        // subscripts with nothing to show for it.
        case CommandStmt { Keyword: "OPTION BASE" } bad:
          this.Error(bad.Position, "OPTION BASE takes a literal 0 or 1");
          break;

        default:
          this.DeclareNestedModuleVariables(statement);
          this._model.MainBody.Add(statement);
          break;
      }
  }

  /// <summary>
  /// Module-level declarations remain global inside control-flow blocks. In particular,
  /// a nested union pattern hoists a payload DIM into its enclosing arm, not to the
  /// compilation unit. Register it before pass 2 can implicitly type the binding.
  /// An ARENA region's DIM ARENA arrays are scoped to the region and bound by BindArena.
  /// </summary>
  private void DeclareNestedModuleVariables(Statement statement) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.DeclareNestedModuleVariables(statement));
      return;
    }
    foreach (var block in ChildBlocks(statement))
      foreach (var child in block) {
        if (child is DimStmt { Class: ArrayClass.Arena })
          continue;
        if (child is DimStmt dim)
          this.DeclareModuleVariables(dim);
        else
          this.DeclareNestedModuleVariables(child);
      }
  }

  /// <summary>
  /// PB 3.6 ENUM: registers each member as a bare integer constant (auto-incrementing
  /// from 0, or last+1, with explicit <c>= expr</c> values folded), and the enum name
  /// as an alias for its underlying integer type (INTEGER by default).
  /// </summary>
  private void DefineEnum(EnumDecl e) {
    var underlying = e.UnderlyingType != null ? this.ResolveTypeName(e.UnderlyingType) ?? PbType.Integer : PbType.Integer;
    this._model.EnumTypes[e.Name] = underlying;
    long next = 0;
    foreach (var (name, value) in e.Members) {
      if (value != null) {
        if (this._folder.TryFold(value) is { Integer: { } v })
          next = v;
        else
          this.Error(e.Position, $"ENUM member {name} value is not a compile-time constant");
      }
      this._model.EnumMembers[name] = next;
      this._model.EnumMemberTypes[name] = underlying;
      ++next;
    }
  }

  private void DefineEquate(EquateStmt e) {
    if (this._folder.TryFold(this.ApplyEquateFoldingQuirk(e.Value)) is not { } value) {
      this.Error(e.Position, $"equate %{e.Name} is not a compile-time constant");
      return;
    }
    // the widest type is INT512 / UINT512: -2^511 .. 2^512-1
    if (value.Wide is { } wide && (wide.Sign < 0 ? (-wide - 1).GetBitLength() > 511 : wide.GetBitLength() > 512)) {
      this.Error(e.Position, $"equate %{e.Name} exceeds 512 bits");
      return;
    }
    if (this._model.Equates.TryGetValue(e.Name, out var existing) && existing != value) {
      this.Error(e.Position, $"equate %{e.Name} redefined with a different value");
      return;
    }
    this._model.Equates[e.Name] = value;
  }

  /// <summary>
  /// QUIRK 2.26 (FAQ, PB 3.0-3.2): equate constant folding mis-binds a LEADING
  /// unary minus to the whole additive chain - <c>%k = -20-4</c> yields -16
  /// (= -(20-4)) instead of -24. Replicated under those dialects and verified
  /// byte-identical against a genuine PBC 3.0c (tests/diff/pb30/QUIRK30.BAS).
  /// </summary>
  private Expression ApplyEquateFoldingQuirk(Expression e) {
    if (this._dialect is < Dialect.Pb30 or > Dialect.Pb32)
      return e;
    return TryStripLeadingNegate(e, out var stripped)
      ? new UnaryExpr(e.Position, UnaryOp.Negate, stripped)
      : e;
  }

  private static bool TryStripLeadingNegate(Expression e, out Expression stripped) {
    // down the left spine of the additive chain and back up without recursing: a chain has any length
    var spine = new Stack<BinaryExpr>();
    var leftmost = e;
    while (leftmost is BinaryExpr { Op: BinaryOp.Add or BinaryOp.Subtract } b) {
      spine.Push(b);
      leftmost = b.Left;
    }
    if (leftmost is not UnaryExpr { Op: UnaryOp.Negate } u) {
      stripped = e;
      return false;
    }
    stripped = u.Operand;
    while (spine.Count > 0)
      stripped = spine.Pop() with { Left = stripped };
    return true;
  }

  private void DefineUdt(string name, IReadOnlyList<TypeField> fields, bool isUnion, SourcePosition position, int alignment = 0, Expression? explicitSize = null) {
    if (this._model.Udts.ContainsKey(name)) {
      this.Error(position, $"TYPE {name} already defined");
      return;
    }

    var resolved = new List<UdtField>();
    // Publish the identity before resolving fields so a pointer to the TYPE itself can target it. A
    // plain TYPE without such a field stays unknown until it is complete, as PBC.EXE has it (Error 524).
    var forward = this._instanceArgs.ContainsKey(name) || fields.Any(field => PointsAtSelf(field.Type, name))
      ? new UdtType(name, resolved, isUnion) : null;
    if (forward != null)
      this._model.Udts[name] = forward;
    var offset = 0;       // running pack offset (TYPE only)
    var naturalEnd = 0;   // highest field end - the natural total size
    foreach (var field in fields) {
      if (forward != null && IsByValueSelf(field.Type, name)) {
        this.Error(field.Position, $"recursive TYPE {name}: field {field.Name} contains itself by value");
        continue;
      }
      var fieldType = this.ResolveTypeName(field.Type);
      if (fieldType == null) {
        this.Error(field.Position, $"unknown type in field {name}.{field.Name}");
        continue;
      }

      var count = 1;
      List<(int Lower, int Upper)>? bounds = null;
      if (field.ArrayBounds != null)
        foreach (var (lowerExpr, upperExpr) in field.ArrayBounds) {
          var lower = lowerExpr == null ? this._optionBase : this._folder.TryFold(lowerExpr)?.Integer;
          var upper = this._folder.TryFold(upperExpr)?.Integer;
          if (lower != null && upper != null) {
            count *= (int)(upper.Value - lower.Value + 1);
            (bounds ??= []).Add(((int)lower.Value, (int)upper.Value));
          } else
            this.Error(field.Position, $"field array bound of {name}.{field.Name} is not constant");
        }

      var size = fieldType.Size * count;
      int fieldOffset;
      if (isUnion) {
        fieldOffset = 0;
      } else if (field.ExplicitOffset is { } offExpr) {
        // pb36 layout control: field AS T AT offset - place at an explicit byte offset (gaps/overlap allowed)
        if (this._folder.TryFold(offExpr)?.Integer is not { } at || at < 0) {
          this.Error(field.Position, $"field offset of {name}.{field.Name} must be a non-negative constant");
          at = offset;
        }
        fieldOffset = (int)at;
        offset = fieldOffset + size;
      } else {
        // pb36 ALIGN n: round the running offset up to the field's natural alignment (capped at n)
        if (alignment > 1)
          offset = RoundUpTo(offset, Math.Min(alignment, NaturalAlignment(fieldType)));
        fieldOffset = offset;
        offset += size;
      }

      resolved.Add(new(field.Name, fieldType, fieldOffset, count) { Bounds = bounds });
      naturalEnd = Math.Max(naturalEnd, fieldOffset + size);
    }

    // pb36 layout control: ALIGN rounds the whole type up to a multiple of n; SIZE n fixes the total
    var totalSize = 0;
    if (!isUnion && alignment > 1)
      totalSize = RoundUpTo(naturalEnd, alignment);
    if (explicitSize != null) {
      if (this._folder.TryFold(explicitSize)?.Integer is not { } sz || sz < naturalEnd)
        this.Error(position, $"TYPE {name} SIZE must be a constant of at least its natural size ({naturalEnd} bytes)");
      else
        totalSize = (int)sz;
    }

    if (forward != null)
      forward.CompleteLayout(totalSize);
    else
      this._model.Udts[name] = new(name, resolved, isUnion, totalSize);
  }

  private static bool PointsAtSelf(TypeName type, string name)
    => type is { IsPointer: true, PointerTarget: { } target } && (NamesSelf(target, name) || PointsAtSelf(target, name));

  private static bool NamesSelf(TypeName type, string name)
    => type is { IsUserDefined: true, IsGenericUse: false, IsPointer: false }
      && type.UserTypeName!.Equals(name, StringComparison.OrdinalIgnoreCase);

  private static bool IsByValueSelf(TypeName type, string name)
    => !type.IsPointer && !type.IsProcPtr
      && (NamesSelf(type, name) || type.IsGenericUse && Monomorphizer.Mangle(type).Equals(name, StringComparison.OrdinalIgnoreCase)
        || type.IsTuple && type.TupleElements!.Any(element => IsByValueSelf(element, name)));

  /// <summary>Natural alignment of a field type: a scalar aligns to its byte size, an array to its element's, an aggregate to its widest member; everything else to 1.</summary>
  private static int NaturalAlignment(PbType type) => type switch {
    ScalarType s => s.ByteSize,
    ArrayType a => NaturalAlignment(a.Element),
    UdtType u => u.Fields.Count == 0 ? 1 : u.Fields.Max(f => NaturalAlignment(f.Type)),
    _ => 1,
  };

  private static int RoundUpTo(int value, int alignment) => alignment <= 1 ? value : (value + alignment - 1) / alignment * alignment;

  private void DeclareProcedure(DeclareStmt d) {
    var proc = new ProcedureSymbol(d.Name, d.IsFunction) { Position = d.Position, CallConv = d.Convention, Alias = d.Alias };
    if (d.IsFunction)
      proc.ReturnType = this.ResolveReturnType(d.Name, d.Suffix, d.ReturnType);
    if (d.Parameters != null)
      foreach (var p in d.Parameters)
        proc.Parameters.Add(this.BindParameter(p));

    // an identical prototype (or a definition) already on record: first one wins
    if (this._model.Overloads.TryGetValue(d.Name, out var set) && set.Any(e => SameSignature(e, proc)))
      return;
    this.RegisterProcedure(proc);
  }

  /// <summary>
  /// Binds a SUB/FUNCTION DEFINITION. <paramref name="alias"/> is its <c>ALIAS "name"</c>: the public
  /// link symbol a unit exports it under - what a C caller, genuine LINK.EXE or another unit resolves.
  /// It used to be recorded only for a bodiless <c>DECLARE</c>, where it names an external's link
  /// symbol; a definition's own ALIAS parsed and was then dropped, so
  /// <c>FUNCTION addone CDECL ALIAS "_addone"</c> exported as <c>addone</c>. A definition keeps its
  /// <c>p_name</c> label either way - only an EXTERNAL is called through its alias - so ordinary
  /// programs' bytes do not move.
  /// </summary>
  private ProcedureSymbol DefineProcedure(string name, bool isFunction, TypeSuffix suffix, TypeName? returnType, IReadOnlyList<Parameter> parameters, bool isStatic, IReadOnlyList<Statement> body, SourcePosition position, CallConvention convention = CallConvention.Basic, bool noInline = false, string? alias = null, bool forceInline = false) {
    var proc = new ProcedureSymbol(name, isFunction) { IsStatic = isStatic, NoInline = noInline, ForceInline = forceInline, Body = body, Position = position, CallConv = convention, IsGenerator = ContainsYield(body), Alias = alias, CodeSegment = this._codeSegment };
    if (isFunction)
      proc.ReturnType = this.ResolveReturnType(name, suffix, returnType);
    foreach (var p in parameters)
      proc.Parameters.Add(this.BindParameter(p, p.IsArray ? InferArrayParameterRank(p, body) : 1));

    // pb36: a FUNCTION returning a UDT by value uses the struct-return convention - a hidden trailing
    // BYREF result-buffer parameter the body writes through; the result variable aliases it
    if (isFunction && proc.ReturnType is UdtType sretType) {
      proc.Parameters.Add(new VariableSymbol(GeneratedPrefix + "sret", sretType, VariableStorage.Parameter) { ByVal = false });
      proc.HasSretParam = true;
    }

    if (this._model.Overloads.TryGetValue(name, out var set)) {
      var sameSig = set.FirstOrDefault(e => SameSignature(e, proc));
      if (sameSig is { IsExternal: false }) {
        this.Error(position, $"{(isFunction ? "FUNCTION" : "SUB")} {name} already defined");
        return sameSig;
      }
      if (sameSig is { IsExternal: true }) {
        // a DECLARE prototype: the definition supplies its body - and keeps the prototype's ALIAS when
        // it states none of its own, since `DECLARE ... ALIAS "_f"` then `FUNCTION f` is one procedure
        proc.Alias ??= sameSig.Alias;
        this.ReplaceProcedure(sameSig, proc);
        return proc;
      }
      // a new signature for an existing name = overloading (PB 3.6 only)
      this.Require(LanguageFeature.SubFunctionOverloading, position);
    }
    this.RegisterProcedure(proc);
    return proc;
  }

  /// <summary>
  /// pb36 generic procedures: a call to a generic SUB/FUNCTION template infers its type arguments from
  /// the (already-bound) argument types - each type parameter is read off the first parameter declared
  /// as that bare type - then monomorphizes a concrete instance (named with the mangle) and returns its
  /// symbol. Null when the name is not a generic template; a clear error when a parameter cannot be
  /// inferred. The instance body is queued, bound after the main pass (so the proc list is not mutated mid-iteration).
  /// </summary>
  private ProcedureSymbol? ResolveGenericCall(string name, IReadOnlyList<Expression> args, SourcePosition position, Scope scope, IReadOnlyList<TypeName>? explicitTypeArgs = null) {
    if (!this._genericProcs.TryGetValue(name, out var template))
      return null;
    foreach (var argument in args)   // bind the arguments so their types drive type-parameter inference
      this.BindExpression(argument, scope);
    var (typeParams, constraints, parameters, isFunction, suffix, returnType, body) = template switch {
      FunctionDecl f => (f.TypeParameters, f.TypeConstraints, f.Parameters, true, f.Suffix, f.ReturnType, f.Body),
      SubDecl s => (s.TypeParameters, s.TypeConstraints, s.Parameters, false, TypeSuffix.None, (TypeName?)null, s.Body),
      _ => ([], [], [], false, TypeSuffix.None, null, (IReadOnlyList<Statement>)[]),
    };

    var map = new Dictionary<string, TypeName>(StringComparer.OrdinalIgnoreCase);
    if (explicitTypeArgs is { Count: > 0 }) {
      // explicit type arguments: Name OF (T1, T2)(args) - bind each type parameter directly
      if (explicitTypeArgs.Count != typeParams.Count) {
        this.Error(position, $"generic {(isFunction ? "FUNCTION" : "SUB")} {name} takes {typeParams.Count} type argument(s), got {explicitTypeArgs.Count}");
        return null;
      }
      for (var i = 0; i < typeParams.Count; ++i)
        map[typeParams[i]] = explicitTypeArgs[i];
    } else {
      // Unify all argument patterns, including constructed generic types.
      var typeParamSet = new HashSet<string>(typeParams, StringComparer.OrdinalIgnoreCase);
      for (var i = 0; i < parameters.Count && i < args.Count; ++i)
        if (parameters[i].Type is { } pt && this.ArgTypeName(this._model.TypeOf(args[i]), position) is { } at)
          if (!this.UnifyTypeName(pt, at, typeParamSet, map)) {
            this.Error(position, $"conflicting inference for generic {(isFunction ? "FUNCTION" : "SUB")} {name}");
            return null;
          }
      foreach (var tp in typeParams)
        if (!map.ContainsKey(tp)) {
          this.Error(position, $"cannot infer type parameter '{tp}' of generic {(isFunction ? "FUNCTION" : "SUB")} {name} from the arguments (give explicit type arguments: {name} OF <type>)");
          return null;
        }
    }

    var typeArgs = typeParams.Select(tp => map[tp]).ToList();
    if (!this.CheckGenericConstraints(name, typeParams, constraints, typeArgs, position))
      return null;
    var mangled = Monomorphizer.MangleName(name, typeArgs);
    if (this._genericProcInstances.TryGetValue(mangled, out var existing))
      return existing;

    // monomorphize: clone the template's parameters and body with the type parameters substituted
    var concreteParams = parameters.Select(p => (Parameter)Monomorphizer.SubstituteClone(p, map)!).ToList();
    var concreteBody = body.Select(s => (Statement)Monomorphizer.SubstituteClone(s, map)!).ToList();
    var concreteReturn = returnType is { } rt ? (TypeName)Monomorphizer.SubstituteClone(rt, map)! : null;
    var proc = this.DefineProcedure(mangled, isFunction, suffix, concreteReturn, concreteParams, isStatic: false, concreteBody, position,
      noInline: template is SubDecl { NoInline: true } or FunctionDecl { NoInline: true },
      forceInline: template is SubDecl { ForceInline: true } or FunctionDecl { ForceInline: true });
    if (isFunction)
      proc.ResultName = name;   // the cloned body assigns the template's simple name (Max = ...) as its result
    this._genericProcInstances[mangled] = proc;
    this._genericInstanceProcs.Add(proc);
    this._genericBindQueue.Enqueue(proc);
    return proc;
  }

  /// <summary>The AST type name corresponding to a bound type (for generic type-argument inference / substitution); null for a type that cannot be a type argument.</summary>
  private TypeName? TypeNameOf(PbType type, SourcePosition pos) => type switch {
    ScalarType => LocalFieldTypeName(pos, type),
    StringType => new TypeName(pos, BuiltinType.String),
    UdtType u => new TypeName(pos, BuiltinType.None, u.Name),
    _ => null,
  };

  /// <summary>The argument's type as a type name for generic inference: a monomorphized instance (Stack@Long) is reconstructed as the generic use it came from (Stack OF LONG), so a nested pattern can unify against it.</summary>
  private TypeName? ArgTypeName(PbType type, SourcePosition pos) {
    if (type is UdtType outcome && this._model.OutcomeUnderlying.TryGetValue(outcome.Name, out var payload)
        && this.ArgTypeName(payload, pos) is { } argument)
      return new TypeName(pos, BuiltinType.None, "Outcome") { TypeArguments = [argument] };
    if (type is UdtType u && this._instanceArgs.TryGetValue(u.Name, out var origin))
      return new TypeName(pos, BuiltinType.None, origin.Template) { TypeArguments = origin.Args };
    if (type is PointerType pointer && this.ArgTypeName(pointer.Target, pos) is { } target)
      return new TypeName(pos, BuiltinType.None, PointerTarget: target);
    if (type is BcdType bcd)
      return new TypeName(pos, bcd.IsFixedPoint ? BuiltinType.Fix : BuiltinType.Bcd);
    if (type is WideIntType wide)
      return new TypeName(pos, (wide.ByteSize, wide.Signed) switch {
        (16, true) => BuiltinType.Int128, (32, true) => BuiltinType.Int256, (64, true) => BuiltinType.Int512,
        (16, false) => BuiltinType.UInt128, (32, false) => BuiltinType.UInt256, _ => BuiltinType.UInt512,
      });
    return TypeNameOf(type, pos);
  }

  /// <summary>Unifies a generic parameter type pattern against a concrete argument type name, binding each type parameter: a bare T binds to the whole concrete type; a generic-use pattern (Stack OF T) unifies position-by-position against a matching concrete instance (Stack OF LONG).</summary>
  private bool UnifyTypeName(TypeName pattern, TypeName concrete, HashSet<string> typeParams,
      Dictionary<string, TypeName> map) {
    if (pattern is { IsUserDefined: true, IsGenericUse: false, UserTypeName: { } pn } && typeParams.Contains(pn)) {
      if (map.TryAdd(pn, concrete))
        return true;
      return Equals(this.ResolveTypeName(map[pn]), this.ResolveTypeName(concrete));
    }
    if (pattern.IsGenericUse) {
      if (!concrete.IsGenericUse
          || !string.Equals(pattern.UserTypeName, concrete.UserTypeName, StringComparison.OrdinalIgnoreCase)
          || pattern.TypeArguments!.Count != concrete.TypeArguments!.Count)
        return false;
      for (var i = 0; i < pattern.TypeArguments.Count; ++i)
        if (!this.UnifyTypeName(pattern.TypeArguments[i], concrete.TypeArguments[i], typeParams, map))
          return false;
    }
    if (pattern.IsPointer && concrete.IsPointer)
      return this.UnifyTypeName(pattern.PointerTarget!, concrete.PointerTarget!, typeParams, map);
    return true;
  }

  private bool CheckGenericConstraints(string name, IReadOnlyList<string> parameters,
      IReadOnlyList<GenericConstraint> constraints, IReadOnlyList<TypeName> arguments, SourcePosition position) {
    var valid = true;
    for (var i = 0; i < constraints.Count; ++i) {
      if (constraints[i] != GenericConstraint.Numeric
          || this.ResolveTypeName(arguments[i]) is ScalarType or WideIntType or BcdType or MbfType)
        continue;
      this.Error(position, $"generic {name}: type argument for '{parameters[i]}' violates constraint NUMERIC");
      valid = false;
    }
    return valid;
  }

  /// <summary>
  /// pb36: lifts each TYPE member to an ordinary procedure that takes the instance
  /// BYREF as an implicit first parameter named THIS. The mangled name embeds a '.'
  /// (which a user identifier cannot), so member procs never collide with user names
  /// and call resolution just rebuilds the name from the receiver's static type.
  /// </summary>
  private void DefineTypeMembers(TypeDecl t, Dictionary<string, (string Prop, string Field, TypeName Type)> backing) {
    foreach (var m in t.Members) {
      var thisParam = new Parameter(m.Position, "THIS", TypeSuffix.None, new TypeName(m.Position, BuiltinType.None, UserTypeName: t.Name), ByVal: false, Seg: false, IsArray: false);
      var parameters = new List<Parameter>(m.Parameters.Count + 1) { thisParam };
      var isFunction = m.Kind is TypeMemberKind.Function or TypeMemberKind.PropertyGet or TypeMemberKind.Operator;
      var isProperty = m.Kind is TypeMemberKind.PropertyGet or TypeMemberKind.PropertySet;
      if (m.Kind == TypeMemberKind.Sub && m.Name.Equals(t.Name, StringComparison.OrdinalIgnoreCase))
        this._typeConstructors.Add(t.Name);   // a SUB named like the TYPE is its constructor
      backing.TryGetValue(m.Name, out var bk);   // bk is default (Field == null) when there is no backing field
      var hasBacking = isProperty && bk.Field != null;
      var body = m.Body;
      string? valueParam = null;

      if (m.Kind == TypeMemberKind.PropertySet) {
        // the incoming value is always VALUE, typed as the property (SET AS T, else its GET's AS T)
        valueParam = "VALUE";
        var valueType = PropertyType(t, m.Name);
        if (valueType is null)
          this.Error(m.Position, $"PROPERTY SET {m.Name} has no type: write PROPERTY SET {m.Name} AS <type> (or give its PROPERTY GET an AS type)");
        parameters.Add(new Parameter(m.Position, "VALUE", TypeSuffix.None, valueType, ByVal: true, Seg: false, IsArray: false));
        // an auto setter just stores the value into its backing field (a trivial body the optimizer inlines)
        if (m.IsAuto && hasBacking)
          body = [new AssignStmt(m.Position, ThisField(m.Position, bk.Field), new NameExpr(m.Position, valueParam, TypeSuffix.None))];
      } else {
        parameters.AddRange(m.Parameters);
        // an auto getter just yields its backing field (a trivial body the optimizer inlines)
        if (m.Kind == TypeMemberKind.PropertyGet && m.IsAuto && hasBacking)
          body = [new AssignStmt(m.Position, new NameExpr(m.Position, m.Name, m.Suffix), ThisField(m.Position, bk.Field))];
      }

      var returnType = m.Kind == TypeMemberKind.PropertySet ? null : m.ReturnType;
      var proc = this.DefineProcedure(MemberProcName(t.Name, m), isFunction, m.Suffix, returnType, parameters, isStatic: false, body, m.Position);
      if (isFunction && m.Kind != TypeMemberKind.Operator)
        // a member body may assign its result through its simple name (Pop = ...); an OPERATOR has no
        // usable name, so it writes FUNCTION = ... like every other FUNCTION
        proc.ResultName = m.Name;
      if (hasBacking)
        proc.BackingField = bk.Field;   // the FIELD keyword resolves to THIS.<backing> in this accessor
      proc.ValueParamName = valueParam; // the VALUE keyword aliases the set value parameter
    }
  }

  private static MemberExpr ThisField(SourcePosition pos, string field)
    => new(pos, new NameExpr(pos, "THIS", TypeSuffix.None), field, TypeSuffix.None);

  /// <summary>
  /// pb36 bit-fields: replaces each run of consecutive <c>AS BIT * n</c> fields with hidden storage
  /// fields (<c>$bits0</c>, ...) and records each bit-field's (storage, bit offset, width, container
  /// bits) in <see cref="_bitFields"/>. Packing is DENSE and in declaration order, and a field never
  /// straddles containers:
  /// <list type="bullet">
  /// <item>A container opens with the field that does not fit the open one, and takes the capacity
  /// that field's width needs: 16 bits for a field of 1..16, 32 for 17..32, 64 for 33..64.</item>
  /// <item>Later fields join it while they fit in its remaining bits.</item>
  /// <item>A 16-bit container shrinks to the smallest of BYTE/WORD holding its used bits (one flag
  /// costs 1 byte, 17 bits a WORD plus a BYTE); a 32-bit one is a DWORD; a 64-bit one a QWORD.</item>
  /// </list>
  /// A run of fields of at most 16 bits each therefore packs exactly as it always has. Ordinary fields
  /// pass through unchanged and break the current run.
  /// <para>
  /// A field reads as its container's type when that is a DWORD or QWORD, so 17..32 bits read as a
  /// DWORD and 33..64 as a QWORD, each holding 0..2^n-1. Every container is unsigned, as a field is:
  /// a QWORD rather than a QUAD is what lets a BIT * 64 hold 0..2^64-1, and using it for 33..63 as
  /// well keeps one rule (the read compares and divides unsigned, as a DWORD field's does). The PB 3.5
  /// decompilation spells the container QUAD, the nearest type it has, and carries the value there
  /// with the QWORD helpers, so it round-trips exactly.
  /// </para>
  /// </summary>
  private IReadOnlyList<TypeField> PackBitFields(TypeDecl t) {
    if (!t.Fields.Any(f => f.BitWidth > 0))
      return t.Fields;
    var result = new List<TypeField>();
    var run = new List<TypeField>();
    var storageIndex = 0;

    void FlushRun() {
      if (run.Count == 0)
        return;
      // assign fields to containers greedily (no straddling); a container's capacity is set by its first field
      var containers = new List<(List<TypeField> Fields, int Capacity)>();
      var bit = 0;
      foreach (var f in run) {
        if (containers.Count == 0 || bit + f.BitWidth > containers[^1].Capacity) {
          containers.Add(([], f.BitWidth <= 16 ? 16 : f.BitWidth <= 32 ? 32 : 64));
          bit = 0;
        }
        containers[^1].Fields.Add(f);
        bit += f.BitWidth;
      }
      // size each container and record every member's placement
      foreach (var (container, capacity) in containers) {
        var used = container.Sum(f => f.BitWidth);
        var (containerBits, builtin) = capacity switch {
          16 => used <= 8 ? (8, BuiltinType.Byte) : (16, BuiltinType.Word),
          32 => (32, BuiltinType.Dword),
          _ => (64, BuiltinType.QWord),
        };
        var storage = GeneratedPrefix + "bits" + storageIndex++;
        result.Add(new TypeField(container[0].Position, storage, new TypeName(container[0].Position, builtin), null));
        var offset = 0;
        foreach (var f in container) {
          this._bitFields[t.Name + "." + f.Name] = (storage, offset, f.BitWidth, containerBits);
          offset += f.BitWidth;
        }
      }
      run.Clear();
    }

    foreach (var f in t.Fields)
      if (f.BitWidth > 0) {
        run.Add(f);
      } else {
        FlushRun();
        result.Add(f);
      }
    FlushRun();
    return result;
  }

  /// <summary>The bits <paramref name="width"/> covers from bit 0 (all 64 for a full-width field).</summary>
  private static long LowBits(int width) => width >= 64 ? -1L : (1L << width) - 1;

  /// <summary>
  /// A mask/value literal inside a bit-field access. A DWORD container's literals carry its suffix and
  /// a QWORD container's the QUAD one (there is no QWORD suffix; the QWORD operand dominates), so the
  /// arithmetic stays in the container's own unsigned/64-bit type rather than drifting through LONG;
  /// a BYTE/WORD container's literals stay unsuffixed as they always were.
  /// </summary>
  private static IntegerLiteralExpr BitFieldLiteral(SourcePosition pos, long value, int containerBits)
    => new(pos, value, containerBits switch { 32 => TypeSuffix.Dword, 64 => TypeSuffix.Quad, _ => TypeSuffix.None });

  /// <summary>
  /// Reports a compile-time constant that a bit-field cannot hold: a <c>BIT * n</c> field stores
  /// 0..2^n-1, and a constant outside that range would be silently masked to something else. A value
  /// computed at run time is masked to the field's width instead (documented behaviour). A BIT * 64
  /// reads as a QWORD, so its constants run to 2^64-1 (see <see cref="PackBitFields"/>).
  /// </summary>
  private void CheckBitFieldConstant(SourcePosition pos, string udt, string field, int width, Expression value, ConstantValue? folded) {
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    var max = width >= 64 ? ulong.MaxValue : (1UL << width) - 1;
    var text = value switch {
      // beyond QUAD: only a BIT * 64 (a QWORD) holds it, and only up to 2^64-1
      WideIntegerLiteralExpr wide when wide.Value < 0 || wide.Value > max => wide.Value.ToString(inv),
      WideIntegerLiteralExpr => null,
      UnaryExpr { Op: UnaryOp.Negate, Operand: WideIntegerLiteralExpr wide } => (-wide.Value).ToString(inv),
      _ when folded?.Integer is { } i && (i < 0 || (ulong)i > max) => i.ToString(inv),
      // a float stores rounded (half to even, as every PB integer conversion), so 7.4 is a 7
      _ when folded?.Float is { } d && Math.Round(d, MidpointRounding.ToEven) is var r && (r < 0 || r > max)
        => d.ToString("R", inv),
      _ => null,
    };
    if (text != null)
      this.Error(pos, $"value {text} is out of range for bit-field {udt}.{field} (BIT * {width} holds 0..{max})");
  }

  /// <summary>The hidden storage cell / bit offset / width / container size of a UDT bit-field <c>o.field</c>, or null when it is not a bit-field.</summary>
  private (string Storage, int Offset, int Width, int ContainerBits)? BitFieldOf(PbType udt, string member)
    => udt is UdtType u && this._bitFields.TryGetValue(u.Name + "." + member, out var info) ? info : null;

  /// <summary>
  /// Builds the MoveNext state machine for a generator body of TOP-LEVEL yields. Each YIELD k
  /// stores its value into the Current backing field, records resume state k, returns true and
  /// EXITs; a SELECT CASE on $state dispatches to the label after each yield on the next call,
  /// and the tail returns false. (Yields inside loops / nested control flow are a later wave.)
  /// </summary>
  private IReadOnlyList<Statement> BuildMoveNextBody(SourcePosition pos, IReadOnlyList<Statement> genBody, string currentField, List<TypeField> fields) {
    Expression Int(long v) => new IntegerLiteralExpr(pos, v, TypeSuffix.None);
    var ctx = new GenLower(pos, currentField, fields);
    // structured TRY / CATCH / FINALLY is the only error model a generator supports: the inline
    // ON ERROR / RESUME handler arms a stack frame a YIELD's EXIT would unwind, so reject it
    if (ContainsOnError(genBody))
      this.Error(pos, "ON ERROR / RESUME is not supported in a generator (a YIELD unwinds the handler frame) - use TRY / CATCH / FINALLY instead");
    // a YIELD inside a TRY needs the saved-handler enumerator fields and per-frame re-arming
    var hasTry = ContainsYieldingTry(genBody);
    if (hasTry) {
      ctx.HOnerr = ThisField(pos, GeneratedPrefix + "gonerr");
      ctx.HBp = ThisField(pos, GeneratedPrefix + "gbp");
      ctx.HSp = ThisField(pos, GeneratedPrefix + "gsp");
    }
    this.LowerGenBody(genBody, ctx);
    if (ContainsYield(ctx.Body))
      this.Error(pos, "a YIELD here is not yet supported in a generator (the state machine cannot re-enter this construct)");

    var state = ThisField(pos, GeneratedPrefix + "state");
    var arms = new List<CaseArm> { new(pos, [new CaseSelector(pos, Int(0), null, null)], [new GotoStmt(pos, "$start")]) };
    arms.AddRange(ctx.Dispatch);
    arms.Add(new CaseArm(pos, [], [new GotoStmt(pos, "$done")]));   // exhausted / past the last yield

    var body = new List<Statement>();
    // snapshot the caller's ON ERROR handler this invocation, so a YIELD inside a TRY can restore it
    if (hasTry)
      body.Add(new HandlerSaveStmt(pos, ctx.HOnerr!, ctx.HBp!, ctx.HSp!));
    body.Add(new SelectStmt(pos, state, arms));
    body.Add(new LabelStmt(pos, "$start"));
    body.AddRange(ctx.Body);
    body.Add(new LabelStmt(pos, "$done"));
    body.Add(new AssignStmt(pos, state, Int(-1)));
    body.Add(new AssignStmt(pos, new NameExpr(pos, "MoveNext", TypeSuffix.None), Int(0)));
    return body;
  }

  /// <summary>True when a body contains an inline ON ERROR / RESUME handler (which a generator cannot host across a YIELD), recursing nested blocks but not nested procedures.</summary>
  private static bool ContainsOnError(IReadOnlyList<Statement> body) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => ContainsOnError(body));
    foreach (var s in body) {
      if (s is OnErrorStmt or ResumeStmt)
        return true;
      if (s is SubDecl or FunctionDecl or DefFnDecl)
        continue;
      foreach (var block in ChildBlocks(s))
        if (ContainsOnError(block))
          return true;
    }
    return false;
  }

  /// <summary>True when a generator body contains a TRY whose protected region (or catch/finally) yields - it needs the saved-handler fields and per-frame re-arming.</summary>
  private static bool ContainsYieldingTry(IReadOnlyList<Statement> body) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => ContainsYieldingTry(body));
    foreach (var s in body) {
      if (s is TryStmt && ContainsYield([s]))
        return true;
      if (s is SubDecl or FunctionDecl or DefFnDecl)
        continue;
      foreach (var block in ChildBlocks(s))
        if (ContainsYieldingTry(block))
          return true;
    }
    return false;
  }

  /// <summary>Mutable state threaded through the generator-body flattening: the linearized output, the SELECT dispatch arms, and the running yield/label counters.</summary>
  private sealed class GenLower(SourcePosition pos, string currentField, List<TypeField> fields) {
    public readonly SourcePosition Pos = pos;
    public readonly string CurrentField = currentField;
    public readonly List<Statement> Body = [];
    public readonly List<CaseArm> Dispatch = [];
    public int State;
    public int Label;
    // generator-in-TRY: the enumerator fields that save the ON ERROR handler triple (null when the
    // generator has no yielding TRY), and the catch label of the TRY whose body is currently lowering
    // (non-null only while inside that body, so a YIELD there disarms before EXIT and re-arms on resume).
    public MemberExpr? HOnerr, HBp, HSp;
    public string? TryCatchLabel;
    public HandlerRestoreStmt Restore() => new(this.Pos, this.HOnerr!, this.HBp!, this.HSp!);

    // Every flattened dispatcher runs in the same MoveNext frame. The enclosing label is known
    // lexically, so leaving an inner TRY only needs to re-arm that label (not a stack of saved SPs).
    public Statement RestoreEnclosing() => this.TryCatchLabel is { } enclosing
      ? new HandlerArmStmt(this.Pos, enclosing, PreserveError: true)
      : this.Restore();

    public MemberExpr AddPendingErrorField(string name) {
      fields.Add(new(this.Pos, name, new TypeName(this.Pos, BuiltinType.Integer), null));
      return ThisField(this.Pos, name);
    }
  }

  /// <summary>
  /// Flattens a generator body into the MoveNext state machine: each YIELD becomes set-current /
  /// record-state / return-true / EXIT / resume-label (and a dispatch arm); FOR / WHILE-DO / IF that
  /// contain a YIELD are lowered to label+GOTO form so the resume can re-enter mid-block; constructs
  /// with no YIELD (and any other statement) pass through unchanged (their variable references are
  /// captured to enumerator fields when the body is bound).
  /// </summary>
  private void LowerGenBody(IReadOnlyList<Statement> body, GenLower g) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.LowerGenBody(body, g));
      return;
    }
    var pos = g.Pos;
    Expression Int(long v) => new IntegerLiteralExpr(pos, v, TypeSuffix.None);
    string NewLabel() => GeneratedPrefix + "L" + ++g.Label;

    foreach (var s in body)
      switch (s) {
        case YieldStmt y: {
          var k = ++g.State;
          var resume = GeneratedPrefix + "r" + k;
          g.Dispatch.Add(new CaseArm(pos, [new CaseSelector(pos, Int(k), null, null)], [new GotoStmt(pos, resume)]));
          g.Body.Add(new AssignStmt(pos, ThisField(pos, g.CurrentField), y.Value));
          g.Body.Add(new AssignStmt(pos, ThisField(pos, GeneratedPrefix + "state"), Int(k)));
          if (g.TryCatchLabel is not null)
            g.Body.Add(g.Restore());                          // disarm our dispatcher before the consumer runs
          g.Body.Add(new AssignStmt(pos, new NameExpr(pos, "MoveNext", TypeSuffix.None), Int(-1)));
          g.Body.Add(new ExitStmt(pos, ExitKind.Function));
          g.Body.Add(new LabelStmt(pos, resume));
          if (g.TryCatchLabel is { } rearm)
            g.Body.Add(new HandlerArmStmt(pos, rearm, PreserveError: true)); // re-arm for this fresh MoveNext frame
          break;
        }

        case ForStmt f when ContainsYield([f]): {
          var ascending = f.Step switch { null => true, IntegerLiteralExpr { Value: var v } => v >= 0, _ => (bool?)null };
          if (ascending is null) {
            this.Error(pos, "a generator FOR loop with a non-constant STEP and a YIELD is not yet supported");
            ascending = true;
          }
          var top = NewLabel();
          var end = NewLabel();
          g.Body.Add(new AssignStmt(pos, f.Variable, f.From));
          g.Body.Add(new LabelStmt(pos, top));
          g.Body.Add(new IfStmt(pos, new BinaryExpr(pos, ascending.Value ? BinaryOp.Greater : BinaryOp.Less, f.Variable, f.To), [new GotoStmt(pos, end)], [], null));
          this.LowerGenBody(f.Body, g);
          g.Body.Add(new AssignStmt(pos, f.Variable, new BinaryExpr(pos, BinaryOp.Add, f.Variable, f.Step ?? Int(1))));
          g.Body.Add(new GotoStmt(pos, top));
          g.Body.Add(new LabelStmt(pos, end));
          break;
        }

        case DoLoopStmt d when ContainsYield([d]): {
          var top = NewLabel();
          var end = NewLabel();
          g.Body.Add(new LabelStmt(pos, top));
          if (d.PreTest != LoopTestKind.None)
            g.Body.Add(new IfStmt(pos, LoopExitCondition(d.PreTest, d.PreCondition!), [new GotoStmt(pos, end)], [], null));
          this.LowerGenBody(d.Body, g);
          if (d.PostTest != LoopTestKind.None)
            g.Body.Add(new IfStmt(pos, LoopExitCondition(d.PostTest, d.PostCondition!), [new GotoStmt(pos, end)], [], null));
          g.Body.Add(new GotoStmt(pos, top));
          g.Body.Add(new LabelStmt(pos, end));
          break;
        }

        case IfStmt i when ContainsYield([i]): {
          var end = NewLabel();
          var arms = new List<(Expression Condition, IReadOnlyList<Statement> Body)> { (i.Condition, i.Then) };
          arms.AddRange(i.ElseIfs);
          var labels = arms.Select(_ => NewLabel()).ToList();
          for (var k = 0; k < arms.Count; ++k)
            g.Body.Add(new IfStmt(pos, arms[k].Condition, [new GotoStmt(pos, labels[k])], [], null));
          if (i.Else != null)
            this.LowerGenBody(i.Else, g);
          g.Body.Add(new GotoStmt(pos, end));
          for (var k = 0; k < arms.Count; ++k) {
            g.Body.Add(new LabelStmt(pos, labels[k]));
            this.LowerGenBody(arms[k].Body, g);
            g.Body.Add(new GotoStmt(pos, end));
          }
          g.Body.Add(new LabelStmt(pos, end));
          break;
        }

        case SelectStmt sel when ContainsYield([sel]): {
          // SELECT CASE with a YIELD: fan out to per-arm labels (first match wins, CASE ELSE last),
          // like IF. The subject is compared once per arm, so it must be side-effect-free to repeat;
          // a plain variable / field / literal is idempotent, anything else is rejected.
          if (sel.Subject is not (NameExpr or MemberExpr or IntegerLiteralExpr or FloatLiteralExpr or StringLiteralExpr)) {
            this.Error(pos, "a YIELD inside SELECT CASE needs a simple subject (a variable, field, or literal)");
            g.Body.Add(s);
            break;
          }
          var valueArms = sel.Arms.Where(a => a.Selectors.Count > 0).ToList();
          var elseArm = sel.Arms.FirstOrDefault(a => a.Selectors.Count == 0);
          var end = NewLabel();
          var labels = valueArms.Select(_ => NewLabel()).ToList();
          for (var k = 0; k < valueArms.Count; ++k)
            g.Body.Add(new IfStmt(pos, CaseArmCondition(sel.Subject, valueArms[k].Selectors), [new GotoStmt(pos, labels[k])], [], null));
          if (elseArm != null)
            this.LowerGenBody(elseArm.Body, g);
          g.Body.Add(new GotoStmt(pos, end));
          for (var k = 0; k < valueArms.Count; ++k) {
            g.Body.Add(new LabelStmt(pos, labels[k]));
            this.LowerGenBody(valueArms[k].Body, g);
            g.Body.Add(new GotoStmt(pos, end));
          }
          g.Body.Add(new LabelStmt(pos, end));
          break;
        }

        case ForEachStmt fe when this._foreachEnumField.TryGetValue(fe, out var feInfo): {
          // iterate an inner generator while yielding: drive its persistent enumerator field
          // (THIS.$feN) by hand so the outer resume re-enters the inner iteration mid-stream
          var enumField = ThisField(pos, feInfo.Field);
          // Construct directly into the persistent field, recursively for sequence adapters.
          this.BuildSequenceConstruction(enumField, feInfo.Call, g.Body);
          var top = NewLabel();
          var end = NewLabel();
          g.Body.Add(new LabelStmt(pos, top));
          g.Body.Add(new IfStmt(pos, new UnaryExpr(pos, UnaryOp.Not, new MemberExpr(pos, enumField, "MoveNext", TypeSuffix.None)), [new GotoStmt(pos, end)], [], null));
          g.Body.Add(new AssignStmt(pos, fe.Variable, new MemberExpr(pos, enumField, "Current", TypeSuffix.None)));
          this.LowerGenBody(fe.Body, g);
          g.Body.Add(new GotoStmt(pos, top));
          g.Body.Add(new LabelStmt(pos, end));
          break;
        }

        case TryStmt tr when ContainsYield([tr]): {
          // On suspension restore the caller's handler; on leaving this protected body restore
          // the enclosing dispatcher, which also protects yields in our CATCH and FINALLY.
          var enclosing = g.TryCatchLabel;
          var catchL = NewLabel();
          var afterL = NewLabel();
          g.Body.Add(new HandlerArmStmt(pos, catchL));
          g.TryCatchLabel = catchL;
          this.LowerGenBody(tr.Body, g);                 // protected body (its YIELDs disarm / re-arm)
          g.TryCatchLabel = enclosing;
          // normal completion: leave the protected body, run FINALLY, skip the catch
          g.Body.Add(g.RestoreEnclosing());
          if (tr.Finally != null)
            this.LowerGenBody(tr.Finally, g);
          g.Body.Add(new GotoStmt(pos, afterL));
          // fault path: rt_raise restored SP/BP to the armed frame and jumped here
          g.Body.Add(new LabelStmt(pos, catchL));
          g.Body.Add(g.RestoreEnclosing());
          MemberExpr? pending = null;
          if (tr.Catch != null)
            this.LowerGenBody(tr.Catch, g);
          else {
            // FINALLY may suspend or handle another error; the original error must survive both.
            pending = g.AddPendingErrorField(GeneratedPrefix + "gerr" + ++g.Label);
            g.Body.Add(new AssignStmt(pos, pending, new NameExpr(pos, "ERR", TypeSuffix.None)));
          }
          if (tr.Finally != null)
            this.LowerGenBody(tr.Finally, g);
          if (pending != null)
            g.Body.Add(new ErrorStmt(pos, pending));
          g.Body.Add(new LabelStmt(pos, afterL));
          break;
        }

        default:
          g.Body.Add(s);
          break;
      }
  }

  /// <summary>The condition under which a loop EXITs: WHILE c exits on NOT c, UNTIL c exits on c.</summary>
  private static Expression LoopExitCondition(LoopTestKind kind, Expression condition)
    => kind == LoopTestKind.While ? new UnaryExpr(condition.Position, UnaryOp.Not, condition) : condition;

  /// <summary>The boolean condition for a CASE arm: the OR of its selectors against the subject (value -> equal, x TO y -> in range, IS &lt;rel&gt; v -> the relation).</summary>
  private static Expression CaseArmCondition(Expression subject, IReadOnlyList<CaseSelector> selectors) {
    Expression? result = null;
    foreach (var sel in selectors) {
      var pos = sel.Position;
      Expression one = sel switch {
        { IsComparison: { } cmp } => new BinaryExpr(pos, cmp switch {
          CaseComparison.Equal => BinaryOp.Equal,
          CaseComparison.NotEqual => BinaryOp.NotEqual,
          CaseComparison.Less => BinaryOp.Less,
          CaseComparison.LessEqual => BinaryOp.LessEqual,
          CaseComparison.Greater => BinaryOp.Greater,
          _ => BinaryOp.GreaterEqual,
        }, subject, sel.Value!),
        { RangeUpper: { } upper } => new BinaryExpr(pos, BinaryOp.And,
          new BinaryExpr(pos, BinaryOp.GreaterEqual, subject, sel.Value!),
          new BinaryExpr(pos, BinaryOp.LessEqual, subject, upper)),
        _ => new BinaryExpr(pos, BinaryOp.Equal, subject, sel.Value!),
      };
      result = result == null ? one : new BinaryExpr(pos, BinaryOp.Or, result, one);
    }
    return result ?? new IntegerLiteralExpr(subject.Position, 0, TypeSuffix.None);
  }

  /// <summary>
  /// pb36 generator: lowers a generator FUNCTION (a body containing YIELD) to a first-class
  /// enumerator TYPE named after the generator. The enumerator holds the resume state ($state)
  /// and the captured parameters ($param), exposes a Current auto-property (its $Current backing
  /// holds the last yielded value), and a MoveNext / Reset built on the TYPE-member machinery.
  /// Calling the generator (e = Gen(args)) only constructs an instance (see the AssignStmt path) -
  /// the body does not run until the first MoveNext. MoveNext is the YIELD state machine
  /// (<see cref="BuildMoveNextBody"/>): it resumes after the last YIELD and runs to the next one.
  /// </summary>
  private void SynthesizeGenerator(FunctionDecl f) {
    this._generatorNames.Add(f.Name);
    var pos = f.Position;
    var intType = new TypeName(pos, BuiltinType.Integer);
    var elementType = f.ReturnType ?? intType;

    var paramNames = new HashSet<string>(f.Parameters.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
    var captures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var seededParams = new List<string>();
    var fields = new List<TypeField> { new(pos, GeneratedPrefix + "state", intType, null) };
    foreach (var p in f.Parameters) {
      // an explicit AS type, else the scalar/string type implied by the name suffix / DEFtype
      var paramType = p.Type ?? LocalFieldTypeName(pos, this.TypeFromSuffixOrDefault(p.Name, p.Suffix));
      if (paramType is null) {
        this.Error(pos, $"generator parameter '{p.Name}' has an unsupported type (only scalars and strings persist across YIELDs)");
        continue;
      }
      fields.Add(new(pos, GeneratedPrefix + p.Name, paramType, null));
      captures[p.Name] = GeneratedPrefix + p.Name;
      seededParams.Add(p.Name);
    }

    // locals assigned in the body persist across resumes as enumerator fields, typed as the body's
    // DIM declares them (DIM v AS LONG), else by suffix/DEFtype
    var declared = new Dictionary<string, TypeName>(StringComparer.OrdinalIgnoreCase);
    foreach (var dim in AstWalker.DescendantNodes(f.Body).OfType<DimStmt>())
      foreach (var v in dim.Variables)
        if (v is { ArrayBounds: null, Type: { } declaredType })
          declared.TryAdd(v.Name, declaredType);
    var locals = new Dictionary<string, TypeSuffix>(StringComparer.OrdinalIgnoreCase);
    CollectAssignedNames(f.Body, locals);
    foreach (var (local, suffix) in locals) {
      if (paramNames.Contains(local) || captures.ContainsKey(local))
        continue;
      if ((suffix == TypeSuffix.None && declared.TryGetValue(local, out var dimType) ? dimType
          : LocalFieldTypeName(pos, this.TypeFromSuffixOrDefault(local, suffix))) is not { } localType) {
        this.Error(pos, $"generator local '{local}' has an unsupported type (only scalars and strings persist across YIELDs)");
        continue;
      }
      fields.Add(new(pos, GeneratedPrefix + local, localType, null));
      captures[local] = GeneratedPrefix + local;
    }

    // a FOR EACH over another generator, when the body yields (so the outer resume must re-enter the
    // inner iteration), needs the inner enumerator to persist across the outer YIELDs - give it a
    // UDT-typed field in THIS, recorded by node identity so the MoveNext lowering reuses it
    var feIndex = 0;
    foreach (var (fe, call) in this.YieldingForEachOverGenerator(f.Body)) {
      var field = GeneratedPrefix + "fe" + ++feIndex;
      fields.Add(new(pos, field, new TypeName(pos, BuiltinType.None, UserTypeName: call.Name), null));
      this._foreachEnumField[fe] = (field, call);
    }

    // a YIELD inside a TRY needs three WORD fields to hold the caller's ON ERROR handler triple
    // across suspensions (the stack-based save the normal TRY uses can't survive a YIELD's EXIT)
    if (ContainsYieldingTry(f.Body))
      foreach (var h in new[] { "gonerr", "gbp", "gsp" })
        fields.Add(new(pos, GeneratedPrefix + h, intType, null));

    var members = new List<TypeMember> {
      new(pos, TypeMemberKind.PropertyGet, "Current", f.Suffix, [], elementType, [], IsAuto: true),
      new(pos, TypeMemberKind.Function, "MoveNext", TypeSuffix.None, [], intType,
        BuildMoveNextBody(pos, f.Body, GeneratedPrefix + "Current", fields)),
      new(pos, TypeMemberKind.Sub, "Reset", TypeSuffix.None, [], null,
        [new AssignStmt(pos, ThisField(pos, GeneratedPrefix + "state"), new IntegerLiteralExpr(pos, 0, TypeSuffix.None))]),
    };

    var decl = new TypeDecl(pos, f.Name, fields) { Members = members };
    var backing = PropertyBackingFields(decl);
    var allFields = backing.Count == 0
      ? (IReadOnlyList<TypeField>)fields
      : [.. fields, .. backing.Select(b => new TypeField(pos, b.Field, b.Type, null))];
    this.DefineUdt(f.Name, allFields, isUnion: false, pos);
    this.DefineTypeMembers(decl, backing.ToDictionary(b => b.Prop, b => b, StringComparer.OrdinalIgnoreCase));

    // MoveNext reads every captured parameter/local as THIS.$name so state persists across resumes;
    // a construction call seeds the parameter fields from its arguments (parameters only, in order)
    this._generatorParams[f.Name] = seededParams;
    if (this._model.Procedures.TryGetValue(f.Name + ".MoveNext", out var moveNext))
      moveNext.GeneratorCaptures = captures;
  }

  /// <summary>True for the synthesized MoveNext of a generator's enumerator TYPE (<c>Gen.MoveNext</c>).</summary>
  private bool IsGeneratorMoveNext(ProcedureSymbol proc)
    => proc.Name.EndsWith(".MoveNext", StringComparison.OrdinalIgnoreCase)
      && this._generatorNames.Contains(proc.Name[..^".MoveNext".Length]);

  /// <summary>
  /// Prefix for every compiler-synthesized name that shares the user's variable / field
  /// namespace (property backing fields, generator state-machine fields, ...). A user
  /// identifier must START with an ASCII letter (see <c>Lexer.IsIdentifierStart</c>), so a
  /// leading <c>$</c> can never be typed in source - these names cannot clash with user code.
  /// Procedure names use a different guard (an embedded '.', also non-typeable).
  /// </summary>
  internal const string GeneratedPrefix = "$";

  /// <summary>
  /// The hidden backing field synthesized for each property that has storage: name (<c>$Prop</c>) and
  /// type (GET result / SET value type). Only an auto-implemented accessor or a body that names FIELD
  /// uses one - a computed property (<c>PROPERTY GET Area AS LONG = THIS.W * THIS.H</c>) adds nothing
  /// to the instance.
  /// </summary>
  private static List<(string Prop, string Field, TypeName Type)> PropertyBackingFields(TypeDecl t) {
    var result = new List<(string, string, TypeName)>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var m in t.Members) {
      if (m.Kind is not (TypeMemberKind.PropertyGet or TypeMemberKind.PropertySet) || !seen.Add(m.Name))
        continue;
      if (PropertyType(t, m.Name) is { } type && PropertyUsesStorage(t, m.Name))
        result.Add((m.Name, GeneratedPrefix + m.Name, type));
    }
    return result;
  }

  private static bool PropertyUsesStorage(TypeDecl t, string prop)
    => t.Members.Any(m => m.Kind is TypeMemberKind.PropertyGet or TypeMemberKind.PropertySet
      && m.Name.Equals(prop, StringComparison.OrdinalIgnoreCase)
      && (m.IsAuto || AstWalker.DescendantNodes(m.Body).Any(n => n is NameExpr { Suffix: TypeSuffix.None } name
        && name.Name.Equals("FIELD", StringComparison.OrdinalIgnoreCase))));

  /// <summary>The declared type of a property: a GET result type or a SET value type (AS).</summary>
  private static TypeName? PropertyType(TypeDecl t, string prop)
    => t.Members.Where(m => m.Kind is TypeMemberKind.PropertyGet or TypeMemberKind.PropertySet
        && m.Name.Equals(prop, StringComparison.OrdinalIgnoreCase))
      .Select(m => m.ReturnType).FirstOrDefault(rt => rt is not null);

  /// <summary>
  /// FIELD inside a PROPERTY accessor names the property's backing field. A property without a
  /// declared type has none, and FIELD would silently become an implicit variable (which also lifts
  /// to an invalid pb35 <c>FIELD = ...</c> line), so that use is reported. True when reported.
  /// </summary>
  private bool IsFieldWithoutBacking(NameExpr name, Scope scope) {
    if (name.Suffix != TypeSuffix.None || !name.Name.Equals("FIELD", StringComparison.OrdinalIgnoreCase)
        || scope.Proc is not { BackingField: null } proc || !IsPropertyAccessor(proc.Name))
      return false;
    this.Error(name.Position, "FIELD names the property's backing field, and this property has none: give the property an AS type");
    return true;
  }

  private static bool IsPropertyAccessor(string procName)
    => procName.Contains(".get_", StringComparison.OrdinalIgnoreCase) || procName.Contains(".set_", StringComparison.OrdinalIgnoreCase);

  /// <summary>The lifted-procedure name of a TYPE member: <c>Type.M</c>, <c>Type.get_P</c>, <c>Type.set_P</c>.</summary>
  private static string MemberProcName(string typeName, TypeMember m) => m.Kind switch {
    TypeMemberKind.PropertyGet => $"{typeName}.get_{m.Name}",
    TypeMemberKind.PropertySet => $"{typeName}.set_{m.Name}",
    _ => $"{typeName}.{m.Name}",
  };

  /// <summary>Whether a lifted member procedure of the given mangled name exists.</summary>
  private bool HasMemberProc(string name)
    => this._model.Procedures.ContainsKey(name) || this._model.Overloads.ContainsKey(name);

  /// <summary>The lifted method name of an overloadable binary operator (op_Add, op_Eq, ...), or null when the operator cannot be overloaded.</summary>
  private static string? OperatorMethodName(BinaryOp op) => op switch {
    BinaryOp.Add => "op_Add", BinaryOp.Subtract => "op_Sub", BinaryOp.Multiply => "op_Mul",
    BinaryOp.Divide => "op_Div", BinaryOp.IntegerDivide => "op_IDiv", BinaryOp.Power => "op_Pow",
    BinaryOp.Modulo => "op_Mod", BinaryOp.Equal => "op_Eq", BinaryOp.NotEqual => "op_Ne",
    BinaryOp.Less => "op_Lt", BinaryOp.Greater => "op_Gt", BinaryOp.LessEqual => "op_Le", BinaryOp.GreaterEqual => "op_Ge",
    BinaryOp.And => "op_And", BinaryOp.Or => "op_Or", BinaryOp.Xor => "op_Xor",
    _ => null,
  };

  /// <summary>The lifted operator-method name for a UDT left operand of <paramref name="op"/> when such an operator is defined; null otherwise.</summary>
  private string? UdtOperatorProc(PbType left, BinaryOp op)
    => left is UdtType lu && OperatorMethodName(op) is { } n && this.HasMemberProc($"{lu.Name}.{n}") ? $"{lu.Name}.{n}" : null;

  /// <summary>
  /// pb36 method call: <c>o.M(args)</c> when <c>o</c> is a UDT whose member <c>M</c> is a
  /// lifted method (not an array field). Desugars the node to <c>Type.M(o, args)</c> - the
  /// receiver is passed as the BYREF THIS first argument (a UDT lvalue passes by address
  /// naturally) - binds that call, and returns its type. Null when it is not a method call.
  /// </summary>
  private PbType? TryBindMemberCall(Expression node, MemberExpr member, IReadOnlyList<Expression> args, Scope scope) {
    if (this.BindExpression(member.Target, scope) is not UdtType udt)
      return null;
    if (udt.FindField(member.Member) != null)
      return null;                                  // an array-field index, not a method
    var procName = $"{udt.Name}.{member.Member}";
    if (!this.HasMemberProc(procName))
      return null;

    var callArgs = new List<Expression>(args.Count + 1) { member.Target };
    callArgs.AddRange(args);
    var call = new CallOrIndexExpr(node.Position, procName, TypeSuffix.None, callArgs);
    var type = this.BindExpression(call, scope);
    this._model.Desugared[node] = call;
    return type;
  }

  private int _foreachCounter;
  private int _destructureCounter;

  /// <summary>
  /// pb36 tuple destructuring <c>a, b = expr</c>: bind the source tuple (a tuple-returning call writes a
  /// hidden temp via struct return; a tuple value is read in place) and assign each element to its target.
  /// </summary>
  private void BindDestructure(DestructureStmt ds, Scope scope) {
    var pos = ds.Position;

    // pb36 parallel assignment: a, b = (b, a). Evaluate every right-hand value into a fresh temp first,
    // then assign each target - so a swap (and any aliasing case) is correct (simultaneous semantics).
    if (ds.Value is TupleExpr lit) {
      if (lit.Elements.Count != ds.Targets.Count) {
        this.Error(pos, $"parallel assignment has {ds.Targets.Count} targets but {lit.Elements.Count} values");
        return;
      }
      var parallel = new List<Statement>();
      var temps = new List<Expression>();
      foreach (var element in lit.Elements) {
        var temp = this.DeclareHidden(scope, pos, "destr" + ++this._destructureCounter, this.BindExpression(element, scope));
        parallel.Add(new AssignStmt(pos, temp, element));
        temps.Add(temp);
      }
      for (var i = 0; i < ds.Targets.Count; ++i)
        parallel.Add(new AssignStmt(pos, ds.Targets[i], temps[i]));
      var litGroup = new GroupStmt(pos, parallel);
      this.BindStatement(litGroup, scope);
      this._model.DesugaredStatements[ds] = litGroup;
      return;
    }

    var pre = new List<Statement>();
    Expression source;
    UdtType udt;

    if (ds.Value is CallOrIndexExpr vc
        && (this._genericProcs.ContainsKey(vc.Name)
              ? this.ResolveGenericCall(vc.Name, vc.Arguments, pos, scope, vc.TypeArguments)
              : this._model.Overloads.TryGetValue(vc.Name, out var os) ? os.FirstOrDefault(p => p.IsFunction) : null)
            is { HasSretParam: true, ReturnType: UdtType callUdt }) {
      // a tuple-returning function writes its result straight into a hidden temp (no copy)
      udt = callUdt;
      source = this.DeclareHidden(scope, pos, "destr" + ++this._destructureCounter, udt);
      pre.Add(new CallStmt(pos, vc.Name, [.. vc.Arguments, source], UsedCallKeyword: false, vc.TypeArguments));
    } else if (this.BindExpression(ds.Value, scope) is UdtType valueUdt) {
      udt = valueUdt;
      source = ds.Value;   // a tuple variable / field - read its elements in place
    } else {
      this.Error(pos, "the right-hand side of a destructuring assignment must be a tuple");
      return;
    }

    if (udt.Fields.Count < ds.Targets.Count)
      this.Error(pos, $"destructuring expects {ds.Targets.Count} elements but the tuple has {udt.Fields.Count}");
    var stmts = new List<Statement>(pre);
    for (var i = 0; i < ds.Targets.Count; ++i)
      stmts.Add(new AssignStmt(pos, ds.Targets[i], new MemberExpr(pos, source, "Item" + (i + 1), TypeSuffix.None)));
    var group = new GroupStmt(pos, stmts);
    this.BindStatement(group, scope);
    this._model.DesugaredStatements[ds] = group;
  }

  /// <summary>
  /// Declares a hidden ($-prefixed, untypeable) compiler variable directly in the current scope
  /// (local in a procedure, otherwise a module global) and returns a NameExpr referring to it.
  /// Used for FOR EACH temporaries; registering it directly avoids the create-on-use path, which
  /// derives a type from the leading letter a $-name does not have.
  /// </summary>
  private NameExpr DeclareHidden(Scope scope, SourcePosition pos, string baseName, PbType type) {
    var name = GeneratedPrefix + baseName;
    var key = VariableKey(name, TypeSuffix.None);
    if (scope.Proc is { } proc)
      proc.Variables[key] = new VariableSymbol(name, type, VariableStorage.Local);
    else
      this._model.ModuleVariables[key] = new VariableSymbol(name, type, VariableStorage.Global);
    return new NameExpr(pos, name, TypeSuffix.None);
  }

  /// <summary>
  /// pb36 FOR EACH: lowers per the collection's kind. A generator call becomes the iterator
  /// loop (DIM $e AS Gen : $e = Gen() : WHILE $e.MoveNext : v = $e.Current : body : WEND, wrapped
  /// in an always-true IF so it is a single desugared statement); an array/array-call becomes the
  /// counted loop over LBOUND..UBOUND.
  /// </summary>
  private void BindForEach(ForEachStmt fe, Scope scope) {
    var pos = fe.Position;
    var array = fe.Collection switch {
      NameExpr name => this.LookupArrayVariable(name.Name, name.Suffix, scope),
      CallOrIndexExpr call => this.LookupArrayVariable(call.Name, call.Suffix, scope),
      _ => null,
    };
    if (array?.ArrayClass == ArrayClass.Arena) {
      this.Error(pos, "arena arrays cannot be used as whole collections");
      return;
    }
    Statement lowered;
    var collection = fe.Collection is CallOrIndexExpr sequence
      ? this.PrepareSequence(sequence, scope) ?? sequence
      : fe.Collection;
    if (collection is CallOrIndexExpr gen && this._generatorNames.Contains(gen.Name)
        && this._model.Udts.TryGetValue(gen.Name, out var enumType)) {
      // a hidden enumerator variable holds the iterator; register it directly (a synthesized DIM
      // would miss the pre-pass, so the construct could not see it as a UDT-typed variable)
      var enumVar = this.DeclareHidden(scope, pos, "foreach" + ++this._foreachCounter, enumType);
      var construct = new AssignStmt(pos, enumVar, gen);
      var loopBody = new List<Statement> { new AssignStmt(pos, fe.Variable, new MemberExpr(pos, enumVar, "Current", TypeSuffix.None)) };
      loopBody.AddRange(fe.Body);
      var loop = new DoLoopStmt(pos, LoopTestKind.While, new MemberExpr(pos, enumVar, "MoveNext", TypeSuffix.None), LoopTestKind.None, null, loopBody);
      lowered = new GroupStmt(pos, [construct, loop]);
    } else if (collection is NameExpr enumerator
        && this.ResolveVariable(enumerator.Name, enumerator.Suffix, scope, create: false)?.Type is UdtType stored
        && this._generatorNames.Contains(stored.Name)) {
      var loopBody = new List<Statement> {
        new AssignStmt(pos, fe.Variable, new MemberExpr(pos, enumerator, "Current", TypeSuffix.None)),
      };
      loopBody.AddRange(fe.Body);
      lowered = new DoLoopStmt(pos, LoopTestKind.While,
        new MemberExpr(pos, enumerator, "MoveNext", TypeSuffix.None), LoopTestKind.None, null, loopBody);
    } else if (fe.Collection is CallOrIndexExpr { Arguments: [RangeArgExpr feRange] } feSrc
        && this.LookupArrayVariable(feSrc.Name, feSrc.Suffix, scope) is { Type: ArrayType { Rank: 1 } }) {
      // pb36 slice iteration: FOR EACH v IN a(lo TO hi) - a counted loop over the slice
      var n = ++this._sliceCounter;
      var srcRef = new NameExpr(pos, feSrc.Name, feSrc.Suffix);
      Expression Bound(Expression? bound, bool isLower) {
        var ubound = new CallOrIndexExpr(pos, "UBOUND", TypeSuffix.None, [srcRef]);
        return bound switch {
          null => isLower ? new CallOrIndexExpr(pos, "LBOUND", TypeSuffix.None, [srcRef]) : ubound,
          FromEndExpr fe2 => new BinaryExpr(pos, BinaryOp.Subtract, ubound,
            new BinaryExpr(pos, BinaryOp.Subtract, fe2.Index, new IntegerLiteralExpr(pos, 1, TypeSuffix.None))),
          _ => bound,
        };
      }
      var index = this.DeclareHidden(scope, pos, "foreach" + ++this._foreachCounter, PbType.Long);
      var body = new List<Statement> { new AssignStmt(pos, fe.Variable, new CallOrIndexExpr(pos, feSrc.Name, feSrc.Suffix, [index])) };
      body.AddRange(fe.Body);
      lowered = new ForStmt(pos, index, Bound(feRange.Lo, isLower: true), Bound(feRange.Hi, isLower: false), null, body);
    } else {
      var (name, suffix) = fe.Collection switch {
        NameExpr n => (n.Name, n.Suffix),
        CallOrIndexExpr { Arguments.Count: 0 } c => (c.Name, c.Suffix),
        _ => ((string?)null, TypeSuffix.None),
      };
      if (name is null) {
        this.Error(pos, "FOR EACH expects an array, a slice or a generator");
        return;
      }
      var index = this.DeclareHidden(scope, pos, "foreach" + ++this._foreachCounter, PbType.Long);
      var arrayRef = new NameExpr(pos, name, suffix);
      var loopBody = new List<Statement> { new AssignStmt(pos, fe.Variable, new CallOrIndexExpr(pos, name, suffix, [index])) };
      loopBody.AddRange(fe.Body);
      lowered = new ForStmt(pos, index,
        new CallOrIndexExpr(pos, "LBOUND", TypeSuffix.None, [arrayRef]),
        new CallOrIndexExpr(pos, "UBOUND", TypeSuffix.None, [arrayRef]),
        null, loopBody);
    }
    this.BindStatement(lowered, scope);
    this._model.DesugaredStatements[fe] = lowered;
  }

  /// <summary>pb36 statement-form method call <c>o.M(args)</c>: desugars to <c>Type.M(o, args)</c>.</summary>
  private void BindMemberCallStatement(MemberCallStmt mc, Scope scope) {
    if (this.BindExpression(mc.Receiver, scope) is not UdtType udt) {
      this.Error(mc.Position, "member call on a non-TYPE value");
      return;
    }
    var procName = $"{udt.Name}.{mc.Member}";
    if (!this.HasMemberProc(procName)) {
      this.Error(mc.Position, $"TYPE {udt.Name} has no method {mc.Member}");
      return;
    }
    var args = new List<Expression>(mc.Arguments.Count + 1) { mc.Receiver };
    args.AddRange(mc.Arguments);
    var call = new CallStmt(mc.Position, procName, args, UsedCallKeyword: false);
    this.BindCallStatement(call, scope);
    this._model.DesugaredStatements[mc] = call;
  }

  /// <summary>
  /// pb36 property set <c>o.P = x</c>: when <c>P</c> is not a field but a PROPERTY SET exists,
  /// desugars the assignment to <c>Type.set_P(o, x)</c>. Returns false for a plain field store.
  /// </summary>
  private bool TryBindPropertySet(AssignStmt a, MemberExpr m, Scope scope) {
    if (this.BindExpression(m.Target, scope) is not UdtType udt)
      return false;
    if (udt.FindField(m.Member) != null)
      return false;
    var setter = $"{udt.Name}.set_{m.Member}";
    if (!this.HasMemberProc(setter))
      return false;
    // READONLY: a property may be set only while constructing (the setter mutates a write-once field)
    if (this._readonlyTypes.Contains(udt.Name) && !IsInConstructorOf(udt.Name, scope))
      this.Error(m.Position, $"property '{m.Member}' of READONLY TYPE {udt.Name} can be set only in its constructor");
    var call = new CallStmt(a.Position, setter, [m.Target, a.Value], UsedCallKeyword: false);
    this.BindCallStatement(call, scope);
    this._model.DesugaredStatements[a] = call;
    return true;
  }

  /// <summary>True when the current scope is the constructor of <paramref name="udtName"/> (its lifted <c>Type.Type</c> proc).</summary>
  private static bool IsInConstructorOf(string udtName, Scope scope)
    => scope.Proc?.Name.Equals(udtName + "." + udtName, StringComparison.OrdinalIgnoreCase) == true;

  /// <summary>
  /// pb36 READONLY enforcement (compile-time): a write to a field of a READONLY TYPE is allowed only
  /// inside that type's constructor, or inside one of its property setters (which are themselves
  /// callable only during construction - see <see cref="TryBindPropertySet"/>). A write anywhere else
  /// is rejected.
  /// </summary>
  private void CheckReadonlyFieldWrite(MemberExpr m, Scope scope) {
    if (this.BindExpression(m.Target, scope) is not UdtType udt || !this._readonlyTypes.Contains(udt.Name))
      return;
    if (udt.FindField(m.Member) == null)
      return;                                    // not a real field (e.g. a method name) - leave to normal binding
    if (IsInConstructorOf(udt.Name, scope) || scope.Proc?.Name.StartsWith(udt.Name + ".set_", StringComparison.OrdinalIgnoreCase) == true)
      return;                                    // the constructor, or a property setter (gated to ctor scope at its call sites)
    var shown = m.Member.StartsWith(GeneratedPrefix, StringComparison.Ordinal) ? m.Member[GeneratedPrefix.Length..] : m.Member;
    this.Error(m.Position, $"field '{shown}' of READONLY TYPE {udt.Name} can be set only in its constructor");
  }

  /// <summary>True when a YIELD appears inside a nested block (loop / IF / SELECT) rather than at the top level of the body.</summary>
  private static bool ContainsNestedYield(IReadOnlyList<Statement> body) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => ContainsNestedYield(body));
    foreach (var s in body)
      if (s is not YieldStmt and not (SubDecl or FunctionDecl or DefFnDecl))
        foreach (var block in ChildBlocks(s))
          if (ContainsYield(block))
            return true;
    return false;
  }

  /// <summary>Collects the scalar variables assigned anywhere in a body (assignment / INCR-DECR target, FOR counter) with their suffixes, recursing nested blocks but not nested procedures.</summary>
  private static void CollectAssignedNames(IReadOnlyList<Statement> body, Dictionary<string, TypeSuffix> names) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => CollectAssignedNames(body, names));
      return;
    }
    foreach (var s in body) {
      switch (s) {
        case AssignStmt { Target: NameExpr a } when !IsErrorCode(a): names.TryAdd(a.Name, a.Suffix); break;
        case IncrDecrStmt { Target: NameExpr d }: names.TryAdd(d.Name, d.Suffix); break;
        case ForStmt { Variable: NameExpr c }: names.TryAdd(c.Name, c.Suffix); break;
        case ForEachStmt { Variable: NameExpr v }: names.TryAdd(v.Name, v.Suffix); break;
      }
      if (s is not (SubDecl or FunctionDecl or DefFnDecl))
        foreach (var block in ChildBlocks(s))
          CollectAssignedNames(block, names);
    }
  }

  /// <summary>Every FOR EACH over a (yield-bearing) generator that itself contains a YIELD, anywhere in a generator body (recursing nested blocks but not nested procedures) - these need a persistent inner-enumerator field.</summary>
  private IEnumerable<(ForEachStmt Statement, CallOrIndexExpr Call)> YieldingForEachOverGenerator(IReadOnlyList<Statement> body) {
    if (StackGuard.IsShort) {
      foreach (var found in StackGuard.RunOnFreshStack(() => this.YieldingForEachOverGenerator(body).ToList()))
        yield return found;
      yield break;
    }
    foreach (var s in body) {
      if (s is ForEachStmt fe && fe.Collection is CallOrIndexExpr gen && ContainsYield([fe])) {
        var call = this.PrepareSequence(gen, new Scope(null), planning: true) ?? gen;
        if (this._generatorNames.Contains(call.Name) && this._generatorParams.ContainsKey(call.Name))
          yield return (fe, call);
      }
      if (s is SubDecl or FunctionDecl or DefFnDecl)
        continue;
      foreach (var block in ChildBlocks(s))
        foreach (var inner in this.YieldingForEachOverGenerator(block))
          yield return inner;
    }
  }

  /// <summary>The AST type name for a captured generator local of resolved scalar/string type (null = unsupported, e.g. a UDT/array local).</summary>
  private static TypeName? LocalFieldTypeName(SourcePosition pos, PbType type) => type switch {
    ScalarType s => new TypeName(pos, s.Kind switch {
      ScalarKind.Byte => BuiltinType.Byte,
      ScalarKind.Word => BuiltinType.Word,
      ScalarKind.Dword => BuiltinType.Dword,
      ScalarKind.Long => BuiltinType.Long,
      ScalarKind.Quad => BuiltinType.Quad,
      ScalarKind.Single => BuiltinType.Single,
      ScalarKind.Double => BuiltinType.Double,
      ScalarKind.Ext => BuiltinType.Ext,
      ScalarKind.SByte => BuiltinType.SByte,
      ScalarKind.QWord => BuiltinType.QWord,
      _ => BuiltinType.Integer,
    }),
    StringType => new TypeName(pos, BuiltinType.String),
    _ => null,
  };

  /// <summary>True when a procedure body contains a YIELD (making it a generator); nested SUB/FUNCTION bodies are their own scope and do not count.</summary>
  private static bool ContainsYield(IReadOnlyList<Statement> body) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => ContainsYield(body));
    foreach (var s in body) {
      if (s is YieldStmt)
        return true;
      if (s is SubDecl or FunctionDecl or DefFnDecl)
        continue;
      foreach (var block in ChildBlocks(s))
        if (ContainsYield(block))
          return true;
    }
    return false;
  }

  /// <summary>Two procedures share a signature when their parameter lists have equal length and element types.</summary>
  private static bool SameSignature(ProcedureSymbol a, ProcedureSymbol b) {
    if (a.Parameters.Count != b.Parameters.Count)
      return false;
    for (var i = 0; i < a.Parameters.Count; ++i)
      if (!SameParameterType(a.Parameters[i].Type, b.Parameters[i].Type))
        return false;
    return true;
  }

  /// <summary>An array parameter is the same whatever rank each spelling settled on: a prototype's <c>m#()</c> states none.</summary>
  private static bool SameParameterType(PbType a, PbType b)
    => a is ArrayType x && b is ArrayType y ? Equals(x.Element, y.Element) : Equals(a, b);

  /// <summary>
  /// The rank of an array parameter, which its declaration does not state: <c>SUB s(m#())</c> takes
  /// an array of any shape, and the body says which by how many subscripts it indexes it with - or
  /// by the highest dimension it asks LBOUND or UBOUND about. One when the body never says.
  /// </summary>
  private static int InferArrayParameterRank(Parameter parameter, IReadOnlyList<Statement> body) {
    bool Names(string name, TypeSuffix suffix)
      => name.Equals(parameter.Name, StringComparison.OrdinalIgnoreCase)
         && (suffix == parameter.Suffix || suffix == TypeSuffix.None || parameter.Suffix == TypeSuffix.None);
    var rank = 1;
    foreach (var node in body.SelectMany(AstWalker.DescendantNodes))
      if (node is CallOrIndexExpr call) {
        if (Names(call.Name, call.Suffix))
          rank = Math.Max(rank, call.Arguments.Count);
        else if ((call.Name.Equals("UBOUND", StringComparison.OrdinalIgnoreCase) || call.Name.Equals("LBOUND", StringComparison.OrdinalIgnoreCase))
                 && call.Arguments is [NameExpr array, IntegerLiteralExpr { Value: > 0 and < 9 } dimension] && Names(array.Name, array.Suffix))
          rank = Math.Max(rank, (int)dimension.Value);
      }
    return rank;
  }

  private void RegisterProcedure(ProcedureSymbol proc) {
    this._model.ProcedureList.Add(proc);
    if (!this._model.Overloads.TryGetValue(proc.Name, out var list))
      this._model.Overloads[proc.Name] = list = [];
    proc.OverloadIndex = list.Count;
    list.Add(proc);
    this._model.Procedures.TryAdd(proc.Name, proc); // first of a name is the primary
  }

  /// <summary>Replaces a DECLARE prototype with its definition, keeping its overload slot.</summary>
  private void ReplaceProcedure(ProcedureSymbol old, ProcedureSymbol definition) {
    definition.OverloadIndex = old.OverloadIndex;
    var listIndex = this._model.ProcedureList.IndexOf(old);
    if (listIndex >= 0)
      this._model.ProcedureList[listIndex] = definition;
    else
      this._model.ProcedureList.Add(definition);
    var overloadList = this._model.Overloads[old.Name];
    var slot = overloadList.IndexOf(old);
    if (slot >= 0)
      overloadList[slot] = definition;
    if (this._model.Procedures.TryGetValue(old.Name, out var primary) && ReferenceEquals(primary, old))
      this._model.Procedures[old.Name] = definition;
  }

  /// <summary>
  /// Resolves a call to the best-matching overload of <paramref name="name"/>:
  /// the single definition when not overloaded, else the unique arity match, else
  /// the arity match with the most exact argument-type matches (PB 3.6). The
  /// arguments must already be bound (their types drive the tie-break).
  /// </summary>
  private ProcedureSymbol? ResolveOverload(string name, IReadOnlyList<Expression> args) {
    if (!this._model.Overloads.TryGetValue(name, out var set) || set.Count == 0)
      return null;
    if (set.Count == 1)
      return set[0];

    var byArity = set.Where(p => args.Count >= p.RequiredParameters && args.Count <= p.Parameters.Count).ToList();
    if (byArity.Count == 0)
      return set[0]; // no arity fits - let the argument-count diagnostic fire on the primary
    if (byArity.Count == 1)
      return byArity[0];

    ProcedureSymbol best = byArity[0];
    var bestScore = -1;
    foreach (var candidate in byArity) {
      var score = 0;
      for (var i = 0; i < args.Count && i < candidate.Parameters.Count; ++i)
        if (Equals(this._model.ExpressionTypes.GetValueOrDefault(args[i]), candidate.Parameters[i].Type))
          ++score;
      if (score > bestScore) {
        best = candidate;
        bestScore = score;
      }
    }
    return best;
  }

  private VariableSymbol BindParameter(Parameter p, int rank = 1) {
    var type = p.Type != null
      ? this.ResolveTypeName(p.Type) ?? PbType.Integer
      : this.TypeFromSuffixOrDefault(p.Name, p.Suffix);
    if (p.IsArray)
      type = new ArrayType(type, null, Rank: rank); // array parameters arrive as descriptors

    return new(p.Name, type, VariableStorage.Parameter) { ByVal = p.ByVal, Seg = p.Seg, Optional = p.Optional, DefaultValue = p.DefaultValue };
  }

  /// <summary>
  /// pb36 event: synthesizes the backing storage for <c>EVENT name AS delegate</c> - a fixed-capacity
  /// DWORD handler array and an INTEGER count, declared as module variables. <c>+=</c>/<c>-=</c> and
  /// the raising call <c>name(args)</c> desugar against these (see <see cref="BindEventAddRemove"/> /
  /// <see cref="BuildRaiseGroup"/>).
  /// </summary>
  private void SynthesizeEvent(EventDeclStmt ev) {
    if (!this.Require(LanguageFeature.Events, ev.Position))
      return;
    var pos = ev.Position;
    var arr = ev.Name + "__evh";
    var cnt = ev.Name + "__evn";
    var arrDim = new DimStmt(pos, StorageClass.Dim, false, [
      new VariableDecl(pos, arr, TypeSuffix.None, [(null, new IntegerLiteralExpr(pos, EventCapacity - 1, TypeSuffix.None))], new TypeName(pos, BuiltinType.Dword)),
    ]);
    var cntDim = new DimStmt(pos, StorageClass.Dim, false, [
      new VariableDecl(pos, cnt, TypeSuffix.None, null, new TypeName(pos, BuiltinType.Integer)),
    ]);
    this.DeclareModuleVariables(arrDim);
    this.DeclareModuleVariables(cntDim);
    this._model.MainBody.Add(arrDim);
    this._model.MainBody.Add(cntDim);
    // the delegate type's parameters drive how a raising call passes each argument: BYVAL at the declared
    // width, as every delegate call does
    var dparams = new List<VariableSymbol>();
    if (this.ResolveTypeName(ev.Delegate) is ProcPtrType { ReturnType: null } sig)
      dparams.AddRange(sig.ParameterTypes.Select((type, k) => new VariableSymbol($"p{k + 1}", type, VariableStorage.Parameter) { ByVal = true }));
    else
      this.Error(ev.Delegate.Position, $"EVENT {ev.Name} needs a SUB delegate type: TYPE <Name> AS SUB(...), or EVENT {ev.Name} AS SUB(...)");
    this._events[ev.Name] = (arr, cnt, dparams);
  }

  /// <summary>
  /// pb36 first-class procedures: where a code pointer is expected (an event <c>+=</c>/<c>-=</c>
  /// handler, a delegate-typed assignment), a bare procedure name stands for its address - the
  /// explicit <c>CODEPTR32(name)</c> may be omitted. Returns the wrapped form when
  /// <paramref name="value"/> is a name that refers to a procedure (and not to a variable, which
  /// would already hold a pointer value); else null.
  /// </summary>
  private Expression? TryImplicitCodePtr(Expression value, Scope scope) {
    if (value is not NameExpr n)
      return null;
    if (this.ResolveVariable(n.Name, n.Suffix, scope, create: false) is not null)
      return null;   // a variable (DWORD/delegate) already IS a pointer value
    if (!this._model.Procedures.ContainsKey(n.Name))
      return null;
    return new CallOrIndexExpr(n.Position, "CODEPTR32", TypeSuffix.None, [value]);
  }

  /// <summary>
  /// pb36 <c>x += Proc</c> / <c>x -= Proc</c> with a bare procedure name on a target that is not an
  /// EVENT: on an event the name subscribes a handler, so as plain arithmetic (<c>x = x + Proc</c>,
  /// silently calling it) it reads as something else. Returns the diagnostic, or null. Only the
  /// parser's compound desugaring reuses the target node as the left operand, so a hand-written
  /// <c>x = x + Proc</c> is unaffected.
  /// </summary>
  private string? ProcedureNameInArithmeticCompound(AssignStmt a, Scope scope) {
    if (a.Value is not BinaryExpr { Op: BinaryOp.Add or BinaryOp.Subtract, Right: NameExpr name } compound
        || !ReferenceEquals(compound.Left, a.Target) || this.TryImplicitCodePtr(name, scope) is null)
      return null;
    var op = compound.Op == BinaryOp.Add ? "+=" : "-=";
    var target = a.Target is NameExpr t ? $"'{t.Name}{t.Suffix.KeyText()}'" : "this target";
    var fix = this._model.Procedures[name.Name].IsFunction
      ? $"write {name.Name}() to use its result, or CODEPTR32({name.Name}) for its address"
      : $"write CODEPTR32({name.Name}) for its address";
    return $"'{op}' takes a bare procedure name only on an EVENT, and {target} is not one: {fix}";
  }

  /// <summary>The conversion intrinsic (CINT/CLNG/...) that forces a value to a scalar type, so an argument of a raising event call is pushed at the delegate parameter's width; null for non-scalar / string (passed as-is).</summary>
  private static string? ConversionIntrinsic(PbType t) => t switch {
    ScalarType { Kind: ScalarKind.Integer } => "CINT", ScalarType { Kind: ScalarKind.Long } => "CLNG",
    ScalarType { Kind: ScalarKind.Single } => "CSNG", ScalarType { Kind: ScalarKind.Double } => "CDBL",
    ScalarType { Kind: ScalarKind.Ext } => "CEXT", ScalarType { Kind: ScalarKind.Byte } => "CBYT",
    ScalarType { Kind: ScalarKind.Word } => "CWRD", ScalarType { Kind: ScalarKind.Dword } => "CDWD",
    ScalarType { Kind: ScalarKind.Quad } => "CQUD",
    _ => null,
  };

  /// <summary>Desugars <c>event += handler</c> / <c>event -= handler</c> into a handler-list append / compacting removal.</summary>
  private void BindEventAddRemove(AssignStmt a, string name, (string Array, string Count, IReadOnlyList<VariableSymbol> Params) ev, Scope scope) {
    // the parser lowered 'event += h' to 'event = event + h'; recover the handler and the direction
    if (a.Value is not BinaryExpr { Op: BinaryOp.Add or BinaryOp.Subtract } be) {
      this.Error(a.Position, $"event '{name}' supports only '+= handler' and '-= handler'");
      return;
    }
    var pos = a.Position;
    // first-class procedures: 'event += HandlerName' takes the handler's address implicitly
    var handler = this.TryImplicitCodePtr(be.Right, scope) ?? be.Right;
    Expression Cnt() => new NameExpr(pos, ev.Count, TypeSuffix.None);
    Expression Elem(Expression i) => new CallOrIndexExpr(pos, ev.Array, TypeSuffix.None, [i]);
    Expression Int(long v) => new IntegerLiteralExpr(pos, v, TypeSuffix.None);

    List<Statement> body;
    if (be.Op == BinaryOp.Add) {
      // handlers(count) = handler : count = count + 1
      body = [
        new AssignStmt(pos, Elem(Cnt()), handler),
        new AssignStmt(pos, Cnt(), new BinaryExpr(pos, BinaryOp.Add, Cnt(), Int(1))),
      ];
    } else {
      // the handler pointer is computed ONCE into a DWORD temp (self-declaring ??? suffix), not
      // re-evaluated per comparison iteration
      var n = ++this._eventTemp;
      var h = new NameExpr(pos, $"{ev.Array}__h{n}", TypeSuffix.Dword);
      // FOR i = 0 TO count-1 : IF handlers(i) = h THEN {shift tail down; count--; EXIT FOR} : NEXT
      var i = new NameExpr(pos, $"{ev.Array}__i{n}", TypeSuffix.Integer);
      var j = new NameExpr(pos, $"{ev.Array}__j{n}", TypeSuffix.Integer);
      var shift = new ForStmt(pos, j, i, new BinaryExpr(pos, BinaryOp.Subtract, Cnt(), Int(2)), null, [
        new AssignStmt(pos, Elem(j), Elem(new BinaryExpr(pos, BinaryOp.Add, j, Int(1)))),
      ]);
      var found = new List<Statement> {
        shift,
        new AssignStmt(pos, Cnt(), new BinaryExpr(pos, BinaryOp.Subtract, Cnt(), Int(1))),
        new ExitStmt(pos, ExitKind.For),
      };
      var loopBody = new List<Statement> {
        new IfStmt(pos, new BinaryExpr(pos, BinaryOp.Equal, Elem(i), h), found, [], null),
      };
      body = [
        new AssignStmt(pos, h, handler),
        new ForStmt(pos, i, Int(0), new BinaryExpr(pos, BinaryOp.Subtract, Cnt(), Int(1)), null, loopBody),
      ];
    }
    var group = new GroupStmt(pos, body);
    this.BindStatement(group, scope);
    this._model.DesugaredStatements[a] = group;
  }

  /// <summary>The self-declaring type suffix matching a scalar type, so a synthesized temp needs no DIM; null when the type has no suffix (pass unbuffered).</summary>
  private static TypeSuffix? SuffixOf(PbType t) => t switch {
    ScalarType { Kind: ScalarKind.Integer } => TypeSuffix.Integer, ScalarType { Kind: ScalarKind.Long } => TypeSuffix.Long,
    ScalarType { Kind: ScalarKind.Single } => TypeSuffix.Single, ScalarType { Kind: ScalarKind.Double } => TypeSuffix.Double,
    ScalarType { Kind: ScalarKind.Byte } => TypeSuffix.Byte, ScalarType { Kind: ScalarKind.Word } => TypeSuffix.Word,
    ScalarType { Kind: ScalarKind.Dword } => TypeSuffix.Dword, ScalarType { Kind: ScalarKind.Quad } => TypeSuffix.Quad,
    ScalarType { Kind: ScalarKind.Ext } => TypeSuffix.Ext, StringType => TypeSuffix.String,
    _ => null,
  };

  /// <summary>
  /// Builds and binds the raise-invocation group for an event: each argument is evaluated ONCE into a
  /// typed temp (coerced to the delegate parameter's type - a bare INTEGER 42 into a LONG parameter
  /// would otherwise be pushed at the wrong width), then a loop invokes every handler through its
  /// code pointer. Raising is the first-class call form: <c>name(args)</c> / <c>name args</c> /
  /// <c>CALL name(args)</c>.
  /// </summary>
  private Statement BuildRaiseGroup((string Array, string Count, IReadOnlyList<VariableSymbol> Params) ev, IReadOnlyList<Expression> arguments, SourcePosition pos, Scope scope) {
    var n = ++this._eventTemp;
    var body = new List<Statement>();
    // hoist each argument into a self-declaring suffixed temp - evaluated once, at the right width,
    // instead of re-evaluating (and re-coercing) per handler iteration
    var args = new List<Expression>();
    for (var idx = 0; idx < arguments.Count; ++idx) {
      var p = idx < ev.Params.Count ? ev.Params[idx] : null;
      if (p is { ByVal: true } && SuffixOf(p.Type) is { } suffix) {
        var temp = new NameExpr(pos, $"{ev.Array}__a{n}_{idx}", suffix);
        body.Add(new AssignStmt(pos, temp, arguments[idx]));
        args.Add(new ByValArgExpr(pos, temp));
      } else if (p is { ByVal: true }) {
        args.Add(new ByValArgExpr(pos, arguments[idx]));
      } else {
        args.Add(arguments[idx]);   // BYREF (or extra) argument: pass its address as-is
      }
    }
    // FOR i = 0 TO count-1 : CALL DWORD (handlers(i))(args) : NEXT
    var i = new NameExpr(pos, $"{ev.Array}__r{n}", TypeSuffix.Integer);
    body.Add(new ForStmt(pos, i, new IntegerLiteralExpr(pos, 0, TypeSuffix.None),
      new BinaryExpr(pos, BinaryOp.Subtract, new NameExpr(pos, ev.Count, TypeSuffix.None), new IntegerLiteralExpr(pos, 1, TypeSuffix.None)), null,
      [new CallPtrStmt(pos, new CallOrIndexExpr(pos, ev.Array, TypeSuffix.None, [i]), null, args)]));
    var group = new GroupStmt(pos, body);
    this.BindStatement(group, scope);
    return group;
  }

  private void DeclareModuleVariables(DimStmt dim) {
    foreach (var v in dim.Variables) {
      if (v.Initializer != null)
        continue; // DIM-with-initializer is declared in pass 2 with its inferred type
      var symbol = this.CreateVariable(v, VariableStorage.Global, dim.Position, dim.Class);
      if (symbol == null)
        continue;
      symbol.IsShared = dim.SharedFlag || dim.StorageOf(v) is StorageClass.Shared or StorageClass.Public or StorageClass.Common;
      var key = VariableKey(v.Name, v.Suffix, v.ArrayBounds != null);
      if (this._model.ModuleVariables.TryGetValue(key, out var existing)) {
        // PB tolerates re-DIM of dynamic arrays and bare array mentions
        // (SHARED a$() before/after the bounds-carrying DIM); only genuine
        // element-type changes are errors
        var compatible = Equals(existing.Type, symbol.Type)
          || existing.Type is ArrayType { IsDynamic: true }
          || (existing.Type is ArrayType ea && symbol.Type is ArrayType { IsDynamic: true } na && Equals(ea.Element, na.Element));
        if (!compatible)
          this.Error(dim.Position, $"variable {v.Name} already declared with a different type");
        existing.IsShared |= symbol.IsShared;
        continue;
      }
      this._model.ModuleVariables[key] = symbol;
    }
  }

  private VariableSymbol? CreateVariable(VariableDecl v, VariableStorage storage, SourcePosition position, ArrayClass arrayClass = ArrayClass.Default) {
    var elementType = v.Type != null
      ? this.ResolveTypeName(v.Type)
      : this.TypeFromSuffixOrDefault(v.Name, v.Suffix);
    if (elementType == null) {
      this.Error(position, $"unknown type for variable {v.Name}");
      return null;
    }

    if (v.ArrayBounds == null)
      return new(v.Name, elementType, storage);

    // bare array mention (SHARED a$()) - shape comes from a DIM/REDIM elsewhere
    if (v.ArrayBounds.Count == 0)
      return new(v.Name, new ArrayType(elementType, null, Rank: 1), storage) { ArrayClass = arrayClass };

    // try static bounds; any non-constant bound, $DYNAMIC mode, an explicit
    // dynamic class (DYNAMIC/HUGE/VIRTUAL), or a REDIM anywhere makes the array dynamic
    var bounds = new List<(int, int)>();
    var isStatic = !this._dynamicMode
      && arrayClass is not (ArrayClass.Arena or ArrayClass.Dynamic or ArrayClass.Huge or ArrayClass.Virtual or ArrayClass.Absolute or ArrayClass.Ems or ArrayClass.Xms)
      && !this._redimmedArrays.Contains(VariableKey(v.Name, v.Suffix, isArray: true));
    foreach (var (lowerExpr, upperExpr) in v.ArrayBounds) {
      var lower = lowerExpr == null ? this.ArrayOptionBase(v) : (int?)(this._folder.TryFold(lowerExpr)?.Integer);
      var upper = (int?)(this._folder.TryFold(upperExpr)?.Integer);
      if (lower == null || upper == null) {
        isStatic = false;
        break;
      }
      bounds.Add((lower.Value, upper.Value));
    }

    var arrayType = new ArrayType(elementType, isStatic ? bounds : null, v.ArrayBounds.Count);
    return new(v.Name, arrayType, storage) { ArrayClass = arrayClass };
  }

  #endregion

  #region types

  private static PbType? MapBuiltin(BuiltinType b) => b switch {
    BuiltinType.Byte => PbType.Byte,
    BuiltinType.Word => PbType.Word,
    BuiltinType.Dword => PbType.Dword,
    BuiltinType.Integer => PbType.Integer,
    BuiltinType.Long => PbType.Long,
    BuiltinType.Quad => PbType.Quad,
    BuiltinType.Single => PbType.Single,
    BuiltinType.Double => PbType.Double,
    BuiltinType.Ext => PbType.Ext,
    BuiltinType.Fix => PbType.Fix,
    BuiltinType.Bcd => PbType.Bcd,
    BuiltinType.String => PbType.String,
    BuiltinType.Flex => new FlexType(),
    BuiltinType.Any => PbType.Any,
    BuiltinType.Int128 => new WideIntType(16, Signed: true),
    BuiltinType.Int256 => new WideIntType(32, Signed: true),
    BuiltinType.Int512 => new WideIntType(64, Signed: true),
    BuiltinType.UInt128 => new WideIntType(16, Signed: false),
    BuiltinType.UInt256 => new WideIntType(32, Signed: false),
    BuiltinType.UInt512 => new WideIntType(64, Signed: false),
    BuiltinType.SByte => PbType.SByte,
    BuiltinType.QWord => PbType.QWord,
    _ => null,
  };

  private PbType? ResolveTypeName(TypeName t) {
    if (t.IsProcPtr) // PB 3.6 typed procedure pointer
      return new ProcPtrType(
        [.. (t.ProcParameterTypes ?? []).Select(p => this.ResolveTypeName(p) ?? PbType.Integer)],
        t.ProcReturnType != null ? this.ResolveTypeName(t.ProcReturnType) ?? PbType.Long : null);

    if (t.IsPointer) {
      var target = this.ResolveTypeName(t.PointerTarget!);
      if (target == null) {
        this.Error(t.Position, "unknown pointer target type");
        return new PointerType(PbType.Integer);
      }
      return new PointerType(target);
    }

    if (t.Builtin is BuiltinType.FixedString or BuiltinType.Asciiz) {
      if (this._folder.TryFold(t.FixedLength!) is { Integer: { } n } && n is > 0 and <= 32767)
        return t.Builtin == BuiltinType.Asciiz ? new AsciizType((int)n) : new FixedStringType((int)n);
      this.Error(t.Position, $"{(t.Builtin == BuiltinType.Asciiz ? "ASCIIZ" : "fixed string")} length must be a constant in 1..32767");
      return t.Builtin == BuiltinType.Asciiz ? new AsciizType(1) : new FixedStringType(1);
    }

    // pb36 nullable type T?: a UDT carrying the value plus a presence flag, synthesized on first use
    if (t.IsNullable)
      return this.ResolveNullableType(t);

    // pb36 tuple type (T1, T2): an anonymous UDT with fields Item1..ItemN, synthesized on first use
    if (t.IsTuple)
      return this.ResolveTupleType(t);

    if (t.IsGenericUse && t.UserTypeName!.Equals("Outcome", StringComparison.OrdinalIgnoreCase))
      return this.ResolveOutcomeType(t);

    if (t.IsUserDefined) {
      // pb36 generics: a generic use (Stack OF LONG) resolves to its monomorphized concrete TYPE (Stack@LONG)
      var name = t.IsGenericUse ? Monomorphizer.Mangle(t) : t.UserTypeName!;
      if (this._model.Udts.TryGetValue(name, out var udt))
        return udt;
      if (this._model.EnumTypes.TryGetValue(t.UserTypeName!, out var enumType)) // PB 3.6: an ENUM name aliases its integer type
        return enumType;
      if (this._typeAliases.TryGetValue(t.UserTypeName!, out var aliasTarget)) { // pb36 type alias: fully transparent at bind time
        if (!this._aliasResolutionStack.Add(t.UserTypeName!)) {
          this.Error(t.Position, $"type alias '{t.UserTypeName}' is circular");
          return PbType.Integer;
        }
        var aliased = this.ResolveTypeName(aliasTarget);
        this._aliasResolutionStack.Remove(t.UserTypeName!);
        if (aliased == null)
          this.Error(aliasTarget.Position, $"type alias '{t.UserTypeName}' names unknown type");
        return aliased ?? PbType.Integer;
      }
      if (this._model.Overloads.TryGetValue(t.UserTypeName!, out var overloads) && overloads.Count > 0)
        return this.ReportProcedureAsDelegateType(t, overloads);
      if (DialectFacts.IsAvailable(LanguageFeature.SizedTypeNames, this._dialect)
          && _removedTypeNames.TryGetValue(t.UserTypeName!, out var replacement)) {
        this.Error(t.Position, $"{t.UserTypeName!.ToUpperInvariant()} was removed in pb36: write {replacement.Name}");
        return MapBuiltin(replacement.Type);
      }
      return null;
    }

    return this.AsMbfIfInterpreter(MapBuiltin(t.Builtin));
  }

  /// <summary>
  /// Friendly type names pb36 once accepted next to the sized ones. They duplicated INTn/UINTn (and
  /// OWORD meant 512 bits here but 128 in MASM usage), so they were removed; an unresolved type of
  /// one of these names reports its replacement. A user TYPE of the same name still wins.
  /// </summary>
  private static readonly Dictionary<string, (string Name, BuiltinType Type)> _removedTypeNames = new(StringComparer.OrdinalIgnoreCase) {
    ["SBYTE"] = ("INT8", BuiltinType.SByte),
    ["SHORT"] = ("INT16 (or INTEGER)", BuiltinType.Integer),
    ["DQUAD"] = ("INT128", BuiltinType.Int128),
    ["QQUAD"] = ("INT256", BuiltinType.Int256),
    ["OQUAD"] = ("INT512", BuiltinType.Int512),
    ["DQWORD"] = ("UINT128", BuiltinType.UInt128),
    ["QQWORD"] = ("UINT256", BuiltinType.UInt256),
    ["OWORD"] = ("UINT512", BuiltinType.UInt512),
  };

  /// <summary>pb36 nullable type <c>T?</c>: synthesizes (once) a UDT with a <c>Value</c> field of T and an INTEGER <c>HasValue</c> presence flag, recorded in the model's nullable set, and returns it.</summary>
  private PbType ResolveNullableType(TypeName t) {
    var inner = t with { IsNullable = false };
    var valueType = this.ResolveTypeName(inner);
    if (valueType == null) {
      this.Error(t.Position, "unknown nullable value type");
      valueType = PbType.Integer;
    }
    var name = "$nul@" + TupleElementMangle(inner);
    if (!this._model.Udts.ContainsKey(name)) {
      var fields = new List<TypeField> {
        new(t.Position, "Value", inner, null),
        new(t.Position, "HasValue", new TypeName(t.Position, BuiltinType.Integer), null),
      };
      this.DefineUdt(name, fields, isUnion: false, t.Position);
    }
    this._model.NullableUnderlying[name] = valueType;
    return this._model.Udts[name];
  }

  /// <summary>Outcome uses the ordinary packed UDT and struct-return representation.</summary>
  private PbType ResolveOutcomeType(TypeName t) {
    if (t.TypeArguments is not [var inner])
      return this.ErrorType(t.Position, "Outcome takes exactly one type argument");
    if (this.ResolveTypeName(inner) is not { } payload)
      return this.ErrorType(t.Position, "unknown Outcome payload type");
    foreach (var (name, existing) in this._model.OutcomeUnderlying)
      if (Equals(existing, payload))
        return this._model.Udts[name];

    var baseName = "$outcome@" + TupleElementMangle(inner);
    var concrete = baseName;
    for (var i = 1; this._model.Udts.ContainsKey(concrete); ++i)
      concrete = baseName + "@" + i;
    this.DefineUdt(concrete, [
      new TypeField(t.Position, "Value", inner, null),
      new TypeField(t.Position, "ErrorCode", new TypeName(t.Position, BuiltinType.Long), null),
    ], isUnion: false, t.Position);
    this._model.OutcomeUnderlying[concrete] = payload;
    return this._model.Udts[concrete];
  }

  private bool IsOutcomeType(PbType? type) => type is UdtType u && this._model.OutcomeUnderlying.ContainsKey(u.Name);

  /// <summary>True when <paramref name="type"/> is a synthesized nullable UDT (<c>T?</c>).</summary>
  private bool IsNullableType(PbType? type) => type is UdtType u && this._model.NullableUnderlying.ContainsKey(u.Name);

  /// <summary>
  /// The implicit <c>nullable.Value</c> read of an auto-unwrap, registered with its <c>.HasValue</c>
  /// test so codegen raises error 5 when the nullable is empty instead of reading a silent 0 or "".
  /// <c>??</c> is the way to read an empty nullable with a default; an explicit <c>.Value</c> stays unchecked.
  /// </summary>
  private MemberExpr CheckedNullableValue(Expression nullable, Scope scope) {
    var value = new MemberExpr(nullable.Position, nullable, "Value", TypeSuffix.None);
    var hasValue = new MemberExpr(nullable.Position, nullable, "HasValue", TypeSuffix.None);
    this.BindExpression(hasValue, scope);
    this._model.NullableUnwrapChecks[value] = hasValue;
    return value;
  }

  /// <summary>
  /// Desugars a null-conditional access <c>target?.member</c> / <c>target?[i]</c> to
  /// <c>IF(target.HasValue, target.Value.member, fallback)</c> - the fallback is the <c>??</c> default
  /// when present, else a type-matched zero (0 / "").
  /// </summary>
  private Expression DesugarNullConditional(NullConditionalExpr nc, Expression? fallback, Scope scope) {
    var value = new MemberExpr(nc.Position, nc.Target, "Value", TypeSuffix.None);
    Expression access = nc.Member is { } m
      ? new MemberExpr(nc.Position, value, m, TypeSuffix.None)
      : new IndexExpr(nc.Position, value, [nc.Index!]);
    var hasValue = new MemberExpr(nc.Position, nc.Target, "HasValue", TypeSuffix.None);
    var elseExpr = fallback ?? (this.BindExpression(access, scope) is StringType or FlexType
      ? new StringLiteralExpr(nc.Position, "")
      : new IntegerLiteralExpr(nc.Position, 0, TypeSuffix.None));
    return new IfExpr(nc.Position, hasValue, access, elseExpr);
  }

  /// <summary>pb36 tuple type: synthesizes (once) an anonymous UDT with fields Item1..ItemN for <c>(T1, T2, ...)</c>, named with an untypeable mangle so identical tuples share the type, and returns it.</summary>
  private PbType ResolveTupleType(TypeName t) {
    var name = "$tup" + string.Concat(t.TupleElements!.Select(e => "@" + TupleElementMangle(e)));
    if (this._model.Udts.TryGetValue(name, out var existing))
      return existing;
    var fields = new List<TypeField>();
    for (var i = 0; i < t.TupleElements.Count; ++i)
      fields.Add(new TypeField(t.Position, "Item" + (i + 1), t.TupleElements[i], null));
    this.DefineUdt(name, fields, isUnion: false, t.Position);
    return this._model.Udts[name];
  }

  /// <summary>The <c>AS</c>-clause spelling of a bound scalar/string type (for synthesizing anonymous-type fields); null when the type has no simple spelling.</summary>
  private TypeName? PbTypeToTypeName(PbType t, SourcePosition pos) => t switch {
    ScalarType s => new TypeName(pos, s.Kind switch {
      ScalarKind.Byte => BuiltinType.Byte, ScalarKind.Word => BuiltinType.Word, ScalarKind.Dword => BuiltinType.Dword,
      ScalarKind.Integer => BuiltinType.Integer, ScalarKind.Long => BuiltinType.Long, ScalarKind.Quad => BuiltinType.Quad,
      ScalarKind.Single => BuiltinType.Single, ScalarKind.Double => BuiltinType.Double, ScalarKind.Ext => BuiltinType.Ext,
      ScalarKind.SByte => BuiltinType.SByte, _ => BuiltinType.QWord,
    }),
    StringType => new TypeName(pos, BuiltinType.String),
    UdtType u => new TypeName(pos, BuiltinType.None, u.Name),
    _ => null,
  };

  /// <summary>A stable mangle fragment for a tuple element type (so identical tuples map to the same synthesized UDT).</summary>
  private static string TupleElementMangle(TypeName e) =>
    e.IsTuple ? "tup" + string.Concat(e.TupleElements!.Select(x => "_" + TupleElementMangle(x)))
    : e.IsGenericUse ? Monomorphizer.Mangle(e)
    : e.IsPointer ? TupleElementMangle(e.PointerTarget!) + "Ptr"
    : e.IsUserDefined ? e.UserTypeName!
    : e.Builtin.ToString();

  /// <summary>
  /// BASICA/GW and default QuickBASIC 1-3 store SINGLE/DOUBLE in Microsoft Binary Format.
  /// Later Microsoft products and the Borland dialects keep their IEEE storage.
  /// </summary>
  private PbType? AsMbfIfInterpreter(PbType? type) {
    if (!this.EffectiveDialect.HasMbfStorage())
      return type;
    return type switch {
      ScalarType { Kind: ScalarKind.Single } => new MbfType(IsDouble: false),
      ScalarType { Kind: ScalarKind.Double } => new MbfType(IsDouble: true),
      _ => type,
    };
  }

  private static PbType NumericValueType(PbType type) => type switch {
    MbfType { IsDouble: false } => PbType.Single,
    MbfType { IsDouble: true } => PbType.Double,
    BcdType => PbType.Ext,
    _ => type,
  };

  /// <summary>
  /// PB 3.6: a DECLAREd (or defined) SUB/FUNCTION name used in a type position
  /// (<c>DIM f AS Comparator</c>, <c>... AS Comparator</c>) names a typed procedure
  /// pointer carrying that prototype's signature - a statically-checked delegate.
  /// Requires a single (non-overloaded) signature.
  /// </summary>
  /// <summary>
  /// A procedure name in type position. pb36 once read it as a delegate type with the procedure's
  /// signature, which made a generator's name (its enumerator TYPE) and an ordinary FUNCTION's name
  /// mean different things. A named delegate is now a type alias, <c>TYPE Name AS FUNCTION(...)</c>;
  /// the error spells that alias out from the procedure's signature. Older dialects never had the
  /// form and keep the unknown-type error.
  /// </summary>
  private PbType? ReportProcedureAsDelegateType(TypeName t, List<ProcedureSymbol> overloads) {
    if (!DialectFacts.IsAvailable(LanguageFeature.ProcPointers, this._dialect))
      return null;
    var sig = overloads[0];
    var parameters = string.Join(", ", sig.Parameters.Take(sig.VisibleParameterCount)
      .Select(p => $"BYVAL {p.Name} AS {TypeDisplayName(p.Type)}"));
    var alias = sig.IsFunction
      ? $"FUNCTION({parameters}) AS {TypeDisplayName(sig.ReturnType ?? PbType.Integer)}"
      : $"SUB({parameters})";
    this.Error(t.Position, $"{t.UserTypeName} is a procedure, not a type: declare a delegate type with TYPE <Name> AS {alias}");
    return new ProcPtrType([.. sig.Parameters.Take(sig.VisibleParameterCount).Select(p => p.Type)], sig.IsFunction ? sig.ReturnType : null);
  }

  private PbType TypeFromSuffixOrDefault(string name, TypeSuffix suffix) => this.AsMbfIfInterpreter(suffix switch {
    TypeSuffix.Byte => PbType.Byte,
    TypeSuffix.Word => PbType.Word,
    TypeSuffix.Dword => PbType.Dword,
    TypeSuffix.Integer => PbType.Integer,
    TypeSuffix.Long => PbType.Long,
    TypeSuffix.Quad => PbType.Quad,
    TypeSuffix.Single => PbType.Single,
    TypeSuffix.Double => PbType.Double,
    TypeSuffix.Ext => PbType.Ext,
    TypeSuffix.Fix => PbType.Fix,
    TypeSuffix.Bcd => PbType.Bcd,
    TypeSuffix.String => PbType.String,
    TypeSuffix.Flex => new FlexType(),
    _ => this._defaultTypes.TryGetValue(char.ToUpperInvariant(name[0]), out var def) ? def : PbType.Single,
  })!;

  private PbType ResolveReturnType(string name, TypeSuffix suffix, TypeName? declared) {
    if (declared != null)
      return this.ResolveTypeName(declared) ?? PbType.Integer;
    return this.TypeFromSuffixOrDefault(name, suffix);
  }

  /// <summary>
  /// Variable table key. Arrays live in their own namespace (BASIC keeps the
  /// scalar <c>A$</c> and the array <c>A$()</c> distinct), marked by a "()" tail.
  /// </summary>
  private static string VariableKey(string name, TypeSuffix suffix, bool isArray = false)
    => name + suffix.KeyText() + (isArray ? "()" : "");

  #endregion

  #region pass 2 - bodies

  /// <summary>Per-procedure (or main) binding context.</summary>
  private sealed class Scope(ProcedureSymbol? proc, ProcedureSymbol? captureFrom = null, bool capturesByEnv = false) {
    public ProcedureSymbol? Proc => proc;
    /// <summary>PB 3.6 nested procedure: the enclosing proc whose locals this one may capture (BYREF).</summary>
    public ProcedureSymbol? CaptureFrom => captureFrom;
    /// <summary>PB 3.6 lambda: captures become closure-environment entries (reached through the env pointer), not appended BYREF parameters (a lambda is called indirectly, so call sites cannot pass extra arguments).</summary>
    public bool CapturesByEnv => capturesByEnv;
    public string LabelKey => proc?.Name ?? "";
    public List<(string Target, SourcePosition Position)> PendingLabelRefs { get; } = [];
    /// <summary>
    /// <c>RESTORE</c> targets. The DATA pool is program-wide and its labels are the main program's, so a
    /// <c>RESTORE</c> inside a procedure may name a label of the main program as well as one of its own.
    /// </summary>
    public List<(string Target, SourcePosition Position)> PendingDataLabelRefs { get; } = [];
  }

  private void BindAllBodies() {
    this._folder = new(this._model.Equates, this._model.EnumMembers, this.FoldDesugared);
    this.PreScanNestedProcedures();

    var main = new Scope(null);

    // PB 3.6 default parameter values are constant/global expressions evaluated at the
    // call site; bind them once in the module scope so codegen has their types.
    foreach (var proc in this._model.ProcedureList)
      foreach (var p in proc.Parameters)
        if (p.DefaultValue is { } d)
          this.BindExpression(d, main);

    this.CollectLabels(this._model.MainBody, main);
    foreach (var statement in this._model.MainBody)
      this.BindStatement(statement, main);
    this.CheckLabelRefs(main);

    // snapshot: binding a body may instantiate a generic procedure (appended to the proc list); those
    // are skipped here and bound by the drain below, so the list is never mutated mid-iteration
    foreach (var proc in this._model.ProcedureList.Where(p => !p.IsExternal && !p.IsNested && !this._genericInstanceProcs.Contains(p)).ToList())
      this.BindOneProcBody(proc);

    this.BindNestedProcedures();
    this.BindLambdaBodies();
    this.CheckCodeOnlyLambdas();

    // pb36 generics: bind every monomorphized procedure body (each may itself call further generics)
    while (this._genericBindQueue.Count > 0)
      this.BindOneProcBody(this._genericBindQueue.Dequeue());
  }

  /// <summary>Binds one procedure body: seeds its parameters / result / VALUE alias as locals, then binds the statements.</summary>
  private void BindOneProcBody(ProcedureSymbol proc) {
    var scope = new Scope(proc);

    foreach (var p in proc.Parameters)
      proc.Variables[VariableKey(p.Name, TypeSuffix.None, p.Type is ArrayType)] = p;

    if (proc.IsFunction) { // the function name acts as the result variable
      // a UDT-returning FUNCTION writes its result through the hidden BYREF buffer; the result name
      // aliases that parameter (so F = ... / F.field = ... store into the caller's target). Otherwise
      // the result is an ordinary local.
      var resultVar = proc.HasSretParam ? proc.Parameters[^1]
        : new VariableSymbol(proc.Name, proc.ReturnType!, VariableStorage.Local);
      proc.Variables.TryAdd(proc.Name, resultVar);
      if (proc.ResultName is { } resultAlias) // a lifted member assigns the simple name (Pop = ...)
        proc.Variables.TryAdd(resultAlias, resultVar);
    }

    if (proc.ValueParamName is { } valueName // a PROPERTY SET: VALUE aliases the incoming value parameter
        && proc.Variables.TryGetValue(VariableKey(valueName, TypeSuffix.None, false), out var valueVar))
      proc.Variables.TryAdd(VariableKey("VALUE", TypeSuffix.None, false), valueVar);

    this.CollectLabels(proc.Body!, scope);
    foreach (var statement in proc.Body!)
      this.BindStatement(statement, scope);
    this.CheckLabelRefs(scope);
  }

  #region PB 3.6 nested procedures (stack capture)

  /// <summary>Finds nested SUB/FUNCTION declarations in every top-level proc body and pre-registers each as a lifted top-level proc (so calls resolve before its captures are known).</summary>
  private void PreScanNestedProcedures() {
    foreach (var outer in this._model.ProcedureList.Where(p => !p.IsExternal && !p.IsNested).ToList())
      this.ScanNestedIn(outer, outer.Body!);
  }

  private void ScanNestedIn(ProcedureSymbol outer, IReadOnlyList<Statement> body) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.ScanNestedIn(outer, body));
      return;
    }
    foreach (var s in body)
      switch (s) {
        case SubDecl sub:
          this.RegisterNested(outer, sub.Name, isFunction: false, TypeSuffix.None, null, sub.Parameters, sub.Body, sub.Position);
          break;
        case FunctionDecl fn:
          this.RegisterNested(outer, fn.Name, isFunction: true, fn.Suffix, fn.ReturnType, fn.Parameters, fn.Body, fn.Position);
          break;
        default:
          foreach (var block in ChildBlocks(s))
            this.ScanNestedIn(outer, block);
          break;
      }
  }

  private void RegisterNested(ProcedureSymbol outer, string name, bool isFunction, TypeSuffix suffix, TypeName? returnType, IReadOnlyList<Parameter> parameters, IReadOnlyList<Statement> body, SourcePosition position) {
    if (!this.Require(LanguageFeature.NestedProcedures, position))
      return;
    var lifted = new ProcedureSymbol($"{outer.Name}${name}", isFunction) { IsNested = true, Body = body, Position = position };
    if (isFunction)
      lifted.ReturnType = this.ResolveReturnType(name, suffix, returnType);
    foreach (var p in parameters)
      lifted.Parameters.Add(this.BindParameter(p));
    this._model.ProcedureList.Add(lifted);
    if (!this._nestedProcs.TryGetValue(outer, out var map))
      this._nestedProcs[outer] = map = new(StringComparer.OrdinalIgnoreCase);
    map[name] = lifted;
    this._nestedOriginalName[lifted] = name;
    this._nestedToBind.Add((lifted, outer, isFunction));
  }

  /// <summary>Binds each lifted nested proc's body in a scope that may capture the outer proc's locals (added as BYREF parameters), then appends those captures to its call sites.</summary>
  private void BindNestedProcedures() {
    foreach (var (lifted, outer, isFunction) in this._nestedToBind) {
      this._nestedCaptures[lifted] = [];
      var scope = new Scope(lifted, captureFrom: outer);
      foreach (var p in lifted.Parameters)
        lifted.Variables[VariableKey(p.Name, TypeSuffix.None, p.Type is ArrayType)] = p;
      if (isFunction) {
        var result = new VariableSymbol(lifted.Name, lifted.ReturnType!, VariableStorage.Local);
        lifted.Variables.TryAdd(lifted.Name, result);                            // for codegen + FUNCTION = expr
        lifted.Variables.TryAdd(this._nestedOriginalName[lifted], result);       // for OriginalName = expr
      }
      this.CollectLabels(lifted.Body!, scope);
      foreach (var statement in lifted.Body!)
        this.BindStatement(statement, scope);
      this.CheckLabelRefs(scope);
    }

    // now that captures (extra BYREF params) are known, append them to every call
    // site as already-bound references to the outer locals (passed BYREF by codegen)
    foreach (var (lifted, captures) in this._nestedCaptures)
      if (captures.Count > 0 && this._nestedCallSites.TryGetValue(lifted, out var sites))
        foreach (var (call, args) in sites) {
          var full = new List<Expression>(args);
          foreach (var captured in captures) {
            var captureArg = new NameExpr(default, captured.Name, TypeSuffix.None);
            this._model.VariableBindings[captureArg] = captured;
            this._model.ExpressionTypes[captureArg] = captured.Type;
            full.Add(captureArg);
          }
          this._model.ReorderedArguments[call] = full;
        }
  }

  #endregion

  private void CollectLabels(IReadOnlyList<Statement> body, Scope scope) {
    var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    void Walk(IReadOnlyList<Statement> statements) {
      if (StackGuard.IsShort) {
        StackGuard.RunOnFreshStack(() => Walk(statements));
        return;
      }
      foreach (var s in statements) {
        if (s is LabelStmt l && !labels.Add(l.Name))
          this.Error(l.Position, $"duplicate label {l.Name}");
        foreach (var child in ChildBlocks(s))
          Walk(child);
      }
    }
    Walk(body);
    this._model.Labels[scope.LabelKey] = labels;
  }

  private static IEnumerable<IReadOnlyList<Statement>> ChildBlocks(Statement s) {
    switch (s) {
      case IfStmt i:
        yield return i.Then;
        foreach (var (_, body) in i.ElseIfs)
          yield return body;
        if (i.Else != null)
          yield return i.Else;
        break;
      case SelectStmt sel:
        foreach (var arm in sel.Arms)
          yield return arm.Body;
        break;
      case ForStmt f:
        yield return f.Body;
        break;
      case DoLoopStmt d:
        yield return d.Body;
        break;
      case ForEachStmt fe:
        yield return fe.Body;
        break;
      case ArenaStmt a:
        yield return a.Body;
        break;
      case TryStmt t:
        yield return t.Body;
        if (t.Catch != null)
          yield return t.Catch;
        if (t.Finally != null)
          yield return t.Finally;
        break;
    }
  }

  private void CheckLabelRefs(Scope scope) {
    var labels = this._model.Labels[scope.LabelKey];
    foreach (var (target, position) in scope.PendingLabelRefs)
      if (target != "0" && !labels.Contains(target))
        this.Error(position, $"undefined label {target}");
    var mainLabels = this._model.Labels.GetValueOrDefault("") ?? [];
    foreach (var (target, position) in scope.PendingDataLabelRefs)
      if (!labels.Contains(target) && !mainLabels.Contains(target))
        this.Error(position, $"undefined label {target}");
  }

  #endregion

  #region statement binding

  private void BindStatement(Statement statement, Scope scope) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.BindStatement(statement, scope));
      return;
    }
    switch (statement) {
      case GroupStmt group:   // a synthesized multi-statement desugar; flattened inline by the splice pass
        foreach (var member in group.Body)
          this.BindStatement(member, scope);
        break;

      case MemberCallStmt mc:
        this.BindMemberCallStatement(mc, scope);
        break;

      case ForEachStmt fe:
        this.BindForEach(fe, scope);
        break;

      case DestructureStmt ds:
        this.BindDestructure(ds, scope);
        break;

      // pb36 generator-in-TRY (synthesized): bind the handler-save field operands; arm/reraise carry none
      case HandlerSaveStmt hs:
        this.BindExpression(hs.OnerrField, scope);
        this.BindExpression(hs.BpField, scope);
        this.BindExpression(hs.SpField, scope);
        break;
      case HandlerRestoreStmt hr:
        this.BindExpression(hr.OnerrField, scope);
        this.BindExpression(hr.BpField, scope);
        this.BindExpression(hr.SpField, scope);
        break;
      case HandlerArmStmt or HandlerReraiseStmt:
        break;

      case AssignStmt a when a.Target is NameExpr et && this._events.TryGetValue(et.Name, out var evInfo):
        this.BindEventAddRemove(a, et.Name, evInfo, scope);
        break;

      // ERR = n sets the error code itself; it never makes a variable of that name
      case AssignStmt { Target: NameExpr errorCode } setError when IsErrorCode(errorCode)
          && this.LookupVariable(VariableKey(errorCode.Name, errorCode.Suffix), scope) is null:
        this._model.ExpressionTypes[errorCode] = PbType.Integer;
        if (this.BindExpression(setError.Value, scope) is not (ScalarType or WideIntType))
          this.Error(setError.Position, "ERR takes a number");
        break;

      case AssignStmt a: {
        this.CheckRemovedResultKeyword(a.Target, scope);
        if (this.ProcedureNameInArithmeticCompound(a, scope) is { } misuse) {
          this.Error(a.Position, misuse);
          break;
        }
        if (this._deferredSequenceCounts.Contains(a.Value))
          this.ValidateSequenceCount(a.Value, scope);
        if (this.StringNullablePart(a.Target, scope) is { } nullablePart) {
          var store = a with { Target = nullablePart };
          this.BindStatement(store, scope);
          this._model.DesugaredStatements[a] = store;
          break;
        }
        // pb36 nullable assignment: x = value sets Value + HasValue=TRUE; x = NOTHING clears the flag;
        // x = otherNullable falls through to an ordinary UDT copy. Restricted to a plain NameExpr target
        // (binding it is side-effect-free, unlike a property/bit-field member) and a simple-lvalue value
        // probe (so a lambda/tuple/NEW value is never bound out of context). Nullable struct fields and
        // array elements get normal handling - assign their .Value/.HasValue explicitly.
        if (a.Target is NameExpr) {
          var nullTargetType = this.BindExpression(a.Target, scope);
          bool ValueIsNullableLvalue() => a.Value is NameExpr or MemberExpr or IndexExpr && this.IsNullableType(this.BindExpression(a.Value, scope));
          if (this.IsNullableType(nullTargetType)) {
            if (a.Value is NothingExpr) {
              var clear = new AssignStmt(a.Position, new MemberExpr(a.Position, a.Target, "HasValue", TypeSuffix.None), new IntegerLiteralExpr(a.Position, 0, TypeSuffix.None));
              this.BindStatement(clear, scope);
              this._model.DesugaredStatements[a] = clear;
              break;
            }
            if (!ValueIsNullableLvalue()) {
              var set = new List<Statement> {
                new AssignStmt(a.Position, new MemberExpr(a.Position, a.Target, "Value", TypeSuffix.None), a.Value),
                new AssignStmt(a.Position, new MemberExpr(a.Position, a.Target, "HasValue", TypeSuffix.None), new IntegerLiteralExpr(a.Position, -1, TypeSuffix.None)),
              };
              var group = new GroupStmt(a.Position, set);
              this.BindStatement(group, scope);
              this._model.DesugaredStatements[a] = group;
              break;
            }
            // value is also a nullable -> a plain struct copy of both fields (handled by the normal path)
            if (this._model.IsStringNullable(nullTargetType)) {
              var copy = CopyStringNullable(a);
              this.BindStatement(copy, scope);
              this._model.DesugaredStatements[a] = copy;
              break;
            }
          } else if (ValueIsNullableLvalue()) {
            // pb36 auto-unwrap: assigning a nullable to a plain target reads its .Value (error 5 when empty)
            var unwrap = new AssignStmt(a.Position, a.Target, this.CheckedNullableValue(a.Value, scope));
            this.BindStatement(unwrap, scope);
            this._model.DesugaredStatements[a] = unwrap;
            break;
          }
        }
        // pb36 array slice copy: b() = a(lo TO hi) -> REDIM b(0 TO hi-lo) + element copy loop.
        // Bounds may be omitted (the source's LBOUND/UBOUND) or from-end (^n); they are hoisted
        // into LONG temps so runtime expressions evaluate once.
        if (a.Value is CallOrIndexExpr { Arguments: [RangeArgExpr sliceRange] } sliceSrc
            && this.LookupArrayVariable(sliceSrc.Name, sliceSrc.Suffix, scope) is { Type: ArrayType { Rank: 1 } } srcArray) {
          if (srcArray.ArrayClass == ArrayClass.Arena) {
            this.Error(a.Position, "arena arrays cannot be used as slices");
            break;
          }
          var (targetName, targetSuffix) = a.Target switch {
            NameExpr tn => (tn.Name, tn.Suffix),
            CallOrIndexExpr { Arguments.Count: 0 } tc => (tc.Name, tc.Suffix),
            _ => (null, TypeSuffix.None),
          };
          if (targetName is null
              || this.LookupArrayVariable(targetName, targetSuffix, scope) is not { Type: ArrayType { IsDynamic: true, Rank: 1 } }) {
            this.Error(a.Position, "a slice copies into a dynamic rank-1 array (b() = a(lo TO hi))");
            break;
          }
          var pos = a.Position;
          var n = ++this._sliceCounter;
          var srcRef = new NameExpr(pos, sliceSrc.Name, sliceSrc.Suffix);
          Expression Bound(Expression? bound, bool isLower) {
            var ubound = new CallOrIndexExpr(pos, "UBOUND", TypeSuffix.None, [srcRef]);
            return bound switch {
              null => isLower ? new CallOrIndexExpr(pos, "LBOUND", TypeSuffix.None, [srcRef]) : ubound,
              FromEndExpr fe => new BinaryExpr(pos, BinaryOp.Subtract, ubound,
                new BinaryExpr(pos, BinaryOp.Subtract, fe.Index, new IntegerLiteralExpr(pos, 1, TypeSuffix.None))),
              _ => bound,
            };
          }
          var lo = new NameExpr(pos, $"slice{n}_lo", TypeSuffix.Long);
          var hi = new NameExpr(pos, $"slice{n}_hi", TypeSuffix.Long);
          var i = new NameExpr(pos, $"slice{n}_i", TypeSuffix.Long);
          var group = new GroupStmt(pos, [
            new AssignStmt(pos, lo, Bound(sliceRange.Lo, isLower: true)),
            new AssignStmt(pos, hi, Bound(sliceRange.Hi, isLower: false)),
            new RedimStmt(pos, [new VariableDecl(pos, targetName, targetSuffix,
              [(new IntegerLiteralExpr(pos, 0, TypeSuffix.None), new BinaryExpr(pos, BinaryOp.Subtract, hi, lo))], null)]),
            new ForStmt(pos, i, lo, hi, null, [
              new AssignStmt(pos,
                new CallOrIndexExpr(pos, targetName, targetSuffix, [new BinaryExpr(pos, BinaryOp.Subtract, i, lo)]),
                new CallOrIndexExpr(pos, sliceSrc.Name, sliceSrc.Suffix, [i])),
            ]),
          ]);
          this.BindStatement(group, scope);
          this._model.DesugaredStatements[a] = group;
          break;
        }

        // pb36 bit-field write: o.bf = v -> o.$storage = (o.$storage AND clearMask) OR ((v AND mask) << offset),
        // minimized: a constant v folds its masked/shifted value to one literal; a field covering the
        // whole container skips the read-modify-write (the member store truncates); a fold to 0 drops the OR.
        if (a.Target is MemberExpr bfTarget && this.BindExpression(bfTarget.Target, scope) is UdtType bfUdt
            && this.BitFieldOf(bfUdt, bfTarget.Member) is { } wbf) {
          var word = new MemberExpr(a.Position, bfTarget.Target, wbf.Storage, TypeSuffix.None);
          var fieldMask = LowBits(wbf.Width);
          var clearMask = ~(fieldMask << wbf.Offset) & LowBits(wbf.ContainerBits);   // mask to the container's size
          var constant = this._folder.TryFold(a.Value);
          this.CheckBitFieldConstant(a.Value.Position, bfUdt.Name, bfTarget.Member, wbf.Width, a.Value, constant);
          IntegerLiteralExpr Literal(long value) => BitFieldLiteral(a.Position, value, wbf.ContainerBits);

          Expression rhs;
          if (clearMask == 0) {
            // the field IS the container: plain store (the container member truncates the value itself)
            rhs = a.Value;
          } else if (constant?.Integer is { } constVal) {
            // constant value: (v AND mask) << offset folds to a single literal; 0 drops the OR entirely
            var folded = (constVal & fieldMask) << wbf.Offset;
            Expression cleared = new BinaryExpr(a.Position, BinaryOp.And, word, Literal(clearMask));
            rhs = folded == 0 ? cleared : new BinaryExpr(a.Position, BinaryOp.Or, cleared, Literal(folded));
          } else {
            // a DWORD/QUAD container masks the value as a QUAD: AND with a float operand would answer
            // a LONG, and the shift that follows needs every one of the container's bits
            var value = wbf.ContainerBits > 16 ? new CallOrIndexExpr(a.Position, "CQUD", TypeSuffix.None, [a.Value]) : a.Value;
            Expression masked = new BinaryExpr(a.Position, BinaryOp.And, value, Literal(fieldMask));
            if (wbf.Offset > 0)
              masked = new BinaryExpr(a.Position, BinaryOp.ShiftLeft, masked, new IntegerLiteralExpr(a.Position, wbf.Offset, TypeSuffix.None));
            var cleared = new BinaryExpr(a.Position, BinaryOp.And, word, Literal(clearMask));
            rhs = new BinaryExpr(a.Position, BinaryOp.Or, cleared, masked);
          }
          var store = new AssignStmt(a.Position, word, rhs);
          this.BindStatement(store, scope);
          this._model.DesugaredStatements[a] = store;
          break;
        }
        // pb36 tuple literal assigned to a tuple variable: t = (a, b) -> set each Item field (via temps,
        // so a self-referencing build like t = (t.Item2, t.Item1) is correct)
        if (a.Value is TupleExpr tupleLit && a.Target is NameExpr or MemberExpr or IndexExpr
            && this.BindExpression(a.Target, scope) is UdtType tupleTarget && tupleTarget.Name.StartsWith("$tup@", StringComparison.Ordinal)) {
          if (tupleLit.Elements.Count != tupleTarget.Fields.Count)
            this.Error(a.Position, $"tuple has {tupleTarget.Fields.Count} elements but {tupleLit.Elements.Count} values were given");
          var build = new List<Statement>();
          var fieldTemps = new List<Expression>();
          foreach (var element in tupleLit.Elements) {
            var temp = this.DeclareHidden(scope, a.Position, "tup" + ++this._destructureCounter, this.BindExpression(element, scope));
            build.Add(new AssignStmt(a.Position, temp, element));
            fieldTemps.Add(temp);
          }
          for (var i = 0; i < tupleLit.Elements.Count && i < tupleTarget.Fields.Count; ++i)
            build.Add(new AssignStmt(a.Position, new MemberExpr(a.Position, a.Target, "Item" + (i + 1), TypeSuffix.None), fieldTemps[i]));
          var buildGroup = new GroupStmt(a.Position, build);
          this.BindStatement(buildGroup, scope);
          this._model.DesugaredStatements[a] = buildGroup;
          break;
        }
        if (a.Value is CallOrIndexExpr seqCall && this.TryBindSequenceAssignment(a, seqCall, scope))
          break;
        // pb36 generator: e = Gen(args) constructs the enumerator - reset its resume state and seed
        // the captured-parameter fields from the arguments (instead of calling a function)
        if (a is { Target: NameExpr enumTarget, Value: CallOrIndexExpr gen } && this._generatorNames.Contains(gen.Name)) {
          var inits = new List<Statement> {
            new AssignStmt(a.Position, new MemberExpr(a.Position, enumTarget, GeneratedPrefix + "state", TypeSuffix.None), new IntegerLiteralExpr(a.Position, 0, TypeSuffix.None)),
          };
          if (this._generatorParams.TryGetValue(gen.Name, out var paramNames))
            for (var i = 0; i < paramNames.Count && i < gen.Arguments.Count; ++i)
              inits.Add(new AssignStmt(a.Position, new MemberExpr(a.Position, enumTarget, GeneratedPrefix + paramNames[i], TypeSuffix.None), gen.Arguments[i]));
          var construct = new GroupStmt(a.Position, inits);
          this.BindStatement(construct, scope);
          this._model.DesugaredStatements[a] = construct;
          break;
        }
        // pb36 constructor: p = Type(args) runs the type's constructor with the target as BYREF THIS
        if (a.Value is CallOrIndexExpr ctor && this._typeConstructors.Contains(ctor.Name)) {
          var callArgs = new List<Expression>(ctor.Arguments.Count + 1) { a.Target };
          callArgs.AddRange(ctor.Arguments);
          var call = new CallStmt(a.Position, ctor.Name + "." + ctor.Name, callArgs, UsedCallKeyword: false);
          this.BindCallStatement(call, scope);
          this._model.DesugaredStatements[a] = call;
          break;
        }
        // pb36 struct return: q = F(args) where F returns a UDT by value passes q as the hidden result
        // buffer, so F writes its result straight into q (no copy) - lowered to CALL F(args, q). Covers a
        // generic function too (resolve the instance first - it carries the hidden buffer iff UDT-returning).
        if (a.Value is CallOrIndexExpr sretCall) {
          var returnsUdt = this._genericProcs.ContainsKey(sretCall.Name)
            ? this.ResolveGenericCall(sretCall.Name, sretCall.Arguments, sretCall.Position, scope, sretCall.TypeArguments) is { HasSretParam: true }
            : this._model.Overloads.TryGetValue(sretCall.Name, out var sretSet) && sretSet.Any(p => p is { IsFunction: true, HasSretParam: true });
          if (returnsUdt) {
            var callArgs = new List<Expression>(sretCall.Arguments) { a.Target };
            var call = new CallStmt(a.Position, sretCall.Name, callArgs, UsedCallKeyword: false, sretCall.TypeArguments);
            this.BindCallStatement(call, scope);
            if (this._model.CallBindings.TryGetValue(call, out var returned) && returned.ReturnType is { } returnType) {
              var resultTargetType = this._model.TypeOf(a.Target);
              if (this.IsOutcomeType(resultTargetType) || this.IsOutcomeType(returnType))
                this.CheckAssignable(resultTargetType, returnType, a.Position);
            }
            this._model.DesugaredStatements[a] = call;
            break;
          }
        }
        // pb36 operator overloading returning a TYPE: c = a OP b -> CALL Type.op_X(a, b, c) (struct return)
        if (a.Value is BinaryExpr opBin && this.UdtOperatorProc(this.BindExpression(opBin.Left, scope), opBin.Op) is { } opCall
            && this._model.Overloads.TryGetValue(opCall, out var opCallSet) && opCallSet.Any(p => p.HasSretParam)) {
          var call = new CallStmt(a.Position, opCall, [opBin.Left, opBin.Right, a.Target], UsedCallKeyword: false);
          this.BindCallStatement(call, scope);
          this._model.DesugaredStatements[a] = call;
          break;
        }
        // pb36 generator: inside MoveNext, a write to a captured generator parameter/local -> THIS.$name
        if (a.Target is NameExpr capTarget && scope.Proc?.GeneratorCaptures is { } caps && caps.TryGetValue(capTarget.Name, out var capWrite)) {
          var lowered = new AssignStmt(a.Position, ThisField(a.Position, capWrite), a.Value);
          this.BindStatement(lowered, scope);
          this._model.DesugaredStatements[a] = lowered;
          break;
        }
        // pb36 property accessor: FIELD = expr writes the backing field (THIS.$Prop = expr)
        if (a.Target is NameExpr { Suffix: TypeSuffix.None } unbackedField && this.IsFieldWithoutBacking(unbackedField, scope))
          break;
        if (a.Target is NameExpr { Suffix: TypeSuffix.None } fieldTarget && scope.Proc?.BackingField is { } backingWrite
            && fieldTarget.Name.Equals("FIELD", StringComparison.OrdinalIgnoreCase)) {
          var lowered = new AssignStmt(a.Position, ThisField(a.Position, backingWrite), a.Value);
          this.BindStatement(lowered, scope);
          this._model.DesugaredStatements[a] = lowered;
          break;
        }
        if (a.Target is MemberExpr propTarget && this.TryBindPropertySet(a, propTarget, scope))
          break;
        if (a.Target is MemberExpr writeTarget)
          this.CheckReadonlyFieldWrite(writeTarget, scope);
        var targetType = this.BindAssignTarget(a.Target, scope);
        // first-class procedures: assigning a bare procedure name to a delegate-typed target takes its
        // address implicitly - x = Handler == x = CODEPTR32(Handler). Only a delegate: into a DWORD
        // (or any other scalar) a parameterless FUNCTION's name is a CALL, as in every PB dialect
        if (targetType is ProcPtrType && this.TryImplicitCodePtr(a.Value, scope) is { } implicitPtr) {
          var wrapped = new AssignStmt(a.Position, a.Target, implicitPtr);
          this.BindStatement(wrapped, scope);
          this._model.DesugaredStatements[a] = wrapped;
          break;
        }
        var valueType = this.BindWithExpected(a.Value, targetType as ProcPtrType, scope);
        if (targetType is not ProcPtrType && a.Value is LambdaExpr codeOnly)
          this._codeOnlyLambdas.Add((codeOnly, a.Target is CallOrIndexExpr { Name: var evh } && evh.EndsWith("__evh", StringComparison.Ordinal)
            ? "an EVENT handler list (which holds DWORD code pointers)" : "a DWORD"));
        this.CheckAssignable(targetType, valueType, a.Position);
        this.NarrowStoredArithmetic(a.Value, targetType);
        if (targetType is ProcPtrType pp && a.Value is LambdaExpr lam && this._model.LambdaProcs.TryGetValue(lam, out var lifted))
          this.CheckProcPtrCompatible(pp, lifted, a.Position);
        break;
      }

      case CallStmt c:
        this.BindCallStatement(c, scope);
        break;

      case CallPtrStmt cp:
        this.BindExpression(cp.Pointer, scope);
        foreach (var argument in cp.Arguments)
          this.BindExpression(argument, scope);
        break;

      case DimStmt dim:
        if (dim.Class == ArrayClass.Arena) {
          this.Error(dim.Position, "DIM ARENA must be a direct declaration at the start of an ARENA block");
          break;
        }
        if (dim.Class != ArrayClass.Arena && dim.Variables.Any(v =>
            v.ArrayBounds != null && this.LookupArrayVariable(v.Name, v.Suffix, scope)?.ArrayClass == ArrayClass.Arena)) {
          this.Error(dim.Position, "cannot redeclare an arena array");
          break;
        }
        this.BindDimInScope(dim, scope);
        break;

      case RedimStmt redim:
        foreach (var v in redim.Variables) {
          foreach (var (lower, upper) in v.ArrayBounds ?? []) {
            if (lower != null)
              this.BindExpression(lower, scope);
            this.BindExpression(upper, scope);
          }
          var symbol = this.LookupArrayVariable(v.Name, v.Suffix, scope);
          if (symbol == null) {
            // REDIM can introduce a dynamic array
            var created = this.CreateVariable(v with { ArrayBounds = v.ArrayBounds }, scope.Proc == null ? VariableStorage.Global : VariableStorage.Local, redim.Position);
            if (created != null) {
              created.Type = created.Type is ArrayType at ? at with { StaticBounds = null } : new ArrayType(created.Type, null, v.ArrayBounds?.Count ?? 1);
              this.Register(created, v, scope);
              this._model.RedimBindings[v] = created;
            }
          } else if (symbol.ArrayClass == ArrayClass.Arena)
            this.Error(redim.Position, "cannot REDIM an arena array");
          else if (symbol.Type is ArrayType { IsDynamic: false })
            this.Error(redim.Position, $"REDIM on static array {v.Name} (use $DYNAMIC)");
          else if (symbol.Type is ArrayType array && (v.ArrayBounds?.Count ?? 0) != array.Rank)
            this.Error(v.Position, $"REDIM of {v.Name} changes array rank from {array.Rank} to {v.ArrayBounds?.Count ?? 0}");
          else
            this._model.RedimBindings[v] = symbol;
        }
        break;

      case EraseStmt erase:
        foreach (var array in erase.Arrays) {
          var arraySymbol = this.LookupArrayVariable(array.Name, array.Suffix, scope);
          if (arraySymbol == null) {
            this.Error(array.Position, $"{array.Name} is not an array");
            continue;
          }
          if (arraySymbol.ArrayClass == ArrayClass.Arena)
            this.Error(array.Position, "cannot ERASE an arena array");
          this._model.VariableBindings[array] = arraySymbol;
          this._model.ExpressionTypes[array] = arraySymbol.Type;
        }
        break;

      case IfStmt i:
        this.BindExpression(i.Condition, scope);
        this.BindBlock(i.Then, scope);
        foreach (var (condition, body) in i.ElseIfs) {
          this.BindExpression(condition, scope);
          this.BindBlock(body, scope);
        }
        if (i.Else != null)
          this.BindBlock(i.Else, scope);
        break;

      case SelectStmt sel:
        this.BindExpression(sel.Subject, scope);
        foreach (var arm in sel.Arms) {
          foreach (var selector in arm.Selectors) {
            if (selector.Value != null)
              this.BindExpression(selector.Value, scope);
            if (selector.RangeUpper != null)
              this.BindExpression(selector.RangeUpper, scope);
          }
          this.BindBlock(arm.Body, scope);
        }
        break;

      case ForStmt f: {
        var counter = this.BindExpression(f.Variable, scope);
        if (NumericValueType(counter) is not (ScalarType or WideIntType))
          this.Error(f.Position, "FOR counter must be numeric");
        this.BindExpression(f.From, scope);
        this.BindExpression(f.To, scope);
        if (f.Step != null)
          this.BindExpression(f.Step, scope);
        this.BindBlock(f.Body, scope);
        break;
      }

      case DoLoopStmt d:
        if (d.PreCondition != null)
          this.BindExpression(d.PreCondition, scope);
        if (d.PostCondition != null)
          this.BindExpression(d.PostCondition, scope);
        this.BindBlock(d.Body, scope);
        break;

      case GotoStmt g:
        scope.PendingLabelRefs.Add((g.Target, g.Position));
        break;

      case GosubStmt g:
        scope.PendingLabelRefs.Add((g.Target, g.Position));
        break;

      case GotoPtrStmt gp:
        this.BindExpression(gp.Pointer, scope);
        break;

      case GosubPtrStmt gsp:
        this.BindExpression(gsp.Pointer, scope);
        break;

      case ReturnStmt r when r.Target != null:
        scope.PendingLabelRefs.Add((r.Target, r.Position));
        break;

      case OnGotoStmt og:
        this.BindExpression(og.Selector, scope);
        foreach (var target in og.Targets)
          scope.PendingLabelRefs.Add((target, og.Position));
        break;

      case OnErrorStmt { Local: true } when scope.Proc is null:
        this.Error(statement.Position, "ON LOCAL ERROR needs a SUB, FUNCTION or DEF FN");   // PBC 3.50: error 484
        break;

      case OnErrorStmt oe when oe.Target is { } target:
        scope.PendingLabelRefs.Add((target, oe.Position));
        break;

      case ArenaStmt arena:
        this.BindArena(arena, scope);
        break;

      // PB 3.6 TRY/CATCH/FINALLY: bind each block in the same scope (the front-end
      // parser already enforced at least one of CATCH/FINALLY and the dialect gate).
      case TryStmt t:
        this.BindBlock(t.Body, scope);
        if (t.Catch != null)
          this.BindBlock(t.Catch, scope);
        if (t.Finally != null)
          this.BindBlock(t.Finally, scope);
        break;

      case ResumeStmt rs when rs.Target != null:
        scope.PendingLabelRefs.Add((rs.Target, rs.Position));
        break;

      // TIMER, predefined KEY, COM, UEVENT, PEN and STRIG have dispatch.
      case OnEventStmt ev:
        if (ev.Index != null)
          this.BindExpression(ev.Index, scope);
        if (this.EffectiveDialect.Family() == DialectFamily.Microsoft) {
          if (ev.Target != "0" && !this._model.Labels[""].Contains(ev.Target))
            this.Error(ev.Position, $"undefined label {ev.Target}");
        } else
          scope.PendingLabelRefs.Add((ev.Target, ev.Position));
        if (!(ev.EventKind is ("TIMER" or "KEY" or "COM" or "STRIG") && ev.Index is not null
            || ev.EventKind is ("UEVENT" or "PEN") && ev.Index is null))
          this.Warn(ev.Position, $"ON {ev.EventKind} is accepted but has no effect: this runtime has no event dispatch");
        break;

      case EventControlStmt ec:
        if (ec.Index != null)
          this.BindExpression(ec.Index, scope);
        if (!(ec.EventKind is ("TIMER" or "UEVENT" or "PEN") && ec.Index is null
            || ec.EventKind is ("KEY" or "COM" or "STRIG") && ec.Index is not null)
            || ec.Mode is not ("ON" or "OFF" or "STOP"))
          this.Warn(ec.Position, $"{ec.EventKind} {ec.Mode} is accepted but has no effect: this runtime has no event dispatch");
        break;

      case IncrDecrStmt id: {
        // pb36 generator: INCR/DECR of a captured generator parameter/local persists across resumes
        // as the enumerator field (THIS.$name = THIS.$name +/- amount), so lower it like a write.
        if (id.Target is NameExpr incrTarget && scope.Proc?.GeneratorCaptures is { } incrCaps && incrCaps.TryGetValue(incrTarget.Name, out var incrField)) {
          var amount = id.Amount ?? new IntegerLiteralExpr(id.Position, 1, TypeSuffix.None);
          var lowered = new AssignStmt(id.Position, ThisField(id.Position, incrField),
            new BinaryExpr(id.Position, id.Increment ? BinaryOp.Add : BinaryOp.Subtract, ThisField(id.Position, incrField), amount));
          this.BindStatement(lowered, scope);
          this._model.DesugaredStatements[id] = lowered;
          break;
        }
        this.BindAssignTarget(id.Target, scope);
        if (id.Amount != null)
          this.BindExpression(id.Amount, scope);
        break;
      }

      case SwapStmt sw:
        this.BindAssignTarget(sw.Left, scope);
        this.BindAssignTarget(sw.Right, scope);
        break;

      case ReplaceStmt replace: {
        this.BindExpression(replace.Find, scope);
        this.BindExpression(replace.With, scope);
        if (this.BindAssignTarget(replace.Target, scope) is not (StringType or FlexType))
          this.Error(replace.Position, "REPLACE needs a dynamic string target");
        break;
      }

      case BitStmt bit: {
        var targetType = this.BindAssignTarget(bit.Target, scope);
        if (targetType is not (ScalarType { IsFloat: false } or WideIntType))
          this.Error(bit.Position, "BIT statement needs an integral variable");
        this.BindExpression(bit.Bit, scope);
        break;
      }

      case ExitFarStmt ef when ef.AtLabel != null:
        scope.PendingLabelRefs.Add((ef.AtLabel, ef.Position));
        break;

      case ExitFarStmt:
        break;

      case ArraySortStmt sort:
        this.BindArrayStatement(sort.Array, sort.Count, sort.FromPos, sort.ToPos, sort.Collate, scope);
        if (sort.TagArray != null)
          this.BindExpression(sort.TagArray, scope);
        break;

      case ArrayScanStmt scan:
        this.BindArrayStatement(scan.Array, scan.Count, scan.FromPos, scan.ToPos, scan.Collate, scope);
        this.BindExpression(scan.Match, scope);
        this.BindAssignTarget(scan.Target, scope);
        break;

      case MidAssignStmt mid:
        this.BindAssignTarget(mid.Target, scope);
        this.BindExpression(mid.Start, scope);
        if (mid.Length != null)
          this.BindExpression(mid.Length, scope);
        this.BindExpression(mid.Value, scope);
        break;

      case AscAssignStmt asc: {
        var targetType = this.BindAssignTarget(asc.Target, scope);
        if (targetType is not (StringType or FixedStringType or AsciizType or FlexType))
          this.Error(asc.Position, "ASC statement needs a string target");
        if (asc.Index != null)
          this.BindExpression(asc.Index, scope);
        this.BindExpression(asc.Value, scope);
        break;
      }

      case StdOutStmt so:
        if (so.Value != null)
          this.BindExpression(so.Value, scope);
        break;

      case StdInStmt si:
        if (si.Count != null)
          this.BindExpression(si.Count, scope);
        if (this.BindAssignTarget(si.Target, scope) is not (StringType or FlexType))
          this.Error(si.Position, "STDIN needs a dynamic string target");
        break;

      case LsetRsetStmt ls:
        this.BindAssignTarget(ls.Target, scope);
        this.BindExpression(ls.Value, scope);
        break;

      case PrintStmt p:
        if (p.FileNumber != null)
          this.BindExpression(p.FileNumber, scope);
        if (p.UsingFormat != null)
          this.BindExpression(p.UsingFormat, scope);
        foreach (var item in p.Items)
          if (item.Value != null)
            this.BindExpression(item.Value, scope);
        break;

      case WriteStmt write:
        if (write.FileNumber != null)
          this.BindExpression(write.FileNumber, scope);
        foreach (var item in write.Items)
          this.BindExpression(item, scope);
        break;

      case IterateStmt:
        break;

      // a YIELD that reaches binding was not rewritten by a generator's MoveNext lowering, so it
      // sits outside a generator FUNCTION (an unsupported position inside one is reported there)
      case YieldStmt y:
        if (scope.Proc is not { } yieldProc || !this.IsGeneratorMoveNext(yieldProc))
          this.Error(y.Position, scope.Proc is { IsFunction: false }
            ? "YIELD is allowed only in a FUNCTION: a generator's AS type is its element type and a SUB has none - write FUNCTION Name(...) AS <element type>"
            : "YIELD is allowed only in a generator FUNCTION (a module-level FUNCTION whose body contains YIELD)");
        this.BindExpression(y.Value, scope);
        break;

      case InputStmt input:
        if (input.FileNumber != null)
          this.BindExpression(input.FileNumber, scope);
        foreach (var target in input.Targets)
          this.BindAssignTarget(target, scope);
        break;

      case OpenStmt open:
        this.BindExpression(open.FileName, scope);
        this.BindExpression(open.FileNumber, scope);
        if (open.RecordLength != null)
          this.BindExpression(open.RecordLength, scope);
        break;

      case CloseStmt close:
        foreach (var n in close.FileNumbers)
          this.BindExpression(n, scope);
        break;

      case GetPutFileStmt gp:
        this.BindExpression(gp.FileNumber, scope);
        if (gp.RecordNumber != null)
          this.BindExpression(gp.RecordNumber, scope);
        if (gp.Variable != null)
          this.BindExpression(gp.Variable, scope);
        break;

      case SeekStmt seek:
        this.BindExpression(seek.FileNumber, scope);
        this.BindExpression(seek.Target, scope);
        break;

      case FieldStmt field:
        this.BindExpression(field.FileNumber, scope);
        foreach (var (width, target) in field.Fields) {
          this.BindExpression(width, scope);
          this.BindAssignTarget(target, scope);
        }
        break;

      case ReadStmt read:
        foreach (var target in read.Targets)
          this.BindAssignTarget(target, scope);
        break;

      case RestoreStmt restore when restore.Target != null:
        scope.PendingDataLabelRefs.Add((restore.Target, restore.Position));
        break;

      case ChainStmt chain:
        if (this.BindExpression(chain.Target, scope) is not (StringType or FixedStringType or FlexType or AsciizType))
          this.Error(chain.Position, "CHAIN/RUN needs a file-name string");
        break;

      case ErrorStmt err:
        this.BindExpression(err.Code, scope);
        break;

      case EndStmt end when end.ExitCode != null:
        this.BindExpression(end.ExitCode, scope);
        break;

      case DefSegStmt seg:
        if (seg.Segment != null)
          this.BindExpression(seg.Segment, scope);
        break;

      case CommandStmt cmd:
        foreach (var argument in cmd.Arguments)
          if (argument != null)
            this.BindExpression(argument, scope);
        this.NoteCommandWithNoEffect(cmd);
        this.CheckCommandArity(cmd);
        this.CheckMacroString(cmd, scope);
        break;

      case LineStmt line:
        foreach (var e in new[] { line.From?.X, line.From?.Y, line.To.X, line.To.Y, line.Color, line.Style })
          if (e != null)
            this.BindExpression(e, scope);
        break;

      case CircleStmt circle:
        foreach (var e in new[] { circle.Center.X, circle.Center.Y, circle.Radius, circle.Color, circle.Start, circle.End, circle.Aspect })
          if (e != null)
            this.BindExpression(e, scope);
        break;

      case PsetStmt pset:
        this.BindExpression(pset.Point.X, scope);
        this.BindExpression(pset.Point.Y, scope);
        if (pset.Color != null)
          this.BindExpression(pset.Color, scope);
        break;

      case GetPutGraphicsStmt gg:
        this.BindExpression(gg.From.X, scope);
        this.BindExpression(gg.From.Y, scope);
        if (gg.To != null) {
          this.BindExpression(gg.To.Value.X, scope);
          this.BindExpression(gg.To.Value.Y, scope);
        }
        // A bare sprite name denotes the array, not the scalar of the same name.
        if (gg.Array is NameExpr sprite && this.LookupArrayVariable(sprite.Name, sprite.Suffix, scope) is { } buffer) {
          this._model.VariableBindings[sprite] = buffer;
          this._model.ExpressionTypes[sprite] = buffer.Type;
        } else
          this.BindExpression(gg.Array, scope);
        break;

      case InlineAsmStmt asmStmt:
        // QUIRK 2.21 (FAQ): 3.0 resolved inline-asm variable operands differently
        // from 3.1+; PB-Compiler always applies 3.1+ semantics - surface that
        // once when compiling under --dialect pb30 (oracle verification pending)
        if (this._dialect == Dialect.Pb30 && !this._warnedAsm30) {
          this._warnedAsm30 = true;
          this.Warn(asmStmt.Position, "PB 3.0 inline-asm operand semantics (FAQ 2.21) are not replicated; 3.1+ semantics apply");
        }
        break;

      case DeferredSourceStmt deferred:
        this.Warn(deferred.Position,
          $"deferred {this._dialect.DisplayName()} source was not syntax-checked: {deferred.Text}");
        break;

      // PBC 3.50 splits code only between procedures: inside one, $SEGMENT is "Error 476:
      // Block/scanned statements not allowed here" (#891).
      case MetaStmt { Command: var segment } when scope.Proc != null && segment.Equals("SEGMENT", StringComparison.OrdinalIgnoreCase):
        this.Error(statement.Position, "$SEGMENT is not allowed inside SUB/FUNCTION");
        break;

      // declarations already handled in pass 1 (module) or harmless here; labels collected upfront
      case LabelStmt or DataStmt or MetaStmt or EquateStmt or DefTypeStmt
        or ExitStmt or ReturnStmt or ResumeStmt or OnErrorStmt or EndStmt or RestoreStmt or EventControlStmt:
        break;

      // PB 3.6: a nested SUB/FUNCTION inside a proc is lifted + bound separately (see
      // PreScanNestedProcedures); here it is a no-op when the feature is available.
      case SubDecl or FunctionDecl when scope.Proc != null:
        if (!DialectFacts.IsAvailable(LanguageFeature.NestedProcedures, this._dialect))
          this.Error(statement.Position, "declaration not allowed inside SUB/FUNCTION");
        break;

      // pb36 contracts: the condition must be boolean-ish; checked at run time (debug), pruned in release
      case RequireStmt rq:
        this.BindExpression(rq.Condition, scope);
        break;

      case ResourceStmt:
        if (scope.Proc != null)
          this.Error(statement.Position, "$RESOURCE is module-level only");
        break;

      // pb36 $ASSERT: evaluated right here at bind time; emits no code at all
      case StaticAssertStmt sa: {
        this.BindExpression(sa.Condition, scope);   // resolves reflection subexpressions into foldable desugars
        if (this._folder.TryFold(sa.Condition)?.Integer is not { } truth)
          this.Error(sa.Position, "$ASSERT condition must be a compile-time constant");
        else if (truth == 0)
          this.Error(sa.Position, sa.Message is { } m ? $"$ASSERT failed: {m}" : "$ASSERT failed");
        break;
      }

      case TypeDecl or UnionDecl or TypeAliasDecl or DeclareStmt or SubDecl or FunctionDecl or DefFnDecl:
        if (scope.Proc != null)
          this.Error(statement.Position, "declaration not allowed inside SUB/FUNCTION");
        break;

      default:
        this.Warn(statement.Position, $"statement {statement.GetType().Name} not yet semantically checked");
        break;
    }
  }

  private bool _hasArena;
  private readonly Dictionary<VariableSymbol, ArenaStmt> _arenaOwners = new(ReferenceEqualityComparer.Instance);

  private void BindArena(ArenaStmt arena, Scope scope) {
    this._hasArena = true;
    var nodes = AstWalker.DescendantNodes(arena.Body).OfType<Statement>();
    foreach (var statement in nodes)
      if (statement is LabelStmt or GotoStmt or GotoPtrStmt or GosubStmt or GosubPtrStmt
          or OnGotoStmt or ReturnStmt or ExitStmt or IterateStmt or ExitFarStmt or EndStmt
          or ChainStmt or YieldStmt or OnErrorStmt or ResumeStmt or OnEventStmt or InlineAsmStmt)
        this.Error(statement.Position, "non-local control transfer is not supported in an ARENA block");

    var declarations = true;
    foreach (var statement in arena.Body) {
      if (statement is DimStmt { Class: ArrayClass.Arena } dim && declarations) {
        this.BindArenaDeclaration(arena, dim, scope);
        continue;
      }
      declarations = false;
      this.BindStatement(statement, scope);
    }
  }

  private void BindArenaDeclaration(ArenaStmt arena, DimStmt dim, Scope scope) {
    if (dim.SharedFlag || scope.Proc?.IsStatic == true
        || dim.Variables.Any(v => v.Storage is StorageClass.Shared or StorageClass.Static || v.ArrayBounds is not { Count: 1 } || v.Initializer != null)) {
      this.Error(dim.Position, "DIM ARENA requires a non-shared rank-one numeric array with bounds");
      return;
    }
    foreach (var v in dim.Variables) {
      if (this.LookupArrayVariable(v.Name, v.Suffix, scope) != null) {
        this.Error(v.Position, "arena array name must be unique in its procedure");
        continue;
      }
      var symbol = this.CreateVariable(v, scope.Proc == null ? VariableStorage.Global : VariableStorage.Local,
        dim.Position, ArrayClass.Arena);
      if (symbol is not { Type: ArrayType { Element: ScalarType } }) {
        this.Error(v.Position, "DIM ARENA requires numeric elements");
        continue;
      }
      // Bind bounds before publishing the array: its descriptor is not initialized yet.
      foreach (var (lower, upper) in v.ArrayBounds!) {
        if (lower != null)
          this.BindExpression(lower, scope);
        this.BindExpression(upper, scope);
      }
      this.Register(symbol, v, scope);
      this._arenaOwners.Add(symbol, arena);
    }
  }

  private void ValidateArenaReferences() {
    if (!this._hasArena)
      return;
    var all = AstWalker.DescendantNodes(this._model.MainBody)
      .Concat(this._model.ProcedureList.Where(p => p.Body != null)
        .SelectMany(p => AstWalker.DescendantNodes(p.Body!))).ToArray();
    // Legacy RESUME can re-enter a cleaned region at a saved statement address; EXIT FAR can
    // skip cleanup across a call. Neither has a lexical target that proves the boundary is safe.
    foreach (var statement in all.OfType<Statement>())
      if (statement is OnErrorStmt or ResumeStmt or ExitFarStmt or GotoPtrStmt or GosubPtrStmt)
        this.Error(statement.Position, "an ARENA block requires structured error handling and control transfers");
    var allowed = this._arenaOwners.Values.Distinct<ArenaStmt>(ReferenceEqualityComparer.Instance)
      .ToDictionary(a => a, a => AstWalker.DescendantNodes(a.Body).OfType<Expression>()
        .ToHashSet<Expression>(ReferenceEqualityComparer.Instance), (IEqualityComparer<ArenaStmt>)ReferenceEqualityComparer.Instance);
    bool IsArena(Expression e) => this._model.VariableBindings.TryGetValue(e, out var s)
      && this._arenaOwners.ContainsKey(s);
    bool ContainsArena(object node) => AstWalker.DescendantNodes(node).OfType<Expression>().Any(IsArena);
    foreach (var expression in all.OfType<Expression>()) {
      if (this._model.VariableBindings.TryGetValue(expression, out var symbol)
          && this._arenaOwners.TryGetValue(symbol, out var owner)
          && !allowed[owner].Contains(expression))
        this.Error(expression.Position, "arena array used outside its owning region");
      if (expression is CallOrIndexExpr call && !IsArena(call)
          && !(this._model.IntrinsicBindings.ContainsKey(call)
            && (call.Name.Equals("LBOUND", StringComparison.OrdinalIgnoreCase)
              || call.Name.Equals("UBOUND", StringComparison.OrdinalIgnoreCase)))
          && ContainsArena(call))
        this.Error(call.Position, "arena array cannot be passed to a call or addressed");
      if (expression is CallOrIndexExpr indexed && IsArena(indexed) && indexed.Arguments.Count != 1)
        this.Error(indexed.Position, "arena array requires one element subscript");
    }
    foreach (var statement in all.OfType<Statement>())
      if (statement is (CallStmt or CallPtrStmt or MemberCallStmt or CommandStmt or ArraySortStmt or ArrayScanStmt
          or DestructureStmt) && ContainsArena(statement))
        this.Error(statement.Position, "arena array cannot be passed to a call or command");
  }

  private void BindBlock(IReadOnlyList<Statement> body, Scope scope) {
    foreach (var statement in body)
      this.BindStatement(statement, scope);
  }

  /// <summary>Binds the common parts of ARRAY SORT/SCAN; the target must be an array.</summary>
  private void BindArrayStatement(CallOrIndexExpr array, Expression? count, Expression? fromPos, Expression? toPos, Expression? collate, Scope scope) {
    var symbol = this.LookupArrayVariable(array.Name, array.Suffix, scope);
    if (symbol is { Type: ArrayType arrayType }) {
      this._model.VariableBindings[array] = symbol;
      this._model.ExpressionTypes[array] = arrayType;
    } else
      this.Error(array.Position, $"{array.Name} is not an array");
    foreach (var e in new[] { count, fromPos, toPos, collate }.OfType<Expression>())
      this.BindExpression(e, scope);
    foreach (var start in array.Arguments)
      this.BindExpression(start, scope);
  }

  private void BindDimInScope(DimStmt dim, Scope scope) {
    // An absolute view needs a named segment; a missing AT is not the same as AT 0.
    if (dim.Class == ArrayClass.Absolute && dim.AtAddress is null)
      this.Error(dim.Position, "DIM ABSOLUTE requires an AT segment");

    // PB 3.6 fused declare-and-initialize: bind the initializer, infer/resolve the
    // type, declare the variable, and record a real assignment that the post-bind
    // splice pass inserts after this DIM (so codegen/optimizer see the write).
    foreach (var v in dim.Variables.Where(v => v.Initializer != null))
      this.BindDimInitializer(dim, v, scope);

    if (scope.Proc == null) {
      if (dim.Class == ArrayClass.Stack)
        this.Error(dim.Position, "a STACK array lives in a procedure's stack frame - not at module level");
      // module DIMs were declared in pass 1 - but dynamic bounds are runtime
      // expressions that still need binding (DIM a(n) with a variable bound)
      foreach (var v in dim.Variables)
        foreach (var (lower, upper) in v.ArrayBounds ?? []) {
          if (lower != null)
            this.BindExpression(lower, scope);
          this.BindExpression(upper, scope);
        }
      return;
    }

    foreach (var v in dim.Variables) {
      if (v.Initializer != null)
        continue; // already declared + bound by BindDimInitializer above
      foreach (var (lower, upper) in v.ArrayBounds ?? []) {
        if (lower != null)
          this.BindExpression(lower, scope);
        this.BindExpression(upper, scope);
      }

      var key = VariableKey(v.Name, v.Suffix, v.ArrayBounds != null);
      var storageClass = dim.StorageOf(v);
      switch (storageClass) {
        case StorageClass.Shared: {
          // SHARED inside a proc aliases the module-level variable
          if (!this._model.ModuleVariables.TryGetValue(key, out var moduleVar)) {
            var created = this.CreateVariable(v, VariableStorage.Global, dim.Position);
            if (created == null)
              continue;
            created.IsShared = true;
            this._model.ModuleVariables[key] = moduleVar = created;
          }
          moduleVar.IsShared = true;
          scope.Proc.Variables[key] = moduleVar;
          break;
        }

        case StorageClass.Static: {
          if (dim.Class == ArrayClass.Stack)
            this.Error(dim.Position, $"STACK array {v.Name} cannot be STATIC");
          var symbol = this.CreateVariable(v, VariableStorage.Static, dim.Position);
          if (symbol != null)
            scope.Proc.Variables[key] = symbol;
          break;
        }

        default: {
          // in a SUB ... STATIC a LOCAL variable still starts over with every call
          var storage = scope.Proc.IsStatic && storageClass != StorageClass.Local ? VariableStorage.Static : VariableStorage.Local;
          var symbol = this.CreateVariable(v, storage, dim.Position, dim.Class);
          if (symbol == null)
            continue;
          // pb36 STACK array: frame-resident, so it needs a real frame (Local, not STATIC)
          // and compile-time bounds (the frame is laid out before the first instruction)
          if (dim.Class == ArrayClass.Stack) {
            if (storage != VariableStorage.Local)
              this.Error(dim.Position, $"STACK array {v.Name} cannot live in a STATIC procedure's frame");
            else if (symbol.Type is not ArrayType { StaticBounds: not null })
              this.Error(dim.Position, $"STACK array {v.Name} needs compile-time bounds");
          }
          if (scope.Proc.Variables.TryGetValue(key, out var existing) && !Equals(existing.Type, symbol.Type))
            this.Error(dim.Position, $"variable {v.Name} already declared with a different type");
          else
            scope.Proc.Variables[key] = symbol;
          break;
        }
      }
    }
  }

  private void Register(VariableSymbol symbol, VariableDecl v, Scope scope) {
    var key = VariableKey(v.Name, v.Suffix, v.ArrayBounds != null);
    if (scope.Proc != null)
      scope.Proc.Variables[key] = symbol;
    else
      this._model.ModuleVariables[key] = symbol;
  }

  /// <summary>
  /// Declares a PB 3.6 <c>DIM x [AS type] = value</c>: binds the initializer (so its
  /// type is known), creates the variable with the explicit type or the inferred
  /// initializer type, and records a bound assignment for the splice pass to insert
  /// after the DIM. The variable lives where its storage class dictates (a proc local,
  /// or a module global at main level).
  /// </summary>
  private void BindDimInitializer(DimStmt dim, VariableDecl v, Scope scope) {
    // PB 3.6 object initializer: DIM p = NEW Udt { .field = value, ... } lowers to a
    // UDT declaration plus one assignment per listed field (unlisted fields keep
    // their zero value). The NEW node is consumed here and never reaches codegen.
    if (v.Initializer is NewExpr nu) {
      this.BindNewInitializer(dim, v, nu, scope);
      return;
    }
    if (v.Initializer is ArrayLiteralExpr lit) {
      this.BindArrayInitializer(dim, v, lit, scope);
      return;
    }

    // pb36 constructor: DIM p = Type(args) declares p AS Type and runs its constructor, exactly as
    // the assignment p = Type(args) does. Only a TYPE name with no procedure, variable or generic of
    // the same name is a constructor call here.
    if (v.Initializer is CallOrIndexExpr { TypeArguments: null } ctor && this._model.Udts.TryGetValue(ctor.Name, out var ctorType)
        && !this._model.Overloads.ContainsKey(ctor.Name) && !this._genericProcs.ContainsKey(ctor.Name)
        && this.LookupArrayVariable(ctor.Name, ctor.Suffix, scope) is null) {
      if (!this._typeConstructors.Contains(ctor.Name)) {
        this.Error(v.Position, $"TYPE {ctor.Name} has no constructor (a member SUB {ctor.Name}): write DIM {v.Name} AS {ctor.Name}");
        return;
      }
      if (v.Type != null && this.ResolveTypeName(v.Type) != ctorType) {
        this.Error(v.Position, $"{ctor.Name}(...) constructs a {ctor.Name}, but {v.Name}'s AS clause names another type: write DIM {v.Name} = {ctor.Name}(...)");
        return;
      }
      this.DeclareInitializedVariable(dim, v, ctorType, scope);
      var construct = new AssignStmt(v.Position, new NameExpr(v.Position, v.Name, v.Suffix), ctor);
      this.BindStatement(construct, scope);
      this.InitListOf(dim).Add(construct);
      return;
    }

    if (v.Initializer is CallOrIndexExpr sequence && this.PrepareSequence(sequence, scope) is { } prepared) {
      var inferred = this._model.Udts[prepared.Name];
      var declared = v.Type == null ? inferred : this.ResolveTypeName(v.Type);
      if (declared != inferred) {
        this.Error(v.Position, "sequence initializer needs its inferred enumerator TYPE");
        return;
      }
      this.DeclareInitializedVariable(dim, v, inferred, scope);
      var construct = new AssignStmt(v.Position, new NameExpr(v.Position, v.Name, v.Suffix), prepared);
      this.BindStatement(construct, scope);
      this.InitListOf(dim).Add(construct);
      return;
    }

    // resolve the declared type first, so a lambda initializer can infer its
    // omitted parameter/result types from a delegate target (DIM f AS Cmp = FUNCTION(a, b) = ...)
    var declaredType = v.Type != null ? this.ResolveTypeName(v.Type) : null;
    // a type suffix declares the type exactly as AS does: DIM v# = 1.1 is a DOUBLE holding the
    // SINGLE literal, not a SINGLE inferred from the literal and merely spelled with '#'
    if (declaredType == null && v.Suffix != TypeSuffix.None)
      declaredType = this.TypeFromSuffixOrDefault(v.Name, v.Suffix);
    var valueType = this.BindWithExpected(v.Initializer!, declaredType as ProcPtrType, scope);
    // a lambda initializer with no declared type infers a full delegate type from the lifted proc's
    // signature (not a bare DWORD), so the variable is directly callable (x 15 / CALL x(15) / x(15))
    if (declaredType == null && v.Initializer is LambdaExpr dimLam && this._model.LambdaProcs.TryGetValue(dimLam, out var dimLifted))
      declaredType = new ProcPtrType([.. dimLifted.Parameters.Select(p => p.Type)], dimLifted.IsFunction ? dimLifted.ReturnType : null);
    declaredType ??= valueType;
    if (declaredType == null) {
      this.Error(v.Position, $"unknown type for variable {v.Name}");
      return;
    }

    this.DeclareInitializedVariable(dim, v, declaredType, scope);

    // lower the initializer to a real assignment (bound here, spliced after the DIM)
    var assign = new AssignStmt(v.Position, new NameExpr(v.Position, v.Name, v.Suffix), v.Initializer!);
    this.BindStatement(assign, scope);
    this.InitListOf(dim).Add(assign);
  }

  /// <summary>
  /// PB 3.6 object initializer: <c>DIM p [AS Udt] = NEW Udt { .f = v, ... }</c> declares
  /// <c>p</c> as the UDT and lowers to one <c>p.field = value</c> assignment per listed
  /// field (unlisted fields keep their zero-initialized value).
  /// </summary>
  /// <summary>
  /// The element type of an untyped <c>DIM a = { ... }</c>: each value is typed as the scalar
  /// <c>DIM x = value</c> would be (<c>1</c> is INTEGER, <c>100000</c> LONG, <c>1.5</c> SINGLE), and the
  /// array takes the widest of them by the rule arithmetic uses - so <c>{1, 2, 3}</c> is INTEGER,
  /// <c>{1, 100000}</c> LONG, <c>{1.5, 2.5}</c> SINGLE and <c>{1, 2.5}</c> DOUBLE (as <c>1 + 2.5</c> is). All-string values make a STRING array; strings mixed with numbers are an error.
  /// </summary>
  private PbType? InferArrayLiteralElement(VariableDecl v, IReadOnlyList<Expression> values) {
    PbType? element = null;
    foreach (var value in values) {
      var t = this._model.ExpressionTypes.GetValueOrDefault(value);
      if (t is null)
        continue;
      if (element == null) {
        element = t;
        continue;
      }
      if (element is StringType != t is StringType) {
        this.Error(v.Position, $"array literal for {v.Name} mixes strings and numbers: give it a type (DIM {v.Name}() AS <type> = {{...}})");
        return null;
      }
      if (element is ScalarType && t is ScalarType)
        element = Widest(element, t);
      else if (element != t) {
        this.Error(v.Position, $"cannot infer one element type for {v.Name}: give it a type (DIM {v.Name}() AS <type> = {{...}})");
        return null;
      }
    }
    if (element is null or ArrayType) {
      this.Error(v.Position, $"unknown element type for array {v.Name}");
      return null;
    }
    return element;
  }

  /// <summary>
  /// PB 3.6 array initializer: <c>DIM a(...) = { v, lo TO hi, ..arr }</c> (or <c>a()</c> to
  /// auto-size). Expands ranges and static-array spreads into a flat value list, declares
  /// the (static) array sized to the literal, and lowers to one element assignment each.
  /// </summary>
  private void BindArrayInitializer(DimStmt dim, VariableDecl v, ArrayLiteralExpr lit, Scope scope) {
    // with neither AS nor a suffix the element type is inferred from the values exactly as DIM x = 42
    // infers a scalar (INTEGER here, not the DEF-type default SINGLE): see InferArrayLiteralElement
    var inferElement = v.Type == null && v.Suffix == TypeSuffix.None;
    var element = v.Type != null ? this.ResolveTypeName(v.Type) : inferElement ? null : this.TypeFromSuffixOrDefault(v.Name, v.Suffix);
    if (!inferElement && element is null or ArrayType) {
      this.Error(v.Position, $"unknown element type for array {v.Name}");
      return;
    }

    var values = new List<Expression>();
    foreach (var el in lit.Elements)
      switch (el) {
        case ValueElement ve:
          this.BindExpression(ve.Value, scope);
          values.Add(ve.Value);
          break;
        case RangeElement re:
          if (this._folder.TryFold(re.Lo)?.Integer is not { } lo || this._folder.TryFold(re.Hi)?.Integer is not { } hi) {
            this.Error(re.Position, "array-literal range bounds must be compile-time constants");
            return;
          }
          for (var k = lo; lo <= hi ? k <= hi : k >= hi; k += lo <= hi ? 1 : -1) {
            var value = new IntegerLiteralExpr(re.Position, k, TypeSuffix.None);
            if (inferElement)
              this.BindExpression(value, scope);
            values.Add(value);
          }
          break;
        case SpreadElement se: {
          if (se.Source is not NameExpr src
              || this.LookupArrayVariable(src.Name, src.Suffix, scope) is not { Type: ArrayType { StaticBounds: [var dimBound] } }) {
            this.Error(se.Position, "spread (..arr) requires a 1-D static array");
            return;
          }
          // slice bounds: constant expressions, a from-end ^n (= UBOUND - n + 1), or omitted
          // (= the source's LBOUND/UBOUND) - so ..b(0 TO 2), ..b(TO ^5), ..c(^7 TO) all resolve
          // to a compile-time index window
          long? ResolveBound(Expression? bound, long fallback) {
            if (bound == null)
              return fallback;
            if (bound is FromEndExpr fe)
              return this._folder.TryFold(fe.Index)?.Integer is { } n ? dimBound.Item2 - n + 1 : null;
            return this._folder.TryFold(bound)?.Integer;
          }
          var sliceLo = ResolveBound(se.SliceLo, dimBound.Item1);
          var sliceHi = ResolveBound(se.SliceHi, dimBound.Item2);
          if (sliceLo is not { } lo2 || sliceHi is not { } hi2) {
            this.Error(se.Position, "slice bounds must be compile-time constants (a literal, %equate or ^n from-end)");
            return;
          }
          if (lo2 < dimBound.Item1 || hi2 > dimBound.Item2 || lo2 > hi2) {
            this.Error(se.Position, $"slice ({lo2} TO {hi2}) is outside {src.Name}({dimBound.Item1} TO {dimBound.Item2})");
            return;
          }
          for (var j = lo2; j <= hi2; ++j) {
            var read = new CallOrIndexExpr(se.Position, src.Name, src.Suffix, [new IntegerLiteralExpr(se.Position, j, TypeSuffix.None)]);
            this.BindExpression(read, scope);
            values.Add(read);
          }
          break;
        }
      }

    if (inferElement) {
      element = this.InferArrayLiteralElement(v, values);
      if (element == null)
        return;
    }

    // explicit DIM size (a(n)) or auto-size (a()) from the element count
    var lower = this.ArrayOptionBase(v);
    int upper;
    if (v.ArrayBounds is [var (lowerExpr, upperExpr)] && this._folder.TryFold(upperExpr)?.Integer is { } u) {
      if (lowerExpr != null && this._folder.TryFold(lowerExpr)?.Integer is { } l)
        lower = (int)l;
      upper = (int)u;
    } else {
      upper = lower + values.Count - 1;
    }

    var arrayType = new ArrayType(element!, [(lower, upper)], 1);
    var storage = scope.Proc == null ? VariableStorage.Global
      : dim.StorageOf(v) == StorageClass.Static || scope.Proc.IsStatic && dim.StorageOf(v) != StorageClass.Local ? VariableStorage.Static
      : VariableStorage.Local;
    var symbol = new VariableSymbol(v.Name, arrayType, storage);
    var key = VariableKey(v.Name, v.Suffix, isArray: true);
    if (scope.Proc != null)
      scope.Proc.Variables[key] = symbol;
    else
      this._model.ModuleVariables[key] = symbol;

    var list = this.InitListOf(dim);
    for (var k = 0; k < values.Count && lower + k <= upper; ++k) {
      var target = new CallOrIndexExpr(v.Position, v.Name, v.Suffix, [new IntegerLiteralExpr(v.Position, lower + k, TypeSuffix.None)]);
      var assign = new AssignStmt(v.Position, target, values[k]);
      this.BindStatement(assign, scope);
      list.Add(assign);
    }
  }

  private void BindNewInitializer(DimStmt dim, VariableDecl v, NewExpr nu, Scope scope) {
    // pb36 anonymous type: NEW { .field = value, ... } with no type name synthesizes a UDT from the
    // field names and their inferred value types; two literals with the same shape share the type.
    UdtType? udt;
    if (nu.TypeName.Length == 0) {
      var fields = new List<TypeField>();
      var mangle = new System.Text.StringBuilder("$anon");
      foreach (var (fieldName, value) in nu.Fields) {
        var valueType = this.BindExpression(value, scope);
        if (this.PbTypeToTypeName(valueType, nu.Position) is not { } tn) {
          this.Error(nu.Position, $"cannot infer a field type for .{fieldName} in an anonymous type");
          return;
        }
        fields.Add(new TypeField(nu.Position, fieldName, tn, null));
        mangle.Append('@').Append(fieldName).Append('_').Append(valueType is ScalarType sk ? sk.Kind.ToString() : valueType is UdtType uu ? uu.Name : "Str");
      }
      var anonName = mangle.ToString();
      if (!this._model.Udts.ContainsKey(anonName))
        this.DefineUdt(anonName, fields, isUnion: false, nu.Position);
      udt = this._model.Udts[anonName];
    } else if (!this._model.Udts.TryGetValue(nu.TypeName, out udt)) {
      this.Error(nu.Position, $"unknown type {nu.TypeName}");
      return;
    }
    var declaredType = v.Type != null ? this.ResolveTypeName(v.Type) ?? udt : udt;
    this.DeclareInitializedVariable(dim, v, declaredType, scope);

    var list = this.InitListOf(dim);
    foreach (var (field, value) in nu.Fields) {
      var target = new MemberExpr(v.Position, new NameExpr(v.Position, v.Name, v.Suffix), field, TypeSuffix.None);
      var assign = new AssignStmt(v.Position, target, value);
      this.BindStatement(assign, scope);
      list.Add(assign);
    }
  }

  /// <summary>Creates and registers a DIM-initialized variable in the right scope (with a redeclaration check).</summary>
  private VariableSymbol DeclareInitializedVariable(DimStmt dim, VariableDecl v, PbType type, Scope scope) {
    var key = VariableKey(v.Name, v.Suffix);
    var storage = scope.Proc == null ? VariableStorage.Global
      : dim.StorageOf(v) == StorageClass.Static || scope.Proc.IsStatic && dim.StorageOf(v) != StorageClass.Local ? VariableStorage.Static
      : VariableStorage.Local;
    var symbol = new VariableSymbol(v.Name, type, storage);
    if (scope.Proc != null) {
      if (scope.Proc.Variables.ContainsKey(key))
        this.Error(v.Position, $"variable {v.Name} already declared");
      scope.Proc.Variables[key] = symbol;
    } else {
      if (this._model.ModuleVariables.ContainsKey(key))
        this.Error(v.Position, $"variable {v.Name} already declared");
      this._model.ModuleVariables[key] = symbol;
    }
    return symbol;
  }

  private List<AssignStmt> InitListOf(DimStmt dim)
    => this._model.DimInitializers.TryGetValue(dim, out var list) ? list : this._model.DimInitializers[dim] = [];

  private void BindCallStatement(CallStmt c, Scope scope) {
    // pb36 first-class events: raising is just invoking - OnClick(42) / OnClick 42 / CALL OnClick(42)
    // all call every handler (there is no RAISE keyword)
    if (this._events.TryGetValue(c.Name, out var ev)) {
      this._model.DesugaredStatements[c] = this.BuildRaiseGroup(ev, c.Arguments, c.Position, scope);
      return;
    }

    // pb36 first-class delegates: a delegate-typed variable is invoked like a SUB - x 15 / CALL x(15)
    // / x(15). Routed through the typed pointer-call path (which loads the closure environment); a
    // FUNCTION delegate's result is discarded, like CALL of a FUNCTION.
    if (this.ResolveVariable(c.Name, TypeSuffix.None, scope, create: false) is { Type: ProcPtrType sig } ptrVar) {
      var invoke = new CallOrIndexExpr(c.Position, c.Name, TypeSuffix.None, c.Arguments);
      this._model.VariableBindings[invoke] = ptrVar;
      this._model.ProcPtrCalls[invoke] = sig;
      if (c.Arguments.Count != sig.ParameterTypes.Count)
        this.Error(c.Position, $"procedure pointer {c.Name} expects {sig.ParameterTypes.Count} argument(s), got {c.Arguments.Count}");
      foreach (var argument in c.Arguments)
        this.BindExpression(argument, scope);
      this._model.ProcPtrStatementCalls[c] = invoke;
      return;
    }

    // bind arguments first so their types can pick the overload (PB 3.6)
    foreach (var argument in c.Arguments)
      this.BindExpression(argument, scope);

    // PB 3.6 nested procedure call (scoped to the enclosing proc); captures appended later
    if (this.ResolveNestedCall(c.Name, scope, c, c.Arguments) is { } nested) {
      this._model.CallBindings[c] = nested;
      return;
    }

    // pb36 generic procedure: infer the type arguments and bind to the monomorphized instance
    if (this.ResolveGenericCall(c.Name, c.Arguments, c.Position, scope, c.TypeArguments) is { } instance) {
      this._model.CallBindings[c] = instance;
      return;
    }

    // PB allows CALL on a FUNCTION too - the result is discarded
    if (this.ResolveOverload(c.Name, c.Arguments) is { } proc) {
      this._model.CallBindings[c] = proc;
      this.RecordCodeOnlyLambdaArguments(proc, c.Arguments);
      this.NarrowArguments(proc, c.Arguments);
      if (c.Arguments.Any(a => a is NamedArgExpr))
        this.ReorderNamedArguments(c, proc, c.Arguments, c.Position);
      else if ((c.Arguments.Count < proc.RequiredParameters || c.Arguments.Count > proc.Parameters.Count) && !proc.Parameters.Any(p => Equals(p.Type, PbType.Any)))
        this.Error(c.Position, $"{(proc.IsFunction ? "FUNCTION" : "SUB")} {c.Name} expects {proc.Parameters.Count} argument(s), got {c.Arguments.Count}");
      return;
    }

    this.Error(c.Position, $"unknown SUB {c.Name}");
  }

  /// <summary>
  /// PB 3.6 inline lambda: lifts <c>FUNCTION(params) [AS T] = expr</c> (or the statement-bodied
  /// <c>SUB(params) statement</c>) to an anonymous top-level procedure, records the mapping, and types
  /// the expression as a code pointer. The lifted body is bound later; a reference to an outer local
  /// becomes a capture reached through the closure environment (by reference for a stack closure, a
  /// by-value heap snapshot for an escaping one).
  /// </summary>
  private PbType BindLambda(LambdaExpr lambda, Scope scope) {
    if (this._model.LambdaProcs.ContainsKey(lambda)) // already lifted (a DIM-initializer lambda is re-bound by its lowered assignment): no-op
      return PbType.Dword;

    // PB 3.6: when bound against a delegate (DIM/assignment target), a lambda infers
    // its omitted result and parameter types - and BYVAL - from that signature.
    // A statement-bodied SUB lambda (SUB(params) statement) lifts to an anonymous SUB instead.
    var expected = this._expectedSignature;
    var isSubLambda = lambda.StatementBody != null;
    var lifted = new ProcedureSymbol($"$lambda${++this._lambdaCounter}", isFunction: !isSubLambda) {
      IsNested = true, // skipped by the main body loop; bound in the lambda phase
      Position = lambda.Position,
      Body = isSubLambda
        ? [lambda.StatementBody!]
        : [new AssignStmt(lambda.Position, new NameExpr(lambda.Position, "FUNCTION", TypeSuffix.None), lambda.Body)],
      ReturnType = isSubLambda ? null
        : lambda.ReturnType != null ? this.ResolveTypeName(lambda.ReturnType) ?? PbType.Long : expected?.ReturnType ?? PbType.Long,
    };
    for (var i = 0; i < lambda.Parameters.Count; ++i) {
      var p = lambda.Parameters[i];
      if (expected != null && i < expected.ParameterTypes.Count && p.Type == null && p.Suffix == TypeSuffix.None) { // untyped param: infer the delegate's type, passed BYVAL
        lifted.Parameters.Add(new(p.Name, expected.ParameterTypes[i], VariableStorage.Parameter) { ByVal = true });
      } else {
        var bound = this.BindParameter(p);
        bound.ByVal = bound.Type is ScalarType;   // lambda parameters are BYVAL by default (a delegate's params are values; pb36-only, no legacy BYREF expectation)
        lifted.Parameters.Add(bound);
      }
    }
    this._model.LambdaProcs[lambda] = lifted;
    this._pendingLambdas.Add((lifted, scope.Proc, lambda.Position)); // added to ProcedureList + bound in BindLambdaBodies
    return PbType.Dword; // the lambda value is a (far) code pointer
  }

  /// <summary>Lambdas stored where only a code pointer fits (a DWORD, a DWORD parameter, an EVENT's handler list), with that place.</summary>
  private readonly List<(LambdaExpr Lambda, string Place)> _codeOnlyLambdas = [];

  /// <summary>
  /// A capturing lambda keeps its captured variables in the environment half of its 8-byte delegate
  /// value. A DWORD has room for the code half only, so storing one there used to drop the
  /// environment silently and leave the lambda reading garbage. Captures are known once the lambda
  /// bodies are bound, so the check runs then.
  /// </summary>
  private void CheckCodeOnlyLambdas() {
    foreach (var (lambda, place) in this._codeOnlyLambdas)
      if (this._model.LambdaProcs.TryGetValue(lambda, out var lifted) && lifted.Captures.Count > 0)
        this.Error(lambda.Position, $"a capturing lambda cannot be stored in {place}: it would lose its captured variables - store it in a delegate (AS FUNCTION(...) AS T / AS SUB(...))");
  }

  /// <summary>Records each lambda argument whose parameter is not a delegate (see <see cref="CheckCodeOnlyLambdas"/>).</summary>
  private void RecordCodeOnlyLambdaArguments(ProcedureSymbol proc, IReadOnlyList<Expression> arguments) {
    for (var k = 0; k < arguments.Count && k < proc.Parameters.Count; ++k)
      if (arguments[k] is LambdaExpr lambda && proc.Parameters[k].Type is not ProcPtrType)
        this._codeOnlyLambdas.Add((lambda, $"the {TypeDisplayName(proc.Parameters[k].Type)} parameter {proc.Parameters[k].Name} of {proc.Name}"));
  }

  /// <summary>
  /// Binds each lifted lambda body in its own scope. References to the enclosing
  /// proc's stack locals are captured into the closure environment (stage 1: a
  /// stack closure whose env is the enclosing frame, reached through the env pointer
  /// carried in the fat closure value). Adds the lifted procs to the emission list.
  /// </summary>
  private void BindLambdaBodies() {
    foreach (var (lifted, enclosing, _) in this._pendingLambdas) {
      this._model.ProcedureList.Add(lifted);
      this._model.LambdaEnclosing[lifted] = enclosing;   // whose locals its captures name
      var scope = new Scope(lifted, captureFrom: enclosing, capturesByEnv: true);
      foreach (var p in lifted.Parameters)
        lifted.Variables[VariableKey(p.Name, TypeSuffix.None, p.Type is ArrayType)] = p;
      if (lifted.IsFunction)   // a SUB lambda has no result variable
        lifted.Variables.TryAdd(lifted.Name, new(lifted.Name, lifted.ReturnType!, VariableStorage.Local));
      this.CollectLabels(lifted.Body!, scope);
      foreach (var statement in lifted.Body!)
        this.BindStatement(statement, scope);
      this.CheckLabelRefs(scope);
      if (lifted.ClosureEnvPtr is { } envPtr) // a capturing lambda saves the far env pointer in this hidden local at entry
        lifted.Variables[VariableKey(envPtr.Name, TypeSuffix.None, isArray: false)] = envPtr;
    }

    // Escape analysis (stage 2): a capturing lambda whose value can outlive the
    // enclosing frame needs a HEAP environment instead of the stack env. Computed
    // here, once captures are known, so codegen can lay out the heap env record.
    foreach (var (lambda, lifted) in this._model.LambdaProcs)
      if (lifted.Captures.Count > 0 && this.LambdaEscapes(lambda, lifted))
        this.MarkClosureEscaping(lifted);
  }

  /// <summary>
  /// PB 3.6 escaping-closure layout: lay out a by-value heap env record over the
  /// captured locals (each capture's Offset becomes its byte slot in the record) so
  /// the lambda reads them through the env far pointer at those slot offsets.
  /// </summary>
  private void MarkClosureEscaping(ProcedureSymbol lifted) {
    lifted.IsEscapingClosure = true;
    var offset = 0;
    foreach (var captured in lifted.Captures) {
      // the env-record slot offset is parked on the corresponding Captured symbol;
      // codegen rewrites EmitCapturedPlace to read at this offset for heap closures
      foreach (var sym in lifted.Variables.Values)
        if (sym.Storage == VariableStorage.Captured && ReferenceEquals(lifted.Captures[sym.Offset], captured))
          sym.EnvSlotOffset = offset;
      offset += Math.Max(2, (captured.Type.Size + 1) & ~1);
    }
    lifted.ClosureEnvSize = offset;
  }

  /// <summary>
  /// Conservative escape detection for a capturing lambda: it escapes when its
  /// closure value can outlive the enclosing frame - assigned (directly, or through a
  /// local that itself escapes) to the enclosing FUNCTION's result or to a
  /// SHARED/GLOBAL/STATIC variable. Passing a closure to another procedure as an
  /// argument does NOT escape (the env travels with the live frame - the stage-1
  /// stack closure already handles that). When no defining assignment is found, treat
  /// it as escaping (the safe over-approximation).
  /// </summary>
  private bool LambdaEscapes(Expression lambda, ProcedureSymbol lifted) {
    var enclosing = this._pendingLambdas.First(p => ReferenceEquals(p.Lifted, lifted)).Enclosing;
    var body = enclosing?.Body ?? this._model.MainBody;

    // find the assignment that defines the closure value
    AssignStmt? defining = null;
    foreach (var assign in AssignmentsIn(body))
      if (ReferenceEquals(assign.Value, lambda)) {
        defining = assign;
        break;
      }
    if (defining == null)
      return true; // cannot prove it stays local

    if (this.TargetEscapes(defining.Target, enclosing))
      return true;

    // one level of local indirection: a local holding the closure that is itself
    // copied into an escaping location
    if (defining.Target is NameExpr holderName
        && this._model.VariableBindings.TryGetValue(holderName, out var holder)
        && holder.Storage == VariableStorage.Local)
      foreach (var assign in AssignmentsIn(body))
        if (assign.Value is NameExpr src
            && this._model.VariableBindings.TryGetValue(src, out var srcSym)
            && ReferenceEquals(srcSym, holder)
            && this.TargetEscapes(assign.Target, enclosing))
          return true;

    return false;
  }

  /// <summary>True when storing into <paramref name="target"/> lets a value outlive the enclosing frame (FUNCTION result, or a SHARED/GLOBAL/STATIC location).</summary>
  private bool TargetEscapes(Expression target, ProcedureSymbol? enclosing) {
    if (target is not NameExpr name)
      return true; // member/index target: be conservative
    if (enclosing is { IsFunction: true } && name.Name.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase))
      return true;
    if (this._model.VariableBindings.TryGetValue(name, out var symbol)) {
      if (enclosing is { IsFunction: true } && symbol.Name.Equals(enclosing.Name, StringComparison.OrdinalIgnoreCase))
        return true; // assigning the result by its function name
      return symbol.Storage is VariableStorage.Global or VariableStorage.Static;
    }
    return false;
  }

  /// <summary>Yields every AssignStmt in a body, recursing through nested statement blocks.</summary>
  private static IEnumerable<AssignStmt> AssignmentsIn(IEnumerable<Statement> body) {
    foreach (var statement in body) {
      if (statement is AssignStmt a)
        yield return a;
      foreach (var block in StatementBlocksOf(statement))
        foreach (var nested in AssignmentsIn(block))
          yield return nested;
    }
  }

  /// <summary>Child statement blocks of a control-flow statement (mirrors codegen's ChildStatementBlocks for escape scanning).</summary>
  private static IEnumerable<IReadOnlyList<Statement>> StatementBlocksOf(Statement s) {
    switch (s) {
      case IfStmt i:
        yield return i.Then;
        foreach (var (_, arm) in i.ElseIfs)
          yield return arm;
        if (i.Else != null)
          yield return i.Else;
        break;
      case SelectStmt sel:
        foreach (var arm in sel.Arms)
          yield return arm.Body;
        break;
      case ForStmt f:
        yield return f.Body;
        break;
      case DoLoopStmt d:
        yield return d.Body;
        break;
      case ForEachStmt fe:
        yield return fe.Body;
        break;
      case ArenaStmt a:
        yield return a.Body;
        break;
      case TryStmt t:
        yield return t.Body;
        if (t.Catch != null)
          yield return t.Catch;
        if (t.Finally != null)
          yield return t.Finally;
        break;
    }
  }

  /// <summary>Resolves a call to a nested procedure of the enclosing proc (PB 3.6), recording the site so captures can be appended once known; null when there is no such nested proc.</summary>
  private ProcedureSymbol? ResolveNestedCall(string name, Scope scope, object callKey, IReadOnlyList<Expression> args) {
    if (scope.Proc == null || !this._nestedProcs.TryGetValue(scope.Proc, out var map) || !map.TryGetValue(name, out var lifted))
      return null;
    if (!this._nestedCallSites.TryGetValue(lifted, out var sites))
      this._nestedCallSites[lifted] = sites = [];
    sites.Add((callKey, args));
    return lifted;
  }

  /// <summary>
  /// PB 3.6 named arguments: reorders a call's arguments into positional order, placing
  /// each <c>name := value</c> by parameter name and filling omitted parameters with
  /// their defaults; records the result for codegen/IPCP. Errors on an unknown name,
  /// a duplicate, a positional argument after a named one, or a missing argument.
  /// </summary>
  private void ReorderNamedArguments(object callKey, ProcedureSymbol proc, IReadOnlyList<Expression> args, SourcePosition position) {
    var slots = new Expression?[proc.Parameters.Count];
    var seenNamed = false;
    for (var i = 0; i < args.Count; ++i) {
      if (args[i] is NamedArgExpr named) {
        seenNamed = true;
        var pi = ParamIndex(proc, named.Name);
        if (pi < 0) {
          this.Error(named.Position, $"{proc.Name} has no parameter named {named.Name}");
          return;
        }
        if (slots[pi] != null) {
          this.Error(named.Position, $"argument {named.Name} specified more than once");
          return;
        }
        slots[pi] = named.Value;
      } else if (seenNamed) {
        this.Error(args[i].Position, "a positional argument cannot follow a named argument");
        return;
      } else if (i < slots.Length) {
        slots[i] = args[i];
      } else {
        this.Error(args[i].Position, $"too many arguments to {proc.Name}");
        return;
      }
    }

    var positional = new List<Expression>(proc.Parameters.Count);
    for (var i = 0; i < proc.Parameters.Count; ++i) {
      if (slots[i] is { } provided)
        positional.Add(provided);
      else if (proc.Parameters[i].DefaultValue is { } d)
        positional.Add(d);
      else {
        this.Error(position, $"missing argument for parameter {proc.Parameters[i].Name} of {proc.Name}");
        return;
      }
    }
    this._model.ReorderedArguments[callKey] = positional;
  }

  private static int ParamIndex(ProcedureSymbol proc, string name) {
    for (var i = 0; i < proc.Parameters.Count; ++i)
      if (proc.Parameters[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        return i;
    return -1;
  }

  private void CheckAssignable(PbType target, PbType value, SourcePosition position) {
    if (this.IsOutcomeType(target) != this.IsOutcomeType(value)) {
      this.Error(position, "type mismatch: Outcome requires explicit construction or propagation");
      return;
    }
    var targetIsString = target is StringType or FixedStringType or FlexType or AsciizType;
    var valueIsString = value is StringType or FixedStringType or FlexType or AsciizType;
    if (targetIsString != valueIsString)
      this.Error(position, "type mismatch: cannot mix string and numeric");
    else if (target is UdtType tu && value is UdtType vu && !tu.Name.Equals(vu.Name, StringComparison.OrdinalIgnoreCase))
      this.Error(position, $"type mismatch: {vu.Name} cannot be assigned to {tu.Name}");
  }

  /// <summary>PB 3.6: a lambda bound to a typed procedure pointer must match its arity, parameter types and result type, and pass each parameter BYVAL (delegates pass by value over the far call).</summary>
  private void CheckProcPtrCompatible(ProcPtrType sig, ProcedureSymbol lambda, SourcePosition position) {
    if (lambda.Parameters.Count != sig.ParameterTypes.Count) {
      this.Error(position, $"lambda has {lambda.Parameters.Count} parameter(s) but the procedure pointer expects {sig.ParameterTypes.Count}");
      return;
    }
    for (var i = 0; i < sig.ParameterTypes.Count; ++i)
      if (!lambda.Parameters[i].ByVal)
        this.Error(position, $"procedure-pointer parameter {i + 1} must be declared BYVAL");
      else if (!Equals(lambda.Parameters[i].Type, sig.ParameterTypes[i]))
        this.Error(position, $"procedure-pointer parameter {i + 1} type does not match the pointer's signature");
    if (sig.ReturnType != null && lambda.IsFunction && !Equals(lambda.ReturnType, sig.ReturnType))
      this.Error(position, "lambda result type does not match the procedure pointer's return type");
  }

  #endregion

  #region expression binding

  private PbType BindExpression(Expression expression, Scope scope) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => this.BindExpression(expression, scope));
    var type = this.BindExpressionCore(expression, scope);
    this._model.ExpressionTypes[expression] = type;
    return type;
  }

  /// <summary>Binds <paramref name="expression"/> with a contextual delegate type in scope, so a lambda value can infer its omitted parameter/result types from it (PB 3.6).</summary>
  private PbType BindWithExpected(Expression expression, ProcPtrType? expected, Scope scope) {
    var previous = this._expectedSignature;
    this._expectedSignature = expected;
    try {
      return this.BindExpression(expression, scope);
    } finally {
      this._expectedSignature = previous;
    }
  }

  /// <summary>Whether <paramref name="name"/> spells <c>ERR</c>, the error code a program may also set.</summary>
  private static bool IsErrorCode(NameExpr name)
    => name.Suffix == TypeSuffix.None && name.Name.Equals("ERR", StringComparison.OrdinalIgnoreCase);

  private PbType BindAssignTarget(Expression target, Scope scope) {
    // plain name targets always bind as variables - never as parameterless
    // function calls (Foo& = 0 inside FUNCTION Foo??? creates a LONG variable)
    if (target is NameExpr n) {
      var symbol = this.ResolveVariable(n.Name, n.Suffix, scope, create: true, n.Position)!;
      this._model.VariableBindings[n] = symbol;
      var type = symbol.Type is ArrayType arr ? arr : symbol.Type;
      this._model.ExpressionTypes[n] = type;
      return type;
    }

    // IndexExpr targets an array-field element through a receiver (THIS.Items(i) = v); codegen's
    // EmitPlace addresses it. A method-call IndexExpr (o.M(args)) is not a real lvalue, but that is
    // caught downstream (no addressable place) rather than here.
    if (target is not (CallOrIndexExpr or MemberExpr or PtrDerefExpr or IndexExpr)) {
      this.Error(target.Position, "expression is not assignable");
      return PbType.Integer;
    }
    return this.BindExpression(target, scope);
  }

  /// <summary>
  /// pb36 spells a function result one way, <c>FUNCTION = ...</c> / <c>FUNCTION.field = ...</c>. An
  /// assignment to an undeclared RESULT inside a FUNCTION would create an implicit local and leave the
  /// result 0: inside a TYPE member (pb36-only code, where RESULT once named an OPERATOR's result)
  /// that is an error; in an ordinary FUNCTION, which pb35 accepts as is, it is a warning.
  /// </summary>
  private void CheckRemovedResultKeyword(Expression target, Scope scope) {
    var name = target switch {
      NameExpr n => n,
      MemberExpr { Target: NameExpr m } => m,
      _ => null,
    };
    if (name is not { Name: var text } || !text.Equals("RESULT", StringComparison.OrdinalIgnoreCase)
        || scope.Proc is not { IsFunction: true } proc
        || !DialectFacts.IsAvailable(LanguageFeature.TypeMethods, this._dialect)
        || this.LookupVariable(VariableKey(name.Name, name.Suffix), scope) != null)
      return;
    if (proc.Name.Contains('.'))
      this.Error(name.Position, "RESULT was removed in pb36: assign the result with FUNCTION = ... (or FUNCTION.field = ...)");
    else
      this.Warn(name.Position, $"RESULT is an implicit local here, not the result of {proc.Name}: write FUNCTION = ... to return a value");
  }

  private int _outcomeCounter;

  private PbType BindOutcomePropagation(OutcomePropagationExpr propagation, Scope scope) {
    if (this._model.OutcomePropagations.TryGetValue(propagation, out var existing))
      return this._model.TypeOf(existing.Value);
    var pos = propagation.Position;
    if (scope.Proc is not { IsFunction: true, HasSretParam: true } proc || !this.IsOutcomeType(proc.ReturnType))
      return this.ErrorType(pos, "Outcome propagation requires an Outcome-returning FUNCTION");

    // A struct-returning call needs a destination buffer, just like tuple destructuring.
    // Resolve the visible arguments before adding that buffer.
    ProcedureSymbol? called = null;
    if (propagation.Operand is CallOrIndexExpr call && this.LookupArrayVariable(call.Name, call.Suffix, scope) is null) {
      foreach (var argument in call.Arguments)
        this.BindExpression(argument, scope);
      called = this._genericProcs.ContainsKey(call.Name)
        ? this.ResolveGenericCall(call.Name, call.Arguments, pos, scope, call.TypeArguments)
        : this.ResolveOverload(call.Name, call.Arguments);
    }
    var operandType = called is { HasSretParam: true } ? called.ReturnType
      : this.BindExpression(propagation.Operand, scope);
    if (operandType is not UdtType outcome || !this.IsOutcomeType(outcome))
      return this.ErrorType(pos, "the operand of '?' must be an Outcome");

    var temp = this.DeclareHidden(scope, pos, "outcome" + ++this._outcomeCounter, outcome);
    Statement materialize = called is { HasSretParam: true } && propagation.Operand is CallOrIndexExpr sourceCall
      ? new CallStmt(pos, sourceCall.Name, [.. sourceCall.Arguments, temp], UsedCallKeyword: false, sourceCall.TypeArguments)
      : new AssignStmt(pos, temp, propagation.Operand);
    this.BindStatement(materialize, scope);
    if (propagation.Operand is CallOrIndexExpr operandCall && called is { HasSretParam: true }) {
      this._model.CallBindings[operandCall] = called;
      this._model.ExpressionTypes[operandCall] = outcome;
    }

    var error = new MemberExpr(pos, temp, "ErrorCode", TypeSuffix.None);
    var result = new NameExpr(pos, proc.Name, TypeSuffix.None);
    var resultError = new MemberExpr(pos, result, "ErrorCode", TypeSuffix.None);
    var setError = new AssignStmt(pos, resultError, error);
    this.BindStatement(setError, scope);
    var value = new MemberExpr(pos, temp, "Value", TypeSuffix.None);
    var payload = this.BindExpression(value, scope);
    this._model.OutcomePropagations[propagation] = (materialize, error, setError, value);
    return payload;
  }

  private PbType BindExpressionCore(Expression expression, Scope scope) {
    switch (expression) {
      // A decimal literal past QUAD that a QWORD holds is a QWORD, the way one inside the QUAD range
      // is a QUAD: 18446744073709551615 passed to a BYVAL QWORD is that QWORD, not a 128-bit value.
      case WideIntegerLiteralExpr { Value.Sign: >= 0 } wide when wide.Value <= ulong.MaxValue:
        return PbType.QWord;
      case WideIntegerLiteralExpr wide:
        return new WideIntType(wide.Bits / 8, wide.Signed);
      case IntegerLiteralExpr i:
        return i.Suffix switch {
          TypeSuffix.Byte => PbType.Byte,
          TypeSuffix.Word => PbType.Word,
          TypeSuffix.Dword => PbType.Dword,
          TypeSuffix.Integer => PbType.Integer,
          TypeSuffix.Long => PbType.Long,
          TypeSuffix.Quad => PbType.Quad,
          TypeSuffix.Fix => PbType.Fix,
          TypeSuffix.Bcd => PbType.Bcd,
          _ => i.Value switch {
            >= short.MinValue and <= short.MaxValue => PbType.Integer,
            >= int.MinValue and <= int.MaxValue => PbType.Long,
            _ => this._dialect.IsTurboBasic() ? PbType.Double : PbType.Quad,
          },
        };

      case FloatLiteralExpr f:
        return f.Suffix switch {
          TypeSuffix.Single => PbType.Single,
          TypeSuffix.Double => PbType.Double,
          TypeSuffix.Ext => PbType.Ext,
          TypeSuffix.Fix => PbType.Fix,
          TypeSuffix.Bcd => PbType.Bcd,
          // the parser infers SINGLE/DOUBLE for bare literals from the source
          // digit count and exponent marker (InferFloatSuffix)
          _ => PbType.Single,
        };

      case StringLiteralExpr:
        return PbType.String;

      case NamedConstantExpr c: {
        if (!this._model.Equates.TryGetValue(c.Name, out var value)) {
          this.Error(c.Position, $"undefined equate %{c.Name}");
          return PbType.Integer;
        }
        // a constant past QUAD reads as the wide literal of its value, typed the way the lexer types one
        if (value.Wide is { } wideValue)
          return this.BindWideConstant(c, wideValue, scope);
        return value.Text != null ? PbType.String
          : value.Integer is >= short.MinValue and <= short.MaxValue ? PbType.Integer
          : value.Integer is >= int.MinValue and <= int.MaxValue ? PbType.Long
          : value.Integer != null ? PbType.Quad
          : PbType.Ext;
      }

      case NameExpr n: {
        // pb36 generator: inside MoveNext, a captured generator parameter reads as THIS.$param
        if (scope.Proc?.GeneratorCaptures is { } captures && captures.TryGetValue(n.Name, out var capRead)) {
          var capAccess = ThisField(n.Position, capRead);
          var capType = this.BindExpression(capAccess, scope);
          this._model.Desugared[n] = capAccess;
          return capType;
        }
        if (this.IsFieldWithoutBacking(n, scope))
          return PbType.Integer;
        // pb36 property accessor: FIELD reads the compiler-generated backing field (THIS.$Prop)
        if (n.Suffix == TypeSuffix.None && scope.Proc?.BackingField is { } backingRead && n.Name.Equals("FIELD", StringComparison.OrdinalIgnoreCase)) {
          var access = ThisField(n.Position, backingRead);
          var fieldType = this.BindExpression(access, scope);
          this._model.Desugared[n] = access;
          return fieldType;
        }

        var symbol = this.ResolveVariable(n.Name, n.Suffix, scope, create: false, n.Position);

        // a bare name with no matching variable may be a PB 3.6 ENUM member (its own
        // namespace - a real variable of the same name wins, hence the symbol check first)
        if (symbol == null && n.Suffix == TypeSuffix.None && this._model.EnumMembers.TryGetValue(n.Name, out var enumValue)) {
          this._model.ResolvedConstants[n] = enumValue;
          return this._model.EnumMemberTypes.GetValueOrDefault(n.Name, PbType.Integer);
        }

        // a bare name may be a parameterless FUNCTION call (PB allows omitting "()")
        if (symbol == null && this._model.Procedures.TryGetValue(n.Name, out var fn) && fn.IsFunction) {
          this._model.CallBindings[n] = fn;
          return fn.ReturnType ?? PbType.Integer;
        }

        // ... or a parameterless intrinsic (FREEFILE, TIMER, ERR, INKEY$, ...)
        if (symbol == null) {
          var intrinsicName = n.Suffix == TypeSuffix.String ? n.Name + "$" : n.Name;
          if ((Intrinsics.TryGet(intrinsicName, out var intrinsic) || Intrinsics.TryGet(n.Name, out intrinsic)) && intrinsic.MinArgs == 0
              && this.IsIntrinsicHere(intrinsic, n.Name)) {
            this._model.IntrinsicBindings[n] = intrinsic;
            if (DialectFacts.IntrinsicGate(intrinsic.Name) is { } gate)
              this.Require(gate, n.Position);
            // POS, FRE and LPOS are reserved words there all the same: a bare one is no variable
            if (this._dialect.IntrinsicArity(intrinsic.Name, intrinsic.MinArgs, intrinsic.MaxArgs).Min > 0)
              this.Error(n.Position, $"{intrinsic.Name} needs its argument in {this._dialect.DisplayName()}");
            return this.ReturnTypeOf(intrinsic, null);
          }
        }

        symbol ??= this.ResolveVariable(n.Name, n.Suffix, scope, create: true, n.Position);
        this._model.VariableBindings[n] = symbol!;
        return symbol!.Type is ArrayType arr ? arr : symbol.Type;
      }

      case FileNumberExpr fn:
        this.BindExpression(fn.Number, scope);
        return PbType.Integer;

      case MemberExpr m: {
        // QB-style dotted variable names: when the chain root is not a UDT-typed
        // variable, the whole dotted chain is one flat variable name (Max.X)
        if (this.StringNullablePart(m, scope) is { } part) {
          var partType = this.BindExpression(part, scope);
          this._model.Desugared[m] = part;
          return partType;
        }
        if (m.PatternUnionName == null && this.TryBindDottedVariable(m, scope) is { } flatType)
          return flatType;

        var targetType = this.BindExpression(m.Target, scope);
        if (m.PatternUnionName is { } unionName &&
            (targetType is not UdtType carrier || !string.Equals(carrier.Name, unionName, StringComparison.OrdinalIgnoreCase))) {
          this.Error(m.Position, $"union-pattern SELECT CASE requires a subject of type {unionName}");
          return PbType.Integer;
        }
        if (targetType is not UdtType udt) {
          this.Error(m.Position, "member access on non-TYPE value");
          return PbType.Integer;
        }
        // pb36 bit-field read: o.bf -> (o.$storage >>> offset) AND ((1 << width) - 1), minimized: no
        // shift at offset 0, and no mask when the field reaches the container's top bit (the logical
        // shift of the unsigned container already discarded everything below).
        if (this.BitFieldOf(udt, m.Member) is { } bf) {
          Expression read = new MemberExpr(m.Position, m.Target, bf.Storage, TypeSuffix.None);
          if (bf.Offset > 0)
            read = new BinaryExpr(m.Position, BinaryOp.ShiftRightLogical, read, new IntegerLiteralExpr(m.Position, bf.Offset, TypeSuffix.None));
          if (bf.Offset + bf.Width < bf.ContainerBits)   // mask only when bits remain above the field
            read = new BinaryExpr(m.Position, BinaryOp.And, read, BitFieldLiteral(m.Position, LowBits(bf.Width), bf.ContainerBits));
          var bfType = this.BindExpression(read, scope);
          this._model.Desugared[m] = read;
          return bfType;
        }
        var field = udt.FindField(m.Member);
        if (field != null)
          return field.Type;
        // pb36: o.Prop with no such field but a PROPERTY GET -> Type.get_Prop(o)
        var getter = MemberProcName(udt.Name, new TypeMember(m.Position, TypeMemberKind.PropertyGet, m.Member, m.Suffix, [], null, []));
        // ... or a parameterless method called without parens (o.MoveNext) -> Type.MoveNext(o)
        var member = this.HasMemberProc(getter) ? getter : this.HasMemberProc($"{udt.Name}.{m.Member}") ? $"{udt.Name}.{m.Member}" : null;
        if (member != null) {
          var call = new CallOrIndexExpr(m.Position, member, TypeSuffix.None, [m.Target]);
          var type = this.BindExpression(call, scope);
          this._model.Desugared[m] = call;
          return type;
        }
        this.Error(m.Position, $"TYPE {udt.Name} has no field {m.Member}");
        return PbType.Integer;
      }

      case AnyMatchExpr any: {
        var inner = this.BindExpression(any.Value, scope);
        if (inner is not (StringType or FixedStringType or FlexType or AsciizType))
          this.Error(any.Position, "ANY needs a string match set");
        return PbType.String;
      }

      case IndexExpr ix: {
        // pb36: o.Method(args) parses as IndexExpr(MemberExpr(o,Method), args); when the
        // member is a lifted method (not an array field) it desugars to Type.Method(o, args)
        if (ix.Target is MemberExpr method && this.TryBindMemberCall(ix, method, ix.Arguments, scope) is { } methodType)
          return methodType;
        // indexing a member-access result: a UDT array field selects one element
        // of the field's element type, so the target's bound type carries through
        var targetType = this.BindExpression(ix.Target, scope);
        foreach (var index in ix.Arguments)
          this.BindExpression(index, scope);
        return targetType is ArrayType arr ? arr.Element : targetType;
      }

      case PtrDerefExpr deref: {
        var pointerType = this.BindExpression(deref.Pointer, scope);
        if (deref.Index != null)
          this.BindExpression(deref.Index, scope);
        if (pointerType is not PointerType ptr) {
          this.Error(deref.Position, "'@' dereference needs a variable declared AS ... PTR");
          return PbType.Integer;
        }
        return ptr.Target;
      }

      case ByValArgExpr byVal:
        return this.BindExpression(byVal.Value, scope);

      // a parenthesized variable argument is its value: lowered as the inner expression, it reaches a
      // BYREF parameter through the temporary-copy path instead of as the variable's own address
      case ParenArgExpr paren:
        this._model.Desugared[paren] = paren.Value;
        return this.BindExpression(paren.Value, scope);

      case UnaryExpr u: {
        var operand = NumericValueType(this.BindExpression(u.Operand, scope));
        // -9223372036854775808 is QUAD's own minimum, although its magnitude alone needs a wide literal
        if (u is { Op: UnaryOp.Negate, Operand: WideIntegerLiteralExpr { Value: var magnitude } } && magnitude == QuadMinMagnitude)
          return this.BindQuadMinimum(u, scope);
        // a wide integer negates and inverts at its own width
        if (operand is WideIntType wideOperand)
          return wideOperand;
        if (operand is PointerType)
          operand = PbType.Dword;   // as in a binary expression: the raw 32-bit value
        if (operand is not ScalarType)
          this.Error(u.Position, "unary operator needs a numeric operand");
        if (u.Op == UnaryOp.Not)
          return IntegralOf(operand);
        // pb36 negates an integer exactly: -n% is a LONG, -n& a QUAD, -1 an INTEGER (a suffixed literal
        // keeps its suffix's type while the negated value fits it: -1& is a LONG)
        if (u.Op == UnaryOp.Negate && this.IsExactIntegerArithmetic && operand is ScalarType { IsFloat: false } negated) {
          if (u.Operand is IntegerLiteralExpr literal) {
            var value = -(Int128)literal.Value;
            return literal.Suffix != TypeSuffix.None && Holds(negated, value) ? negated : IntegerTypeHolding(value, value);
          }
          if (negated.ByteSize <= 4) {
            var (low, high) = this.IntegerRange(u.Operand, negated);
            return this.RecordRange(u, -high, -low);
          }
        }
        // PB computes integral negation in floating point too: with N% = -32768,
        // PRINT -N% shows 32768 (oracle-verified); TB and QB wrap in 16 bits
        if (u.Op == UnaryOp.Negate && this._dialect.IsPbAtLeast(Dialect.Pb20) && !this._checkedArithmetic
            && operand is ScalarType { IsFloat: false, ByteSize: <= 4 })
          return operand.Size <= 2 && u.Operand is not IntegerLiteralExpr { Value: < short.MinValue or > short.MaxValue }
            ? PbType.Single
            : PbType.Double;
        return operand;
      }

      case TupleExpr tup:
        // a tuple literal is only meaningful as an assignment / destructuring right-hand side, which the
        // statement binder handles before reaching here; anywhere else has no place to store it
        foreach (var element in tup.Elements)
          this.BindExpression(element, scope);
        return this.ErrorType(tup.Position, "a tuple literal '(...)' is only valid as the right-hand side of an assignment (t = (a, b)) or a destructuring (a, b = (...))");

      case BinaryExpr b:
        return this.BindBinary(b, scope);

      case IfExpr ternary:
        return this.BindTernaryIf(ternary, scope);

      case NothingExpr nothing:
        // NOTHING is consumed by the AssignStmt binder when the target is nullable; anywhere else it has no type
        return this.ErrorType(nothing.Position, "NOTHING is only valid assigned to a nullable (T?) variable");

      case OutcomePropagationExpr propagation:
        return this.BindOutcomePropagation(propagation, scope);

      case CoalesceExpr coalesce: {
        // pb36 null-coalescing: v ?? d  ->  IF(v.HasValue, v.Value, d). A null-conditional access on the
        // left (a?.m ?? d) is desugared together so the ?? default is the short-circuit fallback.
        if (coalesce.Value is NullConditionalExpr ncLeft) {
          var form = this.DesugarNullConditional(ncLeft, coalesce.Fallback, scope);
          var t = this.BindExpression(form, scope);
          this._model.Desugared[coalesce] = form;
          return t;
        }
        var valueType = this.BindExpression(coalesce.Value, scope);
        if (!this.IsNullableType(valueType))
          return this.ErrorType(coalesce.Position, "the left operand of '??' must be a nullable (T?) value");
        var ternaryForm = new IfExpr(coalesce.Position,
          new MemberExpr(coalesce.Position, coalesce.Value, "HasValue", TypeSuffix.None),
          new MemberExpr(coalesce.Position, coalesce.Value, "Value", TypeSuffix.None),
          coalesce.Fallback);
        var coalesceType = this.BindExpression(ternaryForm, scope);
        this._model.Desugared[coalesce] = ternaryForm;
        return coalesceType;
      }

      case NullConditionalExpr nc: {
        // pb36 null-conditional access standalone (no '??'): a?.m -> IF(a.HasValue, a.Value.m, 0).
        // The zero fallback matches the accessed member's type (numeric 0 or "").
        var probe = this.DesugarNullConditional(nc, null, scope);
        var t = this.BindExpression(probe, scope);
        this._model.Desugared[nc] = probe;
        return t;
      }

      case NewExpr neu:
        // a NEW initializer is consumed by BindNewInitializer; reaching here means
        // it was used somewhere other than a DIM initializer.
        return this.ErrorType(neu.Position, "NEW { ... } object initializer is only allowed as a DIM initializer");

      case NamedArgExpr named: // name := value (reordering happens in the call binder)
        return this.BindExpression(named.Value, scope);

      case FromEndExpr fromEnd: // arr(^n) is consumed in the array path; here it is misused
        this.BindExpression(fromEnd.Index, scope);
        return this.ErrorType(fromEnd.Position, "'^' from-end index is only valid as an array subscript");

      case ArrayLiteralExpr lit: // { ... } is consumed by BindArrayInitializer; here it is misused
        return this.ErrorType(lit.Position, "an array initializer '{ ... }' is only allowed as a DIM array initializer");

      case InterpolatedStringExpr interp:
        return this.BindInterpolatedString(interp, scope);

      case LambdaExpr lambda:
        return this.BindLambda(lambda, scope);

      case CallOrIndexExpr call:
        return this.BindCallOrIndex(call, scope);

      default:
        this.Error(expression.Position, $"expression {expression.GetType().Name} not yet supported");
        return PbType.Integer;
    }
  }

  /// <summary>
  /// Attempts to bind a member chain as one flat QB-style dotted variable
  /// (<c>Max.X</c>, <c>TL.Char</c>). Succeeds when every link is a plain name,
  /// and either the flat name is a declared variable or the chain root is not
  /// a UDT-typed variable (then the flat variable is created implicitly).
  /// </summary>
  private PbType? TryBindDottedVariable(MemberExpr m, Scope scope) {
    var parts = new List<string> { m.Member };
    var target = m.Target;
    while (target is MemberExpr { Suffix: TypeSuffix.None } inner) {
      parts.Add(inner.Member);
      target = inner.Target;
    }
    if (target is not NameExpr { Suffix: TypeSuffix.None } root)
      return null;
    parts.Add(root.Name);
    parts.Reverse();
    var flatName = string.Join(".", parts);

    var declared = this.LookupVariable(VariableKey(flatName, m.Suffix), scope)
      ?? this.LookupVariable(VariableKey(flatName, m.Suffix, isArray: true), scope);
    if (declared == null) {
      // FUNCTION.field inside a TYPE/tuple-returning FUNCTION is the result buffer's field (the
      // FUNCTION keyword names the result exactly as the function's own name does)
      if (root.Name.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase) && scope.Proc is { IsFunction: true, ReturnType: UdtType })
        return null;
      // root resolving to a UDT-typed variable means real member access
      var rootSymbol = this.LookupVariable(VariableKey(root.Name, TypeSuffix.None), scope);
      if (rootSymbol?.Type is UdtType)
        return null;
      if (rootSymbol == null && this._model.Procedures.TryGetValue(root.Name, out var fn) && fn is { IsFunction: true, ReturnType: UdtType })
        return null;
    }

    var symbol = declared ?? this.ResolveVariable(flatName, m.Suffix, scope, create: true, m.Position)!;
    this._model.VariableBindings[m] = symbol;
    return symbol.Type is ArrayType arr ? arr : symbol.Type;
  }

  /// <summary>
  /// PB 3.6 ternary <c>IF(condition, whenTrue, whenFalse)</c>: the result type is the
  /// common type of the two branches (both numeric -&gt; the wider; both string -&gt;
  /// STRING). Mixing a string and a numeric branch is a type error.
  /// </summary>
  private PbType BindTernaryIf(IfExpr t, Scope scope) {
    var conditionType = this.BindExpression(t.Condition, scope);
    if (IsStringLike(conditionType))
      this.Error(t.Condition.Position, "ternary IF() condition must be numeric");

    var whenTrue = this.BindExpression(t.WhenTrue, scope);
    var whenFalse = this.BindExpression(t.WhenFalse, scope);
    if (IsStringLike(whenTrue) && IsStringLike(whenFalse))
      return PbType.String;
    if (IsStringLike(whenTrue) || IsStringLike(whenFalse))
      return this.ErrorType(t.Position, "ternary IF() branches must be both numeric or both string");
    // a wide integer arm makes the result wide, at the wider arm's width
    if ((whenTrue, whenFalse) is (WideIntType, WideIntType or ScalarType { IsFloat: false }) or (ScalarType { IsFloat: false }, WideIntType))
      return (whenTrue, whenFalse) is (WideIntType l, WideIntType r) ? (r.ByteSize > l.ByteSize ? r : l) : whenTrue as WideIntType ?? whenFalse;
    return Widest(NumericValueType(whenTrue), NumericValueType(whenFalse));
  }

  private static bool IsStringLike(PbType t) => t is StringType or FixedStringType or FlexType or AsciizType;

  /// <summary>
  /// PB 3.6 scaled pointer arithmetic: <c>ptr +* i</c> / <c>ptr -* i</c> add/subtract
  /// <c>i</c> scaled by the pointer's target size. The left operand must be a pointer
  /// and the result is that pointer type; the codegen does offset-only real-mode
  /// arithmetic (the same scaling <c>@p[i]</c> uses), so raw <c>ptr + n</c> keeps its
  /// unscaled meaning and the pb35 superset holds.
  /// </summary>
  private PbType BindPointerArith(BinaryExpr b, PbType left, PbType right) {
    if (left is not PointerType ptr)
      return this.ErrorType(b.Position, "the left operand of '+*' / '-*' must be a pointer");
    if (right is not ScalarType { IsFloat: false })
      this.Error(b.Position, "the index of '+*' / '-*' must be an integer");
    return ptr; // the operator's result is the pointer type (so chaining and assignment to a pointer work)
  }

  /// <summary>
  /// A binary operator with a wide integer on at least one side. Arithmetic, <c>\</c>, <c>MOD</c> and
  /// the bitwise operators (EQV and IMP included) give the wider type (the left operand's when both
  /// are as wide); a comparison gives BASIC's INTEGER truth; a shift or rotate keeps the left
  /// operand's type and counts with a native integer. <c>/</c> and <c>^</c> are floating-point
  /// operators, as for every integer: <c>^</c> gives EXT, <c>/</c> the floating operand's precision
  /// or EXT, and <c>+ - *</c> with a floating operand compute in floating point (DOUBLE, or EXT
  /// beside an EXT), the way a QUAD beside a float does.
  /// </summary>
  private PbType BindWideBinary(BinaryExpr b, PbType left, PbType right) {
    static bool Integral(PbType t) => t is WideIntType or ScalarType { IsFloat: false };
    left = NumericValueType(left);
    right = NumericValueType(right);
    if (b.Op is BinaryOp.ShiftLeft or BinaryOp.ShiftRightArith or BinaryOp.ShiftRightLogical
        or BinaryOp.RotateLeft or BinaryOp.RotateRight) {
      var rotate = b.Op is BinaryOp.RotateLeft or BinaryOp.RotateRight;
      if (left is not WideIntType shifted || !(right is ScalarType { IsFloat: false } || rotate && right is WideIntType))
        return this.ErrorType(b.Position, "a wide-integer shift or rotate takes the wide value on the left and an integer count on the right");
      // a rotate counted by a wide value takes the wider type, as the other integer operators do
      return right is WideIntType count && count.ByteSize > shifted.ByteSize ? count : shifted;
    }
    var leftFloat = left is ScalarType { IsFloat: true };
    var rightFloat = right is ScalarType { IsFloat: true };
    if (!(Integral(left) || leftFloat) || !(Integral(right) || rightFloat))
      return this.ErrorType(b.Position, "a wide integer combines only with numbers");
    var wide = (left, right) switch {
      (WideIntType l, WideIntType r) => r.ByteSize > l.ByteSize ? r : l,
      (WideIntType l, _) => l,
      (_, WideIntType r) => r,
      _ => throw new InvalidOperationException("one side is wide"),
    };
    switch (b.Op) {
      case BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.Greater or BinaryOp.LessEqual or BinaryOp.GreaterEqual:
        return PbType.Integer;
      // only EXT's 64-bit mantissa comes near a wide value, so '/', '^' and any floating operand compute in EXT
      case BinaryOp.Power or BinaryOp.Divide:
        return PbType.Ext;
      case var _ when leftFloat || rightFloat:
        return PbType.Ext;
      case BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply or BinaryOp.IntegerDivide or BinaryOp.Modulo
          or BinaryOp.And or BinaryOp.Or or BinaryOp.Xor or BinaryOp.Eqv or BinaryOp.Imp:
        return wide;
      default:
        return this.ErrorType(b.Position, $"'{b.Op}' is not defined for wide integers");
    }
  }

  private PbType BindBinary(BinaryExpr b, Scope scope) {
    var left = this.BindExpression(b.Left, scope);
    var right = this.BindExpression(b.Right, scope);

    // pb36 wide integers: the integer operators all apply, computed at the wider operand's width - a
    // native integer on the other side is extended to it, as an assignment would extend it
    if (left is WideIntType || right is WideIntType)
      return this.BindWideBinary(b, left, right);

    // pb36 nullable auto-unwrap: a nullable operand in arithmetic/comparison reads its .Value
    // (the whole binary is rewritten so the .Value member's target is the original operand - no recursion)
    if (this.IsNullableType(left) || this.IsNullableType(right)) {
      var unwrappedLeft = this.IsNullableType(left) ? this.CheckedNullableValue(b.Left, scope) : b.Left;
      var unwrappedRight = this.IsNullableType(right) ? this.CheckedNullableValue(b.Right, scope) : b.Right;
      var lowered = new BinaryExpr(b.Position, b.Op, unwrappedLeft, unwrappedRight);
      var loweredType = this.BindExpression(lowered, scope);
      this._model.Desugared[b] = lowered;
      return loweredType;
    }

    // PB 3.6 scaled pointer arithmetic: ptr +* i / ptr -* i
    if (b.Op is BinaryOp.PointerAdd or BinaryOp.PointerSub)
      return this.BindPointerArith(b, left, right);

    // pb36 operator overloading: a OP b where the left operand's TYPE defines OPERATOR <op>
    if (this.UdtOperatorProc(left, b.Op) is { } opProcName) {
      // an operator that returns a TYPE (struct return) is valid only as 'result = a OP b' (the
      // AssignStmt path rewrites it); here, in expression position, it cannot leave a value
      if (this._model.Overloads.TryGetValue(opProcName, out var opSet) && opSet.Any(p => p.HasSretParam))
        return this.ErrorType(b.Position, $"operator '{opProcName}' returns a TYPE; use it as 'result = a <op> b'");
      var call = new CallOrIndexExpr(b.Position, opProcName, TypeSuffix.None, [b.Left, b.Right]);
      var type = this.BindExpression(call, scope);
      this._model.Desugared[b] = call;
      return type;
    }

    // whole-value TYPE/UNION comparison (PB 3.1): memcmp semantics for = and <>
    if (left is UdtType || right is UdtType) {
      if (left is not UdtType lu || right is not UdtType ru || !lu.Name.Equals(ru.Name, StringComparison.OrdinalIgnoreCase))
        return this.ErrorType(b.Position, "TYPE/UNION values compare only against the same TYPE");
      if (b.Op is not (BinaryOp.Equal or BinaryOp.NotEqual))
        return this.ErrorType(b.Position, "TYPE/UNION values support only = and <> comparison");
      this.Require(LanguageFeature.UdtComparison, b.Position);
      return PbType.Integer;
    }

    // Foreign numeric cell encodings are storage types, not arithmetic types. FIX/BCD and MBF all
    // compute on the x87; letting MbfType reach Widest made it look non-numeric and silently typed
    // `A# + B#` as INTEGER in BASICA/GW-BASIC.
    left = NumericValueType(left);
    right = NumericValueType(right);

    // pointers participate in arithmetic/comparison as raw 32-bit values
    var pointerOperand = left is PointerType || right is PointerType;
    if (left is PointerType)
      left = PbType.Dword;
    if (right is PointerType)
      right = PbType.Dword;

    var leftString = left is StringType or FixedStringType or FlexType or AsciizType;
    var rightString = right is StringType or FixedStringType or FlexType or AsciizType;

    if (leftString || rightString) {
      if (!leftString || !rightString) {
        this.Error(b.Position, "type mismatch: cannot mix string and numeric");
        return PbType.Integer;
      }
      return b.Op switch {
        BinaryOp.Add or BinaryOp.Concat => PbType.String,
        BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.Greater or BinaryOp.LessEqual or BinaryOp.GreaterEqual => PbType.Integer,
        _ => this.ErrorType(b.Position, "operator not defined for strings"),
      };
    }

    if (b.Op == BinaryOp.Concat)
      return this.ErrorType(b.Position, "'&' concatenation needs string operands");

    return b.Op switch {
      BinaryOp.Divide => this.DivideResultType(b, left, right),
      BinaryOp.Power => this._dialect.IsTurboBasic() ? PbType.Double
        : this._dialect.Family() == DialectFamily.Microsoft ? this.DivideResultType(b, left, right)
        : PbType.Ext,
      // a DWORD operand makes \ and MOD divide UNSIGNED on genuine PBC
      // (4000000000 \ 4 = 1000000000, oracle-verified) - even when the other
      // operand is a small signed literal that Widest would promote to LONG
      BinaryOp.IntegerDivide or BinaryOp.Modulo
        when left is ScalarType { IsFloat: false, ByteSize: 4, Signed: false }
          || right is ScalarType { IsFloat: false, ByteSize: 4, Signed: false } => PbType.Dword,
      BinaryOp.IntegerDivide or BinaryOp.Modulo => PromoteUnsigned(IntegralOf(Widest(left, right))),
      BinaryOp.And or BinaryOp.Or or BinaryOp.Xor or BinaryOp.Eqv or BinaryOp.Imp => BitwiseType(left, right),
      // PB 3.6 shift/rotate: the result is the (integral) type of the left operand;
      // its width sets the shift/rotate width, the right operand is the count
      BinaryOp.ShiftLeft or BinaryOp.ShiftRightArith or BinaryOp.ShiftRightLogical or BinaryOp.RotateLeft or BinaryOp.RotateRight => IntegralOf(left),
      BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.Greater or BinaryOp.LessEqual or BinaryOp.GreaterEqual => PbType.Integer,
      _ => this.ArithmeticResultType(b, left, right, pointerOperand),
    };
  }

  /// <summary>
  /// PB 3.5 carries unsigned arithmetic in the next wider signed type: BYTE
  /// results widen to INTEGER, WORD results to LONG (the SVGA corpus relies on
  /// WORD*WORD pixel offsets &gt; 65535). DWORD stays DWORD.
  /// </summary>
  private static PbType PromoteUnsigned(PbType t) => t is ScalarType { IsFloat: false, Signed: false } u
    ? u.Size switch { 1 => PbType.Integer, 2 => PbType.Long, _ => t }
    : t;

  /// <summary>
  /// PBC 3.50 division typing (oracle-probed): a float operand wins at its own
  /// precision; otherwise 16-bit-or-smaller integrals divide in SINGLE and
  /// anything wider (LONG/DWORD/QUAD) in DOUBLE. Integral literals participate
  /// with their value-minimal width because the genuine constant folder
  /// re-types small suffixed constants (1&amp;/3 is SINGLE while A&amp;/3 is DOUBLE).
  /// </summary>
  private PbType DivideResultType(BinaryExpr b, PbType left, PbType right) {
    // Turbo Basic computes every division in its 16-digit double runtime
    if (this._dialect.IsTurboBasic())
      return PbType.Double;
    var leftFloat = left is ScalarType { IsFloat: true };
    var rightFloat = right is ScalarType { IsFloat: true };
    if (leftFloat || rightFloat) {
      // the integral operand adopts the float operand's precision (D!/3 is
      // SINGLE, E#/3 is DOUBLE); two floats divide at the wider precision
      if (!leftFloat)
        return right;
      if (!rightFloat)
        return left;
      return ((ScalarType)left).Size >= ((ScalarType)right).Size ? left : right;
    }
    return Math.Max(EffectiveDivideWidth(b.Left, left), EffectiveDivideWidth(b.Right, right)) <= 2
      ? PbType.Single
      : PbType.Double;
  }

  private static int EffectiveDivideWidth(Expression operand, PbType type)
    => operand is IntegerLiteralExpr { Value: >= short.MinValue and <= short.MaxValue } ? 2 : type.Size;

  /// <summary>
  /// PB 2.0+ computes +, - and * of integral operands in floating point: the
  /// result displays as SINGLE for 16-bit operands (PRINT 32767 + 1 = 32768,
  /// A% * B% shows 9E+8) and DOUBLE for LONG/DWORD ones (D&amp; * 2 beyond LONG
  /// stays exact), while the full FPU precision survives into typed stores
  /// (L&amp; = A% * B% keeps 1073676289). Wrapping happens only when storing
  /// into a narrower integral. TB and the Microsoft family wrap in-place.
  /// </summary>
  private PbType ArithmeticResultType(BinaryExpr b, PbType left, PbType right, bool pointerOperand) {
    // pb36 computes integer + - * exactly, at a width that holds every result the operands allow;
    // the value wraps only where a narrower store takes it. Pointer arithmetic keeps PB's typing.
    if (this.IsExactIntegerArithmetic && !pointerOperand && b.Op is BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply
        && left is ScalarType { IsFloat: false, ByteSize: <= 4 } exactLeft
        && right is ScalarType { IsFloat: false, ByteSize: <= 4 } exactRight)
      return this.ExactIntegerType(b, this.IntegerRange(b.Left, exactLeft), this.IntegerRange(b.Right, exactRight));
    // EffectiveDialect: the PB 2.0+ float-promotion of integer +/-/* (32767+1 = 32768, not a 16-bit
    // wrap to -32768) is a runtime semantic, so a $COMPAT override makes a transpiled-to-pb35 program
    // wrap in-place the way its source dialect (TB / Microsoft / pb20) did.
    if (this.EffectiveDialect.IsPbAtLeast(Dialect.Pb20)
        && left is ScalarType { IsFloat: false, ByteSize: <= 4 }
        && right is ScalarType { IsFloat: false, ByteSize: <= 4 }) {
      var wide = Math.Max(EffectiveDivideWidth(b.Left, left), EffectiveDivideWidth(b.Right, right)) <= 2
        ? PbType.Single
        : PbType.Double;
      // Genuine PBC computes +/-/* in a WIDE type and narrows only at a store. `PRINT a& + b&`
      // with a& = 2147483000 and b& = 1000 gives 2147484000; `c& = a& + b& : PRINT c&` gives
      // -2147483296. Both verified against PBC 3.50.
      //
      // This used to return an integral type for a 4-byte +/-, on the evidence of the STORED case
      // alone - which reads as a wrap and is one, but the wrap belongs to the store rather than to
      // the addition. A wide use of the same sum then printed the wrapped value where the genuine
      // compiler prints the full one (DIFF25).
      if (!this._checkedArithmetic)
        return wide;
      var bothSigned = left is ScalarType { Signed: true } && right is ScalarType { Signed: true };
      if (b.Op == BinaryOp.Multiply && bothSigned && wide == PbType.Double)
        return wide;
    }
    return PromoteUnsigned(Widest(left, right));
  }

  /// <summary>Whether integer arithmetic is exact (pb36) rather than PB's float promotion; <c>$ERROR OVERFLOW ON</c> keeps its traps.</summary>
  private bool IsExactIntegerArithmetic
    => !this._checkedArithmetic && DialectFacts.IsAvailable(LanguageFeature.ExactIntegerArithmetic, this.EffectiveDialect);

  /// <summary>The magnitude of QUAD's minimum, 2^63 - the one negated wide literal that fits a QUAD.</summary>
  private static readonly System.Numerics.BigInteger QuadMinMagnitude = System.Numerics.BigInteger.One << 63;

  /// <summary><c>-9223372036854775808</c>: the QUAD constant, so INT64 compares and CASE values against it stay scalar.</summary>
  private PbType BindQuadMinimum(UnaryExpr negation, Scope scope) {
    var minimum = new IntegerLiteralExpr(negation.Position, long.MinValue, TypeSuffix.Quad);
    this.BindExpression(minimum, scope);
    this._model.Desugared[negation] = minimum;
    return PbType.Quad;
  }

  /// <summary>The value range worked out for each exact integer operation, so its parent can use it.</summary>
  private readonly Dictionary<Expression, (Int128 Low, Int128 High)> _integerRanges = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// The values an integer operand of at most 32 bits can take: a literal's own value (so
  /// <c>b? + 1</c> stays an INTEGER), the range an exact operation below it worked out (so
  /// <c>i% * 1234 - 32000</c> stays a LONG), otherwise the whole range of its type.
  /// </summary>
  private (Int128 Low, Int128 High) IntegerRange(Expression operand, ScalarType type) {
    switch (operand) {
      case IntegerLiteralExpr literal:
        return (literal.Value, literal.Value);
      case UnaryExpr { Op: UnaryOp.Negate, Operand: IntegerLiteralExpr negated }:
        return (-(Int128)negated.Value, -(Int128)negated.Value);
      default:
        return this._integerRanges.TryGetValue(operand, out var known) && Equals(this._model.TypeOf(operand), type)
          ? known
          : IntegerRange(type);
    }
  }

  /// <summary>Records the range of an exact operation and answers the narrowest type holding it.</summary>
  private ScalarType RecordRange(Expression operation, Int128 low, Int128 high) {
    this._integerRanges[operation] = (low, high);
    return IntegerTypeHolding(low, high);
  }

  /// <summary>
  /// pb36: integer <c>+ - *</c>, negation and the bitwise operators over them, whose value goes straight
  /// into an integer store, are computed at the store's width (at least 16 bits) instead of the exact
  /// one. The low bits of those operators do not depend on the width they are computed at, so the
  /// stored value is the same; what changes is that <c>c&amp; = a&amp; + b&amp;</c> stays a 32-bit
  /// addition on every target rather than a 64-bit one narrowed afterwards.
  /// </summary>
  private void NarrowStoredArithmetic(Expression value, PbType destination) {
    if (!this.IsExactIntegerArithmetic || destination is not ScalarType { IsFloat: false } store)
      return;
    var width = store.ByteSize >= 2 ? store : PbType.Integer;
    bool Narrowable(Expression e) => !this._model.Desugared.ContainsKey(e)
      && this._model.ExpressionTypes.TryGetValue(e, out var t) && t is ScalarType { IsFloat: false } type
      && (type.ByteSize > width.ByteSize || type == PbType.QWord && width.ByteSize == 8);
    bool Integral(Expression e) => this._model.TypeOf(e) is ScalarType { IsFloat: false };
    var pending = new Stack<Expression>();
    pending.Push(value);
    while (pending.Count > 0) {
      var node = pending.Pop();
      if (!Narrowable(node))
        continue;
      switch (node) {
        case BinaryExpr { Op: BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply or BinaryOp.And or BinaryOp.Or or BinaryOp.Xor } b
            when Integral(b.Left) && Integral(b.Right):
          this._model.ExpressionTypes[b] = width;
          pending.Push(b.Left);
          pending.Push(b.Right);
          break;
        case UnaryExpr { Op: UnaryOp.Negate or UnaryOp.Not } u when Integral(u.Operand):
          this._model.ExpressionTypes[u] = width;
          pending.Push(u.Operand);
          break;
      }
    }
  }

  /// <summary>
  /// Whether <paramref name="value"/> is integer <c>+ - *</c>, negation or bitwise operators whose
  /// operands, at every level, are integers of at most 32 bits: arithmetic pb35 computed in a float
  /// and that pb36 widens only because it is exact.
  /// </summary>
  private bool IsExactArithmeticOverNarrowOperands(Expression value) {
    if (!this.IsExactIntegerArithmetic)
      return false;
    bool Narrow(Expression e) => this._model.TypeOf(e) is ScalarType { IsFloat: false, ByteSize: <= 4 };
    bool Operands(Expression e) => e switch {
      _ when this._model.Desugared.ContainsKey(e) => Narrow(e),
      BinaryExpr { Op: BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply or BinaryOp.And or BinaryOp.Or or BinaryOp.Xor } b
        when this._model.TypeOf(b) is ScalarType { IsFloat: false } => Operands(b.Left) && Operands(b.Right),
      UnaryExpr { Op: UnaryOp.Negate or UnaryOp.Not } u when this._model.TypeOf(u) is ScalarType { IsFloat: false } => Operands(u.Operand),
      _ => Narrow(e),
    };
    return value is BinaryExpr or UnaryExpr && Operands(value);
  }

  /// <summary>Intrinsics whose integer arguments are all addresses, positions, counts or channel numbers, never numeric values.</summary>
  private static bool IsPositionalIntrinsic(string name) => name.ToUpperInvariant() is
    "PEEK" or "PEEKI" or "PEEKL" or "PEEK$" or "INP" or "LEFT$" or "RIGHT$" or "MID$" or "STRING$" or "SPACE$"
    or "INSTR" or "VERIFY" or "ASC" or "ASCII" or "SCREEN" or "BIT" or "INPUT$" or "EXTRACT$" or "SPC" or "TAB"
    or "CVI" or "CVL" or "CVS" or "CVD" or "CVE" or "CVWRD" or "CVDWD" or "CVBYT" or "EOF" or "LOF" or "LOC" or "SEEK"
    or "FILEATTR" or "POS" or "LPOS" or "REG" or "FRE" or "SETMEM";

  /// <summary>A positional argument converts to its parameter's type exactly as a store does (see <see cref="NarrowStoredArithmetic"/>).</summary>
  private void NarrowArguments(ProcedureSymbol proc, IReadOnlyList<Expression> arguments) {
    for (var k = 0; k < arguments.Count && k < proc.Parameters.Count; ++k)
      if (arguments[k] is not (NamedArgExpr or ByValArgExpr))
        this.NarrowStoredArithmetic(arguments[k], proc.Parameters[k].Type);
  }

  /// <summary>Whether integer <paramref name="type"/> holds <paramref name="value"/>.</summary>
  private static bool Holds(ScalarType type, Int128 value) {
    var (low, high) = IntegerRange(type);
    return value >= low && value <= high;
  }

  /// <summary>The whole range of an integer type of at most 64 bits.</summary>
  private static (Int128 Low, Int128 High) IntegerRange(ScalarType type) {
    var bits = type.ByteSize * 8;
    return type.Signed
      ? (-(Int128.One << (bits - 1)), (Int128.One << (bits - 1)) - 1)
      : (Int128.Zero, (Int128.One << bits) - 1);
  }

  /// <summary>The narrowest type holding every exact result of <c>l op r</c> for <c>+ - *</c>.</summary>
  private ScalarType ExactIntegerType(BinaryExpr b, (Int128 Low, Int128 High) l, (Int128 Low, Int128 High) r) {
    switch (b.Op) {
      case BinaryOp.Add:
        return this.RecordRange(b, l.Low + r.Low, l.High + r.High);
      case BinaryOp.Subtract:
        return this.RecordRange(b, l.Low - r.High, l.High - r.Low);
      default:
        Int128[] corners = [l.Low * r.Low, l.Low * r.High, l.High * r.Low, l.High * r.High];
        return this.RecordRange(b, corners.Min(), corners.Max());
    }
  }

  /// <summary>
  /// The narrowest of INTEGER, LONG and QUAD holding <paramref name="low"/>..<paramref name="high"/>,
  /// or QWORD for the one range none of them holds (a DWORD times a DWORD). Never narrower than
  /// INTEGER: PB has always widened BYTE arithmetic to INTEGER.
  /// </summary>
  private static ScalarType IntegerTypeHolding(Int128 low, Int128 high)
    => low >= short.MinValue && high <= short.MaxValue ? PbType.Integer
      : low >= int.MinValue && high <= int.MaxValue ? PbType.Long
      : low >= long.MinValue && high <= long.MaxValue ? PbType.Quad
      : PbType.QWord;

  /// <summary>An equate past QUAD reads as the wide literal of its value (see <see cref="WideTypeOf"/>).</summary>
  private PbType BindWideConstant(NamedConstantExpr reference, System.Numerics.BigInteger value, Scope scope) {
    var type = WideTypeOf(value);
    var literal = new WideIntegerLiteralExpr(reference.Position, value, type.ByteSize * 8, type.Signed);
    this.BindExpression(literal, scope);
    this._model.Desugared[reference] = literal;
    return type;
  }

  /// <summary>
  /// The type of a wide constant, as the lexer types a decimal literal: the narrowest signed INT128,
  /// INT256 or INT512 that holds it, and UINT512 for a positive value only that holds.
  /// </summary>
  private static WideIntType WideTypeOf(System.Numerics.BigInteger value) {
    var required = (value.Sign < 0 ? -value - 1 : value).GetBitLength() + 1;
    if (required > 512)
      return new WideIntType(64, Signed: false);
    return new WideIntType(required <= 128 ? 16 : required <= 256 ? 32 : 64, Signed: true);
  }

  private PbType ErrorType(SourcePosition position, string message) {
    this.Error(position, message);
    return PbType.Integer;
  }

  private static PbType Widest(PbType a, PbType b) {
    if (a is not ScalarType sa || b is not ScalarType sb)
      return PbType.Integer;
    if (sa.IsFloat || sb.IsFloat) {
      var size = Math.Max(sa.IsFloat ? sa.Size : 8, sb.IsFloat ? sb.Size : 8);
      return size switch { <= 4 => PbType.Single, <= 8 => PbType.Double, _ => PbType.Ext };
    }
    // integral widening; mixing signedness widens to the next signed size
    if (sa.Signed == sb.Signed)
      return sa.Size >= sb.Size ? sa : sb;
    var unsigned = sa.Signed ? sb : sa;
    var signed = sa.Signed ? sa : sb;
    // QWORD (8-byte unsigned) has no signed type holding its full range, so it dominates any
    // same-or-narrower signed operand, keeping 64-bit (unsigned) arithmetic
    if (unsigned.Size >= 8)
      return unsigned;
    // DWORD has no 32-bit signed type that holds its full range, so it dominates a
    // same-or-narrower signed operand (genuine PBC keeps the result DWORD:
    // 4000000000 + 5 = 4000000005, d??? > 100 compares unsigned) - BYTE/WORD instead
    // widen to the next signed size (INTEGER/LONG) via PromoteUnsigned upstream
    if (unsigned.Size == 4 && signed.Size <= 4)
      return unsigned;
    return unsigned.Size >= signed.Size ? PbType.Long : signed;
  }

  /// <summary>
  /// The width a logical operator works at: the wider operand's integer type. A floating operand is
  /// made an integer first, which takes the LONG unless the other side is a QUAD or a QWORD - so
  /// <c>q&amp;&amp; XOR -1</c>, whose negated literal is floating as all PB negation is, works on all
  /// 64 bits as genuine PBC 3.50 does, where taking the LONG cut the QUAD to its low half.
  /// </summary>
  private static PbType BitwiseType(PbType left, PbType right) {
    if (Widest(left, right) is ScalarType { IsFloat: false } integral)
      return integral;
    return (left, right) switch {
      (ScalarType { IsFloat: false, ByteSize: 8 } eight, _) => eight,
      (_, ScalarType { IsFloat: false, ByteSize: 8 } eight) => eight,
      _ => PbType.Long,
    };
  }

  private static PbType IntegralOf(PbType t) => t is ScalarType { IsFloat: false } s ? s : PbType.Long;

  /// <summary>
  /// Array lookup honoring suffix aliasing: <c>Prj$(i)</c> hits an array
  /// declared <c>DIM Prj(...) AS STRING</c> when the suffix matches the element type.
  /// </summary>
  private VariableSymbol? LookupArrayVariable(string name, TypeSuffix suffix, Scope scope) {
    var symbol = this.LookupVariable(VariableKey(name, suffix, isArray: true), scope);
    if (symbol != null || suffix == TypeSuffix.None)
      return symbol;
    var bare = this.LookupVariable(VariableKey(name, TypeSuffix.None, isArray: true), scope);
    return bare is { Type: ArrayType bareArray } && Equals(bareArray.Element, this.TypeFromSuffixOrDefault(name, suffix))
      ? bare
      : null;
  }

  /// <summary>
  /// PB 3.6 from-end index <c>arr(^n)</c>: rewrites it to <c>arr(UBOUND(arr[,dim]) - n + 1)</c>
  /// so <c>^1</c> is the last element. UBOUND folds to a constant for a static array and
  /// reads the descriptor for a dynamic one. The bound rewrite is recorded for codegen.
  /// </summary>
  private void BindFromEndIndex(CallOrIndexExpr arrayCall, ArrayType array, FromEndExpr fromEnd, int dim, Scope scope) {
    var pos = fromEnd.Position;
    var arrayName = new NameExpr(pos, arrayCall.Name, arrayCall.Suffix);
    IReadOnlyList<Expression> uboundArgs = array.Rank > 1
      ? [arrayName, new IntegerLiteralExpr(pos, dim + 1, TypeSuffix.None)]
      : [arrayName];
    var ubound = new CallOrIndexExpr(pos, "UBOUND", TypeSuffix.None, uboundArgs);
    var rewritten = new BinaryExpr(pos, BinaryOp.Add,
      new BinaryExpr(pos, BinaryOp.Subtract, ubound, fromEnd.Index),
      new IntegerLiteralExpr(pos, 1, TypeSuffix.None));
    this.BindExpression(rewritten, scope);
    this._model.ExpressionTypes[fromEnd] = PbType.Integer;
    this._model.RewrittenIndex[fromEnd] = rewritten;
  }

  /// <summary>
  /// PB 3.6 interpolated string <c>$"text {expr} {expr:fmt}"</c>: desugars to a string
  /// concatenation reusing the existing runtime - literal parts become string literals, a
  /// STRING hole stays as-is, a numeric hole becomes <c>LTRIM$(STR$(expr))</c> (the number with no
  /// sign-position space, so <c>$"[{n}]"</c> is "[42]" and a negative keeps its "-"), and a
  /// <c>{expr:fmt}</c> hole becomes <c>USING$(fmt, expr)</c> (the PRINT USING formatter). The
  /// bound concatenation is recorded for codegen; a non-string/non-numeric hole is an error.
  /// </summary>
  private PbType BindInterpolatedString(InterpolatedStringExpr interp, Scope scope) {
    var pos = interp.Position;
    Expression? result = null;

    void Append(Expression piece) =>
      result = result == null ? piece : new BinaryExpr(pos, BinaryOp.Concat, result, piece);

    foreach (var part in interp.Parts) {
      if (part.Literal != null) {
        Append(new StringLiteralExpr(part.Position, part.Literal));
        continue;
      }

      var hole = part.Hole!;
      var holeType = this.BindExpression(hole, scope);
      Expression piece;
      if (part.Format != null) {
        // {expr:fmt} -> USING$(fmt, expr): the PRINT USING formatter (STRING or numeric)
        piece = new CallOrIndexExpr(part.Position, "USING$", TypeSuffix.None,
          [new StringLiteralExpr(part.Position, part.Format), hole]);
      } else if (IsStringType(holeType)) {
        piece = hole; // a STRING hole concatenates directly
      } else if (holeType is ScalarType or BcdType) {
        // a numeric hole -> LTRIM$(STR$(expr)): STR$'s digits without its leading sign space
        piece = new CallOrIndexExpr(part.Position, "LTRIM$", TypeSuffix.None,
          [new CallOrIndexExpr(part.Position, "STR$", TypeSuffix.None, [hole])]);
      } else {
        this.Error(part.Position, "interpolated '{ }' hole must be a STRING or numeric expression");
        piece = new StringLiteralExpr(part.Position, "");
      }
      Append(piece);
    }

    result ??= new StringLiteralExpr(pos, ""); // $"" is the empty string
    var type = this.BindExpression(result, scope);
    this._model.Desugared[interp] = result;
    return type;
  }

  private static bool IsStringType(PbType type) => type is StringType or FixedStringType or FlexType or AsciizType;


  #region pb36 compile-time reflection

  /// <summary>
  /// BIND(f, ...) and COMPOSE(f, g) were pb36 forms that synthesized delegate thunks. A capturing
  /// lambda says the same thing with no restrictions (runtime arguments, any arity, lambdas and
  /// delegate variables as operands), so pb36 removed them; the call reports the lambda to write.
  /// The names stay ordinary identifiers - a user procedure or variable called BIND still wins -
  /// and older dialects never had the forms, so they keep the plain unknown-function error.
  /// </summary>
  private bool ReportRemovedPartialApplication(CallOrIndexExpr call, Scope scope) {
    if (call.Suffix != TypeSuffix.None || call.Arguments.Count == 0
        || !DialectFacts.IsAvailable(LanguageFeature.Lambdas, this._dialect)
        || this._model.Procedures.ContainsKey(call.Name)
        || this.ResolveVariable(call.Name, call.Suffix, scope, create: false) != null)
      return false;
    string ArgName(int i, string fallback) => call.Arguments.Count > i && call.Arguments[i] is NameExpr n ? n.Name : fallback;
    switch (call.Name.ToUpperInvariant()) {
      case "BIND":
        this.Error(call.Position, $"BIND was removed in pb36: write a lambda, FUNCTION(BYVAL x AS LONG) AS LONG = {ArgName(0, "f")}(5, x)");
        return true;
      case "COMPOSE":
        this.Error(call.Position, $"COMPOSE was removed in pb36: write a lambda, FUNCTION(BYVAL x AS LONG) AS LONG = {ArgName(1, "g")}({ArgName(0, "f")}(x))");
        return true;
      default:
        return false;
    }
  }

  /// <summary>
  /// Binds the compile-time reflection pseudo-functions. Every one of them folds to a literal at
  /// bind time (recorded in <see cref="SemanticModel.Desugared"/>): TYPEOF$(x) - the display name of
  /// x's type (x may be a TYPE name or any expression); SIZEOF(T) - storage size of a TYPE name (the
  /// variable form stays with the regular intrinsic); FIELDCOUNT(T); FIELDNAME$(T, i) (1-based);
  /// FIELDOFFSET(T, f) and FIELDSIZE(T, f) where f is a field name or a 1-based constant index.
  /// Returns null when the call is not a reflection form (fall through to intrinsics/procedures).
  /// </summary>
  private PbType? TryBindReflection(CallOrIndexExpr call, Scope scope) {
    var name = call.Suffix == TypeSuffix.String ? call.Name.ToUpperInvariant() + "$" : call.Name.ToUpperInvariant();
    switch (name) {
      case "TYPEOF$" when call.Arguments.Count == 1: {
        this.Require(LanguageFeature.CompileTimeReflection, call.Position);
        var t = this.ReflectionSubjectType(call.Arguments[0], scope);
        var nameLit = new StringLiteralExpr(call.Position, t is null ? "" : TypeDisplayName(t));
        this._model.Desugared[call] = nameLit;
        return this.BindExpression(nameLit, scope);
      }

      case "SIZEOF" when call.Arguments is [NameExpr tn] && this.ResolveReflectedTypeName(tn, scope) is { } ty: {
        this.Require(LanguageFeature.CompileTimeReflection, call.Position);
        // the literal is Long-suffixed AND bound: a 32-bit consumer (PRINT of a LONG) must
        // see a LONG-typed literal, else it reads a stale high word
        var sizeLit = new IntegerLiteralExpr(call.Position, ty.Size, TypeSuffix.Long);
        this._model.Desugared[call] = sizeLit;
        return this.BindExpression(sizeLit, scope);
      }

      case "FIELDCOUNT" when call.Arguments.Count == 1: {
        this.Require(LanguageFeature.CompileTimeReflection, call.Position);
        if (this.ReflectedUdt(call.Arguments[0], scope) is { } udt) {
          var countLit = new IntegerLiteralExpr(call.Position, udt.Fields.Count, TypeSuffix.None);
          this._model.Desugared[call] = countLit;
          this.BindExpression(countLit, scope);
        }
        return PbType.Integer;
      }

      case "FIELDNAME$" when call.Arguments.Count == 2: {
        this.Require(LanguageFeature.CompileTimeReflection, call.Position);
        if (this.ReflectedUdt(call.Arguments[0], scope) is { } udt && this.ReflectedField(udt, call.Arguments[1]) is { } f) {
          var fieldLit = new StringLiteralExpr(call.Position, f.Name);
          this._model.Desugared[call] = fieldLit;
          this.BindExpression(fieldLit, scope);
        }
        return PbType.String;
      }

      case "FIELDOFFSET" or "FIELDSIZE" when call.Arguments.Count == 2: {
        this.Require(LanguageFeature.CompileTimeReflection, call.Position);
        if (this.ReflectedUdt(call.Arguments[0], scope) is { } udt && this.ReflectedField(udt, call.Arguments[1]) is { } f) {
          var offLit = new IntegerLiteralExpr(call.Position, name == "FIELDOFFSET" ? f.Offset : f.TotalSize, TypeSuffix.None);
          this._model.Desugared[call] = offLit;
          this.BindExpression(offLit, scope);
        }
        return PbType.Integer;
      }

      default:
        return null;
    }
  }

  /// <summary>The type a reflection subject denotes: a TYPE/alias name directly, otherwise the expression's static type.</summary>
  private PbType? ReflectionSubjectType(Expression e, Scope scope)
    => e is NameExpr n && this.ResolveReflectedTypeName(n, scope) is { } named ? named : this.BindExpression(e, scope);

  /// <summary>Resolves a bare unsuffixed name to a TYPE/alias when it is NOT shadowed by a variable (variables win, so SIZEOF(x) stays the variable's storage size).</summary>
  private PbType? ResolveReflectedTypeName(NameExpr n, Scope scope) {
    if (n.Suffix != TypeSuffix.None || this.ResolveVariable(n.Name, n.Suffix, scope, create: false) != null)
      return null;
    return this.ResolveTypeName(new TypeName(n.Position, BuiltinType.None, n.Name));
  }

  private UdtType? ReflectedUdt(Expression e, Scope scope) {
    if (this.ReflectionSubjectType(e, scope) is UdtType udt)
      return udt;
    this.Error(e.Position, "the reflection subject must be a TYPE (or a variable of one)");
    return null;
  }

  /// <summary>A field selector: a bare field name, a string literal, or a 1-based constant index.</summary>
  private UdtField? ReflectedField(UdtType udt, Expression selector) {
    switch (selector) {
      case NameExpr n when udt.FindField(n.Name) is { } f:
        return f;
      case StringLiteralExpr s when udt.FindField(s.Value) is { } f:
        return f;
      default:
        if (this._folder.TryFold(selector)?.Integer is { } i && i >= 1 && i <= udt.Fields.Count)
          return udt.Fields[(int)(i - 1)];
        this.Error(selector.Position, $"'{udt.Name}' has no such field");
        return null;
    }
  }

  /// <summary>The PB spelling of a type, as TYPEOF$ reports it.</summary>
  private static string TypeDisplayName(PbType t) => t switch {
    ScalarType s => s.Kind switch {
      ScalarKind.SByte => "INT8", ScalarKind.QWord => "QWORD",
      _ => s.Kind.ToString().ToUpperInvariant(),
    },
    StringType => "STRING",
    FixedStringType f => $"STRING * {f.Length}",
    AsciizType a => $"ASCIIZ * {a.Length}",
    UdtType u => u.Name,
    ArrayType a => TypeDisplayName(a.Element) + "()",
    PointerType p => TypeDisplayName(p.Target) + " PTR",
    ProcPtrType => "DWORD",
    _ => t.GetType().Name.ToUpperInvariant(),
  };

  #endregion

  private PbType BindCallOrIndex(CallOrIndexExpr call, Scope scope) {
    // pb36 slices are handled by the assignment / FOR EACH desugars; anywhere else is an error
    if (call.Arguments.Any(arg => arg is RangeArgExpr)) {
      this.Error(call.Position, "a slice (lo TO hi) is only valid as a whole assignment source or a FOR EACH collection");
      return PbType.Integer;
    }
    // 0. pb36 generic function: a user-declared generic template shadows an intrinsic of the same name
    // (e.g. a generic Max), so resolve it before the array/intrinsic checks
    if (this._genericProcs.ContainsKey(call.Name) && this.ResolveGenericCall(call.Name, call.Arguments, call.Position, scope, call.TypeArguments) is { } genInstance0) {
      if (!genInstance0.IsFunction)
        return this.ErrorType(call.Position, $"SUB {call.Name} used as a function");
      this._model.CallBindings[call] = genInstance0;
      return genInstance0.ReturnType ?? PbType.Integer;
    }

    // 1. array indexing (or a whole-array reference like `arr()` in argument lists)
    var symbol = this.LookupArrayVariable(call.Name, call.Suffix, scope);
    if (symbol is { Type: ArrayType array }) {
      this._model.VariableBindings[call] = symbol;
      if (call.Arguments.Count == 0)
        return array;
      if (array.Rank != call.Arguments.Count && array.StaticBounds != null)
        this.Error(call.Position, $"array {call.Name} has rank {array.Rank}, got {call.Arguments.Count} index(es)");
      for (var d = 0; d < call.Arguments.Count; ++d)
        if (call.Arguments[d] is FromEndExpr fromEnd)
          this.BindFromEndIndex(call, array, fromEnd, d, scope);
        else {
          this.BindExpression(call.Arguments[d], scope);
          // a subscript is an index into at most 2^31 elements: exact arithmetic need not go wider
          this.NarrowStoredArithmetic(call.Arguments[d], PbType.Long);
        }
      return array.Element;
    }

    // 1b. PB 3.6 typed procedure-pointer call: f(args) where f is a FUNCTION(...) pointer
    if (this.ResolveVariable(call.Name, call.Suffix, scope, create: false) is { Type: ProcPtrType procPtr } ptrVar) {
      this._model.VariableBindings[call] = ptrVar;
      this._model.ProcPtrCalls[call] = procPtr;
      if (call.Arguments.Count != procPtr.ParameterTypes.Count)
        this.Error(call.Position, $"procedure pointer {call.Name} expects {procPtr.ParameterTypes.Count} argument(s), got {call.Arguments.Count}");
      foreach (var argument in call.Arguments)
        this.BindExpression(argument, scope);
      return procPtr.ReturnType ?? this.ErrorType(call.Position, $"SUB-pointer {call.Name} has no result; call it with CALL");
    }

    // pb36 compile-time reflection: TYPEOF$/FIELDCOUNT/FIELDNAME$/FIELDOFFSET/FIELDSIZE (and SIZEOF
    // of a TYPE name) fold to literals right here - zero runtime footprint, the decompilation and the
    // codegen only ever see the constant
    if (this.TryBindReflection(call, scope) is { } reflected)
      return reflected;

    // the removed pb36 BIND / COMPOSE forms name the lambda that replaces them
    if (this.ReportRemovedPartialApplication(call, scope)) {
      foreach (var argument in call.Arguments.Skip(1))
        this.BindExpression(argument, scope);
      return PbType.Dword;
    }

    if (this.TryBindReduce(call, scope) is { } reduction)
      return reduction;

    if (this.TryBindStringNullableArguments(call, scope) is { } unwrapped)
      return unwrapped;

    // 2. intrinsic
    var lookupName = call.Suffix == TypeSuffix.String ? call.Name + "$" : call.Name;
    if ((Intrinsics.TryGet(lookupName, out var intrinsic) || Intrinsics.TryGet(call.Name, out intrinsic))
        && this.IsIntrinsicHere(intrinsic, call.Name)) {
      this._model.IntrinsicBindings[call] = intrinsic;
      var (minArgs, maxArgs) = this._dialect.IntrinsicArity(intrinsic.Name, intrinsic.MinArgs, intrinsic.MaxArgs);
      if (call.Arguments.Count < minArgs || call.Arguments.Count > maxArgs)
        this.Error(call.Position, $"{intrinsic.Name} expects {minArgs}..{maxArgs} argument(s), got {call.Arguments.Count}");

      // PLAY(n) answers how many notes are still queued for background music. Measured against
      // PBC 3.5: 0 before anything plays and 4 after PLAY "MBT120L4CDEF" queues four, with the
      // argument ignored. Zero is the truthful answer here because the PLAY STATEMENT is a no-op in
      // this runtime - nothing is ever queued - but that is a divergence for background music, and
      // it is said out loud rather than being returned quietly. The statement warns on the same
      // grounds (CommandsWithNoEffect).
      if (intrinsic.Name.Equals("PLAY", StringComparison.OrdinalIgnoreCase))
        this.Warn(call.Position, "PLAY(n) reports a background-music queue this runtime does not have, so it is always 0");

      if (DialectFacts.IntrinsicGate(intrinsic.Name) is { } gate)
        this.Require(gate, call.Position);

      if (Intrinsics.IsBitIntrinsic(intrinsic.Name))
        return this.BindBitIntrinsic(call, intrinsic, scope);
      if (Intrinsics.IsWideRecordConversion(intrinsic.Name))
        return this.BindWideRecordConversion(call, intrinsic, scope);

      // forms whose arity arrived only in 3.5
      if (intrinsic.Name == "RND" && call.Arguments.Count == 2)
        this.Require(LanguageFeature.RndRange, call.Position);
      if (intrinsic.Name is "CVI" or "CVL" or "CVS" or "CVD" or "CVE" or "CVWRD" or "CVDWD" or "CVBYT" && call.Arguments.Count == 2)
        this.Require(LanguageFeature.CvStartOffset, call.Position);

      // SIZEOF: storage size, compile-time (2 for dynamic strings - the handle)
      if (intrinsic.Name == "SIZEOF" && call.Arguments.Count == 1) {
        this.BindExpression(call.Arguments[0], scope);
        return PbType.Long;
      }

      // UBOUND/LBOUND take a bare array name (the array namespace, not the scalar's)
      if (intrinsic.Name is "UBOUND" or "LBOUND" && call.Arguments.Count >= 1 && call.Arguments[0] is NameExpr boundArray) {
        var arraySymbol = this.LookupArrayVariable(boundArray.Name, boundArray.Suffix, scope);
        if (arraySymbol == null)
          this.Error(boundArray.Position, $"{boundArray.Name} is not an array");
        else {
          this._model.VariableBindings[boundArray] = arraySymbol;
          this._model.ExpressionTypes[boundArray] = arraySymbol.Type;
        }
        for (var i = 1; i < call.Arguments.Count; ++i)
          this.BindExpression(call.Arguments[i], scope);
        return PbType.Long;
      }

      // CODEPTR-family takes a SUB/FUNCTION (or label) name and yields its code address
      if (intrinsic.Name is "CODEPTR" or "CODESEG" or "CODEPTR32" && call.Arguments is [NameExpr procRef]) {
        var ptrType = intrinsic.Name == "CODEPTR32" ? PbType.Dword
          : this._optionSigned ? PbType.Integer
          : PbType.Word;
        if (this._model.Procedures.TryGetValue(procRef.Name, out var target)) {
          this._model.CallBindings[procRef] = target;
          this._model.ExpressionTypes[procRef] = ptrType;
          return ptrType;
        }
        if (this._model.Labels.TryGetValue(scope.LabelKey, out var labels) && labels.Contains(procRef.Name)) {
          this._model.LabelBindings[procRef] = procRef.Name;
          this._model.ExpressionTypes[procRef] = ptrType;
          return ptrType;
        }
      }

      PbType? firstArg = null;
      foreach (var argument in call.Arguments) {
        var t = this.BindExpression(argument, scope);
        firstArg ??= t;
      }
      // an address, position, count or channel converts to LONG as a store does; a numeric value keeps its exact result
      if (IsPositionalIntrinsic(intrinsic.Name))
        foreach (var argument in call.Arguments)
          this.NarrowStoredArithmetic(argument, PbType.Long);
      // HEX$/OCT$/BIN$ of exact arithmetic over operands of at most 32 bits takes a LONG, as pb35's
      // float result converted to one does: a 64-bit sum would print sixteen digits where PB 3.5
      // prints the classic 16- or 32-bit text (a 64-bit operand keeps the 64-bit text)
      if (intrinsic.Name.ToUpperInvariant() is "HEX$" or "OCT$" or "BIN$" && call.Arguments.Count > 0
          && this.IsExactArithmeticOverNarrowOperands(call.Arguments[0]))
        this.NarrowStoredArithmetic(call.Arguments[0], PbType.Long);
      // a character code is a word, as the runtime takes it
      if (intrinsic.Name.Equals("CHR$", StringComparison.OrdinalIgnoreCase))
        foreach (var argument in call.Arguments)
          this.NarrowStoredArithmetic(argument, PbType.Integer);
      if (this._optionSigned && intrinsic.Name is "VARPTR" or "VARSEG" or "STRPTR" or "STRSEG" or "CODEPTR" or "CODESEG")
        return PbType.Integer;   // $OPTION SIGNED
      return intrinsic.Name switch {
        "RND" when call.Arguments.Count == 2 => PbType.Long,
        "POINT" when call.Arguments.Count == 1 => PbType.Single,
        _ => this.ReturnTypeOf(intrinsic, firstArg),
      };
    }

    // 3a. PB 3.6 nested function of the enclosing proc (scoped); captures appended later
    if (scope.Proc != null && this._nestedProcs.TryGetValue(scope.Proc, out var nestedMap) && nestedMap.ContainsKey(call.Name)) {
      foreach (var argument in call.Arguments)
        this.BindExpression(argument, scope);
      var nestedFn = this.ResolveNestedCall(call.Name, scope, call, call.Arguments)!;
      if (!nestedFn.IsFunction)
        return this.ErrorType(call.Position, $"SUB {call.Name} used as a function");
      this._model.CallBindings[call] = nestedFn;
      return nestedFn.ReturnType ?? PbType.Integer;
    }

    // 3. user function - bind arguments first so their types can select the overload
    if (this._model.Overloads.ContainsKey(call.Name)) {
      foreach (var argument in call.Arguments)
        this.BindExpression(argument, scope);
      var proc = this.ResolveOverload(call.Name, call.Arguments)!;
      if (!proc.IsFunction) {
        this.Error(call.Position, $"SUB {call.Name} used as a function");
        return PbType.Integer;
      }
      // a UDT-returning FUNCTION returns through a hidden buffer (struct return); its call is valid only
      // as the right-hand side of an assignment (q = F(args)), which the AssignStmt path rewrites
      if (proc.HasSretParam) {
        this.Error(call.Position, $"FUNCTION {call.Name} returns a TYPE by value; assign its result to a variable (q = {call.Name}(...))");
        return proc.ReturnType ?? PbType.Integer;
      }
      this._model.CallBindings[call] = proc;
      this.RecordCodeOnlyLambdaArguments(proc, call.Arguments);
      this.NarrowArguments(proc, call.Arguments);
      if (call.Arguments.Any(a => a is NamedArgExpr))
        this.ReorderNamedArguments(call, proc, call.Arguments, call.Position);
      else if (call.Arguments.Count < proc.RequiredParameters || call.Arguments.Count > proc.VisibleParameterCount)
        this.Error(call.Position, $"FUNCTION {call.Name} expects {proc.VisibleParameterCount} argument(s), got {call.Arguments.Count}");
      return proc.ReturnType ?? PbType.Integer;
    }

    var argumentTypes = call.Arguments.Select(argument => this.BindExpression(argument, scope)).ToList();
    if (this.DeclareImplicitArray(call, argumentTypes, scope) is { } implicitArray) {
      this._model.VariableBindings[call] = implicitArray;
      return ((ArrayType)implicitArray.Type).Element;
    }
    return this.ErrorType(call.Position, $"unknown array or function {call.Name}");
  }

  /// <summary>
  /// Microsoft BASIC creates an array that is used without DIM on its first reference (#901): BASICA,
  /// GW-BASIC and every QuickBASIC release give it one dimension per subscript, each from OPTION BASE
  /// to 10, so <c>A(3) = 5</c> works with no DIM and <c>A(11)</c> is "Subscript out of range". It is
  /// reached only once the name failed as an array, an intrinsic and a FUNCTION, so those keep binding
  /// as they did. A string subscript cannot index anything and stays an error, and so does an FN name
  /// with no DEF FN: Microsoft BASIC reads every FN name as a user function. PowerBASIC refuses the
  /// reference instead, and keeps doing so here.
  /// </summary>
  private VariableSymbol? DeclareImplicitArray(CallOrIndexExpr call, IReadOnlyList<PbType> argumentTypes, Scope scope) {
    if (this._dialect.Family() != DialectFamily.Microsoft || argumentTypes.Count == 0
        || argumentTypes.Any(IsStringType) || call.Name.StartsWith("FN", StringComparison.OrdinalIgnoreCase)
        || this._model.Procedures.ContainsKey(call.Name) || this._model.Overloads.ContainsKey(call.Name))
      return null;
    var bounds = Enumerable.Repeat((this._optionBase, 10), argumentTypes.Count).ToList();
    var type = new ArrayType(this.TypeFromSuffixOrDefault(call.Name, call.Suffix), bounds, bounds.Count);
    var key = VariableKey(call.Name, call.Suffix, isArray: true);
    if (scope.Proc == null)
      return this._model.ModuleVariables[key] = new(call.Name, type, VariableStorage.Global) { IsImplicitArray = true };
    return scope.Proc.Variables[key] = new(call.Name, type, scope.Proc.IsStatic ? VariableStorage.Static : VariableStorage.Local) { IsImplicitArray = true };
  }

  /// <summary>
  /// Whether a catalog built-in is one in this dialect. A Microsoft dialect without it leaves the name
  /// to the program - its own FUNCTION, array or variable - exactly as the original compilers do. A name
  /// with a <see cref="LanguageFeature"/> gate that nothing of the program's claims still binds here, so
  /// the gate reports which release introduced it rather than an unknown name.
  /// <para>
  /// The pb36 bit intrinsics (<see cref="Intrinsics.IsBitIntrinsic"/>) are newer than every program
  /// written before them, so a procedure of the same name keeps its meaning in EVERY dialect, pb36
  /// included: a pb35 program with its own FUNCTION POPCNT compiles exactly as it did.
  /// </para>
  /// </summary>
  private bool IsIntrinsicHere(IntrinsicInfo intrinsic, string name) {
    var userProcedure = this._model.Overloads.ContainsKey(name) || this._model.Procedures.ContainsKey(name);
    if (Intrinsics.IsBitIntrinsic(intrinsic.Name))
      return !userProcedure;
    return this._dialect.HasIntrinsic(intrinsic.Name)
      || DialectFacts.IntrinsicGate(intrinsic.Name) is not null && !userProcedure;
  }

  /// <summary>FPU math intrinsics whose QB result precision follows the argument.</summary>
  private static readonly HashSet<string> _argTypedMath = new(StringComparer.OrdinalIgnoreCase) {
    "SQR", "SIN", "COS", "TAN", "ATN", "EXP", "LOG",
  };

  private PbType ReturnTypeOf(IntrinsicInfo intrinsic, PbType? firstArg) => intrinsic.Returns switch {
    // GW/BASICA's default math package narrows the argument and result to SINGLE. The optional
    // interpreter /D startup mode is not represented by selecting the default dialect.
    IntrinsicReturn.Ext when this.EffectiveDialect.IsGwBasica() && _argTypedMath.Contains(intrinsic.Name)
      => PbType.Single,
    // QB math functions return their argument's precision: SQR(2) prints the
    // SINGLE "1.414214", LOG(e#) the DOUBLE-rounded " 1 " (oracle-verified). The DOUBLE/SINGLE
    // return type makes codegen NARROW the extended FYL2X result to that precision before PRINT
    // (pb35 keeps it extended, printing 1 ULP off at 16 digits). EffectiveDialect honours $COMPAT so
    // a transpiled-to-pb35 program narrows identically to its source dialect.
    IntrinsicReturn.Ext when this.EffectiveDialect.Family() == DialectFamily.Microsoft && _argTypedMath.Contains(intrinsic.Name)
      => firstArg is ScalarType { IsFloat: true, ByteSize: >= 8 } or MbfType { IsDouble: true }
        ? PbType.Double : PbType.Single,
    IntrinsicReturn.Integer => PbType.Integer,
    IntrinsicReturn.Quad => PbType.Quad,
    IntrinsicReturn.Fix => PbType.Fix,
    IntrinsicReturn.Bcd => PbType.Bcd,
    IntrinsicReturn.Word => PbType.Word,
    IntrinsicReturn.Dword => PbType.Dword,
    IntrinsicReturn.Long => PbType.Long,
    IntrinsicReturn.Single => PbType.Single,
    IntrinsicReturn.Double => PbType.Double,
    IntrinsicReturn.Ext => PbType.Ext,
    IntrinsicReturn.String => PbType.String,
    // MatchArg: the argument's own type - a wide integer included, for the bit intrinsics that keep it
    _ => firstArg switch {
      MbfType mbf => mbf.IsDouble ? PbType.Double : PbType.Single,
      WideIntType wide => wide,
      _ => firstArg as ScalarType ?? PbType.Ext,
    },
  };

  private VariableSymbol? LookupVariable(string key, Scope scope) {
    if (scope.Proc != null) {
      if (scope.Proc.Variables.TryGetValue(key, out var local))
        return local;
      if (this._model.ModuleVariables.TryGetValue(key, out var shared) && shared.IsShared)
        return shared;
      return null;
    }
    return this._model.ModuleVariables.GetValueOrDefault(key);
  }

  private VariableSymbol? ResolveVariable(string name, TypeSuffix suffix, Scope scope, bool create, SourcePosition position = default) {
    // FUNCTION = expr assigns the result of the enclosing FUNCTION
    if (scope.Proc is { IsFunction: true } fnProc && name.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase))
      return fnProc.Variables.GetValueOrDefault(fnProc.Name);

    var key = VariableKey(name, suffix);
    var found = this.LookupVariable(key, scope);

    // a suffixed reference may also hit an AS-declared variable of the matching type
    if (found == null && suffix != TypeSuffix.None) {
      var bare = this.LookupVariable(name, scope);
      if (bare != null && Equals(bare.Type, this.TypeFromSuffixOrDefault(name, suffix)))
        found = bare;
    }

    // PB 3.6 nested procedure: a name resolving to the enclosing proc's scalar local
    // is captured - added as a BYREF parameter the call site fills with its address
    // (stack capture). First reference adds the param; later ones find it locally.
    if (found == null && scope is { CaptureFrom: { } outer, Proc: { } nested }
        && (outer.Variables.GetValueOrDefault(key) ?? (suffix == TypeSuffix.None ? null : outer.Variables.GetValueOrDefault(name))) is { Storage: VariableStorage.Local or VariableStorage.Static or VariableStorage.Parameter, IsArray: false } captured) {
      // PB 3.6 lambda: the captured outer variable becomes a closure-environment entry
      // reached through the env pointer (a lambda is called indirectly, so the
      // BYREF-parameter capture used by nested procs cannot work). Stage 1 is
      // stack-based: the env is the enclosing frame, so its stack LOCALs and BYVAL
      // PARAMETERS (both BP-relative cells) are captured this way.
      if (scope.CapturesByEnv) {
        if (!(captured.Storage == VariableStorage.Local
              || (captured.Storage == VariableStorage.Parameter && captured.ByVal)))
          return null; // STATIC/shared lives in DS (reachable directly); a BYREF param holds a pointer, not a value
        captured.IsCaptured = true; // its address escapes into the closure: keep it in memory, never fold/elide
        var capturedSym = new VariableSymbol(name, captured.Type, VariableStorage.Captured) { Offset = nested.Captures.Count };
        nested.Captures.Add(captured);
        nested.Variables[key] = capturedSym;
        nested.ClosureEnvPtr ??= new($"{nested.Name}$env", PbType.Dword, VariableStorage.Local);
        return capturedSym;
      }
      var param = new VariableSymbol(name, captured.Type, VariableStorage.Parameter) { ByVal = false };
      nested.Parameters.Add(param);
      nested.Variables[key] = param;
      this._nestedCaptures[nested].Add(captured);
      return param;
    }

    if (found != null || !create)
      return found;

    // BASIC implicit creation on first use
    var type = this.TypeFromSuffixOrDefault(name, suffix);
    var symbol = scope.Proc == null
      ? new VariableSymbol(name, type, VariableStorage.Global)
      : new VariableSymbol(name, type, scope.Proc.IsStatic ? VariableStorage.Static : VariableStorage.Local);
    if (scope.Proc != null)
      scope.Proc.Variables[key] = symbol;
    else
      this._model.ModuleVariables[key] = symbol;
    return symbol;
  }

  #endregion
}
