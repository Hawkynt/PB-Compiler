using System.Text;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Emit;

/// <summary>
/// Renders a bound program back to readable, PB 3.5-compatible PowerBASIC source - a "back-emitter"
/// that turns any dialect back into source the pb35 front end accepts and that runs identically.
/// <para>
/// Declarations and procedure signatures are taken from the original <see cref="CompilationUnit"/>
/// (faithful and complete - the binder routes TYPE/DECLARE/SUB out of the executable body); the
/// executable statements come from the bound <see cref="SemanticModel"/>, which is the post-splice
/// surface tree carrying the binder's own pb36-to-pb35 lowering in its side-tables
/// (<see cref="SemanticModel.Desugared"/>, <see cref="SemanticModel.DesugaredStatements"/>,
/// <see cref="SemanticModel.RewrittenIndex"/>, <see cref="SemanticModel.ResolvedConstants"/>,
/// <see cref="SemanticModel.ReorderedArguments"/>). Consulting those maps emits the desugared core
/// form, so a pb36 program is rendered in constructs pb35 understands. Any node not yet modelled
/// degrades to a <c>' [unsupported: ...]</c> comment rather than being dropped, so the output is
/// always complete.
/// </para>
/// </summary>
public sealed partial class PowerBasic35Emitter {

  private readonly StringBuilder _sb = new();
  private readonly SemanticModel _model;
  /// <summary>Whether REQUIRE is written (checked) at this point: $ERROR CONTRACTS, in source order.</summary>
  private bool _contractsOn = true;
  private readonly bool _contractsOnInProcedures;
  private readonly bool _singleFloatRuntime;
  private int _indent;
  private IReadOnlyDictionary<string, VariableSymbol>? _scopeVars;   // current scope's locals (a proc) for inferred-type lookup
  private Dictionary<string, string>? _nameRemap;                    // in-scope name rewrites (a renamed overload's result variable)

  /// <summary>The bound variable symbol for a name in the current scope (proc locals first, then module vars); arrays are keyed with a "()" suffix, so both keys are probed.</summary>
  private VariableSymbol? ScopeSymbol(string name)
    => this._scopeVars is { } v && (v.TryGetValue(name, out var s) || v.TryGetValue(name + "()", out s)) ? s
      : this._model.ModuleVariables.TryGetValue(name, out var m) || this._model.ModuleVariables.TryGetValue(name + "()", out m) ? m : null;

  /// <summary>
  /// Maps the compiler's internal name characters ($ namespace, @ generic, . member-mangle) to a
  /// pb35-valid identifier (letters/digits/underscore, letter-leading). A trailing $/@ is a
  /// type-suffix-style marker that is part of the name (STR$, HEX$, a string variable Foo$), so it is
  /// preserved - only $/@/. used as a prefix or infix (the synthesized names) are rewritten.
  /// </summary>
  private static string Id(string name) {
    var tail = name.Length > 0 && name[^1] is '$' or '@' ? name[^1].ToString() : "";
    var core = name[..(name.Length - tail.Length)];
    if (core.IndexOfAny(['$', '@', '.']) < 0)
      return name;
    var s = core.Replace('$', '_').Replace('@', '_').Replace('.', '_');
    return (char.IsLetter(s[0]) ? s : "S" + s) + tail;   // pb35 identifiers must start with a letter
  }

  // O25 pure-function folding: a foldable constant-argument call mapped to its computed result. When
  // supplied (the optimized decompilation), the call is emitted as the folded literal, so the source
  // shows what the optimizer yields (PRINT Cube(4) -> PRINT 64).
  private readonly IReadOnlyDictionary<CallOrIndexExpr, ConstantValue>? _folds;

  private PowerBasic35Emitter(SemanticModel model, IReadOnlyDictionary<CallOrIndexExpr, ConstantValue>? folds) {
    this._model = model;
    this._contractsOnInProcedures = Ir.IrLowering.ContractsArmedForProcedures(model);
    this._folds = folds;
    // The QB/PDS/TB families evaluate SINGLE-typed float expressions in single precision throughout;
    // pb35 keeps double/extended intermediates. When transpiling those dialects, narrow SINGLE-typed
    // observable values (CSNG) so the pb35 recompile prints the same precision. The PB family matches
    // pb35 already, so it gets no coercion (keeping pb35/pb36 round-trips exact).
    this._singleFloatRuntime = model.Dialect.Family() == DialectFamily.Microsoft || model.Dialect.IsTurboBasic();
  }

  /// <summary>
  /// Un-parses the whole program (declarations, main body, procedures) to PB 3.5 source. Pass
  /// <paramref name="folds"/> (from <c>OptPureFold.Analyze</c>) to show pure-function folding -
  /// foldable constant-argument calls are emitted as their computed literal.
  /// </summary>
  public static string Render(SemanticModel model, CompilationUnit unit, IReadOnlyDictionary<CallOrIndexExpr, ConstantValue>? folds = null) {
    var writer = new PowerBasic35Emitter(model, folds);
    writer.EmitProgram(unit);
    return writer.InGenuineForm(writer._sb.ToString());
  }

  // Capturing lambdas. pb35's delegate is a bare code pointer, so the environment cannot travel with
  // it, and the routed pb35 path keeps a data pointer out of shared storage, so the cell cannot hold
  // an address either. A STACK closure (captures by reference, cannot outlive its frame) therefore
  // moves each captured variable into a module-level cell that the enclosing procedure and the lambda
  // both name through SHARED - the variable itself, reset where its DIM stood (a BYVAL parameter is
  // copied in on entry). An ESCAPING closure snapshots by value, into a per-lambda cell written where
  // the closure is created. Faithful except under re-entry: a recursive activation of the enclosing
  // procedure shares the cell, where the native closure would see its own frame.
  private readonly Dictionary<VariableSymbol, string> _stackCells = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<ProcedureSymbol, List<string>> _snapshotCells = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<ProcedureSymbol, List<string>> _sharedCells = new(ReferenceEqualityComparer.Instance);
  private readonly List<(string Cell, PbType Type)> _cellDecls = [];
  private ProcedureSymbol? _currentProc;

  private void PlanCaptureCells() {
    var lambdas = this._model.LambdaProcs.Values.Distinct(ReferenceEqualityComparer.Instance).Cast<ProcedureSymbol>()
      .Where(l => l.Captures.Count > 0).ToList();
    void Share(ProcedureSymbol? proc, string cell) {
      if (proc is not null && !(this._sharedCells.TryGetValue(proc, out var list) ? list : this._sharedCells[proc] = []).Contains(cell))
        this._sharedCells[proc].Add(cell);
    }
    for (var n = 0; n < lambdas.Count; n++) {
      var lambda = lambdas[n];
      var enclosing = this._model.LambdaEnclosing.GetValueOrDefault(lambda);
      if (lambda.IsEscapingClosure) {
        var cells = lambda.Captures.Select(c => $"Scap{n + 1}_{Id(c.Name)}").ToList();
        this._snapshotCells[lambda] = cells;
        for (var i = 0; i < cells.Count; i++) {
          this._cellDecls.Add((cells[i], lambda.Captures[i].Type));
          Share(enclosing, cells[i]);
          Share(lambda, cells[i]);
        }
        continue;
      }
      foreach (var outer in lambda.Captures) {
        if (!this._stackCells.TryGetValue(outer, out var cell)) {
          // a module-level variable already is one: the lambda only has to name it SHARED
          cell = enclosing is null ? Id(outer.Name) : $"Scap_{Id(enclosing.Name)}_{Id(outer.Name)}";
          this._stackCells[outer] = cell;
          if (enclosing is not null)
            this._cellDecls.Add((cell, outer.Type));
        }
        Share(enclosing, cell);
        Share(lambda, cell);
      }
    }
  }

  private void EmitProgram(CompilationUnit unit) {
    this.PlanCaptureCells();
    // Emit a $COMPAT directive for every dialect whose runtime differs from pb35 (everything but the
    // pb35 family itself), so the pb35 recompile replicates that dialect's PRINT float formatting,
    // float-to-integer rounding, ^Z-on-close, 16-bit integer arithmetic and VAL radix wrapping - and
    // the executed output stays byte-identical. pb35/pb36 are the identity target, so they emit nothing.
    if (this._model.Dialect is not (Dialect.Pb35 or Dialect.Pb36))
      this.Line($"$COMPAT {this._model.Dialect.CanonicalName()}");

    // Declarations come from the surface unit (faithful), executable code from the bound model.
    // A name may have several definitions (pb36 overloading), so the decls are queued per name and
    // dequeued in source order - each overload's emitted body gets its own faithful signature.
    var procDecls = new Dictionary<string, Queue<Statement>>(StringComparer.OrdinalIgnoreCase);
    void Record(string name, Statement decl) => (procDecls.TryGetValue(name, out var q) ? q : procDecls[name] = new()).Enqueue(decl);
    var emittedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var statement in unit.Statements)
      switch (statement) {
        case TypeDecl { TypeParameters.Count: > 0 }: break;   // generic template - the monomorphized instances are emitted from model.Udts below
        // A layout-transformed TYPE (bit-fields, ALIGN, SIZE, explicit AT) does not match its surface
        // fields under pb35: emit the resolved layout (packed $bits containers, padding for the offsets)
        // so member access binds and LEN() agrees. Falls back to the surface form if it cannot be
        // expressed sequentially (overlapping AT offsets need union semantics).
        case TypeDecl t when IsLayoutTransformed(t) && this._model.Udts.TryGetValue(t.Name, out var rt) && this.WriteUdtTypeWithLayout(rt): emittedTypes.Add(t.Name); break;
        case TypeDecl t: this.WriteTypeDecl(t); emittedTypes.Add(t.Name); break;
        case UnionDecl u: this.WriteUnionDecl(u); emittedTypes.Add(u.Name); break;
        case EnumDecl e: this.WriteEnumDecl(e); break;
        case EquateStmt eq: this.WriteEquate(eq); break;   // %equates: folded out of MainBody, re-emit here
        case DefTypeStmt dt: this.WriteDefType(dt); break;                              // DEFINT/DEFQUD/...: consumed by the binder, re-emit here (affects default typing)
        case DeclareStmt d: this.WriteDeclare(d); break;
        case SubDecl s: Record(s.Name, s); break;
        case FunctionDecl f: Record(f.Name, f); break;
        case DefFnDecl df: Record(df.Name, df); break;
        default: break;   // executable / DIM / meta come from model.MainBody below
      }

    // Types the binder synthesized (monomorphized generics, generator enumerators, nullable/tuple
    // UDTs) have no surface declaration; emit them from the resolved type table so DIMs and lifted
    // bodies that reference them compile. Their fields include compiler backing fields ($state, ...).
    foreach (var (name, udt) in this._model.Udts)
      if (!this._model.IsStringNullable(udt) && emittedTypes.Add(name))   // STRING? is two variables, not a TYPE
        this.WriteUdtType(udt);

    // Synthesized UDT-typed locals (a FOR EACH enumerator $foreach1 : Squares) are created implicitly
    // by the binder with no surface DIM; declare them so member accesses bind to a real instance.
    this.EmitSynthesizedDims(this._model.ModuleVariables);
    foreach (var (cell, type) in this._cellDecls)
      this.Line($"DIM {cell} AS {StorageText(type)}");

    foreach (var statement in this._model.MainBody)
      this.WriteStatement(statement);

    foreach (var proc in this._model.ProcedureList) {
      if (proc.IsExternal)
        continue;
      var decl = procDecls.TryGetValue(proc.Name, out var q) && q.Count > 0 ? q.Dequeue() : null;
      if (decl is DefFnDecl df) {
        this.WriteDefFn(df);
        continue;
      }
      this.WriteProcedure(proc, decl);
    }

    // Delegate thunks discovered while emitting the bodies (a function called through a code pointer
    // is wrapped in a SUB with a trailing BYREF result, so it goes through pb35's CALL DWORD).
    for (var i = 0; i < this._thunkTargets.Count; i++)
      this.WriteThunk(this._thunkTargets[i]);

