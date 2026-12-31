namespace PowerBasic.Compiler.Ir;

/// <summary>
/// A function: a signature plus a list of basic blocks. The first block is the entry
/// (it must have no predecessors). A function with no blocks is a declaration (an
/// external symbol). The function is itself an <see cref="IrGlobalValue"/> so it can be
/// the callee operand of an <see cref="IrCall"/>.
/// </summary>
public sealed class IrFunction : IrGlobalValue {

  private readonly List<IrBasicBlock> _blocks = [];
  private readonly List<IrArgument> _parameters = [];
  private int _nextProfileBlockId;
  private IrCallConvention _convention;
  private bool _hasConvention;
  private Dictionary<IrBasicBlock, List<IrBasicBlock>>? _predecessors;

  public IrFunction(string name, IrType returnType, IEnumerable<IrArgument>? parameters = null) : base(name) {
    this.ReturnType = returnType;
    if (parameters is not null)
      foreach (var p in parameters)
        this.AddParameter(p);
  }

  /// <summary>The module that owns this function, or null while it is standalone.</summary>
  public IrModule? Module { get; internal set; }

  /// <summary>The declared return type (<see cref="IrType.Void"/> for a SUB).</summary>
  public IrType ReturnType { get; }

  /// <summary>
  /// Calling-convention identity of this DEFINITION/declaration. A direct <see cref="IrCall"/> carries
  /// the same identity at the call site; keeping both sides is what lets cloning, hosted emission and
  /// target back ends preserve ABI rather than recovering it from a source symbol that a generated
  /// function does not have. BASIC is the default for hand-built IR whose definition ABI was never
  /// stated explicitly.
  /// </summary>
  public IrCallConvention Convention {
    get => this._convention;
    init {
      this._convention = value;
      this._hasConvention = true;
    }
  }

  /// <summary>Whether the definition ABI was stated rather than merely defaulted to BASIC.</summary>
  internal bool HasConvention => this._hasConvention;

  /// <summary>
  /// Records a direct call's ABI on a declaration/definition whose source signature has not already
  /// supplied one. Production lowering builds direct calls through <see cref="IrBuilder"/>, so this
  /// also covers declarations before their bodies are lowered. Once bound, the convention is immutable;
  /// <see cref="IrVerifier"/> reports a mismatching direct call instead of letting one silently win.
  /// </summary>
  internal void BindConvention(IrCallConvention convention) {
    if (this._hasConvention)
      return;
    this._convention = convention;
    this._hasConvention = true;
  }

  /// <summary>
  /// Replaces the definition ABI of a procedure the module owns completely - every caller is a direct
  /// call in this module, whose sites are respecified with it (see <see cref="IrCall.SpecializeConvention"/>).
  /// Only a whole-program pass may do this, and only where no outside caller can hold the old ABI.
  /// </summary>
  internal void SpecializeConvention(IrCallConvention convention) {
    this._convention = convention;
    this._hasConvention = true;
  }

  /// <summary>The formal parameters in signature order.</summary>
  public IReadOnlyList<IrArgument> Parameters => this._parameters;

  /// <summary>
  /// True when the declared parameters are only the FIXED prefix and a call may pass more.
  ///
  /// One runtime entry needs it and no BASIC procedure ever can: <c>rt_str_concat_n</c> takes an
  /// operand count and then that many string handles, so its call sites differ in arity by design.
  /// Everything else in the IR has a signature its calls must match, which is what the verifier and
  /// both text emitters assume - hence a flag rather than a convention.
  /// </summary>
  public bool IsVarArgs { get; init; }

