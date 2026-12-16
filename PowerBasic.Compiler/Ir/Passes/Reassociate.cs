using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0061 — reassociation of associative, commutative integer chains into a canonical shape, so that
/// the passes downstream can see equalities the source order hid.
///
/// <c>(a + 1) + (b + 2)</c> and <c>(b + a) + 3</c> compute the same number, but nothing in
/// <see cref="InstCombine"/> or <see cref="Gvn"/> can tell: instcombine only looks at one instruction
/// and its immediate operands, and GVN hashes the tree as written. Flattening a chain to its leaves,
/// summing the constants once, sorting the rest into a fixed order and rebuilding gives both of them
/// the same tree — after which the constant folds and the common part is numbered as one value.
///
/// <para>
/// The operators it accepts are exactly the ones where this is an identity rather than an
/// approximation: integer <c>+</c>, <c>*</c>, <c>AND</c>, <c>OR</c>, <c>XOR</c>. Two's-complement
/// addition and multiplication stay associative across wrapping, so a chain that overflows still
/// reaches the same result. Floating point is deliberately excluded — reassociating it changes the
/// answer, which is why that is a separate, opt-in optimization (O0344) and not this one.
/// </para>
/// <para>
/// InstCombine normalizes subtraction by a constant before this pass. Casts, mixed types, shared
/// intermediates and control-flow boundaries are opaque leaves.
/// </para>
/// </summary>
public static class Reassociate {

  /// <summary>The most leaves worth gathering; a longer chain is not source code, it is generated.</summary>
  private const int _MAX_LEAVES = 16;

