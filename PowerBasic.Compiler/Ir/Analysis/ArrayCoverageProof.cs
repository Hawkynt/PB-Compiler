namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// A bounded must-proof for private, fixed-size array storage. Only the integer values needed for
/// control and addresses are interpreted; other values are unknown. Unknown branches are explored
/// separately, and every path must cover the buffer before an observation or return privately.
/// </summary>
internal static class ArrayCoverageProof {

  private const int _MAX_BYTES = 65536;
  private const int _MAX_STEPS = 1000000;
  private const int _MAX_FORKS = 32;
  // Every integer in this interval is exact even at SINGLE precision. Restrict the proof to
  // this common subset of all IEEE/x87 widths rather than emulating target floating arithmetic.
  private const long _EXACT_FLOAT_LIMIT = 1L << 24;

  internal static bool IsCovered(IrFunction function, IrAlloca slot) {
    var bytes = (long)slot.Count * (slot.Allocated.Bits / 8);
    return function.Entry is { } entry && bytes is > 0 and <= _MAX_BYTES
      && slot.Allocated.Bits % 8 == 0
      && Prove(entry, 0, new State((int)bytes), slot, null);
  }

  /// <summary>Recognizes the private descriptor cell populated by a fresh allocation.</summary>
  internal static bool TryDataCell(IrCall allocation, out IrAlloca cell) {
    cell = null!;
    if (allocation.Users.Count != 1
        || allocation.Users[0] is not IrStore store
        || !ReferenceEquals(store.Value, allocation)
        || store.Pointer is not IrAlloca { Count: 1 } candidate
        || !candidate.Allocated.IsFarPointer
        || !ReferenceEquals(store.Parent, allocation.Parent)
        || !candidate.Users.All(user => user switch {
          IrLoad load => ReferenceEquals(load.Pointer, candidate),
          IrStore write => ReferenceEquals(write.Pointer, candidate) && !ReferenceEquals(write.Value, candidate),
          _ => false,
        }))
      return false;
    cell = candidate;
    return true;
  }

  internal static bool IsCovered(IrCall allocation) {
    if (allocation.Parent is not { } block || !TryDataCell(allocation, out var cell))
      return false;

    // Facts before the allocation are local to its block. In particular, do not assume a scalar
    // value from a previous visit to this block, or from the other arm of an earlier branch.
    var state = new State(0);
    var index = 0;
    for (; index < block.Instructions.Count && !ReferenceEquals(block.Instructions[index], allocation); ++index)
      ObserveBeforeAllocation(block.Instructions[index], state);

    if (index + 1 >= block.Instructions.Count
        || !ReferenceEquals(block.Instructions[index + 1], allocation.Users[0])
        || !TryNumber(allocation.GetOperand(1), state, out var bytes)
        || bytes is <= 0 or > _MAX_BYTES)
      return false;

    state.BeginCoverage((int)bytes);
    return Prove(block, index + 2, state, null, cell);
  }

  private static void ObserveBeforeAllocation(IrInstruction instruction, State state) {
    switch (instruction) {
      case IrStore store when store.Pointer is IrAlloca { Count: 1 } local
          && local.Allocated.SameStorage(store.Value.Type):
        state.SetCell(local, store.Value);
        break;
      case IrLoad load when load.Pointer is IrAlloca { Count: 1 } local
          && local.Allocated.SameStorage(load.Type):
        state.LoadCell(load, local);
        break;
      case IrCall { Callee: IrFunction { Name: "rt_arr_free" or "rt_arr_free_ptr" } }:
        break;                                    // gives back the old block; no local changes
      case IrCall or IrStore:
        state.Cells.Clear();
        break;
      default:
        Evaluate(instruction, state);
        break;
    }
  }

  private sealed class State(int bytes) {
    public Dictionary<IrValue, long> Values { get; } = [];
    public Dictionary<IrAlloca, long> Cells { get; } = [];
    public Dictionary<IrValue, long> Pointers { get; } = [];
    public bool[] Written { get; private set; } = new bool[bytes];
    public int Remaining { get; private set; } = bytes;

    public void BeginCoverage(int count) {
      this.Written = new bool[count];
      this.Remaining = count;
    }

    public State Fork() {
      var clone = new State(0) { Written = (bool[])this.Written.Clone(), Remaining = this.Remaining };
      foreach (var (value, number) in this.Values)
        clone.Values.Add(value, number);
      foreach (var (cell, number) in this.Cells)
        clone.Cells.Add(cell, number);
      foreach (var (pointer, offset) in this.Pointers)
        clone.Pointers.Add(pointer, offset);
      return clone;
    }

    public void SetCell(IrAlloca cell, IrValue value) {
      if (TryNumber(value, this, out var number))
        this.Cells[cell] = number;
      else
        this.Cells.Remove(cell);
    }

    public void LoadCell(IrLoad load, IrAlloca cell) {
      if (this.Cells.TryGetValue(cell, out var number))
        this.Values[load] = number;
      else
        this.Values.Remove(load);
    }

