using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0124 — cache blocking of independent rectangular two-level counted nests.</summary>
public static class LoopTiling {

  private sealed record Tile(IrPhi Start, IrValue End);

  /// <summary>Blocks profitable nests for the selected target; returns the number changed.</summary>
  public static int Run(IrFunction fn, TargetCost cost) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(cost);
    if (fn.HasErrorHandler || fn.HasInlineAsm || cost.LoopTileSize(1) == 0)
      return 0;

    var changed = 0;
    var addressTaken = fn.AddressTakenBlocks();
    foreach (var header in fn.Blocks.ToArray()) {
      if (LoopInterchange.TryMatch(fn, header) is not { } nest
          || !IsLegal(nest, addressTaken))
        continue;
      var edge = TileSize(nest, cost);
      if (edge <= 1)
        continue;
      Apply(fn, nest, edge);
      ++changed;
    }
    return changed;
  }

  private static bool IsLegal(LoopInterchange.Nest nest, HashSet<IrBasicBlock> addressTaken) {
    var outer = nest.Outer;
    var inner = nest.Inner;
    // Tiling blocks exactly one rectangular two-level nest; enclosing or deeper levels decline.
    if (nest.Trips.Length != 2 || nest.SwapAxis != 0
        || outer.Preheader.Terminator is not IrBr entry || !ReferenceEquals(entry.Target, outer.Header)
        || inner.Header.Phis.Count() != 1
        || outer.Region.Overlaps(addressTaken)
        || outer.Region.Any(block => block.Predecessors.Any(pred => !outer.Region.Contains(pred)
          && !(ReferenceEquals(block, outer.Header) && ReferenceEquals(pred, outer.Preheader))))
        || outer.Test.Users.Any(user => !ReferenceEquals(user, nest.OuterBranch))
        || inner.Test.Users.Any(user => !ReferenceEquals(user, nest.InnerBranch))
        || nest.OuterNext.Users.Any(user => !ReferenceEquals(user, outer.Counter))
        || nest.InnerNext.Users.Any(user => !ReferenceEquals(user, inner.Counter)))
      return false;

    // Distinct-object disambiguation must hold across iterations, not just for
    // the offsets at one access site. The shared affine proof checks each write
    // against itself, including overlapping byte ranges.
    for (var i = 0; i < nest.Accesses.Count; ++i) {
      var access = nest.Accesses[i];
      if (!access.Address.IsWithinObject || (access.Writes && !LoopInterchange.SelfAccessIsDisjoint(
          access.Address, outer.Trips, inner.Trips)))
        return false;
      for (var j = i + 1; j < nest.Accesses.Count; ++j) {
        var other = nest.Accesses[j];
        if ((access.Writes || other.Writes)
            && IrAliasAnalysis.Alias(access.Address.Root, access.AccessType,
              other.Address.Root, other.AccessType) != IrAliasResult.NoAlias)
          return false;
      }
    }
    return true;
  }

  private static int TileSize(LoopInterchange.Nest nest, TargetCost cost) {
    // When all accesses prefer the same innermost direction, ordinary
    // interchange is cheaper than introducing two more loops.
    var outerPreferred = false;
    var innerPreferred = false;
    long bytes = 0;
    foreach (var access in nest.Accesses) {
      var outer = Math.Abs((decimal)access.Address.Strides[0]);
      var inner = Math.Abs((decimal)access.Address.Strides[1]);
      outerPreferred |= outer < inner;
      innerPreferred |= inner < outer;
      bytes += access.Address.Bytes;
    }
    if (!outerPreferred || !innerPreferred || bytes > int.MaxValue)
      return 0;
    var edge = cost.LoopTileSize((int)bytes);
    if (edge < 2 || nest.Outer.Trips <= edge || nest.Inner.Trips <= edge
        || !TileStepFits(nest.OuterCounter, edge) || !TileStepFits(nest.InnerCounter, edge))
      return 0;
    return edge;
  }

  private static bool TileStepFits(LoopInterchange.CounterInfo counter, int edge) {
    var delta = counter.Step * edge;
    var threshold = LoopInterchange.Signed(counter.Final) - delta;
    var range = ValueRange.OfType(counter.Start.Type);
    return range.Contains(delta) && range.Contains(threshold);
  }

  private static void Apply(IrFunction fn, LoopInterchange.Nest nest, int edge) {
    var outer = nest.Outer;
    var inner = nest.Inner;
    var prefix = outer.Header.Label + ".tile." + outer.Header.ProfileId;
    var outerTile = fn.CreateBlock(prefix + ".outer");
    var innerEntry = fn.CreateBlock(prefix + ".inner.pre");
    var innerTile = fn.CreateBlock(prefix + ".inner");
    var pointEntry = fn.CreateBlock(prefix + ".point.pre");
    var innerLatch = fn.CreateBlock(prefix + ".inner.next");
    var outerLatch = fn.CreateBlock(prefix + ".outer.next");

    var tileI = BuildTile(outerTile, outer.Preheader, outerLatch, innerEntry, outer.Exit,
      nest.OuterCounter, edge);
    innerEntry.Append(new IrBr(innerTile));
    var tileJ = BuildTile(innerTile, innerEntry, innerLatch, pointEntry, outerLatch,
      nest.InnerCounter, edge);
    pointEntry.Append(new IrBr(outer.Header));
    innerLatch.Append(new IrBr(innerTile));
    outerLatch.Append(new IrBr(outerTile));

    // The original point loops keep their bodies and steps; only their start,
    // exclusive end and the outer loop's exit edge change.
    ((IrBr)outer.Preheader.Terminator!).Target = outerTile;
    nest.OuterBranch.IfFalse = innerLatch;
    RewritePointLoop(outer, nest.OuterBranch, nest.OuterCounter, tileI, pointEntry);
    RewritePointLoop(inner, nest.InnerBranch, nest.InnerCounter, tileJ, inner.Preheader);

    foreach (var carrier in nest.InnerExitCarriers) {
      carrier.ReplaceAllUsesWith(nest.InnerCounter.Final);
      carrier.EraseFromParent();
    }
    PreserveFinalCounter(outer.Counter, nest.OuterCounter.Final, outer.Region);
    PreserveFinalCounter(inner.Counter, nest.InnerCounter.Final, outer.Region);
    foreach (var phi in outer.Exit.Phis)
      phi.RenameIncomingBlock(outer.Header, outerTile);
  }

  private static Tile BuildTile(IrBasicBlock header, IrBasicBlock entry, IrBasicBlock latch,
      IrBasicBlock body, IrBasicBlock exit, LoopInterchange.CounterInfo counter, int edge) {
    var type = counter.Start.Type;
    var delta = counter.Step * edge;
    var direction = counter.Step > 0 ? IrCmpPred.Slt : IrCmpPred.Sgt;
    var start = header.AppendPhi(new IrPhi(type));
    var test = header.Append(new IrCmp(direction, start, counter.Final));

    // Clamp the START before adding the step, rather than forming an
    // out-of-range start + delta and trying to clamp a wrapped result.
    var threshold = new IrConstantInt(type, LoopInterchange.Signed(counter.Final) - delta);
    var full = header.Append(new IrCmp(direction, start, threshold));
    var clamped = header.Append(new IrSelect(full, start, threshold));
    var end = header.Append(new IrBinary(IrBinaryOp.Add, clamped, new IrConstantInt(type, delta)));
    header.Append(new IrCondBr(test, body, exit));
    start.AddIncoming(counter.Start, entry);
    start.AddIncoming(end, latch);
    return new(start, end);
  }

  private static void RewritePointLoop(CountedLoop loop, IrCondBr branch,
      LoopInterchange.CounterInfo counter, Tile tile, IrBasicBlock entry) {
    loop.Counter.RemoveIncoming(loop.Preheader);
    loop.Counter.AddIncoming(tile.Start, entry);
    var direction = counter.Step > 0 ? IrCmpPred.Slt : IrCmpPred.Sgt;
    var test = loop.Header.InsertBefore(new IrCmp(direction, loop.Counter, tile.End), branch);
    branch.SetOperand(0, test);
    loop.Test.EraseFromParent();
  }

  private static void PreserveFinalCounter(IrPhi counter, IrConstantInt final, HashSet<IrBasicBlock> region) {
    foreach (var user in counter.Users.ToArray())
      if (user.Parent is not { } parent || !region.Contains(parent))
        user.ReplaceOperand(counter, final);
  }
}
