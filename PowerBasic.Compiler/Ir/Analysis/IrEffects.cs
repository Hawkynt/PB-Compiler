namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>Observable or legality-relevant effects an IR operation or call may have.</summary>
[Flags]
public enum IrEffectKind : ushort {
  None = 0,
  ReadsMemory = 1 << 0,
  WritesMemory = 1 << 1,
  MayAllocate = 1 << 2,
  MayRelease = 1 << 3,
  MayTrap = 1 << 4,
  MaySynchronize = 1 << 5,
  PerformsIo = 1 << 6,
  Volatile = 1 << 7,
  MayThrow = 1 << 8,
  MayBlock = 1 << 9,
  Atomic = 1 << 10,
}

/// <summary>
/// Conservative semantic description of one operation. Effects describe what may be observable; determinism states
/// whether equal inputs are guaranteed to produce the same result. A transform may only use a property when it is
/// positively established here.
/// </summary>
public readonly record struct IrEffectSummary(IrEffectKind Effects, bool Deterministic) {

  private const IrEffectKind _MEMORY_READ_EFFECTS =
    IrEffectKind.ReadsMemory | IrEffectKind.MaySynchronize | IrEffectKind.Volatile | IrEffectKind.Atomic;

  private const IrEffectKind _MEMORY_DEFINITION_EFFECTS =
    IrEffectKind.WritesMemory | IrEffectKind.MayAllocate | IrEffectKind.MayRelease
    | IrEffectKind.MaySynchronize | IrEffectKind.Volatile | IrEffectKind.Atomic;

  private const IrEffectKind _NON_DISCARDABLE_EFFECTS =
    _MEMORY_DEFINITION_EFFECTS | IrEffectKind.MayTrap | IrEffectKind.PerformsIo
    | IrEffectKind.MayThrow | IrEffectKind.MayBlock;

  /// <summary>True when the operation has no modeled observable effects.</summary>
  public bool IsEffectFree => this.Effects == IrEffectKind.None;

  /// <summary>True when the operation may observe the modeled memory state.</summary>
  public bool MayReadMemory => (this.Effects & _MEMORY_READ_EFFECTS) != 0;

  /// <summary>
  /// True when the operation creates a new MemorySSA state or acts as an ordering barrier.
  /// Allocation/release, synchronization, volatile and atomic operations are definitions even when a
  /// narrower contract does not also spell them as ordinary writes.
  /// </summary>
  public bool DefinesMemory => (this.Effects & _MEMORY_DEFINITION_EFFECTS) != 0;

  /// <summary>True when the operation participates in the modeled memory state at all.</summary>
  public bool MayAccessMemory => this.MayReadMemory || this.DefinesMemory;

  /// <summary>
  /// True when an unused result may be discarded. Ordinary non-volatile reads are deliberately
  /// discardable; writes, lifetime changes, traps, synchronization, IO, exceptions and blocking are not.
  /// </summary>
  public bool CanDiscard => (this.Effects & _NON_DISCARDABLE_EFFECTS) == 0;

  /// <summary>True when repeated equal calls may be value-numbered together.</summary>
  public bool CanCse => this.Deterministic && this.IsEffectFree;

  /// <summary>True when the operation may be executed on a path where it did not originally execute.</summary>
  public bool CanSpeculate => this.CanCse;

  /// <summary>Conservative summary for an external operation with no stronger contract.</summary>
  public static IrEffectSummary UnknownExternal { get; } = new(
    IrEffectKind.ReadsMemory
    | IrEffectKind.WritesMemory
    | IrEffectKind.MayAllocate
    | IrEffectKind.MayRelease
    | IrEffectKind.MayTrap
    | IrEffectKind.MaySynchronize
    | IrEffectKind.PerformsIo
    | IrEffectKind.Volatile
    | IrEffectKind.MayThrow
    | IrEffectKind.MayBlock
    | IrEffectKind.Atomic,
    Deterministic: false);
}

