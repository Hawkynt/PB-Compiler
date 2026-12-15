using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

public static partial class RecurrenceClosedForm {

  /// <summary>O0073: closes a private affine recurrence over wrapping signed words or longs.</summary>
  private static bool TryCloseGeometric(IrFunction fn, CountedLoop loop, IrPhi phi, IrValue start) {
    if (phi.Type is not { IsInteger: true, Signed: true, Bits: 16 or 32 }
        || phi.IncomingFrom(loop.Latch) is not IrBinary update
        || update.Parent is not { } updateBlock || !loop.Region.Contains(updateBlock)
        || ReferenceEquals(updateBlock, loop.Header) || update.Users.Count != 1
        || !ReferenceEquals(update.Users.Single(), phi))
      return false;

    // Both operations must execute on every back edge, with no intermediate observation.
    var product = update;
    long offset = 0;
    if (update.Op == IrBinaryOp.Add) {
      if (update.Lhs is not IrBinary inner || update.Rhs is not IrConstantInt addend
          || !ReferenceEquals(inner.Parent, updateBlock) || inner.Users.Count != 1)
        return false;
      product = inner;
      offset = addend.Value;
    }
    if (!ReferenceEquals(product.Lhs, phi) || product.Rhs is not IrConstantInt coefficient
        || phi.Users.Any(user => user.Parent is { } block && loop.Region.Contains(block)
          && !ReferenceEquals(user, product)))
      return false;

    var factor = product.Op switch {
      IrBinaryOp.Mul => coefficient.Value,
      IrBinaryOp.Shl when coefficient.Value >= 0 && coefficient.Value < phi.Type.Bits => 1L << (int)coefficient.Value,
      _ => (long?)null,
    };
    if (factor is null)
      return false;
    var readers = phi.Users.Where(user => user.Parent is { } block && !loop.Region.Contains(block)).ToArray();
    if (readers.Length == 0 || !CanCloseGeometric(fn, loop, updateBlock))
      return false;

    var (scale, shift) = RepeatAffine(factor.Value, offset, loop.Trips);
    var final = WriteAffine(loop.Preheader, phi.Type, start, scale, shift);
    foreach (var reader in readers)
      reader.ReplaceOperand(phi, final);
    return true;
  }

  private static bool CanCloseGeometric(IrFunction fn, CountedLoop loop, IrBasicBlock updateBlock) {
    if (!loop.HasSingleIterationControlFlow() || loop.Region.Any(fn.AddressTakenBlocks().Contains)
        || IrDominators.Build(fn) is not { } dominators || !dominators.Dominates(loop.Preheader, loop.Header)
        || !dominators.Dominates(updateBlock, loop.Latch))
      return false;
    foreach (var block in loop.Region) {
      if (block.IsSourceEmptyLoopHeader
          || block.Predecessors.Any(predecessor => !loop.Region.Contains(predecessor)
            && !(ReferenceEquals(block, loop.Header) && ReferenceEquals(predecessor, loop.Preheader)))
          || block.Instructions.Any(instruction => !IrEffects.ForInstruction(instruction).CanDiscard))
        return false;
    }
    return true;
  }

  /// <summary>
  /// Compose x -> factor*x + offset by binary exponentiation. Arithmetic modulo 2^64 followed
  /// by truncation is exactly arithmetic modulo the narrower power of two; no inverse is needed.
  /// </summary>
  private static (long Scale, long Shift) RepeatAffine(long factor, long offset, long trips) {
    long scale = 1, shift = 0;
    unchecked {
      while (trips > 0) {
        if ((trips & 1) != 0) {
          shift = factor * shift + offset;
          scale *= factor;
        }
        offset = factor * offset + offset;
        factor *= factor;
        trips >>= 1;
      }
    }
    return (scale, shift);
  }

  private static IrValue WriteAffine(IrBasicBlock preheader, IrType type, IrValue start, long scale, long shift) {
    scale = CountedLoop.Truncate(type, scale);
    shift = CountedLoop.Truncate(type, shift);
    if (start is IrConstantInt initial)
      return new IrConstantInt(type, CountedLoop.Truncate(type, unchecked(initial.Value * scale + shift)));
    if (scale == 0)
      return new IrConstantInt(type, shift);

    // In the preheader the initial value is available, and the replacement dominates the original
    // loop's users, including an incoming operand of an exit phi.
    var anchor = preheader.Terminator!;
    var value = scale == 1 ? start : preheader.InsertBefore(
      new IrBinary(IrBinaryOp.Mul, start, new IrConstantInt(type, scale)), anchor);
    return shift == 0 ? value : preheader.InsertBefore(
      new IrBinary(IrBinaryOp.Add, value, new IrConstantInt(type, shift)), anchor);
  }
}
