using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0333 — replaces bounded, fully proven integer tables with exact modular formulas.</summary>
public static class LookupTableElimination {
  private const int _MAX_ELEMENTS = 4096;
  private const int _MAX_BYTES = 8192;

  private enum FormulaKind { Constant, Identity, And, Or, Xor, Add, ReverseSub, Shl, LShr, Affine, Quadratic }

  private readonly record struct Formula(FormulaKind Kind, long A = 0, long B = 0) {
    public int Multiplications => this.Kind switch {
      FormulaKind.Affine => this.A == 1 ? 0 : 1,
      FormulaKind.Quadratic => 1,
      _ => 0,
    };
    public int Operations => this.Kind switch {
      FormulaKind.Constant or FormulaKind.Identity => 0,
      FormulaKind.Affine => this.Multiplications + (this.B == 0 ? 0 : 1),
      FormulaKind.Quadratic => 1 + (this.A == 0 ? 0 : 1) + (this.B == 0 ? 0 : 1),
      _ => 1,
    };

    public long Evaluate(long index) => this.Kind switch {
      FormulaKind.Constant => this.A,
      FormulaKind.Identity => index,
      FormulaKind.And => index & this.A,
      FormulaKind.Or => index | this.A,
      FormulaKind.Xor => index ^ this.A,
      FormulaKind.Add => index + this.A,
      FormulaKind.ReverseSub => this.A - index,
      FormulaKind.Shl => index << (int)this.A,
      FormulaKind.LShr => index >> (int)this.A,
      FormulaKind.Affine => this.A * index + this.B,
      FormulaKind.Quadratic => (index + this.A) * index + this.B,
      _ => throw new InvalidOperationException(),
    };
  }

  private sealed record Access(IrLoad Load, IrGep Gep, IrValue Index);

  /// <summary>Eliminates qualifying tables using conservative default profitability.</summary>
  public static int Run(IrModule module) => Run(module, null);

  /// <summary>Eliminates qualifying tables; returns the number removed.</summary>
  public static int Run(IrModule module, IIrArithmeticCostModel? costModel) {
    ArgumentNullException.ThrowIfNull(module);
    // Assembly can name a global without putting it in the IR use list.
    if (module.Functions.Any(function => function.HasInlineAsm))
      return 0;

    var eliminated = 0;
    foreach (var global in module.Globals.ToList())
      if (TryEliminate(module, global, costModel))
        ++eliminated;
    foreach (var function in module.Functions)
      eliminated += RunLocal(function, costModel);
    return eliminated;
  }

  /// <summary>Eliminates private frame tables before loop transforms obscure their initializer.</summary>
  internal static int RunLocal(IrFunction function, IIrArithmeticCostModel? costModel) {
    if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
      return 0;
    var eliminated = 0;
    foreach (var storage in function.AllInstructions.OfType<IrAlloca>().ToList())
      if (TryEliminateStorage(storage, storage.Allocated, storage.Count, null, costModel))
        ++eliminated;
    return eliminated;
  }

  private static bool TryEliminate(IrModule module, IrGlobalVariable global, IIrArithmeticCostModel? costModel) {
    if (global.Name.StartsWith(".lut.", StringComparison.Ordinal)
        || global.Name.StartsWith("rt_", StringComparison.Ordinal)
        || global.FloatingValues is not null
        || global.Bytes is null && (!global.IsZeroInitialized || !module.OwnsProcedureAbi)
        || !TryEliminateStorage(global, global.ValueType, global.Count, global.Bytes, costModel))
      return false;
    module.RemoveGlobal(global);
    return true;
  }

