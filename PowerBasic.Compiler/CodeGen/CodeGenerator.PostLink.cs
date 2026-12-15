using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  private readonly List<PostLinkFunctionRange> _postLinkFunctionRanges = [];

  private sealed record PostLinkFunctionRange(
    ProcedureSymbol Procedure,
    X86MachineFunction Machine,
    int Start,
    int End);

  /// <summary>Starts a fresh O0360 metadata census for one emitted artifact.</summary>
  private void ResetPostLinkFunctions() => this._postLinkFunctionRanges.Clear();

  /// <summary>
  /// Remembers the exact assembled byte range owned by one routed machine function. Direct-emitter
  /// procedures deliberately do not participate: without machine-block boundaries their bytes are
  /// opaque and O0276 must not pretend otherwise.
  /// </summary>
  private void TrackPostLinkFunction(ProcedureSymbol procedure, X86MachineFunction machine, Label start, Label end) {
    if (!start.IsBound || !end.IsBound)
      throw new InvalidOperationException("post-link function ranges must be recorded after both labels are bound");
    this._postLinkFunctionRanges.Add(new(procedure, machine, start.Position, end.Position));
  }

  /// <summary>
  /// Converts routed machine blocks plus the assembler's surviving internal branch records into the
  /// PBU2 fragment map consumed by the final linker rewriter. Unit emission records exact end labels;
  /// the main executable path historically did not, so its routed procedures infer the end from the
  /// first assembler label after the final machine block. Routed functions contain no inline asm or
  /// hidden block-local labels, making that boundary an assembler fact rather than byte disassembly.
  /// </summary>
  private void PopulatePostLinkMetadata(PbuFile unit, RelocatableImage image, int codeLength) {
    ArgumentNullException.ThrowIfNull(unit);
    ArgumentNullException.ThrowIfNull(image);

    var ranges = new List<PostLinkFunctionRange>(this._postLinkFunctionRanges);
    var tracked = new HashSet<ProcedureSymbol>(
      this._postLinkFunctionRanges.Select(range => range.Procedure),
      ReferenceEqualityComparer.Instance);

    // MAIN does not wrap each routed function with a synthetic end label. Recover that one missing
    // boundary from the complete bound-label map: hosted target machine emission binds exactly one label per block,
    // and the first later label is therefore the next procedure/thunk/data region. The final block's
    // epilogue lies before it and remains part of the block as required.
    foreach (var (procedure, backend) in this.BackendProcs()) {
      if (tracked.Contains(procedure)
          || !this._procLabels.TryGetValue(procedure, out var procedureLabel)
          || !procedureLabel.IsBound
          || backend.Machine.Function.Blocks.Count == 0)
        continue;
      if (this.TryInferPostLinkRange(image, procedure, backend.Machine.Function, procedureLabel.Position, codeLength) is { } inferred)
        ranges.Add(inferred);
    }

    if (ranges.Count == 0)
      return;

    foreach (var relative in image.RelativeFixups) {
      if ((uint)relative.InstructionOffset >= (uint)codeLength || relative.TargetOffset < 0
          || relative.TargetOffset >= codeLength)
        continue;
      unit.RelativeFixups.Add(new(
        (uint)relative.InstructionOffset,
        checked((byte)relative.EncodedLength),
        relative.Kind switch {
          AsmRelativeFixupKind.Call => PbuRelativeFixupKind.Call,
          AsmRelativeFixupKind.Jump => PbuRelativeFixupKind.Jump,
          _ => PbuRelativeFixupKind.Conditional,
        },
        relative.Condition,
        (uint)relative.TargetOffset));
    }

    foreach (var range in ranges.OrderBy(range => range.Start))
      this.TryAppendFragments(unit, image, range, codeLength);
  }

  private PostLinkFunctionRange? TryInferPostLinkRange(RelocatableImage image,
      ProcedureSymbol procedure, X86MachineFunction machine, int functionStart, int codeLength) {
    if (functionStart < 0 || functionStart >= codeLength)
      return null;

    var previous = functionStart;
    var lastBlockStart = -1;
    foreach (var block in machine.Blocks) {
      var matches = image.AllBoundLabels
        .Where(bound => bound.Name == block.Label && bound.Offset >= previous && bound.Offset < codeLength)
        .OrderBy(bound => bound.Offset)
        .Take(2)
        .ToArray();
      if (matches.Length == 0)
        return null;
      // Two equally named labels after the current cursor are possible across different procedures.
      // The first is the current machine block because hosted target machine emission binds blocks in list order; the
      // monotonic cursor prevents a later function's same-spelled "entry" from being chosen early.
      var match = matches[0];
      lastBlockStart = match.Offset;
      previous = match.Offset;
    }
    if (lastBlockStart < functionStart)
      return null;

    var functionEnd = image.AllBoundLabels
      .Where(bound => bound.Offset > lastBlockStart && bound.Offset <= codeLength)
      .Select(bound => bound.Offset)
      .DefaultIfEmpty(codeLength)
      .Min();
    return functionEnd > functionStart
      ? new(procedure, machine, functionStart, functionEnd)
      : null;
  }

  private void TryAppendFragments(PbuFile unit, RelocatableImage image,
      PostLinkFunctionRange range, int codeLength) {
    var functionStart = range.Start;
    var functionEnd = range.End;
    if (functionStart < 0 || functionEnd <= functionStart || functionEnd > codeLength)
      return;
    if (range.Machine.Blocks.Count == 0)
      return;

    var starts = new int[range.Machine.Blocks.Count];
    for (var index = 0; index < range.Machine.Blocks.Count; ++index) {
      var label = range.Machine.Blocks[index].Label;
      var matches = image.AllBoundLabels
        .Where(bound => bound.Name == label && bound.Offset >= functionStart && bound.Offset < functionEnd)
        .Select(bound => bound.Offset)
        .Distinct()
        .Take(2)
        .ToArray();
      if (matches.Length != 1)
        return;
      starts[index] = matches[0];
    }

    // The prologue belongs to the entry fragment, so its physical range starts at the procedure's
    // exported entry rather than at the machine block label a few instructions later.
    var physicalStarts = starts.ToArray();
    physicalStarts[0] = functionStart;
    if (!physicalStarts.SequenceEqual(physicalStarts.Order()))
      return; // selection/emission stopped being a simple block-order walk: refuse rather than guess

    var blockByLabel = range.Machine.Blocks
      .Select((block, index) => (block.Label, Index: index))
      .ToDictionary(item => item.Label, item => item.Index, StringComparer.Ordinal);
    var blockByTargetOffset = starts
      .Select((offset, index) => (offset, index))
      .ToDictionary(item => item.offset, item => item.index);

    var staged = new List<PbuFragment>(range.Machine.Blocks.Count);
    for (var index = 0; index < range.Machine.Blocks.Count; ++index) {
      var block = range.Machine.Blocks[index];
      var start = physicalStarts[index];
      var end = index + 1 < physicalStarts.Length ? physicalStarts[index + 1] : functionEnd;
      if (end <= start)
        return;

      var successors = new List<int>();
      foreach (var successor in block.Successors) {
        if (!blockByLabel.TryGetValue(successor, out var successorIndex))
          return;
        if (!successors.Contains(successorIndex))
          successors.Add(successorIndex);
      }

      var control = PbuFragmentControlKind.Preserve;
      var primary = -1;
      var secondary = -1;
      var condition = (byte)0;
      var bodyLength = end - start;

      if (block.Instructions.Any(instruction => instruction.Opcode == MOpcode.JmpIndexed)) {
        // The indirect jump owns inline data, even when several entries share one or two arms.
        // Preserve the entire fragment; the linker remaps its table-base and entry fixups.
        control = PbuFragmentControlKind.Preserve;
      } else if (successors.Count == 1) {
        control = PbuFragmentControlKind.Unconditional;
        primary = successors[0];
        var targetOffset = starts[primary];
        var terminal = image.RelativeFixups
          .Where(fixup => fixup.Kind == AsmRelativeFixupKind.Jump
            && fixup.TargetOffset == targetOffset
            && fixup.InstructionOffset >= start
            && fixup.InstructionOffset + fixup.EncodedLength == end)
          .OrderByDescending(fixup => fixup.InstructionOffset)
          .FirstOrDefault();
        if (terminal.EncodedLength > 0)
          bodyLength = terminal.InstructionOffset - start;
      } else if (successors.Count == 2) {
        var successorSet = successors.Select(successor => starts[successor]).ToHashSet();
        var tail = image.RelativeFixups
          .Where(fixup => fixup.InstructionOffset >= start && fixup.InstructionOffset < end
            && successorSet.Contains(fixup.TargetOffset)
            && fixup.Kind is AsmRelativeFixupKind.Conditional or AsmRelativeFixupKind.Jump)
          .OrderBy(fixup => fixup.InstructionOffset)
          .ToArray();
        if (tail.Length == 0 || tail[^1].InstructionOffset + tail[^1].EncodedLength != end)
          return;

        var firstTail = tail.Length - 1;
        while (firstTail > 0
            && tail[firstTail - 1].InstructionOffset + tail[firstTail - 1].EncodedLength
              == tail[firstTail].InstructionOffset)
          --firstTail;
        var controlTail = tail[firstTail..];
        var conditional = controlTail.LastOrDefault(fixup => fixup.Kind == AsmRelativeFixupKind.Conditional);
        if (conditional.EncodedLength == 0 || !blockByTargetOffset.TryGetValue(conditional.TargetOffset, out primary))
          return;
        secondary = successors.Single(successor => successor != primary);
        condition = conditional.Condition;
        control = PbuFragmentControlKind.Conditional;
        bodyLength = controlTail[0].InstructionOffset - start;
      } else if (successors.Count > 2) {
        // Other multi-target transfers likewise keep their terminal bytes.
        control = PbuFragmentControlKind.Preserve;
      }

      if (bodyLength < 0 || bodyLength > end - start)
        return;
      staged.Add(new(
        range.Procedure.Name,
        index,
        (uint)start,
        (uint)(end - start),
        (uint)bodyLength,
        control,
        primary,
        secondary,
        condition,
        successors));
    }

    unit.Fragments.AddRange(staged);
  }
}
