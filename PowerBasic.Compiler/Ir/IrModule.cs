using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// A translation unit: the globals and functions produced from one HIR program.
/// This is the root the middle-end optimizes and the backends consume.
/// </summary>
public sealed class IrModule(string name, Dialect dialect = Dialect.Pb35, Dialect? compatDialect = null) {

  private readonly List<IrFunction> _functions = [];
  private readonly List<IrGlobalVariable> _globals = [];
  private readonly Dictionary<string, IrGlobalVariable> _internedStrings = new(StringComparer.Ordinal);

  /// <summary>Monotonic, so a literal's name can never collide with one whose global was removed.</summary>
  private int _stringOrdinal;

  /// <summary>A name for the module (typically the source file).</summary>
  public string Name { get; } = name;

  /// <summary>The dialect whose source surface produced this module.</summary>
  public Dialect Dialect { get; } = dialect;

  /// <summary>
  /// The dialect whose observable runtime rules the module requires. This differs from
  /// <see cref="Dialect"/> when a pb35 source carries a <c>$COMPAT</c> directive.
  /// </summary>
  public Dialect EffectiveDialect { get; } = compatDialect ?? dialect;

  /// <summary>
  /// Whether source explicitly promises that all string bytes are 7-bit ASCII. The front-end sets
  /// this from PB36 <c>$OPTION ASCII</c>; middle-end passes may use it to choose implementations that
  /// are only correct under that contract. It is false for ordinary modules and must never be inferred
  /// merely from the selected dialect.
  /// </summary>
  public bool AsciiOnly { get; set; }

  /// <summary>Whether overflow checking was armed anywhere during source lowering.</summary>
  internal bool HasOverflowChecking { get; set; }

  /// <summary>The strongest representation contract established for this module so far.</summary>
  public IrRepresentationStage RepresentationStage { get; private set; } = IrRepresentationStage.Mir;

  internal void TrySetRepresentationStage(IrRepresentationStage next) => this.RepresentationStage = next;

  /// <summary>Advances this module through one explicit representation boundary.</summary>
  internal bool TryAdvanceRepresentationStage(IrRepresentationStage next, out string? error)
    => IrRepresentationTransitions.TryAdvance(this, next, out error);
  /// Optional execution profile associated with this module. Optimizations must treat a missing entry
  /// exactly like a missing profile and fall back to their static heuristics rather than inventing heat.
  /// </summary>
  public IrProfile? Profile { get; set; }

  /// <summary>Matches a captured profile before optimization and attaches only verified observations.</summary>
  public ProfileMatchReport UseProfile(IrProfile profile) {
    ArgumentNullException.ThrowIfNull(profile);
    this.Profile = profile.MatchTo(this, out var report);
    return report;
  }

  /// The optimization objective most recently applied to this module. Late passes outside
  /// <see cref="Passes.IrPassManager.Standard"/> use it to keep size-growing rewrites SPEED-only.
  /// </summary>
  public bool OptimizeForSpeed { get; internal set; }

  /// <summary>
  /// Whether this module is the ONLY description of its procedures' calling conventions, so an
  /// interprocedural pass may change a signature and rewrite every direct call to match.
  ///
  /// <para>
  /// It is a CLAIM the consumer makes, and it defaults to false because most of them cannot make it.
  /// A source procedure's ABI is written down twice - here, and in the declaration the binder kept -
  /// and anything that can still reach the second spelling can build a call the rewritten callee does
  /// not answer: the x86-16 hybrid back end emits some callers straight from the source tree, and a
  /// fixture that renders one function and calls it from a driver of its own is doing the same thing.
  /// Only a consumer that really owns the whole call graph sets this and gets the rewrites. A
  /// GENERATED definition is not affected either way - it has no second spelling, and its frame is
  /// read off the IR by <c>X86CallAbi.TryDefinitionStackLayout</c>.
  /// </para>
  /// </summary>
  public bool OwnsProcedureAbi { get; set; }

  /// <summary>
  /// Explicit consumer contract: every non-runtime global's storage layout, linkage and references
  /// are owned by this IR module. False for independently laid-out source data, externally visible
  /// symbols, or hidden accesses. Separate from ownership of procedure calling conventions.
  /// </summary>
  public bool OwnsGlobalStorageLayout { get; set; }

  /// <summary>Consumer contract: private source frame slots are laid out and zero-initialized
  /// from IR, and no hidden raw address observation can expose their layout. This does not grant
  /// ownership of global storage or of a procedure's external calling convention.</summary>
  public bool OwnsFrameStorageLayout { get; set; }

  /// <summary>
  /// The program reaches its own data by segment and offset - <c>VARPTR</c> with <c>PEEK</c> or
  /// <c>POKE</c> - so a hosted target needs a DS: a 64 KB window its variables and stack live in
  /// (<see cref="Passes.FarPointerFlattening.DataSegment"/>).
  /// </summary>
  public bool AddressesDataBySegment { get; set; }

  /// <summary>
  /// A source-level heap query or an open compilation boundary prevents allocation sinking.
  /// The fact survives lowering and scalar folding, which can erase the query from the IR.
  /// </summary>
  public bool AllocationSinkingDenied { get; internal set; }

  /// <summary>
  /// The longest string the program may build, in bytes: <c>$STRING n</c>'s usable bytes per string
  /// segment (<see cref="StringLengthLimitFor"/>), 32750 without the directive. One byte more is
  /// error 15, "String too long", on every platform, as the DOS runtime raises it.
  /// </summary>
  public int StringLengthLimit { get; set; } = StringLengthLimitFor(32);

