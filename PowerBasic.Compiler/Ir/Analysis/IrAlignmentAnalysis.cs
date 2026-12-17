using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Guaranteed low-bit alignment of pointer values, expressed as a power-of-two byte multiple.
///
/// <para>
/// This is a fact about the IR pointer/integer representation. It is intentionally not target load/store
/// metadata: a backend whose physical address model differs from the integer pointer representation must
/// still apply its own legality rules before turning this fact into an aligned machine access.
/// </para>
/// <para>
/// The domain combines explicit pointer arithmetic with dominating canonical guards of the form
/// <c>(ptrtoint p &amp; (2^k - 1)) == 0</c>. A false/non-zero guard does not manufacture a positive
/// alignment guarantee, but it can still imply another alignment test through
/// <see cref="DecideUnder"/>.
/// </para>
/// </summary>
public sealed class IrAlignmentAnalysis {
  private readonly IrDominators? _dominators;

  private readonly record struct AlignmentTest(IrValue Pointer, ulong Mask, bool IsZero) {
    public ulong Alignment => this.Mask + 1;
  }

  internal IrAlignmentAnalysis(IrDominators? dominators) => this._dominators = dominators;

  /// <summary>
  /// Minimum power-of-two alignment known for <paramref name="value"/> at <paramref name="block"/>.
  /// One means no useful alignment guarantee.
  /// </summary>
  public ulong MinimumAt(IrValue value, IrBasicBlock block) {
    ArgumentNullException.ThrowIfNull(value);
    ArgumentNullException.ThrowIfNull(block);
    if (!value.Type.IsPointer)
      return 1;

    return this.MinimumAt(value, block, new HashSet<IrValue>(ReferenceEqualityComparer.Instance), 32);
  }

  private ulong MinimumAt(IrValue value, IrBasicBlock block, HashSet<IrValue> active, int depth) {
    var alignment = this.StructuralAlignment(value, active, depth);
    return Math.Max(alignment, this.GuardedAlignmentAt(value, block));
  }

  /// <summary>
  /// Machine-access alignment from an explicit dominating low-bit guard, only when the target
  /// guarantees that pointer-to-integer low bits are physical byte-address low bits.
  /// Unlike a structural pointer fact, this contract does not rely on layout-dependent GEPs.
  /// </summary>
  public ulong AccessAlignmentAt(IrInstruction access, bool linearPointerAddresses) {
    ArgumentNullException.ThrowIfNull(access);
    var pointer = access switch {
      IrLoad load => load.Pointer,
      IrStore store => store.Pointer,
      _ => throw new ArgumentException("expected a load or store", nameof(access)),
    };
    if (!linearPointerAddresses || pointer.Type.AddressSpace != 0
        || access.Parent is not { Parent: { } function } block
        || function.HasErrorHandler || function.HasInlineAsm || function.AddressTakenBlocks().Count != 0)
      return 1;
    return this.GuardedAlignmentAt(pointer, block);
  }

  private ulong GuardedAlignmentAt(IrValue value, IrBasicBlock block) {
    var alignment = 1UL;
    if (this._dominators is not { } dom)
      return alignment;

    // The full selecting guard may be a conjunction of range and alignment tests.
    // Access facts carry the additional affine offset proof for this exact pointer.
    foreach (var instruction in value.Users)
      if (instruction is IrLoad load && ReferenceEquals(load.Pointer, value)
          || instruction is IrStore store && ReferenceEquals(store.Pointer, value))
        alignment = Math.Max(alignment, (ulong)LoopVersioningMemoryFacts.AlignmentAt(instruction, block, dom));

    for (var at = dom.ImmediateDominatorOf(block); at is not null; at = dom.ImmediateDominatorOf(at)) {
      if (at.Terminator is IrCondBr branch
          && branch.Condition is IrCmp guard
          && TryAlignmentTest(guard, out var test)
          && ReferenceEquals(test.Pointer, value)) {
        bool? outcome = null;
        if (dom.EdgeDominates(at, branch.IfTrue, block))
          outcome = true;
        else if (dom.EdgeDominates(at, branch.IfFalse, block))
          outcome = false;

        if (outcome is { } selected && test.IsZero == selected)
          alignment = Math.Max(alignment, test.Alignment);
      }

      var parent = dom.ImmediateDominatorOf(at);
      if (ReferenceEquals(parent, at))
        break;
    }
    return alignment;
  }

  /// <summary>Decides a canonical alignment comparison from facts already valid at a program point.</summary>
  public bool? Decide(IrCmp comparison, IrBasicBlock block) {
    ArgumentNullException.ThrowIfNull(comparison);
    ArgumentNullException.ThrowIfNull(block);
    if (!TryAlignmentTest(comparison, out var test))
      return null;

    return this.MinimumAt(test.Pointer, block) >= test.Alignment
      ? test.IsZero
      : null;
  }

  /// <summary>
  /// Decides <paramref name="comparison"/> with one additional branch assumption. This is used by
  /// versioning/speculation before the assumed path has become a dominating CFG fact.
  /// </summary>
  public bool? DecideUnder(
      IrCmp comparison,
      IrCmp assumption,
      bool assumptionOutcome,
      IrBasicBlock block) {
    ArgumentNullException.ThrowIfNull(comparison);
    ArgumentNullException.ThrowIfNull(assumption);
    ArgumentNullException.ThrowIfNull(block);

    if (this.Decide(comparison, block) is { } alreadyKnown)
      return alreadyKnown;

    if (!TryAlignmentTest(assumption, out var premise)
        || !TryAlignmentTest(comparison, out var candidate)
        || !ReferenceEquals(premise.Pointer, candidate.Pointer))
      return null;

    var premiseSaysZero = premise.IsZero == assumptionOutcome;
    if (premiseSaysZero) {
      if ((candidate.Mask & ~premise.Mask) != 0)
        return null; // only a subset of the known-zero low bits is also guaranteed zero
      return candidate.IsZero;
    }

    if ((premise.Mask & ~candidate.Mask) != 0)
      return null;   // the bit known non-zero may have been excluded by the candidate mask
    return !candidate.IsZero;
  }

