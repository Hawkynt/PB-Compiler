using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0155: lowers a private Boolean array loop to packed word Boolean operations.</summary>
public static class BitPlaneTransformation {

  private const int _WORD_BITS = 16;
  // A few words are cheaper as straight-line IR. Larger kernels use a counted word loop.
  private const int _UNROLL_WORDS = 4;

  private sealed record Cell(IrValue Array, int Delta);
  private sealed record Kernel(CountedLoop Loop, IrStore Store, Cell Destination,
    IReadOnlyDictionary<IrLoad, Cell> Sources, int First, int Last);
  private sealed record ScalarAccess(IrInstruction Instruction, IrValue Array, IrValue Index);
  private sealed record Layout(List<ScalarAccess> Accesses, List<IrGep> Geps,
    List<(IrCall Call, IrValue Array)> ZeroFills);

  /// <summary>
  /// Expose the freshly lowered FOR loop before unrolling or address induction obscures its cell
  /// indices. Only functions with an apparent Boolean array store need this preparation.
  /// </summary>
  internal static int PrepareAndRun(IrModule module, bool recoverIntegerArithmetic) {
    if (!CanChangeLayout(module))
      return 0;

    var changes = 0;
    foreach (var function in module.Functions) {
      if (StorageNarrowing.HasRawAddressObservation(function)
          || !function.AllInstructions.OfType<IrStore>().Any(store =>
            store.Pointer is IrGep { BasePtr: var array } && Eligible(array, function)
            && store.Value is IrBinary { Op: IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor }))
        continue;

      changes += Mem2Reg.RunForFaithfulSelection(function);
      // The source header's limit is a promoted slot, and constant bounds / offsets need folding.
      // Keep checks that the normal range proof cannot remove.
      for (var sweep = 0; sweep < 2; ++sweep) {
        if (recoverIntegerArithmetic)
          changes += IrFunctionPassPipeline.RunStandalone(function, "integer-recovery", IntegerRecovery.Run);
        changes += Sccp.Run(function);
        changes += InstCombine.Run(function);
        changes += RangeCheckElim.Run(function);
        changes += Dce.Run(function);
        changes += SimplifyCfg.Run(function);
      }
    }
    return changes + Run(module);
  }

  private static bool CanChangeLayout(IrModule module)
    => (module.OwnsGlobalStorageLayout || module.OwnsFrameStorageLayout)
       && module.ProcedureLoweringDeclines.Count == 0
       && !module.Functions.Any(fn => fn.HasErrorHandler || fn.HasInlineAsm);

  /// <summary>Transforms qualifying loops; the returned count is the number of loops replaced.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    if (!CanChangeLayout(module))
      return 0;