    public bool Write(long offset, IrType type) {
      if (!(type.IsInteger || type.IsFloat) || type.Bits <= 0 || type.Bits % 8 != 0)
        return false;
      var width = type.Bits / 8;
      if (offset < 0 || offset > this.Written.Length - width)
        return false;
      for (var i = (int)offset; i < offset + width; ++i) {
        if (this.Written[i])
          continue;
        this.Written[i] = true;
        --this.Remaining;
      }
      return true;
    }
  }

  private sealed record Path(IrBasicBlock Block, int Index, State State);

  private static bool Prove(IrBasicBlock entry, int index, State state, IrAlloca? slot, IrAlloca? cell) {
    var pending = new Stack<Path>();
    pending.Push(new(entry, index, state));
    var steps = _MAX_STEPS;
    var forks = _MAX_FORKS;
    var covered = false;
    while (pending.TryPop(out var path))
      if (!Walk(path, pending, slot, cell, ref steps, ref forks, ref covered))
        return false;
    return covered;
  }

  private static bool Walk(Path path, Stack<Path> pending, IrAlloca? slot, IrAlloca? cell,
      ref int steps, ref int forks, ref bool covered) {
    var (block, index, state) = path;
    for (;;) {
      for (; index < block.Instructions.Count; ++index) {
        if (--steps < 0)
          return false;
        var instruction = block.Instructions[index];
        if (instruction.IsTerminator)
          break;
        if (!Transfer(instruction, state, slot, cell))
          return false;
        if (state.Remaining == 0) {
          covered = true;
          return true;
        }
      }

      // A private buffer that never escapes need not be initialized on a path returning without
      // reading it. All other exits, including opaque control-flow edges, decline the proof.
      switch (block.Terminator) {
        case IrRet ret:
          return !ret.Operands.Any(value => IsSensitive(value, state, slot, cell));
        case IrBr branch:
          block = branch.Target;
          break;
        case IrCondBr branch:
          if (IsSensitive(branch.Condition, state, slot, cell))
            return false;
          if (TryNumber(branch.Condition, state, out var condition))
            block = condition != 0 ? branch.IfTrue : branch.IfFalse;
          else {
            if (--forks < 0)
              return false;
            pending.Push(new(branch.IfFalse, 0, state.Fork()));
            block = branch.IfTrue;
          }
          break;
        default:
          return false;
      }
      index = 0;
    }
  }

  private static bool Transfer(IrInstruction instruction, State state, IrAlloca? slot, IrAlloca? cell) {
    switch (instruction) {
      case IrAlloca:
        return true;
      case IrGep gep when gep.ElementType is null
          && TryPointer(gep.BasePtr, state, slot, out var offset)
          && TryNumber(gep.ByteOffset, state, out var delta)
          && delta >= -_MAX_BYTES && delta <= _MAX_BYTES:
        state.Pointers[gep] = offset + delta;
        return true;
      case IrLoad load when cell is not null && ReferenceEquals(load.Pointer, cell):
        if (!load.Type.IsFarPointer)
          return false;
        state.Pointers[load] = 0;
        return true;
      case IrLoad load when load.Pointer is IrAlloca { Count: 1 } local
          && !IsSensitive(local, state, slot, cell) && local.Allocated.SameStorage(load.Type):
        state.LoadCell(load, local);
        return true;
      case IrStore store when !IsSensitive(store.Value, state, slot, cell):
        if (TryPointer(store.Pointer, state, slot, out var address))
          return state.Write(address, store.Value.Type);
        if (store.Pointer is not IrAlloca { Count: 1 } target
            || IsSensitive(target, state, slot, cell)
            || !target.Allocated.SameStorage(store.Value.Type))
          return false;
        state.SetCell(target, store.Value);
        return true;
      case IrBinary or IrCmp or IrCast or IrSelect or IrFNeg:
        if (instruction.Operands.Any(value => IsSensitive(value, state, slot, cell)))
          return false;
        Evaluate(instruction, state);
        return true;
      default:
        // Includes reads of the candidate, calls, unknown indirect addresses, and pointer escape.
        return false;
    }
  }

  private static bool IsSensitive(IrValue value, State state, IrAlloca? slot, IrAlloca? cell)
    => ReferenceEquals(value, cell) || TryPointer(value, state, slot, out _);

  private static bool TryPointer(IrValue value, State state, IrAlloca? slot, out long offset) {
    if (!ReferenceEquals(value, slot))
      return state.Pointers.TryGetValue(value, out offset);
    offset = 0;
    return true;
  }

  private static bool TryNumber(IrValue value, State state, out long number) {
    if (value is IrConstantInt literal && literal.Type.Bits is > 0 and <= 64) {
      number = IrConstFold.Wrap(literal.Value, literal.Type);
      return true;
    }
    if (value is IrConstantFloat floating && value.Type.IsIeeeFloat
        && floating.TryGetDoubleExact(out var exact)
        && exact >= -_EXACT_FLOAT_LIMIT && exact <= _EXACT_FLOAT_LIMIT
        && exact == Math.Truncate(exact)) {
      number = (long)exact;
      return true;
    }
    return state.Values.TryGetValue(value, out number);
  }