  private static bool TryEliminateStorage(IrValue storage, IrType type, int count, byte[]? bytes,
      IIrArithmeticCostModel? costModel) {
    if (!type.IsInteger || type.Bits is not (8 or 16)
        || count is < 2 or > _MAX_ELEMENTS || count > 1 << type.Bits
        || count * (type.Bits / 8) > _MAX_BYTES
        || !Collect(storage, type, count, out var accesses, out var stores))
      return false;

    long[] values;
    if (bytes is not null) {
      if (stores.Count != 0 || bytes.Length != count * (type.Bits / 8))
        return false;
      values = new long[count];
      for (var i = 0; i < values.Length; ++i)
        values[i] = type.Bits == 8 ? bytes[i] : bytes[2 * i] | (bytes[2 * i + 1] << 8);
    } else if (!TryInitializer(type, count, accesses, stores, out values))
      return false;

    var casts = accesses.Count(access => !access.Index.Type.Equals(access.Load.Type));
    if (!TryFormula(values, type.Bits, count * (type.Bits / 8), accesses.Count, casts, costModel,
          out var formula))
      return false;

    var geps = storage.Users.OfType<IrGep>().ToList();
    // Build before removing any load: one table lookup can index another.
    var replacements = accesses.ToDictionary(access => access.Load,
      access => Build(access.Load, access.Index, formula));
    foreach (var (load, replacement) in replacements) {
      var resolved = replacement;
      while (resolved is IrLoad previous && replacements.TryGetValue(previous, out var next))
        resolved = next;
      load.ReplaceAllUsesWith(resolved);
    }
    foreach (var load in replacements.Keys)
      load.EraseFromParent();
    foreach (var store in stores)
      store.EraseFromParent();
    foreach (var gep in geps)
      gep.EraseFromParent();
    System.Diagnostics.Debug.Assert(storage.HasNoUsers);
    if (storage is IrAlloca slot)
      slot.EraseFromParent();
    return true;
  }

  private static bool Collect(IrValue storage, IrType type, int count,
      out List<Access> accesses, out List<IrStore> stores) {
    accesses = [];
    stores = [];
    var ranges = new Dictionary<IrFunction, IrRangeAnalysis?>();
    foreach (var user in storage.Users.ToList()) {
      if (user is not IrGep gep || !TryElementIndex(gep, type, out var offset)
          || !ReferenceEquals(gep.BasePtr, storage) || gep.Parent?.Parent is not { } function
          || function.HasErrorHandler || function.HasInlineAsm)
        return false;
      foreach (var indexed in gep.Users.ToList()) {
        if (indexed.Parent?.Parent != function)
          return false;
        if (indexed is IrStore store && ReferenceEquals(store.Pointer, gep)
            && store.Value.Type.SameStorage(type)) {
          stores.Add(store);
          continue;
        }
        if (indexed is not IrLoad load || load.IsDeviceRead || !ReferenceEquals(load.Pointer, gep)
            || !load.Type.SameStorage(type)
            || !TryIndex(offset, load, count, ranges, out var index))
          return false;
        accesses.Add(new(load, gep, index));
      }
    }
    return accesses.Count > 0;
  }

  // Numeric BASIC arrays lower to byte-offset GEPs; typed GEPs already carry an element index.
  private static bool TryElementIndex(IrGep gep, IrType type, out IrValue index) {
    index = StripIdentity(gep.ByteOffset);
    if (gep.ElementType is { } element)
      return element.SameStorage(type);
    if (type.Bits == 8)
      return true;
    if (index is IrBinary { Op: IrBinaryOp.Mul, Rhs: IrConstantInt { Value: 2 } } multiply
        && multiply.Type.Bits >= 16) {
      index = StripIdentity(multiply.Lhs);
      return true;
    }
    if (index is IrBinary { Op: IrBinaryOp.Shl, Rhs: IrConstantInt { Value: 1 } } shift
        && shift.Type.Bits >= 16) {
      index = StripIdentity(shift.Lhs);
      return true;
    }
    if (index is IrConstantInt literal && literal.Value >= 0 && literal.Value % 2 == 0
        && literal.ZeroExtended == (ulong)literal.Value) {
      index = new IrConstantInt(literal.Type, literal.Value / 2);
      return true;
    }
    return false;
  }

  private static IrValue StripIdentity(IrValue value) {
    while (value is IrBinary binary && binary.Rhs is IrConstantInt literal
        && (binary.Op is IrBinaryOp.Add or IrBinaryOp.Sub && literal.IsZero
          || binary.Op == IrBinaryOp.Mul && literal.Value == 1))
      value = binary.Lhs;
    return value;
  }

