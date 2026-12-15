namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0293 — removes an eager string duplicate when two SSA names can share one immutable handle until
/// one of their ownership lifetimes ends.
///
/// <para>
/// Lowering gives every string variable its own owned handle. Consequently <c>b$ = a$</c> reads
/// <c>a$</c> through <c>rt_str_dup</c>, and after <see cref="Mem2Reg"/> that duplicate becomes the SSA
/// value representing <c>b$</c>. Reads of either variable duplicate that owned value again before a
/// consuming runtime call, while replacement/scope exit ends the value's lifetime with
/// <c>rt_str_free</c>.
/// </para>
///
/// <para>
/// For a proven pair of such lifetimes, the assignment duplicate is unnecessary. Both SSA
/// names may reference the same immutable handle; the earlier of their two releases merely drops one
/// alias and is removed, while the later release remains the single owner release. If either variable
/// is subsequently changed, lowering already reads its old value through <c>rt_str_dup</c> before the
/// replacement free, so the actual byte copy happens at that first mutation rather than at assignment.
/// </para>
///
/// <para>
/// The CFG proof tracks the two live owners independently on each reachable path. Only borrowed
/// duplicates and releases may observe the raw handles. A release must have the same keep/drop
/// decision on all paths reaching it; opaque calls, overlapping lifetimes and ambiguous releases
/// decline rather than changing the runtime ownership protocol.
/// </para>
/// </summary>
public static class StringCopyOnWriteElision {

  private const string _DUP = "rt_str_dup";
  private const string _FREE = "rt_str_free";

  /// <summary>Elides provably delayable ownership copies in <paramref name="fn"/>; returns the number removed.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.Entry is null || fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var changed = 0;
    foreach (var copy in fn.AllInstructions.OfType<IrCall>().ToList()) {
      if (copy.Parent is null || !IsCall(copy, _DUP, out var source))
        continue;
      if (TryElide(copy, source!))
        ++changed;
    }
    return changed;
  }

  [Flags]
  private enum Owner {
    None = 0,
    Source = 1,
    Copy = 2,
    Both = Source | Copy,
  }

  private static bool TryElide(IrCall copy, IrValue source) {
    // Loads and unproven pointer producers may name storage released through a different SSA value.
    if (!source.Type.IsPointer || !IsOwnedSource(source))
      return false;

    var function = copy.Parent!.Parent!;
    var uses = new Dictionary<IrInstruction, (Owner Owner, bool IsRelease)>(ReferenceEqualityComparer.Instance);
    if (!TryCollectUses(function, source, Owner.Source, uses)
        || !TryCollectUses(function, copy, Owner.Copy, uses)
        || !TryProveReleases(function, copy, source, uses, out var releases))
      return false;

    // Do not change any use until every reachable path agrees on every release.
    copy.ReplaceAllUsesWith(source);
    copy.EraseFromParent();
    foreach (var (release, isAliasDrop) in releases)
      if (isAliasDrop)
        release.EraseFromParent();
    return true;
  }

  private static bool IsOwnedSource(IrValue source)
    => source is IrArgument or IrNullPtr
       || source is IrCall { Callee: IrFunction callee }
       && (callee.Name == _DUP || StringAppendInPlace.IsFreshStringAllocation(callee.Name));

  private static bool TryCollectUses(IrFunction function, IrValue value, Owner owner,
      Dictionary<IrInstruction, (Owner Owner, bool IsRelease)> uses) {
    foreach (var user in value.Users) {
      if (!ReferenceEquals(user.Parent?.Parent, function))
        return false;
      var isRelease = IsCall(user, _FREE, out var argument) && ReferenceEquals(argument, value);
      if (!isRelease && !(IsCall(user, _DUP, out argument) && ReferenceEquals(argument, value)))
        return false;
      uses[user] = (owner, isRelease);
    }
    return true;
  }

  /// <summary>
  /// Forward finite-state ownership analysis. Keep the four possible live-owner sets separate
  /// at joins: unioning them would lose the distinction between first and last releases.
  /// </summary>
  private static bool TryProveReleases(IrFunction function, IrCall copy, IrValue source,
      Dictionary<IrInstruction, (Owner Owner, bool IsRelease)> uses,
      out Dictionary<IrInstruction, bool> releases) {
    releases = new(ReferenceEqualityComparer.Instance);
    var remaining = new HashSet<IrInstruction>(uses.Keys, ReferenceEqualityComparer.Instance);
    var visited = new HashSet<(IrBasicBlock Block, Owner Live)>();
    var pending = new Queue<(IrBasicBlock Block, Owner Live)>();
    pending.Enqueue((function.Entry!, source is IrInstruction ? Owner.None : Owner.Source));

    while (pending.TryDequeue(out var state)) {
      if (!visited.Add(state))
        continue;
      var (block, live) = state;
      foreach (var instruction in block.Instructions) {
        if (ReferenceEquals(instruction, source)) {
          // A new dynamic source must not replace storage still named by either old owner.
          if (live != Owner.None)
            return false;
          live = Owner.Source;
        }

        if (!uses.TryGetValue(instruction, out var use))
          continue;
        remaining.Remove(instruction);
        if (!TryTransfer(instruction, copy, use, releases, ref live))
          return false;
      }

      foreach (var successor in block.Successors)
        pending.Enqueue((successor, live));
    }

    // Unreachable raw uses have no proven ownership state and must not be rewritten.
    return remaining.Count == 0;
  }

  private static bool TryTransfer(IrInstruction instruction, IrCall copy, (Owner Owner, bool IsRelease) use,
      Dictionary<IrInstruction, bool> releases, ref Owner live) {
    if ((live & use.Owner) == Owner.None)
      return false; // borrow or release of a dead owner

    if (ReferenceEquals(instruction, copy)) {
      if ((live & Owner.Copy) != Owner.None)
        return false; // the previous dynamic copy is still live on a backedge
      live |= Owner.Copy;
      return true;
    }

    if (!use.IsRelease)
      return true;

    var isAliasDrop = live == Owner.Both;
    if (releases.TryGetValue(instruction, out var previous) && previous != isAliasDrop)
      return false; // a static free cannot be both an alias drop and a real release

    releases[instruction] = isAliasDrop;
    live &= ~use.Owner;
    return true;
  }

  private static bool IsCall(IrInstruction instruction, string name, out IrValue? argument) {
    argument = null;
    if (instruction is not IrCall { Callee: IrFunction callee } call || callee.Name != name || call.ArgCount != 1)
      return false;
    argument = call.GetOperand(1);
    return true;
  }
}