  private static void Evaluate(IrInstruction instruction, State state) {
    state.Values.Remove(instruction);
    // PB's integer +/-/* expressions normally lower to floating arithmetic, even when used as
    // subscripts. Prove the exact integral subset before the ordinary integer evaluator; never
    // reinterpret a floating value as an IrConstantInt or assume a rounded result is exact.
    if (instruction.Type.IsFloat || instruction.Operands.Any(operand => operand.Type.IsFloat)) {
      if (TryExactFloatArithmetic(instruction, state, out var exact))
        state.Values[instruction] = exact;
      return;
    }
    if (!instruction.Type.IsInteger || instruction.Type.Bits is <= 0 or > 64)
      return;

    IrConstantInt? Constant(IrValue value)
      => value.Type.IsInteger && TryNumber(value, state, out var number) ? new(value.Type, number) : null;

    // Reuse the IR's own width, signedness and cast semantics. The temporary instructions only
    // reference fresh constants, so no use list in the function is changed by the proof.
    IrInstruction? folded = instruction switch {
      IrBinary binary when Constant(binary.Lhs) is { } left && Constant(binary.Rhs) is { } right
        => new IrBinary(binary.Op, left, right),
      IrCmp compare when Constant(compare.Lhs) is { } left && Constant(compare.Rhs) is { } right
        => new IrCmp(compare.Pred, left, right),
      IrCast cast when Constant(cast.Value) is { } value => new IrCast(cast.Op, value, cast.Type),
      _ => null,
    };
    if (folded is not null && IrConstFold.TryFold(folded) is IrConstantInt result)
      state.Values[instruction] = result.Value;
  }

  private static bool TryExactFloatArithmetic(IrInstruction instruction, State state, out long number) {
    number = 0;
    if (instruction is IrCast cast && TryNumber(cast.Value, state, out var operand))
      return TryExactFloatCast(cast, operand, out number);
    if (!instruction.Type.IsIeeeFloat)
      return false;
    if (instruction is IrFNeg neg && TryNumber(neg.Value, state, out var negated))
      return TryExactFloat(-((Int128)negated), out number);
    if (instruction is not IrBinary binary || !binary.Lhs.Type.IsIeeeFloat
        || !binary.Rhs.Type.IsIeeeFloat || !TryNumber(binary.Lhs, state, out var left)
        || !TryNumber(binary.Rhs, state, out var right))
      return false;

    // Both operands are exact integral floats. Compute in a wider integer so the proof itself
    // cannot wrap; decline if the mathematical result would require rounding in any IEEE width.
    return binary.Op switch {
      IrBinaryOp.FAdd => TryExactFloat((Int128)left + right, out number),
      IrBinaryOp.FSub => TryExactFloat((Int128)left - right, out number),
      IrBinaryOp.FMul => TryExactFloat((Int128)left * right, out number),
      _ => false,
    };
  }

  private static bool TryExactFloatCast(IrCast cast, long operand, out long number) {
    number = 0;
    var source = cast.Value.Type;
    var target = cast.Type;
    if (target.IsIeeeFloat) {
      if (source.IsIeeeFloat && cast.Op is IrCastOp.FPExt or IrCastOp.FPTrunc)
        return TryExactFloat(operand, out number);
      if (!source.IsInteger || source.Bits is <= 0 or > 64)
        return false;
      return cast.Op switch {
        IrCastOp.SIToFP => TryExactFloat(IrConstFold.Wrap(operand, source), out number),
        IrCastOp.UIToFP => TryExactFloat(new IrConstantInt(source, operand).ZeroExtended, out number),
        _ => false,
      };
    }

    if (!source.IsIeeeFloat || !target.IsInteger || target.Bits is <= 0 or > 64
        || cast.Op is not (IrCastOp.FPToSI or IrCastOp.FPToSIRound or IrCastOp.FPToUI or IrCastOp.FPToUIRound))
      return false;
    // Rounding and truncation coincide for an exact integer, but conversions outside the target
    // range are dialect/backend dependent. Keep those unknown rather than assuming a wrap.
    var signed = cast.Op is IrCastOp.FPToSI or IrCastOp.FPToSIRound;
    var magnitude = (Int128)1 << (signed ? target.Bits - 1 : target.Bits);
    if (operand < (signed ? -magnitude : 0) || operand >= magnitude)
      return false;
    number = IrConstFold.Wrap(operand, target);
    return true;
  }

  private static bool TryExactFloat(Int128 value, out long number) {
    number = 0;
    if (value < -_EXACT_FLOAT_LIMIT || value > _EXACT_FLOAT_LIMIT)
      return false;
    number = (long)value;
    return true;
  }
}