  /// <summary>
  /// True when the source declared the procedure <c>NOINLINE</c>: the optimizer must keep every call
  /// to it a real call, so its emitted code stays inspectable.
  ///
  /// <para>
  /// This is a contract with the PROGRAMMER rather than a fact about the body, which is why it lives
  /// on the function instead of being rediscovered by <see cref="Passes.FunctionSummaries"/>. Without
  /// it a procedure whose only purpose is to be a barrier - the empty <c>SUB</c> that makes an operand
  /// opaque - is absorbed at its call sites, and the code the programmer wanted to look at stops
  /// existing. The direct emitter honours the same flag in <c>AnalyzeInlinableLeaf</c>.
  /// </para>
  /// </summary>
  public bool NoInline { get; init; }

  /// <summary>
  /// The $SEGMENT the source procedure was written in (#891): 0 is the main segment, every other
  /// number a far code segment, whose procedure is entered by a far call and leaves by RETF.
  /// </summary>
  public int CodeSegment { get; set; }

  /// <summary>Bypass the inlining profitability budget, but never the legality checks.</summary>
  public bool ForceInline { get; init; }

  /// <summary>
  /// True when this function's result is a pb36 DELEGATE - eight bytes of fat closure, which is not a
  /// shape the IR's scalar type lattice has.
  ///
  /// <para>
  /// The declared <see cref="ReturnType"/> is therefore a POINTER: the address of the closure the body
  /// built, which is an ordinary IR value and needs no new type. Where the eight bytes actually go is
  /// an ABI fact, and this is where it is written down - the x86-16 epilogue loads them into AX:DX and
  /// BX:CX, exactly as the direct emitter does, and the call site reads them back into a closure of
  /// its own. A target with a flat memory returns the pointer and is right about it.
  /// </para>
  /// </summary>
  public bool ReturnsClosure { get; init; }

  /// <summary>
  /// True when an interprocedural pass replaced this function's formal parameters, so the signature
  /// recorded here no longer describes the ABI the source declaration promised.
  ///
  /// <para>
  /// It matters only for a function a source procedure DOES declare. The hybrid back end lays a
  /// routed source frame out from that declaration, and would lay out the parameters the source
  /// wrote rather than the ones the call sites now push; a rewritten one has to take the same
  /// IR-derived layout a generated definition gets. See <see cref="IrModule.OwnsProcedureAbi"/> for
  /// the permission a pass needs before setting this at all.
  /// </para>
  /// </summary>
  public bool SignatureRewritten { get; internal set; }

  /// <summary>The comparison predicate carried by flags at an owned native procedure's return.</summary>
  public IrCmpPred? PrivateReturnCondition { get; internal set; }

  /// <summary>Explicit segment:offset arguments whose native ABI carries two words.</summary>
  internal IReadOnlySet<int>? PrivateFarParameters { get; set; }

  /// <summary>Byte offsets of the written aggregate words returned in the private register channel.</summary>
  public IReadOnlyList<int>? PrivateResultWordOffsets { get; internal set; }

  internal int PrivateAbiParameterCount => this.Parameters.Count - (this.PrivateResultWordOffsets is null ? 0 : 1);

  internal bool HasPrivateFarParameter(int index) => this.PrivateFarParameters?.Contains(index) == true;

  /// <summary>
  /// The name of the body this one was COPIED from, when a pass cloned it, or null for an original.
  ///
  /// <para>
  /// The routing needs it because a clone and its original can reach the SAME storage - the DATA
  /// cursor, a SHARED dynamic array's descriptor, a STATIC local - and each of those is owned by one
  /// emitter. Emitting the clone from the IR while the original stayed on the direct path would give
  /// the two halves of one program two descriptions of the same cells. It is carried as a fact on the
  /// function so the rule can be about CLONING rather than about one producer's name pattern.
  /// </para>
  /// </summary>
  public string? ClonedFrom { get; init; }

  /// <summary>The basic blocks; the first is the entry.</summary>
  public IReadOnlyList<IrBasicBlock> Blocks => this._blocks;

  /// <summary>The entry block, or null for a declaration.</summary>
  public IrBasicBlock? Entry => this._blocks.Count > 0 ? this._blocks[0] : null;