/// <summary>Central target-independent effect contracts shared by analyses and transforms.</summary>
public static class IrEffects {

  private static readonly HashSet<string> _pureMathIntrinsics = new(StringComparer.Ordinal) {
    "sqrt", "sin", "cos", "tan", "atan", "log", "exp", "pow",
  };

  private static readonly IrEffectSummary _pureDeterministic = new(IrEffectKind.None, Deterministic: true);
  private static readonly IrEffectSummary _pureUnique = new(IrEffectKind.None, Deterministic: false);
  private static readonly IrEffectSummary _read = new(IrEffectKind.ReadsMemory, Deterministic: false);
  private static readonly IrEffectSummary _deterministicRead = new(IrEffectKind.ReadsMemory, Deterministic: true);
  private static readonly IrEffectSummary _write = new(IrEffectKind.WritesMemory, Deterministic: false);
  // Native lowering proves this is a video-device store; unlike ordinary RAM,
  // it is an observable I/O transaction and a strict memory-ordering barrier.
  // This does not infer device memory from a segment constant.
  private static readonly IrEffectSummary _videoDeviceWrite = new(
    IrEffectKind.ReadsMemory | IrEffectKind.WritesMemory | IrEffectKind.PerformsIo
    | IrEffectKind.Volatile, Deterministic: false);
  private static readonly IrEffectSummary _writeMayTrap = new(
    IrEffectKind.WritesMemory | IrEffectKind.MayTrap, Deterministic: false);
  private static readonly IrEffectSummary _readWrite = new(
    IrEffectKind.ReadsMemory | IrEffectKind.WritesMemory, Deterministic: false);
  private static readonly IrEffectSummary _readWriteMayTrap = new(
    IrEffectKind.ReadsMemory | IrEffectKind.WritesMemory | IrEffectKind.MayTrap,
    Deterministic: false);
  private static readonly IrEffectSummary _mayTrap = new(IrEffectKind.MayTrap, Deterministic: true);
  private static readonly IrEffectSummary _consumeString = new(
    IrEffectKind.ReadsMemory | IrEffectKind.MayRelease, Deterministic: true);
  private static readonly IrEffectSummary _duplicateString = new(
    IrEffectKind.ReadsMemory | IrEffectKind.MayAllocate | IrEffectKind.MayTrap, Deterministic: false);
  private static readonly IrEffectSummary _consumeAndAllocateString = new(
    IrEffectKind.ReadsMemory | IrEffectKind.MayAllocate | IrEffectKind.MayRelease | IrEffectKind.MayTrap,
    Deterministic: false);
  private static readonly IrEffectSummary _release = new(IrEffectKind.MayRelease, Deterministic: false);
  private static readonly IrEffectSummary _allocateZeroed = new(
    IrEffectKind.WritesMemory | IrEffectKind.MayAllocate | IrEffectKind.MayTrap, Deterministic: false);
  private static readonly IrEffectSummary _allocate = new(
    IrEffectKind.MayAllocate | IrEffectKind.MayTrap, Deterministic: false);
  private static readonly IrEffectSummary _reallocate = new(
    IrEffectKind.ReadsMemory | IrEffectKind.WritesMemory | IrEffectKind.MayAllocate
    | IrEffectKind.MayRelease | IrEffectKind.MayTrap,
    Deterministic: false);
  private static readonly IrEffectSummary _runtimeError = new(
    IrEffectKind.WritesMemory | IrEffectKind.MayTrap | IrEffectKind.MayThrow,
    Deterministic: false);

