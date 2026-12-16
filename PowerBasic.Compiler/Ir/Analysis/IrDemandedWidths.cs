namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Backward low-prefix demand over SSA. Zero is bottom; multiple observations
/// join by maximum. Unsupported consumers observe every operand bit.
/// </summary>
internal sealed class IrDemandedWidths {

  private readonly Dictionary<IrInstruction, int> _widths = new(ReferenceEqualityComparer.Instance);
  private readonly Queue<IrInstruction> _pending = new();

  internal IrDemandedWidths(IrFunction function) {
    foreach (var instruction in function.AllInstructions) {
      if (!IsTransparent(instruction)) {
        foreach (var operand in instruction.Operands)
          this.Require(operand, operand.Type.Bits);
      } else if (instruction is IrSelect select)
        this.Require(select.Condition, select.Condition.Type.Bits);
    }

    while (this._pending.TryDequeue(out var instruction))
      this.Propagate(instruction, this.For(instruction));
  }

  internal int For(IrInstruction instruction) => this._widths.GetValueOrDefault(instruction);

  private void Require(IrValue value, int width) {
    if (value is not IrInstruction instruction || !value.Type.IsInteger)
      return;
    width = Math.Min(width, value.Type.Bits);
    if (width <= this.For(instruction))
      return;

    this._widths[instruction] = width;
    if (IsTransparent(instruction))
      this._pending.Enqueue(instruction);
  }

  private void Propagate(IrInstruction instruction, int width) {
    switch (instruction) {
      case IrBinary binary when ShiftCount(binary) is { } count:
        this.Require(binary.Lhs, binary.Op == IrBinaryOp.Shl ? Math.Max(1, width - count) : width + count);
        this.Require(binary.Rhs, binary.Rhs.Type.Bits);
        break;
      case IrSelect select:
        this.Require(select.IfTrue, width);
        this.Require(select.IfFalse, width);
        break;
      default:
        foreach (var operand in instruction.Operands)
          this.Require(operand, width);
        break;
    }
  }

  internal static bool IsTransparent(IrInstruction instruction) {
    if (instruction.Type is not { IsInteger: true, Bits: > 0 and <= 64 })
      return false;
    return instruction switch {
      IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
        or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor } => true,
      IrBinary binary => ShiftCount(binary) is not null,
      IrCast { Op: IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt,
        Value.Type: { IsInteger: true, Bits: > 0 and <= 64 } } => true,
      IrPhi phi => phi.IncomingBlocks.Count > 0 && phi.IncomingBlocks.Count == phi.Operands.Count
        && phi.IncomingBlocks.All(b => b.Terminator is not null),
      IrSelect => true,
      _ => false,
    };
  }

  internal static int? ShiftCount(IrBinary binary)
    => binary.Op is IrBinaryOp.Shl or IrBinaryOp.LShr or IrBinaryOp.AShr
      && binary.Rhs is IrConstantInt { Value: var count } && count >= 0 && count < binary.Type.Bits
      ? (int)count : null;
}