  /// <summary>Rewrites what it can in <paramref name="fn"/>; returns how many chains it rebuilt.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return RunCore(fn);
  }

  /// <summary>
  /// Analysis-aware production entry. Reassociation rewrites only value instructions, so CFG-derived
  /// analyses remain valid while value-derived analyses are invalidated after a successful rebuild.
  /// </summary>
  internal static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    var rewritten = RunCore(fn);
    return rewritten == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(rewritten, IrAnalysisSets.Cfg);
  }

  private static int RunCore(IrFunction fn) {
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;                                    // a fault can enter anywhere - see IrFunction

    var rewritten = 0;
    var ids = StableValueIds(fn);

    // Outermost first: a root's chain swallows the inner nodes, so visiting them again afterwards
    // would only re-canonicalize what is already canonical.
    foreach (var block in fn.Blocks.ToList())
      foreach (var instruction in block.Instructions.ToList())
        if (instruction is IrBinary root && instruction.Parent is not null && IsRoot(root) && Rebuild(root, ids))
          ++rewritten;
    return rewritten;
  }

  /// <summary>The operators that are associative and commutative over wrapping integers.</summary>
  private static bool IsReassociable(IrBinaryOp op)
    => op is IrBinaryOp.Add or IrBinaryOp.Mul or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor;

  private static bool IsEligible(IrBinary node)
    => IsReassociable(node.Op) && node.Type is { Kind: IrTypeKind.Int, Bits: >= 1 and <= 64 }
      && node.Type.Equals(node.Lhs.Type) && node.Type.Equals(node.Rhs.Type);

  /// <summary>Only dissolve an exclusive, type-identical operation in the same basic block.</summary>
  private static bool CanFlatten(IrBinary parent, IrBinary inner)
    => inner.Op == parent.Op && IsEligible(inner) && inner.Type.Equals(parent.Type)
      && ReferenceEquals(inner.Parent, parent.Parent) && inner.Users.Count == 1
      && ReferenceEquals(inner.Users[0], parent);

  private static bool IsRoot(IrBinary node)
    => IsEligible(node) && !(node.Users.Count == 1 && node.Users[0] is IrBinary parent
      && IsEligible(parent) && CanFlatten(parent, node));

  /// <summary>
  /// Collect leaves and dissolved nodes in preorder. Bound both recursion depth and leaf count;
  /// the right operand of a canonical left-associated chain must itself be a leaf.
  /// </summary>
  private static bool Flatten(IrBinary node, List<IrValue> leaves, List<IrBinary> absorbed,
      ref bool isLeftAssociated) {
    for (var i = 0; i < 2; ++i) {
      var operand = node.GetOperand(i);
      if (operand is IrBinary inner && CanFlatten(node, inner)) {
        if (absorbed.Count >= _MAX_LEAVES - 2)
          return false;
        absorbed.Add(inner);
        if (i == 1)
          isLeftAssociated = false;
        if (!Flatten(inner, leaves, absorbed, ref isLeftAssociated))
          return false;
        continue;
      }

      if (leaves.Count >= _MAX_LEAVES)
        return false;
      leaves.Add(operand);
    }
    return true;
  }

  /// <summary>The identity element, which a chain of only constants collapses to.</summary>
  private static long Identity(IrBinaryOp op) => op switch {
    IrBinaryOp.Add or IrBinaryOp.Or or IrBinaryOp.Xor => 0,
    IrBinaryOp.Mul => 1,
    _ => -1,                                       // AND
  };

  private static long Apply(IrBinaryOp op, long l, long r) => op switch {
    IrBinaryOp.Add => unchecked(l + r),
    IrBinaryOp.Mul => unchecked(l * r),
    IrBinaryOp.And => l & r,
    IrBinaryOp.Or => l | r,
    _ => l ^ r,
  };

  /// <summary>
  /// Gives every SSA value a deterministic function-local id before any chain is inspected. Arguments
  /// come first in signature order, then instruction results in block/instruction order, matching the
  /// stable order in which the IR itself is printed. Pre-ranking matters: a two-operand value such as
  /// <c>a+b</c> is already canonical and is never rebuilt, but its operands still have to determine the
  /// order of a later <c>c+a+b</c> chain if reassociation is to expose that existing subexpression.
  /// </summary>
  private static Dictionary<IrValue, int> StableValueIds(IrFunction fn) {
    var ids = new Dictionary<IrValue, int>(ReferenceEqualityComparer.Instance);
    foreach (var parameter in fn.Parameters)
      ids[parameter] = ids.Count;
    foreach (var block in fn.Blocks)
      foreach (var instruction in block.Instructions)
        if (!instruction.Type.IsVoid)
          ids[instruction] = ids.Count;
    return ids;
  }

  /// <summary>
  /// Returns the stable id of a non-constant leaf. Values introduced while this invocation is
  /// rebuilding an earlier chain are appended deterministically; the rebuilt root inherits the id of
  /// the root it replaces so later chains see the same ordering again on the next pass iteration.
  /// </summary>
  private static int RankOf(IrValue value, Dictionary<IrValue, int> ids)
    => ids.TryGetValue(value, out var id) ? id : ids[value] = ids.Count;

  /// <summary>Whether two leaves occupy the same place in a chain: the same constant, or the same value.</summary>
  private static bool SameLeaf(IrValue a, IrValue b)
    => a is IrConstantInt x && b is IrConstantInt y ? x.Value == y.Value && Equals(x.Type, y.Type) : ReferenceEquals(a, b);

  private static bool Rebuild(IrBinary root, Dictionary<IrValue, int> ids) {
    var leaves = new List<IrValue>();
    var absorbed = new List<IrBinary>();
    var isLeftAssociated = true;
    if (!Flatten(root, leaves, absorbed, ref isLeftAssociated) || leaves.Count < 3)
      return false;                                // two leaves are already canonical up to operand order

    var folded = Identity(root.Op);
    var seen = 0;
    var others = new List<IrValue>();
    foreach (var leaf in leaves)
      if (leaf is IrConstantInt constant) {
        folded = Apply(root.Op, folded, constant.Value);
        ++seen;
      } else
        others.Add(leaf);

    // Ranks are assigned before sorting, including the rare values created by an earlier rebuild in
    // this same invocation. Never assign them lazily inside the comparator: a sort calls its comparer
    // in an unspecified sequence, which would make the chosen order depend on the sort's internals.
    foreach (var leaf in others)
      RankOf(leaf, ids);
    others.Sort((a, b) => ids[a].CompareTo(ids[b]));

    var ordered = new List<IrValue>(others);
    if (seen > 0)
      ordered.Add(new IrConstantInt(root.Type, IrConstFold.Wrap(folded, root.Type)));  // the constant goes last, always

    // Nothing to gain when the chain already reads this way; rebuilding it anyway would make the pass
    // report changes forever and never reach a fixpoint. The comparison has to be by VALUE for the
    // folded constant - it is a fresh object every time even when it holds the number that is already
    // there - and by identity for everything else.
    if (isLeftAssociated && ordered.Count == leaves.Count && !ordered.Where((v, i) => !SameLeaf(v, leaves[i])).Any())
      return false;

    var block = root.Parent!;
    var accumulator = ordered[0];
    IrBinary? rebuiltRoot = null;
    for (var i = 1; i < ordered.Count; ++i)
      accumulator = rebuiltRoot = block.InsertBefore(new IrBinary(root.Op, accumulator, ordered[i]), root);

    if (rebuiltRoot is not null && ids.TryGetValue(root, out var rootId))
      ids[rebuiltRoot] = rootId;

    root.ReplaceAllUsesWith(accumulator);
    root.EraseFromParent();
    // Parents precede children in the collection; removing each drops the sole use of the next.
    foreach (var inner in absorbed)
      inner.EraseFromParent();
    return true;
  }

}