  /// <summary>
  /// Returns the checked contract for an external declaration. This table is deliberately semantic,
  /// not a naming heuristic: every runtime row below has an ownership/mod-ref contract pinned by the
  /// lowering and runtime ABI. Anything not listed remains maximally conservative.
  /// </summary>
  public static IrEffectSummary ForExternalCall(string name) {
    ArgumentNullException.ThrowIfNull(name);

    var modeled = name switch {
      // Stable-handle query introduced by O0297: reads the descriptor without consuming it.
      "rt_str_len_borrow" or "rt_str_char_at_borrow" => _deterministicRead,

      // DOS LEN consumes its owned handle; DUP creates the owned copy lowering feeds it.
      "rt_str_len" => _consumeString,
      "rt_str_dup" => _duplicateString,
      "rt_str_free" => _release,

      // Core owned-string producers/consumers. The DOS runtime's string ABI explicitly marks
      // comparison and slicing inputs as consumed. Producers allocate from the compacting string heap
      // and may raise string-length/out-of-string-space errors; hosted implementations may be weaker,
      // but the target-independent contract must preserve the strongest observable PB semantics.
      "rt_str_const" => _duplicateString,
      "rt_str_concat" or "rt_str_concat_n" or "rt_str_append_var" or "rt_str_append_lit"
        => _consumeAndAllocateString,
      "rt_str_compare" or "rt_str_compare_eq" => _consumeString,
      "rt_str_left" or "rt_str_right" or "rt_str_mid" or "rt_str_mid2" or "rt_str_repeat"
        => _consumeAndAllocateString,
      "rt_str_space" or "rt_str_string" or "rt_str_chr" => _allocate,
      "rt_str_refill" => _readWrite,
      "rt_str_reuse_fill" or "rt_str_reuse_i32" or "rt_str_reuse_prefix_i32" => _reallocate,

      // Raw memory helpers. memcpy/memset have a volatile operand at the call site; the declaration-level
      // fact is conservatively volatile because this overload cannot inspect that operand.
      "rt_mem_compare" or "rt_mem_scan" => _deterministicRead,
      "rt_mem_copy" or "rt_memmove_forward" or "rt_memmove_backward" => _readWrite,
      "llvm.memcpy.p0.p0.i32" => new(
        IrEffectKind.ReadsMemory | IrEffectKind.WritesMemory | IrEffectKind.Volatile,
        Deterministic: false),
      "llvm.memset.p0.i32" => new(
        IrEffectKind.WritesMemory | IrEffectKind.Volatile,
        Deterministic: false),

      // names for the halves of a far pointer, gone behind FarPointerSplitting
      "rt_arr_segment" or "rt_arr_block" => _pureDeterministic,

      // Dynamic-array lifetime. Allocation can raise PB Error 7; PRESERVE copies the old bytes before release.
      "rt_arr_alloc" or "rt_arr_alloc_ptr" => _allocateZeroed,
      "rt_arr_alloc_nz" => _allocate,
      "rt_arr_realloc" or "rt_arr_realloc_ptr" => _reallocate,
      "rt_arr_free" or "rt_arr_free_ptr" => _release,

      // HUGE/VIRTUAL/EMS backing stores. These rows mirror DosRuntime.Ems: allocation/release own
      // external memory, zeroing writes it, page-frame discovery caches runtime state and can raise
      // Error 7, mapping changes the active EMS window and can raise, and FRE(-11) is a read-only
      // query of the driver's allocation state.
      "rt_huge_alloc" or "rt_blk_alloc" or "rt_blk_alloc_nz" => _allocate,
      "rt_huge_free" or "rt_blk_free" => _release,
      "rt_huge_zero" => _write,
      "rt_huge_copy" => _readWrite,
      "rt_ems_alloc" => _allocate,
      "rt_ems_free" => _release,
      "rt_ems_frame" => _readWriteMayTrap,
      "rt_ems_fre" => _read,
      "rt_fre" => _readWrite,           // FRE of the string space compacts it first
      "rt_ems_map2" or "rt_ems_zero" => _writeMayTrap,
      "rt_ems_copy" => _readWriteMayTrap,

      // Raises through ON ERROR on DOS, and terminates on hosted targets. ERR/ERL are observable state.
      "rt_error" => _runtimeError,
      _ => default,
    };
    if (modeled != default)
      return modeled;

    if (!name.StartsWith("llvm.", StringComparison.Ordinal))
      return IrEffectSummary.UnknownExternal;

    var bare = name[5..];
    var width = bare.IndexOf(".f", StringComparison.Ordinal);
    return _pureMathIntrinsics.Contains(width > 0 ? bare[..width] : bare)
      ? _pureDeterministic
      : IrEffectSummary.UnknownExternal;
  }

