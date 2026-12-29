namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// What interval an integer SSA value is provably confined to - the IR's successor to the O16
/// interval lattice the retired direct emitter kept over syntax.
///
/// <para>
/// The proofs it supplies are the ones <c>docs/BACKENDS.md</c> names as target-independent and
/// therefore owed to every back end: a subscript that cannot leave its dimension, a sum that cannot
/// overflow its type, a divisor that cannot be zero, a 32-bit value that fits sixteen bits. The
/// direct emitter derives them by walking the bound statement list; this derives them from SSA, which
/// is both simpler (a value has one definition) and stronger (the counter of a loop the front end
/// never called a FOR is still a phi).
/// </para>
///
/// <para><b>Two halves, and they answer different questions.</b></para>
/// <list type="number">
///   <item><b>A global fixpoint over the def-use graph.</b> Every instruction starts at
///   <see cref="ValueRange.Bottom"/> (optimistic), constants and type bounds seed the leaves, and the
///   blocks are swept in reverse postorder until nothing moves. A phi joins its incoming edges, so a
///   loop counter converges upward one iteration at a time - and is <b>widened</b> to its type's bound
///   after <see cref="_WIDEN_AFTER"/> sweeps, which is what makes the fixpoint terminate on a counter
///   whose limit lives in the loop's own test rather than in its definition.</item>
///   <item><b>A per-block refinement from dominating branches.</b> The fixpoint alone cannot see that
///   <c>i</c> is at most 10 inside a loop body guarded by <c>i &lt;= 10</c>, because that fact belongs
///   to an EDGE, not to the definition. <see cref="RangeAt"/> therefore re-evaluates an expression at
///   the block that uses it, intersecting each leaf with whatever the dominating conditional edges
///   prove about it. This is <c>CorrelatedValueProp</c> generalized from "equals a constant" to every
///   ordering predicate, and it is where nearly all the bounds-check elision actually comes from.</item>
/// </list>
///
/// <para>
/// <b>Everything over-approximates.</b> An unknown leaf is its type's whole range, an unmodelled
/// operation is <see cref="ValueRange.Top"/>, and a value read out of memory is bounded by its type unless the shared array/descriptor analysis
/// proves a reaching definition. A consumer may act only when the whole interval qualifies - eliding a trap
/// that could fire is a silent miscompile, and no answer here is worth that.
/// </para>
/// </summary>
public sealed class IrRangeAnalysis {

  /// <summary>How many sweeps a value may grow before its moving endpoint jumps to the type's bound.</summary>
  private const int _WIDEN_AFTER = 3;

  /// <summary>How many sweeps the ascent may take before it stops regardless (widening bounds this,
  /// but a cap keeps a pathological CFG from being paid for).</summary>
  private const int _MAX_SWEEPS = 24;

  /// <summary>
  /// How many descending sweeps recover what widening gave away. Every one of them stays above the
  /// least fixpoint, so stopping early costs precision and never soundness - which is why this is a
  /// budget rather than a convergence requirement.
  /// </summary>
  private const int _NARROW_SWEEPS = 8;

  /// <summary>
  /// How deep <see cref="RangeAt"/> re-evaluates an expression before falling back on the global
  /// answer. Every step is a real IR operation, so this is far past anything a BASIC subscript or a
  /// checked add reaches, and it keeps a shared sub-expression from being re-proved exponentially.
  /// </summary>
  private const int _REFINE_DEPTH = 10;

  private readonly IrDominators _dom;
  private readonly IReadOnlyDictionary<IrArgument, ValueRange>? _entryRanges;
  private readonly IrArrayFactAnalysis? _arrays;
  private readonly IrStringFactAnalysis _strings;
  private readonly IrRecursiveArgumentEvolution? _recursiveEvolution;
  private readonly Dictionary<IrValue, ValueRange> _global = new(ReferenceEqualityComparer.Instance);
  /// <summary>Every branch fact, by the value it constrains, with the block where it starts to hold.</summary>
  private readonly Dictionary<IrValue, List<(IrBasicBlock From, IrCmpPred Pred, IrValue Against)>> _facts =
    new(ReferenceEqualityComparer.Instance);

  /// <summary>The dominator tree's enter and exit numbers, so "dominates" is two comparisons.</summary>
  private readonly Dictionary<IrBasicBlock, (int Enter, int Exit)> _treeOrder = new(ReferenceEqualityComparer.Instance);
  private bool _solved;

  private IrRangeAnalysis(IrDominators dom, IrArrayFactAnalysis? arrays, IrStringFactAnalysis strings,
      IReadOnlyDictionary<IrArgument, ValueRange>? entryRanges,
      IrRecursiveArgumentEvolution? recursiveEvolution) {
    this._recursiveEvolution = recursiveEvolution;
    this._dom = dom;
    this._entryRanges = entryRanges;
    this._arrays = arrays;
    this._strings = strings;
    this.CollectFacts();
    this.Solve();
    this._solved = true;
  }

  /// <summary>Builds the analysis for a function with a body; null for a declaration.</summary>
  public static IrRangeAnalysis? Build(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return new IrAnalysisManager(fn).Get(IrAnalyses.Ranges);
  }

  /// <summary>Builds the analysis while reusing an already computed dominator result.</summary>
  internal static IrRangeAnalysis? Build(IrFunction fn, IrDominators? dominators,
      IrArrayFactAnalysis? arrays, IrStringFactAnalysis strings,
      IReadOnlyDictionary<IrArgument, ValueRange>? entryRanges = null,
      IrRecursiveArgumentEvolution? recursiveEvolution = null) {
    ArgumentNullException.ThrowIfNull(fn);
    return fn.Entry is null || dominators is null
      ? null : new IrRangeAnalysis(dominators, arrays, strings, entryRanges, recursiveEvolution);
  }

  /// <summary>The dominator tree the refinements were derived from, so a consumer need not rebuild it.</summary>
  public IrDominators Dominators => this._dom;

  /// <summary>
  /// What <paramref name="value"/> is confined to anywhere in the function - no branch facts, so it is
  /// valid at every use. Use <see cref="RangeAt"/> when the question is about a particular block.
  /// </summary>
  public ValueRange RangeOf(IrValue value) {
    ArgumentNullException.ThrowIfNull(value);
    return this.Global(value);
  }

  /// <summary>
  /// What <paramref name="value"/> is confined to at <paramref name="block"/>, taking into account
  /// every conditional edge that dominates it. The stronger of the two answers and the one a
  /// check-elision decision wants.
  /// </summary>
  public ValueRange RangeAt(IrValue value, IrBasicBlock block) {
    ArgumentNullException.ThrowIfNull(value);
    ArgumentNullException.ThrowIfNull(block);
    return this.Refined(value, block, _REFINE_DEPTH);
  }