  private static bool TryIndex(IrValue offset, IrLoad load, int count,
      Dictionary<IrFunction, IrRangeAnalysis?> ranges, out IrValue index) {
    index = offset;
    if (!offset.Type.IsInteger || offset.Type.Bits is < 8 or > 64)
      return false;

    if (offset is IrConstantInt constant) {
      if (constant.Value < 0 || constant.ZeroExtended >= (ulong)count
          || constant.Type.Signed && constant.ZeroExtended >= (1UL << (constant.Type.Bits - 1)))
        return false;
      index = new IrConstantInt(load.Type, (long)constant.ZeroExtended);
      return true;
    }
    if (offset is IrCast { Op: IrCastOp.ZExt, Value.Type: { IsInteger: true, Bits: >= 8 and <= 16 } } cast
        && (1L << cast.Value.Type.Bits) <= count) {
      if (cast.Value.Type.Bits == load.Type.Bits) {
        index = cast.Value;
        return index.Type.Equals(load.Type);
      }
      index = cast.Value;
      return true;
    }
    if (offset.Type.Bits == load.Type.Bits && !offset.Type.Equals(load.Type))
      return false;
    if (offset.Type.IsUnsigned && offset.Type.Bits <= 16 && (1L << offset.Type.Bits) <= count)
      return true;
    if (offset is IrBinary { Op: IrBinaryOp.And, Rhs: IrConstantInt mask }
        && mask.ZeroExtended < (ulong)count
        && (!offset.Type.Signed || mask.ZeroExtended < (1UL << (offset.Type.Bits - 1))))
      return true;

    var function = load.Parent!.Parent!;
    if (!ranges.TryGetValue(function, out var analysis))
      ranges[function] = analysis = IrRangeAnalysis.Build(function);
    if (analysis is null)
      return false;
    var range = analysis.RangeAt(offset, load.Parent!);
    return !range.IsEmpty && range.Lo >= 0 && range.Hi < count;
  }

  private static IrValue Build(IrLoad load, IrValue index, Formula formula) {
    var type = load.Type;
    if (formula.Kind == FormulaKind.Constant)
      return new IrConstantInt(type, formula.A);

    var block = load.Parent!;
    if (!index.Type.Equals(type))
      index = block.InsertBefore(new IrCast(index.Type.Bits > type.Bits ? IrCastOp.Trunc : IrCastOp.ZExt,
        index, type), load);
    IrValue Binary(IrBinaryOp op, IrValue left, IrValue right) => block.InsertBefore(new IrBinary(op, left, right), load);
    IrConstantInt Constant(long value) => new(type, value);
    IrValue Add(IrValue value, long delta) => delta == 0 ? value : Binary(IrBinaryOp.Add, value, Constant(delta));

    return formula.Kind switch {
      FormulaKind.Identity => index,
      FormulaKind.And => Binary(IrBinaryOp.And, index, Constant(formula.A)),
      FormulaKind.Or => Binary(IrBinaryOp.Or, index, Constant(formula.A)),
      FormulaKind.Xor => Binary(IrBinaryOp.Xor, index, Constant(formula.A)),
      FormulaKind.Add => Add(index, formula.A),
      FormulaKind.ReverseSub => Binary(IrBinaryOp.Sub, Constant(formula.A), index),
      FormulaKind.Shl => Binary(IrBinaryOp.Shl, index, Constant(formula.A)),
      FormulaKind.LShr => Binary(IrBinaryOp.LShr, index, Constant(formula.A)),
      FormulaKind.Affine => Add(formula.A == 1 ? index : Binary(IrBinaryOp.Mul, index, Constant(formula.A)), formula.B),
      FormulaKind.Quadratic => Add(Binary(IrBinaryOp.Mul, Add(index, formula.A), index), formula.B),
      _ => throw new InvalidOperationException(),
    };
  }

  private static bool TryFormula(long[] values, int bits, int bytes, int loads, int casts,
      IIrArithmeticCostModel? costModel, out Formula formula) {
    var mask = (1L << bits) - 1;
    var first = values[0];
    var slope = (values[1] - first) & mask;
    // OR of the index domain identifies precisely the observable bits for AND-mask recovery.
    var andMask = 0L;
    for (var i = 0; i < values.Length; ++i)
      andMask |= values[i];
    List<Formula> candidates = [
      new(FormulaKind.Constant, first), new(FormulaKind.Identity),
      new(FormulaKind.And, andMask), new(FormulaKind.Or, first), new(FormulaKind.Xor, first),
      new(FormulaKind.Add, first), new(FormulaKind.ReverseSub, first),
    ];
    for (var shift = 1; shift < bits; ++shift) {
      candidates.Add(new(FormulaKind.Shl, shift));
      candidates.Add(new(FormulaKind.LShr, shift));
    }
    candidates.Add(new(FormulaKind.Affine, slope, first));
    candidates.Add(new(FormulaKind.Quadratic, (slope - 1) & mask, first));

    foreach (var candidate in candidates) {
      var castCount = candidate.Kind == FormulaKind.Constant ? 0 : casts;
      if (!(costModel?.PreferLookupTableFormula(bytes, loads, candidate.Operations, candidate.Multiplications,
              castCount) ?? (candidate.Operations <= 1 && candidate.Multiplications == 0 && castCount <= loads)))
        continue;
      if (values.Where((value, i) => value != (candidate.Evaluate(i) & mask)).Any())
        continue;
      formula = candidate;
      return true;
    }
    formula = default;
    return false;
  }

