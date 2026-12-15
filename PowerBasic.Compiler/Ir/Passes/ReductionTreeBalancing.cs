using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0121: shorten the critical path of wrapping integer reductions after canonicalization.
/// Only private, homogeneous, block-local arithmetic is absorbed; leaf evaluation stays in place.
/// </summary>
public static class ReductionTreeBalancing {

  private const int _MAX_LEAVES = 16;

  public static int Run(IrFunction fn, TargetCost cost) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(cost);
    if (!cost.PreferBalancedReductionTrees || fn.HasErrorHandler || fn.HasInlineAsm
        || fn.AllInstructions.Any(i => i is IrCall && i.Operands.OfType<IrFunction>()
          .Any(callee => callee.Name == "rt_error")))
      return 0;

    var changed = 0;
    foreach (var block in fn.Blocks)
      foreach (var root in block.Instructions.OfType<IrBinary>().Reverse().ToArray())
        if (root.Parent == block && IsEligible(root) && !root.HasNoUsers
            && !root.Users.OfType<IrBinary>().Any(user => user.Op == root.Op && user.Parent == block)
            && TryBalance(root, block))
          ++changed;
    return changed;
  }

  private static bool IsEligible(IrBinary node)
    => node.Op is IrBinaryOp.Add or IrBinaryOp.Mul
      && node.Type is { Kind: IrTypeKind.Int, Bits: 8 or 16 or 32 }
      && node.Lhs.Type == node.Type && node.Rhs.Type == node.Type;

  private static bool TryBalance(IrBinary root, IrBasicBlock block) {
    var leaves = new List<IrValue>();
    var nodes = new List<IrBinary>();
    var depth = Collect(root, root, block, leaves, nodes);
    if (depth < 0 || leaves.Count < 4)
      return false;

    var balancedDepth = 0;
    for (var capacity = 1; capacity < leaves.Count; capacity *= 2)
      ++balancedDepth;
    if (depth <= balancedDepth)
      return false;

    // Keep an anchor in the old chain until every replacement has been placed.
    // Inserting at the first available old operation avoids making all leaves live at the root.
    var anchors = block.Instructions.OfType<IrBinary>().Where(nodes.Contains).ToArray();
    var replacement = Build(block, root.Op, leaves, 0, leaves.Count, anchors);
    root.ReplaceAllUsesWith(replacement);
    foreach (var node in nodes)
      node.EraseFromParent(); // preorder: detach users before their private operands
    return true;
  }

  private static int Collect(IrValue value, IrBinary root, IrBasicBlock block,
      List<IrValue> leaves, List<IrBinary> nodes) {
    if (value.Type != root.Type || leaves.Count >= _MAX_LEAVES)
      return -1;
    if (value is IrBinary node && node.Op == root.Op && node.Parent == block
        && (node == root || node.Users.Count == 1)) {
      if (!IsEligible(node) || nodes.Count >= _MAX_LEAVES - 1)
        return -1;
      nodes.Add(node);
      var left = Collect(node.Lhs, root, block, leaves, nodes);
      if (left < 0)
        return -1;
      var right = Collect(node.Rhs, root, block, leaves, nodes);
      return right < 0 ? -1 : 1 + Math.Max(left, right);
    }

    leaves.Add(value);
    return 0;
  }

  private static IrValue Build(IrBasicBlock block, IrBinaryOp op, List<IrValue> leaves,
      int start, int count, IrBinary[] anchors) {
    if (count == 1)
      return leaves[start];

    var half = count / 2;
    var left = Build(block, op, leaves, start, half, anchors);
    var right = Build(block, op, leaves, start + half, count - half, anchors);
    var instructions = block.Instructions.ToList();
    var ready = Math.Max(left is IrInstruction l ? instructions.IndexOf(l) : -1,
      right is IrInstruction r ? instructions.IndexOf(r) : -1);
    var anchor = anchors.First(candidate => instructions.IndexOf(candidate) > ready);
    return block.InsertBefore(new IrBinary(op, left, right), anchor);
  }
}
