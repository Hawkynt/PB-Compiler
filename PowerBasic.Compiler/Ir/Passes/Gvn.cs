using System.Globalization;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Global value numbering by dominator-tree scoped hashing: two pure instructions
/// that compute the same function of the same operands are congruent, and the one
/// dominated by the other is replaced by it. Loads participate when Memory SSA proves
/// that both reads see the same clobbering memory version. Because the value table is
/// scoped to the dominator tree, a leader is only reused where it provably dominates
/// the use - so the result is always valid SSA. Commutative operands are ordered so
/// <c>a+b</c> and <c>b+a</c> are recognised as equal. This supersedes block-local CSE:
/// it eliminates redundancy across blocks, not just within one.
/// </summary>
public static class Gvn {

  /// <summary>Eliminates redundant computations and unchanged loads; returns how many instructions were removed.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "gvn", Run);
  }

  /// <summary>Runs GVN using shared dominator and Memory SSA analyses.</summary>
  public static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.Entry is null)
      return IrPassResult.Unchanged;

    var dom = analyses.Get(IrAnalyses.Dominators)!;
    var children = DomChildren(fn, dom);
    var ctx = new Context(analyses.Get(IrAnalyses.MemorySsa));
    ctx.Visit(fn.Entry, children);
    return ctx.Removed == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(ctx.Removed, IrAnalysisSets.Cfg);
  }

  private static Dictionary<IrBasicBlock, List<IrBasicBlock>> DomChildren(IrFunction fn, IrDominators dom) {
    var children = new Dictionary<IrBasicBlock, List<IrBasicBlock>>(ReferenceEqualityComparer.Instance);
    foreach (var block in dom.ReversePostorder) {
      var idom = dom.ImmediateDominatorOf(block);
      if (idom is null || ReferenceEquals(idom, block))
        continue;
      (children.TryGetValue(idom, out var list) ? list : children[idom] = []).Add(block);
    }
    return children;
  }

  private sealed class Context(IrMemorySsa memorySsa) {
    private readonly Dictionary<string, IrInstruction> _table = [];
    private readonly Dictionary<IrValue, int> _ids = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IrMemoryAccess, int> _memoryIds = new(ReferenceEqualityComparer.Instance);
    private readonly IrMemorySsa _memorySsa = memorySsa;
    private int _nextId;
    private int _nextMemoryId;
    public int Removed { get; private set; }

    /// <summary>
    /// Walks the dominator tree in preorder, children in order, with an explicit stack: the tree is as
    /// deep as the CFG is long, and a module body of a few thousand single-line IFs overflowed a recursive
    /// walk. A block's leaders leave the table once its whole subtree is done.
    /// </summary>
    public void Visit(IrBasicBlock entry, Dictionary<IrBasicBlock, List<IrBasicBlock>> children) {
      var pending = new Stack<(IrBasicBlock Block, List<string>? Added)>();
      pending.Push((entry, null));
      while (pending.Count > 0) {
        var (block, added) = pending.Pop();
        if (added is not null) {
          foreach (var key in added)                   // leave the dominator scope
            this._table.Remove(key);
          continue;
        }
        pending.Push((block, this.Number(block)));
        if (children.TryGetValue(block, out var kids))
          for (var i = kids.Count - 1; i >= 0; --i)
            pending.Push((kids[i], null));
      }
    }

    /// <summary>Numbers one block's instructions, replacing redundant ones; returns the keys it added.</summary>
    private List<string> Number(IrBasicBlock block) {
      var added = new List<string>();
      foreach (var inst in block.Instructions.ToList()) {
        var key = this.KeyOf(inst);
        if (key is null)
          continue;
        if (this._table.TryGetValue(key, out var leader)) {
          inst.ReplaceAllUsesWith(leader);            // leader dominates inst by construction
          inst.EraseFromParent();
          ++this.Removed;
        } else {
          this._table[key] = inst;
          added.Add(key);
        }
      }
      return added;
    }

    private string? KeyOf(IrInstruction inst) => inst switch {
      IrFNeg neg => $"fneg:{neg.Type}({this.Operand(neg.Value)})",
      IrBinary b => $"b{b.Op}({this.Pair(b.Lhs, b.Rhs, IsCommutative(b.Op))})",
      // a statement condition's float order answers a NaN differently from the same value (#929)
      IrCmp c => $"c{c.Pred}{(c.IsSourceCondition && c.Lhs.Type.IsFloat ? "!" : "")}({this.Pair(c.Lhs, c.Rhs, IsCommutative(c.Pred))})",
      IrCast x => $"x{x.Op}:{x.Type}({this.Operand(x.Value)})",
      IrGep g => $"g({this.Operand(g.BasePtr)},{this.Operand(g.ByteOffset)})",
      IrLoad load => $"l{load.Type}({this.Operand(load.Pointer)})@{this.MemoryVersion(load)}",
      IrCall { Callee: IrFunction callee } call when IrEffects.ForInstruction(call).CanCse
        => $"r{callee.Name}({string.Join(',', call.Args.Select(this.Operand))})",
      // a deterministic call that only READS - LEN of a string's descriptor - is numbered like a load:
      // the same question over the same memory version is the same answer
      IrCall { Callee: IrFunction callee } call when IsDeterministicRead(call)
          && this._memorySsa.AccessFor(call) is IrMemoryUse use
        => $"r{callee.Name}({string.Join(',', call.Args.Select(this.Operand))})@{this.VersionId(use.DefiningAccess)}",
      _ => null,                                       // stores/other calls/allocas/phis/terminators are not numbered
    };

    private string MemoryVersion(IrLoad load) {
      var clobber = this._memorySsa.GetClobberingAccess(load);
      if (clobber is IrMemoryLiveOnEntry)
        return "entry";
      return this.VersionId(clobber);
    }

    private string VersionId(IrMemoryAccess version) {
      if (version is IrMemoryLiveOnEntry)
        return "entry";
      if (!this._memoryIds.TryGetValue(version, out var id))
        this._memoryIds[version] = id = this._nextMemoryId++;
      return "m" + id.ToString(CultureInfo.InvariantCulture);
    }

    private string Pair(IrValue a, IrValue b, bool commutative) {
      var ka = this.Operand(a);
      var kb = this.Operand(b);
      return commutative && string.CompareOrdinal(ka, kb) > 0 ? $"{kb},{ka}" : $"{ka},{kb}";
    }

    private string Operand(IrValue v) => v switch {
      IrConstantInt ci => $"i{ci.Type}={ci.Value.ToString(CultureInfo.InvariantCulture)}",
      IrConstantFloat cf => $"f{cf.Type}={cf.BitPatternKey()}",
      IrNullPtr => "null",
      IrUndef => "u" + this._nextId++,                // undef is never congruent with anything
      _ => "v" + this.IdOf(v),
    };

    private int IdOf(IrValue v) {
      if (this._ids.TryGetValue(v, out var id))
        return id;
      return this._ids[v] = this._nextId++;
    }
  }

  /// <summary>A call whose only effect is reading memory, and whose answer depends on nothing else.</summary>
  internal static bool IsDeterministicRead(IrCall call)
    => IrEffects.ForInstruction(call) is { Deterministic: true, Effects: IrEffectKind.ReadsMemory };

  private static bool IsCommutative(IrBinaryOp op) =>
    op is IrBinaryOp.Add or IrBinaryOp.Mul or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor
       or IrBinaryOp.FAdd or IrBinaryOp.FMul;

  private static bool IsCommutative(IrCmpPred p) =>
    p is IrCmpPred.Eq or IrCmpPred.Ne or IrCmpPred.Foeq or IrCmpPred.Fone;
}
