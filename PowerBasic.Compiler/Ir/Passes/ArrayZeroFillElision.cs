using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0068: removes unobservable numeric-array initialization before mem2reg and loop transforms.
/// Fixed-size private buffers use bounded path-sensitive coverage; runtime extents retain the
/// canonical symbolic FOR proof. Uncertainty, handlers and inline assembly keep ordinary zeroing.
/// </summary>
public static class ArrayZeroFillElision {

  private const string Alloc = "rt_arr_alloc";
  private const string AllocNoZero = "rt_arr_alloc_nz";

  /// <summary>Marks covered frame arrays and rewrites covered dynamic allocations in <paramref name="module"/>.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);

    IrFunction? noZero = null;
    var rewritten = 0;
    foreach (var function in module.Functions.ToList()) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
        continue;

      foreach (var slot in function.AllInstructions.OfType<IrAlloca>()) {
        if (!slot.IsNumericArray || slot.HasUnobservableZeroStart || !ArrayCoverageProof.IsCovered(function, slot))
          continue;
        slot.HasUnobservableZeroStart = true;
        ++rewritten;
      }

      foreach (var allocation in function.AllInstructions.OfType<IrCall>().ToList()) {
        if (allocation.Parent is null
            || allocation.Callee is not IrFunction { Name: Alloc } allocator
            || allocation.ArgCount != 1
            || !(ArrayCoverageProof.IsCovered(allocation) || IsCovered(function, allocation)))
          continue;

        noZero ??= module.FindFunction(AllocNoZero)
          ?? module.AddFunction(new IrFunction(AllocNoZero, allocator.ReturnType,
            [new IrArgument(allocation.GetOperand(1).Type, 0, "bytes")]));
        allocation.SetOperand(0, noZero);
        ++rewritten;
      }
    }
    return rewritten;
  }

  private static bool IsCovered(IrFunction function, IrCall allocation) {
    var preheader = allocation.Parent!;
    // A pb36 FOR loop that could step past its counter's range end is entered through a one-time
    // guard: the classic loop behind a block that only branches to it, and for a limit at the range
    // end an "edge." copy of the same loop (IrLowering.GuardTheRangeEnd). The copy performs the same
    // writes in the same order and stops only after its last pass, so the classic loop's proof
    // covers both ways in.
    var entry = preheader;
    if (preheader.Terminator is IrCondBr { IfTrue: { } edgeCopy, IfFalse: { } classic }
        && edgeCopy.Label.StartsWith("edge.", StringComparison.Ordinal)
        && classic.Instructions.Count == 1 && classic.Terminator is IrBr)
      entry = classic;
    if (entry.Terminator is not IrBr toHeader)
      return false;

    if (!ArrayCoverageProof.TryDataCell(allocation, out var dataCell)
        || !TryMatchLoop(function, toHeader.Target, entry, out var loop))
      return false;

    var dataStore = (IrStore)allocation.Users[0];
    var allocationIndex = preheader.Instructions.ToList().IndexOf(allocation);
    if (allocationIndex < 0 || allocationIndex + 1 >= preheader.Instructions.Count
        || !ReferenceEquals(preheader.Instructions[allocationIndex + 1], dataStore))
      return false;
    foreach (var instruction in preheader.Instructions.Skip(allocationIndex + 1)) {
      if (ReferenceEquals(instruction, dataStore))
        continue;
      if (!IsSafeInstruction(instruction, allocation, dataCell)
          || instruction is IrStore store && (ReferenceEquals(store.Pointer, dataCell)
            || PointerFromAllocation(store.Pointer, allocation, dataCell)))
        return false;
    }

    if (!TryFindStoredValue(preheader, loop.CounterSlot, out var start)
        || !TryFindStoredValue(preheader, loop.LimitSlot, out var limit)
        || !IsStepOne(loop.Latch, loop.CounterSlot))
      return false;

    var elementWrite = FindElementWrite(loop, allocation, dataCell);
    if (elementWrite is null
        || !TryElementAddress(elementWrite, allocation, dataCell, loop.CounterSlot,
          preheader, out var lower, out var lowerCell, out var elementBytes)
        || lowerCell is not null && loop.Body.SelectMany(block => block.Instructions).OfType<IrStore>()
          .Any(store => ReferenceEquals(store.Pointer, lowerCell))
        || elementWrite.Value.Type.Bits % 8 != 0
        || elementBytes != elementWrite.Value.Type.Bits / 8
        || !Equivalent(lower, start, allocation))
      return false;

    var bytes = allocation.GetOperand(1);
    return TryElementCount(bytes, elementBytes, out var count)
      && IsInclusiveCount(count, start, limit, allocation);
  }

  private static IrStore? FindElementWrite(Loop loop, IrCall allocation, IrAlloca dataCell) {
    IrStore? elementWrite = null;
    foreach (var block in loop.Body) {
      foreach (var instruction in block.Instructions) {
        if (!IsSafeInstruction(instruction, allocation, dataCell))
          return null;
        if (instruction is not IrStore store)
          continue;
        if (ReferenceEquals(store.Pointer, dataCell) || ReferenceEquals(store.Pointer, loop.LimitSlot)
            || ReferenceEquals(store.Pointer, loop.CounterSlot) && !ReferenceEquals(block, loop.Latch))
          return null;
        if (!PointerFromAllocation(store.Pointer, allocation, dataCell))
          continue;
        if (elementWrite is not null || ReferenceEquals(block, loop.Latch))
          return null;
        elementWrite = store;
      }
    }
    return elementWrite;
  }

  private static bool IsSafeInstruction(IrInstruction instruction, IrCall allocation, IrAlloca dataCell) {
    if (instruction is IrCall or IrInlineAsm)
      return false;
    // The fresh pointer may be used for element addressing, but not stored, returned, cast into
    // an integer or otherwise exposed before the fill. Reads of the candidate itself are forbidden.
    foreach (var operand in instruction.Operands) {
      if (!PointerFromAllocation(operand, allocation, dataCell))
        continue;
      if (instruction is IrGep gep && ReferenceEquals(gep.BasePtr, operand)
          || instruction is IrStore write && ReferenceEquals(write.Pointer, operand)
            && !ReferenceEquals(write.Value, operand))
        continue;
      return false;
    }

    return instruction switch {
      IrLoad load => IsKnownReadAddress(load.Pointer),
      IrStore store => PointerFromAllocation(store.Pointer, allocation, dataCell)
        || store.Pointer is IrAlloca { Count: 1 } local && local.Allocated.SameStorage(store.Value.Type)
        || store.Pointer is IrGlobalVariable { Count: 1 } global && global.ValueType.SameStorage(store.Value.Type),
      _ => true,
    };
  }

  // A direct slot/global or an ordinary array address is distinct from the fresh buffer. An
  // arbitrary pointer (PEEK/POKE, ABSOLUTE, parameter alias, etc.) is not evidence of disjointness.
  private static bool IsKnownReadAddress(IrValue pointer) => pointer switch {
    IrAlloca or IrGlobalVariable => true,
    IrGep gep => IsKnownReadAddress(gep.BasePtr)
      || gep.BasePtr is IrLoad { Pointer: IrAlloca { Count: 1 } local }
        && local.Allocated.IsFarPointer,
    _ => false,
  };

  private sealed record Loop(
    IrValue CounterSlot,
    IrValue LimitSlot,
    IReadOnlyList<IrBasicBlock> Body,
    IrBasicBlock Latch);

  private static bool TryMatchLoop(IrFunction function, IrBasicBlock header, IrBasicBlock preheader,
      out Loop loop) {
    loop = null!;
    if (header.Terminator is not IrCondBr branch
        || branch.Condition is not IrCmp { Pred: IrCmpPred.Sle or IrCmpPred.Ule } compare
        || compare.Lhs is not IrLoad counter
        || compare.Rhs is not IrLoad limit
        || counter.Pointer is not IrAlloca { Count: 1 }
        || limit.Pointer is not IrAlloca { Count: 1 }
        || !ReferenceEquals(counter.Parent, header) || !ReferenceEquals(limit.Parent, header)
        || !ReferenceEquals(compare.Parent, header)
        || header.Instructions.Count != 4
        || !header.Instructions.All(instruction => instruction is IrLoad or IrCmp or IrCondBr))
      return false;

    var predecessors = function.PredecessorsOf(header).ToList();
    if (predecessors.Count != 2 || !predecessors.Contains(preheader))
      return false;

    var body = new List<IrBasicBlock>();
    IrBasicBlock? latch = null;
    for (var current = branch.IfTrue; latch is null;) {
      if (ReferenceEquals(current, header) || body.Contains(current))
        return false;
      body.Add(current);
      if (current.Terminator is not IrBr next)
        return false;
      if (ReferenceEquals(next.Target, header))
        latch = current;
      else
        current = next.Target;
    }

    if (!predecessors.Contains(latch) || ReferenceEquals(branch.IfFalse, header) || body.Contains(branch.IfFalse))
      return false;

    foreach (var block in function.Blocks)
      if (!ReferenceEquals(block, header) && !body.Contains(block) && block.Terminator is { } terminator)
        foreach (var successor in terminator.Successors)
          if (body.Contains(successor))
            return false;

    loop = new(counter.Pointer, limit.Pointer, body, latch);
    return true;
  }

  private static bool IsStepOne(IrBasicBlock latch, IrValue counterSlot) {
    var stores = latch.Instructions.OfType<IrStore>()
      .Where(store => ReferenceEquals(store.Pointer, counterSlot)).ToList();
    if (stores.Count != 1 || stores[0].Value is not IrBinary { Op: IrBinaryOp.Add } add)
      return false;
    return ValueFromSlot(add.Lhs, counterSlot, latch) && add.Rhs is IrConstantInt { Value: 1 }
      || ValueFromSlot(add.Rhs, counterSlot, latch) && add.Lhs is IrConstantInt { Value: 1 };
  }

  private static bool TryElementAddress(IrStore write, IrCall allocation, IrValue dataCell,
      IrValue counterSlot, IrBasicBlock preheader, out IrValue lower, out IrValue? lowerCell, out long elementBytes) {
    lower = null!;
    lowerCell = null;
    elementBytes = 0;
    if (write.Pointer is not IrGep { ElementType: null } gep
        || !ReferenceEquals(gep.Parent, write.Parent)
        || !ReferenceEquals(gep.BasePtr, allocation)
          && !(gep.BasePtr is IrLoad load && ReferenceEquals(load.Pointer, dataCell)
            && ReferenceEquals(load.Parent, gep.Parent)))
      return false;

    IrValue relative = gep.ByteOffset;
    elementBytes = 1;
    if (relative is IrBinary { Op: IrBinaryOp.Mul } multiply) {
      if (multiply.Lhs is IrConstantInt left && left.Value > 0) {
        elementBytes = left.Value;
        relative = multiply.Rhs;
      } else if (multiply.Rhs is IrConstantInt right && right.Value > 0) {
        elementBytes = right.Value;
        relative = multiply.Lhs;
      }
    }

    if (relative is IrBinary { Op: IrBinaryOp.Sub } subtract
        && ValueFromSlot(subtract.Lhs, counterSlot, gep.Parent!)) {
      lower = StripWideningCast(subtract.Rhs);
      if (lower is IrLoad descriptorLoad) {
        lowerCell = descriptorLoad.Pointer;
        if (lowerCell is not IrAlloca { Count: 1 } || !ReferenceEquals(descriptorLoad.Parent, gep.Parent)
            || !TryFindStoredValue(preheader, lowerCell, out lower))
          return false;
      }
      return elementBytes > 0;
    }
    if (ValueFromSlot(relative, counterSlot, gep.Parent!)) {
      lower = new IrConstantInt(IrType.I32, 0);
      return elementBytes > 0;
    }
    return false;
  }

  private static bool TryElementCount(IrValue bytes, long elementBytes, out IrValue count) {
    count = null!;
    if (elementBytes == 1) {
      count = bytes;
      return true;
    }
    if (bytes is not IrBinary { Op: IrBinaryOp.Mul } multiply)
      return false;
    if (multiply.Lhs is IrConstantInt left && left.Value == elementBytes) {
      count = multiply.Rhs;
      return true;
    }
    if (multiply.Rhs is IrConstantInt right && right.Value == elementBytes) {
      count = multiply.Lhs;
      return true;
    }
    return false;
  }

  private static bool IsInclusiveCount(IrValue count, IrValue lower, IrValue upper, IrCall allocation) {
    if (TryConstant(count, out var extent) && TryConstant(lower, out var lo) && TryConstant(upper, out var hi))
      return extent > 0 && extent == (Int128)hi - lo + 1;

    if (count is IrBinary { Op: IrBinaryOp.Add } add) {
      IrValue? difference = null;
      if (add.Lhs is IrConstantInt { Value: 1 })
        difference = add.Rhs;
      else if (add.Rhs is IrConstantInt { Value: 1 })
        difference = add.Lhs;
      if (difference is IrBinary { Op: IrBinaryOp.Sub } subtract)
        return Equivalent(subtract.Lhs, upper, allocation) && Equivalent(subtract.Rhs, lower, allocation);
    }

    return TryConstant(lower, out var one) && one == 1 && Equivalent(count, upper, allocation);
  }

  private static bool TryFindStoredValue(IrBasicBlock block, IrValue pointer, out IrValue value) {
    for (var index = block.Instructions.Count - 1; index >= 0; --index)
      if (block.Instructions[index] is IrStore store && ReferenceEquals(store.Pointer, pointer)) {
        value = StripWideningCast(store.Value);
        return true;
      }
    value = null!;
    return false;
  }

  private static bool PointerFromAllocation(IrValue pointer, IrCall allocation, IrValue dataCell) {
    pointer = StripPointerCasts(pointer);
    return ReferenceEquals(pointer, allocation)
      || pointer is IrLoad load && ReferenceEquals(load.Pointer, dataCell)
      || pointer is IrGep gep && PointerFromAllocation(gep.BasePtr, allocation, dataCell);
  }

  private static IrValue StripPointerCasts(IrValue value) {
    while (value is IrCast { Value: var inner } && value.Type.IsPointer)
      value = inner;
    return value;
  }

  private static bool ValueFromSlot(IrValue value, IrValue slot, IrBasicBlock block) {
    value = StripWideningCast(value);
    return value is IrLoad load && ReferenceEquals(load.Pointer, slot) && ReferenceEquals(load.Parent, block);
  }

  private static IrValue StripWideningCast(IrValue value) {
    while (value is IrCast { Value: var inner } cast
        && (cast.Op == IrCastOp.SExt && inner.Type.Signed || cast.Op == IrCastOp.ZExt && !inner.Type.Signed))
      value = inner;
    return value;
  }

  private static bool Equivalent(IrValue first, IrValue second, IrCall allocation) {
    first = StripWideningCast(first);
    second = StripWideningCast(second);
    if (ReferenceEquals(first, second))
      return true;
    if (first is IrConstantInt && second is IrConstantInt)
      return TryConstant(first, out var a) && TryConstant(second, out var b) && a == b;
    if (first is IrLoad al && second is IrLoad bl)
      return AreStableLoads(al, bl, allocation);
    if (first is IrBinary ab && second is IrBinary bb && ab.Op == bb.Op && ab.Type.Equals(bb.Type))
      return Equivalent(ab.Lhs, bb.Lhs, allocation) && Equivalent(ab.Rhs, bb.Rhs, allocation);
    if (first is IrCast ac && second is IrCast bc && ac.Op == bc.Op && ac.Type.Equals(bc.Type))
      return Equivalent(ac.Value, bc.Value, allocation);
    return false;
  }

  private static bool AreStableLoads(IrLoad first, IrLoad second, IrCall allocation) {
    if (!ReferenceEquals(first.Pointer, second.Pointer) || first.Pointer is not IrAlloca { Count: 1 }
        || !first.Type.Equals(second.Type))
      return false;

    var instructions = StraightLineInto(allocation.Parent!);
    var start = instructions.IndexOf(first);
    var end = instructions.IndexOf(second);
    if (start > end)
      (start, end) = (end, start);
    // Comparing the address alone is insufficient: the bound may have changed between DIM and FOR.
    for (var index = start + 1; index < end; ++index) {
      if (instructions[index] is IrCall { Callee: not IrFunction { Name: "rt_arr_free" } } call && !ReferenceEquals(call, allocation))
        return false;
      if (instructions[index] is IrStore store
          && (ReferenceEquals(store.Pointer, first.Pointer)
            || store.Pointer is not (IrAlloca or IrGlobalVariable)))
        return false;
    }
    return start >= 0;
  }

  /// <summary>
  /// The instructions that run before the end of <paramref name="block"/> on every way into it: its own,
  /// behind those of the blocks that are each the next one's only predecessor. DIM checks its bounds
  /// between reading them and allocating (#999), so the two lie in different blocks.
  /// </summary>
  private static List<IrInstruction> StraightLineInto(IrBasicBlock block) {
    var instructions = block.Instructions.ToList();
    var seen = new HashSet<IrBasicBlock> { block };
    while (block.Parent!.PredecessorsOf(block) is [var only] && seen.Add(only)) {
      instructions.InsertRange(0, only.Instructions);
      block = only;
    }
    return instructions;
  }

  private static bool TryConstant(IrValue value, out long constant) {
    value = StripWideningCast(value);
    if (value is IrConstantInt literal && literal.Type.Bits is > 0 and <= 64) {
      if (literal.Type.IsUnsigned) {
        constant = unchecked((long)literal.ZeroExtended);
        return constant >= 0;
      }
      constant = IrConstFold.Wrap(literal.Value, literal.Type);
      return true;
    }
    constant = 0;
    return false;
  }
}
