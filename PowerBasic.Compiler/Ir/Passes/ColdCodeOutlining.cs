namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0275: outlines structurally cold terminal side regions into private helper functions.
///
/// <para>
/// The pass deliberately starts with the extraction shape that has no live-outs: a single-entry
/// branch arm whose control flow ends in <see cref="IrRet"/> / <see cref="IrUnreachable"/> and never
/// rejoins the hot side. Values read from the surrounding function become helper parameters; values
/// produced inside the region must have no users outside it. This is the useful error/early-exit case
/// and, more importantly, it is the one that can be proven without inventing tuple returns or frame
/// sharing semantics.
/// </para>
/// <para>
/// In the absence of profile metadata O0275 uses conservative static coldness cues: an
/// unreachable-terminating side, a terminal exit from a loop, or the unlikely outcome of an equality
/// test against integer zero / a null pointer. The generated helper is <see cref="IrFunction.NoInline"/>
/// so a later inliner cannot immediately undo the transform. SPEED is the pipeline consumer because
/// outlining trades a little total code size for a smaller hot body.
/// </para>
/// </summary>
public static class ColdCodeOutlining {

  // A call + return replaces the outlined side in the caller. Three source instructions are therefore
  // the smallest region that actually shrinks the hot function at the IR instruction-count level.
  private const int MinRegionInstructions = 3;

  // Keep argument-move/call overhead bounded. This matches the deliberately small extraction boundary
  // used by mature hot/cold splitters and leaves larger live-in sets to a future target-aware cost model.
  private const int MaxLiveIns = 4;

  private const string GeneratedHelperMarker = "__cold_";

  /// <summary>Outlines eligible cold side regions; returns the number of helpers created.</summary>
  public static int Run(IrModule module) => Run(module, null);

  // The layout consumer supplies fresh profitability facts after each extraction. Keep the existing
  // extraction checks shared between both policies so layout cannot authorize an unsafe region.
  internal static int Run(IrModule module,
      Func<IrFunction, IReadOnlyList<IrBasicBlock>, IReadOnlyList<IrValue>, bool>? isProfitable) {
    ArgumentNullException.ThrowIfNull(module);
    var outlined = 0;

    // Snapshot: outlining appends helper functions to the module. A later RunOnModule call can see those
    // helpers, so explicitly leave generated bodies alone: their entire body is cold already.
    foreach (var function in module.Functions.ToList()) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm || IsGeneratedHelper(function))
        continue;