  /// <summary>True when the function has no body (an external/imported symbol).</summary>
  public bool IsDeclaration => this._blocks.Count == 0;

  /// <summary>
  /// True when the body arms a PB error handler (<c>ON ERROR</c> / <c>RESUME</c>), which the
  /// optimizer must not touch. A raise transfers control from an arbitrary point - including from
  /// inside a runtime routine - to a block the CFG shows no edge to, so every CFG-based conclusion
  /// about this function is unsound: the handler looks unreachable, values look like they can only
  /// arrive along the visible predecessors, and a store the handler reads looks dead.
  ///
  /// <see cref="Passes.IrPassManager"/> skips such a function outright rather than each pass carrying
  /// its own guard - one place to be right instead of a dozen. It is the same trade the direct
  /// emitter makes, where <c>_trackResume</c> disables the optimizations wholesale.
  /// Legacy event-trapping bodies also use this conservative barrier until the optimizer's
  /// handling of their dynamically selected GOSUB return destinations is proven.
  /// </summary>
  public bool HasErrorHandler { get; set; }

  /// <summary>
  /// Whether this procedure has to put its caller's error handler back when it returns: it arms one of its
  /// own, or it is marked for another reason than publishing its statements (#965). A procedure that only
  /// publishes leaves the handler alone, and so has to return with the one its caller's handler may have
  /// armed in the meantime.
  /// </summary>
  internal bool KeepsCallersHandler
    => this.HasErrorHandler && this.Name != "main"
      && (!this.PublishesStatements || this.CallsAny("rt_onerr_arm", "rt_onerr_resume_next", "rt_onerr_disarm"));

  /// <summary>Whether the statements of this body can be resumed at from another one (#965, IrLowering.ResumableFrames).</summary>
  internal bool PublishesStatements => this.CallsAny("rt_resume_frame");

  private bool CallsAny(params string[] names)
    => this.AllInstructions.Any(instruction => instruction is IrCall { Callee: IrFunction callee } && names.Contains(callee.Name));

  /// <summary>
  /// True when the body contains an <see cref="Passes.IrPassManager"/>-opaque block of inline assembly.
  ///
  /// Inline asm reaches BASIC variables by name, jumps to BASIC labels and may touch any register, so
  /// every fact a pass would derive about this function - which values are live, which stores are
  /// dead, which slots can be promoted - is a fact about the part of the function the IR can see.
  /// The optimizer skips it whole rather than each pass carrying a guard, which is the same trade
  /// made for <see cref="HasErrorHandler"/> and the one the direct emitter makes.
  /// </summary>
  public bool HasInlineAsm { get; set; }

  /// <summary>
  /// True when callers this module does not show yet may still be added - a portable-runtime routine
  /// defined before the middle end, which the runtime entries defined after it call too. Such a
  /// function's body must keep answering every argument its signature admits, so no pass may
  /// specialize it to the callers it can see (<see cref="Analysis.IrCallGraph.IsFullyVisible"/>).
  /// </summary>
  public bool MayGainCallers { get; set; }

  /// <summary>
  /// True for a function the runtime calls: it is entered and left near, in the main code segment, also
  /// where every procedure is far (<c>$SEGMENT</c>).
  /// </summary>
  public bool CalledByRuntime { get; set; }

  public IrArgument AddParameter(IrArgument argument) {
    argument.Parent = this;
    this._parameters.Add(argument);
    return argument;
  }

  /// <summary>
  /// Removes an unused formal parameter and closes the signature gap by re-indexing the survivors.
  /// ABI-changing passes must rewrite every owned call site before calling this method.
  /// </summary>
  internal IrArgument RemoveParameterAt(int index) {
    var parameter = this._parameters[index];
    if (!parameter.HasNoUsers)
      throw new InvalidOperationException("cannot remove a parameter that is still used");

    this._parameters.RemoveAt(index);
    parameter.Parent = null;
    for (var i = index; i < this._parameters.Count; ++i)
      this._parameters[i].Index = i;
    return parameter;
  }