  /// <summary>The usable bytes per string of a <c>$STRING</c> segment granularity in KB.</summary>
  public static int StringLengthLimitFor(long granularity) => granularity switch {
    1 => 1006, 2 => 2030, 4 => 4078, 8 => 8174, 16 => 16366, _ => 32750,
  };

  /// <summary>Whether a lifetime was sunk; hybrid emitters must then keep all source bodies in IR.</summary>
  public bool HasSunkAllocations { get; internal set; }

  /// <summary>
  /// Whether an array passed to a procedure is described by a pointer-width data address rather than
  /// the DOS descriptor's segment and offset words. A flat machine's addresses do not fit a word, and
  /// it has no segment to put beside one; DOS keeps the vintage layout, which is the ABI a genuine
  /// unit or object file expects.
  /// </summary>
  public bool FlatArrayDescriptors { get; init; }

  /// <summary>
  /// Whether a procedure that owns strings or arrays links a record of them for the runtime to release
  /// them by when an error or <c>EXIT FAR</c> leaves it (#984). Only the DOS runtime walks the records.
  /// </summary>
  public bool UnwindRecords { get; init; }

  /// <summary>
  /// Whether some body says <c>RESUME</c> or <c>RESUME NEXT</c>, so every procedure publishes its statements
  /// and its frame: the error it answers may be in any of them (#965).
  /// </summary>
  public bool ResumesInProcedures { get; init; }

  /// <summary>
  /// The program has more than one code segment ($SEGMENT, #891), so every procedure is a FAR one,
  /// as in PBC 3.50: entered by a far call, left by RETF, its arguments a word further from BP.
  /// </summary>
  public bool FarProcedures { get; init; }

  public IReadOnlyList<IrFunction> Functions => this._functions;
  public IReadOnlyList<IrGlobalVariable> Globals => this._globals;

  // Lowering-only provenance for O0163. The early middle end consumes this before any cloning,
  // scalar replacement or address canonicalization can hide the original record layout.
  internal HashSet<string> CompactableRecordTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
  internal Dictionary<IrValue, (Semantics.UdtType Layout, bool IsArray)> RecordStorage { get; } = new();
  internal HashSet<IrGep> CheckedRecordElements { get; } = [];

  private readonly Dictionary<string, string> _procedureLoweringDeclines = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>
  /// The procedures that HAVE a body in the source and whose body the lowering refused, by name, with
  /// the reason. Such a procedure is left as a declaration - callers can still call it - so it
  /// vanishes from <see cref="Functions"/>'s defined half and appears in no selection or allocation
  /// census. Recording it is what stops a per-procedure lowering failure from reading as one fewer
  /// function to cover rather than as one function not covered.
  /// </summary>
  public IReadOnlyDictionary<string, string> ProcedureLoweringDeclines => this._procedureLoweringDeclines;

  internal void RecordProcedureLoweringDecline(string name, string reason)
    => this._procedureLoweringDeclines[name] = reason;

  public IrFunction AddFunction(IrFunction function) {
    function.Module = this;
    this._functions.Add(function);
    return function;
  }

  public IrGlobalVariable AddGlobal(IrGlobalVariable global) {
    this._globals.Add(global);
    this.ReserveStringOrdinal(global.Name);
    return global;
  }

  /// <summary>Removes a function from the module (global dead-code elimination); returns whether it was present.</summary>
  public bool RemoveFunction(IrFunction function) {
    if (!this._functions.Remove(function))
      return false;
    function.Module = null;
    return true;
  }

  /// <summary>Removes a global variable from the module (global dead-code elimination); returns whether it was present.</summary>
  public bool RemoveGlobal(IrGlobalVariable global) {
    if (!this._globals.Remove(global))
      return false;
    // Late literal pooling removes interned globals. A subsequent folding sweep must not recover
    // a detached object from this cache and leave a call pointing outside the module.
    if (global.Bytes is { } bytes) {
      var key = Convert.ToBase64String(bytes);
      if (this._internedStrings.TryGetValue(key, out var interned) && ReferenceEquals(interned, global))
        this._internedStrings.Remove(key);
    }
    return true;
  }

  /// <summary>Adds (or reuses) a private byte-array constant for a string literal; identical literals are interned to one global.</summary>
  public IrGlobalVariable AddStringConstant(byte[] bytes) {
    var key = Convert.ToBase64String(bytes);
    if (this._internedStrings.TryGetValue(key, out var existing))
      return existing;
    var global = new IrGlobalVariable($".str{this._stringOrdinal++}", IrType.I8) { Bytes = bytes, IsZeroInitialized = false };
    this.AddGlobal(global);
    this._internedStrings[key] = global;
    return global;
  }

  /// <summary>Finds a function by name, or null.</summary>
  public IrFunction? FindFunction(string name) => this._functions.FirstOrDefault(f => f.Name == name);

  /// <summary>Finds a global variable by name, or null.</summary>
  public IrGlobalVariable? FindGlobal(string name) => this._globals.FirstOrDefault(g => g.Name == name);

  /// <summary>
  /// Imported/cloned IR may already contain generated <c>.strN</c> globals. Keep the allocator beyond
  /// the largest imported ordinal so a later string pass cannot mint a duplicate symbol name.
  /// Deliberately do not add imported bytes to <see cref="_internedStrings"/>: an arbitrary global
  /// named like a literal is not proof that its storage is immutable and safe to coalesce.
  /// </summary>
  private void ReserveStringOrdinal(string globalName) {
    const string prefix = ".str";
    if (!globalName.StartsWith(prefix, StringComparison.Ordinal)
        || !int.TryParse(globalName.AsSpan(prefix.Length), out var ordinal)
        || ordinal < 0
        || ordinal == int.MaxValue)
      return;
    this._stringOrdinal = Math.Max(this._stringOrdinal, ordinal + 1);
  }
}