  /// <summary>
  /// Whether <paramref name="cmp"/> is decided for every value its operands can take at
  /// <paramref name="block"/>, and which way. Null when the ranges overlap - which is the answer for
  /// anything this must not act on.
  /// </summary>
  public bool? Decide(IrCmp cmp, IrBasicBlock block) {
    ArgumentNullException.ThrowIfNull(cmp);
    ArgumentNullException.ThrowIfNull(block);
    if (!cmp.Lhs.Type.IsInteger || !cmp.Rhs.Type.IsInteger)
      return null;
    var left = this.Refined(cmp.Lhs, block, _REFINE_DEPTH);
    var right = this.Refined(cmp.Rhs, block, _REFINE_DEPTH);
    return (CanCompare(cmp.Pred, cmp.Lhs.Type, cmp.Rhs.Type, left, right)
      ? DecideFrom(cmp.Pred, left, right) : null) ?? this.DecideRelation(cmp, block);
  }

  /// <summary>
  /// Decide a guard in one incoming context of an acyclic single-entry forward region. Unlike the
  /// global phi transfer, this query keeps all phi operands correlated by the same incoming edge.
  /// The caller owns CFG legality and the region budget; the query itself bounds expression work.
  /// </summary>
  internal bool? DecideOnPath(IrCmp cmp, IReadOnlyList<IrBasicBlock> region, IrBasicBlock predecessor) {
    var type = cmp.Lhs.Type;
    if (!type.IsInteger || type.Bits is <= 1 or >= 64 || !type.Equals(cmp.Rhs.Type))
      return null;
    if (!type.Signed && cmp.Pred is IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge)
      return null;
    var state = new IncomingPathState(this, region, predecessor);
    var left = state.Range(cmp.Lhs);
    var right = state.Range(cmp.Rhs);
    return state.HasPhi && !state.IsExhausted && CanCompare(cmp.Pred, cmp.Lhs.Type, cmp.Rhs.Type, left, right)
      ? DecideFrom(cmp.Pred, left, right) : null;
  }

  /// <summary>
  /// Decide a comparison under an explicit guard outcome at the same program point.
  /// Only directly shared SSA operands are narrowed; the assumption is not stored in the analysis.
  /// </summary>
  internal bool? DecideUnder(IrCmp comparison, IrCmp guard, bool outcome) {
    if (!comparison.Lhs.Type.IsInteger || !comparison.Rhs.Type.IsInteger
        || !guard.Lhs.Type.IsInteger || !guard.Rhs.Type.IsInteger)
      return null;
    var predicate = outcome ? guard.Pred : Negate(guard.Pred);
    if (predicate is not { } pred)
      return null;

    // Use global operand bounds, not a later block's refinements of a previously computed value.
    var left = this.Global(guard.Lhs);
    var right = this.Global(guard.Rhs);
    if (left.IsEmpty || right.IsEmpty || (IsUnsigned(pred) && (left.Lo < 0 || right.Lo < 0)))
      return null;
    var lhs = Narrow(comparison.Lhs);
    var rhs = Narrow(comparison.Rhs);
    return DecideFrom(comparison.Pred, lhs, rhs);

    ValueRange Narrow(IrValue value) {
      var known = this.Global(value);
      if (ReferenceEquals(value, guard.Lhs) && Bound(pred, right, left) is { } leftBound)
        known = known.Meet(leftBound);
      if (ReferenceEquals(value, guard.Rhs) && Bound(Swap(pred), left, right) is { } rightBound)
        known = known.Meet(rightBound);
      return known;
    }
  }

  /// <summary>
  /// Decide a comparison without cloning when every bounded predecessor context agrees. A cut at
  /// a loop/back edge or the depth budget uses the existing widened state at that boundary, never
  /// a guessed iteration. Context overflow abandons the proof rather than dropping a feasible path.
  /// </summary>
  internal bool? DecideAcrossPaths(IrCmp cmp, IrBasicBlock block) {
    if (!this._dom.IsReachable(block) || !DependsOnPhi(cmp))
      return null;

    const int maxContexts = 4;
    const int maxDepth = 16;
    var suffix = new List<IrBasicBlock>(maxDepth);
    var contexts = 0;
    bool? agreed = null;
    return Visit(block) ? agreed : null;

    bool Visit(IrBasicBlock current) {
      var predecessors = current.Predecessors.Take(maxContexts + 1).ToList();
      if (predecessors.Count > maxContexts)
        return false;
      if (suffix.Count == maxDepth || predecessors.Count == 0
          || predecessors.Any(pred => !this._dom.IsForwardEdge(pred, current))) {
        if (++contexts > maxContexts || suffix.Count == 0)
          return false;
        // The boundary itself is excluded: its phis use the ordinary widened global solution.
        var region = suffix.AsEnumerable().Reverse().ToArray();
        if (this.DecideOnPath(cmp, region, current) is not { } decision
            || (agreed is { } previous && previous != decision))
          return false;
        agreed = decision;
        return true;
      }

      suffix.Add(current);
      foreach (var pred in predecessors)
        if (!Visit(pred)) {
          suffix.RemoveAt(suffix.Count - 1);
          return false;
        }
      suffix.RemoveAt(suffix.Count - 1);
      return true;
    }
  }