  /// <summary>
  /// Replaces the complete formal-parameter list after an interprocedural signature rewrite has
  /// detached every old use. Replacement arguments are fresh values whose immutable indices already
  /// match their new positions.
  /// </summary>
  internal void ReplaceParameters(IEnumerable<IrArgument> parameters) {
    ArgumentNullException.ThrowIfNull(parameters);
    if (this._parameters.Any(parameter => !parameter.HasNoUsers))
      throw new InvalidOperationException("cannot replace function parameters while old parameters still have users");

    var replacements = parameters.ToList();
    for (var i = 0; i < replacements.Count; ++i) {
      var replacement = replacements[i];
      if (replacement.Parent is not null)
        throw new InvalidOperationException("replacement parameter already belongs to a function");
      if (replacement.Index != i)
        throw new ArgumentException("replacement parameter indices must match signature order", nameof(parameters));
    }

    foreach (var parameter in this._parameters)
      parameter.Parent = null;
    this._parameters.Clear();
    foreach (var replacement in replacements)
      this.AddParameter(replacement);
  }

  /// <summary>Appends a block to the end of the function.</summary>
  public IrBasicBlock AddBlock(IrBasicBlock block) {
    this.AttachProfileIdentity(block);
    block.Parent = this;
    this._blocks.Add(block);
    this.InvalidateCfg();
    return block;
  }

  /// <summary>Creates, appends and returns a fresh block with the given label.</summary>
  public IrBasicBlock CreateBlock(string label) => this.AddBlock(new IrBasicBlock(label));

  /// <summary>
  /// Creates a fresh block and makes it the ENTRY, pushing the current one down. The old entry keeps
  /// every instruction it had and simply gains a predecessor, which is what turns it into a loop
  /// header - the shape tail-recursion elimination needs, since a phi has to name a block for the
  /// value that arrives the first time round and the entry of a function has none.
  /// </summary>
  public IrBasicBlock CreateEntryBlock(string label) {
    var block = new IrBasicBlock(label);
    this.AttachProfileIdentity(block);
    block.Parent = this;
    this._blocks.Insert(0, block);
    this.InvalidateCfg();
    return block;
  }

  /// <summary>
  /// Replaces only the physical order of this function's blocks. CFG edges, instructions and block
  /// ownership are untouched; the original entry must remain first.
  /// </summary>
  /// <remarks>
  /// This deliberately is not public mutation of <see cref="Blocks"/>. Layout passes are allowed to
  /// rearrange an already-built body, but every caller still gets the invariant that index zero is
  /// the entry and that the list contains each owned block exactly once.
  /// </remarks>
  internal void ReorderBlocks(IReadOnlyList<IrBasicBlock> blocks) {
    ArgumentNullException.ThrowIfNull(blocks);
    if (blocks.Count != this._blocks.Count)
      throw new ArgumentException("block order must contain every function block exactly once", nameof(blocks));

    var entry = this.Entry;
    if (entry is not null && !ReferenceEquals(blocks[0], entry))
      throw new ArgumentException("block order must keep the function entry first", nameof(blocks));

    var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    foreach (var block in blocks)
      if (!ReferenceEquals(block.Parent, this) || !seen.Add(block))
        throw new ArgumentException("block order contains a foreign or duplicate block", nameof(blocks));
    if (this._blocks.Any(block => !seen.Contains(block)))
      throw new ArgumentException("block order omits a function block", nameof(blocks));

    this._blocks.Clear();
    this._blocks.AddRange(blocks);
    this.InvalidateCfg();
  }

