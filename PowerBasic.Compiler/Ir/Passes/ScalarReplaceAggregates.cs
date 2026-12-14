using static PowerBasic.Compiler.Ir.Analysis.AggregateRegionAnalysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Scalar-replaces non-escaping byte-backed aggregates whose observed accesses name independent,
/// statically known regions.
///
/// <para>
/// UDT lowering deliberately starts from a representation that is always correct: one packed
/// <c>alloca i8, N</c> plus typed loads/stores at byte offsets. That representation also hides field
/// independence from <see cref="Mem2Reg"/>, because a GEP makes the backing allocation escape that
/// pass's direct-load/store model. This pass proves the missing fact and replaces each independent
/// byte region with a typed scalar slot. The following mem2reg sweep can then erase those slots into
/// SSA values entirely.
/// </para>
///
/// <para>
/// <see cref="AggregateBlockScalarization"/> runs first to decompose exact whole-record copies and
/// equality tests whose surrounding typed accesses prove a complete byte layout. Anything it cannot
/// prove remains a whole-object user and therefore keeps the aggregate materialized here.
/// </para>
///
/// <para>
/// Overlap is a hard boundary rather than an optimization opportunity. UNION fields deliberately
/// alias the same bytes, so two distinct accessed regions that intersect keep their shared backing
/// store. Likewise, a dynamic offset, an escaping pointer, a remaining whole-object operation, or an
/// access outside the allocation makes the object ineligible.
/// </para>
/// </summary>
public static class ScalarReplaceAggregates {

  public static int Run(IrFunction fn) {
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var split = AggregateBlockScalarization.Run(fn);
    foreach (var block in fn.Blocks.ToList())
      foreach (var instruction in block.Instructions.ToList())
        if (instruction is IrAlloca { Allocated: var allocated, Count: > 1 } alloca
            && allocated == IrType.I8
            && TryDescribe(alloca, null, out var accesses, out var addresses)
            && accesses.Count > 0
            && Split(alloca, accesses, addresses))
          ++split;
    return split;
  }

  private static bool Split(IrAlloca alloca, List<Access> accesses, List<IrInstruction> addresses) {
    var parent = alloca.Parent;
    if (parent is null)
      return false;

    var at = -1;
    for (var i = 0; i < parent.Instructions.Count; ++i)
      if (ReferenceEquals(parent.Instructions[i], alloca)) {
        at = i;
        break;
      }
    if (at < 0)
      return false;

    var regions = GetRegions(accesses);
    var slots = new Dictionary<Region, IrAlloca>();
    for (var i = 0; i < regions.Count; ++i) {
      var region = regions[i];
      var slot = new IrAlloca(region.Type) {
        Name = $"{alloca.Name ?? "agg"}.@{region.Offset}",
        IsSourceVariable = alloca.IsSourceVariable,
      };
      slots[region] = parent.InsertAt(at + i + 1, slot);
    }

    foreach (var access in accesses)
      access.Instruction.SetOperand(access.Instruction is IrLoad ? 0 : 1, slots[access.Region]);

    // Discovery visits each parent before its children, so reverse order removes all uses first.
    for (var i = addresses.Count - 1; i >= 0; --i)
      addresses[i].EraseFromParent();

    if (!alloca.HasNoUsers)
      return false;                               // TryDescribe makes this unreachable; fail closed
    alloca.EraseFromParent();
    return true;
  }
}
