using System.Numerics;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0111 — redundant induction-variable elimination. Equal loop-carried values are merged outright;
/// integer recurrences with provably affine steps are reduced to one carried phi plus a derived value.
///
/// <para>
/// It is <see cref="Gvn"/> for phis, which GVN itself cannot do. GVN numbers an instruction from its
/// operands, and a loop phi's operands include the value coming back round the latch - which is
/// derived from the phi itself. Numbering it needs the answer before it can start, so GVN skips phis
/// entirely and two identical induction variables survive it untouched.
/// </para>
/// <para>
/// The way out for equal phis is to assume congruence and then break it. Every phi in a block starts
/// in one class with the others of its type; a class splits whenever two of its members disagree on
/// some predecessor, where "disagree" means their incoming values are neither identical nor in the
/// same class. Repeating until nothing splits leaves classes whose members are provably equal —
/// including the cyclic cases, which is the whole point. Starting pessimistically (nothing congruent
/// until proven) can never conclude anything about a cycle, because the proof is circular.
/// </para>
/// <para>
/// If the invariant steps satisfy <c>q = k*p</c> in the wrapping bit domain, the induction values
/// satisfy <c>j = k*i + (j0 - k*i0)</c> on every iteration. Expensive reconstructions are limited to
/// exit uses so this pass does not undo profitable strength reduction.
/// </para>
/// </summary>
public static class PhiCongruence {

  /// <summary>Merges congruent and affine induction phis; returns how many were eliminated.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm || fn.Entry is null)
      return 0;                                  // control can arrive where the CFG does not say

    var eliminated = 0;
    foreach (var block in fn.Blocks)
      eliminated += MergeIn(block);
    if (!fn.Blocks.Any(block => block.Phis.Skip(1).Any()))
      return eliminated;

