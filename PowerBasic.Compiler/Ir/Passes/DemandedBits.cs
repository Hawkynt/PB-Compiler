using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Eliminates work that only affects bits discarded by a later truncation. This is deliberately a
/// target-neutral SSA transform: it describes which result bits are observable, not how any target
/// spells the operation. The selector therefore receives a smaller graph and remains free to choose
/// the best instruction sequence for its own CPU and cost model.
/// </summary>
public static class DemandedBits {

  /// <summary>Runs demanded-bit simplification over one function; returns the number of rewrites.</summary>
  public static int Run(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    return IrFunctionPassPipeline.RunStandalone(function, "demandedbits", Run);
  }

  /// <summary>Runs demanded-bit simplification using the shared known-bit query domain.</summary>
  public static IrPassResult Run(IrFunction function, IrAnalysisManager analyses)
    => Run(function, analyses, 8, null);

  internal static IrPassResult Run(IrFunction function, IrAnalysisManager analyses,
      int minimumBits, IIrArithmeticCostModel? costModel) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(function, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));

    if (function.IsDeclaration || function.HasInlineAsm || function.HasErrorHandler)
      return IrPassResult.Unchanged;

    var knownBits = analyses.Get(IrAnalyses.KnownBits);
    var changes = 0;
    foreach (var cast in function.AllInstructions.OfType<IrCast>().ToList()) {
      if (cast.Parent is null || cast.Op != IrCastOp.Trunc || !cast.Type.IsInteger)
        continue;

      if (TryCollapseExtensionRoundTrip(cast)) {
        ++changes;
        continue;
      }

      if (TryDropDiscardedBitOperation(cast, knownBits))
        ++changes;
    }

    var demand = new IrDemandedWidths(function);
    // Plan identities before mutating any value on which a known-bit proof could depend.
    var identities = new List<(IrBinary Binary, IrValue Replacement)>();
    foreach (var binary in function.AllInstructions.OfType<IrBinary>()) {
      var width = demand.For(binary);
      if (width <= 0 || width >= binary.Type.Bits || binary.Type.Bits > 64)
        continue;
      if (TryNeutralOperand(binary, binary.Lhs, binary.Rhs, LowMask(width), knownBits, out var replacement)
          || TryNeutralOperand(binary, binary.Rhs, binary.Lhs, LowMask(width), knownBits, out replacement))
        identities.Add((binary, replacement));
    }

    foreach (var (binary, replacement) in identities) {
      // Keep the definition until DCE; another planned replacement may still refer to it.
      binary.ReplaceAllUsesWith(replacement);
      ++changes;
    }
    if (identities.Count != 0)
      demand = new IrDemandedWidths(function);

    foreach (var instruction in function.AllInstructions.ToList()) {
      var width = demand.For(instruction);
      if (width <= 0 || instruction.Parent is null)
        continue;
      if (TryNarrow(instruction, width, minimumBits, costModel))
        ++changes;
    }

    // Bridges from loop backedges and definitions visited out of dominance order
    // are now visible. Remove the exact truncation/extension round trips.
    foreach (var cast in function.AllInstructions.OfType<IrCast>().ToList())
      if (cast.Parent is not null && cast.Op == IrCastOp.Trunc && TryCollapseExtensionRoundTrip(cast))
        ++changes;

    return changes == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(changes, IrAnalysisSets.Cfg);
  }

  /// <summary>
  /// <c>trunc (zext/sext x) to sizeof(x)</c> is exactly <c>x</c>. Signedness is interpretation rather
  /// than storage in this IR, so <see cref="IrType.SameStorage"/> is the right equality relation.
  /// </summary>
  private static bool TryCollapseExtensionRoundTrip(IrCast trunc) {
    if (trunc.Value is not IrCast { Op: IrCastOp.ZExt or IrCastOp.SExt } extension
        || !extension.Value.Type.SameStorage(trunc.Type))
      return false;

    trunc.ReplaceAllUsesWith(extension.Value);
    trunc.EraseFromParent();
    return true;
  }

  /// <summary>
  /// A truncation to N bits only observes the low N bits. AND with an operand proven one there, or
  /// OR/XOR with an operand proven zero there, cannot affect the truncated value. The neutral operand
  /// may itself be a non-constant SSA expression; <see cref="IrKnownBitsAnalysis"/> supplies the proof.
  /// </summary>
  private static bool TryDropDiscardedBitOperation(IrCast trunc, IrKnownBitsAnalysis knownBits) {
    if (trunc.Value is not IrBinary binary || !binary.Type.IsInteger || binary.Type.Bits <= trunc.Type.Bits)
      return false;
    if (binary.Op is not (IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor))
      return false;

    var demanded = LowMask(trunc.Type.Bits);
    if (!TryNeutralOperand(binary, binary.Lhs, binary.Rhs, demanded, knownBits, out var replacement)
        && !TryNeutralOperand(binary, binary.Rhs, binary.Lhs, demanded, knownBits, out replacement))
      return false;

    trunc.SetOperand(0, replacement);
    return true;
  }

  private static bool TryNeutralOperand(
      IrBinary binary,
      IrValue candidate,
      IrValue other,
      ulong demanded,
      IrKnownBitsAnalysis knownBits,
      out IrValue replacement) {
    var bits = knownBits.For(candidate);
    var neutral = binary.Op switch {
      IrBinaryOp.And => bits.AreOne(demanded),
      IrBinaryOp.Or or IrBinaryOp.Xor => bits.AreZero(demanded),
      _ => false,
    };
    replacement = other;
    return neutral;
  }

  private static bool TryNarrow(IrInstruction instruction, int demand, int minimumBits,
      IIrArithmeticCostModel? costModel) {
    if (!IrDemandedWidths.IsTransparent(instruction)
        || instruction is not (IrBinary or IrPhi or IrSelect)
        || instruction.Type.Bits is not (16 or 32 or 64))
      return false;

    var required = demand;
    if (instruction is IrBinary binary && IrDemandedWidths.ShiftCount(binary) is { } count)
      required = binary.Op == IrBinaryOp.Shl ? Math.Max(demand, count + 1) : demand + count;

    var bits = Math.Max(required, minimumBits) switch {
      <= 8 => 8,
      <= 16 => 16,
      <= 32 => 32,
      _ => 64,
    };
    if (bits < required || bits >= instruction.Type.Bits
        || costModel is not null && !costModel.PreferDemandedIntegerNarrowing(instruction.Type.Bits, bits))
      return false;

    var type = IrType.Integer(bits, instruction.Type.Signed);
    var block = instruction.Parent!;
    IrValue narrow = instruction switch {
      IrBinary operation => block.InsertBefore(new IrBinary(operation.Op,
        Project(operation.Lhs, type, operation), Project(operation.Rhs, type, operation)), operation),
      IrPhi phi => NarrowPhi(phi, type),
      IrSelect select => block.InsertBefore(new IrSelect(select.Condition,
        Project(select.IfTrue, type, select), Project(select.IfFalse, type, select)), select),
      _ => throw new InvalidOperationException("Unsupported demanded-width producer"),
    };

    // Preserve the original storage contract for users that have not yet been rewritten.
    // The high bits of this bridge are deliberately unspecified by the demand proof.
    var anchor = instruction is IrPhi ? block.Instructions.First(i => i is not IrPhi) : instruction;
    var bridge = block.InsertBefore(new IrCast(IrCastOp.ZExt, narrow, instruction.Type), anchor);
    instruction.ReplaceAllUsesWith(bridge);
    instruction.EraseFromParent();
    return true;
  }

  private static IrPhi NarrowPhi(IrPhi phi, IrType type) {
    var narrow = phi.Parent!.AppendPhi(new IrPhi(type) { Name = phi.Name });
    for (var i = 0; i < phi.IncomingBlocks.Count; ++i) {
      var predecessor = phi.IncomingBlocks[i];
      narrow.AddIncoming(Project(phi.GetOperand(i), type, predecessor.Terminator!), predecessor);
    }
    return narrow;
  }

  private static IrValue Project(IrValue value, IrType type, IrInstruction anchor) {
    if (value.Type.SameStorage(type))
      return value;
    if (value is IrConstantInt constant)
      return new IrConstantInt(type, IrConstFold.Wrap(constant.Value, type));

    // Do not materialize a truncation of a bridge if its original operand already fits.
    if (value is IrCast { Op: IrCastOp.ZExt or IrCastOp.SExt } extension) {
      var source = extension.Value;
      if (source.Type.SameStorage(type))
        return source;
      if (source.Type.Bits < type.Bits)
        return anchor.Parent!.InsertBefore(new IrCast(extension.Op, source, type), anchor);
      value = source;
    }

    return anchor.Parent!.InsertBefore(new IrCast(IrCastOp.Trunc, value, type), anchor);
  }

  private static ulong LowMask(int bits) => bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1;
}
