using PowerBasic.Compiler.Hir;
using PowerBasic.Compiler.Numerics;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// Lowers high-level functions into the IR in clang-style alloca/load/store form: every
/// scalar variable gets an entry-block alloca, reads/writes become load/store, control
/// flow becomes explicit blocks and branches. A later mem2reg pass promotes the
/// allocas to SSA. <see cref="TryLowerModule"/> lowers the whole program - the main
/// body as <c>@main</c> plus each user SUB/FUNCTION whose signature and body fit the
/// supported subset. It models numeric, pointer, record and dynamic-string procedure values,
/// including BYREF addresses and the ownership transfers required by BYVAL strings and results.
/// Anything outside the subset leaves that function as a declaration, so the IR is only built for
/// code it models exactly.
/// </summary>
public sealed partial class IrLowering {

  private readonly SemanticModel _model;
  private readonly IReadOnlyDictionary<ProcedureSymbol, IrFunction>? _procMap;

  /// <summary>The procedure being lowered, or null in the main body - needed to resolve inline-asm names.</summary>
  private ProcedureSymbol? _proc;
  private readonly IrModule? _module;
  private readonly Dictionary<VariableSymbol, IrValue> _addr = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// Symbols whose storage must be ONE location for the whole program rather than a frame slot:
  /// a STATIC local (it has to survive the call) and any module-level variable a procedure can
  /// reach (main and that procedure must see the same cell). Shared across the per-procedure
  /// lowering instances, so every function resolves such a symbol to the same global.
  /// </summary>
  private readonly Dictionary<VariableSymbol, IrGlobalVariable>? _sharedStorage;

  /// <summary>Module-level symbols some PROCEDURE reads or writes, so main cannot keep them in its frame.</summary>
  private readonly HashSet<VariableSymbol>? _escapesToProcedures;

  /// <summary>
  /// BASICA/GW source lines control can never reach. Their text was never parsed - that is what
  /// <see cref="DeferredSourceStmt"/> means - so lowering one would decline on syntax the language
  /// says is never examined. The DIRECT emitter skips exactly this set, and it is handed in rather
  /// than recomputed so both paths agree about which lines are dead.
  /// </summary>
  private readonly IReadOnlySet<DeferredSourceStmt>? _unreachableDeferred;
  private readonly Stack<LoopContext> _loops = new();
  private readonly Dictionary<string, IrBasicBlock> _labels = new(StringComparer.OrdinalIgnoreCase);
  private readonly ConstantFolder _folder;
  private readonly bool _usesGraphicsWindow;

  private IrFunction _fn = null!;
  private IrBasicBlock _entry = null!;
  private int _entryAllocaCount;
  private (IrAlloca Handler, IrAlloca Bp, IrAlloca Sp)? _generatorHandlerSlots;
  private IrBuilder _b = null!;
  private int _seq;
  private VariableSymbol? _resultVar;
  private bool _isMain;

  // GOSUB/RETURN: a fixed-depth return-id stack (PB allows nested GOSUB) plus a single
  // dispatch block that pops the top id and switches back to the matching continuation.
  private const int GosubStackDepth = 64;
  private IrValue? _gosubStack;
  private IrValue? _gosubSp;
  private IrBasicBlock? _gosubDispatch;
  private IrSwitch? _gosubSwitch;
  private readonly List<(int Id, IrBasicBlock Cont)> _gosubConts = new();
  private int _gosubSeq;

  // DATA/READ/RESTORE: every DATA item program-wide is packed into one byte blob - each
  // item is a 2-byte little-endian length followed by its raw bytes. A module-global i32
  // cursor holds the current byte offset; READ decodes the item there and advances.
  private DataLayout? _dataLayout;
  private readonly record struct DataLayout(byte[] Blob, IReadOnlyDictionary<string, int> LabelOffsets);

  private readonly record struct LoopContext(ExitKind Kind, IrBasicBlock Exit, IrBasicBlock Continue);

  private IrLowering(SemanticModel model, IReadOnlyDictionary<ProcedureSymbol, IrFunction>? procMap, IrModule? module,
      Dictionary<VariableSymbol, IrGlobalVariable>? sharedStorage = null, HashSet<VariableSymbol>? escapesToProcedures = null,
      IReadOnlySet<DeferredSourceStmt>? unreachableDeferred = null) {
    this._unreachableDeferred = unreachableDeferred;
    this._sharedStorage = sharedStorage;
    this._escapesToProcedures = escapesToProcedures;
    this._model = model;
    this._procMap = procMap;
    this._module = module;
    this._folder = new ConstantFolder(model.Equates);
    this._usesGraphicsWindow = AllProgramBodies(model)
      .SelectMany(body => Syntax.Ast.AstWalker.DescendantNodes(body))
      .Any(node => node is CommandStmt { Keyword: "WINDOW" or "WINDOW SCREEN" });
    // -EB/-EN/-EO/-ES preset the traps; the module body starts from them and its own $ERROR
    // directives toggle them from there
    var preset = model.DefaultRuntimeChecks;
    (this._checkBounds, this._checkOverflow, this._checkNumeric)
      = (preset.Bounds, preset.Overflow, preset.Numeric);
    this._armed = ArmedForProcedures(model);
    this._armedContracts = ContractsArmedForProcedures(model);
    if (module is not null && (this._armed.Overflow || preset.Overflow))
      module.HasOverflowChecking = true;
    this._checkStack = this._armed.Stack;
  }

  /// <summary>Lowers just the main body into an <c>@main</c> function (no procedures), or null if unsupported.</summary>
  public static IrFunction? TryLowerMainBody(SemanticModel model) {
    try {
      var hir = BoundAstToHir.Lower(model);
      var lowering = new IrLowering(model, null, null);
      var fn = new IrFunction("main", IrType.Void);
      lowering.LowerBodyInto(fn, hir.EntryPoint.Body, null);
      return fn;
    } catch (IrLoweringException) {
      return null;
    }
  }

  /// <summary>Lowers the whole program into a module; declines (null) only if the main body is unsupported.</summary>
  public static IrModule? TryLowerModule(SemanticModel model) => TryLowerModule(model, out _);

  /// <summary>
  /// As <see cref="TryLowerModule(SemanticModel)"/>, but also reports WHY the lowering declined -
  /// the construct that fell outside the modelled subset. A caller can put that in a diagnostic
  /// instead of a generic "unsupported", which is the difference between a usable message and a
  /// shrug.
  /// </summary>
  public static IrModule? TryLowerModule(SemanticModel model, out string? declinedBecause)
    => TryLowerModule(model, null, out declinedBecause);

  /// <summary>As above, for a flat target when <paramref name="flatArrayDescriptors"/> says so (see <see cref="IrModule.FlatArrayDescriptors"/>).</summary>
  public static IrModule? TryLowerModule(SemanticModel model, bool flatArrayDescriptors, out string? declinedBecause)
    => TryLowerModule(model, flatArrayDescriptors, null, out declinedBecause);

  /// <summary>As above, skipping the BASICA/GW-BASIC text <paramref name="unreachableDeferred"/> names, which control cannot reach.</summary>
  public static IrModule? TryLowerModule(SemanticModel model, bool flatArrayDescriptors,
      IReadOnlySet<DeferredSourceStmt>? unreachableDeferred, out string? declinedBecause) {
    ArgumentNullException.ThrowIfNull(model);
    return HirToMir.Lower(BoundAstToHir.Lower(model), unreachableDeferred, out declinedBecause, flatArrayDescriptors);
  }

  /// <summary>
  /// As above, with the BASICA/GW lines control cannot reach. The caller computes that set because the
  /// DIRECT emitter needs the identical one; recomputing it here would be a second answer to a
  /// question that must have one.
  /// </summary>
  public static IrModule? TryLowerModule(SemanticModel model,
      IReadOnlySet<DeferredSourceStmt>? unreachableDeferred, out string? declinedBecause, bool unwindRecords = false) {
    ArgumentNullException.ThrowIfNull(model);
    return HirToMir.Lower(BoundAstToHir.Lower(model), unreachableDeferred, out declinedBecause, unwindRecords: unwindRecords);
  }

  /// <summary>Builds MIR from an already formed HIR module.</summary>
  internal static IrModule? LowerHirToMir(HirModule hir,
      IReadOnlySet<DeferredSourceStmt>? unreachableDeferred, out string? declinedBecause,
      bool flatArrayDescriptors = false, bool unwindRecords = false) {
    ArgumentNullException.ThrowIfNull(hir);
    declinedBecause = null;
    var hirErrors = HirVerifier.Verify(hir);
    if (hirErrors.Count != 0) {
      declinedBecause = string.Join("; ", hirErrors);
      return null;
    }
    var model = hir.BoundModel;
    var hirProcedures = hir.Functions.Where(function => !function.IsEntryPoint).ToArray();
    // FRE is a heap query: sinking an allocation past it would change what it reports.
    // Keep this fact even if its body or result is subsequently folded away.
    static bool ContainsFre(IReadOnlyList<Statement> body) => AstWalker.DescendantNodes(body).Any(node => node switch {
      NameExpr name => name.Name.Equals("FRE", StringComparison.OrdinalIgnoreCase),
      CallOrIndexExpr call => call.Name.Equals("FRE", StringComparison.OrdinalIgnoreCase),
      _ => false,
    });
    var module = new IrModule(model.FileName, model.Dialect, model.CompatDialect) {
      FlatArrayDescriptors = flatArrayDescriptors,
      UnwindRecords = unwindRecords,
      ResumesInProcedures = ResumesInProcedures(model),
      FarProcedures = model.ProcedureList.Any(proc => proc.CodeSegment > 0),
      AllocationSinkingDenied = ContainsFre(model.MainBody)
        || model.ProcedureList.Any(proc => proc.Body is { } body && ContainsFre(body))
        || model.MetaStatements.Any(meta => meta.Command.Equals("STRING", StringComparison.OrdinalIgnoreCase)),
    };
    // $STRING n caps every string's length; the DOS runtime holds it in rt_strmaxlen, the portable one here
    if (model.MetaStatements.FirstOrDefault(meta => meta.Command.Equals("STRING", StringComparison.OrdinalIgnoreCase))
        is { Arguments: [{ Kind: TokenKind.IntegerLiteral } granularity, ..] })
      module.StringLengthLimit = IrModule.StringLengthLimitFor(granularity.IntegerValue);
    var procMap = new Dictionary<ProcedureSymbol, IrFunction>(ReferenceEqualityComparer.Instance);

    // An EXTERNAL procedure is included too, as a signature with no body - which is exactly what
    // IrFunction calls a declaration. It has no code to lower and never will: DECLARE FUNCTION
    // AddInts%(BYVAL a%, BYVAL b%) names a symbol another object file supplies. Leaving it out of
    // the map meant every CALL to one declined, and the program with it, for want of a callee that
    // was never going to have a body.
    // ...over the EMISSION list as well as the name table, because a name table cannot hold all of
    // them: a lifted lambda is keyed by the expression it was written as, and an overload past the
    // first shares its name with the one that got there first. The direct emitter emits from
    // ProcedureList, so a body it emits and this map lacks is a body nothing routed can call - which
    // is what left "$lambda$1 has no lowered function" and every second overload behind.
    foreach (var function in hirProcedures) {
      var proc = function.Procedure!;
      if (!TrySignature(model, proc, flatArrayDescriptors, out var irfn))
        continue;
      procMap.Add(proc, irfn!);
      module.AddFunction(irfn!);
    }

    var shared = new Dictionary<VariableSymbol, IrGlobalVariable>(ReferenceEqualityComparer.Instance);
    var escapes = ModuleVariablesUsedByProcedures(model);
    // A COMMON variable needs a DATA cell rather than a frame slot, whether or not any procedure
    // reads it. The CHAIN handoff is copied by the runtime, and rt_chwrite/rt_chread take their
    // buffer as a bare offset with DS assumed - so a COMMON value in the frame would be streamed
    // from the wrong segment. Naming it here is also what makes both back ends address the SAME
    // storage: the codegen resolves g.<name> to the direct emitter's own cell.
    foreach (var symbol in CommonVariables(model))
      escapes.Add(symbol);
    // A FIELD variable needs one for the same reason and a stronger one: rt_fldadd keeps the ADDRESS
    // of the handle cell in a table and the record walk dereferences it later, long after the
    // statement that registered it - through DS, and with no segment of its own to check against.
    foreach (var symbol in FieldTargets(model))
      escapes.Add(symbol);
    // An array PASSED to a procedure escapes into it, and naming cannot see that: the callee refers
    // to its own parameter, so ModuleVariablesUsedByProcedures never mentions the array. Left in a
    // frame slot, its descriptor is private to this body while the callee - which receives a pointer
    // to the DIRECT emitter's packed block - rewrites that one instead. A REDIM in the callee then
    // lands somewhere the caller does not read: DIFF124 answered the OLD upper bound with the new
    // block's contents visible through it, which prints a stale number rather than faulting.
    foreach (var symbol in ArraysPassedToProcedures(model))
      escapes.Add(symbol);
    PrepareRecordLayouts(model, module, escapes);
    var main = new IrFunction("main", IrType.Void);
    module.AddFunction(main);
    IrFunction? moduleEventDispatcher = null;
    // Microsoft event declarations always name module labels, even inside a procedure.
    var moduleRegistrations = CollectEventRegistrations(hir.EntryPoint.Body);
    var microsoftRegistrations = model.EffectiveDialect.Family() == DialectFamily.Microsoft
      ? moduleRegistrations.Concat(hirProcedures.SelectMany(f => CollectEventRegistrations(f.Body))).ToArray()
      : null;
    // A module handler needs a callable entry when another BASIC procedure is executing.
    // The two entries share module storage, not their temporary frame or GOSUB return stack.
    if (hirProcedures.Any(f => f.Procedure is { IsExternal: false })
        && (microsoftRegistrations ?? moduleRegistrations).Any(IsSupportedEventRegistration)) {
      escapes.UnionWith(model.ModuleVariables.Values);
      moduleEventDispatcher = module.AddFunction(new IrFunction(".event.dispatch", IrType.Void,
        [new IrArgument(IrType.I16, 0, "poll.only")]) { NoInline = true });
      var entry = new IrBuilder(main.CreateBlock("entry"));
      entry.Call(IrType.Void, moduleEventDispatcher, IrBuilder.ConstInt(IrType.I16, 0));
      entry.Ret();
    }
    try {
      new IrLowering(model, procMap, module, shared, escapes, unreachableDeferred) {
        _moduleEventDispatcher = moduleEventDispatcher,
        _isModuleEventDispatcher = moduleEventDispatcher is not null,
        _moduleEventRegistrations = microsoftRegistrations,
      }.LowerBodyInto(moduleEventDispatcher ?? main, hir.EntryPoint.Body, null);
    } catch (IrLoweringException e) {
      declinedBecause = e.Message;
      return null;
    }

    foreach (var hirFunction in hirProcedures) {
      var proc = hirFunction.Procedure!;
      if (!procMap.TryGetValue(proc, out var irfn))
        continue;
      if (proc.IsExternal)
        continue;                                      // no body to lower, and that is the point
      try {
        new IrLowering(model, procMap, module, shared, escapes) {
          _moduleEventDispatcher = moduleEventDispatcher,
          _moduleEventRegistrations = microsoftRegistrations,
        }.LowerProcedure(hirFunction, irfn);
      } catch (IrLoweringException e) {
        irfn.ClearBody();                              // leave it a declaration; callers can still call it
        // ...and SAY SO. A cleared body leaves no trace in Functions' defined half, so a census over
        // IR functions counts this procedure in neither its numerator nor its denominator - the
        // procedure simply stops existing, and the coverage ratio goes UP because it did.
        module.RecordProcedureLoweringDecline(IrNameOf(proc), e.Message);   // keyed as the function is named
      }
    }
    return module;
  }

  /// <summary>
  /// The module-level variables at least one procedure touches. Only those need one shared cell;
  /// a module variable used solely by the main body stays an alloca there, which mem2reg promotes
  /// to an SSA register - so keeping the analysis precise is what stops "correct globals" from
  /// costing the optimizer its best case.
  /// </summary>

  /// <summary>
  /// The module arrays handed to a procedure as a whole-array argument, anywhere in the program.
  /// They reach the callee through a parameter rather than by name, which is exactly what a
  /// name-based escape analysis cannot see.
  /// </summary>
  private static IEnumerable<VariableSymbol> ArraysPassedToProcedures(SemanticModel model) {
    foreach (var body in AllProgramBodies(model))
      foreach (var node in Syntax.Ast.AstWalker.DescendantNodes(body)) {
        var arguments = node switch {
          CallStmt call when model.CallBindings.ContainsKey(call) => call.Arguments,
          CallOrIndexExpr call when model.CallBindings.ContainsKey(call) => call.Arguments,
          _ => null,
        };
        if (arguments is null)
          continue;
        foreach (var argument in arguments)
          if (argument is NameExpr or CallOrIndexExpr { Arguments.Count: 0 }
              && model.VariableBindings.TryGetValue(argument, out var symbol)
              && symbol.Type is ArrayType)
            yield return symbol;
      }
  }

  private static IEnumerable<IReadOnlyList<Statement>> AllProgramBodies(SemanticModel model) {
    yield return model.MainBody;
    foreach (var proc in model.Procedures.Values)
      if (proc.Body is { } body)
        yield return body;
  }

  private static HashSet<VariableSymbol> ModuleVariablesUsedByProcedures(SemanticModel model) {
    var used = new HashSet<VariableSymbol>(ReferenceEqualityComparer.Instance);
    foreach (var proc in model.Procedures.Values) {
      if (proc.Body is not { } body)
        continue;
      foreach (var node in Syntax.Ast.AstWalker.DescendantNodes(body)) {
        if (node is Expression e && model.VariableBindings.TryGetValue(e, out var symbol)
            && symbol.Storage == VariableStorage.Global)
          used.Add(symbol);
        // A REDIM names its array through a VariableDecl rather than an expression, so the walk above
        // cannot see it. A SUB whose only mention of a module array is `REDIM PRESERVE a(...)` looked
        // like a procedure that never touched it - and the array then got a private descriptor in the
        // SUB and another in the module body, which is two different arrays wearing one name.
        if (node is RedimStmt redim)
          foreach (var declared in redim.Variables)
            if (model.RedimBindings.TryGetValue(declared, out var target) && target.Storage == VariableStorage.Global)
              used.Add(target);
      }
    }
    return used;
  }

  /// <summary>
  /// The module's COMMON variables in DECLARATION order, which is the order CHAIN streams them into
  /// the handoff file and the order the next image reads them back out of it. The two sides agree on
  /// nothing else - there is no name or type in the file, only bytes - so the order IS the protocol.
  ///
  /// <para>
  /// A COMMON ARRAY is deliberately absent rather than reported here: the direct emitter refuses one
  /// too, and a caller that needs to say so raises it where the statement is (see
  /// <see cref="LowerChain"/>). Returning the list unconditionally keeps this callable from
  /// <see cref="TryLowerModule"/>, which runs outside the lowering's own try block.
  /// </para>
  /// </summary>
  private static List<VariableSymbol> CommonVariables(SemanticModel model) {
    var result = new List<VariableSymbol>();
    foreach (var statement in model.MainBody)
      if (statement is DimStmt { Storage: StorageClass.Common } dim)
        foreach (var v in dim.Variables) {
          var key = v.Name + v.Suffix.KeyText();
          var symbol = model.ModuleVariables.GetValueOrDefault(key)
            ?? model.ModuleVariables.GetValueOrDefault(key + "()");
          if (symbol is not null && !result.Contains(symbol))
            result.Add(symbol);
        }
    return result;
  }

  /// <summary>
  /// Every module-level string a <c>FIELD</c> statement names as a record window. The whole module
  /// body is walked rather than its top level, because a FIELD may sit inside an IF or a loop and the
  /// registration outlives the statement either way.
  /// </summary>
  private static IEnumerable<VariableSymbol> FieldTargets(SemanticModel model) {
    foreach (var node in Syntax.Ast.AstWalker.DescendantNodes(model.MainBody))
      if (node is FieldStmt field)
        foreach (var (_, target) in field.Fields)
          if (model.VariableBindings.TryGetValue(target, out var symbol))
            yield return symbol;
  }

  /// <summary>
  /// The name a procedure's IR function carries, which is its source name for all but an OVERLOAD.
  ///
  /// <para>
  /// pb36 lets several procedures share a name, and an IR module's functions are keyed by one - so
  /// every overload past the first had nowhere to live, and a program with two <c>Area</c>s routed
  /// whichever the name happened to reach. The suffix is the direct emitter's own
  /// (<c>p_Area__1</c>), so the label a routed call targets and the label the direct emitter binds are
  /// the same string; <see cref="CodeGen.CodeGenerator.CalleeLabel"/> reads it back the same way.
  /// </para>
  /// </summary>
  internal static string IrNameOf(ProcedureSymbol proc)
    => proc.OverloadIndex == 0 ? proc.Name : $"{proc.Name}__{proc.OverloadIndex}";

  /// <summary>Builds an IR signature for a procedure, or false if it is outside the supported subset.</summary>
  private static bool TrySignature(SemanticModel model, ProcedureSymbol proc, bool flat, out IrFunction? fn) {
    fn = null;
    // A CAPTURING lambda reads its outer locals through the environment that arrives in BX:CX, and
    // both halves of that now exist here: the prologue receives the pair (IrAlloca.EnvRole) and the
    // captures live in a record laid out over the enclosing procedure (IrLowering.Closures). What
    // still has no answer is a capturing lambda whose enclosing procedure is not known - the binder
    // records the pairing, and without it the record cannot be laid out at all.
    if (proc.Captures.Count > 0 && !model.LambdaEnclosing.ContainsKey(proc))
      return false;
    var ret = IrType.Void;
    var returnsClosure = false;
    // The binder already appends the BYREF result buffer and aliases the function name to it.
    // Only the internal BASIC hidden-buffer ABI is modelled here; it returns no scalar value.
    if (proc.HasSretParam && (proc.IsExternal || proc.CallConv != CallConvention.Basic))
      return false;
    if (proc.IsFunction && !proc.HasSretParam) {
      if (proc.ReturnType is StringType)
        ret = IrType.Ptr;                              // a string result IS its runtime handle
      // A DELEGATE result is eight bytes, which the type lattice has no shape for. What crosses the IR
      // is the ADDRESS of the closure the body built; where the bytes go is an ABI fact, recorded on
      // the function - see IrFunction.ReturnsClosure.
      else if (proc.ReturnType is ProcPtrType)
        (ret, returnsClosure) = flat ? (IrType.U64, false) : (IrType.Ptr, true);   // flat: the eight bytes themselves
      else if (proc.ReturnType is MbfType && !proc.IsExternal)
        ret = IrType.F80;                              // local numeric channel; storage stays encoded
      else if (proc.ReturnType is BcdType { IsFixedPoint: true })
        // A FIX cell is a scaled i64, but a FIX RESULT is not: the direct emitter's epilogue loads the
        // cell with FILD and calls rt_fixdn, so what crosses the boundary is the NUMERIC value in
        // ST(0). Returning the raw cell instead would be a second, incompatible convention - a routed
        // callee and a direct caller would disagree by a factor of ten to the pbvFixDigits power.
        ret = IrType.F80;
      // a wide integer comes back through a hidden trailing pointer (IrLowering.WideIntegers)
      else if (IsWideResultProcedure(proc))
        ret = IrType.Void;
      else if (proc.ReturnType is null || !IrTypeMapper.TryMap(proc.ReturnType, out ret) || ret.IsMbf)
        return false;
    }
    var args = new List<IrArgument>();
    foreach (var p in proc.Parameters) {
      // SEG is excluded, and so is an optional parameter a call site may really OMIT - a CDECL bracket
      // one. A pb36 parameter with a DEFAULT is optional in the source and never omitted in the IR:
      // the binder has already put the default expression in the call's positional list, so the callee
      // receives it like any other argument.
      if (p.Seg || (p.Optional && p.DefaultValue is null))
        return false;
      if (p.Type is WideIntType && (proc.IsExternal || proc.CallConv is not (CallConvention.Basic or CallConvention.Pascal)))
        return false;
      if (p.Type is UdtType or WideIntType) {
        args.Add(new IrArgument(IrType.Ptr, args.Count, p.Name));   // aggregate or wide value: BYVAL copies on entry
        continue;
      }
      if (p.Type is ArrayType) {
        // An array crosses as one near pointer to its DESCRIPTOR - never as element storage. The
        // callee reads the bounds and the data pointer out of that block, which is why an array
        // parameter has no bounds of its own to declare.
        args.Add(new IrArgument(IrType.Ptr, args.Count, p.Name));
        continue;
      }
      if (p.Type is StringType) {
        // BYVAL passes the handle itself, BYREF a pointer to the caller's handle slot - both
        // are pointers to the IR, and the existing parameter binding already does the right
        // thing with each (store the value / adopt the address)
        args.Add(new IrArgument(IrType.Ptr, args.Count, p.Name));
        continue;
      }
      // A DELEGATE crosses as its four words rather than one value: the IR's types are scalar, and
      // eight bytes of closure are not one of them. Splitting it here is what gives the pushes and the
      // incoming layout a shape the stack ABI already knows how to place - see
      // IrLowering.Delegates.AddClosureArgument for why the words are listed in this order.
      if (p.Type is ProcPtrType) {
        if (!p.ByVal || proc.CallConv is not (CallConvention.Basic or CallConvention.Pascal))
          return false;                                // BYREF / a right-to-left convention would reorder them
        args.Add(new IrArgument(IrType.I16, args.Count, p.Name + ".envseg"));
        args.Add(new IrArgument(IrType.I16, args.Count, p.Name + ".envoff"));
        args.Add(new IrArgument(IrType.I16, args.Count, p.Name + ".codeseg"));
        args.Add(new IrArgument(IrType.I16, args.Count, p.Name + ".codeoff"));
        continue;
      }
      if (!IrTypeMapper.TryMap(p.Type, out var pty) || p.ByVal && pty.IsMbf)
        return false;                                  // scalar parameters only
      args.Add(new IrArgument(p.ByVal ? pty : IrType.Ptr, args.Count, p.Name));  // BYREF parameters arrive as pointers
    }
    if (IsWideResultProcedure(proc))
      args.Add(new IrArgument(IrType.Ptr, args.Count, "wide.result"));
    if (flat && proc.ClosureEnvPtr is not null)
      args.Add(new IrArgument(IrType.Ptr, args.Count, Passes.ProcedureOrdinals.EnvironmentParameter));
    fn = new IrFunction(IrNameOf(proc), ret, args) {
      NoInline = proc.NoInline, ForceInline = proc.ForceInline, ReturnsClosure = returnsClosure,
      CodeSegment = proc.CodeSegment,
    };
    return true;
  }

  private void LowerProcedure(HirFunction hirFunction, IrFunction fn) {
    var proc = hirFunction.Procedure!;
    this._resultVar = proc.IsFunction && !proc.HasSretParam ? proc.Variables.GetValueOrDefault(proc.Name) : null;
    // The module body's $ERROR directives reach here and nowhere else - a procedure gets its own
    // IrLowering, so without this seeding every trap the program armed was silently absent from every
    // procedure. A directive INSIDE the body still toggles it from here as the statements go by.
    (this._checkBounds, this._checkOverflow, this._checkNumeric)
      = (this._armed.Bounds, this._armed.Overflow, this._armed.Numeric);
    this._checkContracts = this._armedContracts;
    this.LowerBodyInto(fn, hirFunction.Body, proc);
  }

  private void LowerBodyInto(IrFunction fn, IReadOnlyList<HirStatement> body, ProcedureSymbol? proc) {
    this._fn = fn;
    this._proc = proc;
    this._isMain = proc is null;
    this._entry = fn.CreateBlock("entry");
    this._b = new IrBuilder(this._entry);

    // bind parameters: BYVAL copies the argument into a mutable local slot; BYREF
    // takes the incoming pointer as the variable's address (reads/writes go through it)
    this.SetUpClosures(proc);

    // ...walking the IR arguments with their own index, because a source parameter is not always one
    // of them: a delegate is four (see IrLowering.Delegates), so the two run out of step from the
    // first one onwards.
    if (proc is not null)
      for (int i = 0, argument = 0; i < proc.Parameters.Count; ++i, ++argument) {
        var p = proc.Parameters[i];
        if (p.Type is WideIntType wide) {
          if (p.ByVal)
            this.CopyWide(this.SlotFor(p), fn.Parameters[argument], wide, wide);
          else
            this._addr[p] = fn.Parameters[argument];
        } else if (p.Type is UdtType pudt) {
          if (p.ByVal) {                               // BYVAL record: copy the caller's record into a private local
            var local = this.SlotFor(p);
            this.CopyBlock(local, fn.Parameters[argument], pudt);
          } else
            this._addr[p] = fn.Parameters[argument];   // BYREF record: use the caller's storage
        } else if (p.Type is ProcPtrType) {
          this.BindClosureParameter(p, fn, argument);
          argument += ClosureWords - 1;
        } else if (p.ByVal)
          this._b.Store(fn.Parameters[argument], this.SlotFor(p));
        else {
          this._addr[p] = fn.Parameters[argument];
          // A BYREF string parameter names a cell the CALLER owns, and the caller only ever hands
          // over one holding a valid handle: a null-initialised local slot, a zeroed global, an
          // element of a frame the prologue zeroes, or a temporary it stored into just now. So the
          // previous value is readable here, and an assignment through the parameter must release
          // it exactly as an assignment to a local does - without this the handle a `SUB Grow(s$)`
          // replaced was leaked once per call, and 1500 calls is OUT OF STRING SPACE on the DOS
          // heap where genuine PBC 3.50 finishes.
          if (p.Type is StringType)
            this._nullInitialisedStrings.Add(fn.Parameters[argument]);
        }
      }

    this.BindWideResult(proc, fn);

    // $ERROR STACK ON: the headroom probe, at the head of the procedure and before anything that
    // could consume more of the stack. The module body is not probed, matching the direct emitter -
    // it is the RECURSION a procedure can start that exhausts a stack, and main is entered once.
    if (proc is not null && this._checkStack)
      this._b.Call(IrType.Void, this.RuntimeFn("rt_stack_probe", IrType.Void));

    // DOS array parameters are valid caller-owned descriptors at entry. Establish the private
    // snapshot before any control flow: a first syntactic access inside a loop must not leave the
    // snapshot conditional or reload the descriptor on every iteration.
    if (!this.FlatDescriptors && proc is not null)
      foreach (var parameter in proc.Parameters)
        if (parameter.Type is ArrayType array && this._addr.ContainsKey(parameter))
          this.DynDescriptor(parameter, array.Rank);

    // pre-create a block for every label so forward GOTOs have a target
    foreach (var label in CollectHirLabels(body))
      this._labels[label] = this._fn.CreateBlock("lbl." + label);

    if (ContainsHirGosub(body)
        || (this._isMain && this._moduleEventRegistrations?.Any(IsSupportedEventRegistration) == true))
      this.SetupGosub();
    this.SetupEventTraps(body);

    // whether statements must publish their boundaries has to be known BEFORE the first one is
    // lowered: RESUME NEXT can name a statement that ran long before the handler was armed
    this._resumeTracking = ContainsHirResume(body) || this.PublishesForCallers;
    this._errorHandling = ContainsHirErrorHandling(body);
    this.FindLandings(body);

    // ...and the other half of CHAIN: whatever the PREVIOUS image left in PBCHAIN.$$$ is absorbed
    // into the COMMON cells before the first statement runs. The direct emitter writes this at the
    // head of its module body too, but only on the path where it owns that body - so a routed main
    // that did not carry it would start every chained-to pass with the values it was handed missing.
    if (this._isModuleEventDispatcher) {
      this.EnterResumableFrame(body);
      this.EmitModuleEventEntry();
    }
    this.LowerChainCommonLoad();

    // The procedure's own dynamic arrays get their descriptors - and the flags every return reads - up
    // front, so a return the source puts before an array's DIM still gives its block back.
    if (proc is not null)
      foreach (var symbol in proc.Variables.Values.Distinct(ReferenceEqualityComparer.Instance).Cast<VariableSymbol>())
        if (symbol.Type is ArrayType { IsDynamic: true } own && this.ReleasedAtReturn(symbol))
          this.DynDescriptor(symbol, own.Rank);
    this.LinkUnwindRecord(fn);
    if (!this._isModuleEventDispatcher)
      this.EnterResumableFrame(body);

    this.LowerHirStatements(body);
    this.FinishEventPolling();

    if (this._gosubSwitch is not null)              // wire each GOSUB's continuation into the shared dispatch
      foreach (var (id, cont) in this._gosubConts)
        this._gosubSwitch.AddCase(id, cont);

    if (!this.Terminated)
      this.ReturnFromFunction();
    this.FinishArmedLandings();
  }

  private void LowerHirStatements(IReadOnlyList<HirStatement> statements) {
    foreach (var statement in statements) {
      var source = statement.BoundSource;
      if (source is MetaStmt { Command: "EVENT" } eventDirective) {
        this.LowerMeta(eventDirective);
        continue;
      }
      if (this.Terminated && source is not LabelStmt)
        continue;
      if (source is not (LabelStmt or DataStmt or MetaStmt))
        this.PollEventTraps();
      if (this._resumeTracking && source is not (LabelStmt or DataStmt or MetaStmt)) {
        this.LowerHirStatementWithResumeBoundary(statement);
        continue;
      }
      this.LowerHirStatement(statement);
    }
  }

  /// <summary>Allocates the return-id stack used by GOSUB to record its call sites.</summary>
  private void SetupGosub() {
    this._gosubStack = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Count = GosubStackDepth, Name = "gosub.stack" });
    this._gosubSp = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Name = "gosub.sp" });
    this._b.Store(new IrConstantInt(IrType.I32, 0), this._gosubSp);   // builder is positioned at entry here
  }

  /// <summary>
  /// Builds (once) the shared dispatch block a plain RETURN branches to: it pops the top
  /// return id and switches back to the matching continuation. Built lazily so a program
  /// that only uses <c>RETURN &lt;label&gt;</c> never gets an unreachable dispatch block.
  /// </summary>
  private IrBasicBlock EnsureGosubDispatch() {
    if (this._gosubDispatch is not null)
      return this._gosubDispatch;
    this._gosubDispatch = this._fn.CreateBlock("gosub.dispatch");
    var noReturn = this._fn.CreateBlock("gosub.noreturn");            // RETURN with an empty stack: unreachable in well-formed code
    var saved = this._b.Block!;
    this._b.Position(this._gosubDispatch);
    var sp = this._b.Load(IrType.I32, this._gosubSp!);
    this.ReleaseEventTrap(sp);
    var top = this._b.Sub(sp, new IrConstantInt(IrType.I32, 1));
    this._b.Store(top, this._gosubSp!);                               // pop
    var id = this._b.Load(IrType.I32, this._b.Gep(this._gosubStack!, top, IrType.I32));
    this._gosubSwitch = this._b.Switch(id, noReturn);
    this._b.Position(noReturn);
    this._b.Unreachable();
    this._b.Position(saved);
    return this._gosubDispatch;
  }

  private static IEnumerable<string> CollectLabels(IReadOnlyList<Statement> statements)
    => AstWalker.BlockPreOrder(statements).OfType<LabelStmt>().Select(label => label.Name);

  private static IEnumerable<string> CollectHirLabels(IReadOnlyList<HirStatement> statements)
    => BoundSources(statements).SelectMany(source => CollectLabels([source]));

  /// <summary>The bound statements of a structured HIR body, its nested bodies included, in source order.</summary>
  private static IEnumerable<Statement> BoundSources(IEnumerable<HirStatement> statements)
    => HirWalker.PreOrder(statements).OfType<HirBoundStatement>().Select(bound => bound.Source);

  /// <summary>
  /// Whether the body resumes at a statement boundary the fault picks - <c>ON ERROR RESUME NEXT</c>,
  /// or a bare <c>RESUME</c> / <c>RESUME NEXT</c> in a handler. <c>RESUME &lt;label&gt;</c> does not
  /// count: it names its destination, so it is an ordinary branch and costs no bookkeeping.
  /// </summary>
  private static bool ContainsResume(IReadOnlyList<Statement> statements)
    => AstWalker.BlockPreOrder(statements).Any(s => s is OnErrorStmt { ResumeNext: true } or ResumeStmt { Kind: not ResumeKind.Label });

  /// <summary>
  /// Whether the body has error handling in scope at all - which is the direct emitter's own gate on
  /// ERL bookkeeping (<c>_trackResume</c>), and a WIDER condition than <see cref="ContainsResume"/>:
  /// a handler that only reads ERL and jumps to a named label needs the line number recorded, and
  /// needs no statement boundaries at all.
  /// </summary>
  private static bool ContainsErrorHandling(IReadOnlyList<Statement> statements)
    => AstWalker.BlockPreOrder(statements).Any(s => s is OnErrorStmt or ResumeStmt or HandlerArmStmt);

  // all three push a return id onto the same stack - the dispatched form no less than the two that
  // name their destination, since what it dispatches to is a GOSUB; event handlers return through
  // the ordinary GOSUB stack too
  private static bool ContainsGosub(IReadOnlyList<Statement> statements)
    => AstWalker.BlockPreOrder(statements).Any(s => s is GosubStmt or GosubPtrStmt or OnGotoStmt { IsGosub: true } or OnEventStmt);

  private static bool ContainsHirResume(IReadOnlyList<HirStatement> statements)
    => BoundSources(statements).Any(source => ContainsResume([source]));

  private static bool ContainsHirErrorHandling(IReadOnlyList<HirStatement> statements)
    => BoundSources(statements).Any(source => ContainsErrorHandling([source]));

  private static bool ContainsHirGosub(IReadOnlyList<HirStatement> statements)
    => BoundSources(statements).Any(source => ContainsGosub([source]));

  // ---- helpers -------------------------------------------------------------

  private bool Terminated => this._b.Block!.Terminator is not null;

  private IrBasicBlock NewBlock(string hint) => this._fn.CreateBlock($"{hint}{this._seq++}");

  private void ReturnFromFunction() {
    this.GiveUpFramesBelow();
    this.UnlinkUnwindRecord();
    this.ReleaseOwnedProcedureStrings();
    this.ReleaseOwnedProcedureArrays();
    this.LeaveResumableFrame();
    if (this._resultVar is null || this._proc?.HasSretParam == true || this._resultVar.Type is WideIntType) {
      this._b.Ret();
      return;
    }
    // A DELEGATE result is storage, not a value - there is nothing to load out of it - so the address
    // of the closure the body assembled is what goes back. The epilogue turns that into the four
    // registers the ABI puts it in.
    if (this._resultVar.Type is ProcPtrType && this.FlatDescriptors) {
      this._b.Ret(this._b.Load(IrType.U64, this.SlotFor(this._resultVar)));
      return;
    }
    if (this._resultVar.Type is ProcPtrType) {
      this._b.Ret(this.SlotFor(this._resultVar));
      return;
    }
    var cell = this._b.Load(this._resultVar.Type is StringType ? IrType.Ptr : MapType(this._resultVar.Type),
      this.SlotFor(this._resultVar));
    // The FIX result channel is the numeric value, not the scaled cell - see TrySignature. Coerce does
    // exactly the epilogue's FILD + rt_fixdn, because that is the same conversion spelled once.
    this._b.Ret(this._resultVar.Type is MbfType or BcdType { IsFixedPoint: true }
      ? this.Coerce(cell, this._resultVar.Type, PbType.Ext)
      : cell);
  }

  /// <summary>
  /// Releases the dynamic-string cells this procedure owns before every return. A local owns the
  /// handle currently stored in its slot, as does a BYVAL string parameter: its caller handed an
  /// owned value over. A BYREF parameter names somebody else's slot and a function result transfers
  /// its handle back to the caller, so neither belongs in this teardown.
  /// </summary>
  private void ReleaseOwnedProcedureStrings() {
    foreach (var (slot, count) in this.OwnedStrings().ToList())
      if (count == 1)
        this.FreeOwnedStringSlot(slot);
      else
        this.ReleaseStaticElements(slot, count);
  }

  /// <summary>The string cells <see cref="ReleaseOwnedProcedureStrings"/> releases: where each run starts, and how many cells it has.</summary>
  private IEnumerable<(IrValue Slot, int Count)> OwnedStrings() {
    if (this._proc is null)
      yield break;

    var seen = new HashSet<VariableSymbol>(ReferenceEqualityComparer.Instance);
    foreach (var symbol in this._proc.Variables.Values)
      if (symbol is { Storage: VariableStorage.Local, Type: StringType }
          && !ReferenceEquals(symbol, this._resultVar) && seen.Add(symbol))
        yield return (this.SlotFor(symbol), 1);
      else if (symbol is { Storage: VariableStorage.Local, Type: ArrayType { IsDynamic: false, Element: StringType } array }
          && seen.Add(symbol))
        yield return (this.SlotFor(symbol), array.ElementCount);
    foreach (var parameter in this._proc.Parameters)
      if (parameter is { ByVal: true, Type: StringType } && seen.Add(parameter))
        yield return (this.SlotFor(parameter), 1);
  }

  /// <summary>Consumes the one owned handle stored in a dynamic-string cell.</summary>
  private void FreeOwnedStringSlot(IrValue slot)
    => this._b.Call(IrType.Void, this.RuntimeFn("rt_str_free", IrType.Void, IrType.Ptr),
      this._b.Load(IrType.Ptr, slot));

  /// <summary>
  /// Lowers one <c>!</c> statement, binding every BASIC identifier it mentions to the storage that
  /// identifier names.
  ///
  /// The names are collected by ASSEMBLING the text against a throwaway target with a resolver that
  /// records what it is asked for. That is precise where a lexical scan would not be: the real parser
  /// knows which tokens are registers, which are mnemonics and which are operands, and asks about
  /// exactly the last group. Guessing that set is the failure mode this whole node exists to avoid.
  ///
  /// A name that does not bind leaves the block un-routable. It might be an equate, or something the
  /// model does not know at all; the direct emitter resolves all of those, and until a back end can
  /// too, emitting a partly-resolved block would put a name on the wrong cell without saying so.
  ///
  /// <para>
  /// A BASIC LABEL binds as well, and binds to a block rather than to storage: <c>!JNZ AddLoop</c> is
  /// a jump the CFG does not draw, and the address it needs is the block's own - the same
  /// <see cref="IrBlockAddress"/> an <c>ON ERROR</c> handler and <c>CODEPTR32</c> are named by. Which
  /// makes the protection automatic: the block is address-taken, so
  /// <see cref="IrFunction.AddressTakenBlocks"/> reports it and no CFG rewrite may merge or drop it.
  /// A jump target optimized away underneath the text would be a label the emitter never defines, and
  /// the assembler would be the first to hear about it.
  /// </para>
  ///
  /// <para>
  /// One class of name binds without carrying anything: the string-manager routines PB documents as
  /// callable from inline assembly (<c>GetStrLoc</c> and its family). Those are CODE, not storage -
  /// there is no cell to pair with them, and the frame they are called from does not enter into it -
  /// so the machine emitter resolves them to the runtime's own labels and this pass need only stop
  /// treating them as unknown. <c>CALL GetStrLoc</c> was the single unbound name in the corpus's
  /// documented-ABI program; every variable in the same block, the string handle included, already
  /// bound.
  /// </para>
  /// </summary>
  private void LowerInlineAsm(InlineAsmStmt stmt) {
    var node = new IrInlineAsm(stmt.Text);
    var probe = new Asm.Assembler();
    var seen = new AsmNames(name =>
      this.AsmVariable(name) is null && this._labels.ContainsKey(name) ? probe.Lbl(name) : null);
    var parsed = new Asm.TextAssembler(probe).TryParse(stmt.Text, seen, out _);

    // A mnemonic the assembler's table has never heard of is not automatically one this compiler
    // cannot emit. POPCNT, the BMI sets and the extended SIMD maps are emitted by the ISA POLICY -
    // natively where the target has them and emulated where it does not - and the table predates all
    // of them. Asking the policy is what stops "unknown mnemonic" meaning "goes to the direct
    // emitter", which is where every BMI and POPCNT program was going.
    //
    // The NAMES still have to come from the parser, and they do: Analyze parses the operands through
    // the resolver before it decides it has no entry for the mnemonic, so a variable in one is
    // collected exactly as it would be in a MOV. Scanning the text for identifiers instead is the
    // guess this node exists to avoid - it cannot tell a register from a variable.
    //
    // A block neither of them can emit still binds its names: x86-16 declines it, but the lifter that
    // turns x86 text into IR for every other machine knows instructions the table does not (SETcc).
    var policyEmits = !parsed && PolicyEmitsEveryLine(stmt.Text);
    if (!parsed)
      foreach (var line in stmt.Text.Split('\n'))
        Asm.TextAssembler.Analyze(line, seen);

    var routable = parsed || policyEmits;
    foreach (var name in seen.Collected)
      // a VARIABLE first, exactly as the direct emitter's resolver orders it: a label sharing a
      // variable's spelling is the variable, on both paths
      if (this.AsmVariable(name) is { } symbol)
        node.Bind(name, this.SlotFor(symbol), symbol.Type is ScalarType scalar ? scalar.ByteSize
          : this.FlatDescriptors && symbol.Type is StringType ? IrInlineAsm.VirtualStringHandle : 0);
      else if (this._labels.TryGetValue(name, out var target))
        node.Bind(name, new IrBlockAddress(target));
      else if (Runtime.InlineAsmExports.Canonical(name) is null)
        routable = false;

    node.Routable = routable;
    this._b.InlineAsm(node);
    this._fn.HasInlineAsm = true;
  }

  /// <summary>
  /// Whether every line of a block the plain assembler refused is one the ISA policy owns. All of
  /// them, because a block is emitted or declined whole - one line the policy has no opinion about
  /// still has to reach an assembler that has never heard of it.
  /// </summary>
  private static bool PolicyEmitsEveryLine(string text) {
    var any = false;
    foreach (var line in text.Split('\n')) {
      if (line.Trim().Length == 0)
        continue;
      if (!CodeGen.CodeGenerator.PolicyOwnsInlineAsmLine(line))
        return false;
      any = true;
    }
    return any;
  }

  /// <summary>
  /// Records every identifier the assembler asks about, answering so that parsing continues.
  ///
  /// <para>
  /// The stand-in has to be MEMORY, not a constant. The parse must reach the same conclusions the
  /// real one will, and <c>MOV n, AX</c> with n a constant is not an instruction - answering with a
  /// constant made every write-to-a-variable block report itself unbindable.
  /// </para>
  ///
  /// <para>
  /// By the same argument a BASIC LABEL has to be answered as a label: <c>JNZ [BP+0]</c> is not an
  /// instruction either, so the memory stand-in failed the whole parse and the block reported itself
  /// unbindable for a name it could in fact bind. <paramref name="labelOf"/> is the lowering's own
  /// answer to "is this a label of this scope", so the probe reaches the same conclusion the real
  /// resolver will rather than a guess about the spelling.
  /// </para>
  /// </summary>
  private sealed class AsmNames(Func<string, Asm.Label?> labelOf) : Asm.IAsmSymbolResolver {
    public List<string> Collected { get; } = [];

    public bool TryResolve(string name, out Asm.AsmSymbol symbol) {
      if (!this.Collected.Contains(name, StringComparer.OrdinalIgnoreCase))
        this.Collected.Add(name);
      symbol = labelOf(name) is { } label
        ? Asm.AsmSymbol.OfLabel(label)
        : Asm.AsmSymbol.OfMemory(Asm.Mem.Word(Asm.Reg.BP, 0));
      return true;
    }
  }

  /// <summary>The variable an inline-asm identifier names, trying the suffix spellings PB allows.</summary>
  private VariableSymbol? AsmVariable(string name) {
    foreach (var suffix in _ASM_SUFFIXES) {
      var key = name + suffix.KeyText();
      if (this._proc?.Variables.TryGetValue(key, out var local) == true)
        return local;
      if (this._model.ModuleVariables.TryGetValue(key, out var global))
        return global;
    }
    return null;
  }

  /// <summary>Suffix spellings tried when an inline-asm name carries none, as the direct emitter tries them.</summary>
  private static readonly TypeSuffix[] _ASM_SUFFIXES = [
    TypeSuffix.None, TypeSuffix.Integer, TypeSuffix.Long, TypeSuffix.Single, TypeSuffix.Double, TypeSuffix.Ext, TypeSuffix.String,
  ];

  /// <summary>String slots this lowering has null-initialised, so a read of the previous value is sound.</summary>
  private readonly HashSet<IrValue> _nullInitialisedStrings = [];

  private IrValue SlotFor(VariableSymbol symbol) {
    if (this._addr.TryGetValue(symbol, out var existing))
      return existing;
    // A CAPTURED name is not storage this body owns - it lives in the enclosing procedure's capture
    // record, reached through the environment pointer the closure carried - so its address is that
    // far pointer plus the capture's offset, and never a slot of this frame's own.
    if (symbol.Storage == VariableStorage.Captured)
      // computed where it is used and not kept: the first use may be in one arm of an IF, the next in the other
      return this.CapturedAddress(symbol);
    // A PB INTERNAL variable (pbvFixDigits, pbvScrnCols, pbvDefSeg, ...) is not storage this pass may
    // invent. It names a cell the RUNTIME owns, initialises and reads: pbvFixDigits is the very count
    // rt_fixdn scales by, and pbvScrnCols is refreshed from the BIOS data area at startup. A frame
    // slot of the same name is a private zero that agrees with nothing - which is what a routed
    // PRINT pbvFixDigits said, against the direct emitter's 2.
    if (symbol.Storage == VariableStorage.Global
        && Runtime.DosRuntime.InternalVariableLabel(symbol.Name) is { } internalCell)
      return this.RuntimeCell(internalCell, MapType(symbol.Type));
    // A PB data pointer is a 4-byte seg:off cell and the IR's pointer is the 2-byte near offset the
    // whole program shares a segment for, so the two layouts differ. That costs nothing while the
    // cell is this lowering's own frame slot, and everything the moment a DIRECTLY EMITTED procedure
    // reads the same storage: it would load the offset from the low word and a segment from whatever
    // the high word still held. So a pointer that needs shared storage declines instead.
    if (symbol.Type is PointerType && this.NeedsSharedStorage(symbol))
      throw new IrLoweringException("pointer variable with shared storage");
    // A $RESOURCE array IS the embedded file: the whole-program codegen lays its bytes into the data
    // area under the very label g.<name> resolves to, so it has to be a named global rather than a
    // frame slot. Given one, the routed program read four zeros where the file's bytes were.
    if (this.NeedsSharedStorage(symbol) || this._model.ResourceData.ContainsKey(symbol))
      return this.GlobalFor(symbol);
    // ...and a local one of this procedure's lambdas CAPTURES lives in the capture record rather than
    // in a slot of its own. That is what makes a non-escaping closure share it by reference: the
    // lambda writing through the environment and this body writing through the name are writing to
    // the same bytes.
    if (this._captureOffsets is { } captured && captured.TryGetValue(symbol, out var within))
      return this._addr[symbol] = this.OffsetWithin(this._captureRecord!, within);
    IrAlloca alloca;
    if (symbol.Type is PointerType) {
      alloca = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.Ptr) { Name = symbol.Name });   // holds a near address
    } else if (symbol.Type is StringType or FlexType) {
      // FLEX is a string handle too - "stored like a dynamic string handle", and the binder and the
      // direct emitter both spell the pair `StringType or FlexType` wherever a handle is meant. This
      // layer was the only one that had picked up the first half and not the second.
      alloca = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.Ptr) { Name = symbol.Name });  // holds a string handle
      // ...starting EMPTY, which is both what PB says a string variable holds before its first
      // assignment and what makes the handle readable at all. An alloca is uninitialised, so anything
      // that looks at the previous value - freeing the handle an assignment replaces, most obviously -
      // would be reading whatever the frame happened to contain.
      this._entry.InsertAt(this._entryAllocaCount++, new IrStore(new IrNullPtr(), alloca));
      this._nullInitialisedStrings.Add(alloca);
    } else if (symbol.Type is FixedStringType fixedStr) {
      alloca = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I8) { Count = fixedStr.Length, Name = symbol.Name });  // inline fixed buffer
    } else if (symbol.Type is AsciizType asciiz) {
      alloca = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I8) { Count = asciiz.Length, Name = symbol.Name });   // inline NUL-terminated buffer
    } else if (symbol.Type is ArrayType arr) {
      if (arr.IsDynamic)
        throw new IrLoweringException("dynamic array");
      IrType elem;
      int count;
      if (arr.Element is StringType) {
        elem = IrType.Ptr; count = arr.ElementCount;   // an array of string handles
      } else if (arr.Element is UdtType ue) {
        elem = IrType.I8; count = arr.ElementCount * ue.Size;   // a packed buffer of records
      } else if (arr.Element is WideIntType wideElement) {
        elem = IrType.I16; count = arr.ElementCount * wideElement.Words;
      } else if (IrTypeMapper.TryMap(arr.Element, out elem)) {
        // An MBF element is still scalar STORAGE. Its typed alloca fixes the 4/8-byte stride while
        // each load/store keeps the computed element address for the MBF conversion routines; unlike
        // a scalar alloca, an array cannot be promoted away from that address by Mem2Reg.
        count = arr.ElementCount;
      } else
        throw new IrLoweringException("non-scalar array element");
      alloca = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(elem) {
        Count = count, Name = symbol.Name, IsNumericArray = arr.Element is ScalarType,
      });
      // a single cell can leave memory altogether, where no target's frame clearing reaches it
      if (count == 1 && arr.Element is StringType)
        this._entry.InsertAt(this._entryAllocaCount++, new IrStore(new IrNullPtr(), alloca));
    } else if (symbol.Type is UdtType udt) {
      alloca = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I8) {
        Count = udt.Size, Name = symbol.Name, AggregatePadding = GetAggregatePadding(udt),
        AggregateScalarBytes = GetAggregateScalarBytes(udt),
      });   // a byte-backed record buffer
    } else if (symbol.Type is WideIntType wide) {
      alloca = this._entry.InsertAt(this._entryAllocaCount++,
        new IrAlloca(IrType.I16) { Count = wide.Words, Name = symbol.Name });   // a run of words - see IrLowering.WideIntegers
    } else if (symbol.Type is ProcPtrType) {
      alloca = this._entry.InsertAt(this._entryAllocaCount++,
        new IrAlloca(IrType.I16) { Count = ClosureWords, Name = symbol.Name });   // a fat closure - see IrLowering.Delegates
    } else {
      alloca = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(MapType(symbol.Type)) { Name = symbol.Name });
    }
    alloca.IsSourceVariable = true;
    this.RegisterRecordStorage(symbol, alloca);
    this._addr[symbol] = alloca;
    return alloca;
  }

  /// <summary>Recovers declared gaps, not unobserved fields, from the concrete UDT layout.</summary>
  private static IReadOnlyList<(int Start, int End)> GetAggregatePadding(UdtType udt) {
    var padding = new List<(int Start, int End)>();
    var fields = udt.Fields.OrderBy(field => field.Offset).ToList();
    var cursor = 0;
    var hasOverlap = udt.IsUnion;
    foreach (var field in fields) {
      var end = (long)field.Offset + (long)field.Type.Size * field.ElementCount;
      if (field.Offset < 0 || end < field.Offset || end > udt.Size)
        return [];
      if (field.Offset > cursor)
        padding.Add((cursor, field.Offset));
      if (field.Offset < cursor)
        hasOverlap = true;
      cursor = Math.Max(cursor, (int)end);
    }
    if (cursor < udt.Size)
      padding.Add((cursor, udt.Size));

    // An alternative field can occupy a nested record's padding. Only descend through layouts
    // whose fields are independent; top-level gaps remain valid even in overlapping layouts.
    if (hasOverlap)
      return padding;
    foreach (var field in fields)
      if (field.Type is UdtType nested && field.ElementCount is > 0 and <= 16) {
        var gaps = GetAggregatePadding(nested);
        if (gaps.Sum(gap => (long)gap.End - gap.Start) * field.ElementCount > 16)
          continue;
        for (var i = 0; i < field.ElementCount; ++i) {
          var offset = field.Offset + i * nested.Size;
          foreach (var gap in gaps)
            padding.Add((offset + gap.Start, offset + gap.End));
        }
      }

    // Inner trailing padding and outer leading padding may be one observable byte range.
    var merged = new List<(int Start, int End)>();
    foreach (var gap in padding.OrderBy(gap => gap.Start)) {
      if (merged.Count > 0 && merged[^1].End == gap.Start)
        merged[^1] = (merged[^1].Start, gap.End);
      else
        merged.Add(gap);
    }
    return merged;
  }

  /// <summary>Proves numeric storage ranges without inferring any value for an unobserved field.</summary>
  private static IReadOnlyList<(int Start, int End)> GetAggregateScalarBytes(UdtType udt) {
    if (udt.IsUnion)
      return [];
    var fields = udt.Fields.OrderBy(field => field.Offset).ToList();
    var size = udt.Size;
    var cursor = 0;
    foreach (var field in fields) {
      var end = (long)field.Offset + (long)field.Type.Size * field.ElementCount;
      if (field.Offset < cursor || end <= field.Offset || end > size)
        return [];
      cursor = (int)end;
    }

    var ranges = new List<(int Start, int End)>();
    foreach (var field in fields) {
      if (field.Type is ScalarType or MbfType) {
        ranges.Add((field.Offset, field.Offset + field.Type.Size * field.ElementCount));
        continue;
      }
      if (field.Type is not UdtType nested)
        continue;
      var children = GetAggregateScalarBytes(nested);
      if (children.Count == 1 && children[0] == (0, nested.Size)) {
        ranges.Add((field.Offset, field.Offset + nested.Size * field.ElementCount));
        continue;
      }
      if (field.ElementCount > 16)
        continue; // bound expansion of fragmented nested layouts
      for (var i = 0; i < field.ElementCount; ++i) {
        var offset = field.Offset + i * nested.Size;
        foreach (var child in children)
          ranges.Add((offset + child.Start, offset + child.End));
      }
    }

    var merged = new List<(int Start, int End)>();
    foreach (var range in ranges) {
      if (merged.Count > 0 && merged[^1].End == range.Start)
        merged[^1] = (merged[^1].Start, range.End);
      else
        merged.Add(range);
    }
    return merged;
  }

  /// <summary>
  /// True when a frame slot would be the wrong storage: a STATIC local must outlive the call, and
  /// a module-level variable is one cell the whole program shares. Everything else stays an
  /// alloca, which mem2reg can promote to SSA - so ordinary locals lose no optimization.
  /// </summary>
  private bool NeedsSharedStorage(VariableSymbol symbol) =>
    this._sharedStorage is not null && this._module is not null
    && (symbol.Storage == VariableStorage.Static
        || (symbol.Storage == VariableStorage.Global && this._escapesToProcedures?.Contains(symbol) == true));

  /// <summary>
  /// The stable IR name of one STATIC local's process-lifetime cell. The owning procedure is part of
  /// the name because two procedures may legally declare the same local spelling without sharing it;
  /// an overload index distinguishes same-named PB 3.6 procedures while preserving readable names for
  /// the common, non-overloaded case.
  /// </summary>
  internal static string StaticGlobalName(ProcedureSymbol? procedure, VariableSymbol symbol) {
    var owner = procedure?.Name ?? "main";
    var overload = procedure is { OverloadIndex: > 0 } ? $".{procedure.OverloadIndex}" : "";
    return $"static.{owner}{overload}.{symbol.Name}";
  }

  /// <summary>The one module global backing <paramref name="symbol"/>, created on first use.</summary>
  private IrValue GlobalFor(VariableSymbol symbol) {
    if (this._sharedStorage!.TryGetValue(symbol, out var existing))
      return existing;
    var (valueType, count) = symbol.Type switch {
      StringType => (IrType.Ptr, 1),
      FixedStringType fs => (IrType.I8, fs.Length),
      AsciizType az => (IrType.I8, az.Length),
      UdtType udt => (IrType.I8, udt.Size),
      WideIntType wide => (IrType.I16, wide.Words),
      ArrayType { IsDynamic: false } arr => arr.Element switch {
        StringType => (IrType.Ptr, arr.ElementCount),
        UdtType ue => (IrType.I8, arr.ElementCount * ue.Size),
        WideIntType we => (IrType.I16, arr.ElementCount * we.Words),
        _ => (MapType(arr.Element), arr.ElementCount),
      },
      ArrayType => throw new IrLoweringException("dynamic array with shared storage"),
      _ => (MapType(symbol.Type), 1),
    };
    // The procedure qualification prevents same-named STATIC locals from aliasing; a module global
    // needs only the storage-class prefix, and its SOURCE SPELLING where the bare name is shared.
    var name = symbol.Storage == VariableStorage.Static
      ? StaticGlobalName(this._proc, symbol)
      : $"g.{this.GlobalSourceName(symbol)}";
    var suffix = 0;
    while (this._module!.FindGlobal(name) is not null)
      name = $"{name}.{++suffix}";
    var global = this._module.AddGlobal(new IrGlobalVariable(name, valueType) { Count = count });
    this._sharedStorage[symbol] = global;
    this.RegisterRecordStorage(symbol, global);
    return global;
  }

  /// <summary>
  /// What a module global is called in the IR: the source name, which reads well, except where that
  /// name alone does not say WHICH variable - and then the binder's own key, suffix and all.
  ///
  /// <para>
  /// <c>DIM total%</c> and <c>DIM total&amp;</c> are two module variables. A <c>VariableSymbol</c>
  /// carries the bare spelling, so both wanted to be <c>g.total</c>; the uniquing loop below made the
  /// second <c>g.total.1</c>, and the emitter could resolve neither - it keys the module table by the
  /// SUFFIXED spelling, and refuses to guess between two symbols a bare name matches. That was the
  /// whole of the <c>ambiguous-global</c> decline: not a shape the ABI could not express, just a name
  /// that had thrown away the one character telling the two apart.
  /// </para>
  /// <para>
  /// Only the ambiguous case is spelled out, so every other global keeps the readable name it has had
  /// and the IR text tests that read those names keep reading them.
  /// </para>
  /// </summary>
  private string GlobalSourceName(VariableSymbol symbol) {
    var sharing = 0;
    string? canonical = null;
    foreach (var (key, candidate) in this._model.ModuleVariables) {
      if (!candidate.Name.Equals(symbol.Name, StringComparison.OrdinalIgnoreCase))
        continue;
      ++sharing;
      if (ReferenceEquals(candidate, symbol))
        canonical = key;
    }
    return sharing > 1 && canonical is not null ? canonical : symbol.Name;
  }

  /// <summary>
  /// Raises a PB runtime error when <paramref name="condition"/> holds - the shape every
  /// <c>$ERROR … ON</c> trap takes in the IR. The direct emitter spells this as a conditional jump
  /// over a call; with no flags register in a target-independent IR it is an ordinary branch instead.
  ///
  /// <c>rt_error</c> does not come back - every runtime dispatches through the armed ON ERROR handler,
  /// whose RESUME continues at a statement boundary rather than here, or ends the program - so the
  /// block that calls it ends in <c>unreachable</c>. That is what makes the condition a fact on the
  /// continuation: past one divisor check the divisor is known nonzero, and a second check of it
  /// folds away, which a branch back into the continuation would forbid.
  /// </summary>
  private void RaiseWhen(IrValue condition, int code, string what) {
    var bad = this.NewBlock(what + ".trap");
    var ok = this.NewBlock(what + ".ok");
    this._b.CondBr(condition, bad, ok);

    this._b.Position(bad);
    this.Raise(new IrConstantInt(IrType.I32, code));
    this._b.Position(ok);
  }

  /// <summary>Raises BASIC error <paramref name="code"/>, which never returns (see <see cref="RaiseWhen"/>).</summary>
  private void Raise(IrValue code) {
    this._b.Call(IrType.Void, this.RuntimeFn("rt_error", IrType.Void, IrType.I32), code);
    this._b.Unreachable();
  }

  /// <summary>
  /// One subscript checked against its dimension, raising Error 9 when it falls outside. The bounds
  /// are values rather than constants because a dynamic array carries its own: a REDIM writes the
  /// lower bound and the size into the descriptor slots, so the check reads them back the same way
  /// the address arithmetic does.
  /// </summary>
  private void EmitBoundsCheck(IrValue index, IrValue lower, IrValue upper)
    => this.RaiseWhen(this._b.Or(this._b.Cmp(IrCmpPred.Slt, index, lower),
                                 this._b.Cmp(IrCmpPred.Sgt, index, upper)), 9, "bounds");

  /// <summary>
  /// The address of one array element for a direct load or store of its VALUE - the one context in
  /// which an element of a <c>DIM ... AT</c> array has an address at all.
  ///
  /// <para>
  /// Everywhere else an element address is used, it is used as an ordinary near pointer: handed to a
  /// BYREF parameter, added to for a record field, given to a runtime routine, answered by VARPTR.
  /// A far pointer in any of those places loses its segment, and losing it does not fail - it reads
  /// and writes the program's own data instead, which is the exact miscompile this whole path exists
  /// to avoid. It was measured, not feared: <c>Bump a%(0)</c> on an AT array went through the BYREF
  /// path and the two back ends then disagreed about what the SUB had incremented.
  /// </para>
  /// </summary>
  private (IrValue Address, PbType Element) ElementDataAddress(CallOrIndexExpr expr) {
    var (address, element) = this.ElementAddress(expr, farAllowed: true);
    // A RECORD element is copied by ADDRESS rather than loaded, and the copy is rt_memcpy - whose ABI
    // row takes each side as a POINTER, which is an offset AND a segment register. So the far pointer
    // survives the call intact and the copy really is a far one; it was the only consumer that
    // needed checking, because a record has no value to load instead. What still declines is a far
    // address in any of the NEAR positions the comment above lists, and those are refused elsewhere.
    //
    // A STRING element is not in that position. Its cell holds a HANDLE, one word, and both consumers
    // of this address move exactly that word: the read loads it and the assignment stores the new one
    // over it. Neither hands the ADDRESS to a string routine, which is what could not survive losing
    // a segment. Refusing it was therefore refusing a load and a store the far path already performs
    // for every scalar, and it cost the last routing class an array parameter had.
    if (address is IrFarPtr && element is not (ScalarType or StringType or UdtType))
      throw new IrLoweringException($"a {element} element of an ABSOLUTE array");
    return (address, element);
  }

  /// <summary>The address of one array element in PowerBASIC's first-subscript-fastest layout.</summary>
  private (IrValue Address, PbType Element) ElementAddress(CallOrIndexExpr expr, bool farAllowed = false) {
    if (!HirArrayAccessBuilder.TryBuild(this._model, expr, this._checkBounds, out var access, out var error))
      throw new IrLoweringException(error ?? $"unable to build array-element HIR for {expr.Name}");
    return this.ElementAddress(access, farAllowed);
  }

  /// <summary>Lowers resolved array-access HIR into target-independent address arithmetic.</summary>
  private (IrValue Address, PbType Element) ElementAddress(HirArrayElementAccess access, bool farAllowed = false) {
    var result = this.ElementAddressOf(access, farAllowed);
    // Every array starts with empty elements - a frame or global array is zeroed, and the array heap
    // hands out zeroed blocks - so the string an element holds can be released when it is replaced (#974).
    if (result.Element is StringType)
      this._nullInitialisedStrings.Add(result.Address);
    return result;
  }

  private (IrValue Address, PbType Element) ElementAddressOf(HirArrayElementAccess access, bool farAllowed) {
    var symbol = access.Target;
    var arr = access.Type;

    if (access.ArrayClass == ArrayClass.Absolute)
      return farAllowed
        ? this.AbsoluteElementAddress(access)
        : throw new IrLoweringException(
            $"the address of an element of the ABSOLUTE array {symbol.Name} (only a direct read or write of one lowers)");

    // The memory-model classes reach their elements through a segment they compute per access. HIR
    // carries that source-level class; the page/segment arithmetic remains a lower-level decision.
    if (this.IsPaged(access.ArrayClass))
      return farAllowed
        ? this.PagedElementAddress(access)
        : throw new IrLoweringException(
            $"the address of an element of the {access.ArrayClass} array {symbol.Name} (only a direct read or write of one lowers)");

    if (access.BoundsSource == HirArrayBoundsSource.Descriptor)
      return this.DynamicElementAddress(access);

    if (access.StaticBounds.Count != arr.Rank || access.Subscripts.Count != arr.Rank)
      throw new IrLoweringException($"static array HIR rank mismatch for {symbol.Name}");
    var basePtr = this.SlotFor(symbol);

    // Evaluate subscripts in source order, because a subscript expression may call a function or
    // otherwise have observable effects. Only after all relative indexes exist do we fold them from
    // the last dimension inward: rel0 + size0 * (rel1 + size1 * (...)). PowerBASIC stores the first
    // subscript contiguously, so dimension zero has element stride one.
    var relative = new IrValue[arr.Rank];
    for (var k = 0; k < arr.Rank; ++k) {
      var subscript = access.Subscripts[k];
      var bound = access.StaticBounds[k];
      var idx = this.Coerce(this.LowerExpr(subscript), this._model.TypeOf(subscript), PbType.Long);
      if (access.CheckBounds)
        this.EmitBoundsCheck(
          idx,
          new IrConstantInt(IrType.I32, bound.Lower),
          new IrConstantInt(IrType.I32, bound.Upper));
      relative[k] = this._b.Sub(idx, new IrConstantInt(IrType.I32, bound.Lower));
    }

    IrValue flat = relative[^1];
    for (var k = arr.Rank - 2; k >= 0; --k) {
      var bound = access.StaticBounds[k];
      var size = bound.Upper - bound.Lower + 1;
      flat = this._b.Add(this._b.Mul(flat, new IrConstantInt(IrType.I32, size)), relative[k]);
    }

    if (arr.Element is StringType)
      return (this._b.Gep(basePtr, flat, IrType.Ptr), arr.Element);   // ptr-element stride is target-dependent: typed GEP
    var byteOffset = this._b.Mul(flat, new IrConstantInt(IrType.I32, arr.Element.Size));
    var address = this.CheckedArrayGep(access, basePtr, byteOffset);
    if (access.CheckBounds && this._module is { } module
        && module.RecordStorage.ContainsKey(basePtr))
      module.CheckedRecordElements.Add(address);
    return (address, arr.Element);
  }

  private HashSet<VariableSymbol>? _arraysWithWholeValueUses;

  /// <summary>
  /// Preserve the source element type only for ordinary, checked storage. Whole-array uses can
  /// expose a dynamic descriptor to a callee that may resize or remap it; element-only uses cannot.
  /// Explicit overlays and byte-backed aggregate elements never receive a type proof.
  /// </summary>
  private IrGep CheckedArrayGep(HirArrayElementAccess access, IrValue basis, IrValue byteOffset) {
    var address = this._b.Gep(basis, byteOffset);
    var symbol = access.Target;
    if (!access.CheckBounds
        || access.ArrayClass is not (ArrayClass.Default or ArrayClass.Static or ArrayClass.Dynamic or ArrayClass.Stack)
        || symbol.Storage is not (VariableStorage.Local or VariableStorage.Global)
        || symbol.IsShared || symbol.IsCaptured || this.NeedsSharedStorage(symbol)
        || access.ElementType is not (ScalarType or MbfType)
        || !IrTypeMapper.TryMap(access.ElementType, out var element))
      return address;

    if (access.BoundsSource == HirArrayBoundsSource.Descriptor) {
      this._arraysWithWholeValueUses ??= new HashSet<VariableSymbol>(
        this._model.VariableBindings
          .Where(binding => binding.Value.Type is ArrayType
            && binding.Key is not CallOrIndexExpr { Arguments.Count: > 0 })
          .Select(binding => binding.Value), ReferenceEqualityComparer.Instance);
      if (this._arraysWithWholeValueUses.Contains(symbol))
        return address;
    }

    address.CheckedArrayElementType = element;
    return address;
  }

  // A dynamic array is a runtime-allocated buffer plus a bound descriptor: the data
  // pointer and, per dimension, the lower bound and size each live in their own
  // promotable scalar slot. Sizes feed first-subscript-fastest flattening and the allocation count.
  /// <param name="Data">
  /// The cell holding the block address: a <c>FarPtr</c> cell normally, or - when
  /// <paramref name="Segment"/> is set - the OFFSET word alone, its segment held separately.
  /// </param>
  /// <param name="Segment">
  /// Set only for an array PARAMETER, whose block address arrives as the two separate words of the
  /// caller's descriptor. They stay separate because a composed <see cref="IrFarPtr"/> is an address
  /// former rather than a storable value - there is no register that holds one - so the pair is
  /// combined at each use instead of being stored as a pointer.
  /// </param>
  private readonly record struct DynArr(IrValue Data, IrValue[] Lo, IrValue[] Size, IrValue? Segment = null, bool FlatParameter = false);

  /// <summary>
  /// Whether an array of this class reaches its elements through a segment it computes per access -
  /// HUGE stepping segments past 64 KB, VIRTUAL, EMS and XMS mapping pages into a window. Only DOS
  /// has segments or a window; on a flat machine every one of them is an ordinary dynamic array.
  /// </summary>
  private bool IsPaged(ArrayClass arrayClass)
    => !this.FlatDescriptors && arrayClass is ArrayClass.Huge or ArrayClass.Virtual or ArrayClass.Ems or ArrayClass.Xms;

  /// <summary>Whether array descriptors take the flat layout - see <see cref="IrModule.FlatArrayDescriptors"/>.</summary>
  private bool FlatDescriptors => this._module?.FlatArrayDescriptors == true;

  /// <summary>
  /// An integer field of a flat array descriptor: <c>[data pointer][element size][rank]</c> and then
  /// a lower bound and an extent per dimension, each a LONG after the pointer.
  /// </summary>
  private IrValue FlatDescriptorField(IrValue block, int index)
    => this._b.Gep(this._b.Gep(block, new IrConstantInt(IrType.I32, 1), IrType.Ptr), new IrConstantInt(IrType.I32, index), IrType.I32);

  /// <summary>A flat descriptor block, room for the pointer and every LONG however wide a pointer is.</summary>
  private IrValue FlatDescriptorBlock(VariableSymbol symbol, int rank)
    => this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.Ptr) { Count = 1 + 2 * (2 + 2 * rank), Name = symbol.Name + ".desc" });

  /// <summary>Writes a whole flat descriptor: the data address, the element size and rank, and the bounds.</summary>
  private void FillFlatDescriptor(IrValue block, IrValue data, ArrayType arr, Func<int, IrValue> lower, Func<int, IrValue> extent) {
    this._b.Store(data, block);
    this._b.Store(new IrConstantInt(IrType.I32, ElementByteSize(arr)), this.FlatDescriptorField(block, 0));
    this._b.Store(new IrConstantInt(IrType.I32, arr.Rank), this.FlatDescriptorField(block, 1));
    for (var k = 0; k < arr.Rank; ++k) {
      this._b.Store(lower(k), this.FlatDescriptorField(block, 2 + k * 2));
      this._b.Store(extent(k), this.FlatDescriptorField(block, 3 + k * 2));
    }
  }

  /// <summary>Copies a flat parameter's widened descriptor back into the caller's block, after a REDIM or an ERASE.</summary>
  private void WriteBackFlatParameterDescriptor(VariableSymbol symbol, ArrayType arr, DynArr descriptor) {
    if (!this._addr.TryGetValue(symbol, out var block))
      throw new IrLoweringException($"array parameter {symbol.Name} has no incoming descriptor pointer");
    this.FillFlatDescriptor(block, this._b.Load(IrType.FarPtr, descriptor.Data), arr,
      k => this._b.Load(IrType.I32, descriptor.Lo[k]), k => this._b.Load(IrType.I32, descriptor.Size[k]));
  }
  private readonly Dictionary<VariableSymbol, DynArr> _dynArrays = new(ReferenceEqualityComparer.Instance);

  /// <summary>$ERROR BOUNDS ON: subscripts are checked and Error 9 raised when one is out of range.</summary>
  private bool _checkBounds;
  /// <summary>$ERROR CONTRACTS ON (the default): REQUIRE is checked. See <see cref="LowerRequire"/>.</summary>
  private bool _checkContracts = true;
  private bool _armedContracts = true;

  /// <summary>$ERROR OVERFLOW ON: integer +, - and * are checked and Error 6 raised when they wrap.</summary>
  private bool _checkOverflow;

  /// <summary>$ERROR NUMERIC ON: a FOR counter that wraps past its own range raises Error 6.</summary>
  private bool _checkNumeric;

  /// <summary>
  /// $ERROR STACK ON: every procedure entry probes for headroom and raises Error 201 without it.
  ///
  /// <para>
  /// Read from the DIRECTIVES rather than accumulated as the statements go by, for the reason
  /// <see cref="ArmedForProcedures"/> spells out: each procedure is lowered by its own
  /// <see cref="IrLowering"/>, so a flag a metastatement sets while the module body is being lowered
  /// has no way to reach one.
  /// </para>
  /// </summary>
  private bool _checkStack;

  /// <summary>What the module-level directives armed, read once and spent at each procedure's entry.</summary>
  private readonly RuntimeChecks _armed;

  /// <summary>
  /// Which <c>$ERROR</c> traps are armed when a PROCEDURE body is lowered.
  ///
  /// <para>
  /// <b>This cannot be accumulated as the statements go by, and pretending otherwise silently
  /// disarmed every trap inside every procedure.</b> The directives live in the module body, and each
  /// procedure is lowered by its own <see cref="IrLowering"/> instance whose flags start out clear -
  /// so <c>$ERROR OVERFLOW ON</c> at the top of a file armed the check in the main body and nowhere
  /// else. A <c>SUB</c> that multiplied its way past 32767 printed the wrapped number where the direct
  /// emitter stops the program, and nothing downstream could tell: the trap was never lowered, so
  /// there was no check for the range analysis to be blamed for eliding.
  /// </para>
  ///
  /// <para>
  /// The answer is the state the whole module body leaves behind, which is exactly what the direct
  /// emitter carries into the first procedure it emits: its flags are one positional
  /// <see cref="CodeGen.CodeGenerator"/> field set by the metastatement handler, the module body is
  /// emitted first, and nothing resets them at a procedure boundary.
  /// <see cref="SemanticModel.MetaStatements"/> holds the module-level directives in source order,
  /// so folding them in order, starting from <see cref="SemanticModel.DefaultRuntimeChecks"/> (the
  /// state the <c>-EB/-EN/-EO/-ES</c> switches preset), IS that state.
  /// </para>
  /// </summary>
  private static RuntimeChecks ArmedForProcedures(SemanticModel model) {
    var preset = model.DefaultRuntimeChecks;
    var (bounds, overflow, numeric, stack) = (preset.Bounds, preset.Overflow, preset.Numeric, preset.Stack);
    foreach (var meta in model.MetaStatements) {
      if (!meta.Command.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
          || meta.Arguments is not [{ } arm, { } state, ..])
        continue;
      var on = state.Text.Equals("ON", StringComparison.OrdinalIgnoreCase);
      switch (arm.Text.ToUpperInvariant()) {
        case "BOUNDS": bounds = on; break;
        case "OVERFLOW": overflow = on; break;
        case "NUMERIC": numeric = on; break;
        case "STACK": stack = on; break;
        case "ALL": bounds = overflow = numeric = stack = on; break;
      }
    }
    return new RuntimeChecks(bounds, numeric, overflow, stack);
  }

  /// <summary>
  /// The descriptor slots a dynamic (or ABSOLUTE, or paged) array is reached through: one far data
  /// pointer plus a lower bound and a size per dimension, all of them THIS lowering's own frame.
  ///
  /// <para>
  /// Which is why it declines when the array is shared storage. Every procedure is lowered by its own
  /// <see cref="IrLowering"/>, so a module-level array a procedure also reaches would get one private
  /// descriptor per procedure and the copies would agree about nothing: a routed <c>REDIM PRESERVE</c>
  /// inside a <c>SUB</c> reallocated the block and wrote the new bounds into the SUB's frame, leaving
  /// the module body still describing the old one - <c>UBOUND</c> answered 3 after a grow to 6, and the
  /// enlarged block leaked. The same boundary is why <see cref="GlobalFor"/> refuses one and why a
  /// directly emitted procedure sharing the array cannot be routed round either; the descriptor would
  /// have to be a module cell in the codegen's own layout before this could lower.
  /// </para>
  /// </summary>
  private DynArr DynDescriptor(VariableSymbol symbol, int rank) {
    if (this._dynArrays.TryGetValue(symbol, out var existing))
      return existing;
    if (symbol.Storage == VariableStorage.Parameter)
      return this._dynArrays[symbol] = this.ParameterDynDescriptor(symbol, rank);
    if (this.NeedsSharedStorage(symbol))
      return this._dynArrays[symbol] = this.SharedDynDescriptor(symbol, rank);
    // FarPtr, not Ptr: dynamic array storage comes out of the runtime's far array heap, and the cell
    // that holds the block address is the only place that fact is written down. Every read of it - a
    // load here, a phi mem2reg mints for it, a GEP off either - inherits the space from this type.
    var data = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.FarPtr) { Name = symbol.Name + ".data" });
    // no block yet: the first REDIM gives back what the cell holds
    if (GivesBlockBack(symbol))
      this._entry.InsertAt(this._entryAllocaCount++, new IrStore(new IrNullPtr(IrType.FarPtr), data));
    var lo = new IrValue[rank];
    var size = new IrValue[rank];
    for (var k = 0; k < rank; ++k) {
      lo[k] = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Name = $"{symbol.Name}.lo{k}" });
      size[k] = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Name = $"{symbol.Name}.size{k}" });
    }
    var descriptor = new DynArr(data, lo, size);
    this._dynArrays[symbol] = descriptor;
    // no elements until a DIM or REDIM says so: ERASE and REDIM release that many strings, and LBOUND and
    // UBOUND of an array without elements raise error 5
    this._entry.InsertAt(this._entryAllocaCount++, new IrStore(new IrConstantInt(IrType.I32, 0), size[0]));
    if (this.ReleasedAtReturn(symbol)) {
      // Allocas are uninitialised, so whether the array holds a block is a flag of its own that starts
      // at 0: the data cell of an array that was never dimensioned holds whatever the frame contained.
      var live = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I16) { Name = symbol.Name + ".live" });
      this._entry.InsertAt(this._entryAllocaCount++, new IrStore(new IrConstantInt(IrType.I16, 0), live));
      this._releasedArrays.Add((symbol, live));
    }
    return descriptor;
  }

  /// <summary>
  /// The frame-local dynamic arrays of this procedure, each with the flag that says it holds a block,
  /// in the order their descriptors were made. A procedure's own dynamic array lives as long as its
  /// call, as in PBC 3.50 (#979), so every return gives the blocks back - in reverse, because the far
  /// array heap is a bump allocator that only takes back its topmost block.
  /// </summary>
  private readonly List<(VariableSymbol Symbol, IrValue Live)> _releasedArrays = [];

  /// <summary>
  /// Whether a dynamic array is this procedure's own: a LOCAL (or DIM) array of the far array heap.
  /// A parameter's, a SHARED or STATIC one, and those of the other allocators - arena, huge, virtual,
  /// EMS, XMS - outlive the call or are freed elsewhere.
  /// </summary>
  private bool ReleasedAtReturn(VariableSymbol symbol)
    => this._proc is not null && symbol.Storage == VariableStorage.Local
      && symbol.ArrayClass is ArrayClass.Default or ArrayClass.Dynamic;

  /// <summary>Records whether a released-at-return array holds a block now.</summary>
  private void MarkLive(VariableSymbol symbol, bool live) {
    foreach (var (released, cell) in this._releasedArrays)
      if (ReferenceEquals(released, symbol))
        this._b.Store(new IrConstantInt(IrType.I16, live ? 1 : 0), cell);
  }

  /// <summary>Gives back the block of every array of <see cref="_releasedArrays"/> that holds one, the last made first.</summary>
  private void ReleaseOwnedProcedureArrays() {
    for (var index = this._releasedArrays.Count - 1; index >= 0; --index) {
      var (symbol, live) = this._releasedArrays[index];
      var arr = (ArrayType)symbol.Type;
      var free = this.NewBlock("ret.array.free");
      var next = this.NewBlock("ret.array.next");
      this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, this._b.Load(IrType.I16, live), new IrConstantInt(IrType.I16, 0)), free, next);
      this._b.Position(free);
      this.FreeDynamicBlock(this._dynArrays[symbol], arr);
      this._b.Br(next);
      this._b.Position(next);
    }
  }

  /// <summary>Gives a dynamic array's block back to the far array heap; the byte count travels with the pointer (see <c>rt_arr_free</c>).</summary>
  private void FreeDynamicBlock(DynArr descriptor, ArrayType arr) {
    var count = this.DynElementCount(descriptor, arr.Rank);
    if (arr.Element is StringType)
      this.ReleaseElements(descriptor, new IrConstantInt(IrType.I32, 0), count);
    if (descriptor.Segment is { } segment) {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_blk_free", IrType.Void, IrType.I16), this._b.Load(IrType.I16, segment));
      this._b.Store(new IrConstantInt(IrType.I16, 0), segment);
      return;
    }
    var block = this._b.Load(IrType.FarPtr, descriptor.Data);
    if (arr.Element is StringType)
      this._b.Call(IrType.Void, this.RuntimeFn("rt_arr_free_ptr", IrType.Void, IrType.FarPtr, IrType.I32), block, count);
    else
      this._b.Call(IrType.Void, this.RuntimeFn("rt_arr_free", IrType.Void, IrType.FarPtr, IrType.I32),
        block, this.ArrayBytes(count, arr));
  }

  /// <summary>Releases the strings of a dynamic string array's elements <paramref name="from"/> up to <paramref name="to"/>, exclusive (#975).</summary>
  private void ReleaseElements(DynArr descriptor, IrValue from, IrValue to) {
    var segment = descriptor.Segment is { } segmentCell ? this._b.Load(IrType.I16, segmentCell) : null;
    var data = this._b.Load(segment is null ? IrType.FarPtr : IrType.I16, descriptor.Data);
    this.ReleaseStrings(from, to, index => segment is null
      ? this._b.Gep(data, index, IrType.Ptr)
      : this._b.FarPtr(segment, this._b.Add(data,
          this._b.Trunc(this._b.Mul(index, new IrConstantInt(IrType.I32, 2)), IrType.I16))));
  }

  /// <summary>
  /// Releases a run of string cells and leaves each one empty: an array parameter can name a static
  /// array of the caller, whose cells stay in use after an ERASE in the callee.
  /// </summary>
  private void ReleaseStrings(IrValue from, IrValue to, Func<IrValue, IrValue> cellAt) {
    var counter = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Name = "release.i" });
    this._b.Store(from, counter);
    var header = this.NewBlock("release.head");
    var body = this.NewBlock("release.body");
    var exit = this.NewBlock("release.exit");
    this._b.Br(header);

    this._b.Position(header);
    var index = this._b.Load(IrType.I32, counter);
    this._b.CondBr(this._b.Cmp(IrCmpPred.Slt, index, to), body, exit);

    this._b.Position(body);
    var cell = cellAt(index);
    this.FreeOwnedStringSlot(cell);
    this._b.Store(new IrNullPtr(IrType.Ptr), cell);
    this._b.Store(this._b.Add(index, new IrConstantInt(IrType.I32, 1)), counter);
    this._b.Br(header);

    this._b.Position(exit);
  }

  /// <summary>
  /// The same descriptor for an array whose storage is SHARED, held in module globals rather than
  /// this lowering's frame so that every procedure reaching the array describes the same block.
  ///
  /// <para>
  /// Frame slots are what made this decline before, and the defect that bought the guard was real: a
  /// routed <c>REDIM PRESERVE</c> inside a <c>SUB</c> reallocated the block and wrote the new bounds
  /// into the SUB's frame, leaving the module body still describing the old one - <c>UBOUND</c>
  /// answered 3 after a grow to 6, and the enlarged block leaked. Naming the fields as module globals
  /// removes the cause rather than the symptom: there is one <c>.data</c>, one <c>.lo</c> and one
  /// <c>.size</c> per dimension for the whole program, and the name is derived from the symbol so
  /// every <see cref="IrLowering"/> instance resolves to the identical globals.
  /// </para>
  /// <para>
  /// These are the ROUTED path's own cells and deliberately not the direct emitter's descriptor,
  /// whose layout is one packed block (segment, offset, element size, rank, then a word lower bound
  /// and extent per dimension). Two independent descriptors are only safe while nothing uses both,
  /// which is exactly the bargain <c>.data</c>/<c>.data_cursor</c> already strike with the DATA pool -
  /// and it is enforced the same way, by <c>SharedDynArrayUsersRouteTogether</c> re-deciding a split
  /// routing once every routing decision is in. Sharing the direct emitter's block instead would
  /// remove that condition, and wants the field widths and order this descriptor does not have.
  /// </para>
  /// </summary>
  /// <summary>
  /// The descriptor an ARRAY PARAMETER is reached through. The caller hands over one near pointer to
  /// a descriptor block, and the block's layout is the direct emitter's, because that is the layout a
  /// direct caller will have written and a direct callee will expect:
  ///
  /// <code>
  ///   +0  segment      +2  data offset
  ///   +4  element size +6  rank
  ///   +8 + d*4: lower bound (word), extent (word)
  /// </code>
  ///
  /// <para>
  /// This is the one place the routed path reads the direct emitter's descriptor rather than its own
  /// <c>.dyn</c> cells, and it has to be: the block belongs to the CALLER, so its shape is settled by
  /// the ABI rather than by whichever emitter compiled the callee. The fields are widened into an
  /// ordinary frame <see cref="DynArr"/> on entry, after which every existing consumer - element
  /// addressing, LBOUND/UBOUND - works unchanged against it.
  /// </para>
  /// <para>
  /// Widening is a COPY, which is exactly why <c>REDIM</c> and <c>ERASE</c> of an array parameter
  /// decline: those write the descriptor, and writing this copy would leave the caller still
  /// describing the old block. Element writes are unaffected - they go through the data pointer to
  /// the caller's own storage, which is the whole point of passing the descriptor.
  /// </para>
  /// </summary>
  private DynArr ParameterDynDescriptor(VariableSymbol symbol, int rank) {
    if (!this._addr.TryGetValue(symbol, out var descriptor))
      throw new IrLoweringException($"array parameter {symbol.Name} has no incoming descriptor pointer");

    if (this.FlatDescriptors) {
      // the flat layout: the data address is a pointer, and the bounds are LONGs
      var flatData = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.FarPtr) { Name = symbol.Name + ".data" });
      var flatLo = new IrValue[rank];
      var flatSize = new IrValue[rank];
      for (var k = 0; k < rank; ++k) {
        flatLo[k] = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Name = $"{symbol.Name}.lo{k}" });
        flatSize[k] = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Name = $"{symbol.Name}.size{k}" });
      }
      this._b.Store(this._b.Load(IrType.FarPtr, descriptor), flatData);
      for (var k = 0; k < rank; ++k) {
        this._b.Store(this._b.Load(IrType.I32, this.FlatDescriptorField(descriptor, 2 + k * 2)), flatLo[k]);
        this._b.Store(this._b.Load(IrType.I32, this.FlatDescriptorField(descriptor, 3 + k * 2)), flatSize[k]);
      }
      return new DynArr(flatData, flatLo, flatSize, FlatParameter: true);
    }

    // every field is a word, so the block is addressed as an i16 array and each field is its index
    IrValue Word(int index) => this._b.Load(IrType.I16, this._b.Gep(descriptor, new IrConstantInt(IrType.I16, index), IrType.I16));

    var segment = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I16) { Name = symbol.Name + ".seg" });
    var offset = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I16) { Name = symbol.Name + ".off" });
    var lo = new IrValue[rank];
    var size = new IrValue[rank];
    for (var k = 0; k < rank; ++k) {
      lo[k] = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Name = $"{symbol.Name}.lo{k}" });
      size[k] = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I32) { Name = $"{symbol.Name}.size{k}" });
    }

    // The native parameter snapshot is established on entry after the stack probe. Subsequent
    // descriptor mutations and forwarded-call readback update these same private cells.
    this._b.Store(Word(0), segment);
    this._b.Store(Word(1), offset);
    for (var k = 0; k < rank; ++k) {
      // A lower bound is signed - DIM a(-5 TO 5) is legal - while an extent is a count and never is.
      this._b.Store(this._b.Cast(IrCastOp.SExt, Word(4 + k * 2), IrType.I32), lo[k]);
      this._b.Store(this._b.Cast(IrCastOp.ZExt, Word(5 + k * 2), IrType.I32), size[k]);
    }
    return new DynArr(offset, lo, size, segment);
  }

  private DynArr SharedDynDescriptor(VariableSymbol symbol, int rank) {
    var stem = ".dyn." + (symbol.Storage == VariableStorage.Static
      ? StaticGlobalName(this._proc, symbol)
      : "g." + symbol.Name);

    IrValue Cell(string field, IrType type) {
      var name = $"{stem}.{field}";
      return this._module!.FindGlobal(name)
        ?? this._module.AddGlobal(new IrGlobalVariable(name, type) { Count = 1 });
    }

    var lo = new IrValue[rank];
    var size = new IrValue[rank];
    for (var k = 0; k < rank; ++k) {
      lo[k] = Cell($"lo{k}", IrType.I32);
      size[k] = Cell($"size{k}", IrType.I32);
    }
    return new DynArr(Cell("data", IrType.FarPtr), lo, size);
  }

  /// <summary>
  /// The descriptor of an array whose BOUNDS or block address are about to be rewritten.
  ///
  /// <para>
  /// An array parameter declines here. The callee widened the caller's descriptor into its own frame,
  /// so writing those cells would change only the copy: the caller would still describe the old block,
  /// and after a REDIM that block has been freed. Element writes are unaffected and deliberately so -
  /// they travel through the data pointer to the caller's own storage.
  /// </para>
  /// </summary>
  private DynArr MutableDynDescriptor(VariableSymbol symbol, int rank, string what) {
    _ = what;
    return this.DynDescriptor(symbol, rank);
  }

  /// <summary>The address of one runtime-allocated element in PowerBASIC's first-subscript-fastest layout.</summary>
  private (IrValue Address, PbType Element) DynamicElementAddress(HirArrayElementAccess access) {
    var symbol = access.Target;
    var arr = access.Type;
    if (access.BoundsSource != HirArrayBoundsSource.Descriptor || access.Subscripts.Count != arr.Rank)
      throw new IrLoweringException($"descriptor array HIR rank mismatch for {symbol.Name}");

    var descriptor = this.DynDescriptor(symbol, arr.Rank);
    // A parameter's block address is two separate words, so the far pointer is formed at the END from
    // the finished offset - the same shape AbsoluteElementAddress uses - rather than being loaded as a
    // pointer and stepped with a GEP.
    var data = descriptor.Segment is null ? this._b.Load(IrType.FarPtr, descriptor.Data) : null;

    var flat = this.DescriptorFlatIndex(access, descriptor);

    var stride = arr.Element is StringType ? 2 : arr.Element.Size;
    if (descriptor.Segment is { } segmentCell) {
      // Truncated to 16 bits for the same reason AbsoluteElementAddress truncates: address arithmetic
      // inside a segment wraps at 64 KiB on this target, and computing it wider invents a carry the
      // machine does not have.
      var byteOffset = this._b.Trunc(this._b.Mul(flat, new IrConstantInt(IrType.I32, Math.Max(stride, 1))), IrType.I16);
      var address = this._b.Add(this._b.Load(IrType.I16, descriptor.Data), byteOffset);
      return (this._b.FarPtr(this._b.Load(IrType.I16, segmentCell), address), arr.Element);
    }
    if (arr.Element is StringType)
      return (this._b.Gep(data!, flat, IrType.Ptr), arr.Element);
    return (this.CheckedArrayGep(access, data!,
      this._b.Mul(flat, new IrConstantInt(IrType.I32, arr.Element.Size))), arr.Element);
  }

  /// <summary>Flatten descriptor-backed subscripts in first-subscript-fastest order.</summary>
  private IrValue DescriptorFlatIndex(HirArrayElementAccess access, DynArr descriptor) {
    var arr = access.Type;
    // Preserve source-order evaluation just as the direct emitter does. Descriptor extents are read
    // afterwards for the reverse Horner fold, so changing the physical layout never reorders a call
    // nested inside a subscript expression.
    var relative = new IrValue[arr.Rank];
    for (var k = 0; k < arr.Rank; ++k) {
      var subscript = access.Subscripts[k];
      var idx = this.Coerce(this.LowerExpr(subscript), this._model.TypeOf(subscript), PbType.Long);
      var lo = this._b.Load(IrType.I32, descriptor.Lo[k]);
      // $ERROR BOUNDS ON over a descriptor-backed array: reconstruct the upper bound from the
      // descriptor the DIM/REDIM/caller filled in - lo + size - 1.
      if (access.CheckBounds || access.Target.ArrayClass == ArrayClass.Arena) {
        var size = this._b.Load(IrType.I32, descriptor.Size[k]);
        this.EmitBoundsCheck(idx, lo, this._b.Sub(this._b.Add(lo, size), new IrConstantInt(IrType.I32, 1)));
      }
      relative[k] = this._b.Sub(idx, lo);
    }

    IrValue flat = relative[^1];
    for (var k = arr.Rank - 2; k >= 0; --k)
      flat = this._b.Add(this._b.Mul(flat, this._b.Load(IrType.I32, descriptor.Size[k])), relative[k]);

    return flat;
  }

  /// <summary>
  /// The address of one element of a <c>DIM ... AT segment</c> array: the same PowerBASIC
  /// first-subscript-fastest flattening every other array gets, ending in a FAR pointer rather than a near one.
  ///
  /// <para>
  /// The offset is truncated to 16 bits deliberately. Address arithmetic within a segment wraps at 64
  /// KiB on this target, which is what the direct emitter's <c>ES:[BX]</c> does, and computing it
  /// wider would only invent a carry the machine does not have.
  /// </para>
  ///
  /// <para>
  /// The result is only usable by a load or a store directly through it. Every other consumer of an
  /// element address - taking its VARPTR, passing it BYREF, copying a record element - would treat it
  /// as a near pointer and lose the segment, and each of those declines instead, because no back end
  /// has a case for <see cref="IrFarPtr"/> outside the address former.
  /// </para>
  /// </summary>
  private (IrValue Address, PbType Element) AbsoluteElementAddress(HirArrayElementAccess access) {
    var symbol = access.Target;
    var arr = access.Type;
    if (!this._absoluteSegments.TryGetValue(symbol, out var segmentCell))
      throw new IrLoweringException($"element of {symbol.Name} before its DIM ... AT was lowered");
    if (access.BoundsSource != HirArrayBoundsSource.Descriptor || access.Subscripts.Count != arr.Rank)
      throw new IrLoweringException("ABSOLUTE array HIR rank mismatch");

    var descriptor = this.DynDescriptor(symbol, arr.Rank);
    var flat = this.DescriptorFlatIndex(access, descriptor);

    var offset = this._b.Trunc(this._b.Mul(flat, new IrConstantInt(IrType.I32, Math.Max(arr.Element.Size, 1))), IrType.I16);
    return (this._b.FarPtr(this._b.Load(IrType.I16, segmentCell), offset), arr.Element);
  }

  private VariableSymbol SymbolOf(Expression target) =>
    target is NameExpr && this._model.VariableBindings.TryGetValue(target, out var s)
      ? s
      : throw new IrLoweringException("non-scalar or unbound storage reference");

  // ---- statements ----------------------------------------------------------

  private void LowerStatements(IReadOnlyList<Statement> statements) {
    foreach (var statement in statements) {
      if (statement is MetaStmt { Command: "EVENT" } eventDirective) {
        this.LowerMeta(eventDirective);
        continue;
      }
      if (this.Terminated && statement is not LabelStmt)
        continue;                                      // code unreachable until the next label
      if (statement is not (LabelStmt or DataStmt or MetaStmt))
        this.PollEventTraps();
      if (this._resumeTracking && statement is not (LabelStmt or DataStmt or MetaStmt))
        this.LowerStatementWithResumeBoundary(statement);
      else
        this.LowerStatement(statement);
    }
  }

  /// <summary>
  /// One statement, bracketed by the two addresses RESUME and RESUME NEXT resume at. The direct
  /// emitter writes the same pair into rt_resume / rt_resumenext in front of every statement; rt_raise
  /// latches whichever one is current when the fault happens, and the resume then jumps through it.
  ///
  /// Giving each statement its own block is what makes those two points addressable at all - "the
  /// start of this statement" is not a thing an SSA instruction list has otherwise. It costs nothing:
  /// a function that gets here is already out of the optimizer's hands.
  /// </summary>
  private void LowerStatementWithResumeBoundary(Statement statement) {
    this.LowerStatementWithResumeBoundary(() => this.LowerStatement(statement));
  }

  private void LowerHirStatementWithResumeBoundary(HirStatement statement) {
    this.LowerStatementWithResumeBoundary(() => this.LowerHirStatement(statement));
  }

  private void LowerStatementWithResumeBoundary(Action lower) {
    var start = this.NewBlock("stmt");
    var after = this.NewBlock("stmt.next");
    this._b.Br(start);
    this._b.Position(start);
    this.MarkStatement(start, after);

    var handovers = this._arrayHandovers.Count;
    var enclosing = this._statement;
    this._statement = (start, after);
    lower();
    this._statement = enclosing;

    if (!this.Terminated)
      this._b.Br(after);
    this._b.Position(after);
    if (this._landsBehindStatements)
      this.RecoverArrays(handovers);
  }

  private void LowerHirStatement(HirStatement statement) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.LowerHirStatement(statement));
      return;
    }
    // the wide-integer cells this statement takes are dead once it is done (IrLowering.WideIntegers)
    var wideMark = this.WideMark();
    this.LowerHirStatementCore(statement);
    this.WideRelease(wideMark);
  }

  private void LowerHirStatementCore(HirStatement statement) {
    switch (statement) {
      case HirEndStatement end: this.LowerEnd(end.Source.ExitCode); break;
      case HirAssignmentStatement assignment: this.LowerAssign(assignment.Source); break;
      case HirDirectCallStatement call: this.LowerCallStatement(call.Call); break;
      case HirArrayResizeStatement resize:
        foreach (var operation in resize.Operations)
          this.LowerRedim(operation);
        break;
      case HirArrayEraseStatement erase:
        foreach (var operation in erase.Operations)
          this.LowerErase(operation);
        break;
      case HirIfStatement conditional: this.LowerIf(conditional); break;
      case HirForStatement loop: this.LowerFor(loop); break;
      case HirDoLoopStatement loop: this.LowerDo(loop); break;
      case HirSelectStatement selection: this.LowerSelect(selection); break;
      default: this.LowerStatement(statement.BoundSource); break;
    }
  }

  private void LowerStatement(Statement statement) {
    if (StackGuard.IsShort) {
      StackGuard.RunOnFreshStack(() => this.LowerStatement(statement));
      return;
    }
    // A statement the BINDER rewrote is lowered as what it was rewritten to. pb36's member call
    // `r.Dispose()` is `Res.Dispose(r)` and a property set `o.P = x` is `Type.set_P(o, x)`, both
    // resolved at bind time against the receiver's TYPE - so the side table is where the answer
    // already is, and re-deriving it here would be a second implementation of the overload rules.
    // The direct emitter has consulted it from the start; the lowering never did, which declined
    // every USING block (its END USING is a compiler-inserted Dispose call) and every property set.
    if (this._model.DesugaredStatements.TryGetValue(statement, out var desugared)) {
      this.LowerStatement(desugared);
      return;
    }
    switch (statement) {
      case AssignStmt a: this.LowerAssign(a); break;
      case IncrDecrStmt id: this.LowerIncrDecr(id); break;
      case IfStmt i: this.LowerIf(i); break;
      case ForStmt f: this.LowerFor(f); break;
      case DoLoopStmt d: this.LowerDo(d); break;
      case ExitStmt e: this.LowerExit(e); break;
      case ExitFarStmt ef: this.LowerExitFar(ef); break;
      case IterateStmt it: this.LowerIterate(it); break;
      case CallStmt c: this.LowerCallStatement(c); break;
      case CallPtrStmt cp: this.LowerCallPtr(cp); break;
      case RequireStmt rq: this.LowerRequire(rq); break;
      case SelectStmt s: this.LowerSelect(s); break;
      case DimStmt d: this.LowerDim(d); break;
      case RedimStmt rdm:
        if (!HirArrayLifetimeBuilder.TryBuild(this._model, rdm, out var resizeOperations, out var resizeError))
          throw new IrLoweringException(resizeError ?? "unable to build REDIM HIR");
        foreach (var operation in resizeOperations)
          this.LowerRedim(operation);
        break;
      case EraseStmt er:
        if (!HirArrayLifetimeBuilder.TryBuild(this._model, er, out var eraseOperations, out var eraseError))
          throw new IrLoweringException(eraseError ?? "unable to build ERASE HIR");
        foreach (var operation in eraseOperations)
          this.LowerErase(operation);
        break;
      case ArraySortStmt sort: this.LowerArraySort(sort); break;
      case ArrayScanStmt scan: this.LowerArrayScan(scan); break;
      case SwapStmt sw: this.LowerSwap(sw); break;
      case MidAssignStmt mid: this.LowerMidAssign(mid); break;
      case AscAssignStmt asc: this.LowerAscAssign(asc); break;
      case ReplaceStmt replace: this.LowerReplace(replace); break;
      case BitStmt bit: this.LowerBitStmt(bit); break;
      case LabelStmt l: this.LowerLabel(l); break;
      case GotoStmt g: this.LowerGoto(g); break;
      case GotoPtrStmt gp: this.LowerGotoPtr(gp); break;
      case GosubStmt gs: this.LowerGosub(gs); break;
      case GosubPtrStmt gsp: this.LowerGosubPtr(gsp); break;
      case ReturnStmt rs: this.LowerReturn(rs); break;
      case OnGotoStmt og: this.LowerOnGoto(og); break;
      case PrintStmt pr: this.LowerPrint(pr); break;
      case InputStmt inp: this.LowerInput(inp); break;
      case OpenStmt op: this.LowerOpen(op); break;
      case CloseStmt cl: this.LowerClose(cl); break;
      case GetPutFileStmt gp: this.LowerGetPut(gp); break;
      // Inline asm is carried, not understood: an opaque barrier plus a flag that takes the whole
      // function out of the optimizer. That is enough to stop it being a wall - a program with one
      // "!" line used to keep EVERY one of its procedures off the IR path, and now only the procedure
      // that contains it is unoptimized.
      case InlineAsmStmt asm: this.LowerInlineAsm(asm); break;
      case DataStmt: break;                          // DATA is gathered once into a module blob; the statement itself emits nothing
      // $RESOURCE names bytes the whole-program codegen bakes into the data area; like DATA, the
      // statement itself is a declaration and executes nothing. RESOURCE$ reads them back, and that
      // is a call like any other.
      case ResourceStmt: break;
      // A compile-time declaration carries no code here either. A pb36 nested SUB/FUNCTION is LIFTED
      // to its own top-level procedure and emitted separately - the declaration left behind marks
      // where it was written and executes nothing, which is exactly what the direct emitter makes of
      // the same statement.
      // $ASSERT belongs with them: the binder has already evaluated the condition and reported it, so
      // by the time a lowering sees one there is nothing left of it. A check that fired is a
      // diagnostic, not code, and one that held emits nothing on either path.
      case SubDecl or FunctionDecl or DeclareStmt or TypeDecl or UnionDecl or EnumDecl or DefTypeStmt
        or StaticAssertStmt:
        break;
      case ReadStmt rd: this.LowerRead(rd); break;
      case RestoreStmt rs: this.LowerRestore(rs); break;
      case EndStmt end: this.LowerEnd(end.ExitCode); break;
      case OnErrorStmt oe: this.LowerOnError(oe); break;
      case ArenaStmt arena: this.LowerArena(arena); break;
      case TryStmt tryStmt: this.LowerTry(tryStmt); break;
      case HandlerSaveStmt: this.LowerGeneratorHandlerSave(); break;
      case HandlerRestoreStmt: this.LowerGeneratorHandlerRestore(); break;
      case HandlerArmStmt arm: this.LowerGeneratorHandlerArm(arm); break;
      case HandlerReraiseStmt:
        this.Raise(this._b.ZExt(this._b.Load(IrType.I16, this.RuntimeCell("rt_err", IrType.I16)), IrType.I32));
        break;
      case ResumeStmt rs2: this.LowerResume(rs2); break;
      case ErrorStmt err: this.LowerErrorStatement(err); break;
      case MetaStmt meta: this.LowerMeta(meta); break;
      case CommandStmt { Keyword: "SHIFT LEFT" or "SHIFT RIGHT" } shift: this.LowerShift(shift); break;
      case CommandStmt { Keyword: "ROTATE LEFT" or "ROTATE RIGHT" } rotate: this.LowerRotate(rotate); break;
      case CommandStmt { Keyword: "LOCATE" } locate: this.LowerLocate(locate); break;
      // SCREEN mode[, burst][, active page][, visual page]. Keep the mode-only ABI
      // for existing mode proofs; the page selection call is an observable barrier.
      case CommandStmt { Keyword: "SCREEN" } screen: {
        if (screen.Arguments.Count > 4)
          throw new IrLoweringException("SCREEN accepts at most four arguments");
        var mode = screen.Arguments.Count > 0 && screen.Arguments[0] is { } screenMode
          ? this.GraphicsWord(screenMode) : null;
        bool HasPage(int index) => screen.Arguments.Count > index && screen.Arguments[index] is not null;
        IrValue Page(int index) => HasPage(index)
          ? this.GraphicsWord(screen.Arguments[index]!) : new IrConstantInt(IrType.I16, 0);
        var presence = (HasPage(2) ? 1 : 0) | (HasPage(3) ? 2 : 0);
        var active = Page(2);
        var visual = Page(3);
        var flags = new IrConstantInt(IrType.I16, presence);
        if (mode is not null) {
          if (presence != 0)
            this._b.Call(IrType.Void, this.RuntimeFn("rt_screen_validate_pages", IrType.Void,
              IrType.I16, IrType.I16, IrType.I16, IrType.I16), mode, active, visual, flags);
          this._b.Call(IrType.Void, this.RuntimeFn("rt_screen_mode", IrType.Void, IrType.I16), mode);
        }
        if (screen.Arguments.Count > 2)
          this._b.Call(IrType.Void, this.RuntimeFn("rt_screen_pages", IrType.Void, IrType.I16, IrType.I16, IrType.I16),
            active, visual, flags);
        break;
      }
      case CommandStmt { Keyword: "VIEW PRINT" or "VIEW TEXT" } textView: {
        if (textView.Arguments.Count == 0) {
          this._b.Call(IrType.Void, this.RuntimeFn("rt_text_view", IrType.Void, IrType.I16, IrType.I16, IrType.I16),
            new IrConstantInt(IrType.I16, 0), new IrConstantInt(IrType.I16, 0), new IrConstantInt(IrType.I16, 0));
        } else if (textView.Arguments is [{ } top, { } bottom]) {
          this._b.Call(IrType.Void, this.RuntimeFn("rt_text_view", IrType.Void, IrType.I16, IrType.I16, IrType.I16),
            this.GraphicsWord(top), this.GraphicsWord(bottom), new IrConstantInt(IrType.I16, 1));
        } else
          throw new IrLoweringException("VIEW PRINT requires both row bounds");
        break;
      }
      case CommandStmt { Keyword: "WINDOW" or "WINDOW SCREEN" } window: {
        var flag = window.Arguments.Count == 0 ? 0 : window.Keyword == "WINDOW SCREEN" ? 2 : 1;
        if (flag != 0) {
          if (window.Arguments.Count != 4 || window.Arguments.Any(arg => arg is null))
            throw new IrLoweringException("WINDOW requires two coordinate pairs");
          string[] cells = ["rt_window_px1", "rt_window_py1", "rt_window_px2", "rt_window_py2"];
          for (var index = 0; index < cells.Length; ++index)
            this.GraphicsAngle(window.Arguments[index], cells[index], 0);
        }
        this._b.Call(IrType.Void, this.RuntimeFn("rt_window_config", IrType.Void, IrType.I16),
          new IrConstantInt(IrType.I16, flag));
        break;
      }
      case CommandStmt { Keyword: "VIEW" or "VIEW SCREEN" } view: {
        var flag = view.Arguments.Count == 0 ? 0 : view.Keyword == "VIEW SCREEN" ? 2 : 1;
        if (flag != 0) {
          if (view.Arguments.Count is < 4 or > 6 || view.Arguments.Take(4).Any(arg => arg is null))
            throw new IrLoweringException("VIEW requires two corners and optional fill and border colors");
          string[] cells = ["rt_view_req_x1", "rt_view_req_y1", "rt_view_req_x2", "rt_view_req_y2"];
          for (var index = 0; index < cells.Length; ++index)
            this._b.Store(this.GraphicsWord(view.Arguments[index]!), this.RuntimeCell(cells[index], IrType.I16));
        }
        bool HasColor(int index) => view.Arguments.Count > index && view.Arguments[index] is not null;
        IrValue Color(int index) => HasColor(index)
          ? this.GraphicsWord(view.Arguments[index]!) : new IrConstantInt(IrType.I16, -1);
        var presence = (HasColor(4) ? 1 : 0) | (HasColor(5) ? 2 : 0);
        this._b.Call(IrType.Void, this.RuntimeFn("rt_view", IrType.Void, IrType.I16, IrType.I16, IrType.I16, IrType.I16),
          new IrConstantInt(IrType.I16, flag), Color(4), Color(5), new IrConstantInt(IrType.I16, presence));
        break;
      }
      // OUT port, value. The direct emitter writes it inline as OUT DX, AL; here it is named, because
      // the same declaration reaches --emit-c and --emit-llvm where a port write is whatever that
      // target says it is. Both operands are INTEGERs for the reason LOCATE's are: the argument slot
      // is a word, and a LONG the selector cannot prove word-sized declines the whole module body.
      // It was 46 routing declines, all of them graphics code setting a VGA register.
      // SLEEP [n] - wait n seconds, or for a key when n is zero or absent. The choice is made at RUN
      // time when n is a variable, so it is a branch and not two spellings of one statement.
      case CommandStmt { Keyword: "SLEEP" } sleep when sleep.Arguments.Count <= 1:
        this.LowerSleep(sleep.Arguments.Count == 1 ? sleep.Arguments[0] : null);
        break;
      // WAIT port, mask [, xor] - spin until (INP(port) XOR xor) AND mask is non-zero. The direct
      // emitter writes the poll inline as four instructions round a label; here it is the same poll
      // written as blocks, over the rt_inp the routed path already reads a port with. No runtime
      // routine appears for it on either side, which is the point: the loop IS the statement.
      case CommandStmt { Keyword: "WAIT", Arguments: [{ } waitPort, { } waitMask, ..] } waitCmd:
        this.LowerWait(waitPort, waitMask, waitCmd.Arguments.Count > 2 ? waitCmd.Arguments[2] : null);
        break;
      case CommandStmt { Keyword: "OUT", Arguments: [{ } outPort, { } outValue] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_outp", IrType.Void, IrType.I16, IrType.I16),
          this.Coerce(this.LowerExpr(outPort), this._model.TypeOf(outPort), PbType.Integer),
          this.Coerce(this.LowerExpr(outValue), this._model.TypeOf(outValue), PbType.Integer));
        break;
      // CLS defaults to the current graphics viewport or the text screen.
      // An explicit region selects the runtime's corresponding clear operation.
      case CommandStmt { Keyword: "CLS", Arguments.Count: 0 }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_cls", IrType.Void));
        break;
      case CommandStmt { Keyword: "CLS", Arguments: [{ } region] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_cls_mode", IrType.Void, IrType.I16),
          this.GraphicsWord(region));
        break;
      // ERRCLEAR: forget the last fault, so a later ERR read sees zero rather than a stale code
      case CommandStmt { Keyword: "ERRCLEAR" }:
        this._b.Store(new IrConstantInt(IrType.I16, 0), this.RuntimeCell("rt_err", IrType.I16));
        break;
      // PSET (x,y)[,c] / PRESET. The runtime takes the point in registers and preserves both, which
      // is why the LAST POINT REFERENCED can be recorded from the values already in hand: every
      // graphics statement leaves that pair behind, and without it `PSET (10,10) : LINE -(20,20)`
      // draws from wherever the previous statement finished.
      case PsetStmt pset: {
        var px = this.GraphicsCoordinate(pset.Point.X, 0, pset.IsStep);
        var py = this.GraphicsCoordinate(pset.Point.Y, 1, pset.IsStep);
        this.GraphicsForgetDrawCursor();
        this._b.Call(IrType.Void,
          this.RuntimeFn("rt_pset", IrType.Void, IrType.I16, IrType.I16, IrType.I16),
          px, py, pset.Color is { } psetColour ? this.GraphicsWord(psetColour)
            : pset.IsPreset ? new IrConstantInt(IrType.I16, 0)
            : this._b.Load(IrType.I16, this.RuntimeCell("rt_fgcolor", IrType.I16)));
        this._b.Store(px, this.RuntimeCell("rt_gx1", IrType.I16));
        this._b.Store(py, this.RuntimeCell("rt_gy1", IrType.I16));
        break;
      }
      // LINE [(x1,y1)]-(x2,y2) [,c] [,B|BF] [,style]. Everything travels through the runtime's cells
      // because those cells are the graphics cursor - omitting the start point means "carry on from
      // there", so the arguments and the cursor cannot be two separate things.
      case LineStmt line: {
        IrValue? logicalX = null, logicalY = null;
        if (line.From is { } lineFrom) {
          IrValue fromX, fromY;
          if (line.IsToStep) {
            logicalX = this.GraphicsLogicalCoordinate(lineFrom.X, 0, line.IsFromStep);
            logicalY = this.GraphicsLogicalCoordinate(lineFrom.Y, 1, line.IsFromStep);
            fromX = this.MapGraphicsCoordinate(logicalX, 0);
            fromY = this.MapGraphicsCoordinate(logicalY, 1);
          } else {
            fromX = this.GraphicsCoordinate(lineFrom.X, 0, line.IsFromStep);
            fromY = this.GraphicsCoordinate(lineFrom.Y, 1, line.IsFromStep);
          }
          this._b.Store(fromX, this.RuntimeCell("rt_gx1", IrType.I16));
          this._b.Store(fromY, this.RuntimeCell("rt_gy1", IrType.I16));
          this.GraphicsForgetDrawCursor();
        } else
          this.GraphicsResumeLogicalCursor();
        this._b.Store(this.GraphicsCoordinate(line.To.X, 0, line.IsToStep, logicalX), this.RuntimeCell("rt_gx2", IrType.I16));
        this._b.Store(this.GraphicsCoordinate(line.To.Y, 1, line.IsToStep, logicalY), this.RuntimeCell("rt_gy2", IrType.I16));
        this._b.Store(line.Color is { } lineColour ? this.GraphicsWord(lineColour)
            : this._b.Load(IrType.I16, this.RuntimeCell("rt_fgcolor", IrType.I16)),
          this.RuntimeCell("rt_gcolor", IrType.I16));
        // the style mask is consulted a bit per pixel, so all-ones is a solid line
        this._b.Store(line.Style is { } lineStyle ? this.GraphicsWord(lineStyle) : new IrConstantInt(IrType.I16, unchecked((short)0xFFFF)),
          this.RuntimeCell("rt_gstyle", IrType.I16));
        this._b.Call(IrType.Void, this.RuntimeFn(line switch {
          { Box: true, Fill: true } => "rt_line_fill",
          { Box: true } => "rt_line_box",
          _ => "rt_line",
        }, IrType.Void));
        break;
      }
      // CIRCLE (x,y), r [,c] [,start] [,end] [,aspect]. The arc form defaults each angle where it was
      // left out - a whole turn, and a ratio of one - which together make the arc walk draw exactly
      // the circle the integer midpoint walk would, so the two forms agree where they overlap.
      case CircleStmt circle: {
        this._b.Store(this.GraphicsCoordinate(circle.Center.X, 0, circle.IsStep), this.RuntimeCell("rt_gcx", IrType.I16));
        this._b.Store(this.GraphicsCoordinate(circle.Center.Y, 1, circle.IsStep), this.RuntimeCell("rt_gcy", IrType.I16));
        this._b.Store(this.GraphicsCoordinate(circle.Radius, 2), this.RuntimeCell("rt_gr", IrType.I16));
        this._b.Store(circle.Color is { } circleColour ? this.GraphicsWord(circleColour)
            : this._b.Load(IrType.I16, this.RuntimeCell("rt_fgcolor", IrType.I16)),
          this.RuntimeCell("rt_gcolor", IrType.I16));
        var dialect = this._model.EffectiveDialect;
        var defaultAspect = circle.Aspect is null && dialect.Family() == DialectFamily.Microsoft
          && dialect >= Dialect.Qb40;
        if (!defaultAspect && circle.Start is null && circle.End is null && circle.Aspect is null) {
          this._b.Call(IrType.Void, this.RuntimeFn("rt_circle", IrType.Void));
          break;
        }
        this.GraphicsAngle(circle.Start, "rt_gastart", 0.0);
        this.GraphicsAngle(circle.End, "rt_gaend", Math.PI * 2);
        if (!defaultAspect)
          this.GraphicsAngle(circle.Aspect, "rt_gaspect", 1.0);
        this._b.Call(IrType.Void, this.RuntimeFn(defaultAspect ? "rt_arc_default" : "rt_arc", IrType.Void));
        break;
      }
      // Both literal and computed DRAW operands are owned strings. Runtime interpretation and static
      // specialization share the same command state, rather than assuming that literals start fresh.
      case CommandStmt { Keyword: "DRAW", Arguments: [{ } picture] }: {
        var drawPicture = this.LowerStringExpr(picture);
        this.GraphicsSnapshotDrawCursor();
        this._b.Call(IrType.Void, this.RuntimeFn("rt_draw", IrType.Void, IrType.Ptr), drawPicture);
        break;
      }
      // GET (x1,y1)-(x2,y2), a%() captures a rectangle of the screen into an array; PUT (x,y), a%()
      // [, verb] draws one back. Both travel through the runtime's cells for the same reason LINE
      // does - the corners ARE the graphics cursor - and the buffer through two more, because the
      // runtime needs its segment as well as its offset and there is only one register pair.
      //
      // The array is normally written whole, a%(), which is the only spelling genuine PBC 3.50 takes;
      // an element is accepted too, because QuickBASIC's line writes one and it means the same thing.
      // VARPTR and VARSEG are exactly the two questions being asked, so they are what answers them.
      case GetPutGraphicsStmt graphics: {
        var verbs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) {
          ["PSET"] = 0, ["PRESET"] = 1, ["AND"] = 2, ["OR"] = 3, ["XOR"] = 4,
        };
        if (graphics.Verb is { } verbName && !verbs.ContainsKey(verbName))
          throw new IrLoweringException($"PUT action '{verbName}'");
        if (graphics.IsGet && graphics.To is null)
          throw new IrLoweringException("GET without both corners of the rectangle");

        IrValue? logicalX = null, logicalY = null;
        IrValue fromX, fromY;
        if (graphics.IsToStep) {
          logicalX = this.GraphicsLogicalCoordinate(graphics.From.X, 0, graphics.IsFromStep);
          logicalY = this.GraphicsLogicalCoordinate(graphics.From.Y, 1, graphics.IsFromStep);
          fromX = this.MapGraphicsCoordinate(logicalX, 0);
          fromY = this.MapGraphicsCoordinate(logicalY, 1);
        } else {
          fromX = this.GraphicsCoordinate(graphics.From.X, 0, graphics.IsFromStep);
          fromY = this.GraphicsCoordinate(graphics.From.Y, 1, graphics.IsFromStep);
        }
        this._b.Store(fromX, this.RuntimeCell("rt_gx1", IrType.I16));
        this._b.Store(fromY, this.RuntimeCell("rt_gy1", IrType.I16));
        this.GraphicsForgetDrawCursor();
        if (graphics.To is { } far) {
          this._b.Store(this.GraphicsCoordinate(far.X, 0, graphics.IsToStep, logicalX), this.RuntimeCell("rt_gx2", IrType.I16));
          this._b.Store(this.GraphicsCoordinate(far.Y, 1, graphics.IsToStep, logicalY), this.RuntimeCell("rt_gy2", IrType.I16));
        }
        this.LowerGraphicsBuffer(graphics.Array);
        if (graphics.IsGet) {
          this._b.Call(IrType.Void, this.RuntimeFn("rt_gget", IrType.Void));
          break;
        }
        this._b.Store(new IrConstantInt(IrType.I16, verbs[graphics.Verb ?? "XOR"]),
          this.RuntimeCell("rt_gverb", IrType.I16));
        this._b.Call(IrType.Void, this.RuntimeFn("rt_gput", IrType.Void));
        break;
      }
      case CommandStmt { Keyword: "ENVIRON", Arguments: [{ } setting] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_set_environ", IrType.Void, IrType.Ptr),
          this.LowerStringExpr(setting));
        break;
      // PCOPY from, to: two page numbers, source in AX and destination in DX.
      case CommandStmt { Keyword: "PCOPY", Arguments: [{ } fromPage, { } toPage] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_pcopy", IrType.Void, IrType.I16, IrType.I16),
          this.GraphicsWord(fromPage), this.GraphicsWord(toPage));
        break;
      // PAINT (x,y), colour [, border]. It floods from the graphics cursor, so it takes its point
      // through the same cells LINE does; an omitted border means the paint colour itself, which is
      // what the direct emitter expresses by leaving AX alone and storing it twice.
      case CommandStmt { Keyword: "PAINT", Arguments: [{ } tileX, { } tileY, { } tile, ..] } tileCmd
          when tileCmd.Arguments.Count <= 5 && this._model.TypeOf(tile) is StringType or FixedStringType or FlexType or AsciizType: {
        var seedX = this.GraphicsCoordinate(tileX, 0, tileCmd.IsGraphicsStep);
        var seedY = this.GraphicsCoordinate(tileY, 1, tileCmd.IsGraphicsStep);
        this._b.Store(seedX, this.RuntimeCell("rt_gx1", IrType.I16));
        this._b.Store(seedY, this.RuntimeCell("rt_gy1", IrType.I16));
        this.GraphicsForgetDrawCursor();
        var pattern = this.LowerStringExpr(tile);
        var border = tileCmd.Arguments.Count > 3 && tileCmd.Arguments[3] is { } tileBorder
          ? this.GraphicsWord(tileBorder)
          : this._b.Load(IrType.I16, this.RuntimeCell("rt_fgcolor", IrType.I16));
        var hasBackground = tileCmd.Arguments.Count > 4 && tileCmd.Arguments[4] is not null;
        var background = hasBackground ? this.LowerStringExpr(tileCmd.Arguments[4]!) : new IrNullPtr();
        this._b.Call(IrType.Void, this.RuntimeFn("rt_paint_pattern", IrType.Void, IrType.Ptr, IrType.I16, IrType.Ptr, IrType.I16),
          pattern, border, background, new IrConstantInt(IrType.I16, hasBackground ? 1 : 0));
        break;
      }
      case CommandStmt { Keyword: "PAINT", Arguments: [{ } paintX, { } paintY, ..] } paintCmd
          when paintCmd.Arguments.Count <= 4: {
        var seedX = this.GraphicsCoordinate(paintX, 0, paintCmd.IsGraphicsStep);
        var seedY = this.GraphicsCoordinate(paintY, 1, paintCmd.IsGraphicsStep);
        this._b.Store(seedX, this.RuntimeCell("rt_gx1", IrType.I16));
        this._b.Store(seedY, this.RuntimeCell("rt_gy1", IrType.I16));
        this.GraphicsForgetDrawCursor();
        var paintInk = paintCmd.Arguments.Count >= 3 && paintCmd.Arguments[2] is { } paintColour
          ? this.GraphicsWord(paintColour)
          : this._b.Load(IrType.I16, this.RuntimeCell("rt_fgcolor", IrType.I16));
        this._b.Store(paintInk, this.RuntimeCell("rt_gcolor", IrType.I16));
        this._b.Store(
          paintCmd.Arguments.Count == 4 && paintCmd.Arguments[3] is { } paintBorder
            ? this.GraphicsWord(paintBorder) : paintInk,
          this.RuntimeCell("rt_gpbord", IrType.I16));
        this._b.Call(IrType.Void, this.RuntimeFn("rt_paint", IrType.Void));
        break;
      }
      // BSAVE name$, offset, length - the numbers go into their cells first because the filename's
      // handle wants the register the runtime reads it from.
      case CommandStmt { Keyword: "BSAVE", Arguments: [{ } saveName, { } saveOffset, { } saveLength] }:
        this._b.Store(this.GraphicsWord(saveOffset), this.RuntimeCell("rt_bofs", IrType.I16));
        this._b.Store(this.GraphicsWord(saveLength), this.RuntimeCell("rt_blen", IrType.I16));
        this._b.Call(IrType.Void, this.RuntimeFn("rt_bsave", IrType.Void, IrType.Ptr),
          this.LowerStringExpr(saveName));
        break;
      // BLOAD name$ [, offset] - with no offset the block goes back where BSAVE recorded it, which
      // rt_bhasofs is how the runtime is told.
      case CommandStmt { Keyword: "BLOAD", Arguments: [{ } loadName, ..] } loadCmd
          when loadCmd.Arguments.Count <= 2: {
        var hasOffset = loadCmd.Arguments.Count == 2 && loadCmd.Arguments[1] is not null;
        if (hasOffset)
          this._b.Store(this.GraphicsWord(loadCmd.Arguments[1]!), this.RuntimeCell("rt_bofs", IrType.I16));
        this._b.Store(new IrConstantInt(IrType.I16, hasOffset ? 1 : 0),
          this.RuntimeCell("rt_bhasofs", IrType.I16));
        this._b.Call(IrType.Void, this.RuntimeFn("rt_bload", IrType.Void, IrType.Ptr),
          this.LowerStringExpr(loadName));
        break;
      }
      // PLAY is a parse-and-ignore stub on the direct path: the tune is EVALUATED and dropped. Doing
      // the same here rather than declining keeps the two paths agreeing about a program that plays
      // music - neither makes a sound, and both run the side effects in the argument.
      case CommandStmt { Keyword: "PLAY" } playCmd: {
        foreach (var tune in playCmd.Arguments)
          if (tune is not null)
            _ = this._model.TypeOf(tune) is StringType or FlexType
              ? this.LowerStringExpr(tune)
              : this.LowerExpr(tune);
        break;
      }
      case CommandStmt { Keyword: "KILL", Arguments: [{ } file] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_kill", IrType.Void, IrType.Ptr), this.LowerStringExpr(file));
        break;
      // The directory statements are KILL's shape exactly: one path, one runtime call, no answer.
      case CommandStmt { Keyword: "MKDIR" or "RMDIR" or "CHDIR", Arguments: [{ } dirPath] } dirCmd:
        this._b.Call(IrType.Void,
          this.RuntimeFn("rt_" + dirCmd.Keyword.ToLowerInvariant(), IrType.Void, IrType.Ptr),
          this.LowerStringExpr(dirPath));
        break;
      case CommandStmt { Keyword: "FILES", Arguments.Count: <= 1 } files:
        var mask = files.Arguments.Count == 0
          ? new StringLiteralExpr(files.Position, "*.*")
          : files.Arguments[0] ?? throw new IrLoweringException("FILES requires a string filespec");
        this._b.Call(IrType.Void, this.RuntimeFn("rt_files", IrType.Void, IrType.Ptr),
          this.LowerStringExpr(mask));
        break;
      // NAME old$ AS new$ - two handles rather than one, and otherwise KILL again
      case CommandStmt { Keyword: "NAME", Arguments: [{ } oldName, { } newName] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_rename", IrType.Void, IrType.Ptr, IrType.Ptr),
          this.LowerStringExpr(oldName), this.LowerStringExpr(newName));
        break;
      // SHELL cmd$ hands the line to COMMAND.COM and comes back; EXECUTE is the same call written as
      // the program's last statement, so it is that call and the exit the direct emitter jumps to.
      case CommandStmt { Keyword: "SHELL" or "EXECUTE", Arguments: [{ } shellCommand] } shellCmd:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_shell", IrType.Void, IrType.Ptr),
          this.LowerStringExpr(shellCommand));
        if (shellCmd.Keyword == "EXECUTE")
          this.LowerEnd(null);
        break;
      // BEEP is SOUND with the numbers written down - 880 Hz for four ticks - and not a routine of its
      // own on either path, so the constants belong here rather than in the runtime.
      case CommandStmt { Keyword: "BEEP" }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_sound", IrType.Void, IrType.I16, IrType.I16),
          new IrConstantInt(IrType.I16, 880), new IrConstantInt(IrType.I16, 4));
        break;
      case CommandStmt { Keyword: "SOUND", Arguments: [{ } frequency, { } duration] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_sound", IrType.Void, IrType.I16, IrType.I16),
          this.IntegerValue(frequency), this.IntegerValue(duration));
        break;
      // DELAY takes its count as a DOUBLE, which is how the direct emitter coerces it too - a delay of
      // half a second is a delay the statement can express
      case CommandStmt { Keyword: "DELAY", Arguments: [{ } seconds] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_delay", IrType.Void, IrType.F64),
          this.Coerce(this.LowerExpr(seconds), this._model.TypeOf(seconds), PbType.Double));
        break;
      // POKE$ address, s$ writes the string's bytes into DEF SEG at the offset - the string half of
      // POKE, and the same shape: an offset and a value, no answer
      case CommandStmt { Keyword: "POKE$", Arguments: [{ } pokeStrAddress, { } pokeStrValue] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_poke_str", IrType.Void, IrType.I16, IrType.Ptr),
          this.IntegerValue(pokeStrAddress), this.LowerStringExpr(pokeStrValue));
        break;
      case OnEventStmt { EventKind: "TIMER" } timer:
        this.RegisterTimer(timer);
        break;
      case EventControlStmt { EventKind: "TIMER" } timerControl:
        this.ControlTimer(timerControl);
        break;
      case OnEventStmt { EventKind: "KEY", Index: not null } key:
        this.RegisterIndexedTrap(this._keyTraps, key);
        break;
      case EventControlStmt { EventKind: "KEY", Index: not null } keyControl:
        this.ControlIndexedTrap(this._keyTraps ?? this.ModuleIndexedControl("key", this.PredefinedKeyTrapCount), keyControl, allowAll: true);
        break;
      case OnEventStmt { EventKind: "COM", Index: not null } com:
        this.RegisterIndexedTrap(this._comTraps, com);
        break;
      case EventControlStmt { EventKind: "COM", Index: not null } comControl:
        this.ControlIndexedTrap(this._comTraps ?? this.ModuleIndexedControl("com", 2), comControl, allowAll: false);
        break;
      case OnEventStmt { EventKind: "UEVENT", Index: null } user:
        this.RegisterUserTrap(user);
        break;
      case EventControlStmt { EventKind: "UEVENT", Index: null } userControl:
        this.ControlUserTrap(userControl);
        break;
      case OnEventStmt { EventKind: "PEN", Index: null } pen:
        this.RegisterIndexedTrap(this._penTraps, pen);
        break;
      case EventControlStmt { EventKind: "PEN", Index: null } penControl:
        this.ControlIndexedTrap(this._penTraps ?? this.ModuleIndexedControl("pen", 1, implicitIndex: true), penControl, allowAll: false);
        break;
      case OnEventStmt { EventKind: "STRIG", Index: not null } strig:
        this.RegisterIndexedTrap(this._strigTraps, strig);
        break;
      case EventControlStmt { EventKind: "STRIG", Index: not null } strigControl:
        this.ControlIndexedTrap(this._strigTraps ?? this.ModuleIndexedControl("strig", 4), strigControl, allowAll: false);
        break;
      // Other event sources still have no acquisition implementation; the binder warns.
      case OnEventStmt or EventControlStmt:
        break;
      // Text foreground/background are a single attribute transaction.
      // Graphics modes retain their existing foreground-only behavior.
      case CommandStmt { Keyword: "COLOR" } color: {
        IrValue foreground = new IrConstantInt(IrType.I16, 0);
        IrValue background = new IrConstantInt(IrType.I16, 0);
        var presence = 0;
        for (var i = 0; i < color.Arguments.Count; ++i) {
          if (color.Arguments[i] is not { } argument)
            continue;
          var value = this.GraphicsWord(argument);
          if (i == 0) {
            foreground = value;
            presence |= 1;
          } else if (i == 1) {
            background = value;
            presence |= 2;
          }
        }
        if (presence == 1)
          this._b.Call(IrType.Void, this.RuntimeFn("rt_color_foreground", IrType.Void, IrType.I16), foreground);
        else if (presence != 0)
          this._b.Call(IrType.Void, this.RuntimeFn("rt_color_fields", IrType.Void, IrType.I16, IrType.I16, IrType.I16),
            foreground, background, new IrConstantInt(IrType.I16, presence));
        break;
      }
      // The statements this runtime accepts and does nothing for. That is not a gap in the lowering:
      // the direct emitter reaches the same `break` for exactly this list, and a routed program that
      // declined over one would be refusing to compile something the other path compiles to nothing.
      // The binder has already warned where a warning is owed.
      case CommandStmt {
        Keyword: "WIDTH" or "KEY" or "VIEW" or "VIEW TEXT" or "VIEW PRINT" or "VIEW SCREEN"
          or "WINDOW" or "PALETTE" or "PALETTE USING" or "OPTION BASE",
      }:
        break;
      // DEF SEG = n stores the word; bare DEF SEG puts DS back, which only the runtime can say
      case DefSegStmt { Segment: { } segment }:
        this.SetDefaultSegment(segment);
        break;
      case DefSegStmt:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_defseg_reset", IrType.Void));
        break;
      // SEEK #n, p - PB's own numbering: 0-based BYTES for BINARY, 1-based RECORDS for RANDOM, which
      // rt_fseekstmt sorts out from the file's own record length. The position is a LONG.
      case SeekStmt seek:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_file_seek", IrType.Void, IrType.I32, IrType.I32),
          this.FileNum(seek.FileNumber),
          this.Coerce(this.LowerExpr(seek.Target), this._model.TypeOf(seek.Target), PbType.Long));
        break;
      // PUT$ fh, s$ - the string's bytes written raw, no terminator and no record structure
      case CommandStmt { Keyword: "PUT$", Arguments: [{ } putFile, { } putValue] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_fput_str", IrType.Void, IrType.I32, IrType.Ptr),
          this.FileNum(putFile), this.LowerStringExpr(putValue));
        break;
      // GET$ fh, count, target$ - count bytes read raw; a short read yields what there was
      case CommandStmt { Keyword: "GET$", Arguments: [{ } getFile, { } getCount, { } getTarget] }:
        this.ReplaceString(
          this._b.Call(IrType.Ptr, this.RuntimeFn("rt_fget_str", IrType.Ptr, IrType.I32, IrType.I32),
            this.FileNum(getFile), this.WordArg(getCount)),   // rt_fgetstr takes the count in CX
          this.StringTargetAddress(getTarget));
        break;
      case WriteStmt write:
        this.LowerWrite(write);
        break;
      case StdOutStmt stdOut:
        this.LowerStdOut(stdOut);
        break;
      case StdInStmt stdIn:
        this.LowerStdIn(stdIn);
        break;
      case ChainStmt chain:
        this.LowerChain(chain);
        break;
      case FieldStmt field:
        this.LowerField(field);
        break;
      case LsetRsetStmt lset:
        this.LowerLsetRset(lset);
        break;
      // SETEOF #n truncates the file where it stands. The direct emitter writes it INLINE as a DOS
      // write of zero bytes, so it needs a routine to call, like PEEK and POKE before it.
      case CommandStmt { Keyword: "SETEOF", Arguments: [{ } setEofFile] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_file_seteof", IrType.Void, IrType.I32),
          this.FileNum(setEofFile));
        break;
      // INTERRUPT n - the vector goes in AL and the routine patches its own INT instruction with it,
      // loading every register from rt_regs beforehand and storing them all back after. Which is why
      // REG had to lower first: the two are one facility, and either alone is unusable.
      case CommandStmt { Keyword: "INTERRUPT", Arguments: [{ } vector] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_interrupt", IrType.Void, IrType.I16),
          this.Coerce(this.LowerExpr(vector), this._model.TypeOf(vector), PbType.Integer));
        break;
      // REG n, v - the register buffer INTERRUPT loads from. The scaling lives in the routine because
      // the IR has no way to name a scaled index into a runtime table.
      case CommandStmt { Keyword: "REG", Arguments: [{ } regIndex, { } regValue] }:
        this._b.Call(IrType.Void, this.RuntimeFn("rt_reg_set", IrType.Void, IrType.I16, IrType.I16),
          this.Coerce(this.LowerExpr(regIndex), this._model.TypeOf(regIndex), PbType.Integer),
          this.Coerce(this.LowerExpr(regValue), this._model.TypeOf(regValue), PbType.Integer));
        break;
      // POKE offset, value | POKE seg, offset, value - the pb36 segmented form names its segment for
      // this one write only: DEF SEG is the program's choice before it and after it.
      case CommandStmt { Keyword: "POKE", Arguments: [{ } pokeAddress, { } pokeValue] }:
        this.LowerPoke(pokeAddress, pokeValue);
        break;
      case CommandStmt { Keyword: "POKE", Arguments: [{ } pokeSegment, { } pokeOffset, { } pokeSegValue] }: {
        var segment = this.IntegerValue(pokeSegment);
        var offset = this.IntegerValue(pokeOffset);
        var value = this.IntegerValue(pokeSegValue);
        this.InSegment(segment, () => this._b.Call(IrType.Void,
          this.RuntimeFn("rt_poke", IrType.Void, IrType.I16, IrType.I16), offset, value));
        break;
      }
      // RANDOMIZE n: the seed cell takes the LONG the program named, which is the same pair of word
      // stores the direct emitter writes into the same cell - so both paths draw one sequence from
      // one seed. RANDOMIZE with no argument seeds from the BIOS tick counter, which is a routine
      // (rt_randomize) precisely because it is the half that cannot be written as a store.
      case CommandStmt { Keyword: "RANDOMIZE" } randomize:
        if (randomize.Arguments is [{ } seed])
          this._b.Store(this.Coerce(this.LowerExpr(seed), this._model.TypeOf(seed), PbType.Long),
            this.RuntimeCell("rt_rndseed", IrType.I32));
        else if (randomize.Arguments.Count <= 1)
          this._b.Call(IrType.Void, this.RuntimeFn("rt_randomize", IrType.Void));
        else
          throw new IrLoweringException("unsupported statement: RANDOMIZE with more than one seed");
        break;
      // CommandStmt is a catch-all for a dozen unrelated statements (KILL, POKE, OUT, RANDOMIZE...),
      // so it names the keyword: "unsupported statement: CommandStmt" ranks nothing
      // a line control cannot reach: never parsed, so there is nothing here to lower and nothing to
      // decline over. Reaching one that IS reachable still declines, below.
      case DeferredSourceStmt dead when this._unreachableDeferred?.Contains(dead) == true:
        break;
      case DeferredSourceStmt deferred:
        throw new IrLoweringException(
          $"deferred {this._model.Dialect.DisplayName()} source whose path is not provably unreachable: {deferred.Text}");

      default: throw new IrLoweringException(statement is CommandStmt command
        ? $"unsupported statement: {command.Keyword}"
        : $"unsupported statement: {statement.GetType().Name}");
    }
  }

  private void LowerAssign(AssignStmt a) {
    // ERR = n: the low byte becomes the error code, as in PBC 3.50 (ERR = 300 reads back 44)
    if (a.Target is NameExpr { Name: var target } && target.Equals("ERR", StringComparison.OrdinalIgnoreCase)
        && !this._model.VariableBindings.ContainsKey(a.Target)) {
      this._b.Store(this._b.And(this.Coerce(this.LowerExpr(a.Value), this._model.TypeOf(a.Value), PbType.Integer),
        new IrConstantInt(IrType.I16, 255)), this.RuntimeCell("rt_err", IrType.I16));
      return;
    }
    if (this.TryLowerMbfStorageCopy(a))
      return;
    if (this.IsWideAssignment(a, out var wideTarget)) {
      this.LowerWideAssign(a, wideTarget);
      return;
    }
    if (this._model.TypeOf(a.Value) is WideIntType && this.TargetTypeOf(a.Target) is ScalarType { IsFloat: false } narrowed) {
      this._b.Store(this.LowerWideTruncation(a.Value, narrowed), this.LValue(a.Target).Address);
      return;
    }
    // VAL into a QWORD, or under pb36 a QUAD, reads every digit rather than a DOUBLE's 53 bits
    if (a.Value is CallOrIndexExpr { Arguments.Count: 1 } valCall
        && this._model.IntrinsicBindings.TryGetValue(valCall, out var valInfo) && valInfo.Name == "VAL"
        && this.TargetTypeOf(a.Target) is ScalarType quadTarget && this.ReadsQuadExactly(quadTarget)) {
      var parsed = this.QuadFromText(this.LowerStringExpr(valCall.Arguments[0]), quadTarget);
      this._b.Store(parsed, this.LValue(a.Target).Address);
      return;
    }
    // p = VARPTR32(x) / p = q: a pointer variable takes a pointer, never a number. The value is
    // lowered as an ADDRESS rather than coerced, because there is no conversion between the two.
    if (a.Target is NameExpr && this._model.VariableBindings.TryGetValue(a.Target, out var ptrSym) && ptrSym.Type is PointerType) {
      this._b.Store(this.PointerValue(a.Value), this.SlotFor(ptrSym));
      return;
    }
    // r.p = VARPTR32(x) / r.p = q: the field is PB's own four bytes, whatever width an address has here
    if (a.Target is MemberExpr pointerField && this._model.TypeOf(pointerField) is PointerType) {
      var fieldValue = this.PointerDword(a.Value);
      this._b.Store(fieldValue, this.MemberLValue(pointerField).Address);
      return;
    }
    // @p = v / @p[i] = v: a store through the pointer, in the target's own type
    if (a.Target is PtrDerefExpr targetDeref) {
      if (this._model.TypeOf(targetDeref) is UdtType derefRecord) {
        this.CopyBlock(this.DerefAddress(targetDeref), this.UdtAddress(a.Value), derefRecord);
        return;
      }
      if (this._model.TypeOf(targetDeref) is not ScalarType derefTarget)
        throw new IrLoweringException("assignment through a pointer to a non-scalar");
      var derefAddress = this.DerefAddress(targetDeref);
      this._b.Store(this.Coerce(this.LowerExpr(a.Value), this._model.TypeOf(a.Value), derefTarget), derefAddress);
      return;
    }
    if (a.Target is NameExpr && this._model.VariableBindings.TryGetValue(a.Target, out var strSym) && strSym.Type is StringType or FlexType) {
      // the value FIRST, so `t = t + "x"` has taken its own copy before the old handle goes
      var strSlot = this.SlotFor(strSym);
      var strValue = this.LowerStringExpr(a.Value);
      this.FreeReplacedString(strSlot);
      this._b.Store(strValue, strSlot);                                     // strings are immutable handles
      return;
    }
    if (a.Target is NameExpr && this._model.VariableBindings.TryGetValue(a.Target, out var fstrSym) && fstrSym.Type is FixedStringType fixedStr) {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_str_to_fixed", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
        this.SlotFor(fstrSym), new IrConstantInt(IrType.I32, fixedStr.Length), this.LowerStringExpr(a.Value));  // copy, space-pad / truncate to N
      return;
    }
    // ASCIIZ * n: copy and TERMINATE rather than copy and blank-pad, which is the whole difference
    // between it and a fixed string - assigning a ten-character value to an ASCIIZ * 6 keeps five
    // characters and a NUL, where a STRING * 6 would keep six and no terminator at all
    if (a.Target is NameExpr && this._model.VariableBindings.TryGetValue(a.Target, out var azSym) && azSym.Type is AsciizType azTarget) {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_asciiz_store", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
        this.SlotFor(azSym), new IrConstantInt(IrType.I32, azTarget.Length), this.LowerStringExpr(a.Value));
      return;
    }
    if (a.Target is CallOrIndexExpr indexed && this._model.VariableBindings.TryGetValue(indexed, out var arrSym) && arrSym.Type is ArrayType arrTargetType) {
      // An EMS-PAGED target is addressed AFTER its value, and the order is load-bearing rather than a
      // preference: forming the address maps a page pair into the one window the program has, and
      // evaluating the value can map a different one over it - so v(i) = v(j) across pages would store
      // into whichever page the READ left behind. The direct emitter arrives at the same order for an
      // unrelated reason ("evaluate the value first, it may clobber BX/ES, then address the target"),
      // and agreeing with it is the point. HUGE needs none of this: it steps a segment and maps
      // nothing, so its address survives anything the value does.
      if (this.IsPaged(arrSym.ArrayClass) && arrSym.ArrayClass is not ArrayClass.Huge) {
        // A RECORD element is copied whole and has no value to load, so the ordering argument reads
        // differently for it: what has to come first is the SOURCE address, because forming it may
        // map a different page over the one the destination needs.
        if (arrTargetType.Element is UdtType pagedRecord) {
          var pagedSource = this.UdtAddress(a.Value);
          var (pagedInto, _) = this.ElementDataAddress(indexed);
          this.CopyBlock(pagedInto, pagedSource, pagedRecord);
          return;
        }
        var pagedValue = this.Coerce(this.LowerExpr(a.Value), this._model.TypeOf(a.Value), arrTargetType.Element);
        var (pagedAddress, _) = this.ElementDataAddress(indexed);
        this._b.Store(pagedValue, pagedAddress);
        return;
      }
      var (address, element) = this.ElementDataAddress(indexed);
      if (element is StringType) {
        var elementValue = this.LowerStringExpr(a.Value);   // first, as for a scalar: the value may read this very element
        this.FreeReplacedString(address);
        this._b.Store(elementValue, address);
        return;
      }
      // a RECORD element is copied whole, as a record variable is - it has no single value to load,
      // and asking for one is what used to take the program off the IR path. This declined for a
      // while over a defect further down: two pointer arguments into the SAME frame object had the
      // selector's staging overwrite one with the other, and grid(3) = grid(1) copied zeros. The
      // staging now reserves every destination it has filled, so both pointers survive.
      if (element is UdtType elementRecord) {
        this.CopyBlock(address, this.UdtAddress(a.Value), elementRecord);
        return;
      }
      this._b.Store(this.Coerce(this.LowerExpr(a.Value), this._model.TypeOf(a.Value), element), address);
      return;
    }
    if (a.Target is NameExpr && this._model.VariableBindings.TryGetValue(a.Target, out var udtSym) && udtSym.Type is UdtType udt) {
      // whole-record copy via the LLVM intrinsic - llc inlines small fixed-size copies to plain load/store
      this.CopyBlock(this.SlotFor(udtSym), this.UdtAddress(a.Value), udt);
      return;
    }
    if (a.Target is MemberExpr member) {
      if (!this._model.VariableBindings.ContainsKey(member)) {
        var (fieldAddr, field) = this.MemberFieldAddress(member);
        if (field.Type is UdtType fieldRecord) {
          this.CopyBlock(fieldAddr, this.UdtAddress(a.Value), fieldRecord);
          return;
        }
        if (field.Type is FixedStringType ffs) {       // a fixed-string record field: pad/truncate into its bytes
          this._b.Call(IrType.Void, this.RuntimeFn("rt_str_to_fixed", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
            fieldAddr, new IrConstantInt(IrType.I32, ffs.Length), this.LowerStringExpr(a.Value));
          return;
        }
        if (field.Type is AsciizType faz) {            // an ASCIIZ record field: truncate and terminate
          this._b.Call(IrType.Void, this.RuntimeFn("rt_asciiz_store", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
            fieldAddr, new IrConstantInt(IrType.I32, faz.Length), this.LowerStringExpr(a.Value));
          return;
        }
      }
      var (address, fieldType) = this.MemberLValue(member);
      this._b.Store(this.Coerce(this.LowerExpr(a.Value), this._model.TypeOf(a.Value), fieldType), address);
      return;
    }
    // r.v(i) = x - one element of a record's array field: a number, a fixed string or a record
    if (a.Target is IndexExpr { Target: MemberExpr } fieldElement) {
      var elementType = this._model.TypeOf(fieldElement);
      switch (elementType) {
        case ScalarType scalarElement:
          var elementValue = this.Coerce(this.LowerExpr(a.Value), this._model.TypeOf(a.Value), scalarElement);
          this._b.Store(elementValue, this.FieldElementAddress(fieldElement, scalarElement));
          return;
        case FixedStringType fixedElement:
          this._b.Call(IrType.Void, this.RuntimeFn("rt_str_to_fixed", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
            this.FieldElementAddress(fieldElement, fixedElement), new IrConstantInt(IrType.I32, fixedElement.Length), this.LowerStringExpr(a.Value));
          return;
        case UdtType recordElement:
          this.CopyBlock(this.FieldElementAddress(fieldElement, recordElement), this.UdtAddress(a.Value), recordElement);
          return;
      }
    }
    // a delegate takes a whole closure, never a number - the eight bytes are written as eight bytes
    if (a.Target is NameExpr && this._model.VariableBindings.TryGetValue(a.Target, out var closureSym)
        && closureSym.Type is ProcPtrType) {
      this.StoreClosure(a.Value, this.SlotFor(closureSym));
      return;
    }
    var symbol = this.SymbolOf(a.Target);
    var slot = this.SlotFor(symbol);
    var value = this.Coerce(this.LowerExpr(a.Value), this._model.TypeOf(a.Value), symbol.Type);
    this._b.Store(value, slot);
  }

  /// <summary>
  /// Frees the handle a string assignment is about to replace - what <c>rt_strassign</c> does for the
  /// direct emitter, which hands the routine the CELL and lets it free what it finds there.
  ///
  /// Without this the IR leaks every value a string variable ever held: the runtime entries consume
  /// the temporaries inside an expression (that is what the borrow on a read is for), and the one
  /// handle nothing consumes is the variable's previous value. STRHEAP.BAS is the program that
  /// notices - two thousand assignments of a 200-byte concatenation through a 64 KiB compacting heap
  /// - and it says OUT OF STRING SPACE rather than anything that points here.
  ///
  /// Only slots this lowering NULL-INITIALISED are freed. That is not a formality: an alloca holds
  /// whatever the frame did, so freeing the previous value of a variable that has never been
  /// assigned hands the allocator a garbage handle. The first attempt at this did exactly that and
  /// took 15 tests with it.
  ///
  /// A module or STATIC string's cell is a global, and a global starts zeroed - the null handle - so
  /// its previous value is just as readable. Leaving it out leaked every value a SHARED string was
  /// given inside a procedure (#919).
  /// </summary>
  private void FreeReplacedString(IrValue slot) {
    if (!this._nullInitialisedStrings.Contains(slot) && !this.IsZeroedSharedString(slot))
      return;
    this._b.Call(IrType.Void, this.RuntimeFn("rt_str_free", IrType.Void, IrType.Ptr),
      this._b.Load(IrType.Ptr, slot));
  }


  /// <summary>Stores an owned handle over a string cell, releasing the string the cell held.</summary>
  private void ReplaceString(IrValue handle, IrValue slot) {
    this.FreeReplacedString(slot);
    this._b.Store(handle, slot);
  }

  /// <summary>Whether a slot is the zero-initialised global cell of one shared or STATIC string.</summary>
  private bool IsZeroedSharedString(IrValue slot)
    => slot is IrGlobalVariable { IsZeroInitialized: true, Count: 1, Bytes: null } global
      && global.ValueType.Equals(IrType.Ptr)
      && this._sharedStorage is { } shared
      && shared.Any(entry => ReferenceEquals(entry.Value, global) && entry.Key.Type is StringType or FlexType);

  /// <summary>MID$(target$, start[, length]) = value$ - replace a substring in place (strings are handles, so store a new one back).</summary>
  private void LowerMidAssign(MidAssignStmt m) {
    if (this._module is null)
      throw new IrLoweringException("MID$ statement requires whole-module lowering");
    var current = this.LowerStringExpr(m.Target);
    var start = this.Coerce(this.LowerExpr(m.Start), this._model.TypeOf(m.Start), PbType.Long);
    var length = m.Length is { } len
      ? this.Coerce(this.LowerExpr(len), this._model.TypeOf(len), PbType.Long)
      : new IrConstantInt(IrType.I32, -1);             // -1 = replace to the end of the source slice
    var result = this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_mid_assign", IrType.Ptr, IrType.Ptr, IrType.I32, IrType.I32, IrType.Ptr),
      current, start, length, this.LowerStringExpr(m.Value));
    // The read above borrowed a COPY and the routine consumed that, so the handle the cell still
    // holds is nobody's - freed here before the edited copy takes its place, exactly as REPLACE does.
    // Without it every MID$ statement leaks one block, which only a program that churns notices:
    // 600 in-place edits of a 120-byte string say OUT OF STRING SPACE where the direct emitter,
    // whose rt_strassign frees through the cell, runs to the end.
    var midSlot = this.StringTargetAddress(m.Target);
    this.FreeReplacedString(midSlot);
    this._b.Store(result, midSlot);
  }

  /// <summary>
  /// <c>ASC(target$[, n]) = code</c> - one byte poked in place. Modelled the way MID$ assignment is,
  /// and for the same reason: a read of a string variable hands out an owned COPY, so poking what
  /// LowerStringExpr returned would change a temporary and leave the variable alone. The routine
  /// answers with the handle it was given, so storing that back is what makes the edit visible -
  /// and the copy the borrow made is the thing that ends up in the variable.
  ///
  /// Only the dynamic-string target is lowered. FIXED and ASCIIZ ones are a different sequence in
  /// the direct emitter (an address, not a handle) and decline here rather than being approximated.
  /// </summary>
  private void LowerAscAssign(AscAssignStmt asc) {
    if (this._module is null)
      throw new IrLoweringException("ASC assignment requires whole-module lowering");
    if (this._model.TypeOf(asc.Target) is not (StringType or FlexType))
      throw new IrLoweringException("ASC assignment to a fixed-length or ASCIIZ target");
    var index = asc.Index is { } ix
      ? this.Coerce(this.LowerExpr(ix), this._model.TypeOf(ix), PbType.Integer)
      : new IrConstantInt(IrType.I16, 1);
    var code = this.Coerce(this.LowerExpr(asc.Value), this._model.TypeOf(asc.Value), PbType.Integer);
    var poked = this._b.Call(IrType.Ptr,
      this.RuntimeFn("rt_str_asc_set", IrType.Ptr, IrType.Ptr, IrType.I16, IrType.I16),
      this.LowerStringExpr(asc.Target), index, code);
    // as MID$ assignment above: the borrow is what the routine consumed, so the cell's own handle
    // still has to go before the poked copy replaces it
    var ascSlot = this.StringTargetAddress(asc.Target);
    this.FreeReplacedString(ascSlot);
    this._b.Store(poked, ascSlot);
  }

  /// <summary>
  /// <c>BIT SET</c> / <c>RESET</c> / <c>TOGGLE var, n</c> - one bit of an integer variable, in the
  /// variable's own width. No runtime is involved on either path: the direct emitter builds
  /// <c>1 &lt;&lt; n</c> in DX:AX with a shift loop and ORs, ANDs or XORs it into the cell.
  ///
  /// <para>
  /// A count of 32 or more yields a mask of ZERO rather than an undefined shift - the emitter's loop
  /// shifts the one out and lands on nothing, and a negative n reaches the same place by counting
  /// through 65535 iterations of it. The guard folds away whenever n is a literal, which it nearly
  /// always is. It is the same reasoning the BIT() function's own guard is built on.
  /// </para>
  /// </summary>
  private void LowerBitStmt(BitStmt bit) {
    // the bit number is evaluated BEFORE the target place, which is the order the direct emitter
    // pushes them in and the only thing that distinguishes the two when either has a side effect
    var index = this.Coerce(this.LowerExpr(bit.Bit), this._model.TypeOf(bit.Bit), PbType.Long);
    if (this._model.TypeOf(bit.Target) is WideIntType wideTarget) {
      this.LowerWideBitStmt(bit, index, wideTarget);
      return;
    }
    var (address, targetType) = this.LValue(bit.Target, "BIT");
    if (targetType is not ScalarType { IsFloat: false, ByteSize: 1 or 2 or 4 or 8 })
      throw new IrLoweringException($"BIT statement on {targetType}");
    var ty = MapType(targetType);
    if (ty.Bits == 64) {
      // a QUAD/QWORD has bits 0..63 to address; the mask is built at 64 bits, the same guard beside it
      var at = this._b.SExt(index, ty);
      var single = this._b.Select(this._b.Cmp(IrCmpPred.Ult, index, new IrConstantInt(IrType.I32, 64)),
        this._b.Binary(IrBinaryOp.Shl, new IrConstantInt(ty, 1), this._b.And(at, new IrConstantInt(ty, 63))),
        new IrConstantInt(ty, 0));
      var current = this._b.Load(ty, address);
      this._b.Store(bit.Op switch {
        BitOp.Set => this._b.Or(current, single),
        BitOp.Reset => this._b.And(current, this._b.Xor(single, new IrConstantInt(ty, -1))),
        _ => this._b.Xor(current, single),
      }, address);
      return;
    }

    var wide = this._b.Select(this._b.Cmp(IrCmpPred.Ult, index, new IrConstantInt(IrType.I32, 32)),
      this._b.Binary(IrBinaryOp.Shl, new IrConstantInt(IrType.I32, 1), index), new IrConstantInt(IrType.I32, 0));
    IrValue mask = ty.Bits == 32 ? wide : this._b.Trunc(wide, ty);
    var value = this._b.Load(ty, address);
    this._b.Store(bit.Op switch {
      BitOp.Set => this._b.Or(value, mask),
      BitOp.Reset => this._b.And(value, this._b.Xor(mask, new IrConstantInt(ty, -1))),
      _ => this._b.Xor(value, mask),
    }, address);
  }

  /// <summary>
  /// <c>REPLACE find$ WITH new$ IN target$</c> - every occurrence, in one pass, answered as a fresh
  /// handle the target then takes.
  ///
  /// The subject is read as an ordinary string expression (a borrowed copy, which the routine
  /// consumes like every other runtime entry) and the handle the variable HELD is freed before the
  /// new one lands, which is what the direct emitter's store into the place does for it.
  /// </summary>
  private void LowerReplace(ReplaceStmt replace) {
    if (this._module is null)
      throw new IrLoweringException("REPLACE requires whole-module lowering");
    if (this._model.TypeOf(replace.Target) is not StringType)
      throw new IrLoweringException("REPLACE into a fixed-length or ASCIIZ target");
    var replaced = this._b.Call(IrType.Ptr,
      this.RuntimeFn("rt_str_replace", IrType.Ptr, IrType.Ptr, IrType.Ptr, IrType.Ptr),
      this.LowerStringExpr(replace.Target), this.LowerStringExpr(replace.Find), this.LowerStringExpr(replace.With));
    var slot = this.StringTargetAddress(replace.Target);
    this.FreeReplacedString(slot);
    this._b.Store(replaced, slot);
  }

  /// <summary>The storage slot of a string lvalue (a string variable or a string-array element).</summary>
  private IrValue StringTargetAddress(Expression target) {
    if (target is NameExpr && this._model.VariableBindings.TryGetValue(target, out var sym) && sym.Type is StringType)
      return this.SlotFor(sym);
    if (target is CallOrIndexExpr ce && this._model.VariableBindings.TryGetValue(ce, out var arr) && arr.Type is ArrayType { Element: StringType })
      return this.ElementAddress(ce).Address;
    throw new IrLoweringException("unsupported MID$ target");
  }

  private void LowerSwap(SwapStmt sw) {
    if (this._model.TypeOf(sw.Left) is WideIntType || this._model.TypeOf(sw.Right) is WideIntType) {
      this.LowerWideSwap(sw);
      return;
    }
    // A RECORD has no single value to load, so the exchange is three block copies through a frame
    // temporary rather than a load/store pair. That is the same observable exchange the direct
    // emitter's byte-wise rt_swap performs, and it is correct when both operands name the SAME
    // storage, which a two-copy version would not be. A dynamic-string FIELD inside the record moves
    // with its bytes: the handle changes owner exactly once, which is what the scalar string case
    // below does for the same reason.
    if (this._model.TypeOf(sw.Left) is UdtType record) {
      if (!record.Equals(this._model.TypeOf(sw.Right)))
        throw new IrLoweringException("SWAP of differently-typed operands");
      var left = this.UdtAddress(sw.Left);
      var right = this.UdtAddress(sw.Right);
      var temp = this._entry.InsertAt(this._entryAllocaCount++,
        new IrAlloca(IrType.I8) { Count = Math.Max(record.Size, 1), Name = "swap.tmp" });
      this.CopyBlock(temp, left, record);
      this.CopyBlock(left, right, record);
      this.CopyBlock(right, temp, record);
      return;
    }
    var (leftAddr, leftType) = this.SwapLValue(sw.Left);
    var (rightAddr, rightType) = this.SwapLValue(sw.Right);
    if (!leftType.Equals(rightType))
      throw new IrLoweringException("SWAP of differently-typed operands");
    if (leftType is MbfType mbf) {
      this.SwapMbfStorage(leftAddr, rightAddr, mbf);
      return;
    }
    // A dynamic string cell owns its runtime handle. Exchanging the two raw handles transfers that
    // ownership exactly once; LowerStringExpr would duplicate them, and freeing either one here would
    // invalidate the handle just moved into the other cell.
    var ty = leftType is StringType ? IrType.Ptr : MapType(leftType);
    var leftVal = this._b.Load(ty, leftAddr);
    var rightVal = this._b.Load(ty, rightAddr);
    this._b.Store(rightVal, leftAddr);
    this._b.Store(leftVal, rightAddr);
  }

  /// <summary>A fixed-size block copy, carrying the record's ownership exclusion into the IR.</summary>
  private void CopyBlock(IrValue destination, IrValue source, UdtType record)
    => this._b.Call(IrType.Void,
      this.RuntimeFn("llvm.memcpy.p0.p0.i32", IrType.Void, IrType.Ptr, IrType.Ptr, IrType.I32, IrType.I1),
      destination, source, new IrConstantInt(IrType.I32, record.Size), IrBuilder.ConstBool(false))
      .PreserveSelfCopy = HasStringOwnership(record);

  /// <summary>A fixed-size block copy of plain words, which owns no string handle.</summary>
  private void CopyBlock(IrValue destination, IrValue source, int bytes)
    => this._b.Call(IrType.Void,
      this.RuntimeFn("llvm.memcpy.p0.p0.i32", IrType.Void, IrType.Ptr, IrType.Ptr, IrType.I32, IrType.I1),
      destination, source, new IrConstantInt(IrType.I32, bytes), IrBuilder.ConstBool(false));

  private static bool HasStringOwnership(PbType type) => type switch {
    StringType or FlexType => true,
    UdtType udt => udt.Fields.Any(field => HasStringOwnership(field.Type)),
    ArrayType array => HasStringOwnership(array.Element),
    _ => false,
  };

  /// <summary>The storage address and type of a SWAP operand, including a dynamic-string handle cell.</summary>
  private (IrValue Address, PbType Type) SwapLValue(Expression target) {
    var type = this._model.TypeOf(target);
    return type is StringType ? (this.StringTargetAddress(target), type) : this.LValue(target);
  }

  /// <summary>
  /// The storage address and element type of a scalar lvalue (a variable or a static-array element).
  /// </summary>
  /// <param name="what">
  /// The STATEMENT asking, named in the decline. Which shape is unsupported is only half of a usable
  /// reason: "NameExpr of StringType" appears under five different callers here, and picking the
  /// wrong one wastes the next pass. Two guesses were already spent that way.
  /// </param>
  private (IrValue Address, PbType Type) LValue(Expression e, string what = "an lvalue") {
    if (e is NameExpr && this._model.VariableBindings.TryGetValue(e, out var sym)
        && sym.Type is ScalarType or MbfType)
      return (this.SlotFor(sym), sym.Type);
    if (e is CallOrIndexExpr ci && this._model.VariableBindings.TryGetValue(ci, out var arr) && arr.Type is ArrayType)
      return this.ElementAddress(ci);
    if (e is MemberExpr m)
      return this.MemberLValue(m);
    if (e is PtrDerefExpr deref && this._model.TypeOf(deref) is ScalarType target)
      return (this.DerefAddress(deref), target);
    if (e is IndexExpr { Target: MemberExpr } fieldElement && this._model.TypeOf(fieldElement) is ScalarType fieldScalar)
      return (this.FieldElementAddress(fieldElement, fieldScalar), fieldScalar);   // r.v(i) - one element of an array field
    // Name the SHAPE. "unsupported lvalue" alone says a decline happened and nothing about what to
    // write next, which is the same defect the module-level decline had: a reason that identifies
    // nothing cannot be worked from, and it took a corpus census plus a guess to find out what was
    // behind the count.
    throw new IrLoweringException(
      $"unsupported lvalue in {what}: {e.GetType().Name} of {this._model.TypeOf(e).GetType().Name}");
  }

  /// <summary>The storage address and field type of a UDT member (or a flat QB-style dotted variable).</summary>
  private (IrValue Address, PbType Type) MemberLValue(MemberExpr m) {
    if (this._model.VariableBindings.TryGetValue(m, out var flat)) {       // Max.X where Max is not a UDT: one flat scalar variable
      if (flat.Type is not (ScalarType or MbfType))
        throw new IrLoweringException("non-scalar dotted variable");
      return (this.SlotFor(flat), flat.Type);
    }
    var (address, field) = this.MemberFieldAddress(m);
    if (field is { Type: PointerType, ElementCount: 1 })
      return (address, PbType.Dword);
    if (field.Type is not (ScalarType or MbfType) || field.ElementCount != 1)
      throw new IrLoweringException("non-scalar UDT field");
    return (address, field.Type);
  }

  /// <summary>The byte address and field descriptor of a real UDT member (variable or array element); not a flat dotted variable.</summary>
  /// <param name="arrayFieldAllowed">
  /// Lets the member BE an array field - <c>ctx.Timers</c> rather than <c>ctx.Timers(i)</c>. Only
  /// <see cref="FieldElementAddress"/> passes true, because the address of the whole field is the base
  /// an index is measured from; every other caller wants one scalar and an array field is not one.
  /// </param>
  private (IrValue Address, UdtField Field) MemberFieldAddress(MemberExpr m, bool arrayFieldAllowed = false) {
    var (recordBase, field) = this.MemberFieldBase(m, arrayFieldAllowed);
    return (this.OffsetWithin(recordBase, field.Offset), field);
  }

  /// <summary>
  /// A fixed byte offset from a base address, in the base's OWN memory.
  ///
  /// <para>
  /// A GEP would be wrong over a far one. <see cref="IrFarPtr"/> is typed as an ordinary pointer -
  /// its segment travels on the instruction, not in the type - so a GEP built over it produces a
  /// plain near address and the segment is simply lost. A record in EMS read through that would be
  /// read out of the program's own data instead. So the offset moves the far pointer's OFFSET and the
  /// segment is carried across unchanged, which is what "a field of this record" means either way.
  /// </para>
  /// </summary>
  private IrValue OffsetWithin(IrValue basePtr, int bytes) {
    if (bytes == 0)
      return basePtr;
    return basePtr is IrFarPtr far
      ? this._b.FarPtr(far.Segment, this._b.Add(far.Offset, new IrConstantInt(IrType.I16, (short)bytes)))
      : this._b.Gep(basePtr, new IrConstantInt(IrType.I32, bytes));
  }

  /// <summary>
  /// The same member, resolved to its RECORD's address and the field descriptor, with the field's own
  /// offset not yet applied.
  ///
  /// <para>
  /// <see cref="FieldElementAddress"/> needs the two apart so it can fold the offset into the one GEP
  /// that carries the subscript. A <c>Gep(Gep(slot, 2), i * 6)</c> is two address values where one
  /// would do, and the outer one is a memory base the spiller cannot move: a READ of
  /// <c>ctx.Timers(i).Field</c> inside a loop declined the whole function under <c>--no-optimize</c>
  /// for exactly that, while the same loop over an ARRAY of the same records - one GEP - allocated.
  /// </para>
  /// </summary>
  private (IrValue RecordBase, UdtField Field) MemberFieldBase(MemberExpr m, bool arrayFieldAllowed) {
    IrValue basePtr;
    UdtType udt;
    if (m.Target is NameExpr && this._model.VariableBindings.TryGetValue(m.Target, out var baseSym) && baseSym.Type is UdtType nameUdt) {
      basePtr = this.SlotFor(baseSym);
      udt = nameUdt;
    } else if (m.Target is CallOrIndexExpr ce && this._model.VariableBindings.TryGetValue(ce, out var arrSym) && arrSym.Type is ArrayType { Element: UdtType elemUdt }) {
      // ...far included. A record in a HUGE/EMS/XMS array is reached through a segment computed per
      // access, and a field of it is that same far pointer moved by the field's offset - which
      // OffsetWithin does without flattening it to a near one.
      basePtr = this.ElementAddress(ce, farAllowed: true).Address;
      udt = elemUdt;
    } else if (m.Target is PtrDerefExpr deref && this._model.TypeOf(deref) is UdtType derefUdt) {   // @q.Field - the record the pointer names
      basePtr = this.DerefAddress(deref);
      udt = derefUdt;
    } else if (m.Target is OutcomePropagationExpr propagated && this._model.TypeOf(propagated) is UdtType propagatedUdt) {
      basePtr = this.UdtAddress(propagated);
      udt = propagatedUdt;
    } else if (m.Target is MemberExpr nested && this._model.TypeOf(nested) is UdtType nestedUdt) {
      // a.b.c - a record inside a record. The inner member's ADDRESS is the outer one's base, which
      // is the same recursion the field offsets already describe; declining it cost 14 module bodies
      // over the SVGA corpus, where a header record holding a palette record is the ordinary shape.
      basePtr = this.MemberFieldAddress(nested).Address;
      udt = nestedUdt;
    } else if (m.Target is IndexExpr indexed && this._model.TypeOf(indexed) is UdtType indexedUdt) {
      // ctx.Timers(i).Field - a UDT ARRAY FIELD, indexed, then a member taken. It parses as an
      // IndexExpr rather than a CallOrIndexExpr because the thing being indexed is a member and not a
      // name, which is the whole of why this branch is separate from the one above it.
      basePtr = this.FieldElementAddress(indexed, indexedUdt);
      udt = indexedUdt;
    } else
      // Name the TARGET's shape, for the reason the lvalue decline beside it does: a count of
      // "unsupported member access" says a decline happened and nothing about what to write.
      throw new IrLoweringException(
        $"unsupported member access: target is {m.Target.GetType().Name} of {this._model.TypeOf(m.Target).GetType().Name}");

    var field = udt.FindField(m.Member) ?? throw new IrLoweringException($"unknown field {m.Member}");
    if (field.ElementCount != 1 && !arrayFieldAllowed)
      throw new IrLoweringException("UDT array field");
    return (basePtr, field);
  }

  /// <summary>
  /// The address of one element of a UDT ARRAY FIELD - the <c>ctx.Timers(i)</c> of
  /// <c>ctx.Timers(i).Active</c>.
  ///
  /// <para>
  /// Each dimension has its own inclusive bounds; the first subscript varies fastest.
  /// Field offsets are relative to the containing record, including records in far storage.
  /// As before, field subscripts are not range-checked.
  /// </para>
  /// </summary>
  private IrValue FieldElementAddress(IndexExpr ix, PbType element) {
    if (ix.Target is not MemberExpr arrayField)
      throw new IrLoweringException($"the indexed {ix.Target.GetType().Name} is not a UDT array field");

    // and the arithmetic is SIXTEEN bits wide, not the subscript's usual thirty-two. A field array
    // lives inside its own record, so the offset it produces is a near one by construction and the
    // high word could not be anything but zero - which is exactly what the direct emitter relies on
    // when it computes the same address with EmitInt16Argument and EmitIndexScale. Carrying the wide
    // form here cost more than the bytes: an i32 multiply plus its high half is a register pair the
    // 8086 allocator has to keep live across the loop, and a READ of one inside a loop then declined
    // the whole function under --no-optimize.
    var (recordBase, field) = this.MemberFieldBase(arrayField, arrayFieldAllowed: true);
    // each subscript measured from its own lower bound - v(1 TO 3) starts at 1 - and the first
    // subscript varying fastest, as in every other PowerBASIC array
    var bounds = field.Bounds ?? [(0, field.ElementCount - 1)];
    if (ix.Arguments.Count != bounds.Count)
      throw new IrLoweringException($"{ix.Arguments.Count} subscripts on the {bounds.Count}-dimensional field {field.Name}");
    IrValue? index = null;
    var stride = 1;
    for (var k = 0; k < bounds.Count; ++k) {
      IrValue subscript = this.Coerce(this.LowerExpr(ix.Arguments[k]), this._model.TypeOf(ix.Arguments[k]), PbType.Integer);
      if (bounds[k].Lower != 0)
        subscript = this._b.Sub(subscript, new IrConstantInt(IrType.I16, bounds[k].Lower));
      if (stride != 1)
        subscript = this._b.Mul(subscript, new IrConstantInt(IrType.I16, stride));
      index = index is null ? subscript : this._b.Add(index, subscript);
      stride *= bounds[k].Upper - bounds[k].Lower + 1;
    }
    IrValue offset = this._b.Mul(index!, new IrConstantInt(IrType.I16, element.Size));
    if (field.Offset != 0)
      offset = this._b.Add(offset, new IrConstantInt(IrType.I16, field.Offset));
    // A computed field offset must carry the segment just like a constant member offset.
    return recordBase is IrFarPtr far
      ? this._b.FarPtr(far.Segment, this._b.Add(far.Offset, offset))
      : this._b.Gep(recordBase, offset);
  }

  #region data pointers (PB 3.2)

  /// <summary>
  /// The value of a PB data pointer, as an IR pointer.
  ///
  /// <para>
  /// PB spells it as a 32-bit seg:off pair and the IR's pointer is a near offset, which is not a
  /// narrowing here: <c>VARPTR32</c> answers <c>DS</c> for every near place (the direct emitter's own
  /// <c>LEA AX, cell</c> / <c>MOV DX, DS</c>), the image is one segment, and a BYVAL pointer override
  /// against a BYREF parameter passes the OFFSET word alone - so the segment half is the one the
  /// program is already running in wherever a pointer can be formed at all.
  /// </para>
  /// <para>
  /// Only the forms whose segment is known that way lower: <c>VARPTR32</c> of storage, and a pointer
  /// read out of another pointer. Making one from an arbitrary DWORD would need an integer-to-pointer
  /// cast the IR does not have, and would be wrong to fake with a value whose segment nobody has
  /// said - so it declines.
  /// </para>
  /// <para>
  /// "Every near place" is the load-bearing half, and an element of a DYNAMIC array is not one: its
  /// address is an offset into the far array heap, and a pointer variable is a near cell, so the
  /// segment is dropped on the way in. <c>@p</c> then happened to read the right word only while the
  /// promoted slot still carried the far value; <c>@p[1]</c> - a <c>GEP</c> the pointer's own near
  /// type governs - read the program's data instead. The <c>AT</c> and paged classes already decline
  /// one level down (<see cref="ElementAddress"/> with <c>farAllowed: false</c>); this is the case
  /// that got through, because a far-heap pointer is an address SPACE rather than an
  /// <see cref="IrFarPtr"/> and nothing was asking.
  /// </para>
  /// </summary>
  /// <summary>An expression that denotes a pointer: a pointer variable, or pointer arithmetic on one.</summary>
  private bool IsPointerOperand(Expression e)
    => this._model.TypeOf(e) is PointerType
      || (e is NameExpr && this._model.VariableBindings.TryGetValue(e, out var symbol) && symbol.Type is PointerType)
      || (e is BinaryExpr { Op: BinaryOp.Add or BinaryOp.Subtract or BinaryOp.PointerAdd or BinaryOp.PointerSub } inner && this.IsPointerOperand(inner.Left));

  private IrValue PointerValue(Expression e) {
    if (e is OutcomePropagationExpr propagation) {
      var (address, _) = this.MemberLValue((MemberExpr)this.LowerOutcomePropagation(propagation));
      return this.PointerFromDword(this._b.Load(IrType.U32, address));
    }
    if (e is MemberExpr field && this._model.TypeOf(field) is PointerType)
      return this.PointerFromDword(this._b.Load(IrType.U32, this.MemberLValue(field).Address));
    if (e is ByValArgExpr byVal)
      return this.PointerValue(byVal.Value);
    if (e is CallOrIndexExpr call && this._model.IntrinsicBindings.TryGetValue(call, out var intrinsic)
        && intrinsic.Name.Equals("VARPTR32", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1) {
      var address = this.AddressOfStorage(call.Arguments[0]);
      return address is IrFarPtr || address.Type.IsFarPointer
        ? throw new IrLoweringException("VARPTR32 of storage outside the default data segment")
        : address;
    }
    // PB's own pointer arithmetic, ptr + n / ptr - n, is UNSCALED: n bytes, whatever the target type
    // (the pb36 +* / -* below are the scaled spelling). It is the form the back-emitter lowers +* to.
    if (e is BinaryExpr { Op: BinaryOp.Add or BinaryOp.Subtract } raw
        && this.IsPointerOperand(raw.Left) && this._model.TypeOf(raw.Right) is ScalarType) {
      var bytes = this.Coerce(this.LowerExpr(raw.Right), this._model.TypeOf(raw.Right), PbType.Integer);
      return this._b.Gep(this.PointerValue(raw.Left),
        raw.Op == BinaryOp.Add ? bytes : this._b.Binary(IrBinaryOp.Sub, new IrConstantInt(IrType.I16, 0), bytes));
    }
    // p = 0: the null pointer. Any other number would need a segment nobody has said.
    if (this._model.TypeOf(e) is ScalarType { IsFloat: false } && this.LowerExpr(e) is IrConstantInt { IsZero: true })
      return new IrNullPtr();
    if (this._model.TypeOf(e) is not PointerType)
      throw new IrLoweringException("unsupported pointer value");
    if (e is NameExpr && this._model.VariableBindings.TryGetValue(e, out var symbol) && symbol.Type is PointerType)
      return this._b.Load(IrType.Ptr, this.SlotFor(symbol));
    if (e is PtrDerefExpr indirect)
      return this._b.Load(IrType.Ptr, this.DerefAddress(indirect));
    // pb36 scaled pointer arithmetic: `p +* i` steps the pointer by i TARGETS, which is the same
    // scaling `@p[i]` performs and is why plain `p + n` keeps its unscaled pb35 meaning. A GEP over a
    // byte offset is exactly that step, and the offset arithmetic is 16-bit because a real-mode near
    // pointer is - the direct emitter wraps at 64K here too.
    if (e is BinaryExpr { Op: BinaryOp.PointerAdd or BinaryOp.PointerSub } arith
        && this._model.TypeOf(arith.Left) is PointerType pointer) {
      var stride = Math.Max(pointer.Target.Size, 1);
      var index = this.Coerce(this.LowerExpr(arith.Right), this._model.TypeOf(arith.Right), PbType.Integer);
      var scaled = this._b.Mul(index, new IrConstantInt(IrType.I16, stride));
      return this._b.Gep(this.PointerValue(arith.Left),
        arith.Op == BinaryOp.PointerAdd ? scaled : this._b.Binary(IrBinaryOp.Sub, new IrConstantInt(IrType.I16, 0), scaled));
    }
    throw new IrLoweringException($"unsupported pointer value ({e.GetType().Name})");
  }

  private bool IsFlat => this._module?.FlatArrayDescriptors == true;

  /// <summary>
  /// A pointer as the DWORD a program sees and a field holds: segment and offset on DOS, the address
  /// itself on a flat target. The null pointer is 0 on both.
  /// </summary>
  private IrValue PointerDword(Expression e) {
    var address = this.PointerValue(e);
    if (address is IrNullPtr)
      return new IrConstantInt(IrType.U32, 0);
    if (this.IsFlat)
      return this._b.Cast(IrCastOp.PtrToInt, address, IrType.U32);
    var offset = this._b.Cast(IrCastOp.PtrToInt, address, IrType.U16);
    var far = this.FarValue(offset, this._b.Call(IrType.I16, this.RuntimeFn("rt_varseg", IrType.I16)));
    // a variable never sits at DS:0, so only a pointer that was read can be null
    return e is CallOrIndexExpr
      ? far
      : this._b.Select(this._b.Cmp(IrCmpPred.Eq, offset, new IrConstantInt(IrType.U16, 0)), new IrConstantInt(IrType.U32, 0), far);
  }

  /// <summary>The address a pointer field's DWORD names; on DOS its offset, as every pointer is near.</summary>
  private IrValue PointerFromDword(IrValue dword)
    => this._b.Cast(IrCastOp.IntToPtr, this.IsFlat ? dword : this._b.Trunc(dword, IrType.U16), IrType.Ptr);

  /// <summary>Lower the sprite's contiguous address and available byte capacity together.</summary>
  private void LowerGraphicsBuffer(Expression expression) {
    if (!this._model.VariableBindings.TryGetValue(expression, out var symbol)
        || symbol.Type is not ArrayType array
        || array.Element is not (ScalarType or MbfType or WideIntType or BcdType)
        || symbol.ArrayClass == ArrayClass.Absolute || this.IsPaged(symbol.ArrayClass))
      throw new IrLoweringException("GET/PUT requires an ordinary contiguous numeric array");

    var isDescriptor = array.IsDynamic || symbol.Storage == VariableStorage.Parameter;
    var subscripts = expression is CallOrIndexExpr indexed ? indexed.Arguments : [];
    if (subscripts.Count != 0 && subscripts.Count != array.Rank)
      throw new IrLoweringException($"GET/PUT array rank mismatch for {symbol.Name}");
    var descriptor = isDescriptor ? this.DynDescriptor(symbol, array.Rank) : default;
    var indices = subscripts.Select(subscript =>
      this.Coerce(this.LowerExpr(subscript), this._model.TypeOf(subscript), PbType.Long)).ToArray();
    IrValue count = new IrConstantInt(IrType.I32, 1);
    IrValue flat = new IrConstantInt(IrType.I32, 0);
    for (var k = 0; k < array.Rank; ++k) {
      IrValue lo;
      IrValue extent;
      if (isDescriptor) {
        lo = this._b.Load(IrType.I32, descriptor.Lo[k]);
        extent = this._b.Load(IrType.I32, descriptor.Size[k]);
      } else {
        var bound = array.StaticBounds![k];
        lo = new IrConstantInt(IrType.I32, bound.Lower);
        extent = new IrConstantInt(IrType.I32, bound.Upper - bound.Lower + 1);
      }
      if (indices.Length != 0) {
        var index = indices[k];
        this.EmitBoundsCheck(index, lo, this._b.Sub(this._b.Add(lo, extent), new IrConstantInt(IrType.I32, 1)));
        flat = this._b.Add(flat, this._b.Mul(this._b.Sub(index, lo), count));
      }
      count = this._b.Mul(count, extent);
    }

    var capacity = this.ArrayBytes(this._b.Sub(count, flat), array);
    var displacement = this._b.Trunc(this.ArrayBytes(flat, array), IrType.I16);
    IrValue baseOffset;
    IrValue segment;
    if (isDescriptor) {
      if (descriptor.Segment is { } segmentCell) {
        baseOffset = this._b.Load(IrType.I16, descriptor.Data);
        segment = this._b.Load(IrType.I16, segmentCell);
      } else {
        baseOffset = this._b.Cast(IrCastOp.PtrToInt, this._b.Load(IrType.FarPtr, descriptor.Data), IrType.I16);
        segment = this.SegmentOfBlock(descriptor);
      }
    } else {
      baseOffset = this._b.Cast(IrCastOp.PtrToInt, this.SlotFor(symbol), IrType.I16);
      segment = this._b.Call(IrType.I16, this.RuntimeFn("rt_varseg", IrType.I16));
    }
    this._b.Store(this._b.Add(baseOffset, displacement), this.RuntimeCell("rt_gbufofs", IrType.I16));
    this._b.Store(segment, this.RuntimeCell("rt_gbufseg", IrType.I16));
    this._b.Store(capacity, this.RuntimeCell("rt_gbufcap", IrType.I32));
  }

  /// <summary>
  /// The address of what a <c>VARPTR</c> / <c>VARPTR32</c> names: a variable, a static-array element,
  /// a record field or the place another pointer already points at. Anything else has no address to
  /// take.
  /// </summary>
  private IrValue AddressOfStorage(Expression e) {
    if (e is NameExpr && this._model.VariableBindings.TryGetValue(e, out var symbol))
      return this.SlotFor(symbol);
    if (e is CallOrIndexExpr indexed && this._model.VariableBindings.TryGetValue(indexed, out var array) && array.Type is ArrayType)
      return this.ElementAddress(indexed).Address;
    if (e is MemberExpr member)
      return this._model.VariableBindings.TryGetValue(member, out var flat)
        ? this.SlotFor(flat)                                  // Max.X where Max is not a record: one flat variable
        : this.MemberFieldAddress(member).Address;
    if (e is PtrDerefExpr deref)
      return this.DerefAddress(deref);
    throw new IrLoweringException("VARPTR of an expression that is not storage");
  }

  /// <summary>The offset half of a storage address, whichever segment it is in.</summary>
  private IrValue OffsetOf(IrValue address)
    => address is IrFarPtr far
      ? this._b.Cast(IrCastOp.BitCast, far.Offset, IrType.U16)
      : this._b.Cast(IrCastOp.PtrToInt, address, IrType.U16);

  /// <summary>
  /// The segment <c>VARSEG</c> answers for what <paramref name="e"/> names.
  ///
  /// <para>
  /// This used to be <c>rt_varseg</c> unconditionally, and <c>rt_varseg</c> is two instructions -
  /// <c>MOV AX, DS</c> and a <c>RET</c>. That is the right answer for every place a PB program can
  /// name EXCEPT an array element, and the operand was never looked at, so <c>VARSEG</c> of an
  /// element of a dynamic or <c>AT</c> array answered <c>DS</c>. The direct emitter answers
  /// <c>place.Far ? ES : DS</c>, and genuine PBC 3.50 agrees with it: a dynamic array's elements are
  /// in the far array heap and an <c>AT</c> array's are in the segment it names. A <c>DEF SEG</c>
  /// built out of the wrong one reads and writes the program's own data instead, which is a wrong
  /// answer rather than a missing feature.
  /// </para>
  /// <para>
  /// The ANSWER is read off the symbol rather than off the address, because the far array heap is one
  /// segment for the whole image (<c>rt_arrseg</c>, the very cell the direct emitter loads <c>ES</c>
  /// from) and an <c>AT</c> array's segment is the compile-time constant its <c>DIM</c> named. The
  /// operand is nevertheless ADDRESSED, and that is not decoration: <c>VARSEG(a%(Side%(1)))</c> calls
  /// <c>Side%</c> once under genuine PBC 3.50 and once under the direct emitter, which forms the place
  /// before asking which segment it is in. Answering from the symbol alone skipped the call, so a
  /// subscript with a side effect - or a bounds check under <c>$ERROR BOUNDS ON</c> - simply did not
  /// happen. The address itself is discarded and the pure half of it dies with DCE.
  /// </para>
  /// <para>
  /// A paged class has no ONE segment - it is recomputed per element from the byte offset or from the
  /// EMS window - but the question was never about the array. <c>VARSEG(h(1))</c> names an ELEMENT,
  /// and the far pointer the access itself forms carries that element's segment; answering with it is
  /// the same address the read of <c>h(1)</c> would use, formed the same way and including the EMS
  /// remap, which is what the direct emitter does by building the place first.
  /// </para>
  /// </summary>
  private IrValue SegmentOfStorage(Expression e) {
    if (e is CallOrIndexExpr indexed && this._model.VariableBindings.TryGetValue(indexed, out var array)
        && array.Type is ArrayType element) {
      if (this.IsPaged(array.ArrayClass))
        return this.ElementAddress(indexed, farAllowed: true).Address is IrFarPtr paged
          ? paged.Segment
          : throw new IrLoweringException($"VARSEG of an element of the {array.ArrayClass} array {array.Name}");
      this.ElementAddress(indexed, farAllowed: true);
      if (array.ArrayClass == ArrayClass.Absolute)
        return this._absoluteSegments.TryGetValue(array, out var segmentCell)
          ? this._b.Load(IrType.I16, segmentCell)
          : throw new IrLoweringException($"VARSEG of {array.Name} before its DIM ... AT was lowered");
      if (element.IsDynamic || array.Storage == VariableStorage.Parameter)
        return this.SegmentOfBlock(this.DynDescriptor(array, element.Rank));
    } else {
      this.AddressOfStorage(e);
    }
    return this._b.Call(IrType.I16, this.RuntimeFn("rt_varseg", IrType.I16));
  }

  /// <summary>
  /// The address <c>@p</c> / <c>@p[i]</c> denotes: the pointer itself, or the pointer stepped by
  /// <c>i</c> whole targets. The index is ZERO-based whatever OPTION BASE says and is scaled by the
  /// target's size, which is what the direct emitter's <c>IMUL BX</c> against <c>SIZEOF(target)</c>
  /// does.
  /// </summary>
  private IrValue DerefAddress(PtrDerefExpr deref) {
    var address = this.PointerValue(deref.Pointer);
    if (deref.Index is not { } index)
      return address;
    var size = Math.Max(this._model.TypeOf(deref).Size, 1);
    var scaled = this._b.Mul(this.Coerce(this.LowerExpr(index), this._model.TypeOf(index), PbType.Long),
      new IrConstantInt(IrType.I32, size));
    return this._b.Gep(address, scaled);
  }

  #endregion

  /// <summary>
  /// PRINT, LPRINT and PRINT USING, console and file form.
  ///
  /// <para>
  /// LPRINT is the same statement with the output pointed at the printer, so it is this one
  /// bracketed by <c>rt_lprint_on</c> / <c>rt_lprint_off</c> - the direct emitter's own four MOVs,
  /// given a name because the IR cannot write them inline (DosRuntime.Printer.cs). Everything
  /// between them - items, separators, comma zones, TAB, a USING clause - is unchanged, because all
  /// of it already writes through the runtime's current-output cell.
  /// </para>
  ///
  /// <para>
  /// LPRINT to a FILE NUMBER declines. The parser accepts <c>LPRINT #1,</c> and the direct emitter
  /// resolves it by letting the file win - it points the output at the printer and then at the file,
  /// one statement wide. This path selects the file per CALL and puts the console back after each
  /// one, so the printer half would survive exactly as far as the first item and then be silently
  /// dropped. Two answers for one statement is worse than none.
  /// </para>
  /// </summary>
  private void LowerPrint(PrintStmt p) {
    if (this._module is null)
      throw new IrLoweringException("PRINT requires whole-module lowering");
    if (p.IsLPrint && p.FileNumber is not null)
      throw new IrLoweringException("LPRINT to a file number");
    var file = p.FileNumber is { } fn ? this.FileNum(fn) : null;

    if (p.IsLPrint)
      this._b.Call(IrType.Void, this.RuntimeFn("rt_lprint_on", IrType.Void));

    if (p.UsingFormat is not null)
      this.LowerPrintUsing(p, file);
    else {
      foreach (var item in p.Items) {
        if (item.Value is { } expr)
          this.LowerPrintItem(file, expr);
        if (item.Separator == PrintSeparator.Comma)
          this.EmitIo(file, "print", "comma", IrType.Void, []);   // advance to the next 14-column print zone
      }

      if (p.Items.Count == 0 || p.Items[^1].Separator == PrintSeparator.Newline)
        this.EmitIo(file, "print", "nl", IrType.Void, []);
    }

    if (p.IsLPrint)
      this._b.Call(IrType.Void, this.RuntimeFn("rt_lprint_off", IrType.Void));
  }

  /// <summary>
  /// <c>PRINT USING "fmt"; a; b; ...</c> - the format read at COMPILE time into literal runs and
  /// numeric fields (<see cref="Runtime.UsingFormat"/>), then one runtime call per piece.
  ///
  /// <para>
  /// Nothing here is inline, so the whole statement is composition, and the composition is the
  /// direct emitter's own piece for piece: literal text goes through the same <c>rt_print_str</c> a
  /// string literal in an ordinary PRINT does, and a numeric field is scaled by ten to its decimal
  /// count, rounded to a 32-bit integer and handed to <c>rt_usefmt</c> with the packed field spec.
  /// The scale-then-round is not a rendering choice: <c>rt_usefmt</c> prints DIGITS and places a
  /// point among them, so 3.14159 in <c>##.##</c> has to reach it as 314.
  /// </para>
  ///
  /// <para>
  /// The rounding is the x87's - nearest, ties to even - because the direct emitter's FISTP is, and
  /// it is spelled <see cref="IrCastOp.FPToSIRound"/> DIRECTLY rather than through
  /// <see cref="Coerce"/>. Coerce would additionally apply <c>$ERROR OVERFLOW</c>'s range trap and
  /// the BASCOM dialects' round-half-away-from-zero, neither of which a USING field goes through on
  /// the other path: a field too narrow for its value overflows the field, not the program.
  /// </para>
  ///
  /// <para>
  /// The arithmetic is done at the x87's own width whatever the value's declared type, for the
  /// reason PRINT hands floats over at eighty bits: that is where the direct emitter's value already
  /// is when it multiplies, and rounding it to sixty-four first would be a step that emitter does
  /// not take.
  /// </para>
  ///
  /// <para>
  /// Literal masks with sufficient fields retain the specialized path; runtime masks and literal
  /// masks that need cycling use the cursor-based scanner. Unused fields are not printed.
  /// </para>
  ///
  /// <para>
  /// <b>The 32-bit ceiling, and where the two paths part company inside it.</b> <c>rt_usefmt</c>
  /// takes the scaled value in <c>DX:AX</c>, so a field whose value times ten to its decimal count
  /// reaches 2^31 is beyond what EITHER back end can render - <c>PRINT USING "###,###,###.##"</c>
  /// tops out at 21474836.47. Genuine PowerBASIC prints an overflowing field with a leading
  /// <c>%</c>; neither of these does, and above the ceiling they do not even agree on the wrong
  /// answer: the direct emitter scales in ASSEMBLY, so its FISTP faults and stores the x87's
  /// integer-indefinite 8000_0000h, while the scale here is an IR multiply that <c>IrConstFold</c>
  /// can reach and WRAPS. Matching it would mean folding out-of-range conversions the x87 way -
  /// which the direct emitter itself does not do for an ordinary <c>n&amp; = d#</c> store, where it
  /// folds and wraps like this. The two are inconsistent with each OTHER at the source, so there is
  /// no single rule this path could adopt that agrees with both. Lifting the ceiling is the real
  /// fix, and it is a 64-bit formatter in the runtime rather than anything here.
  /// </para>
  /// </summary>
  private void LowerPrintUsing(PrintStmt p, IrValue? file) {
    var values = p.Items.Where(i => i.Value is not null).Select(i => i.Value!).ToArray();
    if (p.UsingFormat is StringLiteralExpr literal
        && Runtime.UsingFormat.Parse(literal.Value).Count(s => s.Field is not null) >= values.Length)
      this.EmitUsingBody(file, literal.Value, values);
    else
      this.LowerRuntimePrintUsing(p.UsingFormat!, file, values);

    if (p.Items.Count == 0 || p.Items[^1].Separator == PrintSeparator.Newline)
      this.EmitIo(file, "print", "nl", IrType.Void, []);
  }

  /// <summary>
  /// The field emission <c>PRINT USING</c> and <c>USING$</c> share, with no trailing newline - the
  /// same split the direct emitter makes (CodeGenerator.Io.cs, <c>EmitUsingBody</c>), and for the
  /// same reason: the two statements differ in WHERE the text goes and in nothing else.
  /// </summary>
  private void EmitUsingBody(IrValue? file, string format, IEnumerable<Expression> values) {
    var segments = Runtime.UsingFormat.Parse(format);
    var index = 0;

    foreach (var value in values) {
      while (index < segments.Count && segments[index].Field is null)
        this.UsingLiteral(file, segments[index++].Literal!);
      if (index >= segments.Count)
        throw new IrLoweringException("more PRINT USING values than fields");
      var field = segments[index++].Field!.Value;

      // a string in a numeric field prints as itself: PB's '&' approximation, and what the direct
      // emitter does with it
      if (this._model.TypeOf(value) is StringType or FlexType or FixedStringType or AsciizType) {
        this.EmitIo(file, "print", "strvar", IrType.Void, [IrType.Ptr], this.LowerStringExpr(value));
        continue;
      }

      if (this.ExactUsingField(value, new IrConstantInt(IrType.I32, field.Spec)) is { } exactField) {
        this.EmitIo(file, "print", "strvar", IrType.Void, [IrType.Ptr], exactField);
        continue;
      }
      var valueType = this._model.TypeOf(value);
      var effective = valueType is MbfType mbf ? IeeeFormOf(mbf) : valueType;
      if (effective is not ScalarType)
        throw new IrLoweringException("PRINT USING of a non-numeric, non-string value");
      var scaled = this.Coerce(this.LowerExpr(value), valueType, PbType.Ext);
      if (field.Decimals > 0)
        scaled = this._b.Binary(IrBinaryOp.FMul, scaled,
          new IrConstantFloat(IrType.F80, Math.Pow(10, field.Decimals)));
      this.EmitIo(file, "using", "field", IrType.Void, [IrType.I32, IrType.I32],
        this._b.Cast(IrCastOp.FPToSIRound, scaled, IrType.I32),
        new IrConstantInt(IrType.I32, field.Spec));
    }

    while (index < segments.Count && segments[index].Field is null)
      this.UsingLiteral(file, segments[index++].Literal!);
  }

  /// <summary>
  /// <c>USING$("fmt", a, b, ...)</c> - the PRINT USING text as a STRING instead of as output.
  ///
  /// <para>
  /// It is the same body written to a different place, which is what the runtime's capture mode
  /// already means: <c>rt_capon</c> points every print routine at <c>rt_capbuf</c>, the fields are
  /// emitted exactly as <c>PRINT USING</c> emits them, and <c>rt_capoff</c> hands back what was
  /// written as a string handle. The direct emitter does precisely this with the same two cells
  /// (CodeGenerator.Intrinsics.cs); it writes the four instructions inline where this calls two
  /// routines, for the reason DosRuntime.Capture.cs gives.
  /// </para>
  ///
  /// <para>
  /// The device argument is <c>null</c> - the CONSOLE entries - and that is not an approximation:
  /// capture mode is read by the console routines, so the text has to be aimed at them to be caught
  /// at all. Nothing reaches the screen, because <c>rt_capmode</c> is what decides between the two.
  /// </para>
  ///
  /// <para>
  /// A non-literal format cannot go through that machinery at all: the format is read at COMPILE time
  /// into fields, and there is nothing to read. The runtime parses one itself - <c>rt_usingdyn</c> -
  /// for a SINGLE numeric field, and that is the whole of what either path offers. Every other shape
  /// declines here exactly as it does on the other side, so answering this one is matching the direct
  /// emitter rather than inventing a second behaviour.
  /// </para>
  /// </summary>
  private IrValue LowerUsingString(CallOrIndexExpr ci) {
    if (ci.Arguments.Count > 0 && ci.Arguments[0] is not StringLiteralExpr) {
      if (ci.Arguments.Count != 2)
        throw new IrLoweringException("non-literal USING$ format with multiple values");
      // the value first, because the format is a STRING expression and evaluating one never touches
      // the x87 - which is where the value has to still be when the call happens
      var rendered = this.Coerce(this.LowerExpr(ci.Arguments[1]), this._model.TypeOf(ci.Arguments[1]), PbType.Double);
      return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_using_dynamic", IrType.Ptr, IrType.F64, IrType.Ptr),
        rendered, this.LowerStringExpr(ci.Arguments[0]));
    }
    if (ci.Arguments.Count == 0 || ci.Arguments[0] is not StringLiteralExpr format)
      throw new IrLoweringException("non-literal USING$ format");
    this._b.Call(IrType.Void, this.RuntimeFn("rt_capture_begin", IrType.Void));
    this.EmitUsingBody(null, format.Value, ci.Arguments.Skip(1));
    return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_capture_end", IrType.Ptr));
  }

  /// <summary>One literal run of a USING format, through the literal pool - the same call a string literal in an ordinary PRINT makes.</summary>
  private void UsingLiteral(IrValue? file, string text) {
    if (text.Length == 0)
      return;
    var bytes = System.Text.Encoding.Latin1.GetBytes(text);
    this.EmitIo(file, "print", "str", IrType.Void, [IrType.Ptr, IrType.I32],
      this._module!.AddStringConstant(bytes), new IrConstantInt(IrType.I32, bytes.Length));
  }

  /// <summary>
  /// WRITE: the items comma-separated, strings in quotes, numbers with no sign column, then a newline.
  ///
  /// <para>
  /// Every piece of this is already a runtime call the IR can make - there is no inline anything -
  /// so the whole statement is composition, and the composition is the direct emitter's own, item for
  /// item. A number goes through STR$ and then LTRIM$ because that is what strips the leading space
  /// PB's numeric formatter reserves for a sign; WRITE is the one output statement that does not want
  /// it.
  /// </para>
  /// </summary>
  private void LowerWrite(WriteStmt write) {
    if (this._module is null)
      throw new IrLoweringException("WRITE requires whole-module lowering");
    var file = write.FileNumber is { } fn ? this.FileNum(fn) : null;

    for (var i = 0; i < write.Items.Count; ++i) {
      if (i > 0)
        this.WritePunctuation(file, ",");
      var item = write.Items[i];
      if (this._model.TypeOf(item) is StringType or FlexType or FixedStringType or AsciizType) {
        this.WritePunctuation(file, "\"");
        this.EmitIo(file, "print", "strvar", IrType.Void, [IrType.Ptr], this.LowerStringExpr(item));
        this.WritePunctuation(file, "\"");
        continue;
      }
      this.EmitIo(file, "print", "strvar", IrType.Void, [IrType.Ptr],
        this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_ltrim", IrType.Ptr, IrType.Ptr), this.LowerWriteNumber(item)));
    }

    this.EmitIo(file, "print", "nl", IrType.Void, []);
  }

  /// <summary>
  /// The text WRITE renders a NUMBER as, which is not the text STR$ renders it as. The difference is
  /// the float widths: STR$ keeps the argument's display precision (<c>STR$(sg)</c> is seven
  /// significant digits), while WRITE hands every real to the DOUBLE formatter whatever its declared
  /// type. Genuine PBC 3.50 writes <c>1.66666662693024</c> for a SINGLE holding 5/3 - the single's
  /// exact value rendered at fifteen digits - where it prints <c>1.666667</c> for the same cell, and
  /// the direct emitter's <c>EmitWrite</c> says the same thing by falling every non-integer case into
  /// <c>StrF64</c>. Routing through <c>LowerStrOf</c> instead made WRITE agree with STR$ and disagree
  /// with both of them.
  ///
  /// <para>
  /// The integer widths follow the same source: an unsigned type renders UNSIGNED, so a WORD holding
  /// 60000 is not -5536 and a DWORD holding 3000000000 is not -1294967296.
  /// </para>
  /// </summary>
  private IrValue LowerWriteNumber(Expression item) {
    var stored = this._model.TypeOf(item);
    if (stored is WideIntType wide)
      return this.LowerWideStr(item, wide);
    if (Valued(stored) is not ScalarType s)
      throw new IrLoweringException("WRITE of a non-numeric, non-string value");
    // pb36 writes a QUAD or QWORD with every digit
    if (!s.IsFloat && s.ByteSize == 8 && this.ExactIntegerText)
      return this._b.Call(IrType.Ptr, this.RuntimeFn(s.Signed ? "rt_str_from_i64x" : "rt_str_from_u64", IrType.Ptr,
        IrType.Integer(64, s.Signed)), this.Coerce(this.LowerExpr(item), stored, s));
    // every real, and a QUAD, through the DOUBLE formatter - on the x87, at its own width
    if (s.IsFloat || s.ByteSize == 8)
      return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_from_double", IrType.Ptr, IrType.F80),
        this.Coerce(this.LowerExpr(item), stored, PbType.Ext));
    var (name, ty) = ($"rt_str_from_{(s.Signed ? "i" : "u")}{s.ByteSize * 8}", IrType.Integer(s.ByteSize * 8));
    return this._b.Call(IrType.Ptr, this.RuntimeFn(name, IrType.Ptr, ty),
      this.Coerce(this.LowerExpr(item), stored, s));
  }

  /// <summary>One of WRITE's fixed characters - the separator or a quote - through the literal pool.</summary>
  private void WritePunctuation(IrValue? file, string text) {
    var bytes = System.Text.Encoding.Latin1.GetBytes(text);
    this.EmitIo(file, "print", "str", IrType.Void, [IrType.Ptr, IrType.I32],
      this._module!.AddStringConstant(bytes), new IrConstantInt(IrType.I32, bytes.Length));
  }

  /// <summary>
  /// <c>SLEEP [n]</c>: delay n seconds, or - when n is zero or was not written - block until a key.
  ///
  /// <para>
  /// The two are alternatives rather than a sequence, which is worth stating because the statement
  /// reads like "sleep, then wake on a key": a non-zero SLEEP returns when the time is up and no key
  /// will shorten it, and a zero SLEEP waits for the key with no timeout. The direct emitter decides
  /// with an <c>FTST</c> on the value it has already pushed, so the test is on the DOUBLE and a count
  /// like 0.4 sleeps rather than waiting for a key.
  /// </para>
  /// <para>
  /// <c>SLEEP</c> with no argument at all needs no test and lowers to the key wait directly, which is
  /// also what the direct emitter does - it marks the wait label instead of emitting the comparison.
  /// </para>
  /// </summary>
  private void LowerSleep(Expression? seconds) {
    if (seconds is null) {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_sleep_key", IrType.Void));
      return;
    }

    var count = this.Coerce(this.LowerExpr(seconds), this._model.TypeOf(seconds), PbType.Double);
    var delay = this.NewBlock("sleep.delay");
    var key = this.NewBlock("sleep.key");
    var done = this.NewBlock("sleep.done");
    this._b.CondBr(this._b.Cmp(IrCmpPred.Fone, count, IrBuilder.ConstFloat(IrType.F64, 0)), delay, key);

    this._b.Position(delay);
    this._b.Call(IrType.Void, this.RuntimeFn("rt_delay", IrType.Void, IrType.F64), count);
    this._b.Br(done);

    this._b.Position(key);
    this._b.Call(IrType.Void, this.RuntimeFn("rt_sleep_key", IrType.Void));
    this._b.Br(done);

    this._b.Position(done);
  }

  /// <summary>
  /// <c>WAIT port, mask [, xor]</c>: read the port until a bit the caller names comes up.
  ///
  /// <para>
  /// The XOR argument is what lets one statement wait for either edge - without it the test is "any of
  /// these bits set", and with <c>xor</c> equal to the mask it becomes "any of them clear". It
  /// defaults to zero, which is the plain form.
  /// </para>
  /// <para>
  /// Everything is byte-wide because the port is: <c>IN AL, DX</c> reads eight bits, and the direct
  /// emitter puts the mask in CL and the XOR value in CH for exactly that reason. Masking to a byte
  /// here keeps the routed test asking the same question - a 16-bit AND against a mask above 255 would
  /// wait for a bit the port cannot deliver, and wait forever.
  /// </para>
  /// </summary>
  private void LowerWait(Expression port, Expression mask, Expression? flip) {
    var byteMask = new IrConstantInt(IrType.I16, 0xFF);
    var wanted = this._b.And(this.IntegerValue(mask), byteMask);
    var inverted = this._b.And(flip is null ? new IrConstantInt(IrType.I16, 0) : this.IntegerValue(flip), byteMask);
    var address = this.IntegerValue(port);

    var poll = this.NewBlock("wait.poll");
    var done = this.NewBlock("wait.done");
    this._b.Br(poll);

    this._b.Position(poll);
    var sample = this._b.And(
      this._b.Call(IrType.I16, this.RuntimeFn("rt_inp", IrType.I16, IrType.I16), address), byteMask);
    var tested = this._b.And(this._b.Xor(sample, inverted), wanted);
    this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, tested, new IrConstantInt(IrType.I16, 0)), done, poll);

    this._b.Position(done);
  }

  /// <summary>
  /// <c>STDOUT expr [;]</c>: an ordinary console PRINT, with the console pointed back at itself first.
  ///
  /// <para>
  /// Those two stores are the whole of what STDOUT adds, and they are the same two the routed path
  /// already emits after a <c>PRINT #n</c> - the file number and the print COLUMN the console keeps,
  /// since each open file carries its own. Writing them again here rather than assuming the console is
  /// already selected is what the direct emitter does, and the assumption would be one statement away
  /// from wrong: STDOUT exists precisely to be reachable when output has been sent somewhere else.
  /// </para>
  /// </summary>
  private void LowerStdOut(StdOutStmt stdOut) {
    this._b.Store(new IrConstantInt(IrType.I16, 1), this.RuntimeCell("rt_curout", IrType.I16));
    this._b.Store(this.RuntimeCell("rt_col", IrType.I16), this.RuntimeCell("rt_colptr", IrType.Ptr));
    if (stdOut.Value is { } value)
      this.LowerPrintItem(null, value);
    if (!stdOut.NoNewline)
      this.EmitIo(null, "print", "nl", IrType.Void, []);
  }

  /// <summary>
  /// <c>STDIN LINE, s$</c> / <c>STDIN n, s$</c>: a read from PB file number 0, which is the console.
  /// The two forms are the two routines LINE INPUT and <c>INPUT$(n, #f)</c> already use, asked for
  /// file zero - so nothing here is a second implementation of either.
  /// </summary>
  private void LowerStdIn(StdInStmt stdIn) {
    var zero = new IrConstantInt(IrType.I32, 0);
    var line = stdIn.Line
      ? this._b.Call(IrType.Ptr, this.RuntimeFn("rt_finput_line", IrType.Ptr, IrType.I32), zero)
      : this._b.Call(IrType.Ptr, this.RuntimeFn("rt_fget_str", IrType.Ptr, IrType.I32, IrType.I32),
        zero, this.WordArg(stdIn.Count ?? throw new IrLoweringException("STDIN with neither LINE nor a count")));
    this.ReplaceString(line, this.StringTargetAddress(stdIn.Target));
  }

  private void LowerPrintItem(IrValue? file, Expression expr) {
    if (expr is CallOrIndexExpr ts && this._model.IntrinsicBindings.TryGetValue(ts, out var tsi) && tsi.Name is "TAB" or "SPC") {
      var n = this.Coerce(this.LowerExpr(ts.Arguments[0]), this._model.TypeOf(ts.Arguments[0]), PbType.Long);
      this.EmitIo(file, "print", tsi.Name == "TAB" ? "tab" : "spc", IrType.Void, [IrType.I32], n);
      return;
    }
    if (expr is StringLiteralExpr lit) {
      var bytes = System.Text.Encoding.Latin1.GetBytes(lit.Value);
      var global = this._module!.AddStringConstant(bytes);
      this.EmitIo(file, "print", "str", IrType.Void, [IrType.Ptr, IrType.I32], global, new IrConstantInt(IrType.I32, bytes.Length));
      return;
    }
    if (this._model.TypeOf(expr) is StringType or FlexType or FixedStringType or AsciizType) {
      this.EmitIo(file, "print", "strvar", IrType.Void, [IrType.Ptr], this.LowerStringExpr(expr));
      return;
    }
    // an MBF value prints as the IEEE number it converts to - the runtime's print entries take a
    // value on the x87, which is the one thing MBF bits cannot be. FIX and BCD reach the same
    // formatter for the same reason: what prints is the number, not the cell.
    var printed = this._model.TypeOf(expr);
    // a wide integer prints as its STR$ form and the space every number is followed by
    if (printed is WideIntType wide) {
      this.EmitIo(file, "print", "strvar", IrType.Void, [IrType.Ptr], this.LowerWideStr(expr, wide));
      var space = this._module!.AddStringConstant([(byte)' ']);
      this.EmitIo(file, "print", "str", IrType.Void, [IrType.Ptr, IrType.I32], space, new IrConstantInt(IrType.I32, 1));
      return;
    }
    printed = GetDisplayType(printed);
    if (printed is not ScalarType s)
      throw new IrLoweringException("PRINT of a non-numeric, non-literal item");
    // A float is handed to the formatter at the x87's own width whatever its declared type, and the
    // NAME picks the digit count - which is the runtime's own model: rt_print_f32 and rt_print_f64
    // share a body and differ only in the significant digits they set. Narrowing here would undo
    // exactly the precision LowerArithmetic keeps.
    var (suffix, ty) = NumericSuffix(s);
    if (suffix == "i64" && this.ExactIntegerText)
      suffix = "i64x";                               // pb36: every digit, not the DOUBLE formatter's 15
    var printedAt = s.IsFloat ? PbType.Ext : s;
    this.EmitIo(file, "print", suffix, IrType.Void, [s.IsFloat ? IrType.F80 : ty],
      this.Coerce(this.LowerExpr(expr), this._model.TypeOf(expr), printedAt));
  }

  private void LowerInput(InputStmt input) {
    if (this._module is null)
      throw new IrLoweringException("INPUT requires whole-module lowering");
    var file = input.FileNumber is { } fn ? this.FileNum(fn) : null;

    // A console INPUT prompts once per STATEMENT, not once per variable it reads: the program's own
    // prompt string when it has one, and PB's "? " when the punctuation after that prompt is a
    // SEMICOLON - which is what the two spellings are FOR. A comma leaves the prompt standing alone
    // (`INPUT "Name", n$` -> `Name`), a semicolon appends the question mark (`INPUT "Name"; n$` ->
    // `Name? `), and a bare INPUT is the question mark by itself. LINE INPUT prompts only when it
    // was given one, and takes the same semicolon rule when it was.
    if (file is null) {
      var suffix = (input.Prompt is null && !input.IsLineInput) || input.PromptSemicolon ? "? " : "";
      var prompt = (input.Prompt ?? "") + suffix;
      if (prompt.Length > 0) {
        var bytes = System.Text.Encoding.Latin1.GetBytes(prompt);
        var global = this._module.AddStringConstant(bytes);
        this.EmitIo(null, "print", "str", IrType.Void, [IrType.Ptr, IrType.I32], global, new IrConstantInt(IrType.I32, bytes.Length));
      }
    }

    foreach (var target in input.Targets) {
      if (target is NameExpr && this._model.VariableBindings.TryGetValue(target, out var strSym) && strSym.Type is StringType) {
        // the read replaces the variable's value, so the handle it held goes as an assignment's does
        // (#920): without the release, LINE INPUT # over a long file ran out of string space
        var inputSlot = this.SlotFor(strSym);
        var read = this.EmitIo(file, "input", input.IsLineInput ? "line" : "str", IrType.Ptr, []);
        this.FreeReplacedString(inputSlot);
        this._b.Store(read, inputSlot);
        continue;
      }
      if (target is NameExpr && this._model.VariableBindings.TryGetValue(target, out var fstrSym) && fstrSym.Type is FixedStringType fixedStr) {
        var handle = this.EmitIo(file, "input", input.IsLineInput ? "line" : "str", IrType.Ptr, []);
        this._b.Call(IrType.Void, this.RuntimeFn("rt_str_to_fixed", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
          this.SlotFor(fstrSym), new IrConstantInt(IrType.I32, fixedStr.Length), handle);   // pad/truncate the input into the fixed buffer
        continue;
      }
      if (this._model.TypeOf(target) is WideIntType wideTarget) {
        this.LowerWideInput(file, target, wideTarget);
        continue;
      }
      var (addr, type) = this.LValue(target, "INPUT");
      if (Valued(type) is not ScalarType s)
        throw new IrLoweringException("INPUT into a non-scalar target");
      // a QWORD, and under pb36 a QUAD, is read as text and parsed exactly (IrLowering.IntegerText)
      if (this.ReadsQuadExactly(s)) {
        this._b.Store(this.Coerce(this.QuadFromText(this.EmitIo(file, "input", "str", IrType.Ptr, []), s), s, type), addr);
        continue;
      }
      // an INT8 is read as the INTEGER the runtime has a reader for, and narrowed like any store
      if (s is { IsFloat: false, ByteSize: 1, Signed: true }) {
        this._b.Store(this.Coerce(this.EmitIo(file, "input", "i16", IrType.I16, []), PbType.Integer, type), addr);
        continue;
      }
      var (suffix, ty) = NumericSuffix(s);
      this._b.Store(this.Coerce(this.EmitIo(file, "input", suffix, ty, []), s, type), addr);
    }
  }

  private void LowerOpen(OpenStmt o) {
    if (this._module is null)
      throw new IrLoweringException("OPEN requires whole-module lowering");
    var recLen = o.RecordLength is { } rl
      ? this.Coerce(this.LowerExpr(rl), this._model.TypeOf(rl), PbType.Long)
      : new IrConstantInt(IrType.I32, 0);              // 0 = no fixed record length (sequential)
    this._b.Call(IrType.Void, this.RuntimeFn("rt_file_open", IrType.Void, IrType.I32, IrType.Ptr, IrType.I32, IrType.I32),
      this.FileNum(o.FileNumber), this.LowerStringExpr(o.FileName), new IrConstantInt(IrType.I32, (int)o.Mode), recLen);
  }

  /// <summary>Random/binary record I/O of one fixed-size scalar variable (GET/PUT #n, rec, var).</summary>
  private void LowerGetPut(GetPutFileStmt s) {
    if (this._module is null)
      throw new IrLoweringException("GET/PUT requires whole-module lowering");
    // The bare form names no variable: the record moves through the FIELD windows registered for the
    // file. Positioning is a separate call rather than an argument, because the runtime routine that
    // walks the fields takes only the file - the direct emitter seeks first for the same reason.
    if (s.Variable is null) {
      var target = this.FileNum(s.FileNumber);
      if (s.RecordNumber is { } at)
        this._b.Call(IrType.Void, this.RuntimeFn("rt_file_setpos", IrType.Void, IrType.I32, IrType.I32),
          target, this.Coerce(this.LowerExpr(at), this._model.TypeOf(at), PbType.Long));
      this._b.Call(IrType.Void,
        this.RuntimeFn(s.IsGet ? "rt_field_get" : "rt_field_put", IrType.Void, IrType.I32), target);
      return;
    }
    // A STRING variable is not a record of its own size - it is a HANDLE, and the bytes are in the
    // heap. The runtime already has the pair for it (rt_fgetinto / rt_fputraw, file in AX and the raw
    // handle in DX), and the direct emitter calls exactly those; only the IR had no name for them, so
    // GET/PUT of a string declined and took the module body with it - 11 times over the SVGA corpus,
    // where reading a header into a string is how a file gets parsed.
    if (this._model.TypeOf(s.Variable) is StringType or FlexType) {
      var stringFile = this.FileNum(s.FileNumber);
      if (s.RecordNumber is { } stringAt)
        this._b.Call(IrType.Void, this.RuntimeFn("rt_file_setpos", IrType.Void, IrType.I32, IrType.I32),
          stringFile, this.Coerce(this.LowerExpr(stringAt), this._model.TypeOf(stringAt), PbType.Long));
      // The RAW handle out of the variable's own cell, not a string EXPRESSION. LowerStringExpr
      // yields a value - for GET that is a copy, and the runtime then fills the copy while the
      // variable keeps what it had: the test read back the four spaces it started with instead of
      // the four bytes in the file. The direct emitter reads the cell, and so does this.
      this._b.Call(IrType.Void,
        this.RuntimeFn(s.IsGet ? "rt_file_get_into" : "rt_file_put_raw", IrType.Void, IrType.I32, IrType.Ptr),
        stringFile, this._b.Load(IrType.Ptr, this.StringTargetAddress(s.Variable)));
      return;
    }
    IrValue address;
    int recordSize;
    if (s.Variable is NameExpr && this._model.VariableBindings.TryGetValue(s.Variable, out var sym) && sym.Type is UdtType udt) {
      address = this.SlotFor(sym);                    // a whole-record GET/PUT of a UDT buffer
      recordSize = udt.Size;
    } else if (s.Variable is MemberExpr member && !this._model.VariableBindings.ContainsKey(member)
        && this._model.TypeOf(member) is FixedStringType or AsciizType or UdtType) {
      // A record's FIXED-WIDTH field is a record of its own size. A STRING * 3 keeps its characters
      // IN the record rather than on the heap, so this is the address-and-size form above and NOT the
      // handle form: it is the same LEA-and-move the direct emitter performs for every non-string
      // variable, over a member rather than a name.
      //
      // Reading a file header one field at a time is how DRAW_GIF.SUB parses one, and refusing it
      // declined DrawGif_ParseFile. That is worth more than one row: a shared dynamic array whose
      // users are SPLIT across the two paths has its descriptor handed back to the direct emitter
      // whole, so one declining user denied the routed side every array the GIF code touches - eight
      // further procedures, the module body among them.
      var (memberAddress, _) = this.MemberFieldAddress(member);
      address = memberAddress;
      recordSize = this._model.TypeOf(member).Size;
    } else if (this._model.TypeOf(s.Variable) is WideIntType wideRecord) {
      (address, recordSize) = (this.WideRecordAddress(s.Variable), wideRecord.ByteSize);   // the words, low first
    } else {
      var (addr, type) = this.LValue(s.Variable, "GET/PUT");
      if (type is not ScalarType scalar)
        throw new IrLoweringException("GET/PUT of a non-scalar record");
      address = addr;
      recordSize = scalar.Size;
    }
    var fileNo = this.FileNum(s.FileNumber);
    var recNo = s.RecordNumber is { } rn
      ? this.Coerce(this.LowerExpr(rn), this._model.TypeOf(rn), PbType.Long)
      : new IrConstantInt(IrType.I32, int.MinValue);  // the next record; 0 is a position of its own in a BINARY file
    this._b.Call(IrType.Void, this.RuntimeFn(s.IsGet ? "rt_file_get" : "rt_file_put", IrType.Void, IrType.I32, IrType.I32, IrType.Ptr, IrType.I32),
      fileNo, recNo, address, new IrConstantInt(IrType.I32, recordSize));
  }

  private void LowerClose(CloseStmt c) {
    if (this._module is null)
      throw new IrLoweringException("CLOSE requires whole-module lowering");
    if (c.FileNumbers.Count == 0) {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_file_close_all", IrType.Void));
      return;
    }
    foreach (var fn in c.FileNumbers)
      this._b.Call(IrType.Void, this.RuntimeFn("rt_file_close", IrType.Void, IrType.I32), this.FileNum(fn));
  }

  /// <summary>Lowers a file-number expression (unwrapping the #n marker) to an i32.</summary>
  private IrValue FileNum(Expression e) {
    var inner = e is FileNumberExpr f ? f.Number : e;
    return this.Coerce(this.LowerExpr(inner), this._model.TypeOf(inner), PbType.Long);
  }

  /// <summary>Emits a console (rt_*) or file (rt_f*, file number first) I/O runtime call.</summary>
  private IrValue EmitIo(IrValue? file, string op, string suffix, IrType returnType, IrType[] argTypes, params IrValue[] args) {
    var name = file is null ? $"rt_{op}_{suffix}" : $"rt_f{op}_{suffix}";
    var types = file is null ? argTypes : [IrType.I32, .. argTypes];
    var callArgs = file is null ? args : [file, .. args];
    return this._b.Call(returnType, this.RuntimeFn(name, returnType, types), callArgs);
  }

  private static (string Suffix, IrType Type) NumericSuffix(ScalarType s) {
    if (s.IsFloat)
      return s.ByteSize switch { 4 => ("single", IrType.F32), 8 => ("double", IrType.F64), _ => ("ext", IrType.F80) };
    var bits = s.ByteSize * 8;
    // The signedness belongs in the TYPE and not only in the name. IrType.Integer defaults to signed,
    // so rt_print_u8 was declared taking an i8 while runtime/pbc_rt.h declares it taking a uint8_t -
    // and a C prototype that contradicts the header is a conflicting type the C compiler rejects, so
    // every program printing a BYTE, WORD or DWORD emitted a translation unit that would not build.
    // Nothing else reads it: IR type equality deliberately ignores signedness, and the x86-16 bridge
    // keys on the routine NAME.
    return ($"{(s.Signed ? "i" : "u")}{bits}", IrType.Integer(bits, s.Signed));
  }

  /// <summary>Finds or declares an external runtime function by name and signature.</summary>
  private IrFunction RuntimeFn(string name, IrType returnType, params IrType[] paramTypes) {
    if (this._module is null)
      throw new IrLoweringException("runtime calls require whole-module lowering");
    if (this._module.FindFunction(name) is { } existing)
      return existing;
    var args = paramTypes.Select((t, i) => new IrArgument(t, i)).ToList();
    return this._module.AddFunction(new IrFunction(name, returnType, args));   // a declaration (no body)
  }

  /// <summary>Lowers a string-typed expression to a runtime string handle (an opaque pointer).</summary>
  private IrValue LowerStringExpr(Expression expr) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => this.LowerStringExpr(expr));
    if (expr is OutcomePropagationExpr propagation)
      return this.LowerStringExpr(this.LowerOutcomePropagation(propagation));
    this.CheckNullableUnwrap(expr);
    if (this._module is null)
      throw new IrLoweringException("strings require whole-module lowering");
    // A bind-time rewrite is lowered through its DESUGARED form, which is where the meaning is. An
    // interpolated string is the shape that needs it: $"a{n}b" is bound as the concatenation of the
    // pieces, with a numeric hole already wrapped in STR$ and a formatted one in USING$, so there is
    // nothing left here to interpret.
    if (this._model.Desugared.TryGetValue(expr, out var rewritten))
      return this.LowerStringExpr(rewritten);
    switch (expr) {
      case StringLiteralExpr lit: {
        var bytes = System.Text.Encoding.Latin1.GetBytes(lit.Value);
        var global = this._module!.AddStringConstant(bytes);
        return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_const", IrType.Ptr, IrType.Ptr, IrType.I32), global, new IrConstantInt(IrType.I32, bytes.Length));
      }
      // Reading a string VARIABLE yields a copy, not the variable's own handle. PB's runtime works on
      // the rule that every string value in generated code is an owned temporary, and the routines
      // that say "consumes" free what they are given - rt_strcat consumes both operands, rt_str_print
      // consumes what it prints. Handing them the variable's handle destroys the variable: PRINT a$
      // twice printed "hello" and then nothing, and a$ + b$ emptied both. The direct emitter
      // duplicates here for the same reason.
      case NameExpr when this._model.VariableBindings.TryGetValue(expr, out var sym) && sym.Type is StringType or FlexType:
        return this.BorrowString(this._b.Load(IrType.Ptr, this.SlotFor(sym)));
      case NameExpr when this._model.VariableBindings.TryGetValue(expr, out var fsym) && fsym.Type is FixedStringType fixedStr:
        return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_from_fixed", IrType.Ptr, IrType.Ptr, IrType.I32),
          this.SlotFor(fsym), new IrConstantInt(IrType.I32, fixedStr.Length));   // the inline N bytes as a handle
      case NameExpr when this._model.VariableBindings.TryGetValue(expr, out var azs) && azs.Type is AsciizType azRead:
        return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_asciiz_load", IrType.Ptr, IrType.Ptr, IrType.I32),
          this.SlotFor(azs), new IrConstantInt(IrType.I32, azRead.Length));      // the bytes BEFORE the NUL
      // '+' between strings is concatenation too - the original BASIC spelling, and still the
      // common one; '&' (PB 3.5) is the unambiguous form of the same operation
      case BinaryExpr { Op: BinaryOp.Concat or BinaryOp.Add } cat:
        return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_concat", IrType.Ptr, IrType.Ptr, IrType.Ptr),
          this.LowerStringExpr(cat.Left), this.LowerStringExpr(cat.Right));
      case CallOrIndexExpr arrayRead when this._model.VariableBindings.TryGetValue(arrayRead, out var arr) && arr.Type is ArrayType { Element: StringType }:
        return this.BorrowString(this._b.Load(IrType.Ptr, this.ElementAddress(arrayRead).Address));   // an element is storage too
      case MemberExpr fm when !this._model.VariableBindings.ContainsKey(fm) && this.MemberFieldAddress(fm) is { Field.Type: FixedStringType ffs } fa:
        return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_from_fixed", IrType.Ptr, IrType.Ptr, IrType.I32),
          fa.Address, new IrConstantInt(IrType.I32, ffs.Length));   // read a fixed-string record field as a handle
      case IndexExpr { Target: MemberExpr } fixedElement when this._model.TypeOf(fixedElement) is FixedStringType fixedType:
        return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_from_fixed", IrType.Ptr, IrType.Ptr, IrType.I32),
          this.FieldElementAddress(fixedElement, fixedType), new IrConstantInt(IrType.I32, fixedType.Length));
      case MemberExpr am when !this._model.VariableBindings.ContainsKey(am) && this.MemberFieldAddress(am) is { Field.Type: AsciizType afz } aa:
        return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_asciiz_load", IrType.Ptr, IrType.Ptr, IrType.I32),
          aa.Address, new IrConstantInt(IrType.I32, afz.Length));
      case CallOrIndexExpr ci when this._model.IntrinsicBindings.TryGetValue(ci, out var info):
        return this.LowerStringIntrinsic(ci, info.Name);
      // a user FUNCTION whose result is a string - its HIR result already identifies the bound call
      case CallOrIndexExpr uc
        when HirDirectCallBuilder.TryBuild(this._model, uc, uc.Arguments, out var stringCall, out _)
             && stringCall is { IsFunction: true, ReturnType: StringType }:
        return this._procMap is not null && this._procMap.TryGetValue(stringCall.Target, out var callee)
          ? this.EmitCall(callee, stringCall)
          : throw new IrLoweringException($"call to {stringCall.Target.Name} outside the modelled subset");
      case NameExpr bare
        when HirDirectCallBuilder.TryBuild(this._model, bare, [], out var bareStringCall, out _)
             && bareStringCall is { IsFunction: true, ReturnType: StringType }:
        return this._procMap is not null && this._procMap.TryGetValue(bareStringCall.Target, out var bareCallee)
          ? this.EmitCall(bareCallee, bareStringCall)
          : throw new IrLoweringException($"call to {bareStringCall.Target.Name} outside the modelled subset");
      // The same branching ternary the numeric side lowers, over a string HANDLE. It has to be here
      // as well as there because a string is not a value this lowering loads with LowerExpr - the arms
      // are string EXPRESSIONS, and only LowerStringExpr knows how to produce one.
      case IfExpr ternary: {
        var slot = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.Ptr) { Name = "iif.s" });
        var whenTrue = this.NewBlock("iif.s.true");
        var whenFalse = this.NewBlock("iif.s.false");
        var done = this.NewBlock("iif.s.done");
        this._b.CondBr(this.LowerCondition(ternary.Condition), whenTrue, whenFalse);

        this._b.Position(whenTrue);
        this._b.Store(this.LowerStringExpr(ternary.WhenTrue), slot);
        this._b.Br(done);

        this._b.Position(whenFalse);
        this._b.Store(this.LowerStringExpr(ternary.WhenFalse), slot);
        this._b.Br(done);

        this._b.Position(done);
        return this._b.Load(IrType.Ptr, slot);
      }
      // ...and a string intrinsic written WITHOUT parentheses. The binder does not turn a bare name
      // into a call, so DATE$ arrives here as an ordinary name bound to nothing - the same route the
      // numeric nullary intrinsics take into LowerNullaryIntrinsicName, and for the same reason.
      // ERDEV$ reports a DEVICE error, and this runtime has no device-error reporting: the direct
      // emitter answers with a null handle, which is the empty string, and there is nothing else to
      // answer with. Agreeing explicitly is not a stub now that declining means the program does not
      // compile at all.
      case NameExpr device when (device.Name + device.Suffix.KeyText()).Equals("ERDEV$", StringComparison.OrdinalIgnoreCase):
        return new IrNullPtr();
      case NameExpr nullary when NullaryStringIntrinsic(nullary.Name + nullary.Suffix.KeyText()) is { } routine:
        return this._b.Call(IrType.Ptr, this.RuntimeFn(routine, IrType.Ptr));
      // DIR$ without a mask is the find-NEXT half of the pair, which is the same routine with a null
      // mask handle and no attribute. Written with one it is a call and goes through the intrinsic
      // table; written bare it can only be the continuation.
      case NameExpr dirNext when (dirNext.Name + dirNext.Suffix.KeyText()).Equals("DIR$", StringComparison.OrdinalIgnoreCase):
        return this._b.Call(IrType.Ptr, this.RuntimeFn("rt_dir", IrType.Ptr, IrType.Ptr, IrType.I16),
          new IrNullPtr(), new IrConstantInt(IrType.I16, 0));
      default:
        throw new IrLoweringException($"unsupported string expression: {expr.GetType().Name}");
    }
  }

  /// <summary>
  /// The runtime routine a parenthesis-less string intrinsic answers with, or null when the name is
  /// not one. Each reads the MACHINE rather than an argument - the clock, the keyboard buffer, the
  /// PSP's command tail, the current directory - which is why none of them takes one.
  /// </summary>
  private static string? NullaryStringIntrinsic(string name) => name.ToUpperInvariant() switch {
    "DATE$" => "rt_date_str",
    "TIME$" => "rt_time_str",
    "INKEY$" => "rt_inkey",
    "COMMAND$" => "rt_command",
    "CURDIR$" => "rt_curdir",
    _ => null,
  };

  /// <summary>
  /// A copy of a string that lives in STORAGE, so the value handed on is an owned temporary the
  /// consuming runtime routines may free. Everything else in the lowering already produces one: a
  /// literal comes from rt_str_const, a concatenation from rt_str_concat, an intrinsic from its own
  /// allocation. Only a read of a variable or an array element does not, because the handle it finds
  /// belongs to that cell.
  /// </summary>
  private IrValue BorrowString(IrValue stored)
    => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_dup", IrType.Ptr, IrType.Ptr), stored);

  /// <summary>
  /// A BASIC label, plus the one thing arriving at one can be observed to do: a NUMERIC line label
  /// records itself in <c>rt_erl</c>, so a handler reached from anywhere after it can say which line
  /// faulted. Alphabetic labels do not count - that is PB's rule, not an omission - and the write
  /// only happens where error handling is in scope, exactly as the direct emitter gates it.
  /// </summary>
  private void LowerLabel(LabelStmt label) {
    var block = this._labels[label.Name];
    if (!this.Terminated)
      this._b.Br(block);                               // fall through into the label
    this._b.Position(block);
    if (this._errorHandling && label.Name.All(char.IsAsciiDigit) && int.TryParse(label.Name, out var line))
      this._b.Store(new IrConstantInt(IrType.I16, (short)(line & 0xFFFF)), this.RuntimeCell("rt_erl", IrType.I16));
  }

  private void LowerGoto(GotoStmt g) {
    if (!this._labels.TryGetValue(g.Target, out var target))
      throw new IrLoweringException($"GOTO to unknown label {g.Target}");
    this.LeaveRegions(g);
    this._b.Br(target);
  }

  // ---- ON ERROR / RESUME ---------------------------------------------------
  //
  // PB's error handling is a non-local jump the CFG cannot express: ON ERROR GOTO writes a code
  // address into a runtime cell, and a fault ANYWHERE afterwards - including deep inside a runtime
  // routine, where the compiler emitted nothing at all - restores the armed frame and lands on it.
  //
  // Two consequences run through everything below. First, arming has to be inline code rather than a
  // call, because it captures the CURRENT frame (BP and SP); a call would capture its own. It is
  // written here as a call to an rt_ intrinsic the back end expands in place - the IR's way of saying
  // "target-specific sequence", not "transfer control". Second, the function is marked
  // HasErrorHandler, which takes it out of the optimizer entirely: no CFG-based pass can be trusted
  // on a graph that is missing its most important edge.

  // A generator snapshots the caller on EACH MoveNext entry and restores it before suspension.
  // The snapshot is never needed across invocations, so pointer-sized frame slots avoid truncating
  // a caller's addresses on flat targets and reuse the normal TRY frame model.
  private void LowerGeneratorHandlerSave() {
    this._fn.HasErrorHandler = true;
    IrAlloca Slot(string name) =>
      this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.Ptr) { Name = name });
    var slots = (Handler: Slot("gen.onerr"), Bp: Slot("gen.bp"), Sp: Slot("gen.sp"));
    this._generatorHandlerSlots = slots;
    this._b.Store(this._b.Load(IrType.Ptr, this.RuntimeCell("rt_onerr", IrType.Ptr)), slots.Handler);
    this._b.Store(this._b.Load(IrType.Ptr, this.RuntimeCell("rt_onerr_bp", IrType.Ptr)), slots.Bp);
    this._b.Store(this._b.Load(IrType.Ptr, this.RuntimeCell("rt_onerr_sp", IrType.Ptr)), slots.Sp);
  }

  private void LowerGeneratorHandlerRestore() {
    var slots = this._generatorHandlerSlots
      ?? throw new IrLoweringException("generator handler restored without a caller snapshot");
    this._b.Store(this._b.Load(IrType.Ptr, slots.Handler), this.RuntimeCell("rt_onerr", IrType.Ptr));
    this._b.Store(this._b.Load(IrType.Ptr, slots.Bp), this.RuntimeCell("rt_onerr_bp", IrType.Ptr));
    this._b.Store(this._b.Load(IrType.Ptr, slots.Sp), this.RuntimeCell("rt_onerr_sp", IrType.Ptr));
  }

  private void LowerGeneratorHandlerArm(HandlerArmStmt arm) {
    this._fn.HasErrorHandler = true;
    if (!this._labels.TryGetValue(arm.CatchLabel, out var handler))
      throw new IrLoweringException($"generator handler to unknown label {arm.CatchLabel}");
    // rt_onerr_arm clears ERR on normal entry. Re-arming an enclosing dispatcher after a fault
    // must not erase the error before the CATCH can inspect it.
    var errorCell = this.RuntimeCell("rt_err", IrType.I16);
    var error = arm.PreserveError ? this._b.Load(IrType.I16, errorCell) : null;
    var armed = this._b.Call(IrType.Void, this.RuntimeFn("rt_onerr_arm", IrType.Void, IrType.Ptr),
      new IrBlockAddress(handler));
    if (error is not null)
      this._b.Store(error, errorCell);

    // As with ordinary TRY, retain the otherwise implicit exceptional CFG edge.
    var next = this.NewBlock("gen.handler.next");
    this._armedLandings.Add(new(armed, handler, this._b.CondBr(new IrConstantInt(IrType.I1, 0), handler, next)));
    this._b.Position(next);
  }

  private void LowerOnError(OnErrorStmt oe) {
    this._fn.HasErrorHandler = true;
    if (oe.ResumeNext) {
      // inline mode: the runtime's own RESUME NEXT stub becomes the handler, so a faulting statement
      // is skipped and the next one runs. Every statement has already published where it starts and
      // where it ends - ContainsResume saw this coming before the first one was lowered
      this._b.Call(IrType.Void, this.RuntimeFn("rt_onerr_resume_next", IrType.Void));
      this.KeepFaultingFrame();
      return;
    }
    if (oe.Target is null or "0") {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_onerr_disarm", IrType.Void));
      return;
    }
    if (!this._labels.TryGetValue(oe.Target, out var handler))
      throw new IrLoweringException($"ON ERROR GOTO unknown label {oe.Target}");
    var armed = this._b.Call(IrType.Void, this.RuntimeFn("rt_onerr_arm", IrType.Void, IrType.Ptr), new IrBlockAddress(handler));
    this.KeepFaultingFrame();

    // Like TRY, expose the non-local landing to the verifier without actually branching to it.
    // Otherwise a handler reached only by a fault has no dominator tree, and its own values cannot
    // flow into successor blocks (for example an EMS page remap). The actual fault edge remains
    // implicit, so HasErrorHandler must still keep CFG-based optimization disabled.
    var next = this.NewBlock("onerr.next");
    this._armedLandings.Add(new(armed, handler, this._b.CondBr(new IrConstantInt(IrType.I1, 0), handler, next)));
    this._b.Position(next);
  }

  /// <summary>
  /// <c>TRY … CATCH … FINALLY … END TRY</c>, which is <c>ON ERROR</c> with a scope.
  ///
  /// <para>
  /// The arming is the same <c>rt_onerr_arm</c> every handler uses, so a fault inside the body is
  /// delivered exactly as one inside an <c>ON ERROR</c> region: the runtime restores <c>BP</c> and
  /// <c>SP</c> to the armed frame and jumps to the block whose address was armed.
  /// </para>
  /// <para>
  /// The previous handler is saved to FRAME SLOTS rather than to the stack. The direct emitter pushes
  /// the triple and pops it, which works because the arming records an <c>SP</c> below the pushes -
  /// but a value in a register would not survive the non-local jump, and a slot does: <c>BP</c> is
  /// restored before the handler runs, so the frame is addressable again the moment it is entered.
  /// Nested TRYs each allocate their own three, which is what makes them nest.
  /// </para>
  /// <para>
  /// Without a CATCH both edges carry a PENDING ERROR CODE through the FINALLY - nought from the
  /// normal one, <c>ERR</c> from the faulting one - and re-raise it afterwards if it is not nought.
  /// That is what makes <c>TRY … FINALLY</c> run its cleanup and still fault: swallowing the error
  /// would be a different statement.
  /// </para>
  /// <para>
  /// The triple is a code address and two stack addresses, so its cells and slots are pointers: a
  /// near word on DOS, and whatever an address is on a flat target, whose back end maps the three
  /// cells onto its own handler state.
  /// </para>
  /// </summary>
  private void LowerArena(ArenaStmt arena) {
    var mark = this._entry.InsertAt(this._entryAllocaCount++,
      new IrAlloca(IrType.I16) { Name = "arena.mark" });
    this._b.Store(this._b.Call(IrType.I16, this.RuntimeFn("rt_arena_mark", IrType.I16)), mark);
    this.LowerTry(new TryStmt(arena.Position, arena.Body, null, null), () =>
      this._b.Call(IrType.Void, this.RuntimeFn("rt_arena_reset", IrType.Void, IrType.I16),
        this._b.Load(IrType.I16, mark)));
  }

  private void LowerTry(TryStmt stmt, Action? regionCleanup = null) {
    this._fn.HasErrorHandler = true;
    var onerr = this.RuntimeCell("rt_onerr", IrType.Ptr);
    var onerrBp = this.RuntimeCell("rt_onerr_bp", IrType.Ptr);
    var onerrSp = this.RuntimeCell("rt_onerr_sp", IrType.Ptr);
    IrAlloca Slot(string name, IrType type) =>
      this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(type) { Name = name });
    var savedHandler = Slot("try.onerr", IrType.Ptr);
    var savedBp = Slot("try.bp", IrType.Ptr);
    var savedSp = Slot("try.sp", IrType.Ptr);
    var pending = stmt.Catch is null ? Slot("try.err", IrType.I16) : null;   // only TRY/FINALLY carries one

    void Restore() {
      this._b.Store(this._b.Load(IrType.Ptr, savedHandler), onerr);
      this._b.Store(this._b.Load(IrType.Ptr, savedBp), onerrBp);
      this._b.Store(this._b.Load(IrType.Ptr, savedSp), onerrSp);
    }

    var entry = (IrInstruction)this._b.Load(IrType.Ptr, onerr);
    this._b.Store((IrValue)entry, savedHandler);
    this._b.Store(this._b.Load(IrType.Ptr, onerrBp), savedBp);
    this._b.Store(this._b.Load(IrType.Ptr, onerrSp), savedSp);

    var dispatch = this.NewBlock("try.dispatch");
    var body = this.NewBlock("try.body");
    var cleanup = this.NewBlock("try.cleanup");
    var end = this.NewBlock("try.end");
    this._b.Call(IrType.Void, this.RuntimeFn("rt_onerr_arm", IrType.Void, IrType.Ptr),
      new IrBlockAddress(dispatch));

    // rt_raise can enter 'dispatch' by restoring BP/SP and jumping through the armed block address.
    // That edge is real program control flow but cannot be represented by an ordinary branch at run
    // time. Keep an explicit never-taken CFG edge so verifier/dominator analyses see the handler as
    // dominated by the arming/saved-frame state. HasErrorHandler functions are deliberately excluded
    // from CFG simplification, so this structural edge survives until instruction selection.
    this._b.CondBr(new IrConstantInt(IrType.I1, 0), dispatch, body);
    this._b.Position(body);
    var handovers = this._arrayHandovers.Count;

    // every way out takes this edge, a jump that leaves the block too (IrLowering.ProtectedRegions)
    var leave = new LeaveSwitch();
    var region = new ProtectedRegion(new(stmt.Body), () => {
      Restore();
      if (pending is not null)
        this._b.Store(new IrConstantInt(IrType.I16, 0), pending);
      this._b.Br(cleanup);
    }, leave);
    this.LowerRegion(stmt.Body, region);
    if (!this.Terminated)
      region.EnterCleanup();

    // the caught edge: rt_raise arrives here with the frame restored and ERR set
    this._b.Position(dispatch);
    Restore();
    this.RecoverArrays(handovers);
    if (stmt.Catch is { } caught) {
      this.LowerRegion(caught, new(new(caught), () => this._b.Br(cleanup), leave));
      if (!this.Terminated)
        this._b.Br(cleanup);
    } else {
      this._b.Store(this._b.Load(IrType.I16, this.RuntimeCell("rt_err", IrType.I16)), pending!);
      this._b.Br(cleanup);
    }

    this._b.Position(cleanup);
    regionCleanup?.Invoke();
    if (stmt.Finally is { } cleanupBody)
      this.LowerStatements(cleanupBody);
    this.DispatchLeaving(leave, entry);
    if (this.Terminated) {
      this._b.Position(end);
      return;
    }
    if (pending is null) {
      this._b.Br(end);
      this._b.Position(end);
      return;
    }
    // TRY ... FINALLY with no CATCH: the cleanup has run, and the error it was hiding is raised now
    var reraise = this.NewBlock("try.reraise");
    var code = this._b.Load(IrType.I16, pending);
    this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, code, new IrConstantInt(IrType.I16, 0)), reraise, end);
    this._b.Position(reraise);
    // the marks are those of the last statement that ran, in here or where the error left; it is the TRY that fails
    if (this._framePublished && this._statement is var (start, after))
      this.MarkStatement(start, after);
    this.Raise(this._b.ZExt(code, IrType.I32));
    this._b.Position(end);
  }

  private void LowerResume(ResumeStmt rs) {
    this._fn.HasErrorHandler = true;
    switch (rs.Kind) {
      case ResumeKind.Label when rs.Target is { } target:
        if (!this._labels.TryGetValue(target, out var block))
          throw new IrLoweringException($"RESUME to unknown label {target}");
        this._b.Call(IrType.Void, this.RuntimeFn("rt_err_clear", IrType.Void));
        this.GiveUpFramesBelow();
        this._b.Br(block);
        return;
      // RESUME and RESUME NEXT go back to a statement the FAULT chose, not one this code names, so
      // the destination is only known at run time. It is a jump through a runtime cell, which the
      // runtime routine performs itself - hence a call that never returns rather than a terminator
      // with an unknown target
      default:
        this._b.Call(IrType.Void, this.RuntimeFn(
          rs.Kind == ResumeKind.SameStatement ? "rt_resume_same" : "rt_resume_next", IrType.Void));
        this._b.Unreachable();
        return;
    }
  }

  // ---- EXIT FAR ------------------------------------------------------------
  //
  // Not a far RETURN, whatever the keyword suggests: nothing is popped and nothing returns. PB's
  // EXIT FAR is a non-local jump of exactly the shape ON ERROR uses above. <c>EXIT FAR AT label</c>
  // records an unwind point - where to land, and the frame to land in - and a bare <c>EXIT FAR</c>
  // afterwards, at any call depth, restores that frame and jumps there, abandoning every procedure
  // frame and GOSUB in between. The direct emitter spells it in six instructions over three cells
  // (CodeGenerator.Vendor.EmitExitFar) and this is those cells, named the same way.
  //
  // So it takes the ON ERROR treatment for the same two reasons. Arming has to be INLINE code rather
  // than a call, because it captures the CURRENT SP and BP and a call would capture its own - hence
  // an rt_ intrinsic the back end expands in place. And the function that arms is marked
  // HasErrorHandler, because the block it names is entered by an edge the CFG does not have: no
  // CFG-based pass may reason about it, and in particular nothing may promote a variable to a
  // register that the landing would find holding somebody else's value.

  private void LowerExitFar(ExitFarStmt ef) {
    // the bare form jumps through the armed cell, which the runtime does itself: a call that does
    // not come back, like RESUME's
    if (ef.AtLabel is not { } label) {
      this.UnwindTo("rt_efar_sp");
      this._b.Call(IrType.Void, this.RuntimeFn("rt_efar_go", IrType.Void));
      this._b.Unreachable();
      return;
    }
    // AT names a label of the procedure the statement is written in - the only labels this lowering
    // has blocks for. One naming a label elsewhere declines rather than being given a block address
    // out of the wrong function.
    if (!this._labels.TryGetValue(label, out var target))
      throw new IrLoweringException($"EXIT FAR AT unknown label {label}");
    this._fn.HasErrorHandler = true;
    this._armedLandings.Add(new(
      this._b.Call(IrType.Void, this.RuntimeFn("rt_efar_arm", IrType.Void, IrType.Ptr), new IrBlockAddress(target)), target, null));
  }

  private void LowerErrorStatement(ErrorStmt err)
    => this._b.Call(IrType.Void, this.RuntimeFn("rt_error", IrType.Void, IrType.I32),
         this.Coerce(this.LowerExpr(err.Code), this._model.TypeOf(err.Code), PbType.Long));

  /// <summary>
  /// True once the body has used RESUME or RESUME NEXT, which resume at a statement boundary chosen
  /// by the fault. Each statement then has to publish its own start and successor addresses, exactly
  /// as the direct emitter's <c>_trackResume</c> does.
  /// </summary>
  private bool _resumeTracking;

  /// <summary>
  /// True when error handling is in scope, which is what ERL bookkeeping is gated on: a numeric line
  /// label then records itself, so a handler can ask which line faulted. The direct emitter's
  /// <c>_trackResume</c> is the same flag under a name that outgrew it.
  /// </summary>
  private bool _errorHandling;

  private void LowerGosub(GosubStmt g) {
    if (this._gosubSp is null)
      throw new IrLoweringException("GOSUB without return-stack setup");
    if (!this._labels.TryGetValue(g.Target, out var target))
      throw new IrLoweringException($"GOSUB to unknown label {g.Target}");
    var id = ++this._gosubSeq;
    var sp = this._b.Load(IrType.I32, this._gosubSp);
    this._b.Store(new IrConstantInt(IrType.I32, id), this._b.Gep(this._gosubStack!, sp, IrType.I32));  // push the return id
    this._b.Store(this._b.Add(sp, new IrConstantInt(IrType.I32, 1)), this._gosubSp);
    this._b.Br(target);
    var cont = this.NewBlock("gosub.cont");            // RETURN dispatches back here
    this._gosubConts.Add((id, cont));
    this._b.Position(cont);
  }

  /// <summary>
  /// The near offset a <c>GOTO DWORD</c> / <c>GOSUB DWORD</c> jumps to: the low half of the PB code
  /// pointer, read back as an address. The high half is the segment, and the image is one segment -
  /// which is the same reason the direct emitter can push a NEAR continuation in front of its far
  /// jump and let the target's plain RETURN come back through it.
  /// </summary>
  private IrValue CodeAddress(Expression pointer) {
    var dword = this.Coerce(this.LowerExpr(pointer), this._model.TypeOf(pointer), PbType.Dword);
    return this._b.Cast(IrCastOp.IntToPtr, this._b.Trunc(dword, IrType.U16), IrType.Ptr);
  }

  /// <summary>
  /// Every block a computed jump in this function could land on: its labels.
  ///
  /// <para>
  /// A superset of the truth, and deliberately so. The list does not steer the branch - the selector
  /// jumps through the address register whatever is listed - it is what keeps the CFG from claiming
  /// those blocks are unreachable, which is what reachability, liveness and phi placement all read.
  /// Listing every label cannot miss one, and missing one is the only error that matters.
  /// </para>
  /// <para>
  /// A function with NO labels used to decline here, on the reasoning that a computed jump had nowhere
  /// to go. It has somewhere to go; it just is not in this function. <c>CODEPTR32</c> of a PROCEDURE
  /// is the case the fixture uses and the reasoning missed, and an address arriving in a DWORD at run
  /// time need not name anything in this function either. What the empty list says is exactly that: no
  /// block HERE is a successor.
  /// </para>
  /// <para>
  /// It is sound precisely because the function has no labels. The danger an empty list would pose -
  /// a label block the jump can reach being marked unreachable and deleted - needs a label block to
  /// exist, and in this case there are none. Where labels do exist they are all still listed.
  /// </para>
  /// </summary>
  private IReadOnlyList<IrBasicBlock> ComputedJumpTargets() => [.. this._labels.Values];

  private void LowerGotoPtr(GotoPtrStmt g)
    => this._b.IndirectBr(this.CodeAddress(g.Pointer), this.ComputedJumpTargets());

  /// <summary>
  /// <c>GOSUB DWORD</c> is the ordinary GOSUB with its destination computed: the same return id is
  /// pushed onto the same shadow stack, so the <c>RETURN</c> at the far end dispatches back here
  /// through the very switch a named GOSUB uses. Only the branch differs.
  /// </summary>
  private void LowerGosubPtr(GosubPtrStmt g) {
    if (this._gosubSp is null)
      throw new IrLoweringException("GOSUB DWORD without return-stack setup");
    var targets = this.ComputedJumpTargets();
    var address = this.CodeAddress(g.Pointer);
    var id = ++this._gosubSeq;
    var sp = this._b.Load(IrType.I32, this._gosubSp);
    this._b.Store(new IrConstantInt(IrType.I32, id), this._b.Gep(this._gosubStack!, sp, IrType.I32));
    this._b.Store(this._b.Add(sp, new IrConstantInt(IrType.I32, 1)), this._gosubSp);
    this._b.IndirectBr(address, targets);
    var cont = this.NewBlock("gosub.cont");
    this._gosubConts.Add((id, cont));
    this._b.Position(cont);
  }

  private void LowerReturn(ReturnStmt r) {
    if (this._gosubSp is null)
      throw new IrLoweringException("RETURN without a matching GOSUB");
    if (r.Target is { } label) {                       // RETURN <label>: pop the id, jump to the explicit label
      if (!this._labels.TryGetValue(label, out var target))
        throw new IrLoweringException($"RETURN to unknown label {label}");
      var sp = this._b.Load(IrType.I32, this._gosubSp);
      this.CheckCrossProcedureEventReturn(sp, target);
      this.ReleaseEventTrap(sp);
      this._b.Store(this._b.Sub(sp, new IrConstantInt(IrType.I32, 1)), this._gosubSp);
      this.LeaveRegions(r);
      this._b.Br(target);
      return;
    }
    this.LeaveRegions(r);
    this._b.Br(this.EnsureGosubDispatch());            // plain RETURN: dispatch back to the caller's continuation
  }

  private void LowerOnGoto(OnGotoStmt o) {
    if (this._model.TypeOf(o.Selector) is not ScalarType { IsFloat: false })
      throw new IrLoweringException("ON GOTO with a non-integer selector");
    // The direct emitter always coerces ON GOTO/GOSUB to INTEGER before dispatch. That truncation is
    // observable: 65537& selects arm 1, not the default. Put the historical word rule in the
    // target-independent IR instead of making every back end rediscover it.
    var selector = this.Coerce(this.LowerExpr(o.Selector), this._model.TypeOf(o.Selector), PbType.Integer);
    // Out of range - 0, or past the last label - falls through to the next statement, which is also
    // where a GOSUB variant's RETURN comes back to. One block therefore serves both, and the switch's
    // default arm is what PB's fall-through IS.
    var fallthrough = this.NewBlock("on.next");
    if (o.IsGosub && this._gosubSp is null)
      throw new IrLoweringException("ON ... GOSUB without return-stack setup");
    // Every arm of a GOSUB variant returns to the SAME place, so they share one continuation and
    // therefore one return id.
    var id = o.IsGosub ? ++this._gosubSeq : 0;
    var sw = this._b.Switch(selector, fallthrough);
    for (var k = 0; k < o.Targets.Count; ++k) {
      if (!this._labels.TryGetValue(o.Targets[k], out var target))
        throw new IrLoweringException($"ON {(o.IsGosub ? "GOSUB" : "GOTO")} to unknown label {o.Targets[k]}");
      sw.AddCase(k + 1, o.IsGosub ? this.GosubArm(o.Targets[k], target, id) : this.LeavingArm(o, k, target));  // selector is 1-based
    }
    if (o.IsGosub)
      this._gosubConts.Add((id, fallthrough));
    this._b.Position(fallthrough);
  }

  /// <summary>One arm of an <c>ON n GOTO</c>: the label itself, or a block that leaves the protected regions in front of it.</summary>
  private IrBasicBlock LeavingArm(OnGotoStmt o, int index, IrBasicBlock target) {
    bool Leaves(BlockExits exits) => exits.LeavesTo(o.Targets[index]);
    if (!this._regions.TryPeek(out var region) || !Leaves(region.Exits))
      return target;
    var here = this._b.Block;
    var arm = this.NewBlock("on.leave");
    this._b.Position(arm);
    this.LeaveRegions(Leaves);
    this._b.Br(target);
    this._b.Position(here!);
    return arm;
  }

  /// <summary>
  /// One arm of an <c>ON n GOSUB</c>: the push half of an ordinary <see cref="LowerGosub"/>, in a
  /// block of its own so the dispatch reaches it by the very switch <c>ON n GOTO</c> uses.
  ///
  /// <para>
  /// The id is pushed IN the arm rather than once in front of the switch, and that is the whole reason
  /// the arms exist. The default arm is a fall-through that never returns, so a push in front of the
  /// dispatch would leave an id on the shadow stack whenever the selector is out of range - and the
  /// next <c>RETURN</c> anywhere in the procedure would then dispatch back to this statement instead
  /// of to its own caller.
  /// </para>
  /// </summary>
  private IrBasicBlock GosubArm(string name, IrBasicBlock target, int id) {
    var saved = this._b.Block!;
    var arm = this.NewBlock($"on.gosub.{name}.");       // numbered: one label may be an arm of two dispatches
    this._b.Position(arm);
    var sp = this._b.Load(IrType.I32, this._gosubSp!);
    this._b.Store(new IrConstantInt(IrType.I32, id), this._b.Gep(this._gosubStack!, sp, IrType.I32));
    this._b.Store(this._b.Add(sp, new IrConstantInt(IrType.I32, 1)), this._gosubSp!);
    this._b.Br(target);
    this._b.Position(saved);
    return arm;
  }

  // ---- DATA / READ / RESTORE ----------------------------------------------

  /// <summary>Packs every program-wide DATA item into one length-prefixed blob (computed once).</summary>
  private DataLayout GetDataLayout() {
    if (this._dataLayout is { } cached)
      return cached;
    var blob = new List<byte>();
    var labels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    GatherData(this._model.MainBody, blob, labels);
    var layout = new DataLayout(blob.ToArray(), labels);
    this._dataLayout = layout;
    return layout;
  }

  private static void GatherData(IReadOnlyList<Statement> statements, List<byte> blob, Dictionary<string, int> labels) {
    // the walk is Runtime.DataPool's, shared with the direct emitter - see the type's own note for
    // why one reading of it is the point rather than a tidiness
    foreach (var (label, item) in Runtime.DataPool.Walk(statements)) {
      if (label is not null) {
        labels[label] = blob.Count;                    // RESTORE <label> rewinds to the first DATA item at/after the label
        continue;
      }
      var bytes = System.Text.Encoding.Latin1.GetBytes(item!);
      if (bytes.Length > 0xFFFF)
        throw new IrLoweringException("DATA item exceeds 64KB");
      blob.Add((byte)(bytes.Length & 0xFF));
      blob.Add((byte)((bytes.Length >> 8) & 0xFF));
      blob.AddRange(bytes);
    }
  }

  /// <summary>The shared DATA blob and read cursor, created on the module on first use.</summary>
  private (IrGlobalVariable Blob, IrGlobalVariable Cursor) DataGlobals() {
    if (this._module is null)
      throw new IrLoweringException("DATA/READ requires whole-module lowering");
    var blob = this._module.FindGlobal(".data")
      ?? this._module.AddGlobal(new IrGlobalVariable(".data", IrType.I8) { Bytes = this.GetDataLayout().Blob, IsZeroInitialized = false });
    var cursor = this._module.FindGlobal(".data_cursor")
      ?? this._module.AddGlobal(new IrGlobalVariable(".data_cursor", IrType.I32) { IsZeroInitialized = true });
    return (blob, cursor);
  }

  private void LowerRead(ReadStmt r) {
    foreach (var target in r.Targets)
      this.LowerReadInto(target);
  }

  private void LowerReadInto(Expression target) {
    var (blob, cursor) = this.DataGlobals();
    var off = this._b.Load(IrType.I32, cursor);
    // READ past the last DATA item is PB error 4, and it has to be raised BEFORE the length prefix is
    // read: the cursor is then standing on whatever follows the blob, so an unchecked read takes two
    // bytes of the next global as an item length and hands the target a value out of nowhere. The
    // direct emitter's rt_readdata compares rt_dataptr against rt_dataend for exactly this; the blob's
    // extent is a compile-time constant here, so the comparison is against its length.
    this.RaiseWhen(this._b.Cmp(IrCmpPred.Uge, off, new IrConstantInt(IrType.I32, this.GetDataLayout().Blob.Length)),
      4, "outofdata");
    var len = this._b.ZExt(this._b.Load(IrType.I16, this._b.Gep(blob, off)), IrType.I32);       // 2-byte length prefix
    var dataPtr = this._b.Gep(blob, this._b.Add(off, new IrConstantInt(IrType.I32, 2)));
    // rt_str_from_fixed rather than rt_str_const, and the difference is where the bytes ARE: a
    // constant names a whole pooled literal, while a DATA item is n bytes at an OFFSET into the pool.
    // Both make a handle from n bytes and both are rt_make in the C runtime and rt_strmem on DOS, but
    // rt_str_const's argument is a global's own address, and this one's is an address computed from it.
    var handle = this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_from_fixed", IrType.Ptr, IrType.Ptr, IrType.I32), dataPtr, len);
    this._b.Store(this._b.Add(this._b.Add(off, new IrConstantInt(IrType.I32, 2)), len), cursor); // advance past length + bytes

    this._model.VariableBindings.TryGetValue(target, out var sym);
    var elementType = sym?.Type is ArrayType at ? at.Element : sym?.Type ?? this._model.TypeOf(target);
    if (elementType is StringType) {
      var address = target is CallOrIndexExpr ce ? this.ElementAddress(ce).Address : this.SlotFor(sym!);
      this.ReplaceString(handle, address);             // a string item is stored as its handle
      return;
    }
    // A FIXED-length string is a buffer rather than a handle cell, so the item is padded or truncated
    // into its bytes - the same store INPUT makes into the same kind of target, and the same one an
    // ordinary assignment makes. Without it a `READ s` into `DIM s AS STRING * 5` fell through to the
    // numeric path below, where the buffer is not an lvalue it can name, and the whole module went
    // with it.
    if (elementType is FixedStringType fixedString && sym is not null) {
      var address = target is CallOrIndexExpr fixedElement ? this.ElementAddress(fixedElement).Address : this.SlotFor(sym);
      this._b.Call(IrType.Void, this.RuntimeFn("rt_str_to_fixed", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
        address, new IrConstantInt(IrType.I32, fixedString.Length), handle);
      return;
    }
    // a wide item is parsed digit by digit, exactly (IrLowering.WideStatements)
    if (elementType is WideIntType wideElement) {
      this.WideFromText(handle, target, wideElement);
      return;
    }
    if (this.ReadsQuadExactly(elementType)) {
      var (quadAddress, quadType) = this.LValue(target, "READ");
      this._b.Store(this.Coerce(this.QuadFromText(handle, (ScalarType)elementType), elementType, quadType), quadAddress);
      return;
    }
    var value = this._b.Call(IrType.F64, this.RuntimeFn("rt_str_val", IrType.F64, IrType.Ptr), handle);  // parse a numeric item
    var (addr, type) = this.LValue(target, "READ");
    this._b.Store(this.Coerce(value, PbType.Double, type), addr);
  }

  private void LowerRestore(RestoreStmt r) {
    var (_, cursor) = this.DataGlobals();
    var offset = 0;
    if (r.Target is { } label && !this.GetDataLayout().LabelOffsets.TryGetValue(label, out offset))
      throw new IrLoweringException($"RESTORE to unknown DATA label {label}");
    this._b.Store(new IrConstantInt(IrType.I32, offset), cursor);
  }

  /// <summary>
  /// <c>END [n]</c> terminates the whole PROGRAM, wherever it is written and whatever is on the stack.
  ///
  /// <para>
  /// In main with no exit code that is simply a return, because main's own epilogue is the exit - it
  /// ends in <c>MOV AL, 0</c> and a jump to <c>rt_exit</c>. Every other case needs to reach that
  /// routine directly, which is what the direct emitter does from anywhere: it loads the code and
  /// jumps. A CALL rather than a jump costs a return address that is never popped, on a stack the
  /// next instruction abandons.
  /// </para>
  /// <para>
  /// Two things were wrong before, and they were the same thing. <c>END</c> inside a PROCEDURE
  /// declined - "a program-exit primitive the IR does not model yet" - and <c>END n</c> anywhere threw
  /// its exit code away, because this read neither the argument nor anything but <c>_isMain</c>. The
  /// second was the quieter of the two: <c>END 3</c> routed exits 0 where the direct emitter exits 3,
  /// on the DEFAULT path, and no gate sees it - the differential harness compares RESULT.TXT, and a
  /// program's exit code is not in it.
  /// </para>
  /// </summary>
  private void LowerEnd(Expression? exitCode) {
    if (this._isMain && !this._isModuleEventDispatcher && exitCode is null) {
      this.ReturnFromFunction();
      return;
    }
    // rt_exit reads AL, so the code travels in the word register that contains it
    var code = exitCode is null
      ? new IrConstantInt(IrType.I16, 0)
      : this.Coerce(this.LowerExpr(exitCode), this._model.TypeOf(exitCode), PbType.Integer);
    this._b.Call(IrType.Void, this.RuntimeFn("rt_end", IrType.Void, IrType.I16), code);
    this._b.Unreachable();
  }

  /// <summary>
  /// The element count a dynamic array's descriptor currently describes - the product of its per-
  /// dimension extents, which <c>REDIM</c> fills in and every read of the array uses. Zero for an
  /// array that has never been allocated, since the cells start zeroed.
  /// </summary>
  private IrValue DynElementCount(DynArr descriptor, int rank) {
    IrValue count = this._b.Load(IrType.I32, descriptor.Size[0]);
    for (var k = 1; k < rank; ++k)
      count = this._b.Mul(count, this._b.Load(IrType.I32, descriptor.Size[k]));
    return count;
  }

  /// <summary>
  /// An element count as a BYTE count, which is the unit every allocation entry in the family takes.
  ///
  /// <para>
  /// Bytes rather than (count, elementSize) because the element size is a COMPILE-TIME property of the
  /// source type and the DOS runtime's allocator has always taken a 32-bit byte count in <c>DX:AX</c> -
  /// so passing the pair meant asking a register-mapping table to multiply, which it cannot do. Doing
  /// the multiply here gives both back ends one shape, and it folds to a literal whenever the bounds
  /// are constant.
  /// </para>
  /// <para>
  /// The product is formed at 32 bits ON PURPOSE. A count that fits a word and an element size that
  /// fits a word can still need seventeen: <c>DIM x(1 TO 5000) AS LONG</c> is 20000 bytes and
  /// <c>DIM x(1 TO 20000) AS LONG</c> is 80000, which does not fit one. A 16-bit multiply would wrap
  /// 80000 to 14464 and allocate a quarter of the array with nothing to say so; at 32 bits the high
  /// half reaches the runtime, which refuses it as Error 7 exactly as the direct emitter does.
  /// </para>
  /// <para>
  /// The pointer entries stay COUNT-based for the opposite reason: a target pointer's size is a
  /// property of the target, not of the program, so only the runtime can know it. That is the whole
  /// difference between <c>rt_arr_alloc</c> and <c>rt_arr_alloc_ptr</c>.
  /// </para>
  /// </summary>
  private IrValue ArrayBytes(IrValue count, ArrayType arr)
    => this._b.Mul(count, new IrConstantInt(IrType.I32, Math.Max(arr.Element.Size, 1)));

  private void LowerRedim(HirArrayResize operation) {
    var symbol = operation.Target;
    var arr = operation.Type;
    var dims = operation.Bounds
      .Select(bound => (bound.Lower, bound.Upper))
      .ToArray();

    // an ABSOLUTE array is a view of memory the program does not own; re-DIMing one would allocate
    // a heap block and quietly stop it being that view
    if (operation.ArrayClass == ArrayClass.Absolute)
      throw new IrLoweringException($"REDIM of the ABSOLUTE array {symbol.Name}");

    // Memory-model arrays retain their own allocator and addressing scheme during a resize.
    if (this.IsPaged(operation.ArrayClass)) {
      if (operation.Preserve)
        this.LowerPagedPreserve(symbol, arr, dims);
      else
        this.LowerPagedAllocation(symbol, arr, dims);
      return;
    }

    this.AllocateDynamicArray(symbol, arr, dims, operation.Preserve, replaces: true);
  }

  /// <summary>
  /// Records a dynamic array's bounds in its descriptor and gives it a block off the far array heap.
  ///
  /// <para>
  /// Shared by <c>REDIM</c> and by the <c>DIM</c> of an array that turned out to be dynamic, because
  /// on this target they are the same operation - the direct emitter's <c>EmitDim</c> and its
  /// <c>REDIM</c> without <c>PRESERVE</c> both reach <c>EmitClassedAllocation</c>. A DIM that did not
  /// allocate is not a missing optimization: the descriptor's data cell then still reads null, and
  /// <c>a(1) = 7</c> stores through it.
  /// </para>
  /// </summary>
  private void AllocateDynamicArray(VariableSymbol symbol, ArrayType arr,
      IReadOnlyList<(Expression? Lower, Expression Upper)> dims, bool preserve, bool replaces) {
    var descriptor = this.MutableDynDescriptor(symbol, arr.Rank, "REDIM");
    var isString = arr.Element is StringType;
    var releases = isString && replaces && symbol.ArrayClass != ArrayClass.Arena;   // a DIM finds no strings
    var bounds = this.LowerBounds(dims);
    if (symbol.ArrayClass != ArrayClass.Arena)
      this.RaiseWhenReversed(bounds, preserve ? null
        : replaces ? () => this.EraseDescriptor(symbol, arr, descriptor)
        : () => this._b.Store(new IrConstantInt(IrType.I32, 0), descriptor.Size[0]));
    // REDIM PRESERVE carries the old contents over, so all OLD descriptor values that are needed
    // after the rewrite are captured before the first new bound is stored.
    var frees = !preserve && descriptor.Segment is null && !this.IsFlat && GivesBlockBack(symbol);
    var oldCount = preserve || releases || frees ? this.DynElementCount(descriptor, arr.Rank) : null;
    var old = (preserve || frees) && descriptor.Segment is null ? this._b.Load(IrType.FarPtr, descriptor.Data) : null;

    // A far-heap pointer value is its OFFSET tagged with address space; offset zero is a valid first
    // allocation, so `old != null` cannot tell an allocated array from a never-allocated one. The
    // descriptor's size cells are zero before allocation and every valid allocated dimension has a
    // positive extent, making the already-captured element count the shape witness.
    void RaisePreserveShapeWhen(IrValue mismatch) {
      var check = this.NewBlock("redim.preserve.shape.allocated");
      var next = this.NewBlock("redim.preserve.shape.next");
      this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, oldCount!, new IrConstantInt(IrType.I32, 0)), check, next);
      this._b.Position(check);
      this.RaiseWhen(mismatch, 9, "redim.preserve.shape");
      this._b.Br(next);
      this._b.Position(next);
    }

    // Every check comes before the first new bound is stored: an error leaves the array as it was.
    var sizes = new IrValue[bounds.Count];
    for (var k = 0; k < bounds.Count; ++k) {
      var (lo, hi) = bounds[k];
      if (preserve) {
        // PowerBASIC permits no lower-bound change under PRESERVE. RaisePreserveShapeWhen guards the
        // comparison with oldCount: a zero count means there is no old shape and this is a fresh REDIM.
        var oldLo = this._b.Load(IrType.I32, descriptor.Lo[k]);
        RaisePreserveShapeWhen(this._b.Cmp(IrCmpPred.Ne, lo, oldLo));
      }
      if (symbol.ArrayClass == ArrayClass.Arena) {
        var min = new IrConstantInt(IrType.I32, short.MinValue);
        var max = new IrConstantInt(IrType.I32, short.MaxValue);
        this.RaiseWhen(this._b.Or(this._b.Cmp(IrCmpPred.Slt, lo, min),
          this._b.Or(this._b.Cmp(IrCmpPred.Sgt, hi, max), this._b.Cmp(IrCmpPred.Slt, hi, lo))),
          9, "arena.bounds");
      }
      var size = this._b.Add(this._b.Sub(hi, lo), new IrConstantInt(IrType.I32, 1));
      sizes[k] = size;
      if (preserve && k < dims.Count - 1) {
        // With the lower bound already proven identical, an identical extent is exactly an identical
        // upper bound. Only the final dimension is allowed to differ.
        var oldSize = this._b.Load(IrType.I32, descriptor.Size[k]);
        RaisePreserveShapeWhen(this._b.Cmp(IrCmpPred.Ne, size, oldSize));
      }
    }

    IrValue? count = null;
    foreach (var size in sizes)
      count = count is null ? size : this._b.Mul(count, size);
    // The new bounds go in once the new block is there. Until then the descriptor is what an error 7 or
    // 9 leaves behind: the old array for PRESERVE, an array without elements otherwise.
    void StoreBounds() {
      for (var k = 0; k < bounds.Count; ++k) {
        this._b.Store(bounds[k].Lower, descriptor.Lo[k]);
        this._b.Store(sizes[k], descriptor.Size[k]);
      }
    }
    if (replaces && !preserve)
      this.MarkLive(symbol, false);

    // The strings the new shape has no room for go before the block does: all of them for a plain REDIM,
    // the tail for a shrinking PRESERVE - the elements that stay are a prefix, since only the last
    // dimension may change (#975).
    if (releases)
      this.ReleaseElements(descriptor, preserve ? count! : new IrConstantInt(IrType.I32, 0), oldCount!);

    if (!preserve && !this.IsFlat)
      this._b.Store(new IrConstantInt(IrType.I32, 0), descriptor.Size[0]);

    if (descriptor.Segment is { } blockSegment) {
      this.AllocateParameterBlock(symbol, arr, descriptor, blockSegment, preserve ? oldCount : null, count!, StoreBounds);
      return;
    }
    if (frees) {
      // the old block goes first, so both never have to fit at once
      this._b.Call(IrType.Void, this.RuntimeFn("rt_arr_free", IrType.Void, IrType.FarPtr, IrType.I32), old!, this.ArrayBytes(oldCount!, arr));
      this._b.Store(new IrNullPtr(IrType.FarPtr), descriptor.Data);
    }

    IrValue data;
    if (symbol.ArrayClass == ArrayClass.Arena) {
      this.RaiseWhen(this._b.Cmp(IrCmpPred.Sgt, count!,
        new IrConstantInt(IrType.I32, 32752 / Math.Max(arr.Element.Size, 1))), 7, "arena.size");
      data = this._b.Call(IrType.FarPtr, this.RuntimeFn("rt_arena_alloc", IrType.FarPtr, IrType.I32),
        this.ArrayBytes(count!, arr));
    } else if (preserve) {                                  // realloc keeps the existing prefix; oldCount controls how much is copied
      data = isString
        ? this._b.Call(IrType.FarPtr, this.RuntimeFn("rt_arr_realloc_ptr", IrType.FarPtr, IrType.FarPtr, IrType.I32, IrType.I32),
            old!, oldCount!, count!)
        : this._b.Call(IrType.FarPtr, this.RuntimeFn("rt_arr_realloc", IrType.FarPtr, IrType.FarPtr, IrType.I32, IrType.I32),
            old!, this.ArrayBytes(oldCount!, arr), this.ArrayBytes(count!, arr));
    } else {
      data = isString
        ? this._b.Call(IrType.FarPtr, this.RuntimeFn("rt_arr_alloc_ptr", IrType.FarPtr, IrType.I32), count!)      // count target-pointers
        : this._b.Call(IrType.FarPtr, this.RuntimeFn("rt_arr_alloc", IrType.FarPtr, IrType.I32), this.ArrayBytes(count!, arr));
    }
    this._b.Store(data, descriptor.Data);
    StoreBounds();
    this.MarkLive(symbol, true);
    if (descriptor.FlatParameter)
      this.WriteBackFlatParameterDescriptor(symbol, arr, descriptor);
  }

  /// <summary>
  /// Whether an array's block is given back to DOS when the array is dimensioned again (#954). An
  /// arena's array goes with its arena, and the paged classes have allocators of their own.
  /// </summary>
  private static bool GivesBlockBack(VariableSymbol symbol) => symbol.ArrayClass is ArrayClass.Default or ArrayClass.Dynamic;

  /// <summary>The segment a dynamic array's elements are in; an array without elements answers 0.</summary>
  private IrValue SegmentOfBlock(DynArr descriptor)
    => descriptor.Segment is { } segment ? this._b.Load(IrType.I16, segment)
      : this.IsFlat ? this._b.Load(IrType.I16, this.RuntimeCell("rt_arrseg", IrType.I16))
      : this._b.Call(IrType.I16, this.RuntimeFn(Passes.FarPointerSplitting.SegmentOf, IrType.I16, IrType.FarPtr),
          this._b.Load(IrType.FarPtr, descriptor.Data));

  /// <summary>
  /// Gives the array a PARAMETER names the block its new shape needs, and tells the caller. The block it
  /// had may be no DOS block - a static array's storage, an arena's - which the runtime copies from and
  /// leaves alone (<c>rt_blk_resize</c>, <c>rt_blk_free</c>).
  /// </summary>
  private void AllocateParameterBlock(VariableSymbol symbol, ArrayType arr, DynArr descriptor, IrValue segmentCell,
      IrValue? oldCount, IrValue count, Action storeBounds) {
    var bytes = this.ArrayBytes(count, arr);
    IrValue block;
    if (oldCount is not null)
      block = this._b.Call(IrType.I16,
        this.RuntimeFn("rt_blk_resize", IrType.I16, IrType.I16, IrType.I16, IrType.I32, IrType.I32),
        this._b.Load(IrType.I16, segmentCell), this._b.Load(IrType.I16, descriptor.Data),
        this.ArrayBytes(oldCount, arr), bytes);
    else {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_blk_free", IrType.Void, IrType.I16), this._b.Load(IrType.I16, segmentCell));
      this._b.Store(new IrConstantInt(IrType.I16, 0), segmentCell);
      this.WriteBackParameterDescriptor(symbol, arr, descriptor);      // the caller's array is gone, should the next line fail
      block = this._b.Call(IrType.I16, this.RuntimeFn("rt_blk_alloc", IrType.I16, IrType.I32), bytes);
    }
    this._b.Store(block, segmentCell);
    this._b.Store(new IrConstantInt(IrType.I16, 0), descriptor.Data);
    storeBounds();
    this.WriteBackParameterDescriptor(symbol, arr, descriptor);
  }

  /// <summary>The bounds of a DIM or REDIM as LONGs, evaluated once and in source order; an omitted lower bound is 0.</summary>
  private List<(IrValue Lower, IrValue Upper)> LowerBounds(IReadOnlyList<(Expression? Lower, Expression Upper)> dims) {
    var bounds = new List<(IrValue, IrValue)>(dims.Count);
    foreach (var (lower, upper) in dims)
      bounds.Add((lower is null
          ? new IrConstantInt(IrType.I32, 0)
          : this.Coerce(this.LowerExpr(lower), this._model.TypeOf(lower), PbType.Long),
        this.Coerce(this.LowerExpr(upper), this._model.TypeOf(upper), PbType.Long)));
    return bounds;
  }

  /// <summary>
  /// Error 9 when a dimension's upper bound lies below its lower one, as in PBC 3.50 (#999). A plain
  /// REDIM has given the old array up by then, which <paramref name="abandon"/> does; REDIM PRESERVE
  /// keeps it, elements included.
  /// </summary>
  private void RaiseWhenReversed(IReadOnlyList<(IrValue Lower, IrValue Upper)> bounds, Action? abandon) {
    IrValue? reversed = null;
    foreach (var (lower, upper) in bounds) {
      if (ConstantBound(lower) is { } from && ConstantBound(upper) is { } to && from <= to)
        continue;
      var below = this._b.Cmp(IrCmpPred.Slt, upper, lower);
      reversed = reversed is null ? below : this._b.Or(reversed, below);
    }
    if (reversed is null)
      return;
    var bad = this.NewBlock("array.reversed");
    var ok = this.NewBlock("array.ordered");
    this._b.CondBr(reversed, bad, ok);
    this._b.Position(bad);
    abandon?.Invoke();
    this.Raise(new IrConstantInt(IrType.I32, 9));
    this._b.Position(ok);
  }

  /// <summary>The value of a bound written as a literal, which reaches here as a widening of an INTEGER constant.</summary>
  private static long? ConstantBound(IrValue bound) => bound switch {
    IrConstantInt literal => IrConstFold.Wrap(literal.Value, literal.Type),
    IrCast { Op: IrCastOp.SExt, Value: IrConstantInt { Type.Signed: true } narrow } => IrConstFold.Wrap(narrow.Value, narrow.Type),
    _ => null,
  };

  /// <summary>
  /// Copies a widened parameter descriptor back into the caller's own block, in the direct emitter's
  /// layout (see <see cref="ParameterDynDescriptor"/>). Only a REDIM or an ERASE needs this: an
  /// element write travels through the data pointer to storage both sides already share, while these
  /// two change the DESCRIPTION, and the description is the caller's.
  /// </summary>
  private void WriteBackParameterDescriptor(VariableSymbol symbol, ArrayType arr, DynArr descriptor) {
    if (!this._addr.TryGetValue(symbol, out var block))
      throw new IrLoweringException($"array parameter {symbol.Name} has no incoming descriptor pointer");
    void Put(int index, IrValue value)
      => this._b.Store(value, this._b.Gep(block, new IrConstantInt(IrType.I16, index), IrType.I16));
    Put(0, this._b.Load(IrType.I16, descriptor.Segment!));
    Put(1, this._b.Load(IrType.I16, descriptor.Data));
    Put(2, new IrConstantInt(IrType.I16, ElementByteSize(arr)));
    Put(3, new IrConstantInt(IrType.I16, arr.Rank));
    for (var k = 0; k < arr.Rank; ++k) {
      Put(4 + k * 2, this._b.Cast(IrCastOp.Trunc, this._b.Load(IrType.I32, descriptor.Lo[k]), IrType.I16));
      Put(5 + k * 2, this._b.Cast(IrCastOp.Trunc, this._b.Load(IrType.I32, descriptor.Size[k]), IrType.I16));
    }
  }

  private void LowerErase(HirArrayErase operation) {
    var symbol = operation.Target;
    var arr = operation.Type;

    // ERASE on an ABSOLUTE array UNMAPS it: the memory is not the program's to free or to zero, so
    // the only thing to undo is the view itself. Clearing the segment cell is what the direct
    // emitter does (MOV WORD PTR [slot],0), and a later access then names segment 0 exactly as it
    // did there. Genuine PBC 3.50 terminates the program on such an access instead, which neither
    // emitter reproduces - tests/diff/DIFF125.BAS records the oracle and stops short of it.
    if (operation.ArrayClass == ArrayClass.Absolute) {
      if (!this._absoluteSegments.TryGetValue(symbol, out var segmentCell))
        throw new IrLoweringException($"ERASE of {symbol.Name} before its DIM ... AT was lowered");
      this._b.Store(new IrConstantInt(IrType.I16, 0), segmentCell);
      this._b.Store(new IrConstantInt(IrType.I32, 0), this.DynDescriptor(symbol, arr.Rank).Size[0]);
      return;
    }

    if (this.IsPaged(operation.ArrayClass)) {
      this.LowerPagedErase(symbol, arr);
      this._b.Store(new IrConstantInt(IrType.I32, 0), this.DynDescriptor(symbol, arr.Rank).Size[0]);
      return;
    }

    if (!arr.IsDynamic && arr.Element is StringType) {
      this.ReleaseStaticElements(this.SlotFor(symbol), arr.ElementCount);
      return;
    }

    if (!arr.IsDynamic) {
      // A static array is not freed - PB zeroes it where it stands, and the storage stays. The
      // direct emitter writes a REP STOSW over the word-rounded size; the portable spelling of
      // that is a memset, which the C back end renders as one and an LLVM target lowers itself.
      this._b.Call(IrType.Void,
        this.RuntimeFn("llvm.memset.p0.i32", IrType.Void, IrType.Ptr, IrType.I8, IrType.I32, IrType.I1),
        this.SlotFor(symbol), new IrConstantInt(IrType.I8, 0),
        new IrConstantInt(IrType.I32, arr.Size), new IrConstantInt(IrType.I1, 0));
      return;
    }

    this.EraseDescriptor(symbol, arr, this.MutableDynDescriptor(symbol, arr.Rank, "ERASE"));
  }

  /// <summary>Gives a dynamic array's strings and block back and leaves it without storage.</summary>
  private void EraseDescriptor(VariableSymbol symbol, ArrayType arr, DynArr descriptor) {
    // The byte count travels with the pointer: the DOS heap is a bump allocator that can only give
    // a block back when it is the topmost one, and "is this block on top" is `offset + bytes == top`.
    this.FreeDynamicBlock(descriptor, arr);
    this._b.Store(descriptor.Segment is null ? new IrNullPtr(IrType.FarPtr) : new IrConstantInt(IrType.I16, 0), descriptor.Data);
    this._b.Store(new IrConstantInt(IrType.I32, 0), descriptor.Size[0]);
    this.MarkLive(symbol, false);
    if (descriptor.Segment is not null)
      this.WriteBackParameterDescriptor(symbol, arr, descriptor);
    if (descriptor.FlatParameter)
      this.WriteBackFlatParameterDescriptor(symbol, arr, descriptor);
  }

  /// <summary>
  /// Releases every string of a static array and leaves the elements empty. The storage is addressed
  /// element by element because a string cell is as wide as the target's pointer, not as the DOS
  /// handle <see cref="PbType.Size"/> counts (#959).
  /// </summary>
  private void ReleaseStaticElements(IrValue slot, int count) {
    const int UnrollLimit = 2;
    if (count > UnrollLimit) {
      this.ReleaseStrings(new IrConstantInt(IrType.I32, 0), new IrConstantInt(IrType.I32, count),
        index => this._b.Gep(slot, index, IrType.Ptr));
      return;
    }
    for (var i = 0; i < count; ++i) {
      var cell = this._b.Gep(slot, new IrConstantInt(IrType.I32, i), IrType.Ptr);
      this.FreeOwnedStringSlot(cell);
      this._b.Store(new IrNullPtr(IrType.Ptr), cell);
    }
  }

  // ---- ARRAY SORT / ARRAY SCAN ---------------------------------------------

  /// <summary>
  /// The three things the sort/scan parameter block needs to know about an array: where its elements
  /// start, and the bounds the runtime turns a start index into a byte offset with.
  /// </summary>
  private readonly record struct SortArray(ArrayType Type, IrValue Data, int Lower, int Extent);

  /// <summary>
  /// The array an ARRAY SORT / ARRAY SCAN names, or a decline. Only a STATIC one-dimensional array is
  /// taken: a dynamic array's elements live in the far array heap, whose segment is a runtime cell
  /// rather than the DS or SS an IR pointer carries, so there is no descriptor this path could build
  /// for it - and a rank above one has bounds past the single pair <see cref="SortArray"/> holds.
  /// </summary>
  private SortArray SortOperand(CallOrIndexExpr array) {
    if (!this._model.VariableBindings.TryGetValue(array, out var symbol) || symbol.Type is not ArrayType arr)
      throw new IrLoweringException("ARRAY SORT/SCAN of a non-array");
    if (symbol.Storage == VariableStorage.Parameter)
      throw new IrLoweringException("ARRAY SORT/SCAN of an array parameter");
    if (arr.StaticBounds is not { } bounds)
      throw new IrLoweringException("ARRAY SORT/SCAN of a dynamic array");
    if (bounds.Count != 1)
      throw new IrLoweringException("ARRAY SORT/SCAN of a multi-dimensional array");
    return new(arr, this.SlotFor(symbol), bounds[0].Lower, bounds[0].Upper - bounds[0].Lower + 1);
  }

  /// <summary>
  /// One field of the runtime's shared ARRAY SORT/SCAN parameter block. The runtime spells the block
  /// as displacements off <c>rt_arpb</c>; each field also carries a name, and the name is what this
  /// path uses - a GEP into the block would put its address in a register, and a register holding a
  /// memory BASE is the one thing the spiller cannot move. Filling six fields that way needs six such
  /// registers at once, which is more than the machine has, and the whole function then declines at
  /// allocation with nothing in the machine IR looking wrong.
  /// </summary>
  private void StoreArpb(string field, IrValue value)
    => this._b.Store(value, this.RuntimeCell(field, IrType.I16));

  /// <summary>
  /// Fills a runtime array descriptor and answers its address - the one part of ARRAY SORT the IR
  /// cannot say for itself. A descriptor opens with the SEGMENT its elements live in, and a segment
  /// register is not a value the IR can name; it must also live where DS reaches it, which a frame
  /// object of a routed function does not promise. So the near address, the bounds and the element
  /// size go to a runtime routine which supplies the segment and the storage, exactly as CSRLIN and
  /// the bare DEF SEG became routines for the same reason.
  /// </summary>
  private IrValue DescriptorOf(SortArray array, bool forTagArray)
    => this._b.Call(IrType.I16,
      this.RuntimeFn(forTagArray ? "rt_arr_tagdesc" : "rt_arr_desc", IrType.I16, IrType.Ptr, IrType.I16, IrType.I16, IrType.I16),
      array.Data,
      new IrConstantInt(IrType.I16, array.Lower),
      new IrConstantInt(IrType.I16, Math.Max(array.Type.Element.Size, 1)),
      new IrConstantInt(IrType.I16, array.Extent));

  /// <summary>
  /// Start index (+2) and element count (+4). Both have defaults, and both defaults are read out of
  /// the DESCRIPTOR by the direct emitter - the array's own lower bound, and "everything from the
  /// start element on". A static array knows both at compile time, so they are constants here rather
  /// than two loads through the descriptor pointer.
  /// </summary>
  private void StoreStartAndCount(CallOrIndexExpr array, SortArray shape, Expression? count) {
    var start = array.Arguments.Count == 1
      ? this.Coerce(this.LowerExpr(array.Arguments[0]), this._model.TypeOf(array.Arguments[0]), PbType.Integer)
      : new IrConstantInt(IrType.I16, shape.Lower);
    this.StoreArpb("rt_arpb_start", start);
    this.StoreArpb("rt_arpb_count", count is null
      ? this._b.Sub(new IrConstantInt(IrType.I16, shape.Lower + shape.Extent), start)
      : this.Coerce(this.LowerExpr(count), this._model.TypeOf(count), PbType.Integer));
  }

  /// <summary>
  /// (kind code, copy size, x87 load width) for a non-string element - the direct emitter's own table
  /// in CodeGenerator.Vendor. An unsigned integer loads through the next WIDER signed FILD so it stays
  /// positive, which the zero-padded staging cell is what makes sound; a float loads at its own width.
  /// </summary>
  private static (int Kind, int Size, int Load)? NumericElement(PbType element) => element switch {
    ScalarType { IsFloat: false, Signed: true } s => (0, s.ByteSize, s.ByteSize),
    ScalarType { IsFloat: false, Signed: false, ByteSize: var b } => (0, b, b == 4 ? 8 : b == 2 ? 4 : 2),
    ScalarType { IsFloat: true } s => (2, s.ByteSize, s.ByteSize),
    _ => null,
  };

  /// <summary>The relop encoding rt_scannum and rt_scanstr share (rt_num_relop, and the rt_arpb flags high byte).</summary>
  private static int ScanRelop(CaseComparison op) => op switch {
    CaseComparison.Equal => 0,
    CaseComparison.NotEqual => 1,
    CaseComparison.Less => 2,
    CaseComparison.LessEqual => 3,
    CaseComparison.Greater => 4,
    _ => 5,
  };

  /// <summary>The numeric parameter block: descriptor, element shape, range, and the optional TAGARRAY.</summary>
  private void StoreNumericHeader(CallOrIndexExpr array, SortArray shape, Expression? count, Expression? fromPos, CallOrIndexExpr? tagArray) {
    if (NumericElement(shape.Type.Element) is not { } element)
      throw new IrLoweringException($"ARRAY SORT/SCAN over {shape.Type.Element} elements");
    if (fromPos is not null)
      throw new IrLoweringException("FROM/TO range on a non-string ARRAY SORT/SCAN");   // a character range, which a number has none of
    var (kind, size, load) = element;

    this.StoreArpb("rt_arpb", this.DescriptorOf(shape, forTagArray: false));
    this._b.Store(new IrConstantInt(IrType.I8, kind), this.RuntimeCell("rt_num_kind", IrType.I8));
    this._b.Store(new IrConstantInt(IrType.I8, size), this.RuntimeCell("rt_num_size", IrType.I8));
    this._b.Store(new IrConstantInt(IrType.I8, load), this.RuntimeCell("rt_num_load", IrType.I8));
    this.StoreStartAndCount(array, shape, count);

    if (tagArray is null) {
      this._b.Store(new IrConstantInt(IrType.I16, 0), this.RuntimeCell("rt_num_tagdesc", IrType.I16));
      return;
    }
    // the tag array shares the KEY's start index but has its own lower bound and element size, which
    // is why it needs a descriptor of its own rather than an offset off the key's
    var tagShape = this.SortOperand(tagArray);
    this._b.Store(this.DescriptorOf(tagShape, forTagArray: true), this.RuntimeCell("rt_num_tagdesc", IrType.I16));
    this._b.Store(new IrConstantInt(IrType.I16, Math.Max(tagShape.Type.Element.Size, 1)),
      this.RuntimeCell("rt_num_tagsize", IrType.I16));
  }

  /// <summary>The string parameter block: descriptor, range, the FROM/TO character window and the collate table.</summary>
  private void StoreStringHeader(CallOrIndexExpr array, SortArray shape, Expression? count, Expression? fromPos, Expression? toPos) {
    this.StoreArpb("rt_arpb", this.DescriptorOf(shape, forTagArray: false));
    this.StoreStartAndCount(array, shape, count);
    if (fromPos is null) {
      this.StoreArpb("rt_arpb_from", new IrConstantInt(IrType.I16, 1));
      this.StoreArpb("rt_arpb_to", new IrConstantInt(IrType.I16, 0x7FFF));   // the whole string, clamped by the runtime
    } else {
      this.StoreArpb("rt_arpb_from", this.Coerce(this.LowerExpr(fromPos), this._model.TypeOf(fromPos), PbType.Integer));
      this.StoreArpb("rt_arpb_to", this.Coerce(this.LowerExpr(toPos!), this._model.TypeOf(toPos!), PbType.Integer));
    }
    this.StoreArpb("rt_arpb_collate", new IrConstantInt(IrType.I16, 0));           // no COLLATE table - the form declines above
  }

  /// <summary>
  /// ARRAY SORT arr([start]) [FOR n] [, DESCEND] [, TAGARRAY t()] - an insertion sort in the runtime,
  /// driven entirely from the parameter block. COLLATE declines: its table is an owned handle the
  /// block would have to hold across the call and release after, and no corpus program asks for one.
  /// </summary>
  private void LowerArraySort(ArraySortStmt sort) {
    if (this._module is null)
      throw new IrLoweringException("ARRAY SORT requires whole-module lowering");
    if (sort.Collate is not null)
      throw new IrLoweringException("COLLATE on an ARRAY SORT");
    var shape = this.SortOperand(sort.Array);
    if (shape.Type.Element is StringType) {
      if (sort.TagArray is not null)
        throw new IrLoweringException("ARRAY SORT TAGARRAY on a string array");
      this.StoreStringHeader(sort.Array, shape, sort.Count, sort.FromPos, sort.ToPos);
      this.StoreArpb("rt_arpb_flags", new IrConstantInt(IrType.I16, sort.Descend ? 1 : 0));   // flags: bit0 = descending
      this._b.Call(IrType.Void, this.RuntimeFn("rt_array_sort_str", IrType.Void));
      return;
    }
    this.StoreNumericHeader(sort.Array, shape, sort.Count, sort.FromPos, sort.TagArray);
    this._b.Store(new IrConstantInt(IrType.I8, sort.Descend ? 1 : 0), this.RuntimeCell("rt_num_desc", IrType.I8));
    this._b.Call(IrType.Void, this.RuntimeFn("rt_array_sort_num", IrType.Void));
  }

  /// <summary>
  /// ARRAY SCAN arr([start]) [FOR n] [, FROM x TO y], relop expr, TO var - the 1-based position of the
  /// first element the relation holds for, relative to the start element, or zero.
  /// </summary>
  private void LowerArrayScan(ArrayScanStmt scan) {
    if (this._module is null)
      throw new IrLoweringException("ARRAY SCAN requires whole-module lowering");
    if (scan.Collate is not null)
      throw new IrLoweringException("COLLATE on an ARRAY SCAN");
    var shape = this.SortOperand(scan.Array);

    IrValue found;
    if (shape.Type.Element is StringType) {
      this.StoreStringHeader(scan.Array, shape, scan.Count, scan.FromPos, scan.ToPos);
      // flags: bit1 says the FROM/TO window clamps the ELEMENT side only, and the relop rides in the
      // high byte, which is where rt_scanstr reads it from
      this.StoreArpb("rt_arpb_flags", new IrConstantInt(IrType.I16, 2 | (ScanRelop(scan.Op) << 8)));
      var match = this.LowerStringExpr(scan.Match);
      // the match is a handle, which is a word only where pointers are
      this._b.Store(match, this.RuntimeCell("rt_arpb_match", IrType.Ptr));
      found = this._b.Call(IrType.I16, this.RuntimeFn("rt_array_scan_str", IrType.I16));
      // the comparison does not consume its operands, so the match handle is still this statement's
      // to release - and the answer is already in hand when it goes
      this._b.Call(IrType.Void, this.RuntimeFn("rt_str_free", IrType.Void, IrType.Ptr), match);
    } else {
      this.StoreNumericHeader(scan.Array, shape, scan.Count, scan.FromPos, null);
      this._b.Store(new IrConstantInt(IrType.I8, ScanRelop(scan.Op)), this.RuntimeCell("rt_num_relop", IrType.I8));
      // the match is compared as an ELEMENT, so it is coerced to the element type and stored as its
      // raw bytes - the staging cell reads it back with the same FILD/FLD the elements go through
      this._b.Store(this.Coerce(this.LowerExpr(scan.Match), this._model.TypeOf(scan.Match), shape.Type.Element),
        this.RuntimeCell("rt_num_match", IrType.F80));   // ten bytes: room for the widest element
      found = this._b.Call(IrType.I16, this.RuntimeFn("rt_array_scan_num", IrType.I16));
    }

    var (address, targetType) = this.LValue(scan.Target, "ARRAY SCAN");
    this._b.Store(this.Coerce(found, PbType.Integer, targetType), address);
  }

  /// <summary>
  /// <c>FIELD #n, w AS a$, ...</c> - each name becomes a WINDOW on the file's record buffer rather
  /// than a variable of its own. The runtime keeps the association in a table: the file, the width,
  /// and the address of the variable's handle cell, so that a later bare <c>GET #n</c> can scatter a
  /// record through the names and a bare <c>PUT #n</c> gather one back out of them.
  ///
  /// <para>
  /// Registering a field also ASSIGNS the variable a fresh blank string of the field's width, which
  /// is what makes it a window at all - LSET justifies within the length that is already there, so a
  /// zero-length field would take no characters. That happens inside <c>rt_fldadd</c>, which is why
  /// nothing here writes to the variable.
  /// </para>
  /// </summary>
  private void LowerField(FieldStmt field) {
    // every FIELD statement starts at the front of the record again: a second one describes the same bytes
    IrValue offset = new IrConstantInt(IrType.I32, 0);
    foreach (var (width, target) in field.Fields) {
      if (this._model.TypeOf(target) is not StringType)
        throw new IrLoweringException("FIELD target that is not a dynamic string");
      var bytes = this.Coerce(this.LowerExpr(width), this._model.TypeOf(width), PbType.Long);
      this._b.Call(IrType.Void,
        this.RuntimeFn("rt_field_add", IrType.Void, IrType.I32, IrType.I32, IrType.I32, IrType.Ptr),
        this.FileNum(field.FileNumber), bytes, offset, this.StringTargetAddress(target));
      offset = this._b.Add(offset, bytes);
    }
  }

  /// <summary>
  /// <c>LSET a$ = v$</c> / <c>RSET a$ = v$</c> into a dynamic string: the value justified IN PLACE
  /// within the length the target already has, blank-padded to fill it. That is not an assignment -
  /// the target keeps its handle and its length, which is the whole point for a FIELD variable, whose
  /// length is the width of its window on the record.
  ///
  /// <para>
  /// The value is lowered before the target's cell is read, matching the direct emitter's order: it
  /// evaluates the right-hand side and pushes it before touching the place.
  /// </para>
  ///
  /// <para>
  /// A FIXED-length string is the other case, and it is not the same operation at all: there is no
  /// handle to justify inside, the bytes ARE the variable, and the width is declared rather than
  /// whatever the last value happened to be. <c>LSET</c> is then exactly an assignment - copy, pad
  /// with blanks, truncate a longer value - which is what the direct emitter routes it to;
  /// <c>RSET</c> is the same store with the padding on the other end.
  /// </para>
  /// </summary>
  private void LowerLsetRset(LsetRsetStmt ls) {
    switch (this._model.TypeOf(ls.Target)) {
      case StringType: {
        var value = this.LowerStringExpr(ls.Value);
        var target = this._b.Load(IrType.Ptr, this.StringTargetAddress(ls.Target));
        this._b.Call(IrType.Void,
          this.RuntimeFn("rt_str_justify", IrType.Void, IrType.Ptr, IrType.Ptr, IrType.I16),
          target, value, new IrConstantInt(IrType.I16, ls.IsLeft ? 0 : 1));
        return;
      }
      case FixedStringType when ls.IsLeft:
        this.LowerAssign(new(ls.Position, ls.Target, ls.Value));
        return;
      case FixedStringType: {
        var (address, length) = this.FixedStringPlace(ls.Target, "RSET");
        this._b.Call(IrType.Void, this.RuntimeFn("rt_str_to_fixed_r", IrType.Void, IrType.Ptr, IrType.I32, IrType.Ptr),
          address, new IrConstantInt(IrType.I32, length), this.LowerStringExpr(ls.Value));
        return;
      }
      default:
        throw new IrLoweringException($"{(ls.IsLeft ? "LSET" : "RSET")} into a {this._model.TypeOf(ls.Target)}");
    }
  }

  /// <summary>
  /// The bytes a fixed-length string target occupies - its address and its declared width - for the
  /// forms that HAVE an address of their own: a variable and a record field. Anything else declines
  /// rather than being given an address the lowering cannot name.
  /// </summary>
  private (IrValue Address, int Length) FixedStringPlace(Expression target, string what) {
    if (target is NameExpr && this._model.VariableBindings.TryGetValue(target, out var sym) && sym.Type is FixedStringType fixedStr)
      return (this.SlotFor(sym), fixedStr.Length);
    if (target is MemberExpr member && !this._model.VariableBindings.ContainsKey(member)
        && this.MemberFieldAddress(member) is { Field.Type: FixedStringType fieldType } field)
      return (field.Address, fieldType.Length);
    throw new IrLoweringException($"{what} into a fixed string that is neither a variable nor a record field");
  }

  /// <summary>
  /// <c>CHAIN file$</c> - the COMMON values into the handoff file, then hand the machine to the named
  /// image. <c>RUN file$</c> is the same transfer with no handoff, which is what
  /// <see cref="ChainStmt.IsRun"/> selects.
  ///
  /// <para>
  /// <c>rt_chainexec</c> never comes back: it EXECs the child and leaves with the child's exit code.
  /// Nothing is emitted to say so, and nothing needs to be - the statements after a CHAIN lower into
  /// code that is simply never reached, exactly as the direct emitter leaves them.
  /// </para>
  /// </summary>
  private void LowerChain(ChainStmt chain) {
    if (this._module is null)
      throw new IrLoweringException("CHAIN requires whole-module lowering");
    var commons = chain.IsRun ? [] : CommonVariables(this._model);
    if (commons.Count > 0) {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_chain_open_write", IrType.Void));
      foreach (var symbol in commons)
        this.LowerChainTransfer(symbol, writing: true);
      // AL = 0: close the file and KEEP it - it is what the next image reads
      this._b.Call(IrType.Void, this.RuntimeFn("rt_chain_close", IrType.Void, IrType.I16),
        new IrConstantInt(IrType.I16, 0));
    }
    this._b.Call(IrType.Void, this.RuntimeFn("rt_chain_exec", IrType.Void, IrType.Ptr),
      this.LowerStringExpr(chain.Target));
  }

  /// <summary>
  /// The chained-TO side, at the head of the module body: absorb PBCHAIN.$$$ into the COMMON cells
  /// and delete it. <c>rt_chopenr</c> answers 0 when there is no handoff, which is the ordinary case
  /// of a program started from the command line - so the whole load sits behind that test.
  /// </summary>
  private void LowerChainCommonLoad() {
    if (!this._isMain || this._module is null)
      return;
    var commons = CommonVariables(this._model);
    if (commons.Count == 0)
      return;

    var present = this._b.Call(IrType.I16, this.RuntimeFn("rt_chain_open_read", IrType.I16));
    var load = this.NewBlock("chain.load");
    var after = this.NewBlock("chain.ready");
    this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, present, new IrConstantInt(IrType.I16, 0)), load, after);

    this._b.Position(load);
    foreach (var symbol in commons)
      this.LowerChainTransfer(symbol, writing: false);
    // AL = 1: close AND unlink, so a second run without a CHAIN in front of it starts clean
    this._b.Call(IrType.Void, this.RuntimeFn("rt_chain_close", IrType.Void, IrType.I16),
      new IrConstantInt(IrType.I16, 1));
    this._b.Br(after);
    this._b.Position(after);
  }

  /// <summary>
  /// One COMMON variable through the handoff, in whichever direction. A string travels as its length
  /// word followed by its bytes, which only the runtime can take apart; everything else travels as
  /// the raw bytes of its cell.
  ///
  /// <para>
  /// The string handle is passed WITHOUT a borrowing copy, unlike every other runtime string
  /// argument: <c>rt_chwstr</c> is documented to keep what it is given, so duplicating for it would
  /// leak a handle per CHAIN. On the read side the returned handle is stored straight into the cell
  /// rather than assigned through the string manager, because this runs before the first statement
  /// of the image - the cell is still the zero its data segment was created with, so there is no
  /// previous handle to release.
  /// </para>
  /// </summary>
  private void LowerChainTransfer(VariableSymbol symbol, bool writing) {
    if (symbol.IsArray)
      throw new IrLoweringException("COMMON array across CHAIN");
    var slot = this.SlotFor(symbol);
    if (symbol.Type is StringType) {
      if (writing)
        this._b.Call(IrType.Void, this.RuntimeFn("rt_chain_write_str", IrType.Void, IrType.Ptr),
          this._b.Load(IrType.Ptr, slot));
      else
        this._b.Store(this._b.Call(IrType.Ptr, this.RuntimeFn("rt_chain_read_str", IrType.Ptr)), slot);
      return;
    }
    if (symbol.Type is not ScalarType scalar)
      throw new IrLoweringException($"COMMON {symbol.Type} across CHAIN");
    var bytes = new IrConstantInt(IrType.I32, Math.Max(scalar.Size, 1));
    this._b.Call(IrType.Void,
      this.RuntimeFn(writing ? "rt_chain_write" : "rt_chain_read", IrType.Void, IrType.Ptr, IrType.I32),
      slot, bytes);
  }

  private void LowerDim(DimStmt d) {
    // DIM a(...) AT segment: an ABSOLUTE array, which is a VIEW of memory rather than storage of its
    // own. Its elements are reached through the named segment, which is what IrFarPtr exists to say -
    // so the declaration records the bounds and the segment and allocates nothing.
    if (d is { Class: ArrayClass.Absolute, AtAddress: { } at }) {
      this.LowerAbsoluteDim(d, at);
      return;
    }

    // An AT segment is what makes an array ABSOLUTE; the parser says so, so anything else carrying one
    // is a shape this lowering has never seen and must not guess at.
    //
    // The refusal it replaced covered ABSOLUTE too, and removing THAT half without an IrFarPtr to
    // lower it to is what the instruction exists to prevent: DIM DYNAMIC ab(0 TO 7) AT &HB800 lowered
    // to an ordinary dynamic-array descriptor, the AT segment never appeared in the IR at all, and the
    // function SELECTED - so ab(0) = n was emitted as a store through an uninitialised near pointer
    // instead of a write to video memory. It assembled, it routed, and it was wrong.
    if (d.AtAddress is not null)
      throw new IrLoweringException("DIM AT without the ABSOLUTE class");
    // HUGE / VIRTUAL / EMS / XMS: storage from the DOS or EMS allocator rather than the array heap
    if (this.IsPaged(d.Class)) {
      this.LowerPagedDim(d);
      return;
    }
    // A pb36 STACK array is a FRAME array, and a frame array is what SlotFor already mints for a local
    // one: an alloca of the element count. That is the whole of what the class means - each call, and
    // each level of a recursion, gets its own copy, and there is no data-segment cell to share - so it
    // needs no declaration code and no separate path, only permission to reach the one below.
    //
    // A SHARED or STATIC one would need that cell, and NeedsSharedStorage is what would hand it one,
    // so it declines rather than quietly becoming a global that outlives the call.
    if (d.Class == ArrayClass.Stack) {
      foreach (var v in d.Variables)
        if (this.ArrayVariable(v) is { } stackSymbol && this.NeedsSharedStorage(stackSymbol))
          throw new IrLoweringException("a STACK array with shared storage");
      return;
    }
    // DIM DYNAMIC and DIM STATIC say which HEAP the array lives in, and the binder has already read
    // them: it marks the symbol's ArrayType IsDynamic or not, and every path below asks the SYMBOL.
    // So the class needs permission to reach that path rather than a path of its own - written out,
    // the two spellings of `DIM a%(7)` and `DIM DYNAMIC a%(7)` differ in nothing this lowering does.
    if (d.Class is not (ArrayClass.Default or ArrayClass.Dynamic or ArrayClass.Static or ArrayClass.Arena) && !(this.FlatDescriptors && d.Class is ArrayClass.Huge or ArrayClass.Virtual or ArrayClass.Ems or ArrayClass.Xms))
      throw new IrLoweringException($"DIM {d.Class} array class");

    // A STATIC array is laid out at compile time and the declaration emits nothing. A DYNAMIC one -
    // which on the default class means a bound that is not a compile-time constant - has to be
    // ALLOCATED here, exactly as a REDIM without PRESERVE allocates it, because there may be no
    // REDIM at all: `INPUT n% : DIM a%(1 TO n%) : a%(1) = 7` is the whole program. Leaving it to
    // "the first use" was not a lazy allocation but no allocation, and the descriptor's data cell
    // stayed null - so the store went through a null far pointer. The x86-16 selector declined the
    // shape (`gep: non-register base`) and the corpus therefore never noticed, but `--emit-c` and
    // `--emit-llvm` have no fallback and emitted the null store.
    foreach (var v in d.Variables) {
      // No bounds at all is a scalar; an EMPTY bound list is `DIM b() AS INTEGER`, which declares the
      // array and deliberately does not size it - the REDIM that follows is what allocates.
      if (v.ArrayBounds is not { Count: > 0 } dims)
        continue;
      if (this.ArrayVariable(v) is not { Type: ArrayType { IsDynamic: true } arr } symbol)
        continue;                                    // static array or scalar: laid out at compile time
      if (dims.Count != arr.Rank)
        throw new IrLoweringException("DIM rank mismatch");
      this.AllocateDynamicArray(symbol, arr, this._model.ArrayBoundsOf(v), preserve: false, replaces: false);
    }
  }

  /// <summary>
  /// The segment each <c>DIM ... AT</c> array in this function was mapped at. Populated by the
  /// declaration and read by every element access, so an access that the declaration has not reached -
  /// a use before the DIM, or an array declared in another function - finds nothing and declines
  /// rather than guessing a segment.
  /// </summary>
  /// <summary>
  /// The cell holding each ABSOLUTE array's segment. A cell rather than the constant itself, because
  /// <c>ERASE</c> unmaps the view by clearing it - the direct emitter's <c>MOV WORD PTR [slot],0</c> -
  /// and a compile-time constant has nowhere for that to land. It costs nothing where no ERASE
  /// intervenes: the cell is an alloca stored once with a literal, so mem2reg promotes it and SCCP
  /// folds the load straight back to the immediate.
  /// </summary>
  private readonly Dictionary<VariableSymbol, IrValue> _absoluteSegments = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// <c>DIM a(lo TO hi) AT segment</c>: records the bounds in the same descriptor slots a dynamic
  /// array uses (so LBOUND/UBOUND and the bounds check need no special case) and the segment beside
  /// them. Nothing is allocated - the memory is already there and belongs to someone else, which is
  /// the entire point of the declaration.
  ///
  /// <para>
  /// The segment must be a COMPILE-TIME constant. PowerBASIC allows an expression, and the direct
  /// emitter evaluates one, but every AT in the corpus names a fixed address (<c>&amp;HB800</c>) and a
  /// runtime segment would have to live somewhere a later access can read it back - a slot whose value
  /// the far pointer then depends on, which is a different and larger thing than a constant. Declining
  /// it keeps the two cases from being confused.
  /// </para>
  /// </summary>
  private void LowerAbsoluteDim(DimStmt d, Expression atAddress) {
    if (this._folder.TryFold(atAddress) is not { Integer: { } segment })
      throw new IrLoweringException("DIM AT a segment that is not a compile-time constant");

    foreach (var v in d.Variables) {
      if (v.ArrayBounds is not { } dims)
        throw new IrLoweringException($"DIM {v.Name} AT without array bounds");
      if (this.ArrayVariable(v) is not { Type: ArrayType arr } symbol)
        throw new IrLoweringException($"DIM AT: no array symbol for {v.Name}");
      if (dims.Count != arr.Rank)
        throw new IrLoweringException("DIM AT rank mismatch");
      // a dynamic string element is a HANDLE into the string heap, and handles at an address the
      // program does not own are not strings - the direct emitter refuses the same shape
      if (arr.Element is StringType or FlexType)
        throw new IrLoweringException("DIM AT over a dynamic-string element type");

      var descriptor = this.MutableDynDescriptor(symbol, arr.Rank, "DIM ... AT");
      var bounds = this.LowerBounds(dims);
      this.RaiseWhenReversed(bounds, () => this._b.Store(new IrConstantInt(IrType.I32, 0), descriptor.Size[0]));
      for (var k = 0; k < bounds.Count; ++k) {
        var (lo, hi) = bounds[k];
        this._b.Store(lo, descriptor.Lo[k]);
        this._b.Store(this._b.Add(this._b.Sub(hi, lo), new IrConstantInt(IrType.I32, 1)), descriptor.Size[k]);
      }
      var segmentCell = this._entry.InsertAt(this._entryAllocaCount++,
        new IrAlloca(IrType.I16) { Name = symbol.Name + ".seg" });
      this._b.Store(new IrConstantInt(IrType.I16, unchecked((short)segment)), segmentCell);
      this._absoluteSegments[symbol] = segmentCell;
    }
  }

  /// <summary>
  /// The array symbol a declaration names, looked up the way the direct emitter looks it up: the
  /// declared suffix first, then the unsuffixed spelling, in the procedure's scope and then the
  /// module's. A DIM carries no expression node, so there is no binding to read it off.
  /// </summary>
  private VariableSymbol? ArrayVariable(VariableDecl v) {
    foreach (var suffix in new[] { v.Suffix, TypeSuffix.None }) {
      var key = v.Name + suffix.KeyText() + "()";
      if (this._proc?.Variables.TryGetValue(key, out var local) == true)
        return local;
      if (this._model.ModuleVariables.TryGetValue(key, out var global))
        return global;
    }
    return null;
  }

  /// <summary>
  /// <c>INCR v[, n]</c> / <c>DECR v[, n]</c>: a read-modify-write of any numeric lvalue - a variable,
  /// an array element, a record field, a pointer target. It used to accept only a plain variable, so
  /// <c>INCR z%(1), 5</c> was a compile failure once the back end stopped having a fallback.
  /// </summary>
  private void LowerIncrDecr(IncrDecrStmt id) {
    if (this._model.TypeOf(id.Target) is WideIntType wideTarget) {
      this.LowerWideIncrDecr(id, wideTarget);
      return;
    }
    var (slot, type) = this.LValue(id.Target, "INCR/DECR");
    if (type is not ScalarType scalar)
      throw new IrLoweringException($"INCR/DECR of a {type.GetType().Name}");
    var ty = MapType(scalar);
    var current = this._b.Load(ty, slot);
    IrValue amount = id.Amount is not null
      ? this.Coerce(this.LowerExpr(id.Amount), this._model.TypeOf(id.Amount), scalar)
      : scalar.IsFloat ? IrBuilder.ConstFloat(ty, 1) : new IrConstantInt(ty, 1);
    var op = (id.Increment, scalar.IsFloat) switch {
      (true, false) => IrBinaryOp.Add,
      (false, false) => IrBinaryOp.Sub,
      (true, true) => IrBinaryOp.FAdd,
      (false, true) => IrBinaryOp.FSub,
    };
    this._b.Store(this._b.Binary(op, current, amount), slot);
  }

  /// <summary>
  /// <c>SHIFT LEFT v, n</c> / <c>SHIFT RIGHT v, n</c>: a shift written as a statement, updating the
  /// variable in place. The right shift is <b>logical</b> - the direct emitter uses <c>SHR</c>
  /// whatever the variable's signedness, so a negative INTEGER shifts its sign bit along like any
  /// other bit rather than smearing it. ROTATE is not this: it would need the bits that fall off the
  /// end put back at the other, which no IR operation carries, so it still declines.
  /// </summary>
  private void LowerShift(CommandStmt cmd) {
    if (cmd.Arguments is not [{ } target, { } count])
      throw new IrLoweringException($"{cmd.Keyword} with {cmd.Arguments.Count} arguments");
    if (this._model.TypeOf(target) is WideIntType wideTarget) {
      this.LowerWideShiftStatement(cmd, target, count, wideTarget, rotate: false);
      return;
    }
    if (target is not NameExpr || this._model.TypeOf(target) is not ScalarType { IsFloat: false } scalar)
      throw new IrLoweringException($"{cmd.Keyword} of a non-scalar target");

    var symbol = this.SymbolOf(target);
    var ty = MapType(symbol.Type);
    var slot = this.SlotFor(symbol);
    // pb36 defines every count, as its shift operators do: W or more shifts every bit out
    if (DialectFacts.IsAvailable(LanguageFeature.ShiftRotateOps, this._model.EffectiveDialect)) {
      var shifted = this.LowerShiftOperator(cmd.Keyword.EndsWith("LEFT", StringComparison.Ordinal)
          ? BinaryOp.ShiftLeft : BinaryOp.ShiftRightLogical,
        this._b.Load(ty, slot), count, this._model.TypeOf(count), scalar, signed: false);
      this._b.Store(shifted, slot);
      return;
    }
    var amount = this.Coerce(this.LowerExpr(count), this._model.TypeOf(count), scalar);
    var value = this._b.Load(ty, slot);
    var op = cmd.Keyword.EndsWith("LEFT", StringComparison.Ordinal) ? IrBinaryOp.Shl : IrBinaryOp.LShr;
    this._b.Store(this._b.Binary(op, value, amount), slot);
  }

  /// <summary>
  /// <c>LOCATE row, col</c>. Either argument may be omitted (<c>LOCATE , 40</c> moves the column and
  /// leaves the row alone), and the runtime reads a zero as "keep the current one" - so an absent
  /// argument lowers to a literal zero rather than to a read of the cursor.
  /// </summary>
  private void LowerLocate(CommandStmt cmd) {
    // Both coordinates are INTEGERs, which is what the direct emitter coerces them to and what the
    // runtime's two word registers hold. Lowering them as LONGs instead was faithful in its low half
    // and unroutable in practice: the argument slot IS a word, so anything the selector could not
    // prove word-sized - a subscripted coordinate, `i% * 3`, a SINGLE - declined and took the whole
    // module body to the direct emitter with it.
    IrValue Argument(int index) =>
      cmd.Arguments.Count > index && cmd.Arguments[index] is { } e
        ? this.Coerce(this.LowerExpr(e), this._model.TypeOf(e), PbType.Integer)
        : new IrConstantInt(IrType.I16, 0);
    // The cursor-shape arguments - visibility, and the two scan lines bounding the block - are
    // IGNORED, exactly as the direct emitter ignores them: rt_locate moves the cursor and this
    // runtime has no cursor shape to set. Declining instead kept the gap visible while there was a
    // second path to fall back to; with routing mandatory it only means `LOCATE 1, 1, 0` does not
    // compile, which is worse than the behaviour the other emitter has always had.
    this._b.Call(IrType.Void, this.RuntimeFn("rt_locate", IrType.Void, IrType.I16, IrType.I16),
      Argument(0), Argument(1));
  }

  /// <summary>
  /// <c>ROTATE LEFT v, n</c> / <c>ROTATE RIGHT v, n</c>: the bits that fall off one end come back at
  /// the other. No IR operation carries that, so it is written out as the two shifts that make it -
  /// <c>(v &lt;&lt; n) OR (v &gt;&gt;u (width - n))</c> - which is exact because both halves are
  /// modular in the variable's own width.
  ///
  /// The count turns the value by itself modulo the width, as the 8086's ROL/ROR turn it one place
  /// per count. A compile-time count in <c>1 .. width-1</c> is the classic shift pair; any other
  /// count - a run-time one, zero, the width or beyond, a negative one - goes through the operator's
  /// lowering in pb36, which masks both shift counts below the width, so no target sees the
  /// undefined shift by the whole width (the 8086 does not mask its count, later parts do). An older
  /// dialect declines those counts, as it always has, so its programs compile byte for byte as before.
  /// </summary>
  private void LowerRotate(CommandStmt cmd) {
    if (cmd.Arguments is not [{ } target, { } count])
      throw new IrLoweringException($"{cmd.Keyword} with {cmd.Arguments.Count} arguments");
    if (this._model.TypeOf(target) is WideIntType wideTarget) {
      this.LowerWideShiftStatement(cmd, target, count, wideTarget, rotate: true);
      return;
    }
    if (target is not NameExpr || this._model.TypeOf(target) is not ScalarType { IsFloat: false } scalar)
      throw new IrLoweringException($"{cmd.Keyword} of a non-scalar target");
    var ty = MapType(scalar);
    var width = ty.Bits;
    var left = cmd.Keyword.EndsWith("LEFT", StringComparison.Ordinal);
    var folded = this._folder.TryFold(count) is { Integer: { } constant } ? constant : (long?)null;
    if (!DialectFacts.IsAvailable(LanguageFeature.ShiftRotateOps, this._model.EffectiveDialect)) {
      // an older dialect keeps the classic statement's reach: a run-time or out-of-range count declines
      if (folded is not { } classic)
        throw new IrLoweringException($"{cmd.Keyword} by a runtime count");
      if (classic <= 0 || classic >= width)
        throw new IrLoweringException($"{cmd.Keyword} by {classic} over a {width}-bit value");
    }
    if (folded is not { } n || n <= 0 || n >= width) {
      var place = this.SlotFor(this.SymbolOf(target));
      this._b.Store(this.LowerShiftOperator(left ? BinaryOp.RotateLeft : BinaryOp.RotateRight,
        this._b.Load(ty, place), count, this._model.TypeOf(count), scalar, signed: false), place);
      return;
    }

    var slot = this.SlotFor(this.SymbolOf(target));
    var value = this._b.Load(ty, slot);
    var up = this._b.Binary(IrBinaryOp.Shl, value, new IrConstantInt(ty, left ? n : width - n));
    var down = this._b.Binary(IrBinaryOp.LShr, value, new IrConstantInt(ty, left ? width - n : n));
    this._b.Store(this._b.Or(up, down), slot);
  }

  private void LowerIf(IfStmt stmt)
    => this.LowerIf((HirIfStatement)BoundAstToHir.LowerStatement(this._model, stmt));

  private void LowerIf(HirIfStatement conditional) {
    var stmt = conditional.Source;
    // BASICA/GW-BASIC can retain text whose syntax is checked only if execution reaches it. This is
    // a correctness fold, not an optimization: eliminate a constant arm before lowering so a dead
    // DeferredSourceStmt never forces the IR/x86-16 route to decline. If any tested condition is not
    // constant, ordinary lowering reaches the deferred node and safely declines.
    if ((ContainsDeferredSource(conditional.ThenBody)
        || conditional.ElseIfs.Any(clause => ContainsDeferredSource(clause.Body))
        || (conditional.ElseBody is { } deferredElse && ContainsDeferredSource(deferredElse)))
        && this._folder.TryFold(stmt.Condition) is { Integer: { } c }) {
      if (c != 0) {
        this.LowerHirStatements(conditional.ThenBody);
        return;
      }
      if (stmt.ElseIfs.Count > 0) {
        var (firstCondition, firstBody) = stmt.ElseIfs[0];
        this.LowerIf(new HirIfStatement(
          stmt with {
            Condition = firstCondition,
            Then = firstBody,
            ElseIfs = stmt.ElseIfs.Skip(1).ToList(),
          },
          conditional.ElseIfs[0].Body,
          conditional.ElseIfs.Skip(1).ToArray(),
          conditional.ElseBody));
        return;
      }
      if (conditional.ElseBody is { } selectedElse)
        this.LowerHirStatements(selectedElse);
      return;
    }

    var endif = this.NewBlock("if.end");
    var clauses = new List<(Expression Cond, IReadOnlyList<HirStatement> Body)> {
      (stmt.Condition, conditional.ThenBody),
    };
    clauses.AddRange(conditional.ElseIfs);

    // a block IF is what EXIT IF leaves (#960): it sits on the loop stack like a SELECT, which a
    // bare EXIT LOOP / ITERATE steps over
    if (stmt.IsBlock)
      this._loops.Push(new LoopContext(ExitKind.If, endif, endif));
    try {
      foreach (var (cond, body) in clauses) {
        var then = this.NewBlock("if.then");
        var next = this.NewBlock("if.next");
        this._b.CondBr(this.LowerCondition(cond), then, next);
        this._b.Position(then);
        this.LowerHirStatements(body);
        if (!this.Terminated)
          this._b.Br(endif);
        this._b.Position(next);
      }

      if (conditional.ElseBody is { } elseBody)
        this.LowerHirStatements(elseBody);
    } finally {
      if (stmt.IsBlock)
        this._loops.Pop();
    }
    if (!this.Terminated)
      this._b.Br(endif);
    this._b.Position(endif);
  }

  /// <summary>A SELECT or block IF on the loop stack is no loop: a bare EXIT LOOP / ITERATE passes it.</summary>
  private static bool IsLoopContext(LoopContext context) => context.Kind is not (ExitKind.Select or ExitKind.If);

  private static bool ContainsDeferredSource(IEnumerable<HirStatement> statements)
    => BoundSources(statements).Any(ContainsDeferredSource);

  private static bool ContainsDeferredSource(Statement statement)
    => AstWalker.BlockPreOrder([statement]).Any(s => s is DeferredSourceStmt);

  private void LowerFor(ForStmt f)
    => this.LowerFor((HirForStatement)BoundAstToHir.LowerStatement(this._model, f));

  private void LowerFor(HirForStatement f) {
    var symbol = this.SymbolOf(f.Variable);
    if (symbol.Type is WideIntType wideCounter) {
      this.LowerWideFor(f, symbol, wideCounter);
      return;
    }
    var ty = MapType(symbol.Type);
    if (ty.IsFloat) {
      this.LowerFloatFor(f, symbol, ty);
      return;
    }
    if (!ty.IsInteger)
      throw new IrLoweringException($"FOR over a {ty} counter");
    var signed = ((ScalarType)symbol.Type).Signed;
    var constStep = this.TryConstStep(f.Step);
    // pb36: a loop that can step past its counter's range end. An unsigned counter counting down,
    // or by a run-time step, has no classic loop to keep; any other is the classic loop behind a
    // one-time guard, with an edge-safe copy for a limit that close to the end (EdgeSafeGuard).
    // $ERROR NUMERIC ON asks for PB's error 6 on that wrap, so it keeps the classic loop and its trap.
    var edgeSafe = DialectFacts.IsAvailable(LanguageFeature.EdgeSafeForLoops, this._model.EffectiveDialect)
      && !this._checkNumeric
      && this.MayPassTheRangeEnd(f, (ScalarType)symbol.Type);
    if (edgeSafe && !signed && constStep is not >= 0) {
      this.LowerEdgeSafeFor(f, symbol, ty);
      return;
    }
    if (!signed && constStep is < 0)
      constStep = TruncateUnsignedConstant(constStep.Value, ty.Bits);
    var slot = this.SlotFor(symbol);
    var limitSlot = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(ty) { Name = symbol.Name + ".limit" });

    this._b.Store(this.Coerce(this.LowerExpr(f.From), this._model.TypeOf(f.From), symbol.Type), slot);
    var limitValue = this.Coerce(this.LowerExpr(f.To), this._model.TypeOf(f.To), symbol.Type);
    this._b.Store(limitValue, limitSlot);

    // A non-constant step is captured once, even if a trap changes its source.
    IrValue? stepValue = null;
    IrValue? stepSlot = null;
    if (constStep is null) {
      if (!signed)
        throw new IrLoweringException("FOR with a runtime STEP over an unsigned counter");
      stepValue = this.Coerce(this.LowerExpr(f.Step!), this._model.TypeOf(f.Step!), symbol.Type);
      stepSlot = this.CaptureAcrossEventPoll(stepValue, symbol.Name + ".step");
    }

    var header = this.NewBlock("for.head");
    header.IsSourceEmptyLoopHeader = f.IsSourceEmpty;
    var body = this.NewBlock("for.body");
    var inc = this.NewBlock("for.inc");
    var exit = this.NewBlock("for.exit");
    var edge = edgeSafe ? new EdgeSafeGuard(this._b.Block!, header, inc, exit, slot, ty, signed, constStep, stepValue, stepSlot,
      this.ForWraps(limitValue, constStep is { } guardStep ? new IrConstantInt(ty, guardStep) : stepValue!, signed, constStep)) : null;
    this._b.Br(header);

    this._b.Position(header);
    this.PollEventTraps();
    var i = this._b.Load(ty, slot);
    var limit = this._b.Load(ty, limitSlot);
    IrValue cond;
    if (constStep is { } cs) {
      var ascending = !signed || cs >= 0;
      var pred = ascending ? (signed ? IrCmpPred.Sle : IrCmpPred.Ule) : IrCmpPred.Sge;
      cond = this._b.Cmp(pred, i, limit);
    } else {
      // continue = step >= 0 ? i <= limit : i >= limit  (the sign test is loop-invariant; LICM hoists it)
      var ascending = this._b.Cmp(IrCmpPred.Sge, this.ReloadAcrossEventPoll(stepValue!, stepSlot), new IrConstantInt(ty, 0));
      var inAsc = this._b.And(ascending, this._b.Cmp(IrCmpPred.Sle, i, limit));
      var notAsc = this._b.Xor(ascending, new IrConstantInt(IrType.I1, 1));
      var inDesc = this._b.And(notAsc, this._b.Cmp(IrCmpPred.Sge, i, limit));
      cond = this._b.Or(inAsc, inDesc);
    }
    this._b.CondBr(cond, body, exit);

    this._b.Position(body);
    this._loops.Push(new LoopContext(ExitKind.For, exit, inc));
    this.LowerHirStatements(f.Body);
    this._loops.Pop();
    if (!this.Terminated)
      this._b.Br(inc);

    this._b.Position(inc);
    var iv = this._b.Load(ty, slot);
    var increment = constStep is { } c2 ? (IrValue)new IrConstantInt(ty, c2)
      : this.ReloadAcrossEventPoll(stepValue!, stepSlot);
    // $ERROR NUMERIC ON traps the counter's own wrap (QUIRK 2.28/2.29: a BYTE counter FOR b? = 1 TO
    // 255 wraps past 255 and loops forever without it). It is the ONLY thing NUMERIC raises, so the
    // check goes here and nowhere else - the direct emitter puts its JNO/JNC on this same increment
    this._b.Store(this._checkNumeric
      ? this.CheckedArithmetic(IrBinaryOp.Add, iv, increment, ty, ty.Signed)
      : this._b.Binary(IrBinaryOp.Add, iv, increment), slot);
    this._b.Br(header);

    this._b.Position(exit);
    if (edge is not null)
      this.GuardTheRangeEnd(edge);
  }

  /// <summary>What <see cref="GuardTheRangeEnd"/> needs to know about a classic integer loop it guards.</summary>
  private sealed record EdgeSafeGuard(
    IrBasicBlock Preheader, IrBasicBlock Header, IrBasicBlock Inc, IrBasicBlock Exit, IrValue Slot, IrType Type,
    bool Signed, long? ConstStep, IrValue? StepValue, IrValue? StepSlot, IrValue Wraps);

  /// <summary>The most instructions a loop may have and still be copied for its range-end fallback.</summary>
  private const int _MAX_EDGE_SAFE_COPY = 512;

  /// <summary>
  /// Whether <paramref name="next"/> = <paramref name="current"/> + step wrapped past the counter's range
  /// end: it came out below the counter going up, or above it going down. The direction is the
  /// step's sign (a constant, or the run-time step read signed: an unsigned counter's run-time step
  /// never reaches here).
  /// </summary>
  private IrValue ForWraps(IrValue current, IrValue step, bool signed, long? constStep) {
    var next = this._b.Binary(IrBinaryOp.Add, current, step);
    return this.ForWrapped(next, current, step, signed, constStep);
  }

  private IrValue ForWrapped(IrValue next, IrValue current, IrValue step, bool signed, long? constStep) {
    var below = this._b.Cmp(signed ? IrCmpPred.Slt : IrCmpPred.Ult, next, current);
    if (constStep is { } c)
      return c >= 0 ? below : this._b.Cmp(IrCmpPred.Sgt, next, current);
    var down = this._b.Cmp(IrCmpPred.Slt, step, new IrConstantInt(step.Type, 0));
    var up = this._b.Xor(down, new IrConstantInt(IrType.I1, 1));
    return this._b.Or(this._b.And(up, below), this._b.And(down, this._b.Cmp(IrCmpPred.Sgt, next, current)));
  }

  /// <summary>
  /// Makes a pb36 classic integer loop end at its counter's range end without giving up its shape.
  /// The loop the loop optimizations recognize stays as it was; the preheader asks ONCE whether the
  /// limit plus the step wraps, and only then - the limit within one step of the range end - runs a
  /// copy whose increment leaves the loop when the counter wraps (keeping the wrapped value, as the
  /// counter after any FOR holds its incremented value). When the limit plus the step does not wrap,
  /// no counter value that passes the header test can wrap either, so the classic loop is exact.
  ///
  /// <para>
  /// The copy needs a loop it can enumerate - one entry, its header, and no value used after it -
  /// whose counter only its own increment writes (a body that sets the counter could carry it past
  /// the guard's reasoning), and of bounded size. Otherwise the loop itself takes the wrap exit and
  /// is the only copy.
  /// </para>
  /// </summary>
  private void GuardTheRangeEnd(EdgeSafeGuard edge) {
    var saved = this._b.Block!;
    var region = this.ForLoopRegion(edge);
    if (region is not null) {
      var blocks = IrCloner.Clone(this._fn, region, new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance),
        $"edge.{this._seq++}.");   // numbered: an outer loop's copy also copies an inner loop's edge copy
      this.AddWrapExit(edge, blocks[edge.Inc], region.Select(b => blocks[b]).ToList());
      // each copy leaves through an exit of its own, as a loop the passes recognize does
      this.OwnExit(region, edge.Exit, "for.left");
      this.OwnExit(region.Select(b => blocks[b]).ToList(), edge.Exit, "edge.for.left");
      // the classic loop keeps a preheader of its own, which ends in a plain branch to its header
      var classic = this.NewBlock("for.pre");
      classic.Append(new IrBr(edge.Header));
      var entry = (IrBr)edge.Preheader.Terminator!;
      edge.Preheader.Remove(entry);
      edge.Preheader.Append(new IrCondBr(edge.Wraps, blocks[edge.Header], classic));
    } else {
      this.AddWrapExit(edge, edge.Inc, this.ForLoopBlocks(edge));
    }
    this._b.Position(saved);
  }

  /// <summary>
  /// The loop's blocks: the header and every block that reaches a back edge into it without passing
  /// it (the increment, and the blocks a <c>$ERROR NUMERIC</c> check split it into).
  /// </summary>
  private List<IrBasicBlock> ForLoopBlocks(EdgeSafeGuard edge) {
    var blocks = new List<IrBasicBlock> { edge.Header };
    var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance) { edge.Header };
    var work = new Stack<IrBasicBlock>();
    foreach (var latch in this._fn.PredecessorsOf(edge.Header))
      if (!ReferenceEquals(latch, edge.Preheader) && seen.Add(latch)) {
        blocks.Add(latch);
        work.Push(latch);
      }
    while (work.Count > 0)
      foreach (var predecessor in this._fn.PredecessorsOf(work.Pop()))
        if (seen.Add(predecessor)) {
          blocks.Add(predecessor);
          work.Push(predecessor);
        }
    // a trap the loop alone branches to (a bounds or overflow error) belongs to it, so each copy
    // keeps its own and the loop passes see the shape they always saw
    foreach (var block in blocks.ToList())
      foreach (var successor in block.Successors)
        if (successor.Terminator is IrUnreachable && !seen.Contains(successor)
            && this._fn.PredecessorsOf(successor).All(seen.Contains) && seen.Add(successor))
          blocks.Add(successor);
    return blocks;
  }

  /// <summary>The loop's blocks if it can be copied for the range-end fallback, else null.</summary>
  private List<IrBasicBlock>? ForLoopRegion(EdgeSafeGuard edge) {
    if (this._fn.HasErrorHandler || this._fn.HasInlineAsm)
      return null;
    var blocks = this.ForLoopBlocks(edge);
    var inside = new HashSet<IrBasicBlock>(blocks, ReferenceEqualityComparer.Instance);
    var counterStores = 0;
    if (blocks.Sum(b => b.Instructions.Count) > _MAX_EDGE_SAFE_COPY)
      return null;
    foreach (var block in blocks) {
      if (block.Terminator is null || block.Phis.Any())
        return null;
      // one entry: the header from the preheader; every other edge stays inside
      foreach (var predecessor in this._fn.PredecessorsOf(block))
        if (!inside.Contains(predecessor) && !(ReferenceEquals(block, edge.Header) && ReferenceEquals(predecessor, edge.Preheader)))
          return null;
      foreach (var instruction in block.Instructions) {
        // nothing computed in the loop is read after it
        if (instruction.Users.Any(user => user.Parent is not { } where || !inside.Contains(where)))
          return null;
        // the counter is read, and written only by the increment; a call that could reach a counter
        // which is not a private local could write it too
        if (instruction.Operands.Any(o => ReferenceEquals(o, edge.Slot))
            && !(instruction is IrLoad || instruction is IrStore store && ReferenceEquals(store.Pointer, edge.Slot)
              && !ReferenceEquals(store.Value, edge.Slot) && ++counterStores == 1))
          return null;
        if (edge.Slot is not IrAlloca && instruction is IrCall call && call.Callee is not IrFunction { IsDeclaration: true })
          return null;
      }
    }
    // the increment is entered by plain branches the fallback can point at its wrap test
    foreach (var predecessor in this._fn.PredecessorsOf(edge.Inc))
      if (predecessor.Terminator is not (IrBr or IrCondBr))
        return null;
    return blocks;
  }

  /// <summary>Points every edge from <paramref name="copy"/> into <paramref name="exit"/> at a new block that goes on to it.</summary>
  private void OwnExit(List<IrBasicBlock> copy, IrBasicBlock exit, string label) {
    var own = this.NewBlock(label);
    own.Append(new IrBr(exit));
    foreach (var block in copy)
      switch (block.Terminator) {
        case IrBr br when ReferenceEquals(br.Target, exit):
          br.Target = own;
          break;
        case IrCondBr cond:
          if (ReferenceEquals(cond.IfTrue, exit))
            cond.IfTrue = own;
          if (ReferenceEquals(cond.IfFalse, exit))
            cond.IfFalse = own;
          break;
      }
  }

  /// <summary>
  /// Puts the wrap test in front of one copy's increment: the counter plus the step, and if that
  /// wrapped, it is stored and the loop left; otherwise the increment runs as it always did.
  /// </summary>
  private void AddWrapExit(EdgeSafeGuard edge, IrBasicBlock inc, List<IrBasicBlock> copy) {
    var check = this.NewBlock("for.wrap");
    var leave = this.NewBlock("for.wrapped");
    foreach (var block in copy)
      switch (block.Terminator) {
        case IrBr br when ReferenceEquals(br.Target, inc):
          br.Target = check;
          break;
        case IrCondBr cond:
          if (ReferenceEquals(cond.IfTrue, inc))
            cond.IfTrue = check;
          if (ReferenceEquals(cond.IfFalse, inc))
            cond.IfFalse = check;
          break;
      }
    this._b.Position(check);
    var iv = this._b.Load(edge.Type, edge.Slot);
    var step = edge.ConstStep is { } c ? (IrValue)new IrConstantInt(edge.Type, c) : this.ReloadAcrossEventPoll(edge.StepValue!, edge.StepSlot);
    var next = this._b.Binary(IrBinaryOp.Add, iv, step);
    this._b.CondBr(this.ForWrapped(next, iv, step, edge.Signed, edge.ConstStep), leave, inc);
    this._b.Position(leave);
    this._b.Store(next, edge.Slot);
    this._b.Br(edge.Exit);
  }

  /// <summary>
  /// Whether a pb36 integer FOR loop needs care at its counter's range end: whether its counter could
  /// step past the end of its type's range, or run the wrong way. A loop whose constant STEP is at
  /// least that far from the range end at the largest limit it can have - a constant limit, or the
  /// whole range of a narrower limit type - stops at its header test before the increment can wrap,
  /// so the classic loop is exact there and is lowered exactly as before. Any other loop is the
  /// classic loop behind a one-time guard (<see cref="GuardTheRangeEnd"/>), except an unsigned
  /// counter counting down or by a run-time step, which has no classic loop (<see cref="LowerEdgeSafeFor"/>).
  /// </summary>
  private bool MayPassTheRangeEnd(HirForStatement f, ScalarType counter) {
    if (this.TryConstStep(f.Step) is not { } step || !counter.Signed && step < 0)
      return true;
    var bits = counter.ByteSize * 8;
    var (min, max) = counter.Signed
      ? (-(Int128.One << (bits - 1)), (Int128.One << (bits - 1)) - 1)
      : (Int128.Zero, (Int128.One << bits) - 1);
    Int128 low, high;
    if (this._folder.TryFold(f.To) is { Integer: { } limit })
      (low, high) = (limit, limit);
    else if (this._model.TypeOf(f.To) is ScalarType { IsFloat: false } limitType && limitType.ByteSize < 8) {
      var limitBits = limitType.ByteSize * 8;
      (low, high) = limitType.Signed
        ? (-(Int128.One << (limitBits - 1)), (Int128.One << (limitBits - 1)) - 1)
        : (Int128.Zero, (Int128.One << limitBits) - 1);
    } else
      return true;
    if (low < min || high > max)
      return true;
    return step >= 0 ? high + step > max : low + step < min;
  }

  /// <summary>
  /// The pb36 integer FOR loop, which ends at the edge of its counter's range. The classic loop adds
  /// the step and then compares, so <c>FOR b? = 253 TO 255</c> never ends: 255 + 1 is 0 again, which
  /// is still below the limit. Here the increment asks whether it WRAPPED - the counter came out below
  /// where it was going up, or above it going down - and a wrap ends the loop, since every value
  /// beyond the range end is past the limit too. The test before the first pass is the classic one,
  /// and the counter after the loop holds the incremented value, as it always did (wrapped, at a
  /// range end). <c>$ERROR NUMERIC</c> has nothing to trap here: the wrap is the loop's exit.
  ///
  /// <para>
  /// The direction is the STEP's own sign, read in the step's own type, so an unsigned counter with
  /// <c>STEP -1</c> counts DOWN (the classic loop read -1 as the type's maximum and ran upwards, zero
  /// times), and a run-time step over an unsigned counter works: its two's-complement pattern is the
  /// counter's step either way, and only the direction needs the sign.
  /// </para>
  /// </summary>
  private void LowerEdgeSafeFor(HirForStatement f, VariableSymbol symbol, IrType ty) {
    var counterType = (ScalarType)symbol.Type;
    var signed = counterType.Signed;
    var constStep = this.TryConstStep(f.Step);
    var slot = this.SlotFor(symbol);
    var limitSlot = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(ty) { Name = symbol.Name + ".limit" });

    this._b.Store(this.Coerce(this.LowerExpr(f.From), this._model.TypeOf(f.From), symbol.Type), slot);
    this._b.Store(this.Coerce(this.LowerExpr(f.To), this._model.TypeOf(f.To), symbol.Type), limitSlot);

    // A non-constant step is captured once, even if a trap changes its source; so is its direction.
    IrValue? stepValue = null, stepSlot = null, downValue = null, downSlot = null;
    if (constStep is null) {
      var stepPb = this._model.TypeOf(f.Step!);
      var raw = this.LowerExpr(f.Step!);
      IrValue negative;
      if (signed) {
        stepValue = this.Coerce(raw, stepPb, symbol.Type);
        negative = this._b.Cmp(IrCmpPred.Slt, stepValue, new IrConstantInt(ty, 0));
      } else if (stepPb is ScalarType { IsFloat: false } integral && raw.Type.IsInteger) {
        stepValue = this.Coerce(raw, stepPb, symbol.Type);
        negative = integral.Signed ? this._b.Cmp(IrCmpPred.Slt, raw, new IrConstantInt(raw.Type, 0)) : IrBuilder.ConstBool(false);
      } else {
        // a real step: rounded as a QUAD, whose low bits are the counter's two's-complement step
        var whole = this.Coerce(raw, stepPb, PbType.Quad);
        stepValue = ty.Bits == 64 ? whole : this._b.Trunc(whole, ty);
        negative = this._b.Cmp(IrCmpPred.Slt, whole, new IrConstantInt(IrType.I64, 0));
      }
      stepSlot = this.CaptureAcrossEventPoll(stepValue, symbol.Name + ".step");
      downValue = this._b.Select(negative, new IrConstantInt(IrType.I16, 1), new IrConstantInt(IrType.I16, 0));
      downSlot = this.CaptureAcrossEventPoll(downValue, symbol.Name + ".down");
    }
    var (le, ge, lt, gt) = signed
      ? (IrCmpPred.Sle, IrCmpPred.Sge, IrCmpPred.Slt, IrCmpPred.Sgt)
      : (IrCmpPred.Ule, IrCmpPred.Uge, IrCmpPred.Ult, IrCmpPred.Ugt);
    // ascending ? asc(a, b) : desc(a, b), with the direction known now or asked at run time
    IrValue Directed(IrCmpPred ascending, IrCmpPred descending, IrValue a, IrValue b) {
      if (constStep is { } cs)
        return this._b.Cmp(cs >= 0 ? ascending : descending, a, b);
      var down = this._b.Cmp(IrCmpPred.Ne, this.ReloadAcrossEventPoll(downValue!, downSlot), new IrConstantInt(IrType.I16, 0));
      var up = this._b.Xor(down, new IrConstantInt(IrType.I1, 1));
      return this._b.Or(this._b.And(up, this._b.Cmp(ascending, a, b)), this._b.And(down, this._b.Cmp(descending, a, b)));
    }

    var header = this.NewBlock("for.head");
    header.IsSourceEmptyLoopHeader = f.IsSourceEmpty;
    var body = this.NewBlock("for.body");
    var inc = this.NewBlock("for.inc");
    var exit = this.NewBlock("for.exit");
    this._b.Br(header);

    this._b.Position(header);
    this.PollEventTraps();
    this._b.CondBr(Directed(le, ge, this._b.Load(ty, slot), this._b.Load(ty, limitSlot)), body, exit);

    this._b.Position(body);
    this._loops.Push(new LoopContext(ExitKind.For, exit, inc));
    this.LowerHirStatements(f.Body);
    this._loops.Pop();
    if (!this.Terminated)
      this._b.Br(inc);

    this._b.Position(inc);
    var iv = this._b.Load(ty, slot);
    var increment = constStep is { } c2 ? (IrValue)new IrConstantInt(ty, signed ? c2 : TruncateUnsignedConstant(c2, ty.Bits))
      : this.ReloadAcrossEventPoll(stepValue!, stepSlot);
    var next = this._b.Binary(IrBinaryOp.Add, iv, increment);
    this._b.Store(next, slot);
    this._b.CondBr(Directed(lt, gt, next, iv), exit, header);

    this._b.Position(exit);
  }

  /// <summary>
  /// <c>FOR x! = a TO b STEP c</c> over a SINGLE/DOUBLE counter. The block structure is the integer
  /// loop's, with float operations in place of integer ones: an ordered compare for the test and
  /// <c>FAdd</c> for the step.
  ///
  /// Two things are deliberately NOT done here. The counter is not turned into an integer loop even
  /// when the bounds look whole - a float counter accumulates its step, and <c>FOR x! = 0 TO 1 STEP
  /// .1</c> famously runs nine times, not ten, because a tenth is not representable. Reproducing that
  /// is the point. And the ordered predicates mean a NaN bound exits the loop rather than looping
  /// forever, which is what comparing on the x87 does.
  /// </summary>
  private void LowerFloatFor(HirForStatement f, VariableSymbol symbol, IrType ty) {
    var arithmeticPb = ty.IsMbf ? PbType.Ext : symbol.Type;
    var arithmeticType = MapType(arithmeticPb);
    IrValue LoadValue(IrValue address) => this.Coerce(this._b.Load(ty, address), symbol.Type, arithmeticPb);
    var slot = this.SlotFor(symbol);
    var limitSlot = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(ty) { Name = symbol.Name + ".limit" });

    this._b.Store(this.Coerce(this.LowerExpr(f.From), this._model.TypeOf(f.From), symbol.Type), slot);
    this._b.Store(this.Coerce(this.LowerExpr(f.To), this._model.TypeOf(f.To), symbol.Type), limitSlot);

    // a step whose sign is known at compile time picks the test outright; otherwise the direction is
    // a loop-invariant value the test asks about each time round (LICM hoists it)
    double? constStep = f.Step is null
      ? 1
      : this._folder.TryFold(f.Step) is { IsNumeric: true } folded ? folded.AsFloat : null;
    if (ty.IsMbf)
      constStep = null; // STEP's direction follows its rounded value, including underflow to zero.
    // The value still goes through ordinary expression lowering even when only its sign is needed at
    // run time. In particular, an unsuffixed 0.3 is a SINGLE literal before it widens to a DOUBLE
    // counter; constructing a raw f64 constant from ConstantFolder's host double loses that boundary.
    var stepValue = this.LowerFloatForStep(f, symbol);
    var stepSlot = this.CaptureAcrossEventPoll(stepValue, symbol.Name + ".step");

    var header = this.NewBlock("for.head");
    header.IsSourceEmptyLoopHeader = f.IsSourceEmpty;
    var body = this.NewBlock("for.body");
    var inc = this.NewBlock("for.inc");
    var exit = this.NewBlock("for.exit");
    this._b.Br(header);

    this._b.Position(header);
    this.PollEventTraps();
    var i = LoadValue(slot);
    var limit = LoadValue(limitSlot);
    IrValue cond;
    if (constStep is { } cs and not 0) {
      cond = this._b.Cmp(cs > 0 ? IrCmpPred.Fole : IrCmpPred.Foge, i, limit);
    } else {
      var ascending = this._b.Cmp(IrCmpPred.Foge, this.ReloadAcrossEventPoll(stepValue, stepSlot),
        new IrConstantFloat(arithmeticType, 0));
      var inAsc = this._b.And(ascending, this._b.Cmp(IrCmpPred.Fole, i, limit));
      var notAsc = this._b.Xor(ascending, new IrConstantInt(IrType.I1, 1));
      var inDesc = this._b.And(notAsc, this._b.Cmp(IrCmpPred.Foge, i, limit));
      cond = this._b.Or(inAsc, inDesc);
    }
    this._b.CondBr(cond, body, exit);

    this._b.Position(body);
    this._loops.Push(new LoopContext(ExitKind.For, exit, inc));
    this.LowerHirStatements(f.Body);
    this._loops.Pop();
    if (!this.Terminated)
      this._b.Br(inc);

    this._b.Position(inc);
    var iv = LoadValue(slot);
    var increment = this.ReloadAcrossEventPoll(stepValue, stepSlot);
    this._b.Store(this.Coerce(this._b.Binary(IrBinaryOp.FAdd, iv, increment), arithmeticPb, symbol.Type), slot);
    this._b.Br(header);

    this._b.Position(exit);
  }

  private void LowerDo(DoLoopStmt d)
    => this.LowerDo((HirDoLoopStatement)BoundAstToHir.LowerStatement(this._model, d));

  private void LowerDo(HirDoLoopStatement d) {
    var header = this.NewBlock("do.head");
    header.IsSourceEmptyLoopHeader = d.IsSourceEmpty;
    var body = this.NewBlock("do.body");
    var latch = this.NewBlock("do.latch");
    var exit = this.NewBlock("do.exit");
    this._b.Br(header);

    this._b.Position(header);
    this.PollEventTraps();
    if (d.PreTest != LoopTestKind.None) {
      var c = this.LowerCondition(d.PreCondition!);
      if (d.PreTest == LoopTestKind.While)
        this._b.CondBr(c, body, exit);
      else
        this._b.CondBr(c, exit, body);
    } else {
      this._b.Br(body);
    }

    this._b.Position(body);
    this._loops.Push(new LoopContext(ExitKind.Do, exit, latch));
    this.LowerHirStatements(d.Body);
    this._loops.Pop();
    if (!this.Terminated)
      this._b.Br(latch);

    this._b.Position(latch);
    if (d.PostTest != LoopTestKind.None) {
      var c = this.LowerCondition(d.PostCondition!);
      if (d.PostTest == LoopTestKind.While)
        this._b.CondBr(c, header, exit);
      else
        this._b.CondBr(c, exit, header);
    } else {
      this._b.Br(header);
    }

    this._b.Position(exit);
  }

  private void LowerExit(ExitStmt e) {
    switch (e.Kind) {
      case ExitKind.Sub or ExitKind.Function or ExitKind.Def:
        this.LeaveRegions(e);
        this.ReturnFromFunction();
        return;
      default:
        foreach (var loop in this._loops)
          // a bare EXIT LOOP means the nearest real loop - a SELECT sits on the same stack but is
          // not one, so it is stepped over rather than jumped out of
          if (loop.Kind == e.Kind || (e.Kind is ExitKind.Loop && IsLoopContext(loop))) {
            this.LeaveRegions(e);
            this._b.Br(loop.Exit);
            return;
          }
        throw new IrLoweringException($"EXIT {e.Kind} outside a matching loop");
    }
  }

  private void LowerIterate(IterateStmt it) {
    foreach (var loop in this._loops)
      if (loop.Kind == it.Kind || (it.Kind is ExitKind.Loop && IsLoopContext(loop))) {
        this.LeaveRegions(it);
        this._b.Br(loop.Continue);
        return;
      }
    throw new IrLoweringException($"ITERATE {it.Kind} outside a matching loop");
  }

  /// <summary>
  /// pb36 <c>REQUIRE cond [, "msg"]</c>: when the condition fails, prints the message (if any) and
  /// raises error 5. <c>$ERROR CONTRACTS OFF</c> compiles the check out; it is a runtime-check switch
  /// like <c>$ERROR BOUNDS</c>, toggled in source order in the module body and seeded into every
  /// procedure from the module's directives. The optimizer level never decides it, so a contract
  /// behaves the same in an optimized and an unoptimized build.
  /// </summary>
  private void LowerRequire(RequireStmt rq) {
    if (!this._checkContracts)
      return;
    var violated = this.NewBlock("contract.violated");
    var ok = this.NewBlock("contract.ok");
    this._b.CondBr(this.LowerCondition(rq.Condition), ok, violated);

    this._b.Position(violated);
    if (rq.Message is { Length: > 0 } message) {
      var bytes = System.Text.Encoding.Latin1.GetBytes(message);
      this.EmitIo(null, "print", "str", IrType.Void, [IrType.Ptr, IrType.I32],
        this._module!.AddStringConstant(bytes), new IrConstantInt(IrType.I32, bytes.Length));
      this.EmitIo(null, "print", "nl", IrType.Void, []);
    }
    this.Raise(new IrConstantInt(IrType.I32, 5));
    this._b.Position(ok);
  }

  /// <summary>
  /// pb36 nullable auto-unwrap: before an implicit <c>x.Value</c> read, test <c>x.HasValue</c> and raise
  /// error 5 (illegal function call) when the nullable is empty - see SemanticModel.NullableUnwrapChecks.
  /// </summary>
  private void CheckNullableUnwrap(Expression expr) {
    if (!this._model.NullableUnwrapChecks.TryGetValue(expr, out var hasValue))
      return;
    var empty = this.NewBlock("nullable.empty");
    var ok = this.NewBlock("nullable.ok");
    this._b.CondBr(this.LowerCondition(hasValue), ok, empty);
    this._b.Position(empty);
    this.Raise(new IrConstantInt(IrType.I32, 5));
    this._b.Position(ok);
  }

  /// <summary>Whether contracts are checked after all of the module's <c>$ERROR CONTRACTS</c> / <c>$ERROR ALL</c> directives (the state a procedure starts from); on by default.</summary>
  internal static bool ContractsArmedForProcedures(SemanticModel model) {
    var on = true;
    foreach (var meta in model.MetaStatements)
      if (meta.Command.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
          && meta.Arguments is [{ } arm, { } state, ..]
          && arm.Text.ToUpperInvariant() is "CONTRACTS" or "ALL")
        on = state.Text.Equals("ON", StringComparison.OrdinalIgnoreCase);
    return on;
  }

  private void LowerCallStatement(CallStmt c) {
    // a delegate invoked as a statement - `x 15`, `CALL x(15)`. The binder synthesized the invocation
    // expression this is a statement wrapper around; a FUNCTION delegate's result is discarded here
    // exactly as CALL of a FUNCTION discards one.
    if (this._model.ProcPtrStatementCalls.TryGetValue(c, out var invoke)
        && this._model.ProcPtrCalls.TryGetValue(invoke, out var invokeSignature)) {
      var invoked = this.LowerClosureCall(invoke, invokeSignature);
      if (invokeSignature.ReturnType is StringType)
        this._b.Call(IrType.Void, this.RuntimeFn("rt_str_free", IrType.Void, IrType.Ptr), invoked);
      return;
    }
    if (!HirDirectCallBuilder.TryBuild(this._model, c, c.Arguments, out var directCall, out var directError))
      throw new IrLoweringException(directError ?? $"call to unsupported procedure {c.Name}");
    this.LowerCallStatement(directCall);
  }

  private void LowerCallStatement(HirDirectCall call) {
    // A documented runtime SUB may be DECLAREd in BASIC as well as named by inline ASM.
    // Do not intercept a user definition, an aliased import or a different signature.
    if (call.Target is { IsExternal: true, IsFunction: false, Alias: null, Parameters.Count: 0 }
        && call.Target.Name.Equals("SetUevent", StringComparison.OrdinalIgnoreCase)
        && call.Arguments.Count == 0) {
      this._b.Call(IrType.Void, this.RuntimeFn("rt_event_uevent_signal", IrType.Void));
      return;
    }
    if (this._procMap is null || !this._procMap.TryGetValue(call.Target, out var callee))
      throw new IrLoweringException($"call to {call.Target.Name} outside the modelled subset");
    var result = this.EmitCall(callee, call);
    if (call is { IsFunction: true, ReturnType: StringType })
      this._b.Call(IrType.Void, this.RuntimeFn("rt_str_free", IrType.Void, IrType.Ptr), result);
  }

  private void LowerSelect(SelectStmt s)
    => this.LowerSelect((HirSelectStatement)BoundAstToHir.LowerStatement(this._model, s));

  private void LowerSelect(HirSelectStatement s) {
    var subjectPb = this._model.TypeOf(s.Subject);
    if (subjectPb is WideIntType wideSubject) {
      this.LowerWideSelect(s, wideSubject);
      return;
    }
    if (subjectPb is not (ScalarType or StringType))
      throw new IrLoweringException("SELECT CASE on a non-scalar subject");
    var subject = subjectPb is StringType ? this.LowerStringExpr(s.Subject) : this.LowerExpr(s.Subject);
    var subjectSlot = this.CaptureAcrossEventPoll(subject, "select.subject");

    var endsel = this.NewBlock("sel.end");
    HirCaseArm? elseArm = null;
    var arms = new List<HirCaseArm>();
    foreach (var arm in s.Arms) {
      if (arm.Selectors.Count == 0)
        elseArm = arm;                               // CASE ELSE
      else
        arms.Add(arm);
    }

    // EXIT SELECT jumps to the end of the block, so the arms are lowered with the SELECT on the exit
    // stack - the same mechanism the loops use. It is NOT a loop, so it carries no continue target
    // and EXIT LOOP steps over it.
    this._loops.Push(new LoopContext(ExitKind.Select, endsel, endsel));
    foreach (var arm in arms) {
      var body = this.NewBlock("sel.case");
      var next = this.NewBlock("sel.next");
      IrValue? cond = null;
      foreach (var selector in arm.Selectors) {
        var test = this.SelectorTest(this.ReloadAcrossEventPoll(subject, subjectSlot), subjectPb, selector);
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
    // The subject is evaluated ONCE and every arm borrows it (CompareToValue), so the one handle
    // nothing consumed is the subject's own - released here, where every path through the block
    // arrives. EXIT SELECT targets this block too, so the release is on that path as well.
    if (subjectPb is StringType)
      this._b.Call(IrType.Void, this.RuntimeFn("rt_str_free", IrType.Void, IrType.Ptr),
        this.ReloadAcrossEventPoll(subject, subjectSlot));
  }

  private IrValue SelectorTest(IrValue subject, PbType subjectPb, CaseSelector selector) {
    if (selector.IsComparison is { } cmp)
      return this.CompareToValue(subject, subjectPb, cmp, selector.Value!);
    if (selector.RangeUpper is { } upper) {
      var atLeast = this.CompareToValue(subject, subjectPb, CaseComparison.GreaterEqual, selector.Value!);
      var atMost = this.CompareToValue(subject, subjectPb, CaseComparison.LessEqual, upper);
      return this._b.And(atLeast, atMost);
    }
    if (selector.Value is { } value)
      return this.CompareToValue(subject, subjectPb, CaseComparison.Equal, value);
    throw new IrLoweringException("empty CASE selector");
  }

  private IrValue CompareToValue(IrValue subject, PbType subjectPb, CaseComparison op, Expression rightExpr) {
    if (subjectPb is StringType) {
      // rt_str_compare CONSUMES both handles, and a SELECT tests the one subject against every arm -
      // so each test needs a copy of its own. Handing the subject itself over freed it in the first
      // arm and left every later arm comparing a released handle: `SELECT CASE g$` with g$ = "gamma"
      // over CASE "alpha" / CASE "beta" answered "beta", because rt_str_const took the descriptor the
      // first comparison had just given back. The subject's own handle is released at sel.end.
      var cmp = this._b.Call(IrType.I32, this.RuntimeFn("rt_str_compare", IrType.I32, IrType.Ptr, IrType.Ptr),
        this.BorrowString(subject), this.LowerStringExpr(rightExpr));
      var spred = op switch {
        CaseComparison.Equal => IrCmpPred.Eq,
        CaseComparison.NotEqual => IrCmpPred.Ne,
        CaseComparison.Less => IrCmpPred.Slt,
        CaseComparison.LessEqual => IrCmpPred.Sle,
        CaseComparison.Greater => IrCmpPred.Sgt,
        CaseComparison.GreaterEqual => IrCmpPred.Sge,
        _ => throw new IrLoweringException($"string case comparison {op}"),
      };
      return this._b.Cmp(spred, cmp, new IrConstantInt(IrType.I32, 0));
    }
    var rightPb = this._model.TypeOf(rightExpr);
    if (rightPb is WideIntType)
      return this.WideCaseTest(subject, subjectPb, op, rightExpr);
    var (cmpPb, isFloat, signed) = CommonCompareType(subjectPb, rightPb);
    var l = this.Coerce(subject, subjectPb, cmpPb);
    var r = this.Coerce(this.LowerExpr(rightExpr), rightPb, cmpPb);
    var pred = op switch {
      CaseComparison.Equal => isFloat ? IrCmpPred.Foeq : IrCmpPred.Eq,
      CaseComparison.NotEqual => isFloat ? IrCmpPred.Fone : IrCmpPred.Ne,
      CaseComparison.Less => isFloat ? IrCmpPred.Folt : signed ? IrCmpPred.Slt : IrCmpPred.Ult,
      CaseComparison.LessEqual => isFloat ? IrCmpPred.Fole : signed ? IrCmpPred.Sle : IrCmpPred.Ule,
      CaseComparison.Greater => isFloat ? IrCmpPred.Fogt : signed ? IrCmpPred.Sgt : IrCmpPred.Ugt,
      CaseComparison.GreaterEqual => isFloat ? IrCmpPred.Foge : signed ? IrCmpPred.Sge : IrCmpPred.Uge,
      _ => throw new IrLoweringException($"case comparison {op}"),
    };
    return this._b.Cmp(pred, l, r);
  }

  private long? TryConstStep(Expression? step) {
    if (step is null)
      return 1;
    if (this._folder.TryFold(step) is { Integer: { } n })
      return n;
    return null;
  }

  private static long TruncateUnsignedConstant(long value, int bits)
    => bits >= 64 ? value : value & ((1L << bits) - 1);

  // ---- conditions & expressions -------------------------------------------

  private IrValue LowerCondition(Expression expr) {
    var value = this.LowerExpr(expr);
    // A float `<` or `<=` written as the condition itself is the compare the branch takes, not a -1/0
    // value tested against zero: genuine PBC 3.50 answers it differently with a NaN (#929), and the
    // back end can only tell the two apart on a compare marked as the statement's condition.
    if (value is IrCast { Op: IrCastOp.SExt, Users.Count: 0, Value: IrCmp { Pred: IrCmpPred.Folt or IrCmpPred.Fole, Users.Count: 1 } order } widened) {
      widened.EraseFromParent();
      order.IsSourceCondition = true;
      return order;
    }
    if (this._model.TypeOf(expr) is MbfType mbf)
      value = this.Coerce(value, mbf, PbType.Ext);
    var comparison = value.Type.IsFloat
      ? this._b.Cmp(IrCmpPred.Fone, value, new IrConstantFloat(value.Type, 0.0))
      : this._b.Cmp(IrCmpPred.Ne, value, new IrConstantInt(value.Type, 0));
    comparison.IsSourceCondition = true;
    return comparison;
  }

  // Keep the materialization and early-return branch at the expression's evaluation site,
  // rather than hoisting them before a possibly untaken IF arm or loop condition.
  private Expression LowerOutcomePropagation(OutcomePropagationExpr propagation) {
    var (materialize, error, setError, value) = this._model.OutcomePropagations[propagation];
    this.LowerStatement(materialize);
    var failed = this.NewBlock("outcome.failed");
    var succeeded = this.NewBlock("outcome.succeeded");
    this._b.CondBr(this.LowerCondition(error), failed, succeeded);
    this._b.Position(failed);
    this.LowerStatement(setError);
    this.LeaveRegions(_ => true);
    this.ReturnFromFunction();
    this._b.Position(succeeded);
    return value;
  }

  private IrValue LowerExpr(Expression expr) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => this.LowerExpr(expr));
    if (expr is OutcomePropagationExpr propagation)
      return this.LowerExpr(this.LowerOutcomePropagation(propagation));
    this.CheckNullableUnwrap(expr);
    // A bind-time rewrite or a compile-time resolution is answered first, exactly as the direct
    // emitter's expression entry answers them: an interpolated string is the concatenation it was
    // bound as, and an ENUM member is the integer the binder worked out. Neither has a NameExpr the
    // rest of this switch could find a variable for - "unbound name Red" was an ENUM member being
    // looked for in the symbol table it was never going to be in.
    if (this._model.Desugared.TryGetValue(expr, out var rewritten))
      return this.LowerExpr(rewritten);
    if (this._model.TypeOf(expr) is WideIntType wideValue)
      return this.LowerWideAsValue(expr, wideValue);
    // ...and a from-end subscript is the arithmetic the binder worked out for it, UBOUND(a) - n + 1.
    // It is a separate table from Desugared because it is bound against the ARRAY the subscript
    // belongs to, which only the array path knows; by the time the index is an expression the answer
    // is already recorded.
    // ...coerced back to the subscript's own type, which the rewrite does not share: the binder types
    // the from-end node INTEGER while UBOUND(a) - n + 1 is bound at whatever DEF says an unsuffixed
    // name is, and handing the array path an x87 value where it expects an index is a cast nothing
    // downstream can make sense of.
    if (this._model.RewrittenIndex.TryGetValue(expr, out var fromEnd))
      return this.Coerce(this.LowerExpr(fromEnd), this._model.TypeOf(fromEnd), this._model.TypeOf(expr));
    if (this._model.ResolvedConstants.TryGetValue(expr, out var resolved)
        && this._model.TypeOf(expr) is ScalarType constantType)
      return this.Coerce(MapType(constantType) is { IsFloat: true } floatType
          ? new IrConstantFloat(floatType, resolved)
          : new IrConstantInt(MapType(constantType), CodeGen.CodeGenerator.WrapToType(resolved, constantType)),
        constantType, this._model.TypeOf(expr));
    switch (expr) {
      case IntegerLiteralExpr lit when this._model.TypeOf(lit) is BcdType bcdInt:
        return this.Coerce(new IrConstantFloat(IrType.F80, lit.Value), PbType.Ext, bcdInt);
      // a whole-number literal the dialect types as a float - Turbo BASIC's 2147483648 is a DOUBLE -
      // is a float constant; an integer constant carrying a float type is no value any back end can read
      case IntegerLiteralExpr lit when MapType(this._model.TypeOf(lit)) is { IsFloat: true } floatType:
        return new IrConstantFloat(floatType, lit.Value);
      case IntegerLiteralExpr lit:
        return new IrConstantInt(MapType(this._model.TypeOf(lit)), lit.Value);
      case WideIntegerLiteralExpr wide when this._model.TypeOf(wide) is ScalarType { Kind: ScalarKind.QWord }:
        return new IrConstantInt(IrType.U64, unchecked((long)(ulong)wide.Value));
      case FloatLiteralExpr lit: {
        var type = this._model.TypeOf(lit);
        if (this._model.EffectiveDialect.HasMbfStorage()
            && type is ScalarType { Kind: ScalarKind.Single or ScalarKind.Double } scalar
            && lit.SourceText is { } sourceText
            && Mbf64.TryParseDecimalLiteral(sourceText, out var mbf)) {
          var bytes = mbf.ToExtended80().ToBytes();
          var literal = IrConstantFloat.FromFloat80Bits(BitConverter.ToUInt16(bytes, 8), BitConverter.ToUInt64(bytes));
          return scalar.Kind == ScalarKind.Double ? literal
            : this.RoundMbfSingleConversion(literal, PbType.Double);
        }
        // The parser carries every decimal in a host double, but an unsuffixed PB literal is a
        // SINGLE. Quantize at the source boundary before a later FPExt can make the wider container
        // preserve bits the original literal never had. This mirrors the direct emitter exactly.
        var value = type is ScalarType { Kind: ScalarKind.Single } ? (float)lit.Value : lit.Value;
        // A FIX literal is not a float value with a float type. Its CELL holds the number scaled by
        // ten to the pbvFixDigits power - a count the runtime owns - so the constant is built at the
        // x87's own width and converted into the cell by the same rt_fix_up every other value stored
        // to one goes through. Building it AS the cell handed every consumer an IrConstantFloat
        // carrying an i64: the x86-16 selector declined it ("64-bit operand: IrConstantFloat has no
        // cell") and the other two back ends rendered the double's BIT PATTERN as an integer, so
        // `v@ = 1.5@ : PRINT v@` printed 4.6E+16.
        if (type is BcdType bcd)
          return this.Coerce(new IrConstantFloat(IrType.F80, value), PbType.Ext, bcd);
        return new IrConstantFloat(MapType(type), value);
      }
      case NamedConstantExpr nc:
        return this.LowerNamedConstant(nc);
      case NameExpr or MemberExpr or PtrDerefExpr when this._model.TypeOf(expr) is PointerType:
        return this.PointerDword(expr);
      case NameExpr name:
        return this.LowerNameRead(name);
      case UnaryExpr u:
        return this.LowerUnary(u);
      case BinaryExpr b:
        return this.LowerBinary(b);
      case CallOrIndexExpr indexed when this._model.VariableBindings.TryGetValue(indexed, out var s) && s.Type is ArrayType:
        var (address, element) = this.ElementDataAddress(indexed);
        return this._b.Load(MapType(element), address);
      case CallOrIndexExpr intr when this._model.IntrinsicBindings.TryGetValue(intr, out var info):
        return this.LowerIntrinsic(intr, info.Name);
      case CallOrIndexExpr call:
        return this.LowerCallExpr(call);
      case MemberExpr member:
        var (memberAddr, memberType) = this.MemberLValue(member);
        return this._b.Load(MapType(memberType), memberAddr);
      case IndexExpr { Target: MemberExpr } fieldElement when this._model.TypeOf(fieldElement) is ScalarType fieldScalar:
        return this._b.Load(MapType(fieldScalar), this.FieldElementAddress(fieldElement, fieldScalar));
      // @p / @p[i] as a value. A record target has no single value to load - only its fields do, and
      // those arrive here as a MemberExpr - so it declines rather than reading the first word of one.
      case PtrDerefExpr deref when this._model.TypeOf(deref) is ScalarType target:
        return this._b.Load(MapType(target), this.DerefAddress(deref));
      // IIF(c, a, b) - a ternary, and a BRANCHING one rather than a select: PowerBASIC evaluates only
      // the arm it takes, so an untaken IIF(n <> 0, x \\ n, 0) must not divide. The result travels
      // through a frame slot rather than a phi because that is how every value in this lowering
      // crosses a block boundary; the SSA construction pass promotes it out again.
      case IfExpr ternary: {
        var ternaryType = this._model.TypeOf(ternary);
        var slot = this._entry.InsertAt(this._entryAllocaCount++,
          new IrAlloca(MapType(ternaryType)) { Name = "iif" });
        var whenTrue = this.NewBlock("iif.true");
        var whenFalse = this.NewBlock("iif.false");
        var done = this.NewBlock("iif.done");
        this._b.CondBr(this.LowerCondition(ternary.Condition), whenTrue, whenFalse);

        this._b.Position(whenTrue);
        this._b.Store(this.Coerce(this.LowerExpr(ternary.WhenTrue),
          this._model.TypeOf(ternary.WhenTrue), ternaryType), slot);
        this._b.Br(done);

        this._b.Position(whenFalse);
        this._b.Store(this.Coerce(this.LowerExpr(ternary.WhenFalse),
          this._model.TypeOf(ternary.WhenFalse), ternaryType), slot);
        this._b.Br(done);

        this._b.Position(done);
        return this._b.Load(MapType(ternaryType), slot);
      }
      // A lambda in a NUMERIC position is its far code pointer and nothing else: the thunk's offset
      // paired with CS, which is what CODEPTR32 of a named procedure answers with and what CALL DWORD
      // can reach. The environment half of the closure has nowhere to go in a DWORD and is dropped -
      // the direct emitter drops it here too, which is why only a NON-capturing lambda may be written
      // this way and why a capturing one declines instead.
      case LambdaExpr numericLambda when this._model.LambdaProcs.TryGetValue(numericLambda, out var lifted):
        return this.LowerLambdaCodePointer(lifted, this._model.TypeOf(expr));
      default:
        throw new IrLoweringException($"unsupported expression: {expr.GetType().Name}");
    }
  }

  /// <summary>
  /// A <c>%</c> equate, which holds an INTEGER whatever the expression that defined it looked like.
  /// Genuine PBC 3.50 rejects a fractional one outright - <c>%A = 3.75</c> is
  /// <c>Error 427: Integer constant expected</c> - and folds the ones it accepts to their integral
  /// value: <c>%B = 1 / 3</c> compiles and prints <c>0</c>.
  ///
  /// <para>
  /// This used to carry the folder's floating value through whenever it had one, which disagreed with
  /// the direct emitter (it has always read <c>AsInteger</c>) on exactly the programs the real
  /// compiler will not accept - <c>PRINT %B</c> was <c>.333333333333333</c> routed and <c>0</c>
  /// directly. Being a superset is fine; being TWO supersets in one compiler is not.
  /// </para>
  /// </summary>
  private IrValue LowerNamedConstant(NamedConstantExpr nc) {
    if (!this._model.Equates.TryGetValue(nc.Name, out var value))
      throw new IrLoweringException($"unknown equate {nc.Name}");
    if (!value.IsNumeric)
      throw new IrLoweringException("non-numeric equate");
    var ty = MapType(this._model.TypeOf(nc));
    return ty.IsFloat ? new IrConstantFloat(ty, value.AsInteger) : new IrConstantInt(ty, value.AsInteger);
  }

  private IrValue LowerNameRead(NameExpr name) {
    // a parameterless FUNCTION is called by naming it - "PRINT Counter%" is a call, not a read
    if (HirDirectCallBuilder.TryBuild(this._model, name, [], out var directCall, out _)) {
      if (this._procMap is null || !this._procMap.TryGetValue(directCall.Target, out var callee))
        throw new IrLoweringException($"call to {directCall.Target.Name} outside the modelled subset");
      if (!directCall.IsFunction)
        throw new IrLoweringException("SUB used in expression position");
      return this.EmitCall(callee, directCall);
    }
    if (!this._model.VariableBindings.TryGetValue(name, out var symbol))
      return this.LowerErrorPseudoVariable(name.Name)
        ?? this.LowerNullaryIntrinsicName(name)
        ?? throw new IrLoweringException($"unbound name {name.Name}");
    return this._b.Load(MapType(symbol.Type), this.SlotFor(symbol));
  }

  /// <summary>
  /// The parameterless error intrinsics, which are reads of runtime cells rather than calls: ERR is
  /// the code of the last fault, ERL the last numeric line label to run, ERADR its address. They bind
  /// to no variable, so a handler naming one arrives here as an unbound name.
  ///
  /// ERDEV / ERDEV$ are deliberately absent: the direct emitter answers both with zero (there is no
  /// device-error reporting), and a stub that silently agrees is not worth having on this path.
  /// </summary>
  /// <summary>
  /// An intrinsic that takes no arguments and is written without parentheses. The binder does not
  /// turn a bare name into a call, so it reaches the lowering as an unbound name - the same route
  /// the error pseudo-variables take, and for the same reason.
  /// </summary>
  private IrValue? LowerNullaryIntrinsicName(NameExpr name) => name.Name.ToUpperInvariant() switch {
    // "FREEFILE: no arguments -> AX = the lowest unused file number" - it raises an I/O error itself
    // when all fifteen are taken, so there is nothing to check here
    "FREEFILE" => this._b.Call(IrType.I16, this.RuntimeFn("rt_freefile", IrType.I16)),
    // ERDEV is a DEVICE error code and this runtime has none: the direct emitter answers zero, and
    // agreeing explicitly is what routing being mandatory turns from a pointless stub into the only
    // way the program compiles. ERRCLEAR is the pending code and the cell cleared behind it.
    "ERDEV" => this.Coerce(new IrConstantInt(IrType.I16, 0), PbType.Integer, this._model.TypeOf(name)),
    "ERRCLEAR" => this.Coerce(this.LowerErrClear(), PbType.Integer, this._model.TypeOf(name)),
    // FRE written bare is FRE(0): the free string space (DosRuntime.Fre.cs)
    "FRE" => this.Coerce(this._b.Call(IrType.I32, this.RuntimeFn("rt_fre", IrType.I32, IrType.I16),
      new IrConstantInt(IrType.I16, 0)), PbType.Long, this._model.TypeOf(name)),
    "CSRLIN" => this._b.Call(IrType.I16, this.RuntimeFn("rt_csrlin", IrType.I16)),
    "CONSIN" => this._b.Call(IrType.I16, this.RuntimeFn("rt_consin", IrType.I16)),
    "INSTAT" => this._b.Call(IrType.I16, this.RuntimeFn("rt_instat", IrType.I16)),
    "CONSOUT" => this._b.Call(IrType.I16, this.RuntimeFn("rt_consout", IrType.I16)),
    // RND written without parentheses is the same routine RND(n) calls - one generator on one seed
    // cell, so a program that writes both spellings still draws ONE sequence. It answers on the x87
    // and is taken at DOUBLE width, exactly as LowerRnd takes it.
    "RND" => this.Coerce(this._b.Call(IrType.F64, this.RuntimeFn("rt_rnd", IrType.F64)),
      PbType.Double, this._model.TypeOf(name)),
    // TIMER: seconds since midnight off the BIOS tick counter. The value is a clock reading rather
    // than an arithmetic result, so taking it at DOUBLE and narrowing to the intrinsic's declared
    // SINGLE is the same answer the direct emitter's FSTP of ST0 into a SINGLE cell gives.
    "TIMER" => this.Coerce(this._b.Call(IrType.F64, this.RuntimeFn("rt_timer", IrType.F64)),
      PbType.Double, this._model.TypeOf(name)),
    _ => null,
  };

  /// <summary>
  /// Whether an error keeps its line for ERL. In Microsoft BASIC ERL is the line of the error, whatever
  /// numbered lines the handler runs through before it asks. For the Borland line that has not been measured,
  /// and ERL stays the last numbered line that ran.
  /// </summary>
  internal static bool LatchesErrorLine(SemanticModel model)
    => model.EffectiveDialect.Family() == DialectFamily.Microsoft;

  private IrValue? LowerErrorPseudoVariable(string name) {
    if (this._module is null)
      return null;
    var (cell, type) = name.ToUpperInvariant() switch {
      "ERR" => ("rt_err", IrType.I16),
      "ERL" => (LatchesErrorLine(this._model) ? "rt_eerl" : "rt_erl", IrType.I16),
      "ERADR" => ("rt_eresume", IrType.I16),
      _ => (null, IrType.I16),
    };
    if (cell is null)
      return null;
    var read = this._b.Load(type, this.RuntimeCell(cell, type));
    // ERL is a LONG in PB even though the runtime keeps a word - the direct emitter widens with CWD
    return name.Equals("ERL", StringComparison.OrdinalIgnoreCase) ? this._b.SExt(read, IrType.I32) : read;
  }

  /// <summary>
  /// One of the runtime's own data cells as an IR global, named exactly as the runtime labels it so
  /// the back end's data-cell bridge resolves it to the very storage the direct emitter uses. The
  /// error triple was the first of them and gave this its old name; the random seed, the segment
  /// registers and the array-primitive parameter block all reach the same storage the same way.
  /// </summary>
  /// <summary>A graphics coordinate: an INTEGER, which is the width the runtime's cells and registers hold.</summary>
  private IrValue GraphicsWord(Expression e)
    => this.Coerce(this.LowerExpr(e), this._model.TypeOf(e), PbType.Integer);

  // The raster ABI uses viewport-pixel words. Only modules that use WINDOW
  // need the real-coordinate transform; leave ordinary pixel proofs intact.
  private IrValue GraphicsCoordinate(Expression e, int axis, bool isStep = false, IrValue? origin = null)
    => !this._usesGraphicsWindow && !isStep ? this.GraphicsWord(e)
      : this.MapGraphicsCoordinate(this.GraphicsLogicalCoordinate(e, axis, isStep, origin), axis);

  private IrValue GraphicsLogicalCoordinate(Expression e, int axis, bool isStep, IrValue? origin = null) {
    var offset = this.Coerce(this.LowerExpr(e), this._model.TypeOf(e), PbType.Double);
    if (!isStep)
      return offset;
    origin ??= this._b.Call(IrType.F64, this.RuntimeFn("rt_point_cursor", IrType.F64, IrType.I16),
      new IrConstantInt(IrType.I16, axis + 2));
    return this._b.Binary(IrBinaryOp.FAdd, origin, offset);
  }

  private IrValue MapGraphicsCoordinate(IrValue value, int axis)
    => this._b.Call(IrType.I16, this.RuntimeFn("rt_window_map", IrType.I16, IrType.F64, IrType.I16),
      value, new IrConstantInt(IrType.I16, axis));

  private void GraphicsForgetDrawCursor() {
    if (this._usesGraphicsWindow)
      this._b.Store(new IrConstantInt(IrType.I16, 0), this.RuntimeCell("rt_window_draw_pending", IrType.I16));
  }

  private void GraphicsSnapshotDrawCursor() {
    if (!this._usesGraphicsWindow)
      return;
    var pending = this.RuntimeCell("rt_window_draw_pending", IrType.I16);
    var first = this._b.Cmp(IrCmpPred.Eq, this._b.Load(IrType.I16, pending), new IrConstantInt(IrType.I16, 0));
    foreach (var (cursor, saved) in new[] {
      ("rt_gx1", "rt_window_draw_x"), ("rt_gy1", "rt_window_draw_y"),
    }) {
      var cell = this.RuntimeCell(saved, IrType.I16);
      this._b.Store(this._b.Select(first, this._b.Load(IrType.I16, this.RuntimeCell(cursor, IrType.I16)),
        this._b.Load(IrType.I16, cell)), cell);
    }
    this._b.Store(new IrConstantInt(IrType.I16, 1), pending);
  }

  private void GraphicsResumeLogicalCursor() {
    if (!this._usesGraphicsWindow)
      return;
    var pending = this.RuntimeCell("rt_window_draw_pending", IrType.I16);
    var hasDraw = this._b.Cmp(IrCmpPred.Ne, this._b.Load(IrType.I16, pending), new IrConstantInt(IrType.I16, 0));
    var hasWindow = this._b.Cmp(IrCmpPred.Ne, this._b.Load(IrType.I8, this.RuntimeCell("rt_window_active", IrType.I8)),
      new IrConstantInt(IrType.I8, 0));
    var restore = this._b.And(hasDraw, hasWindow);
    foreach (var (cursor, saved) in new[] {
      ("rt_gx1", "rt_window_draw_x"), ("rt_gy1", "rt_window_draw_y"),
    }) {
      var cell = this.RuntimeCell(cursor, IrType.I16);
      this._b.Store(this._b.Select(restore, this._b.Load(IrType.I16, this.RuntimeCell(saved, IrType.I16)),
        this._b.Load(IrType.I16, cell)), cell);
    }
    this.GraphicsForgetDrawCursor();
  }

  /// <summary>One of CIRCLE's optional angles as a double, or the default that makes the arc a whole circle.</summary>
  private void GraphicsAngle(Expression? value, string cell, double fallback)
    => this._b.Store(
      value is null
        ? new IrConstantFloat(IrType.F64, fallback)
        : this.Coerce(this.LowerExpr(value), this._model.TypeOf(value), PbType.Double),
      this.RuntimeCell(cell, IrType.F64));

  private IrGlobalVariable RuntimeCell(string name, IrType type) {
    if (this._module is null)
      throw new IrLoweringException($"{name} requires whole-module lowering");
    return this._module.FindGlobal(name)
      ?? this._module.AddGlobal(new IrGlobalVariable(name, type) { IsZeroInitialized = true });
  }

  /// <summary>Lowers a pure numeric intrinsic that needs no runtime (ABS, SGN); declines the rest.</summary>
  private IrValue LowerIntrinsic(CallOrIndexExpr call, string name) {
    if (Intrinsics.IsBitIntrinsic(name))
      return this.LowerBitIntrinsic(call, name);
    if (Intrinsics.IsWideRecordConversion(name))
      return this.LowerWideRecordConversion(call, name.ToUpperInvariant());
    if (name.Equals("INSTR", StringComparison.OrdinalIgnoreCase))
      return this.LowerInstr(call);
    // VERIFY(s$, set$) / VERIFY(start%, s$, set$): the first character NOT in the set. The set is the
    // last argument, written plainly - VERIFY is a set scan by definition and needs no ANY to say so
    if (name.Equals("VERIFY", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count is 2 or 3)
      return this.Coerce(this.LowerScanSet(call, call.Arguments[^1], nonMember: true),
        PbType.Long, this._model.TypeOf(call));
    // TALLY(main$, match$) / TALLY(main$, ANY set$): how many times the match occurs
    if (name.Equals("TALLY", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 2) {
      var tallyMain = this.LowerStringExpr(call.Arguments[0]);            // main first, as the direct emitter evaluates it
      var (tallyMatch, tallyIsSet) = this.MatchOperand(call.Arguments[1]);
      return this.Coerce(this._b.Call(IrType.I32,
        this.RuntimeFn(tallyIsSet ? "rt_str_tally_any" : "rt_str_tally", IrType.I32, IrType.Ptr, IrType.Ptr),
        tallyMain, tallyMatch), PbType.Long, this._model.TypeOf(call));
    }
    if (name.Equals("LBOUND", StringComparison.OrdinalIgnoreCase) || name.Equals("UBOUND", StringComparison.OrdinalIgnoreCase))
      return this.LowerArrayBound(call, name.Equals("UBOUND", StringComparison.OrdinalIgnoreCase));
    // MIN/MAX take two to sixteen arguments, so they are answered before the single-argument check
    // below. The string spellings MIN$/MAX$ are not these - they go through the string path.
    if (name.TrimEnd('%', '&', '!', '#', '?').ToUpperInvariant() is "MIN" or "MAX")
      return this.LowerMinMax(call, name.StartsWith("MAX", StringComparison.OrdinalIgnoreCase));
    // ASC takes one argument or two - ASC(s$, i) is the i-th character - so it is answered before
    // the single-argument check, the same way LBOUND and MIN/MAX are above.
    if (name.ToUpperInvariant() is "ASC" or "ASCII")
      return this.LowerAsc(call);
    // RND(a, z) is a LONG in [a, z], a different routine from the bare RND's fraction - answered
    // here because it takes two arguments and the check below allows one.
    if (name.Equals("RND", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 2)
      return this.Coerce(
        this._b.Call(IrType.I32, this.RuntimeFn("rt_rnd_range", IrType.I32, IrType.I32, IrType.I32),
          this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), PbType.Long),
          this.Coerce(this.LowerExpr(call.Arguments[1]), this._model.TypeOf(call.Arguments[1]), PbType.Long)),
        PbType.Long, this._model.TypeOf(call));
    // the CV family takes an optional starting offset, so it is answered here for the same reason
    if (name.ToUpperInvariant() is "CVI" or "CVBYT" or "CVWRD" or "CVL" or "CVDWD" or "CVS" or "CVD" or "CVE"
        && call.Arguments.Count == 2)
      return name.ToUpperInvariant() switch {
        "CVI" => this.LowerCv(call, "rt_str_cvi", IrType.I16, 2),
        "CVBYT" => this.LowerCv(call, "rt_str_cvbyt", IrType.U16, 1),
        "CVWRD" => this.LowerCv(call, "rt_str_cvwrd", IrType.U16, 2),
        "CVL" => this.LowerCv(call, "rt_str_cvl", IrType.I32, 4),
        "CVDWD" => this.LowerCv(call, "rt_str_cvdwd", IrType.U32, 4),
        "CVS" => this.LowerCv(call, "rt_str_cvs", IrType.F32, 4),
        "CVD" => this.LowerCv(call, "rt_str_cvd", IrType.F64, 8),
        _ => this.LowerCv(call, "rt_str_cve", IrType.F80, 10),
      };
    // PEEK takes one argument or two - PEEK(offset) and the pb36 PEEK(seg:offset) - so it is answered
    // ahead of the one-argument guard rather than inside it
    if (name.Equals("PEEK", StringComparison.OrdinalIgnoreCase))
      return this.LowerPeek(call, "rt_peek", IrType.I16);
    if (name.Equals("PEEKI", StringComparison.OrdinalIgnoreCase))
      return this.LowerPeek(call, "rt_peeki", IrType.I16);
    if (name.Equals("PEEKL", StringComparison.OrdinalIgnoreCase))
      return this.LowerPeek(call, "rt_peekl", IrType.I32);
    if (name.Equals("BIT", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 2)
      return this.LowerBit(call);
    // VARSEG / STRSEG / CODESEG: a segment, not a value read out of the variable - the operand is
    // NEVER evaluated, which is the point of asking. STRSEG is the string heap's own cell; the other
    // two are registers the IR cannot name and so are answered by a routine.
    // VARPTR(x): the OFFSET half of the same address VARPTR32 forms, which on a NEAR target is the
    // whole pointer - so this is AddressOfStorage read as a number rather than as a place, and the
    // segment it belongs to is the one VARSEG answers beside it. The operand is addressed, never
    // loaded: VARPTR of a string names the handle's cell, not the characters.
    if (name.Equals("VARPTR", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1)
      return this.Coerce(
        this.OffsetOf(this.AddressOfStorage(call.Arguments[0])),
        PbType.Word, this._model.TypeOf(call));
    if (name.Equals("VARSEG", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1)
      return this.Coerce(this.SegmentOfStorage(call.Arguments[0]), PbType.Integer, this._model.TypeOf(call));
    // CODEPTR / CODEPTR32 of a LABEL. A label is a block here rather than a value, so the address is
    // the blockaddress the ON ERROR handler is already named by; CODEPTR32 pairs it with CS in the
    // high word, which is what the direct emitter writes and what makes the two paths store the same
    // 32-bit number in the program's own DWORD.
    //
    // Of a PROCEDURE it declines. The direct emitter answers with a FAR ENTRY THUNK it synthesizes
    // beside the procedure - a near proc reached through a far call - and the IR has no such thing to
    // point at; a near entry offset would be a different address wearing the same name.
    if (name.ToUpperInvariant() is "CODEPTR" or "CODEPTR32" && call.Arguments is [NameExpr labelRef]
        && this._model.LabelBindings.TryGetValue(labelRef, out var labelName)) {
      if (!this._labels.TryGetValue(labelName, out var block))
        throw new IrLoweringException($"{name} of an unknown label {labelName}");
      var offset = this._b.Cast(IrCastOp.PtrToInt, new IrBlockAddress(block), IrType.U16);
      if (name.Equals("CODEPTR", StringComparison.OrdinalIgnoreCase))
        return this.Coerce(offset, PbType.Word, this._model.TypeOf(call));
      var segment = this._b.Shl(
        this._b.ZExt(this._b.Call(IrType.I16, this.RuntimeFn("rt_codeseg", IrType.I16)), IrType.U32),
        new IrConstantInt(IrType.U32, 16));
      return this.Coerce(this._b.Or(segment, this._b.ZExt(offset, IrType.U32)),
        PbType.Dword, this._model.TypeOf(call));
    }
    // ...and of a PROCEDURE. The selector has always been able to name one - PtrToInt of an IrFunction
    // becomes MOperand.LabelRef, which the emitter resolves through the same callee lookup a CALL
    // uses - so the only thing missing was saying so here. It was 15 declines over the SVGA corpus,
    // each taking a module body.
    //
    // The two spellings answer with DIFFERENT addresses, and must. CODEPTR is the procedure's own
    // entry, which is what a NEAR transfer needs. CODEPTR32 is a far pointer, and the only thing a FAR
    // call may land on is the entry THUNK: a near procedure's RET pops one word where the far call
    // pushed two. Answering both with the procedure's own label produced a number that looked right
    // and returned to nowhere the moment CALL DWORD used it - and it disagreed with the direct
    // emitter, which has always synthesized the thunk here.
    if (name.ToUpperInvariant() is "CODEPTR" or "CODEPTR32" && call.Arguments is [NameExpr procRef]
        && this._model.CallBindings.TryGetValue(procRef, out var codeProc)
        && this._procMap is not null && this._procMap.TryGetValue(codeProc, out var codeFn)) {
      if (name.Equals("CODEPTR", StringComparison.OrdinalIgnoreCase))
        return this.Coerce(this._b.Cast(IrCastOp.PtrToInt, codeFn, IrType.U16),
          PbType.Word, this._model.TypeOf(call));
      var entry = this._b.Cast(IrCastOp.PtrToInt, new IrFarEntry(codeFn), IrType.U16);
      var codeSegment = this._b.Shl(
        this._b.ZExt(this._b.Call(IrType.I16, this.RuntimeFn("rt_codeseg", IrType.I16)), IrType.U32),
        new IrConstantInt(IrType.U32, 16));
      return this.Coerce(this._b.Or(codeSegment, this._b.ZExt(entry, IrType.U32)),
        PbType.Dword, this._model.TypeOf(call));
    }
    if (name.Equals("CODESEG", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1)
      return this.Coerce(this._b.Call(IrType.I16, this.RuntimeFn("rt_codeseg", IrType.I16)),
        PbType.Integer, this._model.TypeOf(call));
    // STRPTR: the offset of a string's CHARACTERS in the heap, which is what rt_strptr answers from
    // the handle. Its segment is rt_strseg, which STRSEG gives separately - the pair is how a program
    // reaches the bytes without the runtime copying them. Declining it cost 19 module bodies.
    if (name.Equals("STRPTR", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1
        && this._model.TypeOf(call.Arguments[0]) is StringType or FlexType)
      return this.Coerce(this.StringDataOffset(call.Arguments[0]), PbType.Word, this._model.TypeOf(call));
    // STRPTR32 pairs that offset with the heap segment, exactly as CODEPTR32 pairs a code offset with
    // CS - one DWORD naming the characters, which is what a program POKEs through.
    if (name.Equals("STRPTR32", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1
        && this._model.TypeOf(call.Arguments[0]) is StringType or FlexType)
      return this.Coerce(
        this.FarValue(this.StringDataOffset(call.Arguments[0]),
          this._b.Load(IrType.I16, this.RuntimeCell("rt_strseg", IrType.I16))),
        PbType.Dword, this._model.TypeOf(call));
    if (name.Equals("STRSEG", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1)
      return this.Coerce(this._b.Load(IrType.I16, this.RuntimeCell("rt_strseg", IrType.I16)),
        PbType.Integer, this._model.TypeOf(call));
    // INP(port) - the read half of OUT, and the same bargain: a named call, because a port read is
    // whatever a hosted target says it is. The byte comes back zero-extended, which is what makes
    // INP answer an INTEGER rather than a value that depends on what ran before it.
    if (name.Equals("INP", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1)
      return this.Coerce(
        this._b.Call(IrType.I16, this.RuntimeFn("rt_inp", IrType.I16, IrType.I16),
          this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), PbType.Integer)),
        PbType.Integer, this._model.TypeOf(call));
    if (name.Equals("REG", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1)
      return this._b.Call(IrType.I16, this.RuntimeFn("rt_reg_get", IrType.I16, IrType.I16),
        this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), PbType.Integer));
    // PLAY(n) asks how much of the tune is still queued, and this runtime has no queue - so the
    // answer is nought whatever is asked, which is what the direct emitter emits too. The ARGUMENT is
    // still evaluated: it may have side effects, and dropping those would be a difference between the
    // paths rather than a shared limitation.
    if (name.Equals("PLAY", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1) {
      _ = this.LowerExpr(call.Arguments[0]);
      return this.Coerce(new IrConstantInt(IrType.I16, 0), PbType.Integer, this._model.TypeOf(call));
    }
    // FILEATTR(n, 1) is the mode the file was opened in and FILEATTR(n, 2) its DOS handle. The
    // attribute has to be WRITTEN DOWN, as it does on the direct path: the two answers come from
    // different places and there is nowhere to put a runtime choice between them.
    if (name.Equals("FILEATTR", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 2) {
      if (call.Arguments[1] is not IntegerLiteralExpr { Value: 1 or 2 } attribute)
        throw new IrLoweringException("FILEATTR attribute (1 = mode, 2 = DOS handle)");
      var handle = this.FileNum(call.Arguments[0]);
      var number = this.Coerce(handle, PbType.Long, PbType.Integer);
      if (attribute.Value == 2)
        return this.Coerce(
          this._b.Call(IrType.I16, this.RuntimeFn("rt_file_handle", IrType.I16, IrType.I16), number),
          PbType.Integer, this._model.TypeOf(call));

      // The mode table holds this runtime's OWN numbering - 0 INPUT, 1 OUTPUT, 2 APPEND, 3 RANDOM,
      // 4 BINARY - and the answer is the one BASIC gives: 1, 2, 8, 4, 32. The two orders differ,
      // which is the entire reason this is a translation and not a load; anything the table does not
      // name answers 32, exactly as the direct emitter's fallthrough does.
      var internalMode = this._b.Load(IrType.I16,
        this._b.Gep(this.RuntimeCell("rt_fmode", IrType.I16),
          this._b.Binary(IrBinaryOp.Mul, number, new IrConstantInt(IrType.I16, 2))));
      var answer = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I16) { Name = "fileattr" });
      var done = this.NewBlock("fileattr.done");
      this._b.Store(new IrConstantInt(IrType.I16, 32), answer);      // BINARY, and the fallthrough
      foreach (var (runtimeMode, basicMode) in new[] { (0, 1), (1, 2), (2, 8), (3, 4) }) {
        var hit = this.NewBlock("fileattr.is");
        var next = this.NewBlock("fileattr.next");
        this._b.CondBr(this._b.Cmp(IrCmpPred.Eq, internalMode, new IrConstantInt(IrType.I16, runtimeMode)), hit, next);
        this._b.Position(hit);
        this._b.Store(new IrConstantInt(IrType.I16, basicMode), answer);
        this._b.Br(done);
        this._b.Position(next);
      }
      this._b.Br(done);
      this._b.Position(done);
      return this.Coerce(this._b.Load(IrType.I16, answer), PbType.Integer, this._model.TypeOf(call));
    }
    // SCREEN(row, col [, attribute]) reads the TEXT page back - the character at that cell, or its
    // colour attribute when the third argument is a non-zero constant. It is a far load rather than a
    // call because there is nothing to call: the direct emitter computes the same offset into B800h
    // inline, and the page is ordinary memory this back end can already name.
    if (name.Equals("SCREEN", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count is 2 or 3) {
      var row = this.GraphicsWord(call.Arguments[0]);
      var col = this.GraphicsWord(call.Arguments[1]);
      // (row - 1) * 160 + (col - 1) * 2, eighty columns of two bytes each
      var offset = this._b.Binary(IrBinaryOp.Add,
        this._b.Binary(IrBinaryOp.Mul, this._b.Binary(IrBinaryOp.Sub, row, new IrConstantInt(IrType.I16, 1)),
          new IrConstantInt(IrType.I16, 160)),
        this._b.Binary(IrBinaryOp.Mul, this._b.Binary(IrBinaryOp.Sub, col, new IrConstantInt(IrType.I16, 1)),
          new IrConstantInt(IrType.I16, 2)));
      var page = this._b.ZExt(this._b.Load(IrType.I8, this.RuntimeCell("rt_graphics_page", IrType.I8)), IrType.I16);
      offset = this._b.Binary(IrBinaryOp.Add, offset,
        this._b.Binary(IrBinaryOp.Mul, page, new IrConstantInt(IrType.I16, 4096)));
      // the attribute sits in the byte AFTER the character. Only a constant selects it, which is what
      // the direct emitter accepts too - it folds the argument and adds one when it is not zero.
      if (call.Arguments.Count == 3) {
        if (call.Arguments[2] is not IntegerLiteralExpr wantsAttribute)
          throw new IrLoweringException("SCREEN with a non-constant attribute selector");
        if (wantsAttribute.Value != 0)
          offset = this._b.Binary(IrBinaryOp.Add, offset, new IrConstantInt(IrType.I16, 1));
      }
      return this.Coerce(
        this._b.ZExt(this._b.Load(IrType.I8,
          this._b.FarPtr(new IrConstantInt(IrType.I16, unchecked((short)0xB800)), offset)), IrType.I16),
        PbType.Integer, this._model.TypeOf(call));
    }
    // PMAP and POINT(selector) share the real-valued inverse transform.
    if (name.Equals("PMAP", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 2)
      return this.Coerce(this._b.Call(IrType.F64,
          this.RuntimeFn("rt_pmap", IrType.F64, IrType.F64, IrType.I16),
          this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), PbType.Double),
          this.GraphicsWord(call.Arguments[1])), PbType.Double, this._model.TypeOf(call));
    if (name.Equals("POINT", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1)
      return this.Coerce(this._b.Call(IrType.F64, this.RuntimeFn("rt_point_cursor", IrType.F64, IrType.I16),
          this.GraphicsWord(call.Arguments[0])), PbType.Double, this._model.TypeOf(call));
    // POINT(x, y) reads a pixel back, and takes its pair in the same registers PSET writes with.
    if (name.Equals("POINT", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 2)
      return this.Coerce(
        this._b.Call(IrType.I32, this.RuntimeFn("rt_point", IrType.I32, IrType.I16, IrType.I16),
          this.GraphicsCoordinate(call.Arguments[0], 0), this.GraphicsCoordinate(call.Arguments[1], 1)),
        PbType.Long, this._model.TypeOf(call));
    // ROUND takes an optional decimal PLACE COUNT, so it is settled before the one-argument gate
    // rather than inside the switch behind it - the second spelling is the same intrinsic.
    if (name.Equals("ROUND", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count is 1 or 2)
      return this.LowerRound(call);
    if (call.Arguments.Count != 1)
      throw new IrLoweringException($"intrinsic {name} with {call.Arguments.Count} arguments");
    return name.ToUpperInvariant() switch {
      "ABS" => this.LowerAbs(call),
      "SGN" => this.LowerSgn(call),
      "FIX" => this.LowerFix(call),
      "INT" => this.LowerInt(call),
      "CEIL" => this.LowerCeil(call),
      "FRAC" => this.LowerFrac(call),
      "CDBL" or "CSNG" or "CEXT" => this.LowerConvert(call),
      // CINT/CLNG and the unsigned spellings are the ordinary assignment conversion written out: the
      // result type carries the width, and Coerce rounds into it
      "CINT" or "CBYT" or "CWRD" or "CLNG" or "CDWD" or "CQUD" => this.LowerConvert(call),
      // CFIX and CBCD are conversions to the FIX and BCD types, and nothing more: the binder types
      // them so, and Coerce already knows what those cells hold. CFIX rounding to pbvFixDigits
      // decimals is not a separate step here - it is what storing into a FIX means.
      "CFIX" or "CBCD" => this.LowerConvert(call),
      "LEN" => this.LowerLen(call),
      "ASC" => this.LowerAsc(call),
      "VAL" => this.LowerVal(call),
      "CVI" => this.LowerCv(call, "rt_str_cvi", IrType.I16, 2),
      "CVBYT" => this.LowerCv(call, "rt_str_cvbyt", IrType.U16, 1),
      "CVWRD" => this.LowerCv(call, "rt_str_cvwrd", IrType.U16, 2),
      "CVL" => this.LowerCv(call, "rt_str_cvl", IrType.I32, 4),
      "CVDWD" => this.LowerCv(call, "rt_str_cvdwd", IrType.U32, 4),
      "CVS" => this.LowerCv(call, "rt_str_cvs", IrType.F32, 4),
      "CVD" => this.LowerCv(call, "rt_str_cvd", IrType.F64, 8),
      "CVE" => this.LowerCv(call, "rt_str_cve", IrType.F80, 10),
      "POS" => this.LowerPos(call),
      "LPOS" => this.LowerLPos(call),
      // RND and RND(n): the next value in [0, 1). A reseed argument is EVALUATED and then dropped,
      // which is what the direct emitter does with it - the reseed semantics are not modelled on
      // either path, and evaluating it keeps any side effect it carries.
      "RND" => this.LowerRnd(call),
      // SIZEOF is answered at COMPILE time from the argument's type - the operand is never
      // evaluated, which is the whole point of asking. A dynamic string reports the 2 bytes of its
      // handle rather than its contents, and a zero-size type still reports 1, both of which are the
      // direct emitter's own answers.
      "SIZEOF" => this.Coerce(
        new IrConstantInt(IrType.I16, Math.Max(this._model.TypeOf(call.Arguments[0]).Size, 1)),
        PbType.Integer, this._model.TypeOf(call)),
      "FREEFILE" => this._b.Call(IrType.I16, this.RuntimeFn("rt_freefile", IrType.I16)),
      "FRE" => this.LowerFre(call),
      "CSRLIN" => this._b.Call(IrType.I16, this.RuntimeFn("rt_csrlin", IrType.I16)),
      "CONSIN" => this._b.Call(IrType.I16, this.RuntimeFn("rt_consin", IrType.I16)),
      "INSTAT" => this._b.Call(IrType.I16, this.RuntimeFn("rt_instat", IrType.I16)),
      "CONSOUT" => this._b.Call(IrType.I16, this.RuntimeFn("rt_consout", IrType.I16)),
      // LOF(n) is the file's length, SEEK(n) where the next GET or PUT goes and LOC(n) the last record of
      // a RANDOM file, the 128-byte block of a sequential one (#1005) - all LONG, all reached by the
      // file number alone.
      "LOF" => this.Coerce(
        this._b.Call(IrType.I32, this.RuntimeFn("rt_file_length", IrType.I32, IrType.I32),
          this.FileNum(call.Arguments[0])), PbType.Long, this._model.TypeOf(call)),
      "SEEK" or "LOC" => this.Coerce(
        this._b.Call(IrType.I32, this.RuntimeFn(name.Equals("LOC", StringComparison.OrdinalIgnoreCase) ? "rt_file_loc" : "rt_file_pos", IrType.I32, IrType.I32),
          this.FileNum(call.Arguments[0])), PbType.Long, this._model.TypeOf(call)),
      // EOF(n): the file number in, PB's -1/0 truth out - the runtime answers in the same shape the
      // direct emitter's callers expect, so there is nothing to normalise here
      "EOF" => this._b.Call(IrType.I16, this.RuntimeFn("rt_eof", IrType.I16, IrType.I16),
        this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), PbType.Integer)),
      "SQR" => this.LowerMath(call, "sqrt"),
      "SIN" => this.LowerMath(call, "sin"),
      "COS" => this.LowerMath(call, "cos"),
      "EXP" => this.LowerMath(call, "exp"),
      "LOG" => this.LowerMath(call, "log"),
      "TAN" => this.LowerMath(call, "tan"),
      "ATN" => this.LowerMath(call, "atan"),
      // ...and the based ones, which the selector has always known how to emit - FYL2X against a
      // different loaded constant, and the same rt_pow2 with a different multiplier in front of it.
      // Only the mapping from the source name was missing.
      "LOG2" => this.LowerMath(call, "log2"),
      "LOG10" => this.LowerMath(call, "log10"),
      "EXP2" => this.LowerMath(call, "exp2"),
      "EXP10" => this.LowerMath(call, "exp10"),
      // ERDEV / ERDEV$ report a DEVICE error, and this runtime has no device-error reporting: the
      // direct emitter answers both with zero and nothing else exists to answer with. Agreeing
      // explicitly is not the stub it would have been when there was a fallback - with routing
      // mandatory, declining means the program does not compile at all.
      "ERDEV" => this.Coerce(new IrConstantInt(IrType.I16, 0), PbType.Integer, this._model.TypeOf(call)),
      // ERRCLEAR yields the pending error code and clears it - the read and the write of one runtime
      // cell, in that order, which is exactly what the direct emitter emits.
      "ERRCLEAR" => this.LowerErrClear(),
      // SETMEM resizes the string heap, which is not modelled on either path: the direct emitter
      // evaluates the argument for its effects and answers a large stable figure. The argument still
      // has to be evaluated - a call inside it happens.
      "SETMEM" => this.LowerSetMem(call),
      // VARPTR32 / STRPTR32 pair an offset with its segment in one DWORD, which is what CODEPTR32
      // does for code. The halves already exist: VARPTR's address and VARSEG's segment for the
      // first, and STRPTR's heap offset with rt_strseg for the second.
      "VARPTR32" when this.IsFlat => this.Coerce(
        this._b.Cast(IrCastOp.PtrToInt, this.AddressOfStorage(call.Arguments[0]), IrType.U32),
        PbType.Dword, this._model.TypeOf(call)),
      "VARPTR32" => this.Coerce(
        this.FarValue(this.OffsetOf(this.AddressOfStorage(call.Arguments[0])),
          this.SegmentOfStorage(call.Arguments[0])),
        PbType.Dword, this._model.TypeOf(call)),
      // STRPTR32 is deliberately absent. Its halves exist - STRPTR's heap offset and rt_strseg - but
      // every string READ here yields an owned copy, so STRPTR(s) and STRPTR32(s) would name two
      // different copies at two different offsets where the direct emitter names the variable's own
      // handle twice. Each answer would be valid for its own copy and the two would not agree, which
      // is a quieter wrong than a decline.
      _ => throw new IrLoweringException($"intrinsic {name}"),
    };
  }

  /// <summary>
  /// <c>POS(n)</c>: the current print column, which the runtime keeps in <c>rt_col</c> and counts
  /// from zero while BASIC counts from one - so it is that cell plus one, exactly as the direct
  /// emitter reads it. The argument is lowered and discarded, because PowerBASIC ignores its value
  /// but a call inside it still has to happen.
  /// </summary>
  private IrValue LowerRnd(CallOrIndexExpr call) {
    foreach (var argument in call.Arguments)
      this.LowerExpr(argument);                       // evaluated for its effects, then dropped
    return this.Coerce(this._b.Call(IrType.F64, this.RuntimeFn("rt_rnd", IrType.F64)),
      PbType.Double, this._model.TypeOf(call));
  }

  /// <summary>
  /// The heap offset of a string's characters, asked of the handle the ARGUMENT already holds.
  ///
  /// <para>
  /// Reading a string variable normally yields an owned copy, and for every routine that consumes one
  /// that is exactly right. <c>rt_strptr</c> consumes nothing - it reads the descriptor and returns -
  /// so a copy would be both a wrong answer and a leak: the offset named a duplicate the program
  /// cannot reach any other way, and nothing ever freed it. A plain variable therefore hands over its
  /// own handle, and an EXPRESSION, which has no other storage to name, keeps the copy and frees it
  /// once the offset is out.
  /// </para>
  /// </summary>
  private IrValue StringDataOffset(Expression e) {
    if (e is NameExpr && this._model.VariableBindings.TryGetValue(e, out var owner) && owner.Type is StringType)
      return this._b.Call(IrType.I16, this.RuntimeFn("rt_str_ptr", IrType.I16, IrType.Ptr),
        this._b.Load(IrType.Ptr, this.SlotFor(owner)));
    var temporary = this.LowerStringExpr(e);
    var offset = this._b.Call(IrType.I16, this.RuntimeFn("rt_str_ptr", IrType.I16, IrType.Ptr), temporary);
    this._b.Call(IrType.Void, this.RuntimeFn("rt_str_free", IrType.Void, IrType.Ptr), temporary);
    return offset;
  }

  /// <summary>A segment and an offset as the one DWORD a far pointer is - segment high, offset low.</summary>
  private IrValue FarValue(IrValue offset, IrValue segment)
    => this._b.Or(
      this._b.Shl(this._b.ZExt(segment, IrType.U32), new IrConstantInt(IrType.U32, 16)),
      this._b.ZExt(offset, IrType.U32));

  /// <summary>
  /// <c>ERRCLEAR</c>: the pending error code, and the cell cleared behind it. The read comes first
  /// and the answer is what it read - writing first would answer zero, always.
  /// </summary>
  private IrValue LowerErrClear() {
    var cell = this.RuntimeCell("rt_err", IrType.I16);
    var pending = this._b.Load(IrType.I16, cell);
    this._b.Store(new IrConstantInt(IrType.I16, 0), cell);
    return pending;
  }

  /// <summary>
  /// <c>SETMEM(n)</c>: the string heap is not resizable on either path, so the argument is evaluated
  /// for whatever it does and the answer is the same large stable figure the direct emitter gives.
  /// </summary>
  private IrValue LowerSetMem(CallOrIndexExpr call) {
    foreach (var argument in call.Arguments)
      this.LowerExpr(argument);
    return this.Coerce(new IrConstantInt(IrType.I32, 0x7FFF), PbType.Long, this._model.TypeOf(call));
  }

  private IrValue LowerPos(CallOrIndexExpr call) => this.LowerColumn(call, "rt_col");

  /// <summary>
  /// <c>LPOS</c> is <c>POS</c> over the PRINTER's column instead of the screen's - a different cell
  /// and nothing else, which is why they share this. Both are one-based and both evaluate the
  /// argument they are handed and then ignore it, exactly as the direct emitter does.
  /// </summary>
  private IrValue LowerLPos(CallOrIndexExpr call) => this.LowerColumn(call, "rt_lcol");

  private IrValue LowerColumn(CallOrIndexExpr call, string cell) {
    if (this._module is null)
      throw new IrLoweringException("POS requires whole-module lowering");
    foreach (var argument in call.Arguments)
      this.LowerExpr(argument);
    var column = this._module.FindGlobal(cell)
      ?? this._module.AddGlobal(new IrGlobalVariable(cell, IrType.I16) { IsZeroInitialized = true });
    return this._b.Add(this._b.Load(IrType.I16, column), new IrConstantInt(IrType.I16, 1));
  }

  /// <summary>
  /// PEEK(offset) or PEEK(seg, offset): the byte at that address in DEF SEG's segment, zero-extended.
  ///
  /// <para>
  /// Only the byte-wide form lowers. PEEK's 2- and 4-byte relatives read a word and a dword through
  /// the same segment override and would each need their own routine; naming them here without
  /// providing one would turn a decline into a wrong answer.
  /// </para>
  /// </summary>
  private IrValue LowerPeek(CallOrIndexExpr call, string routine, IrType answer) {
    if (call.Arguments.Count is not (1 or 2))
      throw new IrLoweringException("intrinsic PEEK takes one or two arguments");
    var segment = call.Arguments.Count == 2 ? this.IntegerValue(call.Arguments[0]) : null;
    var offset = this.IntegerValue(call.Arguments[^1]);
    IrValue Read() => this._b.Call(answer, this.RuntimeFn(routine, answer, IrType.I16), offset);
    var value = segment is null ? Read() : this.InSegment(segment, Read);
    return this.Coerce(value, answer.Bits == 32 ? PbType.Long : PbType.Integer, this._model.TypeOf(call));
  }

  /// <summary>
  /// The pb36 segmented PEEK/POKE: <paramref name="access"/> runs with DEF SEG set to
  /// <paramref name="segment"/>, and the DEF SEG the program had is put back after it - so the
  /// <c>seg:offset</c> names a segment for that one access, and a later plain PEEK/POKE still uses the
  /// last explicit DEF SEG. Every operand is evaluated BEFORE the switch (the caller lowers them
  /// first), so a plain PEEK inside the offset or value reads the program's segment, not this one.
  /// The access stays the opaque runtime call the plain form uses, which is what keeps a read of video
  /// RAM or the BIOS tick counter from being cached or hoisted.
  /// </summary>
  private T InSegment<T>(IrValue segment, Func<T> access) {
    var cell = this.RuntimeCell("rt_defseg", IrType.I16);
    var saved = this._b.Load(IrType.I16, cell);
    this._b.Store(segment, cell);
    var result = access();
    this._b.Store(saved, cell);
    return result;
  }

  private void InSegment(IrValue segment, Action access)
    => this.InSegment(segment, () => { access(); return 0; });

  /// <summary>
  /// BIT(value, n): bit <c>n</c> of <c>value</c>, as 0 or 1.
  ///
  /// <para>
  /// The value is widened to a LONG first and the shift is LOGICAL, which together are what make
  /// BIT(x, 31) of a negative number answer 1 rather than smearing the sign down. That is the direct
  /// emitter's own shape - SHR DX / RCR AX around a loop, then AND AX, 1 - said in one operation
  /// instead of a loop.
  /// </para>
  /// <para>
  /// A shift count of 32 or more is answered ZERO rather than left to the back end. The emitter's
  /// loop shifts zeros in and lands on nothing; <c>lshr</c> by the width or beyond has no defined
  /// answer, so the two would agree only by luck.
  /// </para>
  /// <para>
  /// When the bit number is a LITERAL - which it nearly always is - that guard is decided HERE rather
  /// than emitted for constant folding to remove later. A pass is not always run: a function holding
  /// inline assembly or an error handler is skipped by the optimizer whole, and then what reaches the
  /// back end is a compare, a select, and a shift whose count is a widening CAST of a number rather
  /// than a number. That is what kept LOWLEVEL.BAS off the back end for the sake of <c>BIT(s, 2)</c>:
  /// a 32-bit shift is built one bit at a time from a count the selector can read, and it could not
  /// read this one. Lowering an answer nobody has to fold is cheaper than folding it everywhere.
  /// </para>
  /// </summary>
  private IrValue LowerBit(CallOrIndexExpr call) {
    if (this._model.TypeOf(call.Arguments[0]) is WideIntType wideValue)
      return this.LowerWideBit(call, wideValue);
    if (this._model.TypeOf(call.Arguments[0]) is ScalarType { IsFloat: false, ByteSize: 8 } quad && this.ExactIntegerText)
      return this.LowerQuadBit(call, quad);
    var value = this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), PbType.Long);
    var lowered = this.LowerExpr(call.Arguments[1]);
    if (lowered is IrConstantInt literal) {
      // the guard is UNSIGNED, so a negative literal is out of range rather than a small count
      var count = (ulong)IrConstFold.Wrap(literal.Value, literal.Type);
      return this.Coerce(count >= 32 ? new IrConstantInt(IrType.I32, 0) : this._b.Binary(IrBinaryOp.And,
          this._b.Binary(IrBinaryOp.LShr, value, new IrConstantInt(IrType.I32, (long)count)),
          new IrConstantInt(IrType.I32, 1)),
        PbType.Long, this._model.TypeOf(call));
    }

    var index = this.Coerce(lowered, this._model.TypeOf(call.Arguments[1]), PbType.Long);
    var bit = this._b.Binary(IrBinaryOp.And,
      this._b.Binary(IrBinaryOp.LShr, value, index), new IrConstantInt(IrType.I32, 1));
    var inRange = this._b.Cmp(IrCmpPred.Ult, index, new IrConstantInt(IrType.I32, 32));
    return this.Coerce(this._b.Select(inRange, bit, new IrConstantInt(IrType.I32, 0)),
      PbType.Long, this._model.TypeOf(call));
  }

  /// <summary>
  /// <c>BIT(q, n)</c> of a QUAD or QWORD: bits 0..63 of the value's own pattern, so bit 63 is the sign
  /// bit of a QUAD rather than a bit of the LONG the value was cut down to. A bit number outside
  /// 0..63, a negative one included, reads 0, as the narrower form's guard reads it.
  /// </summary>
  private IrValue LowerQuadBit(CallOrIndexExpr call, ScalarType type) {
    var value = this.Coerce(this.LowerExpr(call.Arguments[0]), type, type);
    var ty = value.Type;
    var index = this.Coerce(this.LowerExpr(call.Arguments[1]), this._model.TypeOf(call.Arguments[1]), PbType.Long);
    var bit = this._b.And(this._b.Binary(IrBinaryOp.LShr, value,
      this._b.And(this._b.SExt(index, ty), new IrConstantInt(ty, 63))), new IrConstantInt(ty, 1));
    var set = this._b.And(this._b.Cmp(IrCmpPred.Ult, index, new IrConstantInt(IrType.I32, 64)),
      this._b.Cmp(IrCmpPred.Ne, bit, new IrConstantInt(ty, 0)));
    var answer = this._b.Select(set, new IrConstantInt(IrType.I16, 1), new IrConstantInt(IrType.I16, 0));
    return this.Coerce(answer, PbType.Integer, this._model.TypeOf(call));
  }

  /// <summary>
  /// POKE: the low byte of <paramref name="value"/> written at <paramref name="address"/>.
  ///
  /// <para>
  /// Only the BYTE form. The parser accepts POKEI and POKEL, but the binder does not bind them - it
  /// reports "unknown SUB POKEI" - so neither reaches either back end, and lowering them would be
  /// writing code for a statement no program can contain. PEEK's wider relatives ARE bound and do
  /// lower, which is why the family is lopsided.
  /// </para>
  /// </summary>
  private void LowerPoke(Expression address, Expression value)
    => this._b.Call(IrType.Void, this.RuntimeFn("rt_poke", IrType.Void, IrType.I16, IrType.I16),
        this.Coerce(this.LowerExpr(address), this._model.TypeOf(address), PbType.Integer),
        this.Coerce(this.LowerExpr(value), this._model.TypeOf(value), PbType.Integer));

  /// <summary>Stores a segment into the <c>rt_defseg</c> cell - what <c>DEF SEG = n</c> does, shared with it.</summary>
  private void SetDefaultSegment(Expression segment)
    => this._b.Store(this.Coerce(this.LowerExpr(segment), this._model.TypeOf(segment), PbType.Integer),
        this.RuntimeCell("rt_defseg", IrType.I16));

  /// <summary>
  /// LBOUND/UBOUND of an array dimension: a compile-time constant for static arrays, a descriptor read
  /// for dynamic ones. A dynamic array that was erased or never dimensioned has no bounds, and asking
  /// for one raises error 5, whichever dimension is asked about (#995). Its first extent says so: it is
  /// zero until a DIM and after an ERASE, and an array that has storage has at least one element.
  /// </summary>
  private IrValue LowerArrayBound(CallOrIndexExpr call, bool upper) {
    if (!this._model.VariableBindings.TryGetValue(call.Arguments[0], out var sym) || sym.Type is not ArrayType arr)
      throw new IrLoweringException("LBOUND/UBOUND of a non-array");
    var dim = call.Arguments.Count >= 2
      ? call.Arguments[1] is IntegerLiteralExpr lit ? (int)lit.Value - 1 : throw new IrLoweringException("non-constant LBOUND/UBOUND dimension")
      : 0;
    if (dim < 0 || dim >= arr.Rank)
      throw new IrLoweringException("LBOUND/UBOUND dimension out of range");

    IrValue result;
    // A parameter's bounds are the caller's, so they are read rather than known - see ElementAddress.
    if (!arr.IsDynamic && sym.Storage != VariableStorage.Parameter) {
      if (arr.StaticBounds is not { } bounds)
        throw new IrLoweringException("static array without bounds");
      result = new IrConstantInt(IrType.I32, upper ? bounds[dim].Upper : bounds[dim].Lower);
    } else {
      var descriptor = this.DynDescriptor(sym, arr.Rank);
      this.RaiseWhen(this._b.Cmp(IrCmpPred.Sle, this._b.Load(IrType.I32, descriptor.Size[0]),
        new IrConstantInt(IrType.I32, 0)), 5, "array.bound");
      var lo = this._b.Load(IrType.I32, descriptor.Lo[dim]);
      result = upper
        ? this._b.Sub(this._b.Add(lo, this._b.Load(IrType.I32, descriptor.Size[dim])), new IrConstantInt(IrType.I32, 1))
        : lo;
    }
    return this.Coerce(result, PbType.Long, this._model.TypeOf(call));
  }

  /// <summary>
  /// The CV family reads a number from a binary-record string's raw bytes. The two-argument form
  /// starts at an offset, which the direct emitter spells as
  /// <c>MID$(s$, offset, size)</c> before the conversion, so that is what is written here: the size
  /// is the width the conversion reads, and the composition reuses an entry already mapped. Bytes that
  /// do not reach that width are error 5, raised by the conversion.
  /// </summary>
  private IrValue LowerCv(CallOrIndexExpr call, string fn, IrType resultType, int size) {
    var source = this.RecordBytes(call, size);
    if (this._model.EffectiveDialect.HasMbfStorage() && fn is "rt_str_cvs" or "rt_str_cvd")
      return this.DecodeMbfString(source, fn == "rt_str_cvd");
    return this._b.Call(resultType, this.RuntimeFn(fn, resultType, IrType.Ptr), source);
  }

  /// <summary>INSTR(haystack$, needle$) or INSTR(start%, haystack$, needle$) -> 1-based position (0 = not found).</summary>
  private IrValue LowerInstr(CallOrIndexExpr call) {
    IrValue position;
    if (call.Arguments.Count is not (2 or 3))
      throw new IrLoweringException($"INSTR with {call.Arguments.Count} arguments");
    var hasStart = call.Arguments.Count == 3;
    // INSTR(… ANY set$) is a different routine, not a different needle: it finds the first character
    // that BELONGS to a set rather than the first occurrence of a substring
    if (call.Arguments[hasStart ? 2 : 1] is AnyMatchExpr any)
      return this.Coerce(this.LowerScanSet(call, any.Value, nonMember: false), PbType.Long, this._model.TypeOf(call));
    if (!hasStart) {
      position = this._b.Call(IrType.I32, this.RuntimeFn("rt_str_instr", IrType.I32, IrType.Ptr, IrType.Ptr),
        this.LowerStringExpr(call.Arguments[0]), this.LowerStringExpr(call.Arguments[1]));
    } else {
      var start = this.CountArg(call.Arguments[0]);   // rt_instr takes the start in CX
      position = this._b.Call(IrType.I32, this.RuntimeFn("rt_str_instr_start", IrType.I32, IrType.I32, IrType.Ptr, IrType.Ptr),
        start, this.LowerStringExpr(call.Arguments[1]), this.LowerStringExpr(call.Arguments[2]));
    }
    return this.Coerce(position, PbType.Long, this._model.TypeOf(call));
  }

  /// <summary>
  /// The character-set scan both <c>INSTR … ANY</c> and <c>VERIFY</c> are: the position of the first
  /// character of the haystack that is IN the set, or - for VERIFY - the first that is not, counting
  /// from an optional 1-based start and answering zero when there is none.
  ///
  /// One runtime routine serves both, exactly as it does for the direct emitter, which differs only
  /// in the flag it loads. They are spelled as two IR entries rather than one with a flag argument
  /// because the flag is always a constant, and a constant belongs in the ABI table beside the
  /// routine's other presets rather than in an argument the optimizer has to fold back to it.
  /// </summary>
  private IrValue LowerScanSet(CallOrIndexExpr call, Expression set, bool nonMember) {
    var hasStart = call.Arguments.Count == 3;
    var start = hasStart
      ? this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), PbType.Long)
      : new IrConstantInt(IrType.I32, 1);
    return this._b.Call(IrType.I32,
      this.RuntimeFn(nonMember ? "rt_str_verify" : "rt_str_scanset", IrType.I32, IrType.Ptr, IrType.Ptr, IrType.I32),
      this.LowerStringExpr(call.Arguments[hasStart ? 1 : 0]), this.LowerStringExpr(set), start);
  }

  /// <summary>
  /// The match operand of EXTRACT$ / TALLY, which is either a substring or - written <c>ANY set$</c>
  /// - a character set. The two are the same routine with a different flag, so what the caller needs
  /// back is the string underneath and which of the two it was.
  /// </summary>
  private (IrValue Handle, bool IsSet) MatchOperand(Expression match)
    => match is AnyMatchExpr any
      ? (this.LowerStringExpr(any.Value), true)
      : (this.LowerStringExpr(match), false);

  /// <summary>
  /// <c>CHR$(a[, b, …])</c>: the character of each code, concatenated left to right. One argument is
  /// the common case and the whole of it; more than one is the vendor spelling of a short literal
  /// string, and PB builds it exactly this way.
  /// </summary>
  private IrValue LowerChr(CallOrIndexExpr ci) {
    // the code goes to rt_chr in DL, so it is a WORD argument and not a 32-bit value
    IrValue Character(int i) => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_chr", IrType.Ptr, IrType.I32),
      this.WordArg(ci.Arguments[i]));

    var text = Character(0);
    for (var i = 1; i < ci.Arguments.Count; ++i)
      text = this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_concat", IrType.Ptr, IrType.Ptr, IrType.Ptr),
        text, Character(i));
    return text;
  }

  /// <summary>
  /// An argument the DOS ABI takes in a WORD register - a count, a start position, a character code -
  /// narrowed to one and widened straight back to the <c>i32</c> the IR declares.
  ///
  /// <para>
  /// The narrowing is not a shortcut: it is where a LONG that does not fit raises, which is exactly
  /// what the direct emitter's <c>EmitInt16Argument</c> does at the same place. The widening is what
  /// the selector's argument staging peels off again to reach the word the ABI wants. Coercing to
  /// LONG and stopping there leaves the selector a 32-bit value it can take only where it can PROVE
  /// the range, and it declines wherever it cannot.
  /// </para>
  /// <para>
  /// A VALUE is a different thing and must not come through here - see <c>Num</c> in
  /// <see cref="LowerStringIntrinsic"/>, where using one for the other printed <c>63C0</c> for
  /// <c>HEX$(&amp;HFFFF63C0)</c>.
  /// </para>
  /// </summary>
  /// <summary>
  /// <paramref name="e"/> as a PowerBASIC INTEGER - a signed 16-bit value, typed <c>i16</c> in the IR.
  ///
  /// <para>
  /// This is what a runtime routine declaring an <c>i16</c> parameter must be given. <see cref="WordArg"/>
  /// is NOT that, despite the name: it sign-extends to <c>i32</c>. Passing its result to an <c>i16</c>
  /// parameter was a type lie the verifier does not check on calls and the selector quietly repaired by
  /// taking the low word - and ANDing it with an <c>i16</c> mask was a binary whose operands disagreed,
  /// which the verifier does check, and which is how the lie was found.
  /// </para>
  /// </summary>
  private IrValue IntegerValue(Expression e)
    => this.Coerce(this.LowerExpr(e), this._model.TypeOf(e), PbType.Integer);

  private IrValue WordArg(Expression e) =>
    this._b.SExt(this.Coerce(this.LowerExpr(e), this._model.TypeOf(e), PbType.Integer), IrType.I32);

  /// <summary>
  /// A string COUNT or POSITION - the count of STRING$ and SPACE$, the length of LEFT$ and RIGHT$, the
  /// start and length of MID$, the start of INSTR - in the shape <see cref="WordArg"/> gives it.
  ///
  /// <para>
  /// Under pb36 a count of a type pb35 does not have - QWORD and INT128 .. UINT512 - is read at its own
  /// width and SATURATED to the INTEGER range rather than truncated to its low word: 65537 as a UINT512
  /// is not 1. The pb35 types (WORD, LONG, DWORD, QUAD) keep their low word in pb36 too, because pb36
  /// is a superset of pb35 and a pb35 program must not start raising where it wrapped. Every string is shorter than
  /// 32767, so a saturated count is still past the end of any string - STRING$ and SPACE$ raise the
  /// "String too long" their runtime raises for any count above the $STRING limit, LEFT$ and RIGHT$
  /// take the whole string, MID$ and INSTR start beyond it - and a hugely negative one behaves as every
  /// negative count does. A type INTEGER already holds (BYTE, INT8, INTEGER) is unchanged, and so is
  /// every count before pb36.
  /// </para>
  /// <para>
  /// A QWORD count saturates with a compare and a select the middle end's value
  /// facts decide wherever they prove the range - <c>x AND 255</c>, <c>y MOD 100</c>, a widened BYTE, a
  /// counted loop - leaving exactly what an INTEGER count lowers to. A wide one (INT128 .. UINT512) is
  /// words the facts cannot see into, so it saturates in <c>pb_wide_count</c>, except for the two shapes
  /// whose range the expression itself states: a mask by a small constant, taken from the low word
  /// alone, and a remainder by one, whose low word is the whole result.
  /// </para>
  /// </summary>
  private IrValue CountArg(Expression e) {
    var type = this._model.TypeOf(e);
    var saturating = DialectFacts.IsAvailable(LanguageFeature.SaturatingStringCounts, this._model.EffectiveDialect)
      && type is WideIntType or ScalarType { IsFloat: false, ByteSize: 8, Signed: false };
    if (!saturating)
      return this.WordArg(e);
    if (this.ConstantCount(e, type) is { } constant)
      return new IrConstantInt(IrType.I32, constant);
    var word = type is WideIntType wide ? this.SaturateWide(e, wide) : this.SaturateNative(e, (ScalarType)type);
    return this._b.SExt(word, IrType.I32);
  }

  /// <summary>A count the folder knows, saturated at compile time as the run-time path would saturate it.</summary>
  private long? ConstantCount(Expression e, PbType type) {
    if (this._folder.TryFold(e) is not { } folded)
      return null;
    System.Numerics.BigInteger value;
    if (folded.Wide is { } wideValue)
      value = wideValue;
    else if (folded.Integer is { } integer)
      value = integer;
    else
      return null;
    var (bits, signed) = type switch {
      WideIntType w => (w.ByteSize * 8, w.Signed),
      ScalarType s => (s.ByteSize * 8, s.Signed),
      _ => (64, true),
    };
    // the folded value as the count's own type reads it
    var modulus = System.Numerics.BigInteger.One << bits;
    value %= modulus;
    if (value.Sign < 0)
      value += modulus;
    if (signed && value >= modulus >> 1)
      value -= modulus;
    return (long)System.Numerics.BigInteger.Clamp(value, short.MinValue, short.MaxValue);
  }

  /// <summary>A native count (a QWORD) saturated to an INTEGER: a compare and a select per side its type can pass.</summary>
  private IrValue SaturateNative(Expression e, ScalarType type) {
    var value = this.LowerExpr(e);
    var narrowed = this.Coerce(value, type, PbType.Integer);
    var above = this._b.Cmp(type.Signed ? IrCmpPred.Sgt : IrCmpPred.Ugt, value, new IrConstantInt(value.Type, short.MaxValue));
    var result = narrowed;
    if (type.Signed) {
      var below = this._b.Cmp(IrCmpPred.Slt, value, new IrConstantInt(value.Type, short.MinValue));
      result = this._b.Select(below, new IrConstantInt(IrType.I16, short.MinValue), result);
    }
    return this._b.Select(above, new IrConstantInt(IrType.I16, short.MaxValue), result);
  }

  /// <summary>An INT128 .. UINT512 count saturated to an INTEGER; see <see cref="CountArg"/> for the two shapes that skip the check.</summary>
  private IrValue SaturateWide(Expression e, WideIntType type) {
    var expression = this._model.Desugared.TryGetValue(e, out var rewritten) ? rewritten : e;
    if (expression is BinaryExpr { Op: BinaryOp.And } and) {
      // x AND m for 0 <= m <= 32767 is in [0, m] and depends on x's low word alone
      Expression? value = null;
      var mask = this.SmallConstant(and.Right, 0, short.MaxValue);
      if (mask is not null)
        value = and.Left;
      else if ((mask = this.SmallConstant(and.Left, 0, short.MaxValue)) is not null)
        value = and.Right;
      if (value is not null && mask is { } m)
        return this._b.And(this.LowWordOf(value), new IrConstantInt(IrType.I16, m));
    }
    // a negative divisor of an UNSIGNED type is a huge one, whose remainder can be x itself
    if (expression is BinaryExpr { Op: BinaryOp.Modulo } mod
        && this.SmallConstant(mod.Right, type.Signed ? -32768 : 1, 32768) is { } divisor && divisor != 0) {
      // |x MOD d| < |d| <= 32768: the low word is the whole remainder, whatever x's width
      return this.LowWordOf(expression);
    }
    var mark = this.WideMark();
    var source = this.IsWidePlace(expression) ? this.WideAddress(expression) : this.WideValue(expression);
    var saturated = this._b.Call(IrType.I16, WideIntegerHelpers.Count(this._module!), this.NearWide(source, type),
      new IrConstantInt(IrType.I16, type.Words), new IrConstantInt(IrType.I16, type.Signed ? 1 : 0));
    this.WideRelease(mark);
    return saturated;
  }

  /// <summary>The integer constant <paramref name="e"/> folds to, when it lies in [<paramref name="lo"/>, <paramref name="hi"/>].</summary>
  private long? SmallConstant(Expression e, long lo, long hi)
    => this._folder.TryFold(e) is { Integer: { } c, Wide: null } && c >= lo && c <= hi ? c : null;

  /// <summary>The low word of any integer expression, as an i16: what an INTEGER conversion keeps.</summary>
  private IrValue LowWordOf(Expression e)
    => this.Coerce(this.LowerExpr(e), this._model.TypeOf(e), PbType.Integer);

  /// <summary>Lowers a string-returning intrinsic (LEFT$/RIGHT$/MID$/CHR$) to a runtime call.</summary>
  private IrValue LowerStringIntrinsic(CallOrIndexExpr ci, string name) {
    if (Intrinsics.IsWideRecordConversion(name))
      return this.LowerWideRecordConversion(ci, name.ToUpperInvariant());
    if (name.ToUpperInvariant() is "MKQWD$" or "MKBITS$")
      return this.LowerBitString(ci, name.ToUpperInvariant());
    IrValue Str(int i) => this.LowerStringExpr(ci.Arguments[i]);
    // A VALUE keeps all 32 bits: HEX$(&HFFFF63C0) prints eight digits, and narrowing it printed four.
    IrValue Num(int i) => this.Coerce(this.LowerExpr(ci.Arguments[i]), this._model.TypeOf(ci.Arguments[i]), PbType.Long);

    // A COUNT is a WORD in the DOS ABI, and the direct emitter simply coerces the argument to INTEGER
    // before the call. The IR declares these routines i32 because the same declaration feeds the C
    // back end, so a count is narrowed to a word and widened straight back: the coercion is where a
    // LONG that does not fit raises, exactly as on the other path, and the widening is what the
    // selector's argument staging peels off again to reach the word the ABI wants. Coercing to Long
    // alone left the selector a 32-bit value it could take only where it could PROVE the range - 37
    // declines over the SVGA corpus where it could not.
    //
    // The two are NOT the same helper, and using one for the other is a silent miscompile rather than
    // a decline: HEX$ and OCT$ of a negative LONG lost their high word and printed 63C0 for
    // FFFF63C0. The corpus differential caught it; nothing else did.
    IrValue Count(int i) => this.CountArg(ci.Arguments[i]);
    // STRING$'s character code keeps its low byte at any width, as an out-of-range INTEGER code does
    IrValue Code(int i) => this.WordArg(ci.Arguments[i]);
    IrValue Val(int i, ScalarType t) => this.Coerce(this.LowerExpr(ci.Arguments[i]), this._model.TypeOf(ci.Arguments[i]), t);

    // EXTRACT$(main$, match$) / EXTRACT$(main$, ANY set$): everything before the first match, or the
    // WHOLE string when there is none. The three-argument form takes a start position the runtime
    // entry has no slot for, so it declines rather than silently ignoring one.
    if (name.Equals("EXTRACT$", StringComparison.OrdinalIgnoreCase)) {
      if (ci.Arguments.Count != 2)
        throw new IrLoweringException($"EXTRACT$ with {ci.Arguments.Count} arguments");
      var main = Str(0);                                        // main first, as the direct emitter evaluates it
      var (match, isSet) = this.MatchOperand(ci.Arguments[1]);
      return this._b.Call(IrType.Ptr,
        this.RuntimeFn(isSet ? "rt_str_extract_any" : "rt_str_extract", IrType.Ptr, IrType.Ptr, IrType.Ptr),
        main, match);
    }

    return name.ToUpperInvariant() switch {
      // binary-record encoders: a number to its raw little-endian bytes as a string
      "MKBYT$" => this._b.Call(IrType.Ptr,
        this.RuntimeFn("rt_str_mkbyt", IrType.Ptr, IrType.I16), Val(0, PbType.Integer)),
      "MKI$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_mki", IrType.Ptr, IrType.I16), Val(0, PbType.Integer)),
      "MKWRD$" => this._b.Call(IrType.Ptr,
        this.RuntimeFn("rt_str_mki", IrType.Ptr, IrType.I16), Val(0, PbType.Integer)),
      "MKL$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_mkl", IrType.Ptr, IrType.I32), Val(0, PbType.Long)),
      "MKDWD$" => this._b.Call(IrType.Ptr,
        this.RuntimeFn("rt_str_mkdwd", IrType.Ptr, IrType.U32), Val(0, PbType.Dword)),
      "MKS$" when this._model.EffectiveDialect.HasMbfStorage() => this.EncodeMbfString(ci, isDouble: false),
      "MKD$" when this._model.EffectiveDialect.HasMbfStorage() => this.EncodeMbfString(ci, isDouble: true),
      "MKS$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_mks", IrType.Ptr, IrType.F32), Val(0, PbType.Single)),
      "MKD$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_mkd", IrType.Ptr, IrType.F64), Val(0, PbType.Double)),
      "MKE$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_mke", IrType.Ptr, IrType.F80), Val(0, PbType.Ext)),
      "LEFT$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_left", IrType.Ptr, IrType.Ptr, IrType.I32), Str(0), Count(1)),
      "RIGHT$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_right", IrType.Ptr, IrType.Ptr, IrType.I32), Str(0), Count(1)),
      "MID$" when ci.Arguments.Count >= 3 => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_mid", IrType.Ptr, IrType.Ptr, IrType.I32, IrType.I32), Str(0), Count(1), Count(2)),
      "MID$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_mid2", IrType.Ptr, IrType.Ptr, IrType.I32), Str(0), Count(1)),
      // CHR$ is VARIADIC: CHR$(65, 66, 67) is "ABC", not "A". It lowers as the left fold of
      // concatenation the direct emitter writes - one rt_chr per code, joined by rt_strcat - rather
      // than as a call that quietly reads the first argument and drops the rest.
      "CHR$" => this.LowerChr(ci),
      // USING$ is PRINT USING captured into a string rather than written to a device - see
      // LowerUsingString for why that is the whole of it
      "USING$" => this.LowerUsingString(ci),
      "SPACE$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_space", IrType.Ptr, IrType.I32), Count(0)),
      // STRING$(n, s$) repeats the FIRST CHARACTER of s$, so it is STRING$(n, ASC(s$)) - composed
      // from two calls the IR already has rather than a third runtime entry that would have to be
      // taught to every back end. It is also what the direct emitter does: ASC then StrFill.
      "STRING$" when this._model.TypeOf(ci.Arguments[1]) is StringType =>
        this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_string", IrType.Ptr, IrType.I32, IrType.I32), Count(0),
          this._b.Call(IrType.I32, this.RuntimeFn("rt_str_asc", IrType.I32, IrType.Ptr), Str(1))),
      "STRING$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_string", IrType.Ptr, IrType.I32, IrType.I32), Count(0), Code(1)),
      "STR$" => this.LowerStrOf(ci.Arguments[0]),
      "UCASE$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_ucase", IrType.Ptr, IrType.Ptr), Str(0)),
      "LCASE$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_lcase", IrType.Ptr, IrType.Ptr), Str(0)),
      "LTRIM$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_ltrim", IrType.Ptr, IrType.Ptr), Str(0)),
      "RTRIM$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_rtrim", IrType.Ptr, IrType.Ptr), Str(0)),
      // TRIM$ is both ends, which is how the direct emitter spells it too - there is no single
      // runtime entry, and composing the two is exactly what the one-sided trims mean
      "TRIM$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_rtrim", IrType.Ptr, IrType.Ptr),
        this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_ltrim", IrType.Ptr, IrType.Ptr), Str(0))),
      "REPEAT$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_repeat", IrType.Ptr, IrType.I32, IrType.Ptr),
        Num(0), Str(1)),
      // the radix conversions. Their two-argument form sets a MINIMUM digit count (HEX$(n, 4)
      // zero-pads to four; a value needing more still prints them all) - a different result, not a
      // formatting nicety, so it is carried rather
      // than quietly dropped the way taking argument 0 alone would. The runtime reads the count and
      // the bits-per-digit from ONE word, (digits << 8) | bits, so the packing is done here where a
      // constant folds away, and the direct emitter's clamp to 1..32 is reproduced exactly.
      // A NON-constant count declines, which is what the direct emitter does with it too.
      // a wide value, and under pb36 any integer whose classic rendering is not its own width,
      // goes to the routine that reads every bit of it (IrLowering.IntegerText)
      "HEX$" or "OCT$" or "BIN$" when this.LowerOwnWidthRadix(ci, name) is { } ownWidth => ownWidth,
      "HEX$" or "OCT$" or "BIN$" when ci.Arguments.Count > 1 =>
        ci.Arguments[1] is IntegerLiteralExpr digits
          ? this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_radix", IrType.Ptr, IrType.I32, IrType.I32),
              Num(0), new IrConstantInt(IrType.I32,
                (Math.Clamp((int)digits.Value, 1, 32) << 8) | (name == "HEX$" ? 4 : name == "OCT$" ? 3 : 1)))
          : throw new IrLoweringException($"{name} with a non-constant digit count"),
      // DIR$(mask$ [, attribute]) - the find-FIRST half; the bare DIR$ that continues it is a name
      "DIR$" when ci.Arguments.Count is 1 or 2 =>
        this._b.Call(IrType.Ptr, this.RuntimeFn("rt_dir", IrType.Ptr, IrType.Ptr, IrType.I16),
          Str(0), ci.Arguments.Count == 2 ? this.WordArg(ci.Arguments[1]) : new IrConstantInt(IrType.I16, 0)),
      // ENVIRON$("NAME") reads one variable back; the runtime answers a fresh string handle.
      "ENVIRON$" when ci.Arguments.Count == 1 =>
        this._b.Call(IrType.Ptr, this.RuntimeFn("rt_environ", IrType.Ptr, IrType.Ptr), Str(0)),
      "HEX$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_hex", IrType.Ptr, IrType.I32), Num(0)),
      "OCT$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_oct", IrType.Ptr, IrType.I32), Num(0)),
      "BIN$" => this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_bin", IrType.Ptr, IrType.I32), Num(0)),
      // MIN$/MAX$ answer whichever of two strings compares lower or higher, and REMOVE$ deletes every
      // occurrence of one from the other. All three take the pair the way concatenation does and are
      // the runtime's own routines on both paths - comparing and editing strings is not something two
      // emitters should each have a version of.
      "MIN$" or "MAX$" or "REMOVE$" when ci.Arguments.Count == 2 =>
        this._b.Call(IrType.Ptr,
          this.RuntimeFn(name.ToUpperInvariant() switch {
            "MIN$" => "rt_str_min", "MAX$" => "rt_str_max", _ => "rt_str_remove",
          }, IrType.Ptr, IrType.Ptr, IrType.Ptr), Str(0), Str(1)),
      // INPUT$(n) reads n characters from the KEYBOARD without echo; INPUT$(n, #f) reads them from a
      // file. Two routines because they are two different sources, which is the same split the direct
      // emitter makes on the argument count.
      "INPUT$" when ci.Arguments.Count == 1 =>
        this._b.Call(IrType.Ptr, this.RuntimeFn("rt_key_input", IrType.Ptr, IrType.I16), this.WordArg(ci.Arguments[0])),
      "INPUT$" when ci.Arguments.Count == 2 =>
        this._b.Call(IrType.Ptr, this.RuntimeFn("rt_finput_chars", IrType.Ptr, IrType.I16, IrType.I16),
          this.WordArg(ci.Arguments[1] is FileNumberExpr f ? f.Number : ci.Arguments[1]),
          this.WordArg(ci.Arguments[0])),
      // PEEK$(offset, count): the bytes at DEF SEG:offset, as a string. That is exactly the routine a
      // fixed-width buffer is read through - the same rt_strmem, taking an offset AND a segment -
      // with the segment coming from the DEF SEG cell rather than from the frame.
      "PEEK$" when ci.Arguments.Count == 2 =>
        this._b.Call(IrType.Ptr, this.RuntimeFn("rt_str_from_fixed", IrType.Ptr, IrType.Ptr, IrType.I32),
          this._b.FarPtr(this._b.Load(IrType.I16, this.RuntimeCell("rt_defseg", IrType.I16)),
            this.WordArg(ci.Arguments[0])),
          Count(1)),
      _ => throw new IrLoweringException($"string intrinsic {name}"),
    };
  }

  /// <summary>
  /// <c>STR$</c> of a number. A float is handed over at the x87's OWN width and the NAME picks the
  /// significant-digit count, exactly as the PRINT path does - rt_str_f32 and rt_str_f64 share a
  /// body and differ only in the digits they set.
  ///
  /// Coercing the argument to its declared width instead was a real loss, not a formality. PB
  /// evaluates a SINGLE-typed expression on the x87 at eighty bits and rounds when it is STORED;
  /// rounding it here threw those bits away before the formatter saw them. Under plain pb35 that is
  /// invisible, because a SINGLE prints 7 digits either way - but $COMPAT tb10 prints seventeen, and
  /// STR$(2 / 3) came back as .6666666865348816, the float 2/3 widened, against the direct emitter's
  /// .6666666666666667. Six of the differential battery's programs turned on this one line.
  /// </summary>
  private IrValue LowerStrOf(Expression arg) {
    // the DECLARED type picks the formatter, the STORED type the conversion into it - which for FIX
    // and BCD are not the same thing, the cell being a scaled integer or ten bytes of x87
    var stored = this._model.TypeOf(arg);
    if (stored is WideIntType wide)
      return this.LowerWideStr(arg, wide);
    if (GetDisplayType(stored) is not ScalarType s)
      throw new IrLoweringException("STR$ of a non-numeric value");
    // Only a SINGLE takes the seven-digit formatter. The test used to name the DOUBLE by its width
    // and let everything else fall to the single, which put the two WIDER formats on the wrong side
    // of it: STR$ of an EXT (ten bytes) and of a BCD (ten bytes of x87 too) rendered seven
    // significant digits where genuine PBC 3.50 renders fifteen - STR$ of an EXT holding 5/3 came
    // back "1.666667" against the oracle's "1.66666666666667". The direct emitter says the same
    // thing the other way round, naming only ByteSize 4 and falling everything else to StrF64.
    var (name, ty) = s.IsFloat
      ? (s.ByteSize == 4 ? ("rt_str_from_single", IrType.F80) : ("rt_str_from_double", IrType.F80))
      : ($"rt_str_from_{(s.Signed ? "i" : "u")}{s.ByteSize * 8}", IrType.Integer(s.ByteSize * 8));
    if (name == "rt_str_from_i64" && this.ExactIntegerText)
      name = "rt_str_from_i64x";                     // pb36: every digit
    var value = this.Coerce(this.LowerExpr(arg), stored, s.IsFloat ? PbType.Ext : s);
    return this._b.Call(IrType.Ptr, this.RuntimeFn(name, IrType.Ptr, ty), value);
  }

  private IrValue LowerVal(CallOrIndexExpr call) {
    var value = this._b.Call(IrType.F64, this.RuntimeFn("rt_str_val", IrType.F64, IrType.Ptr), this.LowerStringExpr(call.Arguments[0]));
    return this.Coerce(value, PbType.Double, this._model.TypeOf(call));
  }

  /// <summary>Lowers a floating-point math intrinsic to the matching LLVM intrinsic (llvm.sqrt.fN, etc.).</summary>
  /// <summary>
  /// SQR, SIN, COS, TAN, ATN, LOG, EXP. The result is typed at the DECLARED width, and that is not
  /// an oversight: unlike ordinary arithmetic, which PB keeps on the x87 at eighty bits until it is
  /// stored, the direct emitter rounds a transcendental's answer to its declared type on the way out
  /// - <c>FSTP m64; FLD m64</c> right after the FYL2X - and genuine QuickBASIC agrees with it.
  /// LOG(2.718281828459045#) is 1 that way and .9999999999999999 with all eighty bits kept, and the
  /// oracle says 1. The back end has to make the same round trip; see SelectMathIntrinsic.
  /// </summary>
  private IrValue LowerMath(CallOrIndexExpr call, string fn) {
    var resultPb = this._model.TypeOf(call);
    var computationPb = this.GetFloatComputationType(resultPb);
    var ty = MapType(computationPb);
    if (!ty.IsFloat)
      throw new IrLoweringException($"{fn} on a non-float result");
    var arg = this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), computationPb);
    if (this._model.EffectiveDialect.IsGwBasica())
      arg = this.RoundMbfSingleConversion(arg, computationPb);
    if (this._model.EffectiveDialect.IsGwBasica() && fn is "sin" or "cos" or "tan")
      return this.LowerInterpreterTrig(arg, fn);
    return this.RoundInterpreterFloat(this._b.Call(ty, this.RuntimeFn($"llvm.{fn}.f{ty.Bits}", ty, ty), arg), resultPb);
  }

  /// <summary>
  /// <c>ASC(s$)</c>, and <c>ASC(s$, i)</c> as the one-character substring it is defined to be.
  ///
  /// The direct emitter has two spellings of the two-argument form: a direct byte read (rt_charat)
  /// under --optimize, and MID$(s$, i, 1) fed to ASC without it. The composition is the one written
  /// here - it is the unoptimized reference, it reuses entries that are already mapped, and leaving
  /// the pair adjacent is what lets the IR's own optimizer collapse it later. Both clamp a start
  /// below 1 to the first character and answer for a position past the end the same way.
  /// </summary>
  private IrValue LowerAsc(CallOrIndexExpr call) {
    var source = this.LowerStringExpr(call.Arguments[0]);
    if (call.Arguments.Count > 1)
      source = this._b.Call(IrType.Ptr,
        this.RuntimeFn("rt_str_mid", IrType.Ptr, IrType.Ptr, IrType.I32, IrType.I32),
        source,
        this.Coerce(this.LowerExpr(call.Arguments[1]), this._model.TypeOf(call.Arguments[1]), PbType.Long),
        new IrConstantInt(IrType.I32, 1));
    var code = this._b.Call(IrType.I32, this.RuntimeFn("rt_str_asc", IrType.I32, IrType.Ptr), source);
    return this.Coerce(code, PbType.Long, this._model.TypeOf(call));
  }

  /// <summary>
  /// LEN. For a dynamic string it is the handle's own length; for a FIXED string it is the declared
  /// width, known at compile time and never measured.
  ///
  /// <para>
  /// ASCIIZ is the one that has to be counted at run time: its length is the characters BEFORE the
  /// NUL, not its capacity, so <c>LEN</c> and <c>SIZEOF</c> disagree on it. Answering the capacity
  /// would look right on every value that happens to fill the buffer.
  /// </para>
  /// </summary>
  private IrValue LowerLen(CallOrIndexExpr call) {
    var argument = call.Arguments[0];
    var resultType = this._model.TypeOf(call);
    switch (this._model.TypeOf(argument)) {
      case StringType or FlexType: {
        var length = this._b.Call(IrType.I32, this.RuntimeFn("rt_str_len", IrType.I32, IrType.Ptr), this.LowerStringExpr(argument));
        return this.Coerce(length, PbType.Long, resultType);   // LEN result narrows to its bound type
      }
      case AsciizType asciiz: {
        var address = this.StringStorageAddress(argument)
          ?? throw new IrLoweringException("LEN of an ASCIIZ expression that is not storage");
        var counted = this._b.Call(IrType.I32, this.RuntimeFn("rt_asciiz_len", IrType.I32, IrType.Ptr, IrType.I32),
          address, new IrConstantInt(IrType.I32, asciiz.Length));
        return this.Coerce(counted, PbType.Long, resultType);
      }
      // a fixed string and a record are their declared size, which the binder already knows
      case FixedStringType fixedStr:
        return this.Coerce(new IrConstantInt(IrType.I32, fixedStr.Length), PbType.Long, resultType);
      case UdtType udt:
        return this.Coerce(new IrConstantInt(IrType.I32, udt.Size), PbType.Long, resultType);
      default:
        throw new IrLoweringException("LEN of a non-string");
    }
  }

  /// <summary>
  /// The address of an inline string buffer - an ASCIIZ or fixed-string variable or record field -
  /// or null when the expression is not storage of that kind.
  /// </summary>
  private IrValue? StringStorageAddress(Expression expr) {
    if (expr is NameExpr && this._model.VariableBindings.TryGetValue(expr, out var symbol))
      return this.SlotFor(symbol);
    if (expr is MemberExpr member && !this._model.VariableBindings.ContainsKey(member))
      return this.MemberFieldAddress(member).Address;
    return null;
  }

  private IrValue LowerStringComparison(BinaryExpr expr, PbType resultPb) {
    var cmp = this._b.Call(IrType.I32, this.RuntimeFn("rt_str_compare", IrType.I32, IrType.Ptr, IrType.Ptr),
      this.LowerStringExpr(expr.Left), this.LowerStringExpr(expr.Right));   // <0 / 0 / >0
    var pred = expr.Op switch {
      BinaryOp.Equal => IrCmpPred.Eq,
      BinaryOp.NotEqual => IrCmpPred.Ne,
      BinaryOp.Less => IrCmpPred.Slt,
      BinaryOp.LessEqual => IrCmpPred.Sle,
      BinaryOp.Greater => IrCmpPred.Sgt,
      BinaryOp.GreaterEqual => IrCmpPred.Sge,
      _ => throw new IrLoweringException($"string comparison {expr.Op}"),
    };
    return this._b.SExt(this._b.Cmp(pred, cmp, new IrConstantInt(IrType.I32, 0)), MapType(resultPb));
  }

  private IrValue LowerUdtComparison(BinaryExpr expr, PbType resultPb) {
    if (this._model.TypeOf(expr.Left) is not UdtType udt)
      throw new IrLoweringException("UDT comparison of non-UDT");
    var pred = expr.Op switch {
      BinaryOp.Equal => IrCmpPred.Eq,
      BinaryOp.NotEqual => IrCmpPred.Ne,
      _ => throw new IrLoweringException($"UDT comparison {expr.Op}"),   // the binder allows only = / <>
    };
    var cmp = this._b.Call(IrType.I32, this.RuntimeFn("rt_mem_compare", IrType.I32, IrType.Ptr, IrType.Ptr, IrType.I32),
      this.UdtAddress(expr.Left), this.UdtAddress(expr.Right), new IrConstantInt(IrType.I32, udt.Size));
    cmp.IsWholeUdtWordCompareCandidate = !udt.HasDynamicStringHandles;
    cmp.IsStringFreeUdtComparison = IsStringFreeRecord(udt);
    return this._b.SExt(this._b.Cmp(pred, cmp, new IrConstantInt(IrType.I32, 0)), MapType(resultPb));
  }

  private static bool IsStringFreeRecord(PbType type) => type switch {
    StringType or FixedStringType or AsciizType or FlexType => false,
    UdtType record => record.Fields.All(field => IsStringFreeRecord(field.Type)),
    ArrayType array => IsStringFreeRecord(array.Element),
    _ => true,
  };

  /// <summary>The base address of a whole UDT value (a UDT variable).</summary>
  /// <summary>
  /// Where a record VALUE lives. A record has no single value to load, so every operation on one -
  /// assignment, comparison, passing it by reference - is an operation on its address.
  /// </summary>
  private IrValue UdtAddress(Expression e) {
    if (e is OutcomePropagationExpr propagation)
      return this.UdtAddress(this.LowerOutcomePropagation(propagation));
    if (e is NameExpr && this._model.VariableBindings.TryGetValue(e, out var sym) && sym.Type is UdtType)
      return this.SlotFor(sym);
    // an ARRAY ELEMENT of record type is storage in exactly the same way, one stride along
    if (e is CallOrIndexExpr indexed && this._model.VariableBindings.TryGetValue(indexed, out var arr)
        && arr.Type is ArrayType { Element: UdtType })
      return this.ElementDataAddress(indexed).Address;   // far included: the copy carries its segment
    // A nested record, an indexed record field and a typed dereference all name
    // storage too. Reuse the same address arithmetic as their scalar field accesses.
    if (e is MemberExpr member && !this._model.VariableBindings.ContainsKey(member)
        && this.MemberFieldAddress(member) is { Field.Type: UdtType } field)
      return field.Address;
    if (e is IndexExpr { Target: MemberExpr } fieldElement && this._model.TypeOf(e) is UdtType record)
      return this.FieldElementAddress(fieldElement, record);
    if (e is PtrDerefExpr deref && this._model.TypeOf(e) is UdtType)
      return this.DerefAddress(deref);
    throw new IrLoweringException("unsupported UDT value");
  }

  private IrValue LowerConvert(CallOrIndexExpr call) {
    var resultPb = this._model.TypeOf(call);
    var sourcePb = this._model.TypeOf(call.Arguments[0]);
    var value = this.LowerExpr(call.Arguments[0]);
    if (this._model.EffectiveDialect.HasMbfStorage() && resultPb is ScalarType { Kind: ScalarKind.Single })
      return this.RoundMbfSingleConversion(value, sourcePb);
    if (this._model.EffectiveDialect.HasMbfStorage() && resultPb is ScalarType { Kind: ScalarKind.Double })
      return this.RoundInterpreterFloat(this.Coerce(value, sourcePb, PbType.Ext), PbType.Double);
    return this.Coerce(value, sourcePb, resultPb);
  }

  private IrValue LowerFix(CallOrIndexExpr call) {
    var resultPb = this.GetFloatComputationType(this._model.TypeOf(call));
    var ty = MapType(resultPb);
    var v = this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), resultPb);
    if (ty.IsInteger)
      return v;                                       // integers have no fractional part
    // FIX = truncate toward zero: round-trip through a 64-bit integer
    return this._b.Cast(IrCastOp.SIToFP, this._b.Cast(IrCastOp.FPToSI, v, IrType.I64), ty);
  }

  private IrValue LowerInt(CallOrIndexExpr call) {
    var resultPb = this.GetFloatComputationType(this._model.TypeOf(call));
    var ty = MapType(resultPb);
    var v = this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), resultPb);
    if (ty.IsInteger)
      return v;
    // INT = floor: trunc toward zero, then subtract one when truncation rounded a negative up
    var trunc = this._b.Cast(IrCastOp.SIToFP, this._b.Cast(IrCastOp.FPToSI, v, IrType.I64), ty);
    var roundedUp = this._b.Cmp(IrCmpPred.Folt, v, trunc);              // v < trunc(v) => was negative non-integer
    var one = this._b.Cast(IrCastOp.SIToFP, this._b.ZExt(roundedUp, IrType.I32), ty);
    return this._b.Binary(IrBinaryOp.FSub, trunc, one);
  }

  /// <summary>
  /// <c>CEIL</c>: <see cref="LowerInt"/>'s mirror. Truncate toward zero, then add one where the
  /// truncation rounded a POSITIVE non-integer down - which is the same shape as INT's correction and
  /// the opposite sign of it.
  /// </summary>
  private IrValue LowerCeil(CallOrIndexExpr call) {
    var resultPb = this.GetFloatComputationType(this._model.TypeOf(call));
    var ty = MapType(resultPb);
    var v = this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), resultPb);
    if (ty.IsInteger)
      return v;                                       // an integer is already whole, either way

    var trunc = this._b.Cast(IrCastOp.SIToFP, this._b.Cast(IrCastOp.FPToSI, v, IrType.I64), ty);
    var roundedDown = this._b.Cmp(IrCmpPred.Fogt, v, trunc);           // v > trunc(v) => was positive non-integer
    var one = this._b.Cast(IrCastOp.SIToFP, this._b.ZExt(roundedDown, IrType.I32), ty);
    return this._b.Binary(IrBinaryOp.FAdd, trunc, one);
  }

  /// <summary>
  /// <c>FRAC</c> is what <c>FIX</c> leaves behind - <c>x - FIX(x)</c> - so it keeps the sign of x and
  /// an integer has none of it. The direct emitter computes it on the x87 stack with a duplicate and a
  /// subtract; this is the same subtraction, written where the optimizer can see both halves.
  /// </summary>
  private IrValue LowerFrac(CallOrIndexExpr call) {
    var resultPb = this._model.TypeOf(call);
    var ty = MapType(resultPb);
    var v = this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), resultPb);
    if (ty.IsInteger)
      return new IrConstantInt(ty, 0);

    var trunc = this._b.Cast(IrCastOp.SIToFP, this._b.Cast(IrCastOp.FPToSI, v, IrType.I64), ty);
    return this._b.Binary(IrBinaryOp.FSub, v, trunc);
  }

  /// <summary>
  /// <c>ROUND(x [, places])</c>. Unlike its neighbours this one IS a call: the rounding is decimal
  /// rather than binary - it scales by ten to the place count, rounds, and scales back - and the two
  /// emitters must not each write their own version of that. An integer is already round.
  /// </summary>
  private IrValue LowerRound(CallOrIndexExpr call) {
    var resultPb = this._model.TypeOf(call);
    var v = this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), resultPb);
    if (MapType(resultPb).IsInteger)
      return v;

    var places = call.Arguments.Count > 1
      ? this.Coerce(this.LowerExpr(call.Arguments[1]), this._model.TypeOf(call.Arguments[1]), PbType.Integer)
      : new IrConstantInt(IrType.I16, 0);
    return this._b.Call(MapType(resultPb),
      this.RuntimeFn("rt_round_places", MapType(resultPb), MapType(resultPb), IrType.I16), v, places);
  }

  private IrValue LowerAbs(CallOrIndexExpr call) {
    var resultPb = this._model.TypeOf(call);
    // Interpreter floats travel as EXT: IEEE single/double cannot preserve MBF's range/precision.
    if (this._model.EffectiveDialect.HasMbfStorage() && resultPb is ScalarType { IsFloat: true })
      resultPb = PbType.Ext;
    var ty = MapType(resultPb);
    var v = this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), resultPb);
    if (ty.IsInteger) {
      // branchless two's-complement abs: m = v >>s (bits-1); (v ^ m) - m
      var mask = this._b.Binary(IrBinaryOp.AShr, v, new IrConstantInt(ty, ty.Bits - 1));
      return this._b.Sub(this._b.Xor(v, mask), mask);
    }
    if (ty == IrType.F80)
      return this._b.Call(ty, this.RuntimeFn("llvm.fabs.f80", ty, ty), v);
    // Narrow float abs can clear the sign through an integer of the same width.
    var intTy = IrType.Integer(ty.Bits);
    var bits = ty.Bits switch {
      32 => 0x7FFFFFFFL,
      64 => long.MaxValue,
      _ => throw new IrLoweringException($"ABS of a {ty.Bits}-bit floating type is not supported"),
    };
    var asInt = this._b.Cast(IrCastOp.BitCast, v, intTy);
    var cleared = this._b.And(asInt, new IrConstantInt(intTy, bits));
    return this._b.Cast(IrCastOp.BitCast, cleared, ty);
  }

  private IrValue LowerSgn(CallOrIndexExpr call) {
    var argPb = this._model.TypeOf(call.Arguments[0]);
    var resultTy = MapType(this._model.TypeOf(call));   // INTEGER (-1/0/1)
    var v = this.LowerExpr(call.Arguments[0]);
    if (argPb is MbfType)
      v = this.Coerce(v, argPb, PbType.Ext);
    IrValue pos, neg;
    // Compare the decoded arithmetic value, not MBF's storage format or source classification.
    if (v.Type.IsFloat) {
      pos = this._b.Cmp(IrCmpPred.Fogt, v, new IrConstantFloat(v.Type, 0.0));
      neg = this._b.Cmp(IrCmpPred.Folt, v, new IrConstantFloat(v.Type, 0.0));
    } else {
      var signed = argPb is ScalarType { Signed: true };
      pos = this._b.Cmp(signed ? IrCmpPred.Sgt : IrCmpPred.Ugt, v, new IrConstantInt(v.Type, 0));
      neg = signed ? this._b.Cmp(IrCmpPred.Slt, v, new IrConstantInt(v.Type, 0)) : new IrConstantInt(IrType.I1, 0);
    }
    return this._b.Sub(this._b.ZExt(pos, resultTy), this._b.ZExt(neg, resultTy));
  }

  /// <summary>
  /// <c>MIN</c>/<c>MAX</c> over two to sixteen arguments: a left fold of compare-and-select.
  ///
  /// The accumulator is kept when it already wins, which is the direct emitter's rule too (CMP then
  /// JGE for MAX, JLE for MIN) and the FPU fold's before that. It decides ties: MAX(a, b) with a = b
  /// yields the FIRST of them. Numerically that is nothing, but the two paths are checked against
  /// each other, and a fold that broke ties the other way would differ from the emitter on exactly
  /// the inputs a test is most likely to try.
  ///
  /// Every argument is coerced to the result type first, so the comparison happens in the domain the
  /// answer is returned in - MAX of an INTEGER and a LONG is a LONG comparison, not an INTEGER one.
  /// </summary>
  private IrValue LowerMinMax(CallOrIndexExpr call, bool wantMax) {
    var resultPb = this._model.TypeOf(call);
    var accumulator = this.Coerce(this.LowerExpr(call.Arguments[0]), this._model.TypeOf(call.Arguments[0]), resultPb);

    for (var i = 1; i < call.Arguments.Count; ++i) {
      var candidate = this.Coerce(this.LowerExpr(call.Arguments[i]), this._model.TypeOf(call.Arguments[i]), resultPb);
      var keepAccumulator = resultPb switch {
        ScalarType { IsFloat: true } => this._b.Cmp(wantMax ? IrCmpPred.Foge : IrCmpPred.Fole, accumulator, candidate),
        ScalarType { Signed: true } => this._b.Cmp(wantMax ? IrCmpPred.Sge : IrCmpPred.Sle, accumulator, candidate),
        ScalarType => this._b.Cmp(wantMax ? IrCmpPred.Uge : IrCmpPred.Ule, accumulator, candidate),
        _ => throw new IrLoweringException($"{(wantMax ? "MAX" : "MIN")} of {resultPb}"),
      };
      accumulator = this._b.Select(keepAccumulator, accumulator, candidate);
    }
    return accumulator;
  }

  private IrValue LowerCallExpr(CallOrIndexExpr call) {
    if (this._model.ProcPtrCalls.TryGetValue(call, out var signature))
      return this.LowerClosureCall(call, signature);   // f(args) through a delegate
    if (!HirDirectCallBuilder.TryBuild(this._model, call, call.Arguments, out var directCall, out var directError))
      throw new IrLoweringException(directError ?? $"unsupported call/index {call.Name}");   // array index / intrinsic
    if (this._procMap is null || !this._procMap.TryGetValue(directCall.Target, out var callee))
      throw new IrLoweringException($"call to {directCall.Target.Name} outside the modelled subset");
    if (!directCall.IsFunction)
      throw new IrLoweringException("SUB used in expression position");
    return this.EmitCall(callee, directCall);
  }

  /// <summary>
  /// A string argument: BYVAL hands over the handle, BYREF a pointer to the slot holding it. A
  /// BYREF argument that is not a plain variable (a literal or an expression) gets a temporary
  /// slot, exactly as PB materializes one - the callee may write through it, but nothing outside
  /// can observe that write.
  /// </summary>
  private IrValue StringArgument(Expression argument, bool byVal, List<IrValue> temporaries) {
    if (!byVal) {
      if (argument is NameExpr && this._model.VariableBindings.TryGetValue(argument, out var sym)
          && sym.Type is StringType)
        return this.SlotFor(sym);
      if (argument is CallOrIndexExpr indexed
          && this._model.VariableBindings.TryGetValue(indexed, out var array)
          && array.Type is ArrayType { Element: StringType }) {
        return this.NearArgument(this.ElementAddress(indexed).Address, PbType.String);
      }
    }

    var handle = this.LowerStringExpr(argument);
    if (byVal)
      return handle;
    var temp = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.Ptr) { Name = "str.arg" });
    this._b.Store(handle, temp);
    temporaries.Add(temp);
    return temp;
  }

  private IrValue EmitCall(IrFunction callee, HirDirectCall directCall, IrValue? wideResult = null) {
    var args = new List<IrValue>(directCall.Arguments.Count);
    var firstFar = this._farArguments.Count;
    var stringTemporaries = new List<IrValue>();
    var arrayArguments = new List<(IrValue Block, VariableSymbol Symbol, ArrayType Array)>();
    foreach (var argument in directCall.Arguments) {
      var value = argument.Value;
      var parameterType = argument.ParameterType;
      if (parameterType is ProcPtrType) {
        this.AddClosureArgument(value, args);   // a delegate crosses as its four words
        continue;
      }
      if (parameterType is WideIntType wide) {
        args.Add(this.WideArgument(value, wide, argument.ByValue));
        continue;
      }
      args.Add(parameterType is UdtType
        ? this.NearArgument(this.UdtAddress(value), parameterType, argument.ByValue)  // a record argument passes its address (BYVAL callee copies, BYREF uses it)
        : parameterType is ArrayType
          ? this.ArrayDescriptorArgument(value, arrayArguments)  // an array argument passes a descriptor, never element storage
        : parameterType is StringType
          ? this.StringArgument(value, argument.ByValue, stringTemporaries)
        : argument.ByValue
          ? this.Coerce(this.LowerExpr(value), this._model.TypeOf(value), parameterType)
          : this.AddressOfArgument(value, parameterType));
    }
    if (IsWideResultProcedure(directCall.Target))
      args.Add(wideResult ?? this.WideTemp((WideIntType)directCall.Target.ReturnType!));
    var call = this.HandArraysOver(
      () => this._b.Call(callee.ReturnType, callee, IrConventionOf(directCall.CallConvention), args), arrayArguments);
    // The descriptor handed over is a block built for this call, so a REDIM or ERASE inside the
    // callee changed THAT and not the caller's own cells. Reading it back is what makes the caller
    // see the new bounds - which is what genuine PBC 3.50 does, and what tests/diff/DIFF124.BAS pins.
    foreach (var (block, symbol, array) in arrayArguments)
      this.ReadBackArrayDescriptor(block, symbol, array);
    this.WriteBackFarArguments(firstFar);
    // A FIX result arrives as the numeric value in ST(0) (see TrySignature), while every expression
    // around this call is typed FIX and therefore expects the scaled cell. Scaling it straight back is
    // not a round trip introduced here: the direct emitter does the identical pair - rt_fixdn in the
    // callee's epilogue, rt_fixup where the caller stores the result - and pbvFixDigits is a runtime
    // cell, so neither half may be folded away.
    var result = directCall.ReturnType switch {
      BcdType { IsFixedPoint: true } fix => this.Coerce(call, PbType.Ext, fix),
      MbfType mbf => this.CaptureMbfReturn(call, mbf),
      ProcPtrType when this.FlatDescriptors => this.ClosureOf(call),
      _ => (IrValue)call,
    };
    foreach (var temporary in stringTemporaries)
      this.FreeOwnedStringSlot(temporary);
    return result;
  }

  /// <summary>
  /// The descriptor an array ARGUMENT hands over: a near pointer to a block in the direct emitter's
  /// layout (see <see cref="ParameterDynDescriptor"/>), built at the call site.
  ///
  /// <para>
  /// It is built here rather than reused because the routed path has no such block of its own. A
  /// static array is bare storage with its bounds in the compiler, and a routed dynamic array is
  /// described by the <c>.dyn</c> cells, which are separate globals rather than one contiguous
  /// record. Filling a fresh block is also what the direct emitter does for a static array - its
  /// shadow descriptor is refilled at each call site - so the two paths agree about the bytes as well
  /// as about the pointer.
  /// </para>
  /// <para>
  /// The paged and ABSOLUTE classes decline. Their element addresses are not one segment plus one
  /// offset - a paged array recomputes the segment per access from the byte offset or the EMS window -
  /// so there is no data pointer this block could carry, and inventing one would hand the callee an
  /// address that reads the wrong memory rather than failing.
  /// </para>
  /// </summary>
  private IrValue ArrayDescriptorArgument(Expression argument,
      List<(IrValue Block, VariableSymbol Symbol, ArrayType Array)>? record = null) {
    if (!this._model.VariableBindings.TryGetValue(argument, out var symbol) || symbol.Type is not ArrayType arr)
      throw new IrLoweringException("array argument that is not an array");
    if (this.IsPaged(symbol.ArrayClass) || symbol.ArrayClass is ArrayClass.Absolute or ArrayClass.Arena)
      throw new IrLoweringException($"an argument of the {symbol.ArrayClass} array {symbol.Name}");

    // A parameter passed on hands over the very block it came in: what the callee does to the array then
    // reaches the array's owner even when an error leaves this frame on the way (#1003).
    if (symbol.Storage == VariableStorage.Parameter && this._addr.TryGetValue(symbol, out var incoming)) {
      record?.Add((incoming, symbol, arr));
      return incoming;
    }

    if (this.FlatDescriptors)
      return this.FlatArrayDescriptorArgument(symbol, arr, record);

    var words = 4 + arr.Rank * 2;
    var block = this._entry.InsertAt(this._entryAllocaCount++,
      new IrAlloca(IrType.I16) { Count = words, Name = symbol.Name + ".desc" });
    void Put(int index, IrValue value)
      => this._b.Store(value, this._b.Gep(block, new IrConstantInt(IrType.I16, index), IrType.I16));
    IrValue Word(int value) => new IrConstantInt(IrType.I16, value);
    IrValue Narrow(IrValue wide) => this._b.Cast(IrCastOp.Trunc, wide, IrType.I16);

    if (arr.IsDynamic || symbol.Storage == VariableStorage.Parameter) {
      var descriptor = this.DynDescriptor(symbol, arr.Rank);
      // Forwarding a parameter onward: its two words are already the pair this block wants, and its
      // segment is whatever the original caller's was rather than necessarily the array heap's.
      if (descriptor.Segment is { } forwarded) {
        Put(0, this._b.Load(IrType.I16, forwarded));
        Put(1, this._b.Load(IrType.I16, descriptor.Data));
      } else {
        Put(0, this.SegmentOfBlock(descriptor));
        Put(1, this._b.Cast(IrCastOp.PtrToInt, this._b.Load(IrType.FarPtr, descriptor.Data), IrType.I16));
      }
      for (var k = 0; k < arr.Rank; ++k) {
        Put(4 + k * 2, Narrow(this._b.Load(IrType.I32, descriptor.Lo[k])));
        Put(5 + k * 2, Narrow(this._b.Load(IrType.I32, descriptor.Size[k])));
      }
    } else {
      if (arr.StaticBounds is not { } bounds || bounds.Count != arr.Rank)
        throw new IrLoweringException($"an argument of the static array {symbol.Name} without bounds");
      Put(0, this._b.Call(IrType.I16, this.RuntimeFn("rt_varseg", IrType.I16)));   // near storage: DS
      Put(1, this._b.Cast(IrCastOp.PtrToInt, this.SlotFor(symbol), IrType.I16));
      for (var k = 0; k < arr.Rank; ++k) {
        Put(4 + k * 2, Word(bounds[k].Lower));
        Put(5 + k * 2, Word(bounds[k].Upper - bounds[k].Lower + 1));
      }
    }
    Put(2, Word(ElementByteSize(arr)));
    Put(3, Word(arr.Rank));
    // Only a DYNAMIC array can be re-described by the callee; a static one has its bounds in the
    // compiler and no block to reallocate, so reading anything back would be inventing a change.
    if (record is not null && (arr.IsDynamic || symbol.Storage == VariableStorage.Parameter))
      record.Add((block, symbol, arr));
    return block;
  }

  /// <summary>
  /// Reloads the caller's description of an array from the block a call may have rewritten. The
  /// mirror of <see cref="WriteBackParameterDescriptor"/>, and needed for the same reason: the two
  /// sides describe one array through two sets of cells while the direct emitter still exists.
  /// </summary>
  private void ReadBackArrayDescriptor(IrValue block, VariableSymbol symbol, ArrayType arr) {
    var descriptor = this.DynDescriptor(symbol, arr.Rank);
    if (this.FlatDescriptors) {
      this._b.Store(this._b.Load(IrType.FarPtr, block), descriptor.Data);
      for (var k = 0; k < arr.Rank; ++k) {
        this._b.Store(this._b.Load(IrType.I32, this.FlatDescriptorField(block, 2 + k * 2)), descriptor.Lo[k]);
        this._b.Store(this._b.Load(IrType.I32, this.FlatDescriptorField(block, 3 + k * 2)), descriptor.Size[k]);
      }
      return;
    }
    IrValue Word(int index) => this._b.Load(IrType.I16, this._b.Gep(block, new IrConstantInt(IrType.I16, index), IrType.I16));
    if (descriptor.Segment is { } segmentCell) {
      this._b.Store(Word(0), segmentCell);
      this._b.Store(Word(1), descriptor.Data);
    } else {
      // a block starts at offset 0, so its segment alone names it (FarPointerSplitting)
      this._b.Store(this._b.Call(IrType.FarPtr, this.RuntimeFn(Passes.FarPointerSplitting.BlockAt, IrType.FarPtr, IrType.I16), Word(0)),
        descriptor.Data);
    }
    for (var k = 0; k < arr.Rank; ++k) {
      this._b.Store(this._b.Cast(IrCastOp.SExt, Word(4 + k * 2), IrType.I32), descriptor.Lo[k]);
      this._b.Store(this._b.Cast(IrCastOp.ZExt, Word(5 + k * 2), IrType.I32), descriptor.Size[k]);
    }
  }

  /// <summary>The flat-layout descriptor an array argument passes: its data address and its bounds, static or dynamic.</summary>
  private IrValue FlatArrayDescriptorArgument(VariableSymbol symbol, ArrayType arr,
      List<(IrValue Block, VariableSymbol Symbol, ArrayType Array)>? record) {
    var block = this.FlatDescriptorBlock(symbol, arr.Rank);
    if (arr.IsDynamic || symbol.Storage == VariableStorage.Parameter) {
      var descriptor = this.DynDescriptor(symbol, arr.Rank);
      this.FillFlatDescriptor(block, this._b.Load(IrType.FarPtr, descriptor.Data), arr,
        k => this._b.Load(IrType.I32, descriptor.Lo[k]), k => this._b.Load(IrType.I32, descriptor.Size[k]));
      record?.Add((block, symbol, arr));
      return block;
    }
    if (arr.StaticBounds is not { } bounds || bounds.Count != arr.Rank)
      throw new IrLoweringException($"an argument of the static array {symbol.Name} without bounds");
    this.FillFlatDescriptor(block, this._b.Cast(IrCastOp.BitCast, this.SlotFor(symbol), IrType.FarPtr), arr,
      k => new IrConstantInt(IrType.I32, bounds[k].Lower), k => new IrConstantInt(IrType.I32, bounds[k].Upper - bounds[k].Lower + 1));
    return block;
  }

  /// <summary>The descriptor's element-size field: what one subscript step advances the data pointer by.</summary>
  private static int ElementByteSize(ArrayType arr)
    => arr.Element is StringType or FlexType ? 2 : arr.Element.Size;

  private static IrCallConvention IrConventionOf(CallConvention convention) => convention switch {
    CallConvention.Basic => IrCallConvention.Basic,
    CallConvention.Cdecl => IrCallConvention.Cdecl,
    CallConvention.Stdcall => IrCallConvention.Stdcall,
    CallConvention.Pascal => IrCallConvention.Pascal,
    CallConvention.Fastcall => IrCallConvention.Fastcall,
    CallConvention.Watcall => IrCallConvention.Watcall,
    CallConvention.MsFastcall => IrCallConvention.MsFastcall,
    CallConvention.BcFastcall => IrCallConvention.BcFastcall,
    _ => throw new ArgumentOutOfRangeException(nameof(convention), convention, null),
  };

  /// <summary>A pointer to a BYREF argument: the variable's own slot when the type matches, else a temp copy.</summary>
  private IrValue AddressOfArgument(Expression arg, PbType paramType) {
    // BYVAL override (PB 3.2) against a BYREF parameter: the pointer's own value IS the address the
    // callee writes through, so the argument is the pointer rather than a pointer TO it. A BYVAL
    // override of anything else is not modelled and still declines.
    if (arg is ByValArgExpr byVal && this._model.TypeOf(byVal.Value) is PointerType)
      return this.PointerValue(byVal.Value);
    if (arg is NameExpr && this._model.VariableBindings.TryGetValue(arg, out var sym) && sym.Type.Equals(paramType))
      return this.SlotFor(sym);
    if (arg is CallOrIndexExpr indexed
        && this._model.VariableBindings.TryGetValue(indexed, out var arrSym)
        && arrSym.Type is ArrayType) {
      var (address, element) = this.ElementAddress(indexed);
      if (element.Equals(paramType))
        return this.NearArgument(address, paramType);
    }
    // A record MEMBER is storage like any other, and the callee writes THROUGH it. Falling to the
    // temp copy below turned a BYREF parameter into a BYVAL one without saying so: `CALL Neg(r.A)`
    // left `r.A` alone, where the direct emitter and genuine PBC 3.5 both negate it.
    if (arg is MemberExpr member && this.IsAddressableMember(member, paramType))
      return this.NearArgument(this.MemberLValue(member).Address, paramType);
    // a constant / expression / type-mismatched lvalue: materialize a temporary
    var temp = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(MapType(paramType)) { Name = "byref.tmp" });
    this._b.Store(this.Coerce(this.LowerExpr(arg), this._model.TypeOf(arg), paramType), temp);
    return temp;
  }

  /// <summary>
  /// Whether a member access names a scalar field of the parameter's own type - asked WITHOUT forming
  /// the address, because a shape that is not one has to reach the temp-copy fallback with nothing
  /// emitted in front of it. The shapes accepted are exactly those
  /// <see cref="MemberFieldAddress"/> can address; one it declines throws from there, which is the
  /// whole function declining and is the honest answer.
  /// </summary>
  private bool IsAddressableMember(MemberExpr m, PbType paramType) {
    if (this._model.VariableBindings.TryGetValue(m, out var flat))      // Max.X: one flat dotted variable
      return flat.Type is ScalarType && flat.Type.Equals(paramType);
    var udt = m.Target switch {
      NameExpr when this._model.VariableBindings.TryGetValue(m.Target, out var baseSym) => baseSym.Type as UdtType,
      CallOrIndexExpr ce when this._model.VariableBindings.TryGetValue(ce, out var arrSym)
        => (arrSym.Type as ArrayType)?.Element as UdtType,
      PtrDerefExpr deref => this._model.TypeOf(deref) as UdtType,
      _ => null,
    };
    return udt?.FindField(m.Member) is { ElementCount: 1, Type: ScalarType field } && field.Equals(paramType);
  }

  /// <summary>
  /// The value of a shift count that is known here, looking THROUGH the widening the operand pair was
  /// brought to a common type with. <c>m &amp;&lt;&gt;&gt; 1</c> over a LONG coerces its INTEGER literal
  /// with a sign extension, and a literal wearing a cast is still a literal - asking only whether the
  /// operand is a constant answered no for every rotate over anything wider than the count's own type.
  /// </summary>
  private static long? KnownCount(IrValue value) => value switch {
    IrConstantInt constant => constant.Value,
    IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc, Value: IrConstantInt widened } => widened.Value,
    _ => null,
  };

  /// <summary>
  /// A rotate by a known number of places, as the two shifts it is: the bits that move up, ORed with
  /// the bits that wrap round. <paramref name="places"/> has already been reduced modulo the width,
  /// so both shift counts are strictly inside it and neither is the undefined shift-by-width.
  /// </summary>
  private IrValue LowerRotate(IrValue value, int places, IrType type, bool left) {
    if (places == 0)
      return value;                                    // a whole turn is no turn
    var up = left ? places : type.Bits - places;
    return this._b.Or(
      this._b.Binary(IrBinaryOp.Shl, value, new IrConstantInt(type, up)),
      this._b.Binary(IrBinaryOp.LShr, value, new IrConstantInt(type, type.Bits - up)));
  }

  /// <summary>
  /// The pb36 shift and rotate OPERATORS over an integer of width W. Arithmetic or logical right
  /// shift is the operand's own signedness, exactly as the direct emitter picks SAR or SHR.
  ///
  /// <para>
  /// Every count is defined, whatever the target does with one: a shift by W or more (or by a
  /// negative count, read unsigned) shifts every bit out - <c>&lt;&lt;</c> and <c>&gt;&gt;&gt;</c>
  /// give 0, an arithmetic <c>&gt;&gt;</c> gives the sign fill - and a rotate turns by the count
  /// modulo W. No IR shift this emits is by W or more, which is the case targets disagree about (the
  /// 8086 does not mask its count, a 186 and later mask it to five bits, x64 to six): a run-time
  /// count is masked to W-1 and the out-of-range answer selected beside it. A rotate needs no select
  /// at all, because <c>(x &lt;&lt; n) OR (x &gt;&gt;&gt; ((W - n) AND (W - 1)))</c> is x itself for
  /// n = 0.
  /// </para>
  /// </summary>
  private IrValue LowerShiftOperator(BinaryOp op, IrValue value, Expression countExpression, PbType countPb,
      PbType arithPb, bool signed) {
    var ty = value.Type;
    var width = ty.Bits;
    var raw = this.LowerExpr(countExpression);
    var count = this.Coerce(raw, countPb, arithPb);
    var rotate = op is BinaryOp.RotateLeft or BinaryOp.RotateRight;
    var shiftOp = op switch {
      BinaryOp.ShiftLeft => IrBinaryOp.Shl,
      BinaryOp.ShiftRightArith when signed => IrBinaryOp.AShr,
      _ => IrBinaryOp.LShr,
    };
    if (KnownCount(count) is { } places) {
      if (rotate)
        return this.LowerRotate(value, (int)(((places % width) + width) % width), ty, op == BinaryOp.RotateLeft);
      // the count as a constant of the operand's type, not the widening that produced it: a
      // selector that shifts by an immediate (the 386's SHLD/SHRD) asks for a constant
      if (places >= 0 && places < width)
        return this._b.Binary(shiftOp, value, new IrConstantInt(ty, places));
      return shiftOp == IrBinaryOp.AShr
        ? this._b.Binary(IrBinaryOp.AShr, value, new IrConstantInt(ty, width - 1))
        : new IrConstantInt(ty, 0);
    }
    var mask = new IrConstantInt(ty, width - 1);
    var n = this._b.And(count, mask);
    if (rotate) {
      var back = this._b.And(this._b.Sub(new IrConstantInt(ty, 0), n), mask);
      var (up, down) = op == BinaryOp.RotateLeft ? ((IrValue)n, (IrValue)back) : (back, n);
      return this._b.Or(this._b.Binary(IrBinaryOp.Shl, value, up), this._b.Binary(IrBinaryOp.LShr, value, down));
    }
    return this._b.Select(this.CountAtLeastWidth(raw, countPb, count, width), shiftOp == IrBinaryOp.AShr
        ? this._b.Binary(IrBinaryOp.AShr, value, mask)
        : new IrConstantInt(ty, 0),
      this._b.Binary(shiftOp, value, n));
  }

  /// <summary>
  /// Whether a run-time shift count is W or more, read UNSIGNED in the count's own integer type, so a
  /// negative count is out of range too and a count wider than the shifted value is not truncated
  /// into range first. A non-integral count is asked after its conversion to the operand's type.
  /// </summary>
  private IrValue CountAtLeastWidth(IrValue raw, PbType countPb, IrValue converted, int width) {
    var probe = countPb is ScalarType { IsFloat: false } && raw.Type.IsInteger ? raw : converted;
    return this._b.Cmp(IrCmpPred.Uge, probe, new IrConstantInt(probe.Type, width));
  }

  private IrValue LowerUnary(UnaryExpr u) {
    var pb = this._model.TypeOf(u);
    if (this._model.EffectiveDialect.HasMbfStorage() && pb is ScalarType { IsFloat: true })
      pb = PbType.Ext; // Negation changes the sign without narrowing an MBF value through IEEE storage.
    var ty = MapType(pb);
    var operand = this.Coerce(this.LowerExpr(u.Operand), this._model.TypeOf(u.Operand), pb);
    return u.Op switch {
      UnaryOp.Negate when ty.IsFloat => this._b.FNeg(operand),
      UnaryOp.Negate => this._b.Binary(IrBinaryOp.Sub, new IrConstantInt(ty, 0), operand),
      UnaryOp.Not => this._b.Xor(operand, new IrConstantInt(ty, -1)),
      _ => throw new IrLoweringException($"unary {u.Op}"),
    };
  }

  private IrValue LowerBinary(BinaryExpr expr) {
    var leftPb = this._model.TypeOf(expr.Left);
    var rightPb = this._model.TypeOf(expr.Right);
    var resultPb = this._model.TypeOf(expr);
    return expr.Op switch {
      BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.Greater
        or BinaryOp.LessEqual or BinaryOp.GreaterEqual when leftPb is WideIntType || rightPb is WideIntType
        => this.LowerWideComparison(expr, resultPb),
      BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.Greater
        or BinaryOp.LessEqual or BinaryOp.GreaterEqual => leftPb is StringType or FlexType or FixedStringType or AsciizType
          ? this.LowerStringComparison(expr, resultPb)
          : leftPb is UdtType
            ? this.LowerUdtComparison(expr, resultPb)
            : this.LowerComparison(expr, leftPb, rightPb, resultPb),
      _ => this.LowerArithmetic(expr, leftPb, rightPb, resultPb),
    };
  }

  private IrValue LowerArithmetic(BinaryExpr expr, PbType leftPb, PbType rightPb, PbType resultPb) {
    // A FLOATING expression is computed at the x87's own width, not at the width its declared type
    // names. That is PowerBASIC's rule and not a liberty: the type of `H?/3` is SINGLE, and genuine
    // PBC still divides in the register and prints 66.66667, where rounding to SINGLE first would
    // give 66.66666. The declared type chooses the FORMATTER; it does not round the value.
    //
    // PowerBASIC narrows at declared storage. BASICA/GW instead round every arithmetic result to
    // their MBF precision; RoundInterpreterFloat records that boundary before the next use.
    var arithPb = resultPb is ScalarType { IsFloat: true } ? PbType.Ext : resultPb;
    var resultTy = MapType(arithPb);
    var signed = resultPb is ScalarType { Signed: true };
    var l = this.Coerce(this.LowerExpr(expr.Left), leftPb, arithPb);
    if (resultTy.IsInteger && expr.Op is BinaryOp.ShiftLeft or BinaryOp.ShiftRightArith or BinaryOp.ShiftRightLogical
          or BinaryOp.RotateLeft or BinaryOp.RotateRight)
      return this.LowerShiftOperator(expr.Op, l, expr.Right, rightPb, arithPb, signed);
    var r = this.Coerce(this.LowerExpr(expr.Right), rightPb, arithPb);

    switch (expr.Op) {
      case BinaryOp.Eqv:
        return this._b.Xor(this._b.Xor(l, r), new IrConstantInt(resultTy, -1));
      case BinaryOp.Imp:
        return this._b.Or(this._b.Xor(l, new IrConstantInt(resultTy, -1)), r);
      case BinaryOp.Power:
        if (!resultTy.IsFloat)
          throw new IrLoweringException("integer exponentiation");   // PB ^ yields a floating result
        return this.RoundInterpreterFloat(
          this._b.Call(resultTy, this.RuntimeFn($"llvm.pow.f{resultTy.Bits}", resultTy, resultTy, resultTy), l, r),
          resultPb);
    }

    var op = expr.Op switch {
      BinaryOp.Add => resultTy.IsFloat ? IrBinaryOp.FAdd : IrBinaryOp.Add,
      BinaryOp.Subtract => resultTy.IsFloat ? IrBinaryOp.FSub : IrBinaryOp.Sub,
      BinaryOp.Multiply => resultTy.IsFloat ? IrBinaryOp.FMul : IrBinaryOp.Mul,
      BinaryOp.Divide => IrBinaryOp.FDiv,
      BinaryOp.IntegerDivide => signed ? IrBinaryOp.SDiv : IrBinaryOp.UDiv,
      BinaryOp.Modulo => signed ? IrBinaryOp.SRem : IrBinaryOp.URem,
      BinaryOp.And => IrBinaryOp.And,
      BinaryOp.Or => IrBinaryOp.Or,
      BinaryOp.Xor => IrBinaryOp.Xor,
      _ => throw new IrLoweringException($"unsupported binary op {expr.Op}"),
    };
    // A zero divisor raises Error 11, and that guard belongs to the LANGUAGE rather than to an
    // $ERROR option - PB raises it whether or not any checking is armed. Emitted here rather than
    // left to each back end, so no back end has to carry its own.
    //
    // The constant cases are settled HERE rather than left to SCCP, which is the direct emitter's
    // O0220 said in the IR. Leaving them would work for most programs and fail for the ones that
    // matter: a function with an armed error handler is skipped by the whole optimizer, so the
    // comparison would survive with a literal on both sides and reach a selector that has no form
    // for it.
    if (op is IrBinaryOp.SDiv or IrBinaryOp.UDiv or IrBinaryOp.SRem or IrBinaryOp.URem)
      switch (r) {
        case IrConstantInt { Value: not 0 }:
          break;                                   // a constant that cannot be zero cannot trap
        case IrConstantInt:
          this.RaiseWhen(IrBuilder.ConstBool(true), 11, "division by zero");
          break;                                   // ...and one that IS zero always does
        default:
          this.RaiseWhen(this._b.Cmp(IrCmpPred.Eq, r, new IrConstantInt(resultTy, 0)), 11, "division by zero");
          break;
      }
    var result = this._checkOverflow && op is IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
      ? this.CheckedArithmetic(op, l, r, resultTy, signed)
      : this._b.Binary(op, l, r);
    return this._model.EffectiveDialect.IsGwBasica() && resultPb == PbType.Single
        && op is IrBinaryOp.FAdd or IrBinaryOp.FSub or IrBinaryOp.FMul or IrBinaryOp.FDiv
      ? this.RoundInterpreterSingleArithmetic(result)
      : this.RoundInterpreterFloat(result, resultPb);
  }

  private IrAlloca? _mbf32Result;
  private IrAlloca? _mbf64Result;

  /// <summary>Interpreter literals and arithmetic cross their MBF precision boundary before the next consumer.</summary>
  private IrValue RoundInterpreterFloat(IrValue value, PbType resultType) {
    if (!this._model.EffectiveDialect.HasMbfStorage()
        || resultType is not ScalarType { Kind: ScalarKind.Single or ScalarKind.Double } scalar)
      return value;
    var storageType = scalar.Kind == ScalarKind.Double ? IrType.Mbf64 : IrType.Mbf32;
    // The existing address-bound conversions express rounding, underflow and overflow together.
    // MBF cells cannot be promoted/forwarded, so optimization retains this observable boundary.
    // Each load captures an SSA value, so sequential operations can share one cell per precision.
    ref var slot = ref (scalar.Kind == ScalarKind.Double
      ? ref this._mbf64Result : ref this._mbf32Result);
    slot ??= this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(storageType) { Name = "mbf.result" });
    this._b.Store(this._b.Cast(IrCastOp.FPToMbf, value, storageType), slot);
    return this._b.Cast(IrCastOp.MbfToFP, this._b.Load(storageType, slot), IrType.F80);
  }

  /// <summary>
  /// The Error 6 trap <c>$ERROR OVERFLOW ON</c> arms, asked without a flags register. The direct
  /// emitter reads OF straight off the ADD/SUB/IMUL it has just emitted (a JNO over the raise); a
  /// target-independent IR has no such thing, so the identical question is put in arithmetic every
  /// back end already has.
  ///
  /// For + and - that is the textbook sign rule, exact in the operand's own width: an addition
  /// overflows exactly when both operands share a sign the sum does not, and a subtraction exactly
  /// when the operands differ in sign and the difference takes the subtrahend's. Unsigned types have
  /// no OF to read either - their wrap is a carry, which is one unsigned compare.
  ///
  /// A multiply has no such rule, so it is done one width up, where the product is exact, and range
  /// checked before being truncated back.
  /// </summary>
  private IrValue CheckedArithmetic(IrBinaryOp op, IrValue l, IrValue r, IrType ty, bool signed) {
    if (op == IrBinaryOp.Mul)
      return this.CheckedMultiply(l, r, ty, signed);

    var sum = this._b.Binary(op, l, r);
    IrValue overflowed;
    if (!signed)
      // an unsigned + carries exactly when the sum comes out below an operand, and an unsigned -
      // borrows exactly when the minuend was below the subtrahend
      overflowed = op == IrBinaryOp.Add
        ? this._b.Cmp(IrCmpPred.Ult, sum, l)
        : this._b.Cmp(IrCmpPred.Ult, l, r);
    else {
      var operandSigns = this._b.Xor(l, r);
      // + wants the operands to have AGREED in sign (~(l^r)); - wants them to have differed
      var interesting = op == IrBinaryOp.Add
        ? this._b.Xor(operandSigns, new IrConstantInt(ty, -1))
        : (IrValue)operandSigns;
      var movedAway = this._b.Xor(sum, l);           // ... and the result to disagree with the left one
      overflowed = this._b.Cmp(IrCmpPred.Slt, this._b.And(interesting, movedAway), new IrConstantInt(ty, 0));
    }
    this.RaiseWhen(overflowed, 6, "overflow");
    return sum;
  }

  /// <summary>The checked multiply: exact one width up, then range-checked back down.</summary>
  private IrValue CheckedMultiply(IrValue l, IrValue r, IrType ty, bool signed) {
    // An UNSIGNED product WRAPS. The Error 6 trap $ERROR OVERFLOW arms is the one the direct emitter
    // takes off IMUL's overflow flag, and that flag answers a SIGNED question; PB's own battery says
    // so out loud - DIFF105 multiplies two DWORDs of 100000 and expects 1410065408, "wraps and never
    // traps". Checking it here would raise where the language returns a number, and it also cost the
    // widening to a 64-bit intermediate that this back end has no register for.
    if (!signed)
      return this._b.Binary(IrBinaryOp.Mul, l, r);
    if (ty.Bits >= 64)
      throw new IrLoweringException(
        "$ERROR OVERFLOW ON over a 64-bit multiply (there is no wider integer to hold the exact product)");
    var wide = IrType.Integer(ty.Bits * 2, signed);
    var product = this._b.Binary(IrBinaryOp.Mul,
      signed ? this._b.SExt(l, wide) : this._b.ZExt(l, wide),
      signed ? this._b.SExt(r, wide) : this._b.ZExt(r, wide));

    var highest = signed ? (1L << (ty.Bits - 1)) - 1 : (1L << ty.Bits) - 1;
    var outside = signed
      ? this._b.Or(this._b.Cmp(IrCmpPred.Slt, product, new IrConstantInt(wide, -(1L << (ty.Bits - 1)))),
                   this._b.Cmp(IrCmpPred.Sgt, product, new IrConstantInt(wide, highest)))
      : (IrValue)this._b.Cmp(IrCmpPred.Ugt, product, new IrConstantInt(wide, highest));
    this.RaiseWhen(outside, 6, "overflow");
    return this._b.Trunc(product, ty);
  }

  private IrValue LowerComparison(BinaryExpr expr, PbType leftPb, PbType rightPb, PbType resultPb) {
    var (cmpPb, isFloat, signed) = CommonCompareType(leftPb, rightPb);
    var l = this.Coerce(this.LowerExpr(expr.Left), leftPb, cmpPb);
    var r = this.Coerce(this.LowerExpr(expr.Right), rightPb, cmpPb);
    var pred = expr.Op switch {
      BinaryOp.Equal => isFloat ? IrCmpPred.Foeq : IrCmpPred.Eq,
      BinaryOp.NotEqual => isFloat ? IrCmpPred.Fone : IrCmpPred.Ne,
      BinaryOp.Less => isFloat ? IrCmpPred.Folt : signed ? IrCmpPred.Slt : IrCmpPred.Ult,
      BinaryOp.LessEqual => isFloat ? IrCmpPred.Fole : signed ? IrCmpPred.Sle : IrCmpPred.Ule,
      BinaryOp.Greater => isFloat ? IrCmpPred.Fogt : signed ? IrCmpPred.Sgt : IrCmpPred.Ugt,
      BinaryOp.GreaterEqual => isFloat ? IrCmpPred.Foge : signed ? IrCmpPred.Sge : IrCmpPred.Uge,
      _ => throw new IrLoweringException($"comparison {expr.Op}"),
    };
    return this._b.SExt(this._b.Cmp(pred, l, r), MapType(resultPb));
  }

  /// <summary>
  /// A metastatement is a compile-time directive, and most carry no runtime semantics at all for a
  /// target-independent IR - they steer the direct emitter's policy or its target, which each IR back
  /// end decides for itself. Those are ignored, because declining on them kept most of the corpus off
  /// the IR path for no reason: <c>$OPTIMIZE</c> and <c>$CPU</c> alone account for the majority of
  /// every metastatement in the battery.
  ///
  /// <c>$ERROR … ON</c> is the one that is not policy: it arms the Error 6/9/11 traps, which are
  /// observable behaviour this lowering does not emit. A program that turns a check <b>on</b>
  /// therefore declines - silently dropping its traps would be a miscompile, not a missing
  /// optimization. Anything unrecognized declines too, so a metastatement with semantics added later
  /// is refused by default rather than ignored by accident.
  /// </summary>
  private void LowerMeta(MetaStmt meta) {
    var arm = meta.Arguments.Count > 0 ? meta.Arguments[0].Text : "";
    var on = meta.Arguments.Count >= 2 && meta.Arguments[^1].Text.Equals("ON", StringComparison.OrdinalIgnoreCase);
    switch (meta.Command.ToUpperInvariant()) {
      case "EVENT" when arm.Equals("OFF", StringComparison.OrdinalIgnoreCase):
        this._eventPolling = false;
        return;
      case "EVENT" when arm.Equals("ON", StringComparison.OrdinalIgnoreCase):
        this._eventPolling = true;
        return;
      case "OPTIMIZE":   // optimizer policy - the IR path runs its own pipeline
      case "CPU":        // the instruction-set floor of the DOS emitter; an IR back end picks its own
      // $COMPILE UNIT / EXE says what KIND of artefact to produce. It is output policy, not runtime
      // semantics: the procedures in a unit mean exactly what they would in a program, and refusing
      // it kept every unit off the IR path over a directive that describes the file being written.
      case "COMPILE":
      // $IF / $ELSEIF / $ELSE / $ENDIF are resolved by the preprocessor; whatever survives to here is
      // the directive itself, with the branch it selected already spliced in
      case "IF":
      case "ELSEIF":
      case "ELSE":
      case "ENDIF":
      // $LINK names another source to compile alongside - also preprocessor-time
      case "LINK":
      // $STRING sizes the string heap, and the emitter reads it from model.MetaStatements in a
      // pre-pass rather than when it reaches the statement. That matters: a routed module body never
      // executes the statement list, so a directive applied DURING emission would be silently lost -
      // this one is not, which is why it is safe to ignore here
      case "STRING":
      // $COMPAT selects observable runtime semantics. TryLowerModule copied both the source and
      // effective dialect onto IrModule before lowering any statement, so the directive itself has
      // no instruction to emit and every detached back end can still make the dialect-aware choice.
      case "COMPAT":
      // $DYNAMIC / $STATIC choose the storage CLASS of every array DIMed after them, and the BINDER
      // is what reads them: it carries the mode across the declarations and marks each array symbol
      // accordingly, so by the time a statement reaches this lowering the decision has already been
      // taken and is in the symbol. There is nothing left to emit, and the array that follows lowers
      // as the class it was bound to.
      case "DYNAMIC":
      case "STATIC":
      // $SEGMENT places the procedures after it in a code segment, which the binder recorded on each
      // of them (ProcedureSymbol.CodeSegment); the statement itself does nothing where it stands
      case "SEGMENT":
      // $ISA picks what happens to an instruction the declared CPU cannot execute - native, emulated,
      // or an error. It is policy the CODE GENERATOR holds, read out of model.MetaStatements by
      // RuntimeIsaPolicyForRuntime in a pre-pass, which is the same argument $STRING above is ignored
      // on: a routed module body never executes the statement list, so a directive applied during
      // emission would be lost - and this one is not, because it was never applied there.
      case "ISA":
      case "FPU":
      case "X87":
      // $OPTION is four arms and not one of them is a statement. SIGNED changes the RESULT TYPE the
      // binder gives VARPTR/VARSEG and their relatives; VIDEO sets model.FastVideo, which the codegen
      // reads off the MODEL; CNTLBREAK installs an INT 23h handler from a codegen PRE-PASS over
      // model.MetaStatements; GOSUB permits a spelling and emits nothing anywhere. All four are
      // therefore already in force for a routed module body, which never executes the statement list -
      // the same argument $STRING above is ignored on, and it has to be made per arm rather than for
      // the keyword, because an arm that WERE a statement would be silently dropped here.
      case "OPTION":
      // $STACK n sizes the image's stack segment, which the codegen reads from model.MetaStatements
      // before it emits anything - the same pre-pass $STRING goes through, for the same reason.
      case "STACK":
      // $DIM ALL / $DIM ARRAY would require a declaration before use. Neither back end implements it
      // and the direct emitter emits nothing for it, so ignoring it here is the direct path's own
      // behaviour rather than a new claim.
      case "DIM":
      // $FLOAT NPX / EMULATE / PROCEDURE chooses how floating point is REACHED, which is a property of
      // the target rather than of a statement: RuntimeTargetForRuntime reads it out of
      // model.MetaStatements in a pre-pass and folds X87 into the feature set. That is the same
      // pre-pass $CPU and $ISA go through, and the same reason ignoring it here loses nothing - a
      // routed module body never executes the statement list, and this directive was never applied
      // there to begin with.
      case "FLOAT":
        return;
      // $ERROR BOUNDS ON: every subscript is checked against its dimension and Error 9 raised when it
      // falls outside (-EB presets it, see SemanticModel.DefaultRuntimeChecks)
      case "ERROR" when arm.Equals("BOUNDS", StringComparison.OrdinalIgnoreCase):
        this._checkBounds = on;
        return;
      // $ERROR OVERFLOW ON: integer +, - and * raise Error 6 when they wrap (see CheckedArithmetic)
      case "ERROR" when arm.Equals("OVERFLOW", StringComparison.OrdinalIgnoreCase):
        this._checkOverflow = on;
        if (on && this._module is { } overflowModule)
          overflowModule.HasOverflowChecking = true;
        return;
      // $ERROR NUMERIC ON: the FOR counter increment is the one place this raises - see LowerFor
      case "ERROR" when arm.Equals("NUMERIC", StringComparison.OrdinalIgnoreCase):
        this._checkNumeric = on;
        return;
      // $ERROR STACK ON: each procedure entry probes for headroom - see _checkStack, which is read
      // from the directives rather than set here, because this handler never runs for a procedure
      case "ERROR" when arm.Equals("STACK", StringComparison.OrdinalIgnoreCase):
        return;
      // $ERROR CONTRACTS ON|OFF (pb36): whether REQUIRE is checked - see LowerRequire
      case "ERROR" when arm.Equals("CONTRACTS", StringComparison.OrdinalIgnoreCase):
        this._checkContracts = on;
        return;
      case "ERROR" when arm.Equals("ALL", StringComparison.OrdinalIgnoreCase):
        this._checkBounds = this._checkOverflow = this._checkNumeric = this._checkContracts = on;
        if (on && this._module is { } allModule)
          allModule.HasOverflowChecking = true;
        return;
      case "ERROR" when meta.Arguments.Count >= 2 && !on:
        return;          // turning a check OFF is exactly what this lowering already assumes
      case "ERROR":
        throw new IrLoweringException($"$ERROR {arm} ON arms a runtime trap the IR lowering does not emit");
      default:
        throw new IrLoweringException($"metastatement ${meta.Command}");
    }
  }

  /// <summary>
  /// Maps a PB type for a lowered value, Microsoft Binary Format included.
  ///
  /// MBF used to be refused here, which kept every BASICA and GW-BASIC program with a SINGLE variable
  /// off the IR path entirely. It is carried instead: the IR type system already distinguishes it
  /// (<see cref="IrFloatFormat.Mbf"/>). The x86-16 selector converts supported address-bound cells;
  /// C and LLVM decline on the type rather than silently substituting IEEE. Carrying a fact and
  /// refusing it where unsupported is what a type system is for; refusing to record it loses the
  /// program.
  ///
  /// The BASIC writer does act on it, by dropping it: pb35 has no MBF, so a rendered SINGLE is IEEE
  /// and the writer says so rather than pretending the storage survived.
  /// </summary>
  private static IrType MapType(PbType type) => IrTypeMapper.Map(type);

  private static (PbType Type, bool IsFloat, bool Signed) CommonCompareType(PbType left, PbType right) {
    // FIX and BCD compare as the numbers they hold: the cell of one is a scaled integer and of the
    // other ten bytes of x87, and neither is comparable to anything without being read first
    var (a, b) = (Valued(left), Valued(right));
    if (a is not ScalarType sa || b is not ScalarType sb)
      throw new IrLoweringException("comparison of non-scalar operands");
    // A float comparison happens at the x87's OWN width, never at the narrower operand's declared
    // one. PB rounds a float when it is STORED and not before (see InstructionSelector.FloatCell), so
    // a SINGLE cell and an unrounded eighty-bit intermediate are two different numbers and the
    // compare has to be able to say so. Taking the max of the two DECLARED widths rounded the wider
    // side down to meet the narrower: with sg holding the SINGLE 1/3,
    //
    //   IF sg = 1 / 3 THEN ...
    //
    // narrowed the folded quotient to a float as well, whereupon the two were bit-identical and the
    // branch was taken. Genuine PBC 3.50 says they are NOT equal (oracle-checked), and so does the
    // direct emitter, which compares whatever the x87 holds. Widening instead of narrowing costs
    // nothing where both sides are the same width - the wider format holds the narrower exactly.
    if (sa.IsFloat || sb.IsFloat)
      return (PbType.Ext, true, true);
    // Integer comparison is NOT simply "signed if either side is". PB's rule turns on whether the
    // unsigned operand has a signed type wide enough to hold it, and the direct emitter states it at
    // CodeGenerator.Expressions' isComparison branch, which this mirrors:
    //
    //   * a DWORD has no signed 32-bit counterpart, so a comparison involving one runs UNSIGNED and
    //     reads the signed side as unsigned - 4000000000 > 100 is TRUE and 4000000000 > -1 is FALSE.
    //     A wider QUAD or float operand keeps the widened compare instead.
    //   * two unsigned operands compare unsigned at the width that holds them.
    //   * a WORD or BYTE against a signed type compares SIGNED, widened to the next signed size that
    //     holds the unsigned one (WORD -> LONG, BYTE -> INTEGER), so its value stays positive:
    //     50000 > -1 is TRUE and not a 16-bit -15536 > -1.
    //
    // Getting this wrong does not fail loudly - it silently answers the other way for exactly the
    // values above the signed maximum, which is where DIFF61 lives.
    //   * a QWORD is the DWORD case one size up: no signed type holds it, so any comparison with one
    //     runs UNSIGNED at 64 bits (18446744073709551615 > 1 is TRUE, as is > -1 read unsigned).
    var width = Math.Max(sa.ByteSize, sb.ByteSize);
    if ((!sa.Signed && sa.ByteSize == 8) || (!sb.Signed && sb.ByteSize == 8))
      return (new ScalarType(ScalarKind.QWord, 8, false, false), false, false);
    var dwordOperand = (!sa.Signed && sa.ByteSize == 4) || (!sb.Signed && sb.ByteSize == 4);
    if (dwordOperand && width <= 4)
      return (new ScalarType(ScalarKind.Long, 4, false, false), false, false);
    if (!sa.Signed && !sb.Signed)
      return (new ScalarType(ScalarKind.Long, width > 2 ? 4 : 2, false, false), false, false);
    if (sa.Signed != sb.Signed && width <= 4) {
      var unsignedSide = sa.Signed ? sb : sa;
      width = Math.Max(width, unsignedSide.ByteSize == 1 ? 2 : 4);
    }
    return (new ScalarType(ScalarKind.Long, width, true, false), false, true);
  }

  /// <summary>
  /// The x87 scalar an MBF cell converts through. Microsoft Binary Format is STORAGE - the x87
  /// cannot add two of them - so a value is converted the moment it is used and back when it is
  /// stored. MBF32's low exponent range cannot survive an IEEE single, while MBF64 has 56
  /// significant bits that cannot survive an IEEE double. Both need x87 extended between the
  /// explicit MBF boundaries at storage and after interpreter arithmetic operations.
  /// </summary>
  private static ScalarType IeeeFormOf(MbfType mbf) => PbType.Ext;

  /// <summary>
  /// The value form of a PB type - what arithmetic on it happens AT. FIX/BCD compute as x87 extended;
  /// MBF cells compute as the IEEE/x87 type that can preserve their storage precision.
  /// </summary>
  private static PbType Valued(PbType type) => type switch {
    BcdType => PbType.Ext,
    MbfType mbf => IeeeFormOf(mbf),
    PointerType => PbType.Dword,
    _ => type,
  };

  /// <summary>
  /// One of the FIX scaling helpers applied to a value on the x87: <c>rt_fix_down</c> divides by ten
  /// to the pbvFixDigits power (the load path), <c>rt_fix_up</c> multiplies and rounds to the nearest
  /// integer (the store path). Both take and answer with ST(0), which is why they are calls rather
  /// than arithmetic: the exponent is a runtime cell, not a constant this pass may fold.
  /// </summary>
  private IrValue FixScale(string routine, IrValue value)
    => this._b.Call(IrType.F80, this.RuntimeFn(routine, IrType.F80, IrType.F80), value);

  private IrValue Coerce(IrValue value, PbType from, PbType to) {
    if (from is WideIntType || to is WideIntType)
      return this.CoerceWide(value, from, to);
    if (this._model.EffectiveDialect.IsGwBasica() && to is MbfType { IsDouble: false }
        && from is MbfType { IsDouble: true } or ScalarType { Kind: ScalarKind.Double })
      return this._b.Cast(IrCastOp.FPToMbf, this.NarrowInterpreterSingle(value, from), MapType(to));
    // MBF on either side: convert to IEEE to compute, and back to MBF to store. Recording the format
    // in the IR is only worth anything if the conversions it implies are emitted too - a type nobody
    // converts is a type nobody honoured.
    if (from is MbfType fromMbf) {
      var ieee = IeeeFormOf(fromMbf);
      return this.Coerce(this._b.Cast(IrCastOp.MbfToFP, value, MapType(ieee)), ieee, to);
    }
    if (to is MbfType toMbf) {
      var ieee = IeeeFormOf(toMbf);
      return this._b.Cast(IrCastOp.FPToMbf, this.Coerce(value, from, ieee), MapType(to));
    }
    // FIX / BCD on either side, for the same reason and by the same shape: the cell is not the value.
    // A BCD cell already holds x87 extended, so only its TYPE changes; a FIX cell holds the value
    // scaled by ten to a digit count nothing here may read, so the conversion is a call to the
    // runtime that owns the count. Skipping straight to a compile-time divide would be right until
    // pbvFixDigits changed, and then silently wrong.
    if (from is BcdType fromBcd) {
      var scaled = fromBcd.IsFixedPoint
        ? this.FixScale("rt_fix_down", this._b.Cast(IrCastOp.SIToFP, value, IrType.F80))
        : value;
      return this.Coerce(scaled, PbType.Ext, to);
    }
    if (to is BcdType toBcd) {
      var extended = this.Coerce(value, from, PbType.Ext);
      return toBcd.IsFixedPoint
        ? this._b.Cast(IrCastOp.FPToSI, this.FixScale("rt_fix_up", extended), IrType.I64)
        : extended;
    }
    if (from is PointerType)
      from = PbType.Dword;   // LowerExpr reads a pointer as its DWORD
    if (from is not ScalarType sf || to is not ScalarType st)
      throw new IrLoweringException("coercion between non-scalar types");
    var toTy = MapType(to);
    if (value.Type.Equals(toTy))
      return value;

    if (!sf.IsFloat && !st.IsFloat) {
      if (toTy.Bits > value.Type.Bits)
        return this._b.Cast(sf.Signed ? IrCastOp.SExt : IrCastOp.ZExt, value, toTy);
      if (toTy.Bits < value.Type.Bits)
        return this._b.Trunc(value, toTy);
      return value;
    }
    if (sf.IsFloat && st.IsFloat)
      return this._b.Cast(toTy.Bits > value.Type.Bits ? IrCastOp.FPExt : IrCastOp.FPTrunc, value, toTy);
    if (!sf.IsFloat && st.IsFloat)
      return this._b.Cast(sf.Signed ? IrCastOp.SIToFP : IrCastOp.UIToFP, value, toTy);
    // BASIC ROUNDS a real on its way into an integer variable - n% = 2.7 is 3, not 2 - so this is
    // the rounding conversion, not the truncating one FIX/INT ask for.
    //
    // WHICH rounding is a dialect fact, and the IR carries it rather than flattening both to one
    // opcode. The BASCOM lineage (QuickBASIC 1.0 to 3.0) rounds half AWAY from zero - CINT(2.5) is 3
    // and CINT(-2.5) is -3, oracle-verified - where QB 4.x and PowerBASIC take the FPU's
    // round-half-to-even. Flattening them made every QB 1-3 program round the pb35 way on this path,
    // which the rendered-BASIC harness caught as a disagreement on qb10/qb20/qb30 DIFF02.
    //
    // It is spelled as a named runtime call, not a second cast opcode, because that is what lets each
    // back end decide: the pb35 writer expands it into the arithmetic that reproduces it, and a back
    // end with no such entry declines instead of rounding the other way.
    // $ERROR OVERFLOW ON: a real that will not FIT the integer traps with Error 6, and the check has
    // to happen BEFORE the conversion. FISTP stores a sentinel (8000_0000h for a LONG) when the value
    // is out of range and sets the Invalid-Operation flag beside it; the flag is the natural thing to
    // read and the wrong thing to rely on, so the limits are compared instead - which is what the
    // direct emitter does, and what DIFF105 pins.
    //
    // SIGNED only. An unsigned conversion WRAPS: PB multiplies two DWORDs of 100000 and answers
    // 1410065408 rather than raising, so range-checking one would trap where the language returns a
    // number.
    if (this._checkOverflow && st.Signed)
      this.RaiseWhen(this.OutsideIntegerRange(value, st), 6, "overflow");
    if (st.Signed && this._model.EffectiveDialect.IsBascomRuntime()) {
      // The call ANSWERS A FLOAT and the narrowing is a separate cast, which is what lets the x86-16
      // back end reach it: a routine that answered the integer directly would need one ABI per result
      // width, where this one is the ordinary ST(0)-in, ST(0)-out shape rt_fix_down already uses. The
      // narrowing is exact rather than a second rounding - the operand is integral by construction,
      // so FPToSIRound and a truncation agree on it, and FPToSIRound is the one every back end
      // already selects for CINT.
      var rounded = this._b.Call(IrType.F80, this.RuntimeFn("rt_round_half_away", IrType.F80, value.Type), value);
      return this._b.Cast(IrCastOp.FPToSIRound, rounded, toTy);
    }
    // Both arms ROUND. The unsigned one is a separate opcode rather than the truncating FPToUI for
    // the reason the signed pair is two opcodes: PB's b?? = 3.5 is 4 exactly as its i% = 3.5 is, and
    // spelling it FPToUI made the C and LLVM back ends answer 3 while the x86-16 one answered 4.
    return this._b.Cast(st.Signed ? IrCastOp.FPToSIRound : IrCastOp.FPToUIRound, value, toTy);
  }

  /// <summary>
  /// True when <paramref name="value"/> lies outside what <paramref name="target"/> can hold. The
  /// comparison is made in the FLOAT the value already is: converting first is what the check exists
  /// to guard against, so it cannot be part of the question.
  /// </summary>
  private IrValue OutsideIntegerRange(IrValue value, ScalarType target) {
    var bits = target.ByteSize * 8;
    var lowest = -(double)(1UL << (bits - 1));
    var highest = (double)((1UL << (bits - 1)) - 1);
    // ...and the bound itself is inclusive: rounding carries a value up to the next integer, so the
    // limit that must not be crossed is half a unit beyond the last representable one
    return this._b.Or(
      this._b.Cmp(IrCmpPred.Folt, value, new IrConstantFloat(value.Type, lowest - 0.5)),
      this._b.Cmp(IrCmpPred.Fogt, value, new IrConstantFloat(value.Type, highest + 0.5)));
  }
}