    var dominators = IrDominators.Build(fn)!;
    var loops = IrLoopAnalysis.Build(fn, dominators);
    // Inner loops may use an outer induction value as an invariant start or step. Rewrite them
    // first so later outer replacements update those uses rather than invalidating a stale fact.
    foreach (var loop in loops.Loops.OrderByDescending(loop => loop.Depth))
      eliminated += MergeAffineInductions(loop, dominators);
    return eliminated;
  }

  private static int MergeIn(IrBasicBlock block) {
    var phis = block.Instructions.OfType<IrPhi>().ToList();
    if (phis.Count < 2)
      return 0;

    // optimistic start: same type means same class until some predecessor proves otherwise
    var classOf = new Dictionary<IrPhi, int>(ReferenceEqualityComparer.Instance);
    var byType = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var phi in phis) {
      var key = phi.Type.ToString();
      if (!byType.TryGetValue(key, out var id))
        byType[key] = id = byType.Count;
      classOf[phi] = id;
    }

    if (SharePredecessorOrder(phis))
      RefineBySignature(phis, classOf);
    else
      RefineByLeader(classOf);

    var eliminated = 0;
    foreach (var group in classOf.GroupBy(p => p.Value).Select(g => g.Select(p => p.Key).ToList())) {
      for (var i = 1; i < group.Count; ++i) {
        group[i].ReplaceAllUsesWith(group[0]);
        group[i].EraseFromParent();
        ++eliminated;
      }
    }
    return eliminated;
  }

  /// <summary>Whether every phi lists the same predecessors in the same order, as the lowering makes them.</summary>
  private static bool SharePredecessorOrder(List<IrPhi> phis) {
    var first = phis[0].IncomingBlocks;
    foreach (var phi in phis.Skip(1)) {
      var blocks = phi.IncomingBlocks;
      if (blocks.Count != first.Count)
        return false;
      for (var i = 0; i < blocks.Count; ++i)
        if (!ReferenceEquals(blocks[i], first[i]))
          return false;
    }
    return true;
  }

  /// <summary>
  /// The same refinement as <see cref="RefineByLeader"/>, a whole round at a time. Over one shared
  /// predecessor list <see cref="Agree"/> is an equivalence, and refining the classes only ever makes it
  /// stricter, so both reach the one coarsest stable partition - but splitting off only the members that
  /// disagree with a leader takes a round per class, and comparing each to the leader made a header with
  /// a phi per enclosing loop cost the cube of the nesting depth. Here every phi gets a signature (its
  /// class and what each predecessor brings, in the terms <see cref="SameValue"/> compares) and the
  /// classes split along the signatures until none does.
  /// </summary>
  internal static void RefineBySignature(List<IrPhi> phis, Dictionary<IrPhi, int> classOf) {
    var predecessors = phis[0].IncomingBlocks;
    for (var classes = classOf.Values.Distinct().Count(); ;) {
      var signatures = phis.Select(phi => new Signature(classOf[phi], phi.Type,
        predecessors.Select(predecessor => phi.IncomingFrom(predecessor) is { } value
          ? Key(value, classOf, depth: 4) : null).ToArray())).ToList();
      var ids = new Dictionary<Signature, int>();
      for (var i = 0; i < phis.Count; ++i) {
        if (!ids.TryGetValue(signatures[i], out var id))
          ids[signatures[i]] = id = ids.Count;
        classOf[phis[i]] = id;
      }
      if (ids.Count == classes)
        return;
      classes = ids.Count;
    }
  }

  /// <summary>
  /// A value as <see cref="SameValue"/> sees it at <paramref name="depth"/>: two values are the same
  /// exactly when their keys are equal.
  /// </summary>
  private static object Key(IrValue value, Dictionary<IrPhi, int> classOf, int depth) => value switch {
    IrConstantInt constant => (1, constant.Value, constant.Type),
    IrPhi phi when classOf.TryGetValue(phi, out var phiClass) => (2, phiClass),
    IrPhi => new Identity(value),
    _ when depth <= 0 => new Identity(value),
    IrBinary binary => (3, binary.Op, Key(binary.Lhs, classOf, depth - 1), Key(binary.Rhs, classOf, depth - 1)),
    IrCast cast => (4, cast.Op, cast.Type, Key(cast.Value, classOf, depth - 1)),
    _ => new Identity(value),
  };

  private sealed class Identity(IrValue value) {
    private readonly IrValue _value = value;
    public override bool Equals(object? obj) => obj is Identity other && ReferenceEquals(other._value, this._value);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this._value);
  }

  /// <summary>A phi's class, type and incoming keys; a missing incoming value (null) never agrees.</summary>
  private sealed class Signature(int phiClass, IrType type, object?[] incoming) {
    private readonly int _class = phiClass;
    private readonly IrType _type = type;
    private readonly object?[] _incoming = incoming;
    private readonly int _hash = incoming.Aggregate(HashCode.Combine(phiClass, type),
      (hash, key) => HashCode.Combine(hash, key));

    public override int GetHashCode() => this._hash;

    public override bool Equals(object? obj) => obj is Signature other && other._class == this._class
      && Equals(other._type, this._type) && other._incoming.Length == this._incoming.Length
      && this.IncomingEqual(other);

    private bool IncomingEqual(Signature other) {
      for (var i = 0; i < this._incoming.Length; ++i)
        if (this._incoming[i] is not { } key || !key.Equals(other._incoming[i]))
          return false;
      return true;
    }
  }

  /// <summary>
  /// Splits off, a class at a time, the members that disagree with the class's first phi. Kept for the
  /// phis whose predecessor lists differ, where agreeing need not be symmetric.
  /// </summary>
  internal static void RefineByLeader(Dictionary<IrPhi, int> classOf) {
    for (var splitting = true; splitting;) {
      splitting = false;
      foreach (var group in classOf.GroupBy(p => p.Value).Select(g => g.Select(p => p.Key).ToList()).ToList()) {
        if (group.Count < 2)
          continue;
        var leader = group[0];
        var split = group.Skip(1).Where(other => !Agree(leader, other, classOf)).ToList();
        if (split.Count == 0)
          continue;

        var fresh = classOf.Values.Max() + 1;    // everything that disagreed with the leader leaves
        foreach (var phi in split)
          classOf[phi] = fresh;
        splitting = true;
      }
    }
  }

  private static int MergeAffineInductions(IrLoopAnalysis.Loop loop, IrDominators dominators) {
    var recurrences = IrScalarEvolution.FindRecurrences(loop);
    if (recurrences.Count < 2)
      return 0;

    var eliminated = 0;
    foreach (var leader in recurrences) {
      if (leader.Phi.Parent is null)
        continue;
      // Try both directions: an odd step can represent an even step, but not necessarily the reverse.
      foreach (var candidate in recurrences) {
        if (ReferenceEquals(leader, candidate) || candidate.Phi.Parent is null)
          continue;
        if (TryEliminate(leader, candidate, dominators))
          ++eliminated;
      }
    }
    return eliminated;
  }

  private static bool TryEliminate(IrScalarEvolution.AddRecurrence leader,
      IrScalarEvolution.AddRecurrence candidate, IrDominators dominators) {
    var type = candidate.Phi.Type;
    if (!Equals(type, leader.Phi.Type) || !Equals(type, leader.Start.Type)
        || !Equals(type, candidate.Start.Type) || leader.Start is IrUndef || candidate.Start is IrUndef
        || !IrAffineStep.TryScale(leader.Step, candidate.Step, out var scale))
      return false;

    var loop = candidate.Loop;
    var phi = candidate.Phi;
    var update = candidate.Update;
    var users = phi.Users.Where(user => !ReferenceEquals(user, update)).Distinct().ToList();
    if (users.OfType<IrPhi>().Any(user => !CanRewriteEdges(user, phi, loop.Header, dominators)))
      return false;

    var updateIsDead = update.Users.All(user => ReferenceEquals(user, phi));
    // Phi uses are edge uses, not ordinary instructions at which we can sink the arithmetic.
    var exitOnly = updateIsDead && users.All(user => user is not IrPhi && user.Parent is { } block
      && !loop.Contains(block));
    var constantOffset = ConstantOffset(leader.Start, candidate.Start, scale, type);
    if (!exitOnly && !IsCheap(scale, constantOffset, type))
      return false;

    // No observations at all: drop the cycle without manufacturing arithmetic for DCE.
    if (exitOnly && users.Count == 0) {
      phi.EraseFromParent();
      update.EraseFromParent();
      return true;
    }

    var entry = loop.UniqueEnteringBlock!;
    var offset = constantOffset is { } delta
      ? new IrConstantInt(type, delta)
      : BuildOffset(leader.Start, candidate.Start, scale, entry);

    if (exitOnly && scale != 1) {
      foreach (var user in users)
        user.ReplaceOperand(phi, BuildValue(leader.Phi, scale, offset, user.Parent!, user));
    } else {
      var header = loop.Header;
      var anchor = header.Instructions.First(instruction => instruction is not IrPhi);
      phi.ReplaceAllUsesWith(BuildValue(leader.Phi, scale, offset, header, anchor));
    }

    phi.EraseFromParent();
    if (update.HasNoUsers)
      update.EraseFromParent();
    return true;
  }

  private static bool CanRewriteEdges(IrPhi user, IrPhi value, IrBasicBlock header, IrDominators dominators) {
    for (var i = 0; i < user.Operands.Count; ++i)
      if (ReferenceEquals(user.GetOperand(i), value)
          && !dominators.Dominates(header, user.IncomingBlocks[i]))
        return false;
    return true;
  }

  private static long? ConstantOffset(IrValue left, IrValue right, long scale, IrType type) {
    if (scale == 1 && ReferenceEquals(left, right))
      return 0;
    if (scale == 0 && right is IrConstantInt initial)
      return IrConstFold.Wrap(initial.Value, type);
    return left is IrConstantInt a && right is IrConstantInt b
      ? IrConstFold.Wrap(unchecked(b.Value - scale * a.Value), type)
      : null;
  }

  private static bool IsCheap(long scale, long? offset, IrType type)
    => scale is 0 or 1 or -1 || (offset == 0 && BitOperations.IsPow2(new IrConstantInt(type, scale).ZeroExtended));

  private static IrValue BuildOffset(IrValue left, IrValue right, long scale, IrBasicBlock entry) {
    if (scale == 0)
      return right;
    var anchor = entry.Terminator!;
    if (scale == -1)
      return entry.InsertBefore(new IrBinary(IrBinaryOp.Add, right, left), anchor);
    var scaled = Scale(left, scale, entry, anchor);
    return scaled is IrConstantInt { IsZero: true }
      ? right
      : entry.InsertBefore(new IrBinary(IrBinaryOp.Sub, right, scaled), anchor);
  }

  private static IrValue BuildValue(IrValue leader, long scale, IrValue offset,
      IrBasicBlock block, IrInstruction anchor) {
    if (scale == 0)
      return offset;
    if (scale == -1)
      return block.InsertBefore(new IrBinary(IrBinaryOp.Sub, offset, leader), anchor);
    var scaled = Scale(leader, scale, block, anchor);
    return offset is IrConstantInt { IsZero: true }
      ? scaled
      : block.InsertBefore(new IrBinary(IrBinaryOp.Add, scaled, offset), anchor);
  }

  private static IrValue Scale(IrValue value, long scale, IrBasicBlock block, IrInstruction anchor) {
    if (scale == 1)
      return value;
    if (value is IrConstantInt constant)
      return new IrConstantInt(value.Type, IrConstFold.Wrap(unchecked(constant.Value * scale), value.Type));
    var factor = new IrConstantInt(value.Type, scale);
    if (BitOperations.IsPow2(factor.ZeroExtended))
      return block.InsertBefore(new IrBinary(IrBinaryOp.Shl, value,
        new IrConstantInt(value.Type, BitOperations.TrailingZeroCount(factor.ZeroExtended))), anchor);
    return block.InsertBefore(new IrBinary(IrBinaryOp.Mul, value, factor), anchor);
  }

  /// <summary>
  /// Whether two phis carry the same value on every edge. Incoming values match when they are the same
  /// value, or when they are two phis currently believed congruent — which is what lets a cycle be
  /// proved: each phi's latch value is the other's, and neither is settled until both are.
  /// </summary>
  private static bool Agree(IrPhi left, IrPhi right, Dictionary<IrPhi, int> classOf) {
    if (!Equals(left.Type, right.Type) || left.IncomingBlocks.Count != right.IncomingBlocks.Count)
      return false;

    foreach (var predecessor in left.IncomingBlocks) {
      var a = left.IncomingFrom(predecessor);
      var b = right.IncomingFrom(predecessor);
      if (a is null || b is null)
        return false;
      if (!SameValue(a, b, classOf, depth: 4))
        return false;
    }
    return true;
  }

  /// <summary>
  /// Whether two values are the same, given what is currently believed about the phis.
  ///
  /// The derived case is what makes this an INDUCTION-VARIABLE pass rather than a duplicate-phi one.
  /// Two counters in lockstep do not carry each other directly - each carries its own <c>i + 1</c>,
  /// and those are separate instructions. They are the same value exactly when the operation matches
  /// and the operands are the same, which for the operand that IS the phi is the assumption being
  /// tested. The recursion terminates on phis, and the depth bound is only there so a long chain of
  /// arithmetic cannot cost more to compare than it could ever save.
  /// </summary>
  private static bool SameValue(IrValue a, IrValue b, Dictionary<IrPhi, int> classOf, int depth) {
    if (ReferenceEquals(a, b))
      return true;
    if (a is IrConstantInt x && b is IrConstantInt y)
      return x.Value == y.Value && Equals(x.Type, y.Type);
    if (a is IrPhi pa && b is IrPhi pb)
      return classOf.TryGetValue(pa, out var ca) && classOf.TryGetValue(pb, out var cb) && ca == cb;
    if (depth <= 0)
      return false;
    return (a, b) switch {
      (IrBinary ba, IrBinary bb) when ba.Op == bb.Op
        => SameValue(ba.Lhs, bb.Lhs, classOf, depth - 1) && SameValue(ba.Rhs, bb.Rhs, classOf, depth - 1),
      (IrCast ca2, IrCast cb2) when ca2.Op == cb2.Op && Equals(ca2.Type, cb2.Type)
        => SameValue(ca2.Value, cb2.Value, classOf, depth - 1),
      _ => false,
    };
  }
}