  private static bool TryInitializer(IrType type, int count, List<Access> accesses, List<IrStore> stores,
      out long[] values) {
    values = [];
    if (stores.Count != 1)
      return false;
    var store = stores[0];
    if (store.Parent?.Parent is not { } function || store.Parent is not { } body
        || store.Pointer is not IrGep address || !TryElementIndex(address, type, out var offset)
        || StripWidening(offset) is not IrPhi counter
        || counter.Parent is not { } header || header.Terminator is not IrCondBr branch
        || branch.Condition is not IrCmp { Pred: IrCmpPred.Slt or IrCmpPred.Sle, Rhs: IrConstantInt limit }
        || limit.Value < 0 || limit.Value > count || counter.Type.Bits is not (16 or 32))
      return false;

    var loop = CountedLoop.Match(function, header);
    if (loop is null || !ReferenceEquals(loop.Counter, counter) || loop.Trips != count
        || !loop.Region.Contains(body) || !IsStraightLine(loop, branch.IfTrue)
        || !loop.RunsItsFullCount(function)
        || loop.Preheader.Terminator is not IrBr enter || !ReferenceEquals(enter.Target, header)
        || !loop.TryConstantProgression(out var start, out var step) || !start.IsZero || step.Value != 1)
      return false;

    var dominators = IrDominators.Build(function)!;
    if (accesses.Any(access => access.Load.Parent?.Parent != function
        || !dominators.EdgeDominates(header, loop.Exit, access.Load.Parent!)))
      return false;
    if (loop.Region.Where(block => block != header).SelectMany(block => block.Instructions)
          .Any(instruction => instruction != store && instruction is not (IrBinary or IrCast or IrGep or IrBr))
        || header.Instructions.Any(instruction => instruction != counter && instruction != branch.Condition
          && instruction != branch))
      return false;

    values = new long[count];
    for (var i = 0; i < values.Length; ++i) {
      var budget = 128;
      if (EvaluateInitializer(store.Value, counter, i, ref budget) is not { } value)
        return false;
      values[i] = (long)value.ZeroExtended;
    }
    return true;
  }

  private static bool IsStraightLine(CountedLoop loop, IrBasicBlock first) {
    var previous = loop.Header;
    var block = first;
    var visited = new HashSet<IrBasicBlock>();
    while (block != loop.Header) {
      if (!loop.Region.Contains(block) || !visited.Add(block)
          || block.Predecessors.Count() != 1 || block.Predecessors.Single() != previous
          || block.Terminator is not IrBr branch)
        return false;
      previous = block;
      block = branch.Target;
    }
    return previous == loop.Latch && visited.Count == loop.Region.Count - 1;
  }

  private static IrValue StripWidening(IrValue value) {
    value = StripIdentity(value);
    while (value is IrCast { Op: IrCastOp.ZExt or IrCastOp.SExt } cast
        && cast.Type.Bits > cast.Value.Type.Bits)
      value = StripIdentity(cast.Value);
    return value;
  }

  private static IrConstantInt? EvaluateInitializer(IrValue value, IrPhi counter, int index, ref int budget) {
    if (--budget < 0 || !value.Type.IsInteger || value.Type.Bits is < 1 or > 32)
      return null;
    if (ReferenceEquals(value, counter))
      return new IrConstantInt(counter.Type, index);
    if (value is IrConstantInt constant)
      return constant;

    IrInstruction? folded = value switch {
      IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.And or IrBinaryOp.Or
        or IrBinaryOp.Xor or IrBinaryOp.Shl or IrBinaryOp.LShr or IrBinaryOp.AShr } binary
        when EvaluateInitializer(binary.Lhs, counter, index, ref budget) is { } left
          && EvaluateInitializer(binary.Rhs, counter, index, ref budget) is { } right
        => new IrBinary(binary.Op, left, right),
      IrCast { Op: IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt } cast
        when EvaluateInitializer(cast.Value, counter, index, ref budget) is { } inner
        => new IrCast(cast.Op, inner, cast.Type),
      _ => null,
    };
    if (folded is null)
      return null;
    var result = IrConstFold.TryFold(folded) as IrConstantInt;
    folded.DropOperandUses();
    return result;
  }
}