      var addressTaken = function.AddressTakenBlocks();
      foreach (var block in function.Blocks.ToList()) {
        if (!ReferenceEquals(block.Parent, function) || block.Terminator is not IrCondBr branch)
          continue;

        var region = ChooseRegion(function, block, branch, addressTaken);
        if (region is null || region.InstructionCount < MinRegionInstructions)
          continue;

        var liveIns = CollectLiveIns(function, region.Blocks);
        if (liveIns is null || liveIns.Count > MaxLiveIns)
          continue;

        if (isProfitable is not null && !isProfitable(function, region.Blocks, liveIns))
          continue;

        Outline(module, function, region.Blocks, liveIns, outlined++);
      }
    }

    return outlined;
  }

  private static bool IsGeneratedHelper(IrFunction function)
    => function.NoInline && function.Name.Contains(GeneratedHelperMarker, StringComparison.Ordinal);

  /// <summary>
  /// Puts an outlined helper back into every caller and deletes it; answers whether it did.
  ///
  /// <para>
  /// Outlining is worth doing only if the consumer can compile the result, and a private helper is one
  /// more whole function that has to select AND register-allocate. A consumer that cannot take it - the
  /// native x86 routing is the one that says so - would otherwise lose the entire CALLER too, which is
  /// a far worse trade than never having outlined at all. Undoing is exact rather than approximate
  /// because the extraction shape is fixed: the region has no live-outs, and <see cref="Outline"/>
  /// leaves the call site as the whole of its block - the call, and the return of its result - so
  /// putting it back is a branch into the cloned body. A call site in any other shape is refused
  /// outright rather than guessed at.
  /// </para>
  /// </summary>
  public static bool Reinline(IrModule module, IrFunction helper) {
    if (helper.IsDeclaration || !IsGeneratedHelper(helper))
      return false;

    var sites = module.Functions
      .Where(function => !function.IsDeclaration && !ReferenceEquals(function, helper))
      .SelectMany(function => function.AllInstructions)
      .OfType<IrCall>()
      .Where(call => ReferenceEquals(call.Callee, helper))
      .ToList();
    if (sites.Count == 0 || !sites.All(call => IsOutlinedCallSite(call, helper)))
      return false;

    for (var i = 0; i < sites.Count; ++i) {
      var call = sites[i];
      var block = call.Parent!;
      var arguments = call.Args.ToList();
      var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
      for (var parameter = 0; parameter < helper.Parameters.Count; ++parameter)
        seed[helper.Parameters[parameter]] = arguments[parameter];

      var cloned = IrCloner.Clone(block.Parent!, helper.Blocks, seed, $"recold{i}.");
      foreach (var instruction in block.Instructions.ToList())
        instruction.EraseFromParent();
      block.Append(new IrBr(cloned[helper.Blocks[0]]));
    }

    module.RemoveFunction(helper);
    return true;
  }

  /// <summary>The shape <see cref="Outline"/> leaves behind, and the only one <see cref="Reinline"/> undoes.</summary>
  private static bool IsOutlinedCallSite(IrCall call, IrFunction helper)
    => call.Parent is { Parent: not null } block
       && block.Instructions is [var first, IrRet returned]
       && ReferenceEquals(first, call)
       && (returned.Value is null || ReferenceEquals(returned.Value, call))
       && call.ArgCount == helper.Parameters.Count;

  private static Region? ChooseRegion(IrFunction function, IrBasicBlock branchBlock, IrCondBr branch,
      HashSet<IrBasicBlock> addressTaken) {
    if (ReferenceEquals(branch.IfTrue, branch.IfFalse))
      return null;

    var trueRegion = TryCollectRegion(function, branchBlock, branch.IfTrue, branch.IfFalse, addressTaken);
    var falseRegion = TryCollectRegion(function, branchBlock, branch.IfFalse, branch.IfTrue, addressTaken);

    // An edge whose terminal leaves are all unreachable is the strongest structural coldness signal.
    // Exactly one side has to end that way: comparing the two nullable flags instead read a missing
    // region (null) as different from a region that does NOT end in unreachable (false), and outlined
    // whatever the other side was - the rest of a module body, hot loop and all.
    var trueUnreachable = trueRegion?.EndsInUnreachable == true;
    var falseUnreachable = falseRegion?.EndsInUnreachable == true;
    if (trueUnreachable != falseUnreachable)
      return trueUnreachable ? trueRegion : falseRegion;

    // A side that loops back through the branch source is the continuing/hot path; the other terminal
    // side is the loop exit. Prefer this structural signal over generic value heuristics - but only
    // while the exit is straight-line. An exit region with a loop of its own is not a cold side, it is
    // the rest of the program: the first loop of a module body had the second, hot one outlined as
    // "cold" behind a call, out of reach of everything that optimizes a loop in its function.
    if (trueRegion is not null && !HasCycle(trueRegion) && CanReachWithoutCrossing(branch.IfFalse, branchBlock, stop: branch.IfTrue))
      return trueRegion;
    if (falseRegion is not null && !HasCycle(falseRegion) && CanReachWithoutCrossing(branch.IfTrue, branchBlock, stop: branch.IfFalse))
      return falseRegion;

    // LLVM's static branch-probability analysis predicts equality with zero/null as the unlikely
    // outcome (and inequality as the likely one). Use the same public behavioral rule, independently
    // expressed for PB's IR, rather than guessing coldness from source-region size.
    var coldSuccessor = EqualityColdSuccessor(branch);
    if (ReferenceEquals(coldSuccessor, branch.IfTrue))
      return trueRegion;
    if (ReferenceEquals(coldSuccessor, branch.IfFalse))
      return falseRegion;

    return null;
  }

  internal static IrBasicBlock? EqualityColdSuccessor(IrCondBr branch) {
    if (branch.Condition is not IrCmp { Pred: IrCmpPred.Eq or IrCmpPred.Ne } cmp)
      return null;

    var lhsIsZero = IsZeroLike(cmp.Lhs);
    var rhsIsZero = IsZeroLike(cmp.Rhs);
    if (lhsIsZero == rhsIsZero)
      return null; // neither operand, or both operands, are the zero/null sentinel

    return cmp.Pred == IrCmpPred.Eq ? branch.IfTrue : branch.IfFalse;
  }

  private static bool IsZeroLike(IrValue value)
    => value is IrConstantInt { Value: 0 } or IrNullPtr;

  private static Region? TryCollectRegion(IrFunction function, IrBasicBlock branchBlock,
      IrBasicBlock start, IrBasicBlock otherStart, HashSet<IrBasicBlock> addressTaken) {
    if (ReferenceEquals(start, function.Entry) || addressTaken.Contains(start))
      return null;

    if (SidesMeet(start, otherStart, branchBlock))
      return null; // the two sides rejoin; that would require live-outs

    var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var blocks = new List<IrBasicBlock>();
    var pending = new Queue<IrBasicBlock>();
    pending.Enqueue(start);

    while (pending.Count > 0) {
      var block = pending.Dequeue();
      if (!seen.Add(block))
        continue;
      if (ReferenceEquals(block, branchBlock)
          || !ReferenceEquals(block.Parent, function) || addressTaken.Contains(block))
        return null;
      if (block.Terminator is null || block.Terminator is IrIndirectBr)
        return null;

      blocks.Add(block);
      foreach (var successor in block.Successors)
        pending.Enqueue(successor);
    }

    var terminalBlocks = blocks.Where(block => !block.Successors.Any()).ToList();
    if (terminalBlocks.Count == 0 || terminalBlocks.Any(block => block.Terminator is not (IrRet or IrUnreachable)))
      return null; // a closed infinite region, or a malformed/non-terminal leaf, is not a cold exit

    var region = seen;
    var startPredecessors = start.Predecessors.ToList();
    if (startPredecessors.Count != 1 || !ReferenceEquals(startPredecessors[0], branchBlock) || start.Phis.Any())
      return null; // helper entry blocks cannot carry caller-edge phis or an internal backedge

    foreach (var block in blocks) {
      if (!ReferenceEquals(block, start) && block.Predecessors.Any(predecessor => !region.Contains(predecessor)))
        return null; // every non-entry block must be owned entirely by the region

      foreach (var phi in block.Phis)
        if (phi.IncomingBlocks.Any(predecessor => !region.Contains(predecessor)))
          return null;

      foreach (var instruction in block.Instructions) {
        // A value defined in the extracted function cannot continue to feed the caller.
        if (instruction.Users.Any(user => user.Parent is null || !region.Contains(user.Parent)))
          return null;

        // Block addresses are function-local. Internal ones are remapped by IrCloner; an address of a
        // caller block cannot be carried into the outlined helper.
        if (instruction.Operands.OfType<IrBlockAddress>().Any(address => !region.Contains(address.Block)))
          return null;
      }
    }

    return new Region(blocks, blocks.Sum(block => block.Instructions.Count),
      terminalBlocks.All(block => block.Terminator is IrUnreachable));
  }

  /// <summary>
  /// Whether a region grown from <paramref name="start"/> can be refused before it is collected: it
  /// shares a block with what <paramref name="other"/> reaches short of the <paramref name="barrier"/>,
  /// or it runs back into the barrier itself. Either way the region walk would have failed.
  ///
  /// <para>
  /// The two closures grow in lockstep, so two sides that rejoin at once - every IF without an ELSE -
  /// meet after a step or two. Collecting the other side's whole closure first made each branch cost
  /// the rest of the function, which a long chain of IFs turned quadratic.
  /// </para>
  /// </summary>
  private static bool SidesMeet(IrBasicBlock start, IrBasicBlock other, IrBasicBlock barrier) {
    var ours = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var theirs = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var ourPending = new Stack<IrBasicBlock>([start]);
    var theirPending = new Stack<IrBasicBlock>([other]);
    while (ourPending.Count > 0 || theirPending.Count > 0) {
      if (ourPending.TryPop(out var block) && ours.Add(block)) {
        if (ReferenceEquals(block, barrier) || theirs.Contains(block))
          return true;
        foreach (var successor in block.Successors)
          ourPending.Push(successor);
      }
      if (theirPending.TryPop(out block) && theirs.Add(block)) {
        if (ours.Contains(block))
          return true;
        if (!ReferenceEquals(block, barrier))
          foreach (var successor in block.Successors)
            theirPending.Push(successor);
      }
    }
    return false;
  }

  private static bool CanReachWithoutCrossing(IrBasicBlock start, IrBasicBlock target, IrBasicBlock stop) {
    var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<IrBasicBlock>();
    pending.Push(start);
    while (pending.Count > 0) {
      var block = pending.Pop();
      if (ReferenceEquals(block, target))
        return true;
      if (!seen.Add(block) || ReferenceEquals(block, stop))
        continue;
      foreach (var successor in block.Successors)
        pending.Push(successor);
    }
    return false;
  }

  private static List<IrValue>? CollectLiveIns(IrFunction function, IReadOnlyList<IrBasicBlock> blocks) {
    var region = blocks.ToHashSet(ReferenceEqualityComparer.Instance);
    var seen = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    var result = new List<IrValue>();

    foreach (var block in blocks)
      foreach (var instruction in block.Instructions)
        foreach (var operand in instruction.Operands)
          switch (operand) {
            case IrBlockAddress address when region.Contains(address.Block):
              break;

            case IrBlockAddress:
              return null;

            case IrArgument argument when ReferenceEquals(argument.Parent, function):
              Add(argument);
              break;

            case IrArgument:
              return null;

            case IrInstruction value when value.Parent is { } definingBlock && region.Contains(definingBlock):
              break;

            case IrInstruction value when value.Parent?.Parent is { } parent && ReferenceEquals(parent, function):
              Add(value);
              break;

            case IrInstruction:
              return null;
          }

    return result;

    void Add(IrValue value) {
      if (seen.Add(value))
        result.Add(value);
    }
  }

  private static void Outline(IrModule module, IrFunction function, IReadOnlyList<IrBasicBlock> region,
      IReadOnlyList<IrValue> liveIns, int id) {
    var name = UniqueHelperName(module, function.Name, id);
    var parameters = liveIns.Select((value, index) => new IrArgument(value.Type, index, $"live{index}")).ToList();
    var helper = module.AddFunction(new IrFunction(name, function.ReturnType, parameters) { NoInline = true });

    var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < liveIns.Count; ++i)
      seed[liveIns[i]] = parameters[i];
    IrCloner.Clone(helper, region, seed, string.Empty);

    var entry = region[0];
    foreach (var block in region.Skip(1).ToList())
      function.RemoveBlock(block);
    foreach (var instruction in entry.Instructions.ToList())
      instruction.EraseFromParent();

    var call = entry.Append(new IrCall(function.ReturnType, helper, liveIns));
    entry.Append(function.ReturnType.IsVoid ? new IrRet() : new IrRet(call));
  }

  private static string UniqueHelperName(IrModule module, string functionName, int id) {
    var suffix = id;
    string candidate;
    do
      candidate = $"{functionName}{GeneratedHelperMarker}{suffix++}";
    while (module.FindFunction(candidate) is not null);
    return candidate;
  }

  /// <summary>Whether control can go round inside the region - a loop the region contains.</summary>
  private static bool HasCycle(Region region) {
    var inRegion = region.Blocks.ToHashSet(ReferenceEqualityComparer.Instance);
    var state = new Dictionary<IrBasicBlock, bool>(ReferenceEqualityComparer.Instance);   // false: on the path, true: done
    bool Visit(IrBasicBlock block) {
      if (state.TryGetValue(block, out var done))
        return !done;
      state[block] = false;
      foreach (var successor in block.Successors)
        if (inRegion.Contains(successor) && Visit(successor))
          return true;
      state[block] = true;
      return false;
    }
    return region.Blocks.Any(Visit);
  }

  private sealed record Region(IReadOnlyList<IrBasicBlock> Blocks, int InstructionCount, bool EndsInUnreachable);
}