    // the helpers the sized integers used (INT8, QWORD, INT128..UINT512), and their storage TYPEs
    this.WriteSizedHelpers();
  }

  /// <summary>Emits a thunk SUB that adapts a function to the BYREF-result calling convention CALL DWORD uses.</summary>
  private void WriteThunk(ProcedureSymbol target) {
    var thunk = this._thunks[target.Name];
    var ps = target.Parameters.Take(target.VisibleParameterCount).ToList();
    var pars = ps.Select((p, i) => $"Sp{i} AS {TypeText(p.Type)}").ToList();
    var args = string.Join(", ", ps.Select((_, i) => $"Sp{i}"));
    this._sb.Append('\n');
    if (target.ReturnType is { } ret) {
      pars.Add($"Sresult AS {TypeText(ret)}");
      this.Line($"SUB {thunk}({string.Join(", ", pars)})");
      ++this._indent;
      this.Line($"Sresult = {Id(target.Name)}({args})");
      --this._indent;
    } else {
      this.Line($"SUB {thunk}({string.Join(", ", pars)})");
      ++this._indent;
      this.Line(args.Length > 0 ? $"{Id(target.Name)} {args}" : Id(target.Name));
      --this._indent;
    }
    this.Line("END SUB");
  }

  // ---- declarations -----------------------------------------------------------------------------

  private void WriteTypeDecl(TypeDecl t) {
    this._sb.Append('\n');
    this.Line($"TYPE {t.Name}");
    ++this._indent;
    foreach (var f in t.Fields)
      this.Line(this.FormatTypeField(f));
    // Property backing fields ($Prop) are appended by the binder after the declared fields; the lifted
    // accessors read and write them, so the pb35 TYPE has to carry them too (at the same offsets).
    if (this._model.Udts.TryGetValue(t.Name, out var resolved))
      foreach (var hidden in resolved.Fields.Where(field => field.Name.StartsWith('$')))
        this.Line($"{Id(hidden.Name)}{FieldDims(hidden)} AS {StorageText(hidden.Type)}");
    --this._indent;
    this.Line("END TYPE");
  }

  /// <summary>
  /// Declares synthesized (compiler-named) locals that have no surface DIM: a UDT-typed one so it binds
  /// to a real instance under pb35, and a scalar one (a tuple/destructure temp, a FOR EACH index) so it
  /// keeps the type the binder gave it instead of falling back to pb35's default SINGLE - which would
  /// silently round a LONG through 24 bits of mantissa.
  /// </summary>
  private void EmitSynthesizedDims(IEnumerable<KeyValuePair<string, VariableSymbol>> vars, ProcedureSymbol? proc = null) {
    var result = proc is { IsFunction: true } ? proc.Variables.GetValueOrDefault(proc.Name) : null;
    foreach (var (name, sym) in vars) {
      // a Microsoft-dialect array used without DIM: pb35 needs the DIM it implied, with the same bounds
      if (sym is { IsImplicitArray: true, Type: ArrayType { StaticBounds: { Count: > 0 } bounds } } && name.EndsWith("()", StringComparison.Ordinal)) {
        this._preDeclared.Add(sym);
        this.Line($"DIM {name[..^2]}({string.Join(", ", bounds.Select(b => $"{b.Lower} TO {b.Upper}"))})");
        continue;
      }
      if (sym.Storage is VariableStorage.Parameter or VariableStorage.Captured || sym.Type is ArrayType
          || ReferenceEquals(sym, result) || ReferenceEquals(sym, proc?.ClosureEnvPtr))
        continue;   // the function's own result, and a closure's env pointer (replaced by the capture cells)
      if (sym.Type is UdtType ? name.IndexOfAny(['$', '@', '.']) < 0 : !IsSynthesizedName(name))
        continue;
      this._preDeclared.Add(sym);
      var keyword = sym.Storage == VariableStorage.Static ? "STATIC" : "DIM";
      var shared = sym.IsShared && SemanticModel.IsStringNullablePart(name) ? "SHARED " : "";
      this.Line($"{keyword} {Id(name)} AS {shared}{StorageText(sym.Type)}");
    }
  }

  // synthesized variables already declared at the top of the current scope: a binder-made DIM of the
  // same variable in the body (a REDUCE's $iterator) must not declare it twice
  private readonly HashSet<VariableSymbol> _preDeclared = new(ReferenceEqualityComparer.Instance);

  /// <summary>A compiler-generated name: the $-prefixed hidden namespace, or a mangled @ generic/. member name.</summary>
  private static bool IsSynthesizedName(string name)
    => name.Length > 1 && (name[0] == '$' || name[..^1].IndexOf('@') >= 0);

  /// <summary>Emits a resolved (synthesized or monomorphized) UDT as a pb35 TYPE block, with sanitized field names.</summary>
  private void WriteUdtType(UdtType u) {
    this._sb.Append('\n');
    this.Line($"{(u.IsUnion ? "UNION" : "TYPE")} {Id(u.Name)}");
    ++this._indent;
    foreach (var fld in u.Fields)
      this.Line($"{Id(fld.Name)}{FieldDims(fld)} AS {StorageText(fld.Type)}");
    --this._indent;
    this.Line(u.IsUnion ? "END UNION" : "END TYPE");
  }

  /// <summary>An array field's dimensions with their own lower bounds (items(1 TO 8)), so subscripts keep meaning what they did.</summary>
  private static string FieldDims(UdtField field)
    => field.Bounds is { Count: > 0 } bounds
      ? "(" + string.Join(", ", bounds.Select(b => b.Lower == 0 ? $"{b.Upper}" : $"{b.Lower} TO {b.Upper}")) + ")"
      : field.ElementCount > 1 ? $"({field.ElementCount - 1})" : "";

  /// <summary>A TYPE whose pb35 layout differs from its surface fields: bit-fields, ALIGN/SIZE padding, or explicit AT offsets.</summary>
  private static bool IsLayoutTransformed(TypeDecl t)
    => t.Alignment > 0 || t.ExplicitSize != null || t.Fields.Any(f => f.BitWidth > 0 || f.ExplicitOffset != null);

  // AT-overlay member paths: (udtName, member) -> the rewritten access path through the union view
  // (v.lo -> v.Sv1.lo), filled when an overlapping layout is emitted as a UNION of view TYPEs.
  private readonly Dictionary<(string Udt, string Member), string> _memberPaths = new();

  /// <summary>
  /// Emits a layout-transformed TYPE as its RESOLVED layout. Non-overlapping fields are placed by
  /// their resolved byte offset with explicit <c>STRING * n</c> padding for the gaps (bit-field
  /// containers, ALIGN padding, non-overlapping AT). OVERLAPPING fields (an AT-overlay view) emit a
  /// UNION whose branches are helper view TYPEs - each branch a maximal non-overlapping run, padded
  /// to its offsets - and member accesses are rewritten through the view (<c>v.lo</c> becomes
  /// <c>v.Sv1.lo</c>), reproducing the exact byte layout under pb35.
  /// </summary>
  private bool WriteUdtTypeWithLayout(UdtType u) {
    var fields = u.Fields.OrderBy(f => f.Offset).ToList();
    var overlaps = false;
    for (var i = 1; i < fields.Count && !overlaps; ++i)
      overlaps = fields[i].Offset < fields[i - 1].Offset + fields[i - 1].TotalSize;
    if (!overlaps) {
      this.EmitSequentialLayout(Id(u.Name), fields, u.Size);
      return true;
    }

    // partition the fields into non-overlapping branches (greedy: first branch that has room)
    var branches = new List<(List<UdtField> Fields, int End)>();
    foreach (var fld in fields) {
      var idx = branches.FindIndex(b => fld.Offset >= b.End);
      if (idx < 0) {
        branches.Add(([fld], fld.Offset + fld.TotalSize));
      } else {
        branches[idx].Fields.Add(fld);
        branches[idx] = (branches[idx].Fields, fld.Offset + fld.TotalSize);
      }
    }

    // each branch becomes a view TYPE; the union then holds one member per view
    var unionMembers = new List<string>();
    for (var b = 0; b < branches.Count; ++b) {
      var view = $"{Id(u.Name)}__v{b + 1}";
      var member = $"Sv{b + 1}";
      this.EmitSequentialLayout(view, branches[b].Fields, branches[b].End);
      unionMembers.Add($"{member} AS {view}");
      foreach (var fld in branches[b].Fields)
        this._memberPaths[(u.Name, fld.Name)] = $"{member}.{Id(fld.Name)}";
    }

    this._sb.Append('\n');
    this.Line($"UNION {Id(u.Name)}");
    ++this._indent;
    foreach (var member in unionMembers)
      this.Line(member);
    --this._indent;
    this.Line("END UNION");
    return true;
  }

  /// <summary>Emits one sequential TYPE with STRING*n padding so each field lands at its resolved offset.</summary>
  private void EmitSequentialLayout(string name, IReadOnlyList<UdtField> fields, int totalSize) {
    var cursor = 0; var pad = 0;
    var lines = new List<string>();
    foreach (var fld in fields) {
      if (fld.Offset > cursor)
        lines.Add($"Spad{++pad} AS STRING * {fld.Offset - cursor}");
      lines.Add($"{Id(fld.Name)}{FieldDims(fld)} AS {StorageText(fld.Type)}");
      cursor = fld.Offset + fld.TotalSize;
    }
    if (totalSize > cursor)
      lines.Add($"Spad{++pad} AS STRING * {totalSize - cursor}");

    this._sb.Append('\n');
    this.Line($"TYPE {name}");
    ++this._indent;
    foreach (var line in lines)
      this.Line(line);
    --this._indent;
    this.Line("END TYPE");
  }

  private void WriteUnionDecl(UnionDecl u) {
    this._sb.Append('\n');
    this.Line($"UNION {u.Name}");
    ++this._indent;
    foreach (var f in u.Fields)
      this.Line(this.FormatTypeField(f));
    --this._indent;
    this.Line("END UNION");
  }

  private string FormatTypeField(TypeField f) {
    var bounds = f.ArrayBounds is { Count: > 0 } ? "(" + this.FormatBounds(f.ArrayBounds) + ")" : "";
    return $"{f.Name}{bounds} AS {this.TypeNameText(f.Type)}";
  }

  // ENUM has no pb35 equivalent; the binder folds member references to literals (ResolvedConstants)
  // and the enum name to an integer type (EnumTypes), so the equates below are documentary only. They
  // are prefixed with the enum name (%Color_Red, not %Red) so two enums that share a member name do
  // not collide as duplicate equates under pb35.
  private void WriteEnumDecl(EnumDecl e) {
    this._sb.Append('\n');
    this.Line($"' ENUM {e.Name} (folded to integer constants below)");
    foreach (var (name, _) in e.Members)
      if (this._model.EnumMembers.TryGetValue(name, out var value))
        this.Line($"%{e.Name}_{name} = {value}");
  }

  private void WriteEquate(EquateStmt eq) {
    // Emit the binder's FOLDED value rather than re-parsing the expression: it is the constant the
    // source dialect actually used, so it reproduces dialect-specific constant-folding quirks (PB 3.0
    // folds %K = -20-4 to -16, not -24) and is exact under the pb35 recompile.
    if (this._model.Equates.TryGetValue(eq.Name, out var value)) {
      var text = value.Text is { } s ? "\"" + s.Replace("\"", "\"\"") + "\""
        : value.Float is { } f ? FormatFloat(f)
        : value.Integer is { } i ? i.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : this.Expr(eq.Value);
      this.Line($"%{eq.Name} = {text}");
      return;
    }
    this.Line($"%{eq.Name} = {this.Expr(eq.Value)}");
  }

  private void WriteDeclare(DeclareStmt d) {
    this._recordParameters = RecordParametersOf(this._model.Procedures.GetValueOrDefault(d.Name));
    if (d.IsFunction && IsWideBuiltin(d.ReturnType)) {   // a wide result travels in a trailing BYREF parameter
      var wide = (d.Parameters ?? []).Select(this.FormatParam).Append($"{_wideResult} AS {this.TypeNameText(d.ReturnType!)}");
      this.Line($"DECLARE SUB {d.Name}({string.Join(", ", wide)})");
      return;
    }
    var ret = d.ReturnType is { } rt ? $" AS {this.TypeNameText(rt)}" : "";
    var pars = d.Parameters is { } ps ? "(" + string.Join(", ", ps.Select(this.FormatParam)) + ")" : "";
    var name = d.IsFunction && this._model.Procedures.TryGetValue(d.Name, out var proc) && this.ShadowsPb35Intrinsic(proc)
      ? this.OverloadName(proc) : d.Name;
    this.Line($"DECLARE {(d.IsFunction ? "FUNCTION" : "SUB")} {name}{Suffix(d.Suffix)}{pars}{ret}");
  }

  private void WriteDefFn(DefFnDecl df) {
    this._recordParameters = [];
    var pars = df.Parameters is { Count: > 0 } ? "(" + string.Join(", ", df.Parameters.Select(this.FormatParam)) + ")" : "";
    var name = df.Name.StartsWith("FN", StringComparison.OrdinalIgnoreCase) ? df.Name : "FN" + df.Name;   // the FN prefix is part of the name
    name += Suffix(df.Suffix);                                                                               // and so is the type suffix
    if (df.Body is { } expr) {
      this.Line($"DEF {name}{pars} = {this.Expr(expr)}");
      return;
    }
    this._sb.Append('\n');
    this.Line($"DEF {name}{pars}");
    ++this._indent;
    foreach (var s in df.BlockBody ?? [])
      this.WriteStatement(s);
    --this._indent;
    this.Line("END DEF");
  }

  private void WriteProcedure(ProcedureSymbol proc, Statement? decl) {
    this._contractsOn = this._contractsOnInProcedures;   // a procedure starts from the module's final $ERROR state
    this._sb.Append('\n');
    var name = this.OverloadName(proc);   // overloaded definitions get distinct pb35 names

    // A function returning a UDT/tuple by value is lowered to a SUB taking the result buffer as a
    // trailing BYREF parameter (pb35 has no by-value UDT return); the call site already passes the
    // buffer. The body assigns the result through the function name, so remap that to the buffer.
    string? sretRemap = null;
    string kind, header;
    this._recordParameters = RecordParametersOf(proc);
    var keeps = proc.IsStatic ? " STATIC" : "";   // before the AS clause; PBC takes it nowhere else
    if (proc.HasSretParam) {
      var sret = proc.Parameters[^1];
      sretRemap = Id(sret.Name);
      kind = "SUB";
      header = $"SUB {name}({string.Join(", ", proc.Parameters.Select(this.FormatParamSymbol))}){keeps}";
    } else if (proc.IsFunction && proc.ReturnType is WideIntType wideResult) {
      // pb35 has no FUNCTION returning a TYPE: a wide result is written through a trailing BYREF
      // parameter, which every call site passes (see ComputeWideOperation)
      sretRemap = _wideResult;
      kind = "SUB";
      header = $"SUB {name}({this.WideResultParameters(decl, proc, wideResult)}){keeps}";
    } else {
      kind = proc.IsFunction ? "FUNCTION" : "SUB";
      header = decl switch {
        SubDecl s => $"SUB {name}({string.Join(", ", s.Parameters.Select(this.FormatParam))}){keeps}",
        FunctionDecl f => $"FUNCTION {name}{Suffix(f.Suffix)}({string.Join(", ", f.Parameters.Select(this.FormatParam))}){keeps}" + (f.ReturnType is { } rt ? $" AS {this.TypeNameText(rt)}" : ""),
        _ => this.HeaderFromSymbol(proc),   // synthesized procs (lambdas, generics, lifted members) have no unit decl
      };
    }
    this.Line(header);
    ++this._indent;
    var savedScope = this._scopeVars;
    var savedRemap = this._nameRemap;
    this._scopeVars = proc.Variables;
    var savedProc = this._currentProc;
    this._currentProc = proc;
    if (this._sharedCells.TryGetValue(proc, out var cellsUsed))
      this.Line($"SHARED {string.Join(", ", cellsUsed)}");
    this.CopyRecordParameters(proc);
    var bodyStart = this._sb.Length;
    foreach (var parameter in proc.Parameters)   // a captured BYVAL parameter lives in its cell from entry on
      if (this._stackCells.TryGetValue(parameter, out var parameterCell))
        this.Line($"{parameterCell} = {Id(parameter.Name)}");
    this.EmitSynthesizedDims(proc.Variables, proc);   // synthesized locals need an explicit pb35 DIM
    // The function result is assigned in the body through the function name (or, for a lifted TYPE
    // member, through its ResultName - e.g. a PROPERTY GET assigns "Size"; or, for an sret function,
    // through the result buffer). When the emitted name differs (sanitized "." names, renamed
    // overloads, the sret buffer), remap those result references so the store hits the right target.
    this._nameRemap = null;
    Dictionary<string, string> remap = new(StringComparer.OrdinalIgnoreCase);
    var resultTarget = sretRemap ?? name;
    if (resultTarget != proc.Name) remap[proc.Name] = resultTarget;
    if (proc.ResultName is { } rn && rn != resultTarget) remap[rn] = resultTarget;
    if (sretRemap is not null) remap["FUNCTION"] = sretRemap;   // FUNCTION = (a, b) / FUNCTION.Item1 = ... store into the buffer too
    if (remap.Count > 0 && (proc.IsFunction || proc.HasSretParam)) this._nameRemap = remap;
    var savedOnError = this._currentOnError;
    this._currentOnError = "0";   // error handlers are per-procedure - a module-level trap is not in scope here
    var savedWide = this._inWideFunction;
    this._inWideFunction = proc is { IsFunction: true, HasSretParam: false, ReturnType: WideIntType };
    foreach (var statement in proc.Body!)
      this.WriteStatement(statement);
    this._inWideFunction = savedWide;
    if (kind == "FUNCTION")
      this.ReadResultFromLocal(bodyStart, name, proc);
    this._currentOnError = savedOnError;
    this._nameRemap = savedRemap;
    this._scopeVars = savedScope;
    this._currentProc = savedProc;
    --this._indent;
    this.Line($"END {kind}");
  }

  private string HeaderFromSymbol(ProcedureSymbol proc) {
    var visible = proc.VisibleParameterCount;
    var pars = string.Join(", ", proc.Parameters.Take(visible).Select(this.FormatParamSymbol));
    var ret = proc.IsFunction && proc.ReturnType is { } rt ? $" AS {StorageText(rt)}" : "";
    return $"{(proc.IsFunction ? "FUNCTION" : "SUB")} {Id(proc.Name)}({pars}){(proc.IsStatic ? " STATIC" : "")}{ret}";   // lifted members / lambdas have $/. names
  }

  // PB 3.5 has no BYREF: a parameter without BYVAL or SEG is one. Nor does it pass a TYPE by value, so
  // such a parameter arrives under another name and the procedure copies it (CopyRecordParameters).
  private string FormatParam(Parameter p) {
    var record = p.ByVal && this._recordParameters.Contains(p.Name);
    var prefix = p.ByVal && !IsWideBuiltin(p.Type) && !record ? "BYVAL " : p.Seg ? "SEG " : "";
    var arr = p.IsArray ? "()" : "";
    var name = record ? p.Name + _recordArgument : p.Name;
    return p.Type is { } t
      ? $"{prefix}{name}{arr} AS {this.TypeNameText(t)}"
      : $"{prefix}{name}{Suffix(p.Suffix)}{arr}";
  }

  private const string _recordArgument = "_arg";

  /// <summary>The parameters of the declaration being written that take a record by value.</summary>
  private HashSet<string> _recordParameters = [];

  private static HashSet<string> RecordParametersOf(ProcedureSymbol? proc)
    => proc is null ? [] : proc.Parameters.Where(IsRecordByValue).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

  private static bool IsRecordByValue(VariableSymbol p) => p is { ByVal: true, Type: UdtType };

  /// <summary>Declares each record a procedure takes by value as a local, and copies the argument into it.</summary>
  private void CopyRecordParameters(ProcedureSymbol proc) {
    foreach (var parameter in proc.Parameters.Where(IsRecordByValue)) {
      this.Line($"DIM {Id(parameter.Name)} AS LOCAL {StorageText(parameter.Type)}");
      this.Line($"{Id(parameter.Name)} = {Id(parameter.Name)}{_recordArgument}");
    }
  }

  private string FormatParamSymbol(VariableSymbol p) {
    // a wide value cannot cross BYVAL in pb35: the caller hands a BYVAL wide parameter its own copy
    var record = IsRecordByValue(p);
    var prefix = p.ByVal && p.Type is not WideIntType && !record ? "BYVAL " : p.Seg ? "SEG " : "";
    return p.Type is ArrayType a
      ? $"{prefix}{Id(p.Name)}() AS {StorageText(a.Element)}"
      : $"{prefix}{Id(p.Name)}{(record ? _recordArgument : "")} AS {StorageText(p.Type)}";
  }

  // ---- statements -------------------------------------------------------------------------------

  private readonly Dictionary<Expression, string> _exprSubst = new(ReferenceEqualityComparer.Instance);
  private int _tempCounter;
  // the lexically current ON ERROR target ("0" = none): TRY reconstructions restore THIS handler on
  // their exit edges (mirroring the codegen, which saves and re-arms the handler active at TRY entry)
  // so a re-raise after FINALLY still reaches a previously armed trap instead of turning fatal.
  private string _currentOnError = "0";
  // code-pointer / delegate thunks: a function called through a pointer is wrapped in a SUB that takes
  // its arguments and a trailing BYREF result, so the call can go through pb35's CALL DWORD (which has
  // no function-result form). Keyed by target procedure name; emitted after the procedures.
  private readonly Dictionary<string, string> _thunks = new(StringComparer.OrdinalIgnoreCase);
  private readonly List<ProcedureSymbol> _thunkTargets = [];

  // A generator's TRY around a YIELD is flattened by the binder into handler plumbing: arm the catch
  // label, restore the caller's handler at each suspension, re-arm on resume. In pb35 the catch label
  // is entered in handler mode, so it saves ERR and leaves with RESUME (a YIELD from handler mode
  // would leave it unbalanced); the catch code then reads the saved code until the join label the
  // normal path jumps over it to.
  private readonly HashSet<string> _generatorCatchLabels = new(StringComparer.OrdinalIgnoreCase);
  private string? _generatorCatchEnd;
  private Statement? _previousStatement;

  private void WriteStatement(Statement statement) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.WriteStatement(statement));
      return;
    }
    this.WriteStatementOuter(statement);
    this._previousStatement = statement;
  }

  private void WriteGeneratorLabel(LabelStmt label) {
    if (this._generatorCatchEnd is { } end && label.Name.Equals(end, StringComparison.OrdinalIgnoreCase)) {
      this._errAlias = null;
      this._generatorCatchEnd = null;
    }
    this.LineNoIndent($"{Id(label.Name)}:");
    if (!this._generatorCatchLabels.Contains(label.Name))
      return;
    // STATIC, so a YIELD inside the CATCH does not lose it: MoveNext returns and is called again
    var saved = $"{Id(label.Name)}err";
    this.Line($"STATIC {saved} AS INTEGER");
    this.Line($"{saved} = ERR");
    this.Line($"RESUME {Id(label.Name)}r");
    this.LineNoIndent($"{Id(label.Name)}r:");
    this._errAlias = saved;
    this._generatorCatchEnd = this._previousStatement is GotoStmt skip ? skip.Target : null;
  }

  private void WriteStatementOuter(Statement statement) {
    // statement-level desugar (member-call statement, property-set assignment): emit the core form
    if (this._model.DesugaredStatements.TryGetValue(statement, out var lowered)) {
      this.WriteStatement(lowered);
      return;
    }
    // INT8 / QWORD / wide forms (a wide assignment computes straight into its target)
    if (this.TryWriteSizedStatement(statement)) {
      this.EndSizedStatement();
      return;
    }
    // n <<= k (n = n << k) is the pb35 SHIFT/ROTATE statement itself: no temp needed
    if (this.TryWriteInPlaceShift(statement))
      return;
    // Value-position constructs with no pb35 expression form (a ternary IfExpr, a function called
    // through a code pointer) are hoisted to a temp computed before this statement, then substituted
    // at their use site.
    var hoisted = this.HoistComplex(statement);
    if (hoisted is { Count: > 0 }) {
      this.WriteStatementCore(statement);
      foreach (var h in hoisted)
        this._exprSubst.Remove(h);
      this.EndSizedStatement();
      return;
    }
    this.WriteStatementCore(statement);
  }

  /// <summary>Drops the substitutions a sized statement's operands made (see PrepareNarrow).</summary>
  private void EndSizedStatement() {
    foreach (var h in this._sizedHoisted)
      this._exprSubst.Remove(h);
    this._sizedHoisted.Clear();
  }

  /// <summary>Hoists value-position ternaries and code-pointer calls out of a statement's own expressions; returns the substituted nodes (to clear afterward).</summary>
  private List<Expression>? HoistComplex(Statement statement) {
    if (statement is CallStmt call)
      this.RegisterWideArguments(call, this.CallArguments(call, call.Arguments));
    List<Expression>? top = null;
    foreach (var e in DirectExpressions(statement))
      this.CollectHoistable(e, ref top);
    if (top is null)
      return null;
    var hoisted = new List<Expression>();
    foreach (var node in top)
      this.HoistNode(node, hoisted);
    return hoisted;
  }

  /// <summary>Hoists one value-position construct into a temp (its own hoistable operands first), recording every substituted node.</summary>
  private void HoistNode(Expression node, List<Expression> hoisted) {
    hoisted.Add(node);
    if (this.IsWideHoist(node)) {
      this.HoistWide(node);
      return;
    }
    {
      if (node is OutcomePropagationExpr propagation) {
        // Fetch()? : materialize the Outcome, return its error code from the enclosing Outcome
        // FUNCTION (a SUB with a result buffer here) on failure, and use the payload otherwise
        var (materialize, error, setError, value) = this._model.OutcomePropagations[propagation];
        this.WriteStatement(materialize);
        this.Line($"IF {this.Expr(error)} <> 0 THEN");
        ++this._indent;
        this.WriteStatement(setError);
        this.WriteOuterJump(new ExitStmt(propagation.Position, ExitKind.Sub));
        --this._indent;
        this.Line("END IF");
        this._exprSubst[node] = this.Expr(value);
        return;
      }
      if (this._model.NullableUnwrapChecks.TryGetValue(node, out var hasValue)) {
        // pb36 nullable auto-unwrap: an empty nullable is error 5, checked before the statement reads it
        var read = this.Expr(node);
        this.Line($"IF NOT ({this.Expr(hasValue)}) THEN ERROR 5");
        this._exprSubst[node] = read;
        return;
      }
      if (node is LambdaExpr lambda) {
        // escaping closure creation: snapshot each captured value into the lambda's cells
        var lifted = this._model.LambdaProcs[lambda];
        var cells = this._snapshotCells[lifted];
        for (var i = 0; i < cells.Count; i++)
          this.Line($"{cells[i]} = {this.Expr(new NameExpr(lambda.Position, lifted.Captures[i].Name, TypeSuffix.None))}");
        this._exprSubst[node] = $"CODEPTR32({this.GetThunk(lifted)})";
        return;
      }
      if (node is BinaryExpr shift && IsShiftOrRotate(shift.Op)) {
        // operands are evaluated before the shift, so their own hoistables go first (nested shifts)
        List<Expression>? inner = null;
        this.CollectHoistable(shift.Left, ref inner);
        this.CollectHoistable(shift.Right, ref inner);
        foreach (var operand in inner ?? [])
          this.HoistNode(operand, hoisted);
        this._exprSubst[node] = this.WriteShiftTemp(shift);
        return;
      }
      if (this.IsBitIntrinsicHoist(node)) {
        // pb36 bit intrinsic: its operands' own hoistables first, then the helper call(s)
        var bitCall = (CallOrIndexExpr)node;
        List<Expression>? inner = null;
        foreach (var argument in bitCall.Arguments)
          if (!this._model.BitTypeArguments.Contains(argument))
            this.CollectHoistable(argument, ref inner);
        foreach (var operand in inner ?? [])
          this.HoistNode(operand, hoisted);
        this._exprSubst[node] = this.WriteBitIntrinsic(bitCall);
        return;
      }
      var temp = "pbtmp" + (++this._tempCounter);
      if (IsSegmentedPeek(node)) {
        // PEEK(seg:offset) has no inline pb35 form: the read runs into a result temp between a switch
        // to the segment and a switch back to the program's DEF SEG (see WriteInSegment)
        var peek = (CallOrIndexExpr)node;
        List<Expression>? inner = null;
        foreach (var argument in peek.Arguments)
          this.CollectHoistable(argument, ref inner);
        foreach (var operand in inner ?? [])
          this.HoistNode(operand, hoisted);
        this.WriteInSegment(peek.Arguments, operands => {
          this.Line($"DIM {temp} AS {TypeText(this.LoweredType(peek))}");
          this.Line($"{temp} = {peek.Name}{Suffix(peek.Suffix)}({operands[1]})");
        });
        this._exprSubst[node] = temp;
        return;
      }
      if (node is IfExpr ife) {
        this.Line($"DIM {temp} AS {TypeText(this._model.TypeOf(ife))}");
        this.Line($"IF {this.Expr(ife.Condition)} THEN");
        ++this._indent; this.Line($"{temp} = {this.Expr(ife.WhenTrue)}"); --this._indent;
        this.Line("ELSE");
        ++this._indent; this.Line($"{temp} = {this.Expr(ife.WhenFalse)}"); --this._indent;
        this.Line("END IF");
      } else {   // a code-pointer call: materialize args into BYREF temps and a result temp, CALL DWORD
        var call = (CallOrIndexExpr)node;
        var sig = this._model.ProcPtrCalls[call];
        var argTemps = new List<string>();
        for (var i = 0; i < call.Arguments.Count; i++) {
          var at = "pbtmp" + (++this._tempCounter);
          this.Line($"DIM {at} AS {TypeText(i < sig.ParameterTypes.Count ? sig.ParameterTypes[i] : PbType.Long)}");
          this.Line($"{at} = {this.Expr(call.Arguments[i])}");
          argTemps.Add(at);
        }
        this.Line($"DIM {temp} AS {TypeText(sig.ReturnType ?? PbType.Long)}");
        argTemps.Add(temp);
        this.Line($"CALL DWORD {Id(call.Name)}{PointerArguments(string.Join(", ", argTemps))}");   // result written into the trailing BYREF temp
      }
      this._exprSubst[node] = temp;
    }
  }

  /// <summary>Writes <c>v = v OP k</c> (a shift/rotate of a variable into itself) as the pb35 statement on <c>v</c>.</summary>
  private bool TryWriteInPlaceShift(Statement statement) {
    if (statement is not AssignStmt assign)
      return false;
    var value = this._model.Desugared.TryGetValue(assign.Value, out var d) ? d : assign.Value;
    if (value is not BinaryExpr shift || !IsShiftOrRotate(shift.Op) || !Equals(this.LoweredType(assign.Target), this.LoweredType(shift)))
      return false;
    List<Expression>? nested = null;
    this.CollectHoistable(shift.Right, ref nested);
    var target = this.RawExpr(assign.Target);
    if (nested is not null || this.RawExpr(shift.Left) != target)
      return false;
    this.WriteShiftStatement(target, shift.Op, this.Expr(shift.Right), this.LoweredType(shift), this.ConstInt(shift.Right) is not null);
    return true;
  }

  /// <summary>The capture cell a name stands for: a captured variable inside its lambda, or the captured local itself in the enclosing procedure.</summary>
  private string? CaptureCellOf(NameExpr x) {
    if (this._stackCells.Count == 0 && this._snapshotCells.Count == 0)
      return null;
    var symbol = this.ScopeSymbol(x.Name + Suffix(x.Suffix)) ?? this.ScopeSymbol(x.Name);
    if (symbol is null)
      return null;
    if (symbol.Storage == VariableStorage.Captured && this._currentProc is { } lambda && symbol.Offset < lambda.Captures.Count)
      return this._snapshotCells.TryGetValue(lambda, out var snapshot) ? snapshot[symbol.Offset]
        : this._stackCells.GetValueOrDefault(lambda.Captures[symbol.Offset]);
    return this._stackCells.TryGetValue(symbol, out var cell) && this._currentProc is not null ? cell : null;
  }

  private static bool IsShiftOrRotate(BinaryOp op)
    => op is BinaryOp.ShiftLeft or BinaryOp.ShiftRightArith or BinaryOp.ShiftRightLogical or BinaryOp.RotateLeft or BinaryOp.RotateRight;

  /// <summary>
  /// A pb36 shift/rotate operator has no pb35 expression form, but pb35 has the statements: SHIFT
  /// LEFT/RIGHT (logical) and ROTATE LEFT/RIGHT, at the variable's own width. So the operator becomes
  /// a temp of the operand's type, the statement on it, and the temp in the expression. An arithmetic
  /// right shift of a signed value is the logical shift of its complement, complemented back.
  /// </summary>
  private string WriteShiftTemp(BinaryExpr shift) {
    var temp = "pbtmp" + (++this._tempCounter);
    var type = this.LoweredType(shift);
    // an INT8 shifts and rotates at 8 bits: its pattern in a BYTE, read back as the signed value
    this.Line($"DIM {temp} AS {StorageText(type)}");
    this.Line($"{temp} = {this.ValueAs(shift.Left, type)}");
    this.WriteShiftStatement(temp, shift.Op, this.Expr(shift.Right), type, this.ConstInt(shift.Right) is not null);
    return IsSByte(type) ? $"{this.Need("S8")}({temp})" : temp;
  }

  /// <summary>Emits the pb35 statement(s) that apply <paramref name="op"/> to the variable <paramref name="target"/> in place.</summary>
  private void WriteShiftStatement(string target, BinaryOp op, string count, PbType type, bool constantCount) {
    if (type is ScalarType { IsFloat: false, ByteSize: 8 } wide64
        && (!constantCount || op == BinaryOp.ShiftRightArith && wide64.Signed)) {
      // the 8086 back end shifts a QUAD only by a constant, and cannot keep one across the IF that
      // brings the sign down: those go through the word helper
      var (helper, kind) = op switch {
        BinaryOp.ShiftLeft => ("U64Sh", 0),
        BinaryOp.ShiftRightArith when wide64.Signed => ("U64Sh", 1),
        BinaryOp.RotateLeft => ("U64Rot", 0),
        BinaryOp.RotateRight => ("U64Rot", 1),
        _ => ("U64Sh", 2),
      };
      this.Line($"{target} = {this.Need(helper)}({target}, {count}, {kind})");
      return;
    }
    if (op is BinaryOp.RotateLeft or BinaryOp.RotateRight && !constantCount && type is ScalarType { IsFloat: false } rotated) {
      this.WriteRotateByShifts(target, op, count, rotated);
      return;
    }
    if (op == BinaryOp.ShiftRightArith && IsSByte(type)) {
      // the BYTE holds the pattern: a negative value is above 127, and 255 - x is its complement
      this.Line($"IF {target} > 127 THEN");
      ++this._indent;
      this.Line($"{target} = 255 - {target}");
      this.Line($"SHIFT RIGHT {target}, {count}");
      this.Line($"{target} = 255 - {target}");
      --this._indent;
      this.Line("ELSE");
      ++this._indent;
      this.Line($"SHIFT RIGHT {target}, {count}");
      --this._indent;
      this.Line("END IF");
      return;
    }
    if (op == BinaryOp.ShiftRightArith && type is ScalarType { Signed: true }) {
      this.Line($"IF {target} < 0 THEN");
      ++this._indent;
      this.Line($"{target} = NOT {target}");
      this.Line($"SHIFT RIGHT {target}, {count}");
      this.Line($"{target} = NOT {target}");
      --this._indent;
      this.Line("ELSE");
      ++this._indent;
      this.Line($"SHIFT RIGHT {target}, {count}");
      --this._indent;
      this.Line("END IF");
      return;
    }
    var statement = op switch {
      BinaryOp.ShiftLeft => "SHIFT LEFT",
      BinaryOp.RotateLeft => "ROTATE LEFT",
      BinaryOp.RotateRight => "ROTATE RIGHT",
      _ => "SHIFT RIGHT",   // logical, and arithmetic of an unsigned value (no sign to keep)
    };
    this.Line($"{statement} {target}, {count}");
  }

  /// <summary>
  /// Shifts with an exact arithmetic equivalent stay in the expression, which keeps bit-field code
  /// readable: a constant right shift of an UNSIGNED value is an integer division (a bit-field read),
  /// and a constant left shift of a value masked so that nothing reaches the sign bit is a multiply
  /// (a bit-field write). Anything else needs the statement form.
  /// </summary>
  private bool HasPureShiftForm(BinaryExpr shift) {
    if (this.ConstInt(shift.Right) is not { } k || k is < 0 or >= 31)
      return false;
    var type = this.LoweredType(shift);
    if (shift.Op is BinaryOp.ShiftRightArith or BinaryOp.ShiftRightLogical)
      return type is ScalarType { Signed: false, ByteSize: < 8 };   // a QWORD's \ would divide signed
    if (shift.Op != BinaryOp.ShiftLeft || type is not ScalarType { Size: > 0 } scalar)
      return false;
    var left = this._model.Desugared.TryGetValue(shift.Left, out var d) ? d : shift.Left;
    var mask = left is BinaryExpr { Op: BinaryOp.And } masked ? this.ConstInt(masked.Right) ?? this.ConstInt(masked.Left) : null;
    var limit = scalar.Signed ? (1L << (scalar.Size * 8 - 1)) - 1 : (1L << (scalar.Size * 8)) - 1;
    return mask is >= 0 && mask.Value << (int)k <= limit;
  }

  /// <summary>Collects the topmost hoistable nodes (a ternary IfExpr, a code-pointer call) - not descending into a ternary's branches (preserving short-circuit).</summary>
  private void CollectHoistable(Expression e, ref List<Expression>? acc) {
    var pending = new Stack<Expression>([e]);   // not recursive: an expression may nest any depth
    while (pending.TryPop(out var next)) {
      var r = this._model.NullableUnwrapChecks.ContainsKey(next) ? next   // a STRING? value is checked and rewritten
        : this._model.Desugared.TryGetValue(next, out var d) ? d
        : this._model.RewrittenIndex.TryGetValue(next, out var w) ? w : next;
      if (r is CallOrIndexExpr argumentsOf)
        this.RegisterWideArguments(argumentsOf, this.CallArguments(argumentsOf, argumentsOf.Arguments));
      if (r is IfExpr || (r is CallOrIndexExpr && this._model.ProcPtrCalls.ContainsKey(r)) || IsSegmentedPeek(r)
          || this.IsWideHoist(r) || this.IsBitIntrinsicHoist(r)
          || (r is LambdaExpr lambda && this._model.LambdaProcs.TryGetValue(lambda, out var lifted) && this._snapshotCells.ContainsKey(lifted))
          || (r is OutcomePropagationExpr && this._model.OutcomePropagations.ContainsKey((OutcomePropagationExpr)r))
          || this._model.NullableUnwrapChecks.ContainsKey(r)
          || (r is BinaryExpr shift && IsShiftOrRotate(shift.Op) && !this.HasPureShiftForm(shift))) {
        (acc ??= []).Add(r);
        continue;   // a leaf to hoist; its branches/args are emitted at hoist time
      }
      var children = AstQuery.Subexpressions(r);
      for (var i = children.Count - 1; i >= 0; --i)   // pushed last to first, so they pop in source order
        pending.Push(children[i]);
    }
  }

  /// <summary>
  /// A pb36 segmented access - <c>PEEK(seg:offset)</c> or <c>POKE seg:offset, value</c> - as pb35:
  /// <c>pbvDefSeg</c> saved, <c>DEF SEG = seg</c>, the plain access, and the saved segment put back, so
  /// the program's DEF SEG is what it was before. <paramref name="operands"/> is [seg, offset, ...];
  /// <paramref name="access"/> receives their rendered text. An offset or value that is not a literal
  /// or a plain variable is computed into a temp BEFORE the switch - it may itself PEEK, and must read
  /// the program's segment - and then the segment is too, so the operands keep their left-to-right
  /// evaluation order.
  /// </summary>
  private void WriteInSegment(IReadOnlyList<Expression> operands, Action<string[]> access) {
    var materialize = operands.Skip(1).Any(o => !this.IsPlainOperand(o));
    var text = new string[operands.Count];
    for (var i = 0; i < operands.Count; i++) {
      if (!materialize || this.IsPlainOperand(operands[i])) {
        text[i] = this.Expr(operands[i]);
        continue;
      }
      var operand = "pbtmp" + (++this._tempCounter);
      this.Line($"DIM {operand} AS {TypeText(this.LoweredType(operands[i]))}");
      this.Line($"{operand} = {this.Expr(operands[i])}");
      text[i] = operand;
    }
    var saved = "pbtmp" + (++this._tempCounter);
    this.Line($"DIM {saved} AS WORD");
    this.Line($"{saved} = pbvDefSeg");
    this.Line($"DEF SEG = {text[0]}");
    access(text);
    this.Line($"DEF SEG = {saved}");
  }

  /// <summary>A literal, a plain variable or an already hoisted temp: nothing a DEF SEG switch or another operand can change.</summary>
  private bool IsPlainOperand(Expression e)
    => this._exprSubst.ContainsKey(e) || !this._model.Desugared.ContainsKey(e) && e switch {
      IntegerLiteralExpr or FloatLiteralExpr => true,
      NameExpr => !this._model.CallBindings.ContainsKey(e) && !this._model.IntrinsicBindings.ContainsKey(e),
      _ => false,
    };

  /// <summary>A segmented PEEK[I|L](seg, offset) call, which the back-emitter hoists into a temp read under a scoped DEF SEG (WriteInSegment).</summary>
  private static bool IsSegmentedPeek(Expression e)
    => e is CallOrIndexExpr { Arguments.Count: 2 } c && c.Name.ToUpperInvariant() is "PEEK" or "PEEKI" or "PEEKL";

  /// <summary>Returns the thunk SUB name wrapping a procedure as a BYREF-result delegate target, creating it on first use.</summary>
  private string GetThunk(ProcedureSymbol target) {
    if (this._thunks.TryGetValue(target.Name, out var existing))
      return existing;
    var name = $"Sthunk{this._thunks.Count + 1}";
    this._thunks[target.Name] = name;
    this._thunkTargets.Add(target);
    return name;
  }

  /// <summary>The user function a CODEPTR32(...) delegate value points at (so it can be wrapped in a thunk), else null.</summary>
  private ProcedureSymbol? DelegateTarget(CallOrIndexExpr codeptr) {
    if (codeptr.Arguments is not [var arg])
      return null;
    var name = arg switch { NameExpr n => n.Name, CallOrIndexExpr c => c.Name, _ => null };
    return name is not null && this._model.Procedures.TryGetValue(name, out var p) && p.IsFunction ? p : null;
  }

  /// <summary>The expressions a statement evaluates at its own level (not inside nested blocks).</summary>
  private static IEnumerable<Expression> DirectExpressions(Statement s) => s switch {
    AssignStmt a => [a.Value],
    PrintStmt p => p.Items.Where(i => i.Value is not null).Select(i => i.Value!),
    WriteStmt w => w.Items,
    CallStmt c => c.Arguments,
    IncrDecrStmt d when d.Amount is { } amt => [amt],
    IfStmt i => [i.Condition],          // evaluated once, before any arm - unlike its ELSEIF conditions
    ForStmt f => f.Step is { } step ? [f.From, f.To, step] : [f.From, f.To],   // evaluated once, at entry
    SelectStmt sel => [sel.Subject],
    ReturnStmt or GotoStmt or LabelStmt => [],
    _ => [],
  };

  private void WriteStatementCore(Statement statement) {
    if (this.WriteLeave(statement))
      return;
    switch (statement) {
      case AssignStmt s: this.Line($"{this.RawExpr(s.Target)} = {this.ValueAs(s.Value, this.LoweredType(s.Target))}"); break;
      case IncrDecrStmt s: this.Line($"{(s.Increment ? "INCR" : "DECR")} {this.RawExpr(s.Target)}{(s.Amount is { } a ? ", " + this.Expr(a) : "")}"); break;
      case DimStmt s: this.WriteDim(s); break;
      case RedimStmt s: this.Line($"REDIM {(s.Preserve ? "PRESERVE " : "")}{string.Join(", ", s.Variables.Select(this.FormatVarDecl))}"); break;
      case EraseStmt s: this.Line($"ERASE {string.Join(", ", s.Arrays.Select(a => this.Expr(a)))}"); break;
      case EquateStmt: break;   // emitted from the unit's declaration pass (folded equates aren't in MainBody)
      case CallStmt s: this.WriteCall(s); break;
      case MemberCallStmt s: this.Line($"{this.Expr(s.Receiver)}.{s.Member}({this.JoinArgs(s.Arguments)})"); break;
      case CallPtrStmt s: this.Line($"CALL DWORD {this.Expr(s.Pointer)}{PointerArguments(this.JoinArgs(s.Arguments), s.Convention)}"); break;
      case PrintStmt s: this.WritePrint(s); break;
      case WriteStmt s: this.Line($"WRITE {FilesPrefix(s.FileNumber, this)}{string.Join(", ", s.Items.Select(this.CoerceFloat))}"); break;
      case InputStmt s: this.WriteInput(s); break;
      case OpenStmt s: this.WriteOpen(s); break;
      case CloseStmt s: this.Line(s.FileNumbers.Count == 0 ? "CLOSE" : $"CLOSE {string.Join(", ", s.FileNumbers.Select(this.FileRef))}"); break;
      // the record number is a POSITIONAL slot, so an absent one is still written when a variable
      // follows it: `PUT #1, , s` writes s where the handle stands, while `PUT #1, s` makes s the
      // record NUMBER and asks for a string-to-LONG conversion that does not exist.
      case GetPutFileStmt s: this.Line($"{(s.IsGet ? "GET" : "PUT")} {this.FileRef(s.FileNumber)}{(s.RecordNumber is { } gr ? ", " + this.Expr(gr) : s.Variable is not null ? ", " : "")}{(s.Variable is { } gv ? ", " + this.RawExpr(gv) : "")}"); break;
      case SeekStmt s: this.Line($"SEEK {this.FileRef(s.FileNumber)}, {this.Expr(s.Target)}"); break;
      case FieldStmt s: this.Line($"FIELD {this.FileRef(s.FileNumber)}, {string.Join(", ", s.Fields.Select(f => $"{this.Expr(f.Width)} AS {this.RawExpr(f.Target)}"))}"); break;
      case SwapStmt s: this.Line($"SWAP {this.RawExpr(s.Left)}, {this.RawExpr(s.Right)}"); break;
      case LsetRsetStmt s: this.Line($"{(s.IsLeft ? "LSET" : "RSET")} {this.Expr(s.Target)} = {this.Expr(s.Value)}"); break;
      case MidAssignStmt s: this.Line($"MID$({this.Expr(s.Target)}, {this.Expr(s.Start)}{(s.Length is { } l ? ", " + this.Expr(l) : "")}) = {this.Expr(s.Value)}"); break;
      case AscAssignStmt s: this.Line($"ASC({this.Expr(s.Target)}{(s.Index is { } ai ? ", " + this.Expr(ai) : "")}) = {this.Expr(s.Value)}"); break;
      case ReplaceStmt s: this.Line($"REPLACE {this.Expr(s.Find)} WITH {this.Expr(s.With)} IN {this.Expr(s.Target)}"); break;
      case BitStmt s: this.Line($"BIT {s.Op.ToString().ToUpperInvariant()} {this.RawExpr(s.Target)}, {this.Expr(s.Bit)}"); break;
      case StdOutStmt s: this.Line($"STDOUT{(s.Value is { } ov ? " " + this.Expr(ov) : "")}{(s.NoNewline ? ";" : "")}"); break;
      case StdInStmt s: this.Line($"STDIN {(s.Line ? "LINE" : this.Expr(s.Count!))}, {this.Expr(s.Target)}"); break;
      case ArraySortStmt s: this.WriteArraySort(s); break;
      case ArrayScanStmt s: this.WriteArrayScan(s); break;
      case LabelStmt s: this.WriteGeneratorLabel(s); break;
      case GotoStmt s: this.Line($"GOTO {Id(s.Target)}"); break;
      case GosubStmt s: this.Line($"GOSUB {Id(s.Target)}"); break;
      case GotoPtrStmt s: this.Line($"GOTO DWORD {this.Expr(s.Pointer)}"); break;
      case GosubPtrStmt s: this.Line($"GOSUB DWORD {this.Expr(s.Pointer)}"); break;
      case ReturnStmt s: this.Line(s.Target is { } rt ? $"RETURN {Id(rt)}" : "RETURN"); break;
      case OnGotoStmt s: this.Line($"ON {this.Expr(s.Selector)} {(s.IsGosub ? "GOSUB" : "GOTO")} {string.Join(", ", s.Targets.Select(Id))}"); break;
      case ChainStmt s: this.Line($"{(s.IsRun ? "RUN" : "CHAIN")} {this.Expr(s.Target)}"); break;
      case ExitStmt s: this.Line($"EXIT {(s.Kind == ExitKind.Function && this._inWideFunction ? "SUB" : s.Kind.ToString().ToUpperInvariant())}"); break;
      case ExitFarStmt s: this.Line($"EXIT FAR{(s.AtLabel is { } xl ? " AT " + xl : "")}"); break;
      // bare ITERATE (Kind = Loop, innermost loop of ANY kind) must stay bare: "ITERATE LOOP"
      // would re-parse as the DO form and rebind to the wrong loop inside a FOR
      case IterateStmt s: this.Line(s.Kind switch { ExitKind.For => "ITERATE FOR", ExitKind.Do => "ITERATE DO", _ => "ITERATE" }); break;
      case EndStmt s: this.Line(s.ExitCode is { } ec ? $"END {this.Expr(ec)}" : "END"); break;
      case YieldStmt s: this.Line($"YIELD {this.Expr(s.Value)}"); break;
      case DataStmt s: this.Line($"DATA {string.Join(", ", s.Items.Select(item => DataItem(item, isOnly: s.Items.Count == 1)))}"); break;
      case ReadStmt s: this.Line($"READ {string.Join(", ", s.Targets.Select(t => this.RawExpr(t)))}"); break;
      case RestoreStmt s: this.Line(s.Target is { } t ? $"RESTORE {t}" : "RESTORE"); break;
      case OnErrorStmt s:
        this.Line(s.ResumeNext ? $"ON {(s.Local ? "LOCAL " : "")}ERROR RESUME NEXT" : $"ON {(s.Local ? "LOCAL " : "")}ERROR GOTO {s.Target ?? "0"}");   // null target = disable (GOTO 0)
        if (!s.ResumeNext)
          this._currentOnError = s.Target ?? "0";
        break;
      case ResumeStmt s: this.Line("RESUME" + (s.Kind switch { ResumeKind.Next => " NEXT", ResumeKind.Label => " " + s.Target, _ => "" })); break;
      case ErrorStmt s: this.Line($"ERROR {this.Expr(s.Code)}"); break;
      case OnEventStmt s: this.Line($"ON {s.EventKind}{(s.Index is { } oi ? $"({this.Expr(oi)})" : "")} GOSUB {s.Target}"); break;
      case EventControlStmt s: this.Line($"{s.EventKind}{(s.Index is { } vi ? $"({this.Expr(vi)})" : "")} {s.Mode}"); break;
      case DefSegStmt s: this.Line(s.Segment is { } seg ? $"DEF SEG = {this.Expr(seg)}" : "DEF SEG"); break;
      case InlineAsmStmt s: this.Line($"! {s.Text}"); break;
      case CommandStmt s: this.WriteCommand(s); break;
      case LineStmt s: this.WriteLine(s); break;
      case CircleStmt s: this.WriteCircle(s); break;
      case PsetStmt s: this.Line($"{(s.IsPreset ? "PRESET" : "PSET")} {(s.IsStep ? "STEP" : "")}({this.Expr(s.Point.X)}, {this.Expr(s.Point.Y)}){(s.Color is { } pc ? ", " + this.Expr(pc) : "")}"); break;
      case GetPutGraphicsStmt s: this.WriteGetPutGraphics(s); break;
      case IfStmt s: this.WriteIf(s); break;
      case ForStmt s: this.WriteFor(s); break;
      case ForEachStmt s: this.WriteForEach(s); break;
      case DoLoopStmt s: this.WriteDoLoop(s); break;
      case SelectStmt s: this.WriteSelect(s); break;
      case TryStmt s: this.WriteTry(s); break;
      case ArenaStmt s: this.WriteArena(s); break;
      case DestructureStmt s: this.Line($"{string.Join(", ", s.Targets.Select(t => this.Expr(t)))} = {this.Expr(s.Value)}"); break;
      case DeferStmt s: this.Line("' DEFER:"); this.WriteStatement(s.Deferred); break;
      case MetaStmt s: this.WriteMeta(s); break;
      case StaticAssertStmt: break;   // checked at bind time - nothing to emit, pb35 never sees it
      case RequireStmt rq:
        // pb36 contract: raises error 5 (message printed first) unless $ERROR CONTRACTS OFF is in
        // force here, exactly when the codegen checks it
        if (!this._contractsOn)
          break;
        this.Line(rq.Message is { Length: > 0 } cmsg
          ? $"IF NOT ({this.Expr(rq.Condition)}) THEN PRINT {Quote(cmsg)} : ERROR 5"
          : $"IF NOT ({this.Expr(rq.Condition)}) THEN ERROR 5");
        break;
      case ResourceStmt res: this.WriteResource(res); break;
      case TypeDecl or UnionDecl or TypeAliasDecl or EnumDecl or DeclareStmt or SubDecl or FunctionDecl or DefFnDecl or DefTypeStmt: break; // emitted from the unit declaration pass (a type alias is resolved away entirely)
      case HandlerArmStmt arm:
        if (!arm.PreserveError)
          this._generatorCatchLabels.Add(arm.CatchLabel);
        this.Line($"ON ERROR GOTO {Id(arm.CatchLabel)}");
        break;
      case HandlerRestoreStmt: this.Line("ON ERROR GOTO 0"); break;   // pb35 restores the caller's handler on return
      case HandlerSaveStmt or HandlerReraiseStmt: break;            // synthesized generator plumbing
      default: this.Line($"' [unsupported: {statement.GetType().Name}]"); break;
    }
  }

  /// <summary>
  /// The arguments of a CALL DWORD with the convention in front, which PBC 3.50 needs: it reads
  /// <c>p (a, b)</c> as an element of an array <c>p</c>, and takes no parentheses around the pointer.
  /// </summary>
  private static string PointerArguments(string arguments, string? convention = null)
    => arguments.Length == 0 && convention is null ? "" : $" {convention ?? "BDECL"} ({arguments})";

  private void WriteCall(CallStmt s) {
    // a first-class delegate invocation in statement position lowers like the expression form:
    // BYVAL arg temps + CALL DWORD through the pointer (plus a discarded result temp for a FUNCTION
    // delegate, whose thunk takes the trailing BYREF result).
    if (this._model.ProcPtrStatementCalls.TryGetValue(s, out var invoke)) {
      var sig = this._model.ProcPtrCalls[invoke];
      var argTemps = new List<string>();
      for (var i = 0; i < invoke.Arguments.Count; i++) {
        var at = "pbtmp" + (++this._tempCounter);
        this.Line($"DIM {at} AS {TypeText(i < sig.ParameterTypes.Count ? sig.ParameterTypes[i] : PbType.Long)}");
        this.Line($"{at} = {this.Expr(invoke.Arguments[i])}");
        argTemps.Add(at);
      }
      if (sig.ReturnType is { } ret) {
        var rt = "pbtmp" + (++this._tempCounter);
        this.Line($"DIM {rt} AS {TypeText(ret)}");
        argTemps.Add(rt);
      }
      this.Line($"CALL DWORD {Id(s.Name)}{PointerArguments(string.Join(", ", argTemps))}");
      return;
    }

    var args = this.RenderArgs(s, s.Arguments);
    var name = this.CallName(s, s.Name);
    this.Line(s.UsedCallKeyword ? $"CALL {name}({args})" : args.Length == 0 ? name : $"{name} {args}");
  }

  /// <summary>True when several SUB/FUNCTION definitions share <paramref name="name"/> (pb36 overloading).</summary>
  private bool IsOverloaded(string name) => this._model.Overloads.TryGetValue(name, out var set) && set.Count > 1;

  /// <summary>The distinct pb35 name for an overload: the primary keeps its name, later overloads get a __N suffix.</summary>
  private string OverloadName(ProcedureSymbol p) => p.OverloadIndex > 0 && this.IsOverloaded(p.Name) ? $"{Id(p.Name)}__{p.OverloadIndex}"
    : this.ShadowsPb35Intrinsic(p) ? $"{Id(p.Name)}__FN"
    : Id(p.Name);

  /// <summary>
  /// A FUNCTION whose name the source dialect leaves to the program but pb35 reserves for a built-in
  /// (QuickBASIC's own <c>FUNCTION Round!</c> or <c>Repeat$</c>). Recompiled under pb35 the built-in
  /// would win every call, so the definition, its DECLARE and its calls take a distinct name.
  /// </summary>
  private bool ShadowsPb35Intrinsic(ProcedureSymbol p)
    => p.IsFunction && (Intrinsics.TryGet(p.Name, out var builtin) || Intrinsics.TryGet(p.Name + "$", out builtin))
      && !this._model.Dialect.HasIntrinsic(builtin.Name)
      // pb36's bit intrinsics yield to a program's own procedure in pb35 too: nothing to rename
      && !Intrinsics.IsBitIntrinsic(builtin.Name);

  /// <summary>
  /// The name to emit at a call site. When the call resolves to a procedure whose emitted name differs
  /// from the surface name - a renamed overload, a sanitized lifted member (Counter.Bump), or a nested
  /// SUB called unqualified (Bump -> Outer_Bump) - use the resolved name so it matches the definition.
  /// Otherwise keep the (sanitized) surface name with its type suffix (intrinsics, arrays, plain calls).
  /// </summary>
  private string CallName(object callSite, string bareName, TypeSuffix suffix = TypeSuffix.None) {
    if (this._model.CallBindings.TryGetValue(callSite, out var p) && this.OverloadName(p) is var resolved && resolved != bareName)
      return this.ShadowsPb35Intrinsic(p) ? resolved + Suffix(suffix) : resolved;
    return Id(bareName) + Suffix(suffix);
  }

  private void WriteDim(DimStmt s) {
    // a local captured by a stack closure lives in its module-level cell: its DIM becomes the reset
    // a fresh local would have had
    if (this._stackCells.Count > 0 && this._currentProc is not null) {
      var moved = s.Variables.Where(v => (this.ScopeSymbol(v.Name + Suffix(v.Suffix)) ?? this.ScopeSymbol(v.Name)) is { } sym && this._stackCells.ContainsKey(sym)).ToList();
      foreach (var v in moved) {
        var sym = this.ScopeSymbol(v.Name + Suffix(v.Suffix)) ?? this.ScopeSymbol(v.Name)!;
        this.Line($"{this._stackCells[sym]} = {(sym.Type is StringType or FixedStringType or FlexType ? "\"\"" : "0")}");
      }
      if (moved.Count == s.Variables.Count)
        return;
      if (moved.Count > 0)
        s = s with { Variables = [.. s.Variables.Except(moved)] };
    }
    if (this._preDeclared.Count > 0) {
      var kept = s.Variables.Where(v => (this.ScopeSymbol(v.Name + Suffix(v.Suffix)) ?? this.ScopeSymbol(v.Name)) is not { } sym || !this._preDeclared.Contains(sym)).ToList();
      if (kept.Count == 0)
        return;
      if (kept.Count < s.Variables.Count)
        s = s with { Variables = kept };
    }
    var written = s.Variables.Where(v => !this._model.IsStringNullable(this.ScopeSymbol(v.Name)?.Type)).ToList();
    if (written.Count == 0)
      return;   // a STRING? is its two parts, declared at the top of the scope
    if (written.Count < s.Variables.Count)
      s = s with { Variables = written };
    if (s.Class == ArrayClass.Arena) {   // an arena scratch array is an ordinary dynamic one in pb35
      this.Line($"REDIM {string.Join(", ", s.Variables.Select(this.FormatVarDecl))}");
      return;
    }
    var keyword = s.Storage switch {
      StorageClass.Local => "LOCAL", StorageClass.Static => "STATIC", StorageClass.Public => "PUBLIC",
      StorageClass.Common => s.CommonBlock is { } b ? $"COMMON /{b}/" : "COMMON", StorageClass.Shared => "SHARED", _ => "DIM",
    };
    var shared = s.Storage == StorageClass.Dim && s.SharedFlag ? " SHARED" : "";
    var cls = s.Class switch { ArrayClass.Dynamic => " DYNAMIC", ArrayClass.Huge => " HUGE", ArrayClass.Virtual => " VIRTUAL", _ => "" };
    // AT is not decoration: it makes the declaration a VIEW of memory the program does not own, so
    // dropping it does not produce a slightly different program - it produces one that reads and
    // writes its own data instead of the screen, the port window or whatever was named, and still
    // compiles and runs. That is the failure this whole emitter is written to avoid, and it is worse
    // than the [unsupported:] marker an unmodelled construct would have left.
    // A constant segment is written as hex rather than through the ordinary expression path, which
    // renders &HB800 as the INTEGER it fits in: -18432%. Both denote the same sixteen bits, but the
    // hex is what the address MEANS, and it removes any question about how the negative one is read.
    var at = s.AtAddress is { } address
      ? $" AT {(this.ConstInt(address) is { } segment ? $"&H{(ushort)segment:X4}" : this.Expr(address))}"
      : "";
    this.Line($"{keyword}{shared}{cls} {string.Join(", ", s.Variables.Select(v => this.WithStorage(this.FormatVarDecl(v), v.Storage)))}{at}");
  }

  /// <summary>Puts a variable's own storage word back: <c>x AS STATIC INTEGER</c>.</summary>
  private string WithStorage(string declaration, StorageClass? storage)
    => storage is { } word && declaration.LastIndexOf(" AS ", StringComparison.Ordinal) is >= 0 and var at
      ? $"{declaration[..at]} AS {word.ToString().ToUpperInvariant()}{declaration[(at + 3)..]}"
      : declaration;

  private string FormatVarDecl(VariableDecl v) {
    // A pb36 DIM-with-initializer (DIM x = v / DIM x AS T = v / NEW object / { array } literal) lowers
    // to a plain declaration plus the binder's spliced assignment(s), which follow this DIM in the
    // stream. Emit just the declaration (with the inferred type from the bound symbol when none was
    // written, and array bounds from the symbol), so the result is compilable PB 3.5.
    if (v.Initializer is not null) {
      // the symbol is keyed with its type suffix (primes%() is "primes%()"), so probe that first; a
      // suffixed name already carries its element type, and repeating it with AS is a pb35 error
      if ((this.ScopeSymbol(v.Name + Suffix(v.Suffix)) ?? this.ScopeSymbol(v.Name))?.Type is ArrayType arr && arr.StaticBounds is { } sb)
        return $"{v.Name}{Suffix(v.Suffix)}({string.Join(", ", sb.Select(b => b.Lower == 0 ? b.Upper.ToString() : $"{b.Lower} TO {b.Upper}"))})"
          + (v.Suffix == TypeSuffix.None ? $" AS {StorageText(arr.Element)}" : "");
      // an array-initializer literal ({ v1, v2, lo TO hi }) is spliced to per-element stores at indices
      // 0..N-1, so size the array to its element count.
      if (v.Initializer is ArrayLiteralExpr lit && this.CountLiteralElements(lit) is { } n) {
        var et = v.Type is { } at ? $" AS {this.TypeNameText(at)}" : "";
        return $"{v.Name}{Suffix(v.Suffix)}({n - 1}){et}";
      }
      var declared = v.Type is { } t ? this.TypeNameText(t) : this.ScopeSymbol(v.Name) is { } s ? StorageText(s.Type) : null;
      return $"{v.Name}{Suffix(v.Suffix)}{(declared is null ? "" : " AS " + declared)}";
    }
    // Bounds come from the BOUND SYMBOL when it has them, not from the text as written. `DIM b(4)`
    // under OPTION BASE 1 is the array 1..4, and re-emitting `b(4)` into a file with no OPTION BASE
    // would declare 0..4 - a different array that still compiles. Writing `1 TO 4` makes the
    // declaration say what it means and leaves the round-trip independent of the base entirely.
    // the symbol is keyed with its type suffix, so `b%` is not found under `b`
    var arraySymbol = this.ScopeSymbol(v.Name + Suffix(v.Suffix)) ?? this.ScopeSymbol(v.Name);
    var resolved = arraySymbol?.Type is ArrayType ra && ra.StaticBounds is { } rb
                   && v.ArrayBounds is { Count: > 0 } && rb.Count == v.ArrayBounds.Count
      ? "(" + string.Join(", ", rb.Select(b => $"{b.Lower} TO {b.Upper}")) + ")"
      : null;
    // A DYNAMIC array has no StaticBounds to resolve from, so the same OPTION BASE hazard reaches it
    // through the other door: `REDIM b(3)` under OPTION BASE 1 is 1..3, and re-emitting `b(3)` with no
    // OPTION BASE in front of it declares 0..3. ArrayBoundsOf materializes the omitted lower bound
    // from the base in effect AT THIS DECLARATION, which is the only correct source for it - OPTION
    // BASE is lexical, so two REDIMs of one array in the same program can disagree about it.
    var declaredBounds = this._model.ArrayBoundsOf(v);
    var bounds = resolved ?? (declaredBounds is { Count: > 0 } ? "(" + this.FormatBounds(declaredBounds) + ")" : "");
    // Prefer the bound symbol's resolved type so a generic use (Box OF LONG) names its monomorphized
    // type and a proc-pointer / named delegate becomes a DWORD - which the surface TypeName cannot.
    var type = this.ScopeSymbol(v.Name)?.Type switch {
      UdtType udt => $" AS {Id(udt.Name)}",
      ProcPtrType => " AS DWORD",
      _ => v.Type is { } t2 ? $" AS {this.TypeNameText(t2)}" : "",
    };
    return $"{v.Name}{Suffix(v.Suffix)}{bounds}{type}";
  }

  private string FormatBounds(IReadOnlyList<(Expression? Lower, Expression Upper)> bounds)
    => string.Join(", ", bounds.Select(b => b.Lower is { } lo ? $"{this.Expr(lo)} TO {this.Expr(b.Upper)}" : this.Expr(b.Upper)));

  /// <summary>Compile-time element count of an array-initializer literal (values count 1, an integer range hi-lo+1); null if a non-constant range or spread makes it unknowable.</summary>
  private int? CountLiteralElements(ArrayLiteralExpr lit) {
    var n = 0;
    foreach (var el in lit.Elements)
      switch (el) {
        case ValueElement: n++; break;
        case RangeElement r when this.ConstInt(r.Lo) is { } lo && this.ConstInt(r.Hi) is { } hi: n += (int)(hi - lo + 1); break;
        default: return null;
      }
    return n;
  }

  /// <summary>A compile-time integer value of an expression (a literal or a folded constant), else null.</summary>
  private long? ConstInt(Expression e)
    => this._model.ResolvedConstants.TryGetValue(e, out var c) ? c
      : e is IntegerLiteralExpr i ? i.Value
      : e is UnaryExpr { Op: UnaryOp.Negate, Operand: IntegerLiteralExpr n } ? -n.Value : null;

  private void WritePrint(PrintStmt s) {
    var sb = new StringBuilder((s.IsLPrint ? "LPRINT " : "PRINT ") + FilesPrefix(s.FileNumber, this));
    if (s.UsingFormat is { } u)
      sb.Append("USING ").Append(this.Expr(u)).Append("; ");
    foreach (var item in s.Items) {
      if (item.Value is { } v)
        sb.Append((s.UsingFormat is null ? this.SizedPrintItem(v) : null) ?? this.CoerceFloat(v));
      sb.Append(item.Separator switch { PrintSeparator.Comma => ", ", PrintSeparator.Semicolon => "; ", _ => "" });
    }
    this.Line(sb.ToString().TrimEnd());
  }

  private void WriteInput(InputStmt s) {
    var kw = s.IsLineInput ? "LINE INPUT " : "INPUT ";
    var file = FilesPrefix(s.FileNumber, this);
    var prompt = s.Prompt is { } p ? $"\"{p}\"{(s.PromptSemicolon ? "; " : ", ")}" : "";
    this.Line($"{kw}{file}{prompt}{string.Join(", ", s.Targets.Select(t => this.RawExpr(t)))}");
  }

  private void WriteOpen(OpenStmt s) {
    var mode = s.Mode.ToString().ToUpperInvariant();
    var access = s.Access is { } a ? $" ACCESS {a}" : "";
    var lck = s.Lock is { } l ? $" {l}" : "";
    var len = s.RecordLength is { } r ? $" LEN = {this.Expr(r)}" : "";
    this.Line($"OPEN {this.Expr(s.FileName)} FOR {mode}{access}{lck} AS {this.FileRef(s.FileNumber)}{len}");
  }

  private void WriteArraySort(ArraySortStmt s) {
    var sb = new StringBuilder($"ARRAY SORT {this.Expr(s.Array)}");
    if (s.Count is { } c) sb.Append(" FOR ").Append(this.Expr(c));
    if (s.FromPos is { } f) sb.Append(", FROM ").Append(this.Expr(f)).Append(" TO ").Append(this.Expr(s.ToPos!));
    if (s.Collate is { } col) sb.Append(", COLLATE ").Append(this.Expr(col));
    sb.Append(s.Descend ? ", DESCEND" : "");
    if (s.TagArray is { } tag) sb.Append(", TAGARRAY ").Append(this.Expr(tag));
    this.Line(sb.ToString());
  }

  private void WriteArrayScan(ArrayScanStmt s) {
    var sb = new StringBuilder($"ARRAY SCAN {this.Expr(s.Array)}");
    if (s.Count is { } c) sb.Append(" FOR ").Append(this.Expr(c));
    if (s.FromPos is { } f) sb.Append(", FROM ").Append(this.Expr(f)).Append(" TO ").Append(this.Expr(s.ToPos!));
    if (s.Collate is { } col) sb.Append(", COLLATE ").Append(this.Expr(col));
    sb.Append(", ").Append(ComparisonText(s.Op)).Append(' ').Append(this.Expr(s.Match)).Append(", TO ").Append(this.Expr(s.Target));
    this.Line(sb.ToString());
  }

  private void WriteCommand(CommandStmt s) {
    // Segmented POKE (3-arg [seg, offset, value]) is the classic DEF SEG = seg : POKE off, val pair
    // with the program's DEF SEG saved before it and restored after it
    if (s.Keyword is "POKE" or "POKEI" or "POKEL" && s.Arguments is [{ } seg, { } off, { } val]) {
      this.WriteInSegment([seg, off, val], operands => this.Line($"{s.Keyword} {operands[1]}, {operands[2]}"));
      return;
    }
    // NAME old$ AS new$ - the one command whose two operands are not separated by a comma
    if (s.Keyword == "NAME" && s.Arguments is [{ } oldName, { } newName]) {
      this.Line($"NAME {this.Expr(oldName)} AS {this.Expr(newName)}");
      return;
    }
    if (s.IsGraphicsStep && s.Arguments is [{ } x, { } y, ..]) {
      var tail = string.Join(", ", s.Arguments.Skip(2).Select(a => a is null ? "" : this.Expr(a)));
      this.Line($"PAINT STEP({this.Expr(x)}, {this.Expr(y)}){(s.Arguments.Count > 2 ? ", " + tail : "")}");
      return;
    }
    // SHIFT / ROTATE work on the variable itself: an INT8 target is its BYTE, not its signed reading
    var placeFirst = s.Keyword.StartsWith("SHIFT ", StringComparison.Ordinal)
      || s.Keyword.StartsWith("ROTATE ", StringComparison.Ordinal);
    var args = s.Arguments.Select((a, i) => a is null ? "" : i == 0 && placeFirst ? this.RawExpr(a) : this.Expr(a));
    var joined = string.Join(", ", args);
    this.Line(joined.Length == 0 ? s.Keyword : $"{s.Keyword} {joined}");
  }

  private void WriteLine(LineStmt s) {
    var from = s.From is { } f ? $"{(s.IsFromStep ? "STEP" : "")}({this.Expr(f.X)}, {this.Expr(f.Y)})" : "";
    var hasBoxOrStyle = s.Box || s.Style is not null;
    var color = s.Color is { } c ? $", {this.Expr(c)}" : (hasBoxOrStyle ? ", " : "");
    var box = s.Box ? (s.Fill ? ", BF" : ", B") : (s.Style is not null ? ", " : "");
    var style = s.Style is { } st ? $", {this.Expr(st)}" : "";
    this.Line($"LINE {from}-{(s.IsToStep ? "STEP" : "")}({this.Expr(s.To.X)}, {this.Expr(s.To.Y)}){color}{box}{style}");
  }

  private void WriteCircle(CircleStmt s) {
    var sb = new StringBuilder($"CIRCLE {(s.IsStep ? "STEP" : "")}({this.Expr(s.Center.X)}, {this.Expr(s.Center.Y)}), {this.Expr(s.Radius)}");
    Expression?[] optional = [s.Color, s.Start, s.End, s.Aspect];
    var last = Array.FindLastIndex(optional, e => e is not null);
    for (var i = 0; i <= last; ++i)
      sb.Append(optional[i] is { } expr ? $", {this.Expr(expr)}" : ", ");
    this.Line(sb.ToString());
  }

  private void WriteGetPutGraphics(GetPutGraphicsStmt s) {
    var from = $"{(s.IsFromStep ? "STEP" : "")}({this.Expr(s.From.X)}, {this.Expr(s.From.Y)})";
    var to = s.To is { } t ? $"-{(s.IsToStep ? "STEP" : "")}({this.Expr(t.X)}, {this.Expr(t.Y)})" : "";
    var verb = s.Verb is { } v ? $", {v}" : "";
    this.Line($"{(s.IsGet ? "GET" : "PUT")} {from}{to}, {this.Expr(s.Array)}{verb}");
  }

  private void WriteMeta(MetaStmt s) {
    // $ERROR CONTRACTS is pb36's REQUIRE switch: pb35 has no such directive, so it is applied here
    // (REQUIRE lines are written or not) instead of being written out. $ERROR ALL covers it too.
    if (s.Command.Equals("ERROR", StringComparison.OrdinalIgnoreCase) && s.Arguments is [{ } arm, { } state, ..]
        && arm.Text.ToUpperInvariant() is "CONTRACTS" or "ALL") {
      this._contractsOn = state.Text.Equals("ON", StringComparison.OrdinalIgnoreCase);
      if (arm.Text.Equals("CONTRACTS", StringComparison.OrdinalIgnoreCase))
        return;
    }
    var args = string.Join(" ", s.Arguments.Select(t => t.Text));
    this.Line($"${s.Command}{(args.Length > 0 ? " " + args : "")}");
  }

  private void WriteDefType(DefTypeStmt s) {
    var kw = s.Type switch {
      BuiltinType.Integer => "DEFINT", BuiltinType.Long => "DEFLNG", BuiltinType.Single => "DEFSNG",
      BuiltinType.Double => "DEFDBL", BuiltinType.Ext => "DEFEXT", BuiltinType.String => "DEFSTR",
      BuiltinType.Quad => "DEFQUD", _ => "DEFINT",
    };
    this.Line($"{kw} {string.Join(", ", s.Ranges.Select(r => r.From == r.To ? r.From.ToString() : $"{r.From}-{r.To}"))}");
  }

  private void WriteIf(IfStmt s) {
    if (!s.IsBlock && s.ElseIfs.Count == 0 && (LeavesEnclosingBlockIf(s.Then) || (s.Else is { } e && LeavesEnclosingBlockIf(e)))
        && this.TryInline(s.Then) is { } inlineThen) {
      // an EXIT IF in a single-line IF leaves the block IF around it (#960); written as a block, it
      // would leave only itself
      var inlineElse = s.Else is { } els0 ? this.TryInline(els0) : null;
      if (s.Else is null || inlineElse is not null) {
        this.Line($"IF {this.Expr(s.Condition)} THEN {inlineThen}{(inlineElse is null ? "" : " ELSE " + inlineElse)}");
        return;
      }
    }
    this.Line($"IF {this.Expr(s.Condition)} THEN");
    this.Block(s.Then);
    for (var k = 0; k < s.ElseIfs.Count; ++k) {
      var (cond, body) = s.ElseIfs[k];
      List<Expression>? needsHoist = null;
      this.CollectHoistable(cond, ref needsHoist);
      if (needsHoist is not null) {
        // an ELSEIF condition with no pb35 expression form (CATCH n WHEN c is a ternary) cannot be
        // hoisted before the IF - it must run only when the earlier arms failed - so the rest of the
        // chain nests under ELSE, where the condition is an ordinary IF's
        this.Line("ELSE");
        ++this._indent;
        this.WriteStatement(new IfStmt(s.Position, cond, body, s.ElseIfs.Skip(k + 1).ToList(), s.Else));
        --this._indent;
        this.Line("END IF");
        return;
      }
      this.Line($"ELSEIF {this.Expr(cond)} THEN");
      this.Block(body);
    }
    if (s.Else is { } els) {
      this.Line("ELSE");
      this.Block(els);
    }
    this.Line("END IF");
  }

  /// <summary>Whether an EXIT IF in these single-line statements targets the block IF around them.</summary>
  private static bool LeavesEnclosingBlockIf(IReadOnlyList<Statement> body)
    => body.Any(st => st is ExitStmt { Kind: ExitKind.If }
      || (st is IfStmt { IsBlock: false } i && (LeavesEnclosingBlockIf(i.Then) || (i.Else is { } e && LeavesEnclosingBlockIf(e)))));

  /// <summary>The statements as one colon-separated line, or null when one of them needs more than a line.</summary>
  private string? TryInline(IReadOnlyList<Statement> body) {
    var parts = new List<string>();
    var indent = this._indent;
    this._indent = 0;
    try {
      foreach (var st in body) {
        var start = this._sb.Length;
        this.WriteStatement(st);
        var text = this._sb.ToString(start, this._sb.Length - start);
        this._sb.Length = start;
        var line = text.TrimEnd('\n');
        if (line.Length == 0 || line.Contains('\n'))
          return null;
        parts.Add(line);
      }
    } finally {
      this._indent = indent;
    }
    return parts.Count == 0 ? null : string.Join(" : ", parts);
  }

  private static IfStmt LoopExit(LoopTestKind kind, Expression condition) {
    var exit = kind == LoopTestKind.While ? new UnaryExpr(condition.Position, UnaryOp.Not, condition) : condition;
    return new IfStmt(condition.Position, exit, [new ExitStmt(condition.Position, ExitKind.Do)], [], null);
  }

  private void WriteFor(ForStmt s) {
    var step = s.Step is { } st ? $" STEP {this.Expr(st)}" : "";
    this.Line($"FOR {this.RawExpr(s.Variable)} = {this.Expr(s.From)} TO {this.Expr(s.To)}{step}");
    this.Block(s.Body);
    this.Line("NEXT");
  }

  private void WriteForEach(ForEachStmt s) {
    this.Line($"FOR EACH {this.Expr(s.Variable)} IN {this.Expr(s.Collection)}");
    this.Block(s.Body);
    this.Line("NEXT");
  }

  private bool NeedsHoisting(Expression? e) {
    if (e is null)
      return false;
    List<Expression>? found = null;
    this.CollectHoistable(e, ref found);
    return found is not null;
  }

  private void WriteDoLoop(DoLoopStmt s) {
    if (this.NeedsHoisting(s.PreCondition) || this.NeedsHoisting(s.PostCondition)) {
      // a test with no pb35 expression form (a shift operator, a ternary) must be recomputed on every
      // pass, so it moves into the loop as a statement-level IF ... EXIT DO, where it can be hoisted
      this.Line("DO");
      ++this._indent;
      if (s.PreTest != LoopTestKind.None)
        this.WriteStatement(LoopExit(s.PreTest, s.PreCondition!));
      --this._indent;
      this.Block(s.Body);
      ++this._indent;
      if (s.PostTest != LoopTestKind.None)
        this.WriteStatement(LoopExit(s.PostTest, s.PostCondition!));
      --this._indent;
      this.Line("LOOP");
      return;
    }
    this.Line("DO" + Test(s.PreTest, s.PreCondition));
    this.Block(s.Body);
    this.Line("LOOP" + Test(s.PostTest, s.PostCondition));

    string Test(LoopTestKind kind, Expression? cond) => kind switch {
      LoopTestKind.While => $" WHILE {this.Expr(cond!)}",
      LoopTestKind.Until => $" UNTIL {this.Expr(cond!)}",
      _ => "",
    };
  }

  private void WriteSelect(SelectStmt s) {
    this.Line($"SELECT CASE {this.Expr(s.Subject)}");
    ++this._indent;
    foreach (var arm in s.Arms) {
      this.Line(arm.Selectors.Count == 0 ? "CASE ELSE" : $"CASE {string.Join(", ", arm.Selectors.Select(this.FormatSelector))}");
      this.Block(arm.Body);
    }
    --this._indent;
    this.Line("END SELECT");
  }

  /// <summary>A <c>DATA</c> item, in quotes where it would not be read back as itself without them.</summary>
  private static string DataItem(string item, bool isOnly)
    => item.Length == 0 ? isOnly ? "\"\"" : ""
      : item != item.Trim() || item.AsSpan().IndexOfAny(",:'_") >= 0 ? $"\"{item}\"" : item;

  /// <summary>pb36 $RESOURCE: pb35 gets the same bytes as DIM + READ loop over labeled DATA lines.</summary>
  private void WriteResource(ResourceStmt res) {
    var key = res.Name + "()";
    if (!this._model.ModuleVariables.TryGetValue(key, out var symbol) || !this._model.ResourceData.TryGetValue(symbol, out var bytes))
      return;   // binder already reported the unreadable file
    var id = ++this._tempCounter;
    var dataLabel = $"Sres{id}";
    var counter = $"Sresi{id}%";
    this.Line($"DIM {res.Name}(0 TO {bytes.Length - 1}) AS BYTE");
    this.Line($"RESTORE {dataLabel}");
    this.Line($"FOR {counter} = 0 TO {bytes.Length - 1}");
    this.Line($"  READ {res.Name}({counter})");
    this.Line("NEXT");
    this.LineNoIndent($"{dataLabel}:");
    for (var i = 0; i < bytes.Length; i += 16)
      this.Line("DATA " + string.Join(", ", bytes.Skip(i).Take(16)));
  }

  private static string Quote(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";

  // The saved error code a CATCH body reads where the source says ERR (null outside a CATCH).
  private string? _errAlias;

  private void WriteTry(TryStmt s) {
    // TRY/CATCH/FINALLY on pb35 ON ERROR. A fault jumps to the catch label, which saves ERR and
    // leaves the handler with RESUME - so the CATCH/FINALLY code runs as ordinary code, where a new
    // fault or a re-raise reaches the handler outside this TRY instead of re-entering this one, and
    // the handler lexically armed at TRY entry is re-armed at the join (ON ERROR GOTO 0 when none),
    // mirroring the codegen's restore of the entry handler. RESUME and ON ERROR GOTO 0 both clear
    // ERR, so the CATCH body reads the saved code wherever the source reads ERR.
    var id = ++this._tempCounter;
    var catchLabel = $"Strycatch{id}";
    var joinLabel = $"Stryjoin{id}";
    var errVar = $"Stryerr{id}%";
    var previous = this._currentOnError;
    if (s.Catch is null && s.Finally is null) {
      this.Block(s.Body);
      return;
    }
    var leave = new LiftedLeave(id);
    this.Line($"{errVar} = 0");
    var entry = this._sb.Length;
    this.Line($"ON ERROR GOTO {catchLabel}");
    this._currentOnError = catchLabel;
    this.BlockIn(new(new(s.Body), joinLabel, leave), s.Body);
    this.Line($"GOTO {joinLabel}");
    this.LineNoIndent($"{catchLabel}:");
    this.Line($"{errVar} = ERR");
    this.Line($"RESUME {joinLabel}");
    this.LineNoIndent($"{joinLabel}:");
    this.Line($"ON ERROR GOTO {previous}");
    this._currentOnError = previous;
    if (s.Catch is { } c) {
      // the CATCH chain (with its own re-raise of an unmatched error) runs only after a fault
      this.Line($"IF {errVar} <> 0 THEN");
      var savedAlias = this._errAlias;
      this._errAlias = errVar;
      var finallyLabel = $"Stryfinally{id}";
      var leftBody = leave.Jumps.Count;
      if (s.Finally is null)
        this.Block(c);   // the handler is back already, so a jump out has nothing left to do
      else
        this.BlockIn(new(new(c), finallyLabel, leave), c);
      this._errAlias = savedAlias;
      this.Line("END IF");
      if (leave.Jumps.Count > leftBody)
        this.LineNoIndent($"{finallyLabel}:");
      if (s.Finally is { } f1)
        this.WriteBlockUnindented(f1);
    } else {
      // no CATCH, only FINALLY (the DEFER shape): the cleanup runs on both edges, and a fault is
      // re-raised after it - the saved code, because the cleanup may fault and handle errors itself
      this.WriteBlockUnindented(s.Finally!);
      this.Line($"IF {errVar} <> 0 THEN ERROR {errVar}");
    }
    if (leave.Jumps.Count > 0)
      this._sb.Insert(entry, $"{new string(' ', this._indent * 2)}{leave.Variable} = 0\n");
    this.WriteLeaving(leave);
  }

  private void WriteBlockUnindented(IReadOnlyList<Statement> body) {
    foreach (var statement in body)
      this.WriteStatement(statement);
  }

  /// <summary>
  /// ARENA: its scratch arrays become ordinary dynamic arrays (REDIM, emitted where their DIM
  /// ARENA stood) and the region's group release becomes an ERASE that runs on every exit - the
  /// normal one and a fault, which is then re-raised - exactly the TRY/FINALLY shape.
  /// </summary>
  private void WriteArena(ArenaStmt arena) {
    var arrays = arena.Body.OfType<DimStmt>().Where(d => d.Class == ArrayClass.Arena)
      .SelectMany(d => d.Variables).Select(v => new NameExpr(v.Position, v.Name, v.Suffix)).ToList();
    this.Line("' ARENA: scratch arrays, released on every exit");
    this.WriteTry(new TryStmt(arena.Position, arena.Body, null, arrays.Count > 0 ? [new EraseStmt(arena.Position, arrays)] : []));
  }

  private string FormatSelector(CaseSelector c) {
    // PowerBASIC's relation is bare - CASE > 15; written CASE IS > 15 it would read IS as a variable
    if (c.IsComparison is { } cmp)
      return $"{ComparisonText(cmp)} {this.Expr(c.Value!)}";
    if (c.RangeUpper is { } hi)
      return $"{this.Expr(c.Value!)} TO {this.Expr(hi)}";
    return this.Expr(c.Value!);
  }

  // ---- expressions ------------------------------------------------------------------------------

  private string Expr(Expression e, int parentPrec = 0) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => this.Expr(e, parentPrec));
    // a parenthesized variable argument keeps its parentheses: they are what makes it a copy
    if (e is ParenArgExpr paren)
      return $"({this.Expr(paren.Value)})";
    // binder lowerings: emit the desugared / rewritten / constant-folded core form pb35 understands
    if (this._model.Desugared.TryGetValue(e, out var desugared))
      return this.Expr(desugared, parentPrec);
    if (this._model.RewrittenIndex.TryGetValue(e, out var rewritten))
      return this.Expr(rewritten, parentPrec);
    // a value-position ternary hoisted to a temp (see HoistConditionals): emit the temp's name
    if (this._exprSubst.TryGetValue(e, out var temp))
      return temp;
    if (this._model.ResolvedConstants.TryGetValue(e, out var constant))
      return constant.ToString(System.Globalization.CultureInfo.InvariantCulture);

    var text = e switch {
      IntegerLiteralExpr x => this.FormatInt(x),
      // pb35 has no integer wider than QUAD, so an exact pb36 wide literal is written as its plain
      // decimal digits, which PB 3.5 reads as a floating-point constant - the same down-translation
      // the writer applies to WIDE variables (declared QUAD) rather than an uncompilable marker.
      WideIntegerLiteralExpr x => Paren(parentPrec, x.Value.Sign < 0 ? 0 : 99,
        x.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),
      FloatLiteralExpr x => this.FormatFloatLiteral(x),
      StringLiteralExpr x => "\"" + x.Value.Replace("\"", "\"\"") + "\"",
      NamedConstantExpr x => "%" + x.Name,
      NameExpr { Name: var errName } when this._errAlias is { } alias && errName.Equals("ERR", StringComparison.OrdinalIgnoreCase) => alias,
      CallOrIndexExpr { Name: var errCall, Arguments.Count: 0 } when this._errAlias is { } alias2 && errCall.Equals("ERR", StringComparison.OrdinalIgnoreCase) => alias2,
      NameExpr x when this.CaptureCellOf(x) is { } cell => cell,
      NameExpr x => (this._nameRemap is { } m && m.TryGetValue(x.Name, out var rn) ? rn : Id(x.Name)) + Suffix(x.Suffix),   // remap a renamed overload's result; Id() maps synthesized locals
      // O25 pure-function folding: a foldable constant-argument call becomes its computed literal
      CallOrIndexExpr x when this._folds is { } folds && folds.TryGetValue(x, out var folded) => FormatConstant(folded),
      // CODEPTR32(func) used as a delegate value points at a BYREF-result thunk wrapping the function
      CallOrIndexExpr x when x.Name.Equals("CODEPTR32", StringComparison.OrdinalIgnoreCase) && this.DelegateTarget(x) is { } tgt => $"CODEPTR32({this.GetThunk(tgt)})",
      CallOrIndexExpr x when this.SizedIntrinsic(x) is { } sized => sized,
      CallOrIndexExpr x => $"{this.CallName(x, x.Name, x.Suffix)}({this.RenderArgs(x, x.Arguments)})",
      // an AT-overlay member routes through its union view (v.lo -> v.Sv1.lo)
      MemberExpr x when this.LoweredType(x.Target) is UdtType mu && this._memberPaths.TryGetValue((mu.Name, x.Member), out var path) => $"{this.Expr(x.Target, 99)}.{path}{Suffix(x.Suffix)}",
      MemberExpr x => $"{this.Expr(x.Target, 99)}.{Id(x.Member)}{Suffix(x.Suffix)}",   // synthesized backing fields ($Current/$state) -> pb35-valid
      IndexExpr x => $"{this.Expr(x.Target, 99)}({this.JoinArgs(x.Arguments)})",
      PtrDerefExpr { Pointer: MemberExpr field, Index: null } when !this._exprSubst.ContainsKey(field)
        => $"{this.Expr(field.Target, 99)}.@{field.Member}",
      PtrDerefExpr x => $"@{this.Expr(x.Pointer, 99)}{(x.Index is { } i ? $"[{this.Expr(i)}]" : "")}",
      ByValArgExpr x => $"BYVAL {this.Expr(x.Value)}",
      AnyMatchExpr x => $"ANY {this.Expr(x.Value)}",
      FromEndExpr x => $"^{this.Expr(x.Index)}",
      FileNumberExpr x => this.Expr(x.Number),
      NothingExpr => "NOTHING",
      TupleExpr x => $"({this.JoinArgs(x.Elements)})",
      CoalesceExpr x => Paren(parentPrec, 0, $"{this.Expr(x.Value, 1)} ?? {this.Expr(x.Fallback, 0)}"),
      IfExpr x => $"IIF({this.Expr(x.Condition)}, {this.Expr(x.WhenTrue)}, {this.Expr(x.WhenFalse)})",
      NewExpr x => $"{x.TypeName}({string.Join(", ", x.Fields.Select(f => $"{f.Field} := {this.Expr(f.Value)}"))})",
      NamedArgExpr x => $"{x.Name} := {this.Expr(x.Value)}",
      // an inline lambda lifts to a top-level FUNCTION; its delegate value is a thunk's code pointer
      LambdaExpr x when this._model.LambdaProcs.TryGetValue(x, out var lifted) => $"CODEPTR32({this.GetThunk(lifted)})",
      LambdaExpr x => $"FUNCTION({string.Join(", ", x.Parameters.Select(this.FormatParam))})" + (x.ReturnType is { } rt ? $" AS {this.TypeNameText(rt)}" : "") + $" = {this.Expr(x.Body)}",
      ArrayLiteralExpr x => "{" + string.Join(", ", x.Elements.Select(this.FormatElement)) + "}",
      InterpolatedStringExpr x => this.FormatInterpolation(x),
      UnaryExpr x => this.Unary(x, parentPrec),
      BinaryExpr x => this.Binary(x, parentPrec),
      _ => $"/* {e.GetType().Name} */",
    };
    // an INT8 is stored as its BYTE pattern: a read of the storage is its signed value
    return this.IsSByteRead(e) ? $"{this.Need("S8")}({text})" : text;
  }

  private string FormatElement(CollectionElement el) => el switch {
    ValueElement v => this.Expr(v.Value),
    RangeElement r => $"{this.Expr(r.Lo)} TO {this.Expr(r.Hi)}",
    SpreadElement { IsSlice: true } s => $"..{this.Expr(s.Source)}({(s.SliceLo is { } lo ? this.Expr(lo) : "")} TO {(s.SliceHi is { } hi ? this.Expr(hi) : "")})",
    SpreadElement s => $"..{this.Expr(s.Source)}",
    _ => "",
  };

  private string FormatInterpolation(InterpolatedStringExpr x) {
    var sb = new StringBuilder("$\"");
    foreach (var p in x.Parts)
      if (p.Literal is { } lit)
        sb.Append(lit.Replace("\"", "\"\""));
      else
        sb.Append('{').Append(this.Expr(p.Hole!)).Append(p.Format is { } f ? ":" + f : "").Append('}');
    return sb.Append('"').ToString();
  }

  private string Unary(UnaryExpr x, int parentPrec) {
    var op = x.Op == UnaryOp.Negate ? "-" : "NOT ";
    var prec = x.Op == UnaryOp.Negate ? 9 : 2;
    return Paren(parentPrec, prec, op + this.Expr(x.Operand, prec));
  }

  private string Binary(BinaryExpr x, int parentPrec) {
    if (this.SizedBinary(x, parentPrec) is { } sized)
      return sized;
    // Scaled pointer arithmetic ptr +* i / ptr -* i has no pb35 operator; lower it to the equivalent
    // unscaled byte arithmetic ptr +/- i * sizeof(target), the same scaling @p[i] uses.
    if (x.Op is BinaryOp.PointerAdd or BinaryOp.PointerSub && this.LoweredType(x.Left) is PointerType pt) {
      var op = x.Op == BinaryOp.PointerAdd ? "+" : "-";
      return Paren(parentPrec, 4, $"{this.Expr(x.Left, 4)} {op} {this.Expr(x.Right, 8)} * {pt.Target.Size}");
    }
    // A shift has no pb35 operator usable in expression position (SHL/SHR parse only inside PRINT).
    // In a statement the hoister has already replaced it by a temp and a SHIFT/ROTATE statement;
    // what reaches here is either a shift with an exact multiply/integer-divide equivalent (the
    // unsigned/masked values bit-fields use) or one in a position nothing can be hoisted out of (a
    // loop condition), which keeps the same arithmetic form as the nearest readable rendering.
    if ((this.HasPureShiftForm(x) || x.Op is BinaryOp.ShiftLeft or BinaryOp.ShiftRightLogical) && this.ConstInt(x.Right) is { } k && k is >= 0 and < 31) {
      var factor = 1L << (int)k;
      return x.Op == BinaryOp.ShiftLeft
        ? Paren(parentPrec, 7, $"{this.Expr(x.Left, 7)} * {factor}")
        : Paren(parentPrec, 6, $"{this.Expr(x.Left, 6)} \\ {factor}");
    }
    var prec = Precedence(x.Op);
    // left-associative: the left child at the same precedence needs no parens, the right child does
    var text = $"{this.Expr(x.Left, prec)} {OperatorText(x.Op)} {this.Expr(x.Right, prec + 1)}";
    return Paren(parentPrec, prec, text);
  }

  private static string Paren(int parentPrec, int prec, string text) => prec < parentPrec ? $"({text})" : text;

  /// <summary>
  /// Narrows a SINGLE-typed expression to single precision (CSNG) when the source dialect computes
  /// floats in single throughout (the QB/PDS/TB families) but pb35 would keep a double/extended
  /// intermediate. This reproduces, at the observable point (PRINT/WRITE), the source dialect's
  /// single-precision result - the math intrinsics' SINGLE return type and single-precision arithmetic
  /// (e.g. <c>SIN(1)^2+COS(1)^2</c> = 1 in QB, .9999999999999999 as a pb35 double). The PB family
  /// keeps pb35's exact behavior (no coercion), so pb35/pb36 round-trips are untouched.
  /// </summary>
  private string CoerceFloat(Expression e) {
    var text = this.Expr(e);
    // The QB/PDS/TB families compute SINGLE-typed float expressions in single precision throughout;
    // pb35 keeps a double/extended intermediate. CSNG forces single at the observable point so the
    // pb35 recompile prints the same value (SQR(2) -> 1.414214, SIN(1)^2+COS(1)^2 -> 1). DOUBLE-typed
    // values narrow via the binder's $COMPAT intrinsic typing (EffectiveDialect), not here.
    if (this._singleFloatRuntime && this.LoweredType(e) is ScalarType { Kind: ScalarKind.Single })
      return $"CSNG({text})";
    return text;
  }

  /// <summary>Bound type of an expression, following the binder's desugar/rewrite substitution the writer also emits.</summary>
  private PbType LoweredType(Expression e) {
    if (this._model.Desugared.TryGetValue(e, out var d))
      return this.LoweredType(d);
    if (this._model.RewrittenIndex.TryGetValue(e, out var r))
      return this.LoweredType(r);
    return this._model.TypeOf(e);
  }

  /// <summary>
  /// Call arguments, reordered to positional form when the binder recorded named-argument reordering,
  /// and with omitted trailing default parameters filled in from the resolved procedure's signature -
  /// pb35 has no defaults, so the call site must pass every argument explicitly.
  /// </summary>
  private IReadOnlyList<Expression> CallArguments(object callSite, IReadOnlyList<Expression> original) {
    var args = this._model.ReorderedArguments.TryGetValue(callSite, out var reordered) ? reordered : original;
    if (this._model.CallBindings.TryGetValue(callSite, out var proc) && args.Count < proc.VisibleParameterCount) {
      var filled = args.ToList();
      for (var i = args.Count; i < proc.VisibleParameterCount; i++)
        if (proc.Parameters[i].DefaultValue is { } d)
          filled.Add(d);
      return filled;
    }
    return args;
  }

  // ---- helpers ----------------------------------------------------------------------------------

  private string JoinArgs(IReadOnlyList<Expression> args) => string.Join(", ", args.Select(a => this.Expr(a)));
  private string JoinExprs(IReadOnlyList<Expression> args) => string.Join(", ", args.Select(a => this.Expr(a)));

  private static string FilesPrefix(Expression? fileNumber, PowerBasic35Emitter w) => fileNumber is { } f ? $"{w.FileRef(f)}, " : "";

  /// <summary>A file number with its <c>#</c> sigil (the canonical PB form). Expr() renders a FileNumberExpr as its bare number, so a single sigil is always correct.</summary>
  private string FileRef(Expression fileNumber) => "#" + this.Expr(fileNumber);

  private void Block(IReadOnlyList<Statement> body) {
    ++this._indent;
    foreach (var s in body)
      this.WriteStatement(s);
    --this._indent;
  }

  private void Line(string text) => this._sb.Append(new string(' ', this._indent * 2)).Append(text).Append('\n');
  private void LineNoIndent(string text) => this._sb.Append(text).Append('\n');

  /// <summary>
  /// Renders an integer literal so re-parsing yields the same value AND keeps it integral:
  /// a magnitude beyond LONG gets a <c>&amp;&amp;</c> (QUAD) suffix so it is not promoted to a float,
  /// and a negative value at its type's boundary (e.g. INTEGER -32768, which cannot be written as
  /// <c>-(32768)</c>) is emitted as a two's-complement <c>&amp;H</c> hex pattern - the only way PB can
  /// spell it.
  /// </summary>
  private string FormatInt(IntegerLiteralExpr x) {
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    var v = x.Value;
    var suf = Suffix(x.Suffix);
    var bits = x.Suffix switch {
      TypeSuffix.Byte => 8, TypeSuffix.Integer or TypeSuffix.Word => 16,
      TypeSuffix.Long or TypeSuffix.Dword => 32, TypeSuffix.Quad => 64,
      _ => this._model.TypeOf(x) is ScalarType st ? st.ByteSize * 8 : 32,
    };
    if (x.Suffix == TypeSuffix.None && (v > int.MaxValue || v < int.MinValue)) {   // beyond LONG: force QUAD, else it re-parses as a float
      suf = "&&";
      bits = 64;
    }
    if (v >= 0)
      return v.ToString(inv) + suf;

    var signedMax = bits switch { 8 => 127L, 16 => 32767L, 32 => 2147483647L, _ => long.MaxValue };
    if (v != long.MinValue && -v <= signedMax)   // -long.MinValue overflows back to itself
      return "-" + (-v).ToString(inv) + suf;

    // boundary negative (type MinValue): spell the two's-complement bit pattern as hex
    return bits switch {
      16 => "&H" + ((ushort)v).ToString("X4") + suf,
      32 => "&H" + ((uint)v).ToString("X8") + suf,
      _ => "&H" + ((ulong)v).ToString("X16") + (suf.Length > 0 ? suf : "&&"),
    };
  }

  private string FormatFloatLiteral(FloatLiteralExpr literal) {
    // MBF64 has more precision than host double; its original decimal digits must survive rendering.
    var text = this._model.EffectiveDialect.HasMbfStorage() && literal.SourceText is { } source
      ? source : FormatFloat(literal.Value);
    return text + Suffix(literal.Suffix);
  }

  private static string FormatFloat(double v) {
    var s = v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
    return s.Contains('.') || s.Contains('E') || s.Contains('e') ? s : s + ".0";   // keep it a float literal
  }

  /// <summary>Renders a folded constant value as a pb35 literal (the O25 pure-fold result).</summary>
  private static string FormatConstant(ConstantValue c)
    => c.Text is { } t ? "\"" + t.Replace("\"", "\"\"") + "\""
      : c.Integer is { } i ? i.ToString(System.Globalization.CultureInfo.InvariantCulture)
      : FormatFloat(c.Float ?? 0);

  private static string Suffix(TypeSuffix s) => s switch {
    TypeSuffix.Integer => "%", TypeSuffix.Long => "&", TypeSuffix.Quad => "&&",
    TypeSuffix.Single => "!", TypeSuffix.Double => "#", TypeSuffix.Ext => "##",
    TypeSuffix.String => "$", TypeSuffix.Flex => "$$",
    TypeSuffix.Byte => "?", TypeSuffix.Word => "??", TypeSuffix.Dword => "???",
    TypeSuffix.Fix => "@", TypeSuffix.Bcd => "@@",
    _ => "",
  };

  private static string OperatorText(BinaryOp op) => op switch {
    BinaryOp.Add => "+", BinaryOp.Subtract => "-", BinaryOp.Multiply => "*", BinaryOp.Divide => "/",
    BinaryOp.IntegerDivide => "\\", BinaryOp.Modulo => "MOD", BinaryOp.Power => "^",
    BinaryOp.Equal => "=", BinaryOp.NotEqual => "<>", BinaryOp.Less => "<", BinaryOp.Greater => ">",
    BinaryOp.LessEqual => "<=", BinaryOp.GreaterEqual => ">=",
    BinaryOp.And => "AND", BinaryOp.Or => "OR", BinaryOp.Xor => "XOR", BinaryOp.Eqv => "EQV", BinaryOp.Imp => "IMP",
    BinaryOp.Concat => "+",   // PB 3.5 string concatenation is '+' (and works for numbers too); '&' is a long-suffix token
    BinaryOp.ShiftLeft => "SHL", BinaryOp.ShiftRightArith => "SHR", BinaryOp.ShiftRightLogical => "SHR",
    BinaryOp.RotateLeft => "ROL", BinaryOp.RotateRight => "ROR",
    BinaryOp.PointerAdd => "+*", BinaryOp.PointerSub => "-*",
    _ => "?",
  };

  // higher binds tighter; used for minimal parenthesization
  private static int Precedence(BinaryOp op) => op switch {
    BinaryOp.Power => 8,
    BinaryOp.Multiply or BinaryOp.Divide => 7,
    BinaryOp.IntegerDivide => 6,
    BinaryOp.Modulo => 5,
    BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Concat
      or BinaryOp.ShiftLeft or BinaryOp.ShiftRightArith or BinaryOp.ShiftRightLogical
      or BinaryOp.RotateLeft or BinaryOp.RotateRight or BinaryOp.PointerAdd or BinaryOp.PointerSub => 4,
    BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.Greater
      or BinaryOp.LessEqual or BinaryOp.GreaterEqual => 3,
    BinaryOp.And => 2,
    BinaryOp.Or or BinaryOp.Xor => 1,
    _ => 0,   // Eqv, Imp
  };

  private static string ComparisonText(CaseComparison c) => c switch {
    CaseComparison.Equal => "=", CaseComparison.NotEqual => "<>", CaseComparison.Less => "<",
    CaseComparison.LessEqual => "<=", CaseComparison.Greater => ">", _ => ">=",
  };

  /// <summary>Renders an <c>AS</c>-clause type from the syntax tree (a <see cref="TypeName"/>).</summary>
  private string TypeNameText(TypeName t) {
    if (t.IsProcPtr)   // a typed procedure pointer / delegate is a 32-bit code pointer in pb35
      return "DWORD";
    if (t.IsPointer)
      return $"{this.TypeNameText(t.PointerTarget!)} PTR";
    if (t.UserTypeName is { } udt) {
      if (this._model.TypeAliases.TryGetValue(udt, out var aliased))
        return this.TypeNameText(aliased);   // pb36 type alias: substitute the underlying type (chains resolve recursively)
      if (!this._model.Udts.ContainsKey(udt) && this._model.Procedures.ContainsKey(udt))
        return "DWORD";   // a named delegate type (a DECLAREd prototype's name) is a code pointer in pb35
      return this._model.EnumTypes.ContainsKey(udt) ? "INTEGER" : udt;   // ENUM names alias an integer in pb35
    }
    if (t.Builtin == BuiltinType.FixedString && t.FixedLength is { } len)
      return $"STRING * {this.Expr(len)}";
    if (t.Builtin == BuiltinType.Asciiz && t.FixedLength is { } alen)
      return $"ASCIIZ * {this.Expr(alen)}";
    return BuiltinText(t.Builtin);
  }

  // pb36-only integers: an INT8 is stored as its BYTE pattern, a QWORD as its QUAD pattern, and a
  // wide integer as the UNION of 16-bit words the native code keeps (see PowerBasic35Emitter.SizedIntegers)
  private static string BuiltinText(BuiltinType b) => b switch {
    BuiltinType.SByte => "BYTE", BuiltinType.QWord => "QUAD",
    BuiltinType.Int128 or BuiltinType.UInt128 => WideTypeName(128),
    BuiltinType.Int256 or BuiltinType.UInt256 => WideTypeName(256),
    BuiltinType.Int512 or BuiltinType.UInt512 => WideTypeName(512),
    _ => b.ToString().ToUpperInvariant(),
  };

  private static bool IsWideBuiltin(TypeName? t)
    => t is { IsPointer: false, UserTypeName: null } && t.Builtin is BuiltinType.Int128 or BuiltinType.UInt128
      or BuiltinType.Int256 or BuiltinType.UInt256 or BuiltinType.Int512 or BuiltinType.UInt512;

  /// <summary>The declared storage of a variable, field or parameter: an INT8 is its BYTE (a computed value is an INTEGER, see <see cref="TypeText"/>).</summary>
  private static string StorageText(PbType type) => type switch {
    ScalarType { Kind: ScalarKind.SByte } => "BYTE",
    _ => TypeText(type),
  };

  private static string TypeText(PbType type) => type switch {
    ScalarType { Kind: ScalarKind.Integer } => "INTEGER", ScalarType { Kind: ScalarKind.Long } => "LONG",
    ScalarType { Kind: ScalarKind.Quad } => "QUAD", ScalarType { Kind: ScalarKind.Byte } => "BYTE",
    ScalarType { Kind: ScalarKind.Word } => "WORD", ScalarType { Kind: ScalarKind.Dword } => "DWORD",
    ScalarType { Kind: ScalarKind.Single } => "SINGLE", ScalarType { Kind: ScalarKind.Double } => "DOUBLE",
    ScalarType { Kind: ScalarKind.Ext } => "EXT", ScalarType { Kind: ScalarKind.SByte } => "INTEGER",
    ScalarType { Kind: ScalarKind.QWord } => "QUAD",
    MbfType mbf => mbf.IsDouble ? "DOUBLE" : "SINGLE",
    StringType or FlexType => "STRING", FixedStringType f => $"STRING * {f.Length}",
    AsciizType a => $"ASCIIZ * {a.Length}",
    WideIntType w => WideTypeName(w.ByteSize * 8),
    PointerType p => $"{TypeText(p.Target)} PTR",
    ProcPtrType => "DWORD",    // a code pointer / fat delegate is a 32-bit value in pb35
    UdtType u => Id(u.Name),   // monomorphized generics carry @ in the name (Box@Long)
    _ => "INTEGER",
  };
}
