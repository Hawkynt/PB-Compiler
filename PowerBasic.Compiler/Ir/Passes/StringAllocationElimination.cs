using System.Diagnostics;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Eliminates single-use string allocations whose contents need not be materialized.
///
/// <para>
/// O0286 is the general allocation-elimination idea, but the IR does not need general escape
/// analysis for this useful string case: a substring with exactly one user, <c>rt_str_len</c>, is
/// already proven not to escape. LEFT$/RIGHT$/MID$ determine their result length entirely from the
/// source length and their integer arguments, so materializing the bytes is wasted work.
/// </para>
///
/// <para>
/// The replacement <c>rt_str_len(source)</c> is deliberately inserted where the substring call used
/// to execute, rather than where its outer LEN executes. The substring routines consume their owned
/// source handle; keeping that consumption at the original program point preserves call ordering and
/// temporary lifetime even when the SSA value is carried into another block.
/// </para>
/// </summary>
public static partial class StringAllocationElimination {

  private const string _LEN = "rt_str_len";
  private const string _LEFT = "rt_str_left";
  private const string _RIGHT = "rt_str_right";
  private const string _MID = "rt_str_mid";
  private const string _MID2 = "rt_str_mid2";
  private const int _MAX_PROVEN_LENGTH = 255;

  /// <summary>Eliminates proven non-escaping string trees and length-only slices; the number removed.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);

    var rewritten = 0;
    int sweep;
    do {
      sweep = 0;
      foreach (var function in module.Functions.ToList()) {
        if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
          continue;

        foreach (var owner in function.AllInstructions.OfType<IrCall>().ToList())
          if (TryEliminateOwner(owner))
            ++sweep;

        foreach (var consumer in function.AllInstructions.OfType<IrCall>().ToList())
          if (TryEliminateFreshTree(consumer))
            ++sweep;

        foreach (var length in function.AllInstructions.OfType<IrCall>().ToList()) {
          if (length.Parent is null || length.Callee is not IrFunction { Name: _LEN } || length.ArgCount != 1)
            continue;
          if (length.GetOperand(1) is not IrCall { Parent: not null, Callee: IrFunction sliceCallee } slice
              || slice.Users.Count != 1)
            continue;

          var expectedArgs = sliceCallee.Name switch {
            _LEFT or _RIGHT => 2,
            _MID => 3,
            _MID2 => 2,
            _ => 0,
          };
          if (expectedArgs == 0 || slice.ArgCount != expectedArgs)
            continue;

          var block = slice.Parent!;
          var source = slice.GetOperand(1);
          var sourceLength = block.InsertBefore(new IrCall(length.Type, length.Callee, [source]), slice);
          var replacement = sliceCallee.Name switch {
            _LEFT or _RIGHT => ClampCount(block, slice, slice.GetOperand(2), sourceLength),
            _MID => MidLength(block, slice, sourceLength, slice.GetOperand(2), slice.GetOperand(3)),
            _MID2 => MidToEndLength(block, slice, sourceLength, slice.GetOperand(2)),
            _ => throw new UnreachableException(),
          };

          length.ReplaceAllUsesWith(replacement);
          length.EraseFromParent();
          slice.EraseFromParent();
          ++sweep;
        }
      }
      rewritten += sweep;
    } while (sweep != 0);

