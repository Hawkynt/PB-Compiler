using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0126: unroll the outer counted loop by two and fuse its inner bodies.</summary>
public static class LoopUnrollAndJam {

  private const int _MAX_BODY_INSTRUCTIONS = 24;

  /// <summary>Jams profitable, dependence-free rectangular nests; returns the number changed.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var changed = 0;
    var addressTaken = fn.AddressTakenBlocks();
    foreach (var header in fn.Blocks.ToList())
      if (header.Parent is not null && LoopInterchange.TryMatch(fn, header) is { } nest
          && CanJam(nest, addressTaken) && LoopInterchange.IsLegal(nest) && HasNoCrossAccessAlias(nest)) {
        Apply(fn, nest);
        ++changed;
      }
    return changed;
  }

  /// <summary>
  /// Interchange legality only rejects reversed dependences. Jamming also shares an outer-invariant
  /// load between lanes, so a write may not alias any other access of the nest at all.
  /// </summary>
  private static bool HasNoCrossAccessAlias(LoopInterchange.Nest nest) {
    var accesses = nest.Accesses;
    for (var i = 0; i < accesses.Count; ++i)
      for (var j = i + 1; j < accesses.Count; ++j) {
        var first = accesses[i];
        var second = accesses[j];
        if ((first.Writes || second.Writes)
            && IrAliasAnalysis.Alias(first.Pointer, first.AccessType, second.Pointer, second.AccessType)
              != IrAliasResult.NoAlias)
          return false;
      }
    return true;
  }

  private static bool CanJam(LoopInterchange.Nest nest, HashSet<IrBasicBlock> addressTaken) {
    var outer = nest.Outer;
    var inner = nest.Inner;
    if (outer.Trips < 2 || inner.Trips < 2
        || outer.Header.IsSourceEmptyLoopHeader || inner.Header.IsSourceEmptyLoopHeader
        || inner.Header.Phis.Count() != 1
        || outer.Region.Overlaps(addressTaken)
        || outer.Region.Any(b => b != outer.Header && b.Predecessors.Any(p => !outer.Region.Contains(p)))
        || outer.Test.Users.Any(u => u != nest.OuterBranch)
        || inner.Test.Users.Any(u => u != nest.InnerBranch)
        || nest.OuterNext.Users.Any(u => u != outer.Counter)
        || nest.InnerNext.Users.Any(u => u != inner.Counter)
        || !ValueRange.OfType(outer.Counter.Type).Contains(2 * nest.OuterCounter.Step))
      return false;

    var body = Body(nest);
    if (body.Count > _MAX_BODY_INSTRUCTIONS || !body.Any(i => i is IrStore))
      return false;

    // Integer/pointer operations only: don't change floating exceptions or conversion order.
    if (body.Any(i => !IsIntegerOrPointer(i.Type) || i.Operands.Any(v => !IsIntegerOrPointer(v.Type))))
      return false;
    if (body.Any(i => i.Users.Any(u => u.Parent != nest.InnerBranch.IfTrue)))
      return false;

    // Track outer-independent values in execution order; the clone can share precisely these.
    var independent = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    var hasReusableLoad = false;
    foreach (var instruction in body) {
      foreach (var operand in instruction.Operands)
        if (operand is IrInstruction def && def.Parent is { } parent && outer.Region.Contains(parent)
            && def != outer.Counter && def != inner.Counter && !body.Contains(def))
          return false;
      if (instruction is not IrStore && instruction.Operands.All(v =>
          v != outer.Counter && (v is not IrInstruction def || !body.Contains(def) || independent.Contains(v)))) {
        independent.Add(instruction);
        hasReusableLoad |= instruction is IrLoad;
      }
    }
    return hasReusableLoad;
  }

  private static bool IsIntegerOrPointer(IrType type) => type.IsInteger || type.IsPointer || type.IsVoid;

  private static List<IrInstruction> Body(LoopInterchange.Nest nest)
    => nest.InnerBranch.IfTrue.Instructions.Where(i => !i.IsTerminator && i != nest.InnerNext).ToList();

  private static void Apply(IrFunction fn, LoopInterchange.Nest nest) {
    var outer = nest.Outer;
    var inner = nest.Inner;
    var step = nest.OuterCounter.Step;
    var pairEnd = nest.OuterCounter.Final;
    if (outer.Trips % 2 != 0) {
      pairEnd = new IrConstantInt(outer.Counter.Type, pairEnd.Value - step);
      AddRemainder(fn, nest, pairEnd);
    }

    // The pair loop ends exactly at the first unpaired value (or the original final value).
    var pairTest = outer.Header.InsertBefore(new IrCmp(IrCmpPred.Ne, outer.Counter, pairEnd) {
      IsSourceCondition = outer.Test.IsSourceCondition,
    }, nest.OuterBranch);
    nest.OuterBranch.SetOperand(0, pairTest);
    outer.Test.EraseFromParent();
    nest.OuterNext.SetOperand(1, new IrConstantInt(outer.Counter.Type, 2 * step));

    foreach (var user in outer.Counter.Users.ToArray())
      if (user.Parent is { } parent && !outer.Region.Contains(parent))
        user.ReplaceOperand(outer.Counter, nest.OuterCounter.Final);

    foreach (var carrier in nest.InnerExitCarriers) {
      carrier.ReplaceAllUsesWith(nest.InnerCounter.Final);
      carrier.EraseFromParent();
    }

    var second = inner.Preheader.InsertBefore(
      new IrBinary(IrBinaryOp.Add, outer.Counter, nest.OuterCounter.StepConstant), inner.Preheader.Terminator!);
    JamBody(fn, nest, second);
  }

  private static void AddRemainder(IrFunction fn, LoopInterchange.Nest nest, IrConstantInt last) {
    var outer = nest.Outer;
    var inner = nest.Inner;
    var blocks = fn.Blocks.Where(b => b == inner.Preheader || inner.Region.Contains(b)).ToList();
    var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance) { [outer.Counter] = last };
    var copies = IrCloner.Clone(fn, blocks, seed, UniquePrefix(fn, "jam.remainder"));
    nest.OuterBranch.IfFalse = copies[inner.Preheader];
    var tailBranch = (IrCondBr)copies[inner.Header].Terminator!;
    tailBranch.IfFalse = outer.Exit;
    foreach (var phi in outer.Exit.Phis)
      phi.RenameIncomingBlock(outer.Header, copies[inner.Header]);
  }

  private static void JamBody(IrFunction fn, LoopInterchange.Nest nest, IrValue second) {
    var block = nest.InnerBranch.IfTrue;
    var body = Body(nest);
    var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance) {
      [nest.Outer.Counter] = second,
    };
    var copies = IrCloner.Clone(fn, [block], seed, UniquePrefix(fn, "jam.lane"), out var values);
    var copyBlock = copies[block];

    // The legality proof has ruled out intervening stores to a shared load's address.
    // Reuse unchanged expressions as well as loads, in original dependency order.
    foreach (var instruction in body) {
      var clone = (IrInstruction)values[instruction];
      if (!instruction.Type.IsVoid && instruction.Operands.SequenceEqual(clone.Operands,
          ReferenceEqualityComparer.Instance)) {
        clone.ReplaceAllUsesWith(instruction);
        clone.EraseFromParent();
      } else {
        copyBlock.Remove(clone);
        block.InsertBefore(clone, block.Terminator!);
      }
    }
    fn.RemoveBlock(copyBlock);
  }

  private static string UniquePrefix(IrFunction fn, string stem) {
    for (var i = 0; ; ++i) {
      var prefix = $"{stem}.{i}.";
      if (fn.Blocks.All(b => !b.Label.StartsWith(prefix, StringComparison.Ordinal)))
        return prefix;
    }
  }
}