  /// <summary>Cheap eligibility check: do not enumerate CFG contexts for unrelated comparisons.</summary>
  private static bool DependsOnPhi(IrCmp cmp) {
    var work = new Stack<IrValue>([cmp.Lhs, cmp.Rhs]);
    var seen = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    while (work.TryPop(out var value)) {
      if (!seen.Add(value))
        continue;
      if (seen.Count > 32)
        return false;
      if (value is IrPhi)
        return true;
      if (value is IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul } binary) {
        work.Push(binary.Lhs);
        work.Push(binary.Rhs);
      }
    }
    return false;
  }

  /// <summary>One bounded partition; no path-local result is stored in the global lattice.</summary>
  private sealed class IncomingPathState(
      IrRangeAnalysis ranges, IReadOnlyList<IrBasicBlock> region, IrBasicBlock predecessor) {
    private const int _MAX_QUERIES = 32;
    private readonly Dictionary<IrValue, ValueRange> _cache = new(ReferenceEqualityComparer.Instance);
    private int _remaining = _MAX_QUERIES;

    public bool HasPhi { get; private set; }
    public bool IsExhausted => this._remaining < 0;

    public ValueRange Range(IrValue value) {
      if (this._cache.TryGetValue(value, out var cached))
        return cached;
      if (--this._remaining < 0)
        return ValueRange.Top;
      var result = this.RefineAlongPath(value, this.Evaluate(value));
      this._cache[value] = result;
      return result;
    }

    private ValueRange Evaluate(IrValue value) {
      var type = value.Type;
      if (!type.IsInteger || type.Bits is <= 1 or >= 64)
        return ValueRange.Top;
      if (value is IrConstantInt constant)
        return ValueRange.Of(type.Signed
          ? IrConstFold.Wrap(constant.Value, type) : (long)constant.ZeroExtended);
      if (value is not IrInstruction { Parent: { } block } instruction || !region.Contains(block))
        return this.ExternalRange(value);
      if (instruction is IrPhi phi) {
        this.HasPhi = true;
        var index = 0;
        while (!ReferenceEquals(region[index], block))
          ++index;
        var from = index == 0 ? predecessor : region[index - 1];
        if (phi.IncomingFrom(from) is not { } incoming || !type.Equals(incoming.Type))
          return ValueRange.Top;
        // An entry operand defined within the region would require a previous iteration's state.
        if (index == 0 && incoming is IrInstruction { Parent: { } source } && region.Contains(source))
          return ValueRange.Top;
        return this.Range(incoming);
      }
      if (instruction is not IrBinary binary || !type.Equals(binary.Lhs.Type) || !type.Equals(binary.Rhs.Type))
        return ValueRange.Top;
      if (binary.Op is not (IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul))
        return ValueRange.Top;
      return EvaluateBinary(binary, this.Range(binary.Lhs), this.Range(binary.Rhs)).Fit(type);
    }

    private ValueRange RefineAlongPath(IrValue value, ValueRange own) {
      if (own.IsEmpty || own.IsTop)
        return own;
      var from = predecessor;
      foreach (var to in region) {
        if (from.Terminator is IrCondBr { Condition: IrCmp cmp } branch
            && !ReferenceEquals(branch.IfTrue, branch.IfFalse)) {
          if (ReferenceEquals(branch.IfTrue, to))
            own = RefineOnEdge(value, own, cmp, outcome: true);
          else if (ReferenceEquals(branch.IfFalse, to))
            own = RefineOnEdge(value, own, cmp, outcome: false);
        }
        from = to;
      }
      return own;
    }

    private static ValueRange RefineOnEdge(IrValue value, ValueRange own, IrCmp cmp, bool outcome) {
      if (own.IsEmpty || !value.Type.IsInteger || value.Type.Bits is <= 1 or >= 64)
        return own;
      var pred = outcome ? cmp.Pred : Negate(cmp.Pred);
      IrConstantInt constant;
      if (ReferenceEquals(cmp.Lhs, value) && cmp.Rhs is IrConstantInt right)
        constant = right;
      else if (ReferenceEquals(cmp.Rhs, value) && cmp.Lhs is IrConstantInt left && pred is { } relation) {
        constant = left;
        pred = Swap(relation);
      } else
        return own;
      if (pred is not { } predicate || !value.Type.Equals(constant.Type))
        return own;
      if (!value.Type.Signed && predicate is IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge)
        return own;
      var boundValue = value.Type.Signed
        ? IrConstFold.Wrap(constant.Value, value.Type) : (long)constant.ZeroExtended;
      if (IsUnsigned(predicate) && (own.Lo < 0 || boundValue < 0))
        return own;
      return Bound(predicate, ValueRange.Of(boundValue), own) is { } bound ? own.Meet(bound) : own;
    }

    private ValueRange ExternalRange(IrValue value) {
      if (value is IrInstruction { Parent: { } block }
          && !ranges.Dominators.Dominates(block, predecessor))
        return ValueRange.Top;
      // The signed interval domain is used as-is for signed inputs. Unsigned external
      // inputs are conservatively type-bounded rather than interpreting signed guard facts.
      return value.Type.Signed && ranges.Dominators.IsReachable(predecessor)
        ? ranges.RangeAt(value, predecessor) : ValueRange.OfType(value.Type);
    }
  }

  /// <summary>
  /// The predicate applied to two whole intervals: true when it holds for every pair, false when it
  /// holds for none, null when the intervals overlap in a way that leaves it open.
  ///
  /// <para>
  /// The unsigned predicates insist on two non-negative ranges. A signed interval that straddles zero
  /// is NOT an interval when read unsigned - <c>[-1, 1]</c> becomes <c>{0, 1, 0xFFFF}</c> - so
  /// answering from its endpoints would be exactly the unsound step this whole class exists to avoid.
  /// </para>
  /// </summary>
  internal static bool? DecideFrom(IrCmpPred pred, ValueRange l, ValueRange r) {
    if (l.IsEmpty || r.IsEmpty || l.IsTop || r.IsTop)
      return null;
    switch (pred) {
      case IrCmpPred.Eq:
        if (l.Hi < r.Lo || r.Hi < l.Lo) return false;
        return l.Lo == l.Hi && r.Lo == r.Hi ? true : null;
      case IrCmpPred.Ne:
        if (l.Hi < r.Lo || r.Hi < l.Lo) return true;
        return l.Lo == l.Hi && r.Lo == r.Hi ? false : null;
      case IrCmpPred.Slt: return Order(l, r, strict: true);
      case IrCmpPred.Sle: return Order(l, r, strict: false);
      case IrCmpPred.Sgt: return Order(r, l, strict: true);
      case IrCmpPred.Sge: return Order(r, l, strict: false);
      case IrCmpPred.Ult: return l.Lo >= 0 && r.Lo >= 0 ? Order(l, r, strict: true) : null;
      case IrCmpPred.Ule: return l.Lo >= 0 && r.Lo >= 0 ? Order(l, r, strict: false) : null;
      case IrCmpPred.Ugt: return l.Lo >= 0 && r.Lo >= 0 ? Order(r, l, strict: true) : null;
      case IrCmpPred.Uge: return l.Lo >= 0 && r.Lo >= 0 ? Order(r, l, strict: false) : null;
      default: return null;                          // a float predicate
    }
  }

  /// <summary>True when every value of <paramref name="l"/> precedes every value of <paramref name="r"/>.</summary>
  private static bool? Order(ValueRange l, ValueRange r, bool strict) {
    if (strict ? l.Hi < r.Lo : l.Hi <= r.Lo) return true;
    if (strict ? l.Lo >= r.Hi : l.Lo > r.Hi) return false;
    return null;
  }

  #region the global fixpoint

  /// <summary>
  /// The optimistic fixpoint, in the textbook two phases.
  ///
  /// <para>
  /// <b>Ascending, with widening.</b> Every instruction starts at <see cref="ValueRange.Bottom"/> and
  /// grows. A cycle would grow forever, so after <see cref="_WIDEN_AFTER"/> sweeps a phi endpoint that
  /// is still moving jumps straight to its type's bound. Starting optimistically is only SOUND once
  /// the sweep has stopped moving - an interrupted optimistic solve leaves values claiming to be
  /// narrower than they are - so a solve that does not settle inside <see cref="_MAX_SWEEPS"/> throws
  /// its answers away and the analysis falls back on type bounds.
  /// </para>
  ///
  /// <para>
  /// <b>Descending, without it.</b> Widening is what makes the ascent terminate and it is also what
  /// makes the answer useless on its own, because it never takes anything back: <c>FOR i% = 1 TO 10</c>
  /// widens its counter to the whole of <c>INTEGER</c> the moment <c>i + 1</c> is evaluated without
  /// the loop's own test, and a counter that might be negative proves nothing about the subscript it
  /// indexes. A converged ascent is a post-fixpoint, so re-applying the transfer can only descend
  /// towards the least fixpoint and never below it - which is what recovers <c>[1, 11]</c>, and with
  /// it every bounds check in a counted loop.
  /// </para>
  /// </summary>
  private void Solve() {
    var order = this._dom.ReversePostorder;
    var ascended = false;
    for (var sweep = 0; sweep < _MAX_SWEEPS && !ascended; ++sweep) {
      var changed = false;
      foreach (var block in order)
        foreach (var instruction in block.Instructions) {
          if (!instruction.Type.IsInteger)
            continue;
          var before = this.Global(instruction);
          var after = this.Evaluate(instruction).Fit(instruction.Type);
          // Widening is applied to the phis only: they are the sole place a cycle can grow without
          // bound, and widening a straight-line value would throw away a range for nothing.
          if (sweep >= _WIDEN_AFTER && instruction is IrPhi)
            after = before.Widen(after, instruction.Type);
          if (after.Equals(before))
            continue;
          this._global[instruction] = after;
          changed = true;
        }
      ascended = !changed;
    }
    if (!ascended) {
      this._global.Clear();
      return;
    }

    for (var sweep = 0; sweep < _NARROW_SWEEPS; ++sweep) {
      var changed = false;
      foreach (var block in order)
        foreach (var instruction in block.Instructions) {
          if (!instruction.Type.IsInteger)
            continue;
          var after = this.Evaluate(instruction).Fit(instruction.Type);
          if (after.Equals(this._global.GetValueOrDefault(instruction, ValueRange.Top)))
            continue;
          this._global[instruction] = after;
          changed = true;
        }
      if (!changed)
        return;
    }
  }

  /// <summary>
  /// The range recorded for a value: an instruction's fixpoint estimate, a constant's own value, and
  /// its type's whole range for everything else (an argument, a global, a load, a value in an
  /// unreachable block).
  /// </summary>
  private ValueRange Global(IrValue value) {
    if (value is IrConstantInt c)
      return _ConstantRange(c);
    if (value is IrArgument argument
        && (this._entryRanges?.ContainsKey(argument) == true || this._recursiveEvolution is not null)) {
      // Both are sound entry ranges over every activation (O0158 from the call sites, O0168 from
      // the self-call recurrence), so either bounds the parameter and their meet does too.
      var whole = ValueRange.OfType(argument.Type);
      var entry = this._entryRanges?.GetValueOrDefault(argument, whole) ?? whole;
      var evolved = this._recursiveEvolution?.RangeFor(argument) ?? whole;
      var both = entry.Meet(evolved);
      return both.IsEmpty ? evolved : both;
    }
    if (this._global.TryGetValue(value, out var known))
      return known;
    // During the solve an unswept instruction is optimistically empty; once it is over, a value with
    // no answer has none, and the type is all that can honestly be claimed.
    return !this._solved && value is IrInstruction { Parent: not null }
      ? ValueRange.Bottom
      : ValueRange.OfType(value.Type);
  }

  private static ValueRange _ConstantRange(IrConstantInt constant) {
    var type = constant.Type;
    if (type.Bits is <= 0 or > 64)
      return ValueRange.OfType(type);
    if (type.Signed && !type.IsBool)
      return ValueRange.Of(IrConstFold.Wrap(constant.Value, type));
    var pattern = constant.ZeroExtended;
    return pattern <= long.MaxValue ? ValueRange.Of((long)pattern) : ValueRange.Top;
  }

  /// <summary>One transfer step: what an instruction computes from what its operands are known to be.</summary>
  private ValueRange Evaluate(IrInstruction instruction) => instruction switch {
    IrPhi phi => this.EvaluatePhi(phi),
    IrSelect select => this.Global(select.IfTrue).Join(this.Global(select.IfFalse)),
    IrLoad load when this._arrays?.StoredValue(load) is { } stored => this.Global(stored),
    IrLoad load when this._arrays is not null => this._arrays.ElementRange(load),
    IrCmp => new ValueRange(0, 1),
    IrCast cast => this.EvaluateCast(cast),
    IrBinary bin => EvaluateBinary(bin, this.Global(bin.Lhs), this.Global(bin.Rhs)),
    IrCall { Callee: IrFunction { IsDeclaration: true, Name: var stringName }, ArgCount: 1 } call
      when this.StringResult(call, stringName) is { } result => result,
    IrCall { Callee: IrFunction { IsDeclaration: true, Name: var name } } when RuntimeResult(name) is { } bounded
      => bounded.Meet(ValueRange.OfType(instruction.Type)),
    // an unknown load or an unmodeled call: nothing beyond the type
    _ => ValueRange.OfType(instruction.Type),
  };

  /// <summary>
  /// What a runtime routine can answer, where the language bounds it more tightly than its return
  /// type: INP reads one byte, ASC is a byte code (or -1), LEN never exceeds the longest string, EOF is
  /// a truth value. Each bound is a fact about PowerBASIC's definition of the routine, so it holds for
  /// every runtime that implements it.
  /// </summary>
  private ValueRange? StringResult(IrCall call, string name) {
    if (name is not ("rt_str_len" or "rt_str_len_borrow" or "rt_str_asc"))
      return null;
    var facts = this._strings.For(call.GetOperand(1));
    if (name == "rt_str_asc") {
      if (facts.KnownByteAt(0) is { } first)
        return ValueRange.Of(first);
      return facts.IsNonEmpty ? new ValueRange(0, byte.MaxValue) : null;
    }
    // Both the DOS word result and the flat runtime must agree on the interval.
    return facts.Length.Hi <= short.MaxValue ? facts.Length : null;
  }

  private static ValueRange? RuntimeResult(string name) => name switch {
    "rt_inp" or "rt_freefile" or "rt_csrlin" => new ValueRange(0, byte.MaxValue),
    "rt_str_asc" => new ValueRange(-1, byte.MaxValue),
    "rt_str_len" or "rt_str_len_borrow" => new ValueRange(0, short.MaxValue),
    "rt_eof" => new ValueRange(-1, 0),
    _ => null,
  };

  /// <summary>
  /// A phi joins its incoming values, and each is evaluated <b>at the edge it arrives on</b> rather
  /// than globally. That is not a refinement, it is the definition - the value flowing in from a
  /// predecessor is that operand as computed there - and it is what makes a loop counter converge to
  /// anything useful.
  ///
  /// <para>
  /// Worth writing down, because the plain version looks equivalent and is not. <c>FOR i% = 1 TO 10</c>
  /// closes its latch with <c>i + 1</c>, and evaluated globally that is <c>[2, 32768]</c> - which does
  /// not fit an <c>INTEGER</c>, so it widens to the whole type, the phi's lower bound goes with it, and
  /// the subscript the loop guards can no longer be shown non-negative. Evaluated at the latch, where
  /// the loop's own test has already proved <c>i &lt;= 10</c>, the same expression is <c>[2, 11]</c>
  /// and the counter stays <c>[1, 11]</c>.
  /// </para>
  /// </summary>
  private ValueRange EvaluatePhi(IrPhi phi) {
    var joined = ValueRange.Bottom;
    for (var i = 0; i < phi.Operands.Count; ++i) {
      var incoming = phi.GetOperand(i);
      var from = i < phi.IncomingBlocks.Count ? phi.IncomingBlocks[i] : null;
      joined = joined.Join(from is null
        ? this.Global(incoming)
        : this.Refined(incoming, from, _REFINE_DEPTH));
    }
    return joined;
  }

  private ValueRange EvaluateCast(IrCast cast) => Widened(cast, this.Global(cast.Value));

  /// <summary>
  /// What a conversion leaves of its operand's range.
  ///
  /// <para>
  /// Both widenings have a case where the value does NOT survive, and both are about the operand's
  /// signedness disagreeing with the conversion's. A <c>sext</c> of an UNSIGNED source reads its top
  /// bit as a sign, so a <c>WORD</c> holding 40000 comes out as -25536 - the source range says 40000
  /// and would be a lie. A <c>zext</c> of a SIGNED source is the mirror: -1 comes out as 65535. In each
  /// case the honest answer is the range the CONVERSION can produce from that width, which is still far
  /// tighter than the destination type.
  /// </para>
  /// </summary>
  internal static ValueRange Widened(IrCast cast, ValueRange inner) {
    var source = cast.Value.Type;
    return cast.Op switch {
      // i1's range is in boolean space (0..1), but SEXT reads the true bit as -1.
      IrCastOp.SExt when source.IsBool => inner.IsEmpty ? inner : new ValueRange(-inner.Hi, -inner.Lo),
      IrCastOp.SExt when _SignedCompatible(source, inner) => inner,
      IrCastOp.SExt => SignedSpan(source),
      IrCastOp.ZExt when inner.Lo >= 0 => inner,
      IrCastOp.ZExt => UnsignedSpan(source),
      // a truncation keeps the value only when it already fitted; otherwise it wrapped
      IrCastOp.Trunc => Fits(inner, cast.Type) ? inner : ValueRange.OfType(cast.Type),
      _ => ValueRange.OfType(cast.Type),
    };
  }

  /// <summary>Every value the sign-extension of a <paramref name="source"/>-wide bit pattern can take.</summary>
  private static ValueRange SignedSpan(IrType source)
    => source.IsInteger && source.Bits is > 0 and < 64
      ? new ValueRange(-(1L << (source.Bits - 1)), (1L << (source.Bits - 1)) - 1)
      : ValueRange.Top;

  /// <summary>Every value the zero-extension of a <paramref name="source"/>-wide bit pattern can take.</summary>
  private static ValueRange UnsignedSpan(IrType source)
    => source.IsInteger && source.Bits is > 0 and < 64
      ? new ValueRange(0, (1L << source.Bits) - 1)
      : ValueRange.Top;

  private static bool Fits(ValueRange range, IrType type) {
    var whole = ValueRange.OfType(type);
    return !range.IsEmpty && range.Lo >= whole.Lo && range.Hi <= whole.Hi
      && (!type.IsUnsigned || range.Lo >= 0);
  }

  internal static ValueRange EvaluateBinary(IrBinary bin, ValueRange l, ValueRange r) => bin.Op switch {
    IrBinaryOp.Add => l.Add(r),
    IrBinaryOp.Sub => l.Subtract(r),
    IrBinaryOp.Mul => l.Multiply(r),
    IrBinaryOp.SDiv when _SignedCompatible(bin.Lhs.Type, l) && _SignedCompatible(bin.Rhs.Type, r)
      => l.Divide(r),
    // an unsigned divide is the signed one once both sides are known non-negative, which is the only
    // case the range space can speak about at all
    IrBinaryOp.UDiv => l.Lo >= 0 && r.Lo >= 0 ? l.Divide(r) : ValueRange.OfType(bin.Type),
    IrBinaryOp.SRem when _SignedCompatible(bin.Lhs.Type, l) && _SignedCompatible(bin.Rhs.Type, r)
      => l.Remainder(r),
    // an unsigned remainder by a positive constant is below it whatever the dividend is - which is
    // what bounds x MOD 100 for a QWORD, whose dividend the range space cannot hold at all
    IrBinaryOp.URem when r.Lo == r.Hi && r.Lo > 0 => l.Lo >= 0 ? l.Remainder(r) : new ValueRange(0, r.Lo - 1),
    IrBinaryOp.URem => l.Lo >= 0 && r.Lo >= 0 ? l.Remainder(r) : ValueRange.OfType(bin.Type),
    IrBinaryOp.And => l.And(r),
    IrBinaryOp.Or or IrBinaryOp.Xor => l.MergeBits(r),
    IrBinaryOp.Shl when Constant(bin.Rhs) is { } sl && sl >= 0 && sl < bin.Type.Bits => l.ShiftLeft(sl),
    IrBinaryOp.AShr when Constant(bin.Rhs) is { } sa && sa >= 0 && sa < bin.Type.Bits
        && _SignedCompatible(bin.Lhs.Type, l) => l.ShiftRightArithmetic(sa),
    IrBinaryOp.LShr when Constant(bin.Rhs) is { } sr && sr >= 0 && sr < bin.Type.Bits => l.ShiftRightLogical(sr),
    _ => ValueRange.OfType(bin.Type),
  };

  private static long? Constant(IrValue value) => value is IrConstantInt c ? c.Value : null;

  #endregion

  #region per-block refinement

  /// <summary>
  /// The range of <paramref name="value"/> at <paramref name="block"/>: the global answer, tightened
  /// by any dominating branch that constrains it, and - for an expression - recomputed from operands
  /// that were tightened the same way. Recomputing rather than only intersecting is the point: the
  /// branch bounds <c>i</c>, and what the bounds check actually tests is <c>sext i</c>.
  /// </summary>
  private ValueRange Refined(IrValue value, IrBasicBlock block, int depth) {
    var known = this.Global(value).Meet(this.FactAbout(value, block));
    if (depth <= 0 || value is not IrInstruction instruction)
      return known;
    var recomputed = instruction switch {
      IrCast cast => this.RefinedCast(cast, block, depth),
      IrBinary bin => EvaluateBinary(bin, this.Refined(bin.Lhs, block, depth - 1), this.Refined(bin.Rhs, block, depth - 1))
                          .Fit(bin.Type),
      _ => ValueRange.Top,
    };
    return known.Meet(recomputed);
  }

  private ValueRange RefinedCast(IrCast cast, IrBasicBlock block, int depth)
    => Widened(cast, this.Refined(cast.Value, block, depth - 1)).Fit(cast.Type);

  /// <summary>
  /// Everything the dominating conditional edges say about one value at one block.
  ///
  /// <para>
  /// The constraints are stored as the comparison they came from and turned into an interval HERE,
  /// not when they were collected. That is deliberate: the fixpoint calls in here while its own
  /// answers are still growing, and a bound computed against a half-solved operand and then kept
  /// would be a fact tighter than the truth - the one shape of mistake this class must not make.
  /// </para>
  /// </summary>
  private ValueRange FactAbout(IrValue value, IrBasicBlock block) {
    var narrowed = ValueRange.Top;
    if (!this._facts.TryGetValue(value, out var facts))
      return narrowed;
    foreach (var (from, pred, against) in facts) {
      if (!this.HoldsAt(from, block))
        continue;
      var other = this.Global(against);
      var own = this.Global(value);
      // The comparison opcode, not the storage type, determines the interpretation of its bits.
      if (!CanCompare(pred, value.Type, against.Type, own, other))
        continue;
      if (Bound(pred, other, own) is { } bound)
        narrowed = narrowed.Meet(bound);
    }
    return narrowed.Meet(this.ProjectRelations(value, block));
  }

  /// <summary>
  /// Project the sparse difference constraints onto the current global intervals. In particular,
  /// this is also called on the loop latch during the interval fixpoint: no half-solved endpoint
  /// is cached as a permanent relation.
  /// </summary>
  private ValueRange ProjectRelations(IrValue value, IrBasicBlock block) {
    var lo = long.MinValue;
    var hi = long.MaxValue;
    foreach (var (other, distance) in this.WalkRelations(value, block, upper: true)) {
      var range = this.Global(other);
      if (!range.IsEmpty && range.Hi >= long.MinValue + distance)
        hi = Math.Min(hi, range.Hi - distance);
    }
    foreach (var (other, distance) in this.WalkRelations(value, block, upper: false)) {
      var range = this.Global(other);
      if (!range.IsEmpty && range.Lo <= long.MaxValue - distance)
        lo = Math.Max(lo, range.Lo + distance);
    }
    return new ValueRange(lo, hi);
  }

  // A sparse, demand-driven subset of difference-bound matrix closure: an order edge has
  // weight zero (<=) or one (<). Along a path those weights add. A finite work budget bounds
  // even a contradictory cycle; every visited path is itself a proof, regardless of the budget.
  private const int _RELATION_BUDGET = 128;

  private IEnumerable<(IrValue Value, int Distance)> WalkRelations(
      IrValue value, IrBasicBlock block, bool upper) {
    if (!this._facts.ContainsKey(value))
      yield break;
    var best = new Dictionary<IrValue, int>(ReferenceEqualityComparer.Instance) { [value] = 0 };
    var pending = new Queue<(IrValue Value, int Distance)>();
    pending.Enqueue((value, 0));
    var budget = _RELATION_BUDGET;
    while (pending.TryDequeue(out var current) && budget > 0) {
      if (best[current.Value] != current.Distance || !this._facts.TryGetValue(current.Value, out var facts))
        continue;
      foreach (var (from, pred, against) in facts) {
        if (budget-- <= 0)
          yield break;
        if (!this.HoldsAt(from, block) || !NativeRelation(current.Value, against, pred))
          continue;
        var weight = OrderWeight(pred, upper);
        if (weight < 0)
          continue;
        var distance = current.Distance + weight;
        if (best.TryGetValue(against, out var previous) && previous >= distance)
          continue;
        best[against] = distance;
        pending.Enqueue((against, distance));
        yield return (against, distance);
      }
    }
  }

  // A signed and an unsigned order are not interchangeable at the sign bit. The existing
  // interval domain cannot represent wide unsigned values, so keep those out of this graph.
  private static bool NativeRelation(IrValue left, IrValue right, IrCmpPred pred)
    => left.Type.IsInteger && left.Type == right.Type && left.Type.Bits is > 1 and < 64
      && (pred switch {
        IrCmpPred.Eq or IrCmpPred.Ne => true,
        IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge => left.Type.Signed,
        IrCmpPred.Ult or IrCmpPred.Ule or IrCmpPred.Ugt or IrCmpPred.Uge => !left.Type.Signed,
        _ => false,
      });

  private static int OrderWeight(IrCmpPred pred, bool upper) => (upper ? pred : Swap(pred)) switch {
    IrCmpPred.Eq or IrCmpPred.Sle or IrCmpPred.Ule => 0,
    IrCmpPred.Slt or IrCmpPred.Ult => 1,
    _ => -1,
  };

  private int? RelationDistance(IrValue left, IrValue right, IrBasicBlock block, bool upper) {
    int? strongest = null;
    foreach (var (other, distance) in this.WalkRelations(left, block, upper))
      if (ReferenceEquals(other, right) && (strongest is null || distance > strongest.Value))
        strongest = distance;
    return strongest;
  }

  /// <summary>Decides a comparison from the order relations between its operands alone.</summary>
  internal bool? DecideRelation(IrCmp cmp, IrBasicBlock block) {
    if (!NativeRelation(cmp.Lhs, cmp.Rhs, cmp.Pred))
      return null;
    if ((this.Offset(cmp.Lhs, cmp.Rhs) ?? -this.Offset(cmp.Rhs, cmp.Lhs)) is { } difference)
      return FromDifference(cmp.Pred, difference);
    var upper = this.RelationDistance(cmp.Lhs, cmp.Rhs, block, upper: true);
    var lower = this.RelationDistance(cmp.Lhs, cmp.Rhs, block, upper: false);
    switch (cmp.Pred) {
      case IrCmpPred.Eq:
      case IrCmpPred.Ne:
        var different = upper > 0 || lower > 0
          || this._facts.TryGetValue(cmp.Lhs, out var facts) && facts.Any(f =>
            f.Pred == IrCmpPred.Ne && ReferenceEquals(f.Against, cmp.Rhs) && this.HoldsAt(f.From, block));
        if (different)
          return cmp.Pred == IrCmpPred.Ne;
        if (upper is not null && lower is not null)
          return cmp.Pred == IrCmpPred.Eq;
        return null;
      case IrCmpPred.Slt or IrCmpPred.Ult:
        return upper > 0 ? true : lower is not null ? false : null;
      case IrCmpPred.Sle or IrCmpPred.Ule:
        return upper is not null ? true : lower > 0 ? false : null;
      case IrCmpPred.Sgt or IrCmpPred.Ugt:
        return lower > 0 ? true : upper is not null ? false : null;
      case IrCmpPred.Sge or IrCmpPred.Uge:
        return lower is not null ? true : upper > 0 ? false : null;
      default:
        return null;
    }
  }

  /// <summary>
  /// <paramref name="sum"/> - <paramref name="of"/> when <paramref name="sum"/> is <paramref name="of"/>
  /// plus or minus a constant that cannot wrap for any value <paramref name="of"/>'s range allows: the
  /// edge-safe FOR guard <c>limit + step &lt; limit</c> over a limit such as <c>LEN</c>, whose range keeps
  /// it a step away from the counter's edge, which no interval can decide because the two sides overlap
  /// (Hawkynt/PB-Compiler#1008). Null when the shape differs or the sum may wrap.
  /// </summary>
  private long? Offset(IrValue sum, IrValue of) {
    long? constant = sum switch {
      IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt c } add when ReferenceEquals(add.Lhs, of) => c.Value,
      IrBinary { Op: IrBinaryOp.Add, Lhs: IrConstantInt c } add when ReferenceEquals(add.Rhs, of) => c.Value,
      IrBinary { Op: IrBinaryOp.Sub, Rhs: IrConstantInt { Value: > long.MinValue } c } sub when ReferenceEquals(sub.Lhs, of) => -c.Value,
      _ => null,
    };
    if (constant is not { } k)
      return null;
    var range = this.Global(of);
    var type = ValueRange.OfType(of.Type);
    return !range.IsEmpty && range.Lo >= type.Lo && range.Hi <= type.Hi
      && (Int128)range.Lo + k >= type.Lo && (Int128)range.Hi + k <= type.Hi ? k : null;
  }

  /// <summary>Decides <c>lhs pred rhs</c> from <c>lhs - rhs</c>, exactly, as no value wraps.</summary>
  private static bool? FromDifference(IrCmpPred pred, long difference) => pred switch {
    IrCmpPred.Eq => difference == 0,
    IrCmpPred.Ne => difference != 0,
    IrCmpPred.Slt or IrCmpPred.Ult => difference < 0,
    IrCmpPred.Sle or IrCmpPred.Ule => difference <= 0,
    IrCmpPred.Sgt or IrCmpPred.Ugt => difference > 0,
    IrCmpPred.Sge or IrCmpPred.Uge => difference >= 0,
    _ => null,
  };

  /// <summary>
  /// Collects every branch fact once. A conditional edge yields one only when the successor it leads
  /// to is entered <b>solely</b> through that edge - the same test <c>CorrelatedValueProp</c> makes, for
  /// the same reason: a successor with a second predecessor can be reached without the condition
  /// having held. The fact then holds exactly where that successor dominates (<see cref="HoldsAt"/>).
  ///
  /// <para>
  /// Facts are kept by the value they constrain, not by the block they hold in, because a query asks
  /// about one value: an unrolled or inlined function has dominator chains thousands of blocks deep,
  /// and handing every query the whole chain's constraints made the analysis quadratic in them.
  /// </para>
  /// </summary>
  private void CollectFacts() {
    var children = new Dictionary<IrBasicBlock, List<IrBasicBlock>>(ReferenceEqualityComparer.Instance);
    IrBasicBlock? root = null;
    foreach (var block in this._dom.ReversePostorder) {
      var idom = this._dom.ImmediateDominatorOf(block);
      if (idom is null || ReferenceEquals(idom, block)) {
        root ??= block;
        continue;
      }
      if (!children.TryGetValue(idom, out var list))
        children[idom] = list = [];
      list.Add(block);
    }
    if (root is not null) {
      var clock = 0;
      var stack = new Stack<(IrBasicBlock Block, int Child)>();
      stack.Push((root, 0));
      var enter = new Dictionary<IrBasicBlock, int>(ReferenceEqualityComparer.Instance) { [root] = clock++ };
      while (stack.Count > 0) {
        var (block, child) = stack.Pop();
        if (children.TryGetValue(block, out var list) && child < list.Count) {
          stack.Push((block, child + 1));
          enter[list[child]] = clock++;
          stack.Push((list[child], 0));
          continue;
        }
        this._treeOrder[block] = (enter[block], clock++);
      }
    }

    foreach (var block in this._dom.ReversePostorder.Count > 0 ? (IEnumerable<IrBasicBlock>)this._dom.ReversePostorder : []) {
      var predecessors = block.Predecessors.ToList();
      if (predecessors.Count != 1 || ReferenceEquals(block, root))
        continue;
      if (predecessors[0].Terminator is IrSwitch sw) {
        this.CollectSwitchFacts(sw, block);
        continue;
      }
      if (predecessors[0].Terminator is not IrCondBr branch)
        continue;
      var holds = ReferenceEquals(branch.IfTrue, block) ? true
                : ReferenceEquals(branch.IfFalse, block) ? false
                : (bool?)null;
      if (holds is not { } outcome || ReferenceEquals(branch.IfTrue, branch.IfFalse))
        continue;
      this.CollectCondition(branch.Condition, outcome, block, _REFINE_DEPTH);
    }
  }

  // A false OR (the checked-multiply overflow guard) proves both comparisons false;
  // a true AND similarly proves both true. The opposite outcomes prove neither individually.
  private void CollectCondition(IrValue condition, bool outcome, IrBasicBlock block, int depth) {
    if (depth <= 0)
      return;
    if (condition is IrBinary binary && binary.Type.IsBool
        && binary.Rhs.Type.IsBool
        && (binary.Op == IrBinaryOp.Or && !outcome || binary.Op == IrBinaryOp.And && outcome)) {
      this.CollectCondition(binary.Lhs, outcome, block, depth - 1);
      this.CollectCondition(binary.Rhs, outcome, block, depth - 1);
      return;
    }
    if (condition is not IrCmp cmp || !cmp.Lhs.Type.IsInteger || !cmp.Rhs.Type.IsInteger)
      return;
    var pred = outcome ? cmp.Pred : Negate(cmp.Pred);
    if (pred is null)
      return;
    this.AddFact(cmp.Lhs, block, pred.Value, cmp.Rhs);
    this.AddFact(cmp.Rhs, block, Swap(pred.Value), cmp.Lhs);
  }

  // A grouped CASE edge proves a hull, not membership of every value inside the hull.
  // Default may also reach a named arm, so it never supplies either bound.
  private void CollectSwitchFacts(IrSwitch sw, IrBasicBlock block) {
    var type = sw.Condition.Type;
    if (!type.IsInteger || type.Bits is not (16 or 32) || ReferenceEquals(sw.DefaultTarget, block))
      return;

    var range = SwitchCaseRange(sw, block);
    if (range.IsEmpty)
      return;

    this.AddFact(sw.Condition, block, type.Signed ? IrCmpPred.Sge : IrCmpPred.Uge,
      new IrConstantInt(type, range.Lo));
    this.AddFact(sw.Condition, block, type.Signed ? IrCmpPred.Sle : IrCmpPred.Ule,
      new IrConstantInt(type, range.Hi));
  }

  private static ValueRange SwitchCaseRange(IrSwitch sw, IrBasicBlock? arm) {
    var type = sw.Condition.Type;
    var range = ValueRange.Bottom;
    foreach (var (value, target) in sw.Cases) {
      if (arm is not null && !ReferenceEquals(arm, target))
        continue;
      long normalized = (type.Bits, type.Signed) switch {
        (16, true) => unchecked((short)value),
        (16, false) => unchecked((ushort)value),
        (32, true) => unchecked((int)value),
        _ => unchecked((uint)value),
      };
      range = range.Join(ValueRange.Of(normalized));
    }
    return range;
  }

  /// <summary>
  /// A later dispatch may follow a join of several case arms rather than one dominating arm.
  /// If the earlier switch dominates it and no default path can reach it without passing the
  /// earlier switch again, the union of the case edges proves their hull for the same SSA value.
  /// A default that loops back must execute the switch again before it can establish this fact.
  /// </summary>
  internal ValueRange RangeFromSwitchContinuations(IrValue value, IrBasicBlock block) {
    if (!value.Type.IsInteger || value.Type.Bits is not (16 or 32))
      return ValueRange.Top;

    var range = ValueRange.Top;
    for (var current = block; this._dom.ImmediateDominatorOf(current) is { } parent
        && !ReferenceEquals(parent, current); current = parent) {
      if (parent.Terminator is not IrSwitch sw || !ReferenceEquals(sw.Condition, value))
        continue;
      if (!CanReachWithout(sw.DefaultTarget, block, parent))
        range = range.Meet(SwitchCaseRange(sw, null));
    }
    return range;
  }

  private static bool CanReachWithout(IrBasicBlock start, IrBasicBlock target, IrBasicBlock excluded) {
    var pending = new Stack<IrBasicBlock>();
    var visited = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance) { excluded };
    pending.Push(start);
    while (pending.TryPop(out var block)) {
      if (!visited.Add(block))
        continue;
      if (ReferenceEquals(block, target))
        return true;
      foreach (var successor in block.Successors)
        pending.Push(successor);
    }
    return false;
  }

  private void AddFact(IrValue value, IrBasicBlock from, IrCmpPred pred, IrValue against) {
    if (!this._facts.TryGetValue(value, out var list))
      this._facts[value] = list = [];
    list.Add((from, pred, against));
  }

  /// <summary>Whether a fact starting at <paramref name="from"/> holds in <paramref name="block"/>: <paramref name="from"/> dominates it.</summary>
  private bool HoldsAt(IrBasicBlock from, IrBasicBlock block) {
    if (ReferenceEquals(from, block))
      return true;
    return this._treeOrder.TryGetValue(from, out var outer) && this._treeOrder.TryGetValue(block, out var inner)
      && outer.Enter <= inner.Enter && inner.Exit <= outer.Exit;
  }

  private static bool IsUnsigned(IrCmpPred pred)
    => pred is IrCmpPred.Ult or IrCmpPred.Ule or IrCmpPred.Ugt or IrCmpPred.Uge;

  private static bool _SignedCompatible(IrType type, ValueRange range)
    => type.IsInteger && type.Bits is > 0 and <= 64
      && (type.Signed && !type.IsBool || range.Lo >= 0 && range.Hi <= (long.MaxValue >> (64 - type.Bits)));

  internal static bool CanCompare(IrCmpPred pred, IrType left, IrType right, ValueRange l, ValueRange r) {
    if (!left.IsInteger || !right.IsInteger || left.Bits is <= 0 or > 64
        || !left.SameStorage(right) || l.IsEmpty || r.IsEmpty)
      return false;
    if (pred is IrCmpPred.Eq or IrCmpPred.Ne)
      return left == right || l.Lo >= 0 && r.Lo >= 0;
    if (IsUnsigned(pred))
      return l.Lo >= 0 && r.Lo >= 0;
    return pred is IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge
      && _SignedCompatible(left, l) && _SignedCompatible(right, r);
  }

  /// <summary>
  /// The interval one side is confined to when the predicate holds, given <paramref name="other"/> -
  /// the range of the side it is compared against - and <paramref name="own"/>, what it was already
  /// known to be.
  ///
  /// <para>
  /// <c>Ne</c> needs both, and it is the one that earns the second parameter: "not equal" is a hole
  /// rather than an interval, so it says nothing at all unless the excluded constant sits on an
  /// ENDPOINT of what the value could be - in which case the endpoint moves in by one. That single
  /// case is what proves a divisor non-zero after the guard branch, which is the whole reason
  /// <c>100 \ i</c> can drop its <c>TEST</c>.
  /// </para>
  /// </summary>
  private static ValueRange? Bound(IrCmpPred pred, ValueRange other, ValueRange own) {
    if (other.IsEmpty)
      return null;
    return pred switch {
      IrCmpPred.Eq => other,
      IrCmpPred.Slt or IrCmpPred.Ult => other.Hi == long.MinValue ? null : new ValueRange(long.MinValue, other.Hi - 1),
      IrCmpPred.Sle or IrCmpPred.Ule => new ValueRange(long.MinValue, other.Hi),
      IrCmpPred.Sgt or IrCmpPred.Ugt => other.Lo == long.MaxValue ? null : new ValueRange(other.Lo + 1, long.MaxValue),
      IrCmpPred.Sge or IrCmpPred.Uge => new ValueRange(other.Lo, long.MaxValue),
      IrCmpPred.Ne when other.Lo == other.Hi && !own.IsTop && !own.IsEmpty && own.Lo == other.Lo
        => new ValueRange(own.Lo + 1, own.Hi),
      IrCmpPred.Ne when other.Lo == other.Hi && !own.IsTop && !own.IsEmpty && own.Hi == other.Lo
        => new ValueRange(own.Lo, own.Hi - 1),
      _ => null,
    };
  }

  private static IrCmpPred? Negate(IrCmpPred pred) => pred switch {
    IrCmpPred.Eq => IrCmpPred.Ne,
    IrCmpPred.Ne => IrCmpPred.Eq,
    IrCmpPred.Slt => IrCmpPred.Sge,
    IrCmpPred.Sle => IrCmpPred.Sgt,
    IrCmpPred.Sgt => IrCmpPred.Sle,
    IrCmpPred.Sge => IrCmpPred.Slt,
    IrCmpPred.Ult => IrCmpPred.Uge,
    IrCmpPred.Ule => IrCmpPred.Ugt,
    IrCmpPred.Ugt => IrCmpPred.Ule,
    IrCmpPred.Uge => IrCmpPred.Ult,
    _ => null,                                       // a float predicate does not negate: NaN fails both
  };

  private static IrCmpPred Swap(IrCmpPred pred) => pred switch {
    IrCmpPred.Slt => IrCmpPred.Sgt,
    IrCmpPred.Sle => IrCmpPred.Sge,
    IrCmpPred.Sgt => IrCmpPred.Slt,
    IrCmpPred.Sge => IrCmpPred.Sle,
    IrCmpPred.Ult => IrCmpPred.Ugt,
    IrCmpPred.Ule => IrCmpPred.Uge,
    IrCmpPred.Ugt => IrCmpPred.Ult,
    IrCmpPred.Uge => IrCmpPred.Ule,
    _ => pred,                                       // Eq / Ne are symmetric
  };

  #endregion
}