    return rewritten;
  }

  // A local owner can have several scalar readers. The handle is unnecessary only if the
  // complete use graph (including every private copy and the final release) is accounted for.
  private static bool TryEliminateOwner(IrCall owner) {
    if (owner.Parent is not { Parent: not null } block || !owner.Type.IsPointer || owner.Users.Count < 2)
      return false;
    var tree = new FreshTree(block);
    if (!tree.TryDescribe(owner, 0, out _, isOwner: true))
      return false;

    if (TryEliminateConditionalOwner(block, owner, tree))
      return true;

    IrCall? release = null;
    var readers = new List<IrCall>();
    var copies = new List<IrCall>();
    var isCharacter = owner.Callee is IrFunction { Name: "rt_str_chr" };
    foreach (var user in owner.Users) {
      if (UnaryUse(user, owner, block) is not { } call || call.Callee is not IrFunction callee)
        return false;
      switch (callee.Name) {
        case "rt_str_free" when call.Type == IrType.Void && release is null:
          release = call;
          break;
        case "rt_str_len_borrow" when call.Type == IrType.I32:
          readers.Add(call);
          break;
        case "rt_str_dup" when call.Type.IsPointer && call.Users.Count == 1:
          if (UnaryUse(call.Users[0], call, block) is not { } reader || !IsScalarConsumer(reader, isCharacter))
            return false;
          copies.Add(call);
          readers.Add(reader);
          break;
        default:
          return false;
      }
    }

    if (release is null || !IsUnobserved(block, release, [.. tree.Producers, .. copies, .. readers]))
      return false;
    ReplaceOwnerReaders(block, owner, tree, readers);
    release.EraseFromParent();
    foreach (var copy in copies)
      copy.EraseFromParent();
    for (var i = tree.Producers.Count - 1; i >= 0; --i)
      tree.Producers[i].EraseFromParent();
    return true;
  }

  // Two exclusive consumers need no common free: each arm takes ownership exactly once.
  private static bool TryEliminateConditionalOwner(IrBasicBlock block, IrCall owner, FreshTree tree) {
    if (owner.Users.Count != 2 || block.Terminator is not IrCondBr branch
        || ReferenceEquals(branch.IfTrue, branch.IfFalse))
      return false;
    var readers = new List<IrCall>();
    var isCharacter = owner.Callee is IrFunction { Name: "rt_str_chr" };
    foreach (var arm in new[] { branch.IfTrue, branch.IfFalse }) {
      if (ReferenceEquals(arm, block) || ReferenceEquals(arm, arm.Parent?.Entry)
          || arm.Predecessors.Count() != 1)
        return false;
      var reader = owner.Users.OfType<IrCall>().FirstOrDefault(user => ReferenceEquals(user.Parent, arm));
      if (reader is null || UnaryUse(reader, owner, block) is null || !IsScalarConsumer(reader, isCharacter))
        return false;
      readers.Add(reader);
    }

    var remaining = new HashSet<IrCall>(tree.Producers, ReferenceEqualityComparer.Instance);
    if (!ScanLifetimeBlock(block, readers[0], remaining, false) || remaining.Count != 0)
      return false;
    foreach (var reader in readers)
      if (!ScanLifetimeBlock(reader.Parent!, reader, remaining, true))
        return false;

    ReplaceOwnerReaders(block, owner, tree, readers);
    for (var i = tree.Producers.Count - 1; i >= 0; --i)
      tree.Producers[i].EraseFromParent();
    return true;
  }

  private static IrCall? UnaryUse(IrInstruction user, IrValue value, IrBasicBlock block)
    => user is IrCall { Callee: IrFunction { IsDeclaration: true }, ArgCount: 1 } call
       && call.Parent is { } parent && ReferenceEquals(parent.Parent, block.Parent)
       && ReferenceEquals(call.GetOperand(1), value) ? call : null;

  private static bool IsScalarConsumer(IrCall call, bool isCharacter)
    => call.Callee is IrFunction callee && (callee.Name switch {
      _LEN => call.Type == IrType.I32,
      "rt_str_asc" => isCharacter && call.Type == IrType.I32,
      "rt_str_free" => call.Type == IrType.Void,
      _ => false,
    });

  private static void ReplaceOwnerReaders(IrBasicBlock block, IrCall owner, FreshTree tree, List<IrCall> readers) {
    IrValue? length = null;
    IrValue? character = null;
    foreach (var reader in readers) {
      switch (((IrFunction)reader.Callee).Name) {
        case _LEN or "rt_str_len_borrow":
          length ??= tree.EmitLength(owner);
          reader.ReplaceAllUsesWith(length);
          break;
        case "rt_str_asc":
          character ??= block.InsertBefore(new IrBinary(IrBinaryOp.And, owner.GetOperand(1),
            IrBuilder.ConstI32(255)), owner);
          reader.ReplaceAllUsesWith(character);
          break;
      }
      reader.EraseFromParent();
    }
  }

  // A bounded tree proves both non-escape (one ownership use per node) and the absence of a
  // byte observer. Restrict its lifetime to a unique path with no intervening heap observations.
  private static bool TryEliminateFreshTree(IrCall consumer) {
    if (consumer.Parent is not { Parent: not null }
        || consumer.Callee is not IrFunction { IsDeclaration: true } observer)
      return false;
    var name = observer.Name;
    if (name is "rt_str_compare" or "rt_str_compare_eq")
      return TryEliminateCharacterCompare(consumer, name == "rt_str_compare_eq");
    if (consumer.ArgCount != 1)
      return false;
    if (name is not (_LEN or "rt_str_asc" or "rt_str_free"))
      return false;
    if (name == "rt_str_free" ? consumer.Type != IrType.Void : consumer.Type != IrType.I32)
      return false;
    if (consumer.GetOperand(1) is not IrCall { Parent: { Parent: not null } block } root)
      return false;

    var tree = new FreshTree(block);
    if (!tree.TryDescribe(root, 0, out _) || !IsUnobserved(block, consumer, tree.Producers))
      return false;

    if (name == "rt_str_asc") {
      // ASC of an empty string is target dependent, but CHR always contains exactly one byte.
      if (root.Callee is not IrFunction { Name: "rt_str_chr" })
        return false;
      var code = root.GetOperand(1);
      var lowByte = block.InsertBefore(new IrBinary(IrBinaryOp.And, code, IrBuilder.ConstI32(255)), root);
      consumer.ReplaceAllUsesWith(lowByte);
    } else if (name == _LEN)
      consumer.ReplaceAllUsesWith(tree.EmitLength(root));

    consumer.EraseFromParent();
    for (var i = tree.Producers.Count - 1; i >= 0; --i)
      tree.Producers[i].EraseFromParent();
    return true;
  }

  private static bool TryEliminateCharacterCompare(IrCall consumer, bool equalityOnly) {
    if (consumer.ArgCount != 2 || consumer.Type != IrType.I32
        || consumer.GetOperand(1) is not IrCall { Parent: { } block, Callee: IrFunction { Name: "rt_str_chr" } } left
        || consumer.GetOperand(2) is not IrCall { Callee: IrFunction { Name: "rt_str_chr" } } right)
      return false;
    var tree = new FreshTree(block);
    if (!tree.TryDescribe(left, 0, out _) || !tree.TryDescribe(right, 0, out _)
        || !IsUnobserved(block, consumer, tree.Producers))
      return false;

    var a = block.InsertBefore(new IrBinary(IrBinaryOp.And, left.GetOperand(1), IrBuilder.ConstI32(255)), left);
    var b = block.InsertBefore(new IrBinary(IrBinaryOp.And, right.GetOperand(1), IrBuilder.ConstI32(255)), right);
    var at = consumer.Parent!;
    var equal = at.InsertBefore(new IrCmp(IrCmpPred.Eq, a, b), consumer);
    IrValue unequal = IrBuilder.ConstI32(1);
    if (!equalityOnly) {
      var less = at.InsertBefore(new IrCmp(IrCmpPred.Ult, a, b), consumer);
      unequal = at.InsertBefore(new IrSelect(less, IrBuilder.ConstI32(-1), unequal), consumer);
    }
    var result = at.InsertBefore(new IrSelect(equal, IrBuilder.ConstI32(0), unequal), consumer);
    consumer.ReplaceAllUsesWith(result);
    consumer.EraseFromParent();
    left.EraseFromParent();
    right.EraseFromParent();
    return true;
  }

  /// <summary>Proves the producer graph without mutating IR; only a successful proof can emit scalars.</summary>
  private sealed class FreshTree(IrBasicBlock block) {
    private readonly List<IrValue> _dynamicLengths = [];
    private int _constantLength;
    private IrRangeAnalysis? _ranges;

    public List<IrCall> Producers { get; } = [];

    public bool TryDescribe(IrValue value, int depth, out int maxLength, bool isOwner = false) {
      maxLength = 0;
      if (value is IrNullPtr)
        return true;
      // Bound recursion even for adversarially deep expression trees.
      if (depth >= 64 || value is not IrCall { Callee: IrFunction { IsDeclaration: true } callee } call
          || !ReferenceEquals(call.Parent, block) || !call.Type.IsPointer || (!isOwner && call.Users.Count != 1)
          || this.Producers.Contains(call))
        return false;

      switch (callee.Name) {
        case "rt_str_chr" when call.ArgCount == 1 && call.GetOperand(1).Type == IrType.I32:
          ++this._constantLength;
          maxLength = 1;
          break;
        case "rt_str_space" when call.ArgCount == 1:
        case "rt_str_string" when call.ArgCount == 2 && call.GetOperand(2).Type == IrType.I32:
          if (!this.TryCount(call.GetOperand(1), out maxLength))
            return false;
          break;
        case "rt_str_const" when call.ArgCount == 2:
          if (!this.TryLiteral(call.GetOperand(1), call.GetOperand(2), out maxLength))
            return false;
          break;
        case "rt_str_ucase" or "rt_str_lcase" or "rt_str_ucase_ascii" or "rt_str_lcase_ascii"
          when call.ArgCount == 1:
          if (!this.TryDescribe(call.GetOperand(1), depth + 1, out maxLength))
            return false;
          break;
        case "rt_str_concat" when call.ArgCount == 2:
          if (!this.TryAddPieces(call, depth, 1, out maxLength))
            return false;
          break;
        case "rt_str_concat_n" when call.ArgCount is >= 3 and <= 65
          && call.GetOperand(1) is IrConstantInt arity && arity.Value == call.ArgCount - 1:
          if (!this.TryAddPieces(call, depth, 2, out maxLength))
            return false;
          break;
        case "rt_str_append_lit" when call.ArgCount == 3:
          if (!this.TryDescribe(call.GetOperand(1), depth + 1, out var left)
              || !this.TryLiteral(call.GetOperand(2), call.GetOperand(3), out var right)
              || right > _MAX_PROVEN_LENGTH - left)
            return false;
          maxLength = left + right;
          break;
        default:
          return false;
      }

      this.Producers.Add(call);
      return true;
    }

    private bool TryCount(IrValue value, out int maximum) {
      maximum = 0;
      if (value.Type != IrType.I32)
        return false;
      if (value is IrConstantInt count) {
        if (count.Value is < 0 or > _MAX_PROVEN_LENGTH)
          return false;
        maximum = (int)count.Value;
        this._constantLength += maximum;
        return true;
      }
      this._ranges ??= IrRangeAnalysis.Build(block.Parent!);
      if (this._ranges is null)
        return false;
      var range = this._ranges.RangeAt(value, block);
      if (range.IsEmpty || range.Lo < 0 || range.Hi > _MAX_PROVEN_LENGTH)
        return false;
      maximum = (int)range.Hi;
      this._dynamicLengths.Add(value);
      return true;
    }

    private bool TryLiteral(IrValue source, IrValue count, out int length) {
      length = 0;
      return source is IrGlobalVariable { Bytes: { } bytes }
        && count is IrConstantInt literalCount && literalCount.Value <= bytes.Length
        && this.TryCount(count, out length);
    }

    private bool TryAddPieces(IrCall call, int depth, int first, out int length) {
      length = 0;
      for (var i = first; i <= call.ArgCount; ++i) {
        if (!this.TryDescribe(call.GetOperand(i), depth + 1, out var piece)
            || piece > _MAX_PROVEN_LENGTH - length)
          return false;
        length += piece;
      }
      return true;
    }

    public IrValue EmitLength(IrInstruction at) {
      if (this._dynamicLengths.Count == 0)
        return IrBuilder.ConstI32(this._constantLength);
      var total = this._dynamicLengths[0];
      foreach (var next in this._dynamicLengths.Skip(1))
        total = block.InsertBefore(new IrBinary(IrBinaryOp.Add, total, next), at);
      if (this._constantLength != 0)
        total = block.InsertBefore(new IrBinary(IrBinaryOp.Add, total, IrBuilder.ConstI32(this._constantLength)), at);
      return total;
    }
  }

  private static bool IsUnobserved(IrBasicBlock block, IrCall consumer, List<IrCall> producers) {
    var remaining = new HashSet<IrCall>(producers, ReferenceEqualityComparer.Instance);
    var target = consumer.Parent!;
    if (ReferenceEquals(block, target))
      return ScanLifetimeBlock(block, consumer, remaining, false) && remaining.Count == 0;

    // Discover the region ending at the consumer, not at arbitrary function exits.
    var region = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<IrBasicBlock>();
    pending.Push(block);
    while (pending.TryPop(out var current)) {
      if (!region.Add(current))
        continue;
      if (!ScanLifetimeBlock(current, consumer, remaining, !ReferenceEquals(current, block)))
        return false;
      if (ReferenceEquals(current, target))
        continue;
      if (current.Terminator is not (IrBr or IrCondBr))
        return false;
      foreach (var successor in current.Successors)
        pending.Push(successor);
    }
    if (!region.Contains(target) || remaining.Count != 0)
      return false;

    // Every graph operation must execute before the consumer on every path. No outside edge may
    // enter midway through the lifetime, and a backedge could consume the same owner twice.
    var dominators = IrDominators.Build(block.Parent!);
    if (dominators is null || producers.Any(call => !dominators.Dominates(call.Parent!, target)))
      return false;
    var indegrees = new Dictionary<IrBasicBlock, int>(ReferenceEqualityComparer.Instance);
    foreach (var current in region) {
      var predecessors = current.Predecessors.ToArray();
      if (ReferenceEquals(current, block)) {
        if (predecessors.Any(region.Contains))
          return false;
        indegrees[current] = 0;
      } else {
        if (ReferenceEquals(current, current.Parent?.Entry) || predecessors.Any(p => !region.Contains(p)
            || ReferenceEquals(p, target)))
          return false;
        indegrees[current] = predecessors.Length;
      }
    }

    var ready = new Queue<IrBasicBlock>([block]);
    var seen = 0;
    while (ready.TryDequeue(out var current)) {
      ++seen;
      if (ReferenceEquals(current, target))
        continue;
      foreach (var successor in current.Successors.Distinct())
        if (--indegrees[successor] == 0)
          ready.Enqueue(successor);
    }
    return seen == region.Count;
  }

  private static bool ScanLifetimeBlock(IrBasicBlock block, IrCall consumer,
      HashSet<IrCall> remaining, bool started) {
    foreach (var instruction in block.Instructions) {
      if (ReferenceEquals(instruction, consumer))
        return true;
      if (instruction is IrCall call && remaining.Remove(call)) {
        started = true;
        continue;
      }
      if (started && instruction is not (IrBr or IrCondBr or IrPhi { Type.IsInteger: true }
          or IrCast or IrCmp or IrSelect or IrBinary {
            Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor,
            Type.IsInteger: true }))
        return false;
    }
    return !ReferenceEquals(block, consumer.Parent);
  }

  /// <summary>LEFT$/RIGHT$: min(max(count, 0), sourceLength).</summary>
  private static IrValue ClampCount(IrBasicBlock block, IrInstruction at, IrValue count, IrValue sourceLength) {
    var zero = new IrConstantInt(count.Type, 0);
    var negative = block.InsertBefore(new IrCmp(IrCmpPred.Slt, count, zero), at);
    var nonNegative = block.InsertBefore(new IrSelect(negative, zero, count), at);
    var pastEnd = block.InsertBefore(new IrCmp(IrCmpPred.Sgt, nonNegative, sourceLength), at);
    return block.InsertBefore(new IrSelect(pastEnd, sourceLength, nonNegative), at);
  }

  /// <summary>MID$(s,start): max(0, sourceLength - max(start,1) + 1).</summary>
  private static IrValue MidToEndLength(IrBasicBlock block, IrInstruction at, IrValue sourceLength, IrValue start) {
    var (clampedStart, pastEnd) = ClampStart(block, at, sourceLength, start);
    var one = new IrConstantInt(start.Type, 1);
    var remainingMinusOne = block.InsertBefore(new IrBinary(IrBinaryOp.Sub, sourceLength, clampedStart), at);
    var remaining = block.InsertBefore(new IrBinary(IrBinaryOp.Add, remainingMinusOne, one), at);
    return block.InsertBefore(new IrSelect(pastEnd, new IrConstantInt(sourceLength.Type, 0), remaining), at);
  }

  /// <summary>MID$(s,start,count), including its start&lt;1, start&gt;LEN and count&lt;=0 rules.</summary>
  private static IrValue MidLength(IrBasicBlock block, IrInstruction at, IrValue sourceLength, IrValue start, IrValue count) {
    var (clampedStart, pastEnd) = ClampStart(block, at, sourceLength, start);
    var one = new IrConstantInt(start.Type, 1);
    var zero = new IrConstantInt(count.Type, 0);
    var remainingMinusOne = block.InsertBefore(new IrBinary(IrBinaryOp.Sub, sourceLength, clampedStart), at);
    var remaining = block.InsertBefore(new IrBinary(IrBinaryOp.Add, remainingMinusOne, one), at);
    var nonPositive = block.InsertBefore(new IrCmp(IrCmpPred.Sle, count, zero), at);
    var tooLong = block.InsertBefore(new IrCmp(IrCmpPred.Sgt, count, remaining), at);
    var bounded = block.InsertBefore(new IrSelect(tooLong, remaining, count), at);
    var positive = block.InsertBefore(new IrSelect(nonPositive, zero, bounded), at);
    return block.InsertBefore(new IrSelect(pastEnd, zero, positive), at);
  }

  private static (IrValue Start, IrValue PastEnd) ClampStart(
      IrBasicBlock block, IrInstruction at, IrValue sourceLength, IrValue start) {
    var one = new IrConstantInt(start.Type, 1);
    var beforeFirst = block.InsertBefore(new IrCmp(IrCmpPred.Slt, start, one), at);
    var clamped = block.InsertBefore(new IrSelect(beforeFirst, one, start), at);
    var pastEnd = block.InsertBefore(new IrCmp(IrCmpPred.Sgt, clamped, sourceLength), at);
    return (clamped, pastEnd);
  }
}
