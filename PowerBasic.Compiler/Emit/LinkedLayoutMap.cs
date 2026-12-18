namespace PowerBasic.Compiler.Emit;

/// <summary>Projects existing PBU2 control records into final linked coordinates.</summary>
internal static class LinkedLayoutMap {

  internal static IEnumerable<LinkedFragment> DescribeFragments(PbuFile unit, uint codeBase) {
    var byOffset = unit.Fragments.ToLookup(fragment => fragment.Offset);
    var fixups = unit.RelativeFixups.OrderBy(fixup => fixup.InstructionOffset).ToArray();
    foreach (var fragment in unit.Fragments) {
      var end = checked(fragment.Offset + fragment.Length);
      var next = byOffset[end].FirstOrDefault(candidate => candidate.Function == fragment.Function
        && fragment.Successors.Contains(candidate.BlockId));
      var first = LowerBound(fixups, checked(fragment.Offset + fragment.BodyLength));
      var last = LowerBound(fixups, end);
      var tail = first <= last ? fixups[first..last] : [];
      var (known, fallthrough) = DescribeTerminator(fragment, next, tail);
      yield return new(unit.Name, fragment.Function, fragment.BlockId,
        checked(codeBase + fragment.Offset), fragment.Length, fragment.Successors) {
        HasTerminatorMetadata = known,
        FallthroughBlockId = fallthrough,
      };
    }
  }

  private static int LowerBound(PbuRelativeFixup[] fixups, uint offset) {
    var low = 0;
    var high = fixups.Length;
    while (low < high) {
      var middle = low + (high - low) / 2;
      if (fixups[middle].InstructionOffset < offset)
        low = middle + 1;
      else
        high = middle;
    }
    return low;
  }

  private static (bool Known, int? Fallthrough) DescribeTerminator(PbuFragment fragment, PbuFragment? next,
      PbuRelativeFixup[] tail) {
    switch (fragment.Control) {
      case PbuFragmentControlKind.Unconditional:
        if (fragment.BodyLength == fragment.Length && next != null && next.BlockId == fragment.PrimaryTargetBlockId)
          return (true, next.BlockId);
        return (tail is [{ Kind: PbuRelativeFixupKind.Jump }], null);
      case PbuFragmentControlKind.Conditional:
        if (tail is [{ Kind: PbuRelativeFixupKind.Conditional } conditional]
            && next != null && conditional.TargetOffset != next.Offset)
          return (true, next.BlockId);
        return (tail is [{ Kind: PbuRelativeFixupKind.Conditional }, { Kind: PbuRelativeFixupKind.Jump }], null);
      default:
        return (fragment.Successors.Count == 0, null);
    }
  }

  internal static IEnumerable<PbuRelativeFixup> DescribeFixups(PbuFile unit, uint codeBase)
    => unit.RelativeFixups.Select(fixup => fixup with {
      InstructionOffset = checked(codeBase + fixup.InstructionOffset),
      TargetOffset = checked(codeBase + fixup.TargetOffset),
    });
}