  /// <summary>
  /// Returns the call-site contract when operands refine a declaration-level effect. The memory intrinsics'
  /// final i1 controls volatility; a literal false therefore keeps the ordinary mod/ref effect without
  /// manufacturing a volatile barrier. Unknown/non-literal flags remain conservative.
  /// </summary>
  public static IrEffectSummary ForCall(IrCall call) {
    ArgumentNullException.ThrowIfNull(call);
    if (call.Callee is not IrFunction callee)
      return IrEffectSummary.UnknownExternal;

    var effects = ForCall(callee);
    if (!callee.IsDeclaration || call.ArgCount < 4
        || callee.Name is not ("llvm.memcpy.p0.p0.i32" or "llvm.memset.p0.i32"))
      return effects;

    return call.GetOperand(4) is IrConstantInt { Value: 0 }
      ? effects with { Effects = effects.Effects & ~IrEffectKind.Volatile }
      : effects;
  }

  /// <summary>
  /// Returns the checked contract for a direct call. Name-based runtime contracts apply only to
  /// declarations: a definition named like an LLVM intrinsic is still an ordinary function body.
  /// Until its body summary is available, treat it conservatively.
  /// </summary>
  public static IrEffectSummary ForCall(IrFunction callee) {
    ArgumentNullException.ThrowIfNull(callee);
    return callee.IsDeclaration ? ForExternalCall(callee.Name) : IrEffectSummary.UnknownExternal;
  }

  /// <summary>
  /// Returns the target-independent effect contract for one IR instruction.
  ///
  /// <para>
  /// This switch is intentionally exhaustive rather than ending in a conservative fallback. Adding a new
  /// instruction without deciding its semantics must fail immediately in effect-aware code; silently calling
  /// it pure or opaque would merely choose a different class of miscompile.
  /// </para>
  /// </summary>
  public static IrEffectSummary ForInstruction(IrInstruction instruction) {
    ArgumentNullException.ThrowIfNull(instruction);
    // A source-empty loop's execution is intentional even when its data result is unused.
    // Model a synchronization/blocking boundary so function summaries cannot discard or CSE its caller.
    if (instruction.IsTerminator && instruction.Parent is { IsSourceEmptyLoopHeader: true })
      return new(IrEffectKind.MayBlock | IrEffectKind.MaySynchronize, Deterministic: false);
    return instruction switch {
      IrBinary { Op: IrBinaryOp.SDiv or IrBinaryOp.UDiv or IrBinaryOp.SRem or IrBinaryOp.URem or IrBinaryOp.FDiv }
        => _mayTrap,
      IrBinary or IrFNeg or IrCmp or IrCast or IrGep or IrFarPtr or IrPhi or IrSelect
        => _pureDeterministic,
      IrAlloca => _pureUnique,
      IrLoad { IsDeviceRead: true } => new(IrEffectKind.ReadsMemory | IrEffectKind.PerformsIo
        | IrEffectKind.Volatile, Deterministic: false),
      IrLoad => _read,
      IrStore { IsPackedMode13Write: true } => _videoDeviceWrite,
      IrStore => _write,
      IrInlineAsm => IrEffectSummary.UnknownExternal,
      IrCall call => ForCall(call),
      IrRet or IrBr or IrCondBr or IrSwitch or IrIndirectBr or IrUnreachable => _pureDeterministic,
      _ => throw new NotSupportedException(
        $"No effect contract is defined for IR instruction '{instruction.GetType().Name}'."),
    };
  }
}