  internal static ulong GuardedMinimumUnder(IrValue pointer, IrCmp assumption, bool outcome)
    => pointer.Type.AddressSpace == 0 && TryAlignmentTest(assumption, out var test)
       && ReferenceEquals(test.Pointer, pointer) && test.IsZero == outcome ? test.Alignment : 1;

  private ulong StructuralAlignment(IrValue value, HashSet<IrValue> active, int depth) {
    if (depth <= 0 || !active.Add(value))
      return 1;

    try {
      switch (value) {
        case IrCast { Op: IrCastOp.BitCast } cast when cast.Type.IsPointer && cast.Value.Type.IsPointer:
          return this.StructuralAlignment(cast.Value, active, depth - 1);

        case IrGep gep when TryRoundedUpAlignment(gep, out var rounded):
          return rounded;

        case IrGep { ByteOffset: IrConstantInt offset } gep:
          var baseAlignment = this.StructuralAlignment(gep.BasePtr, active, depth - 1);
          if (offset.IsZero)
            return baseAlignment;
          return Math.Min(baseAlignment, PowerOfTwoDivisor(offset.ZeroExtended));

        case IrSelect select when select.Type.IsPointer:
          return Math.Min(
            this.StructuralAlignment(select.IfTrue, active, depth - 1),
            this.StructuralAlignment(select.IfFalse, active, depth - 1));

        case IrPhi phi when phi.Type.IsPointer && phi.Operands.Count > 0:
          var alignment = ulong.MaxValue;
          // An incoming pointer is evaluated on its own predecessor, not at the join.
          // The weakest edge (including the original loop entry) bounds the result.
          for (var i = 0; i < phi.Operands.Count; ++i) {
            var incoming = phi.Operands[i];
            if (ReferenceEquals(incoming, phi))
              continue;
            var incomingAlignment = i < phi.IncomingBlocks.Count
              ? this.MinimumAt(incoming, phi.IncomingBlocks[i], active, depth - 1)
              : 1UL;
            alignment = Math.Min(alignment, incomingAlignment);
            if (alignment == 1)
              break;
          }
          return alignment == ulong.MaxValue ? 1 : alignment;

        default:
          return 1;
      }
    } finally {
      active.Remove(value);
    }
  }

  private static bool TryRoundedUpAlignment(IrGep gep, out ulong alignment) {
    alignment = 1;
    if (gep.ByteOffset is not IrBinary { Op: IrBinaryOp.And } and)
      return false;

    IrValue adjustmentSource;
    IrConstantInt maskConstant;
    if (and.Rhs is IrConstantInt right) {
      adjustmentSource = and.Lhs;
      maskConstant = right;
    } else if (and.Lhs is IrConstantInt left) {
      adjustmentSource = and.Rhs;
      maskConstant = left;
    } else {
      return false;
    }

    if (adjustmentSource is not IrBinary {
          Op: IrBinaryOp.Sub,
          Lhs: IrConstantInt { IsZero: true },
          Rhs: IrCast { Op: IrCastOp.PtrToInt } ptrToInt
        }
        || !ReferenceEquals(ptrToInt.Value, gep.BasePtr))
      return false;

    var mask = maskConstant.ZeroExtended;
    if (!IsAlignmentMask(mask))
      return false;

    alignment = mask + 1;
    return true;
  }

  internal static bool? DecideWithMinimum(IrCmp comparison, Func<IrValue, ulong> minimum)
    => TryAlignmentTest(comparison, out var test) && minimum(test.Pointer) >= test.Alignment
      ? test.IsZero
      : null;
  internal static bool IsAlignmentTest(IrCmp comparison, IrValue pointer, int alignment)
    => TryAlignmentTest(comparison, out var test) && ReferenceEquals(test.Pointer, pointer)
       && test.Alignment <= (ulong)alignment;

  private static bool TryAlignmentTest(IrCmp comparison, out AlignmentTest test) {
    test = default;
    if (comparison.Pred is not (IrCmpPred.Eq or IrCmpPred.Ne))
      return false;

    IrValue masked;
    if (comparison.Rhs is IrConstantInt { IsZero: true })
      masked = comparison.Lhs;
    else if (comparison.Lhs is IrConstantInt { IsZero: true })
      masked = comparison.Rhs;
    else
      return false;

    if (masked is not IrBinary { Op: IrBinaryOp.And } and)
      return false;

    IrValue bits;
    IrConstantInt maskConstant;
    if (and.Rhs is IrConstantInt right) {
      bits = and.Lhs;
      maskConstant = right;
    } else if (and.Lhs is IrConstantInt left) {
      bits = and.Rhs;
      maskConstant = left;
    } else {
      return false;
    }

    if (bits is not IrCast { Op: IrCastOp.PtrToInt } ptrToInt)
      return false;

    var mask = maskConstant.ZeroExtended;
    if (!IsAlignmentMask(mask))
      return false;

    test = new(ptrToInt.Value, mask, comparison.Pred == IrCmpPred.Eq);
    return true;
  }

  private static bool IsAlignmentMask(ulong mask)
    => mask != 0 && mask != ulong.MaxValue && (mask & (mask + 1)) == 0;

  private static ulong PowerOfTwoDivisor(ulong value) {
    if (value == 0)
      return ulong.MaxValue;
    return value & unchecked(0UL - value);
  }
}