  /// <summary>
  /// Removes a block from the function, dropping its instructions' uses of their operands.
  ///
  /// <para>
  /// Dropping the uses is what makes the removal complete, and leaving them was costing optimizations
  /// silently. An instruction whose block has gone stays registered in its operands' use-lists, and
  /// it still names that block as its parent - so every pass that asks "is this value read outside
  /// the loop" or "does this have exactly one user" is answered by a reader that can never run. The
  /// result is not a wrong transform but a DECLINED one, which leaves no trace to find it by: a
  /// nested loop whose inner half had been unrolled kept the outer half forever, because the dead
  /// float shadow of the accumulator still counted as a use.
  /// </para>
  /// <para>
  /// Callers that move the instructions out first are unaffected - there is nothing left to erase.
  /// </para>
  /// </summary>
  public void RemoveBlock(IrBasicBlock block) {
    if (!this._blocks.Remove(block))
      return;
    this.InvalidateCfg();
    foreach (var instruction in block.Instructions.ToList())
      instruction.EraseFromParent();
    block.Parent = null;
  }

  /// <summary>All instructions across all blocks, in block then program order.</summary>
  public IEnumerable<IrInstruction> AllInstructions => this._blocks.SelectMany(b => b.Instructions);

  /// <summary>
  /// Every block whose ADDRESS this function takes - an <c>ON ERROR</c> handler, a statement boundary
  /// a <c>RESUME</c> can land on, a label a <c>CODEPTR32</c> names.
  ///
  /// <para>
  /// Such a block cannot be merged into its predecessor or dropped, however few edges reach it: the
  /// address still names it, and it is the one property of a block that no CFG rewrite can see, since
  /// it is carried in a VALUE rather than in an edge. Merging one away leaves an address pointing at
  /// a label the emitter never defines.
  /// </para>
  /// </summary>
  public HashSet<IrBasicBlock> AddressTakenBlocks() {
    var taken = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    foreach (var instruction in this.AllInstructions)
      foreach (var operand in instruction.Operands)
        if (operand is IrBlockAddress address)
          taken.Add(address.Block);
    return taken;
  }

  /// <summary>Removes every block, turning the function back into a declaration (used when a body fails to lower).</summary>
  public void ClearBody() {
    foreach (var block in this._blocks)
      foreach (var inst in block.Instructions.ToList())
        inst.EraseFromParent();
    this._blocks.Clear();
    this.InvalidateCfg();
  }

  /// <summary>Drops the cached predecessor map; the next predecessor query re-derives it.</summary>
  internal void InvalidateCfg() => this._predecessors = null;

  /// <summary>
  /// The blocks whose terminator names <paramref name="block"/> as a successor, each once, in block
  /// order - exactly what scanning <see cref="Blocks"/> would give, from a map built once per CFG
  /// shape instead of one scan of every block per query.
  /// </summary>
  internal IReadOnlyList<IrBasicBlock> PredecessorsOf(IrBasicBlock block) {
    var map = this._predecessors ??= this.BuildPredecessorMap();
    return map.TryGetValue(block, out var predecessors) ? predecessors : [];
  }

  private Dictionary<IrBasicBlock, List<IrBasicBlock>> BuildPredecessorMap() {
    var map = new Dictionary<IrBasicBlock, List<IrBasicBlock>>(ReferenceEqualityComparer.Instance);
    foreach (var block in this._blocks)
      foreach (var successor in block.Successors) {
        if (successor is null)
          continue;
        if (!map.TryGetValue(successor, out var predecessors))
          map[successor] = predecessors = [];
        // A block's edges to one successor arrive together, so a repeat is always the last entry.
        if (predecessors.Count == 0 || !ReferenceEquals(predecessors[^1], block))
          predecessors.Add(block);
      }
    return map;
  }

  private void AttachProfileIdentity(IrBasicBlock block) {
    if (block.ProfileId is not { } id) {
      block.ProfileId = this._nextProfileBlockId++;
      return;
    }

    if (id < 0)
      throw new ArgumentOutOfRangeException(nameof(block), "profile block ids cannot be negative");
    if (id >= this._nextProfileBlockId)
      this._nextProfileBlockId = checked(id + 1);
  }
}