    var changed = 0;
    foreach (var function in module.Functions) {
      if (StorageNarrowing.HasRawAddressObservation(function))
        continue;
      foreach (var header in function.Blocks.ToList())
        if (header.Parent == function && Match(function, header) is { } kernel
            && ProveLayout(kernel) is { } layout) {
          Rewrite(module, function, kernel, layout);
          ++changed;
        }
    }
    return changed;
  }

  private static Kernel? Match(IrFunction function, IrBasicBlock header) {
    if (header.Instructions.Count != 3
        || header.Terminator is not IrCondBr { Condition: IrCmp { Pred: IrCmpPred.Slt or IrCmpPred.Sle } test } branch
        || test.Lhs is not IrPhi { Type: { Signed: true, Bits: 16 or 32 } } counter
        || header.Instructions[0] != counter || header.Instructions[1] != test
        || test.Rhs is not IrConstantInt limit
        || limit.Value is < 0 or > short.MaxValue - 1
        || counter.IncomingBlocks.Count != 2
        || !counter.Operands.OfType<IrConstantInt>().Any(c => c.Value is >= 0 and < short.MaxValue)
        || CountedLoop.Match(function, header) is not { } loop
        || loop.Region.Count != 2 || loop.Latch != branch.IfTrue
        || loop.Latch.Predecessors.Count() != 1
        || loop.Preheader.Terminator is not IrBr
        || !loop.TryConstantProgression(out var start, out var step) || step.Value != 1
        || start.Value < 0 || loop.Trips < _WORD_BITS
        || start.Value + loop.Trips > short.MaxValue
        || loop.Exit.Phis.Any() || test.Users.Any(user => user != branch)
        || function.AddressTakenBlocks().Overlaps(loop.Region))
      return null;

    var first = (int)start.Value;
    var last = first + (int)loop.Trips - 1;
    var body = loop.Latch;
    if (body.Instructions.OfType<IrStore>().ToList() is not
          [{ Value: IrBinary { Op: IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor } } store]
        || store.Value.Type != IrType.I16 || store.IsPackedMode13Write || store.IsPackedPrivateWrite
        || ElementAt(store.Pointer, counter, first, last) is not { Delta: 0 } destination
        || !IsClosedBody(loop, store))
      return null;

    var sources = new Dictionary<IrLoad, Cell>();
    var proved = new HashSet<IrValue>();
    if (!MatchCircuit(store.Value, 32) || sources.Count == 0)
      return null;

    return new(loop, store, destination, sources, first, last);

    // Every leaf is a private Boolean cell or an exact Boolean constant. A graph of bitwise
    // operations on 0/-1 values is closed over those values and evaluates bitwise in packed form.
    bool MatchCircuit(IrValue value, int depth) {
      if (depth == 0 || value.Type != IrType.I16)
        return false;
      if (proved.Contains(value))
        return true;
      switch (value) {
        case IrConstantInt literal when literal.ZeroExtended is 0 or 0xffff:
          break;
        case IrLoad load when load.Parent == body && !load.IsDeviceRead
            && ElementAt(load.Pointer, counter, first, last) is { } cell
            && cell.Array != destination.Array:
          sources.Add(load, cell);
          break;
        case IrBinary { Op: IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor } binary
            when binary.Parent == body && MatchCircuit(binary.Lhs, depth - 1)
              && MatchCircuit(binary.Rhs, depth - 1):
          break;
        default:
          return false;
      }
      proved.Add(value);
      return true;
    }
  }

  // Every discarded instruction must be part of the store, the induction update or the back edge.
  // In particular, even a dead division or another memory read could raise an observable error.
  private static bool IsClosedBody(CountedLoop loop, IrStore store) {
    var body = loop.Latch;
    var needed = new HashSet<IrInstruction>();
    void Visit(IrValue value) {
      if (value is not IrInstruction instruction || instruction.Parent != body || !needed.Add(instruction))
        return;
      foreach (var operand in instruction.Operands)
        Visit(operand);
    }
    Visit(store);
    Visit(loop.Counter.IncomingFrom(body)!);
    Visit(body.Terminator!);
    return body.Instructions.All(needed.Contains)
      && body.Instructions.All(instruction => instruction.Users.All(user => user.Parent == body || user == loop.Counter));
  }

  // A linear expression stays within its fixed-width range iff both endpoints do. Reject
  // non-affine expressions rather than sampling a few iterations and guessing their stride.
  private static Cell? ElementAt(IrValue pointer, IrPhi counter, int first, int last) {
    if (pointer is not IrGep { BasePtr: var array } gep
        || !Eligible(array, counter.Parent!.Parent!) || gep.ElementType is { } element && element != IrType.I16)
      return null;
    var stride = gep.ElementType is null ? 2 : 1;
    if (Evaluate(gep.ByteOffset, counter, first, last, 16) is not { } address || address.Start % stride != 0)
      return null;
    var delta = address.Start / stride - first;
    if (delta is < -1 or > 1 || first + delta < 0 || last + delta >= Count(array)
        || address.End != (last + delta) * stride)
      return null;
    return new(array, (int)delta);
  }

  private readonly record struct Endpoints(long Start, long End) {
    public bool IsConstant => this.Start == this.End;
  }

  private static Endpoints? Evaluate(IrValue value, IrPhi counter, int first, int last, int depth) {
    if (depth == 0 || value.Type is not { IsInteger: true, Signed: true, Bits: 16 or 32 })
      return null;
    if (value == counter)
      return new(first, last);
    Endpoints? result = value switch {
      IrConstantInt constant => new(CountedLoop.Truncate(constant.Type, constant.Value),
        CountedLoop.Truncate(constant.Type, constant.Value)),
      IrCast { Op: IrCastOp.SExt or IrCastOp.Trunc } cast
        => Evaluate(cast.Value, counter, first, last, depth - 1),
      IrCast { Op: IrCastOp.ZExt } cast
        when Evaluate(cast.Value, counter, first, last, depth - 1) is { Start: >= 0, End: >= 0 } endpoints
        => endpoints,
      IrBinary binary when Evaluate(binary.Lhs, counter, first, last, depth - 1) is { } left
          && Evaluate(binary.Rhs, counter, first, last, depth - 1) is { } right
        => Combine(binary.Op, binary.Type.Bits, left, right),
      _ => null,
    };
    return result is { } n && CountedLoop.Truncate(value.Type, n.Start) == n.Start
      && CountedLoop.Truncate(value.Type, n.End) == n.End ? n : null;
  }

  private static Endpoints? Combine(IrBinaryOp op, int bits, Endpoints left, Endpoints right) => op switch {
    IrBinaryOp.Add => new(left.Start + right.Start, left.End + right.End),
    IrBinaryOp.Sub => new(left.Start - right.Start, left.End - right.End),
    IrBinaryOp.Mul when left.IsConstant || right.IsConstant => new(left.Start * right.Start, left.End * right.End),
    IrBinaryOp.Shl when right.IsConstant && right.Start >= 0 && right.Start < bits
      => new(left.Start << (int)right.Start, left.End << (int)right.Start),
    _ => null,
  };

  private static int Count(IrValue array) => array switch {
    IrGlobalVariable global => global.Count,
    IrAlloca slot => slot.Count,
    _ => 0,
  };

  private static bool Eligible(IrValue array, IrFunction function)
    => Count(array) is >= _WORD_BITS and <= short.MaxValue && (array switch {
      IrGlobalVariable global => function.Module?.OwnsGlobalStorageLayout == true
        && global.ValueType == IrType.I16 && global.IsZeroInitialized
        && !global.HasConstantInitializer && !StorageNarrowing.IsRuntimeName(global.Name)
        && !global.Name.StartsWith(".", StringComparison.Ordinal),
      // The closed native program's prologue zeroes source variables, including their packed
      // replacement. Compiler temporaries, by contrast, have no such initialization contract.
      IrAlloca slot => function.Module?.OwnsFrameStorageLayout == true
        && slot.Allocated == IrType.I16 && slot.IsSourceVariable
        && slot.EnvRole == ClosureEnvRole.None && slot.Parent == function.Entry,
      _ => false,
    });

  private static Layout? ProveLayout(Kernel kernel) {
    var layout = new Layout([], [], []);
    var ranges = new Dictionary<IrFunction, IrRangeAnalysis?>();
    foreach (var array in Arrays(kernel)) {
      foreach (var user in array.Users) {
        if (user is IrCall call && BitsetSubstitution.WholeArrayZero(call, array, Count(array))) {
          layout.ZeroFills.Add((call, array));
          continue;
        }
        if (user is IrGep gep && gep.BasePtr == array) {
          layout.Geps.Add(gep);
          foreach (var access in gep.Users)
            if (!CollectAccess(kernel, layout, ranges, array, gep, access))
              return null;
          continue;
        }
        if (!CollectAccess(kernel, layout, ranges, array, array, user))
          return null;
      }
    }
    return layout;
  }

  private static IEnumerable<IrValue> Arrays(Kernel kernel)
    => kernel.Sources.Values.Select(cell => cell.Array).Prepend(kernel.Destination.Array).Distinct();

  private static bool CollectAccess(Kernel kernel, Layout layout, Dictionary<IrFunction, IrRangeAnalysis?> ranges,
      IrValue array, IrValue pointer, IrInstruction access) {
    if (access == kernel.Store || access is IrLoad source && kernel.Sources.ContainsKey(source))
      return true;
    if (access.Parent?.Parent is not { } fn || access.Parent == kernel.Loop.Latch
        || array is IrAlloca slot && slot.Parent?.Parent != fn)
      return false;
    if (access is not (IrLoad or IrStore))
      return false;
    if (access is IrLoad load && (load.Pointer != pointer || load.Type != IrType.I16 || load.IsDeviceRead)
        || access is IrStore store && (store.Pointer != pointer || store.Value.Type != IrType.I16
          || store.IsPackedMode13Write || store.IsPackedPrivateWrite
          || !BitsetSubstitution.BooleanStore(store, ranges)))
      return false;
    if (ScalarIndex(array, pointer, access, fn, ranges) is not { } index)
      return false;
    layout.Accesses.Add(new(access, array, index));
    return true;
  }

  private static IrValue? ScalarIndex(IrValue array, IrValue pointer, IrInstruction access,
      IrFunction function, Dictionary<IrFunction, IrRangeAnalysis?> ranges) {
    if (pointer == array)
      return new IrConstantInt(IrType.I16, 0);
    if (pointer is not IrGep gep || gep.ElementType is { } element && element != IrType.I16)
      return null;
    IrValue index = gep.ByteOffset;
    if (gep.ElementType is null) {
      // The ordinary lowering uses byte offsets, whereas hand-built IR may use typed GEPs.
      index = index switch {
        IrConstantInt constant when constant.Value >= 0 && constant.Value % 2 == 0
          => new IrConstantInt(constant.Type, constant.Value / 2),
        IrBinary { Op: IrBinaryOp.Mul, Rhs: IrConstantInt { Value: 2 } } multiply => multiply.Lhs,
        IrBinary { Op: IrBinaryOp.Mul, Lhs: IrConstantInt { Value: 2 } } multiply => multiply.Rhs,
        IrBinary { Op: IrBinaryOp.Shl, Rhs: IrConstantInt { Value: 1 } } shift => shift.Lhs,
        _ => null!,
      };
      if (index is null || gep.ByteOffset.Type != IrType.I32)
        return null;
    }
    if (index.Type is not { IsInteger: true, Signed: true, Bits: 16 or 32 })
      return null;
    if (index is IrConstantInt literal)
      return literal.Value >= 0 && literal.Value < Count(array) ? literal : null;
    if (!ranges.TryGetValue(function, out var analysis)) {
      analysis = IrRangeAnalysis.Build(function);
      ranges.Add(function, analysis);
    }
    if (analysis is null)
      return null;
    var range = analysis.RangeAt(index, access.Parent!);
    return !range.IsEmpty && range.Lo >= 0 && range.Hi < Count(array) ? index : null;
  }

  private static IrValue CreatePacked(IrValue original) {
    var count = (Count(original) + _WORD_BITS - 1) / _WORD_BITS;
    return original switch {
      IrGlobalVariable global => new IrGlobalVariable(global.Name, IrType.I16) { Count = count },
      IrAlloca slot => slot.Parent!.InsertBefore(new IrAlloca(IrType.I16) {
        Count = count, Name = slot.Name, IsSourceVariable = true,
      }, slot),
      _ => throw new InvalidOperationException("unrecognized array storage"),
    };
  }

  private static void Rewrite(IrModule module, IrFunction function, Kernel kernel, Layout layout) {
    var packed = Arrays(kernel).ToDictionary(array => array, CreatePacked);
    foreach (var access in layout.Accesses)
      if (access.Instruction is IrLoad load)
        BitsetSubstitution.RewriteLoad(load, packed[access.Array], access.Index);
      else if (access.Instruction is IrStore store)
        BitsetSubstitution.RewriteStore(store, packed[access.Array], access.Index);
    foreach (var (call, array) in layout.ZeroFills)
      BitsetSubstitution.RewriteZeroFill(call, packed[array]);

    var counter = kernel.Loop.Counter;
    var final = new IrConstantInt(counter.Type, kernel.Last + 1);
    foreach (var user in counter.Users.ToList())
      if (!kernel.Loop.Region.Contains(user.Parent!))
        user.ReplaceOperand(counter, final);

    EmitKernel(function, kernel, packed);
    function.RemoveBlock(kernel.Loop.Latch);
    function.RemoveBlock(kernel.Loop.Header);

    foreach (var gep in layout.Geps)
      if (gep.Parent is not null && gep.HasNoUsers)
        gep.EraseFromParent();
    foreach (var (original, replacement) in packed) {
      System.Diagnostics.Debug.Assert(original.HasNoUsers, "every access must be accounted for");
      if (original is IrGlobalVariable global) {
        module.RemoveGlobal(global);
        module.AddGlobal((IrGlobalVariable)replacement);
      } else
        ((IrAlloca)original).EraseFromParent();
    }
  }

  private static void EmitKernel(IrFunction function, Kernel kernel, Dictionary<IrValue, IrValue> packed) {
    var preheader = kernel.Loop.Preheader;
    var jump = (IrBr)preheader.Terminator!;
    var firstWord = kernel.First / _WORD_BITS;
    var lastWord = kernel.Last / _WORD_BITS;
    if (lastWord - firstWord < _UNROLL_WORDS) {
      for (var word = firstWord; word <= lastWord; ++word)
        EmitWord(preheader, jump, kernel, packed, WordIndex(word), Mask(kernel, word));
      jump.Target = kernel.Loop.Exit;
      return;
    }

    var firstFull = (kernel.First + _WORD_BITS - 1) / _WORD_BITS;
    var endFull = (kernel.Last + 1) / _WORD_BITS;
    if (firstWord < firstFull)
      EmitWord(preheader, jump, kernel, packed, WordIndex(firstWord), Mask(kernel, firstWord));

    var header = function.CreateBlock(UniqueLabel(function, kernel.Loop.Header.Label + ".bitplane"));
    var body = function.CreateBlock(UniqueLabel(function, header.Label + ".body"));
    var exit = kernel.Loop.Exit;
    if (lastWord >= endFull) {
      var tail = function.CreateBlock(UniqueLabel(function, header.Label + ".tail"));
      var toExit = tail.Append(new IrBr(exit));
      EmitWord(tail, toExit, kernel, packed, WordIndex(lastWord), Mask(kernel, lastWord));
      exit = tail;
    }

    var index = header.AppendPhi(new IrPhi(IrType.I32));
    index.AddIncoming(WordIndex(firstFull), preheader);
    var test = header.Append(new IrCmp(IrCmpPred.Slt, index, WordIndex(endFull)));
    header.Append(new IrCondBr(test, body, exit));
    var back = body.Append(new IrBr(header));
    EmitWord(body, back, kernel, packed, index, 0xffff);
    var next = body.InsertBefore(new IrBinary(IrBinaryOp.Add, index, WordIndex(1)), back);
    index.AddIncoming(next, body);
    jump.Target = header;
  }

  private static string UniqueLabel(IrFunction function, string stem) {
    var name = stem;
    for (var ordinal = 1; function.Blocks.Any(block => block.Label == name); ++ordinal)
      name = $"{stem}.{ordinal}";
    return name;
  }

  private static int Mask(Kernel kernel, int word) {
    var lo = Math.Max(0, kernel.First - word * _WORD_BITS);
    var hi = Math.Min(_WORD_BITS - 1, kernel.Last - word * _WORD_BITS);
    return ((1 << (hi - lo + 1)) - 1) << lo;
  }

  private static void EmitWord(IrBasicBlock block, IrInstruction anchor, Kernel kernel,
      Dictionary<IrValue, IrValue> packed, IrValue word, int mask) {
    var emitted = new Dictionary<IrValue, IrValue>();
    var result = EmitCircuit(kernel.Store.Value);
    IrValue EmitCircuit(IrValue value) {
      if (emitted.TryGetValue(value, out var existing))
        return existing;
      var translated = value switch {
        IrConstantInt literal => Constant((int)literal.ZeroExtended),
        IrLoad load => ReadCell(kernel.Sources[load]),
        IrBinary binary => block.InsertBefore(
          new IrBinary(binary.Op, EmitCircuit(binary.Lhs), EmitCircuit(binary.Rhs)), anchor),
        _ => throw new InvalidOperationException("unproved Boolean circuit"),
      };
      emitted.Add(value, translated);
      return translated;
    }
    IrValue ReadCell(Cell cell) => ReadPlane(block, anchor, packed[cell.Array], word, cell.Delta);
    var target = Address(block, anchor, packed[kernel.Destination.Array], word);
    if (mask != 0xffff) {
      var old = block.InsertBefore(new IrLoad(IrType.I16, target), anchor);
      var keep = block.InsertBefore(new IrBinary(IrBinaryOp.And, old, Constant(0xffff ^ mask)), anchor);
      var update = block.InsertBefore(new IrBinary(IrBinaryOp.And, result, Constant(mask)), anchor);
      result = block.InsertBefore(new IrBinary(IrBinaryOp.Or, keep, update), anchor);
    }
    block.InsertBefore(new IrStore(result, target), anchor);
  }

  private static IrValue ReadPlane(IrBasicBlock block, IrInstruction anchor, IrValue packed,
      IrValue word, int delta) {
    IrValue Read(IrValue at) => at is IrConstantInt c && (c.Value < 0 || c.Value >= Count(packed))
      ? Constant(0) : block.InsertBefore(new IrLoad(IrType.I16, Address(block, anchor, packed, at)), anchor);
    var current = Read(word);
    if (delta == 0)
      return current;
    // LSB is the lowest cell. At a partial edge a missing adjacent word contributes no live bit.
    // In the full-word loop, ElementAt's bound proves that both words are in storage.
    IrValue adjacent = word is IrConstantInt constant ? WordIndex((int)constant.Value + delta)
      : block.InsertBefore(new IrBinary(IrBinaryOp.Add, word, WordIndex(delta)), anchor);
    var primary = block.InsertBefore(new IrBinary(delta < 0 ? IrBinaryOp.Shl : IrBinaryOp.LShr,
      current, Constant(1)), anchor);
    var carry = block.InsertBefore(new IrBinary(delta < 0 ? IrBinaryOp.LShr : IrBinaryOp.Shl,
      Read(adjacent), Constant(_WORD_BITS - 1)), anchor);
    return block.InsertBefore(new IrBinary(IrBinaryOp.Or, primary, carry), anchor);
  }

  private static IrValue Address(IrBasicBlock block, IrInstruction anchor, IrValue array, IrValue word)
    => word is IrConstantInt { IsZero: true } ? array
      : block.InsertBefore(new IrGep(array, word, IrType.I16), anchor);

  private static IrConstantInt WordIndex(int value) => new(IrType.I32, value);
  private static IrConstantInt Constant(int value) => new(IrType.I16, value);
}
