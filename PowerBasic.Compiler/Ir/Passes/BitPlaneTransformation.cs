using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0155: lowers a private Boolean array loop to packed word Boolean operations.</summary>
public static class BitPlaneTransformation {

  private const int _WORD_BITS = 16;
  // Bound compile time and straight-line code growth; larger loops retain their original representation.
  private const int _MAX_WORDS = 64;

  private sealed record Cell(IrGlobalVariable Array, int Delta);
  private sealed record Kernel(CountedLoop Loop, IrStore Store, IrLoad LeftLoad, IrLoad RightLoad,
    Cell Destination, Cell Left, Cell Right, IrBinaryOp Operation, int First, int Last);
  private sealed record ScalarAccess(IrInstruction Instruction, IrGlobalVariable Array, IrValue Index);
  private sealed record Layout(List<ScalarAccess> Accesses, List<IrGep> Geps,
    List<(IrCall Call, IrGlobalVariable Array)> ZeroFills);

  /// <summary>Transforms qualifying loops; the returned count is the number of loops replaced.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    if (!module.OwnsGlobalStorageLayout || module.ProcedureLoweringDeclines.Count != 0
        || module.Functions.Any(fn => fn.HasErrorHandler || fn.HasInlineAsm))
      return 0;

    var changed = 0;
    foreach (var function in module.Functions)
      foreach (var header in function.Blocks.ToList())
        if (header.Parent == function && Match(function, header) is { } kernel
            && ProveLayout(kernel) is { } layout) {
          Rewrite(module, function, kernel, layout);
          ++changed;
        }
    return changed;
  }

  private static Kernel? Match(IrFunction function, IrBasicBlock header) {
    if (header.Instructions.Count != 3
        || header.Terminator is not IrCondBr { Condition: IrCmp { Pred: IrCmpPred.Slt or IrCmpPred.Sle } test } branch
        || test.Lhs is not IrPhi { Type: { Signed: true, Bits: 16 or 32 } } counter
        || test.Rhs is not IrConstantInt limit
        || limit.Value is < 0 or > short.MaxValue - 1
        || counter.IncomingBlocks.Count != 2
        || !counter.Operands.OfType<IrConstantInt>().Any(c => c.Value is >= 0 and < short.MaxValue)
        || CountedLoop.Match(function, header) is not { } loop
        || loop.Region.Count != 2 || loop.Latch != branch.IfTrue
        || loop.Latch.Predecessors.Count() != 1
        || loop.Preheader.Terminator is not IrBr
        || !loop.TryConstantProgression(out var start, out var step) || step.Value != 1
        || start.Value < 0 || loop.Trips < _WORD_BITS || loop.Trips > _MAX_WORDS * _WORD_BITS
        || start.Value + loop.Trips > short.MaxValue
        || loop.Exit.Phis.Any() || test.Users.Any(user => user != branch)
        || function.AddressTakenBlocks().Overlaps(loop.Region))
      return null;

    var first = (int)start.Value;
    var last = first + (int)loop.Trips - 1;
    if (last / _WORD_BITS - first / _WORD_BITS + 1 > _MAX_WORDS)
      return null;
    var body = loop.Latch;
    if (body.Instructions.OfType<IrStore>().ToList() is not
          [{ Value: IrBinary { Op: IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor } operation } store]
        || operation.Lhs is not IrLoad left || operation.Rhs is not IrLoad right
        || store.Value.Type != IrType.I16 || left.Type != IrType.I16 || right.Type != IrType.I16
        || operation.Parent != body || left.Parent != body || right.Parent != body
        || ElementAt(store.Pointer, counter, first, last) is not { Delta: 0 } destination
        || ElementAt(left.Pointer, counter, first, last) is not { } a
        || ElementAt(right.Pointer, counter, first, last) is not { } b
        || destination.Array == a.Array || destination.Array == b.Array
        || !IsClosedBody(loop, store))
      return null;

    return new(loop, store, left, right, destination, a, b, operation.Op, first, last);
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

  // Check every iteration of the bounded loop, including the arithmetic width of its index
  // expression. Sampling a few iterations would not prove affine indexing or rule out wraparound.
  private static Cell? ElementAt(IrValue pointer, IrPhi counter, int first, int last) {
    if (pointer is not IrGep { BasePtr: IrGlobalVariable array } gep
        || !Eligible(array) || gep.ElementType is { } element && element != IrType.I16)
      return null;
    var stride = gep.ElementType is null ? 2 : 1;
    if (Evaluate(gep.ByteOffset, counter, first, 16) is not { } initial || initial % stride != 0)
      return null;
    var delta = initial / stride - first;
    if (delta is < -1 or > 1 || first + delta < 0 || last + delta >= array.Count)
      return null;
    for (var i = first + 1; i <= last; ++i)
      if (Evaluate(gep.ByteOffset, counter, i, 16) != (i + delta) * stride)
        return null;
    return new(array, (int)delta);
  }

  private static long? Evaluate(IrValue value, IrPhi counter, int index, int depth) {
    if (depth == 0 || value.Type is not { IsInteger: true, Signed: true, Bits: 16 or 32 })
      return null;
    if (value == counter)
      return index;
    long? result = value switch {
      IrConstantInt constant => CountedLoop.Truncate(constant.Type, constant.Value),
      IrCast { Op: IrCastOp.SExt } cast => Evaluate(cast.Value, counter, index, depth - 1),
      IrBinary binary when Evaluate(binary.Lhs, counter, index, depth - 1) is { } left
          && Evaluate(binary.Rhs, counter, index, depth - 1) is { } right => binary.Op switch {
        IrBinaryOp.Add => left + right,
        IrBinaryOp.Sub => left - right,
        IrBinaryOp.Mul => left * right,
        IrBinaryOp.Shl when right is >= 0 and < 32 => left << (int)right,
        _ => null,
      },
      _ => null,
    };
    return result is { } n && CountedLoop.Truncate(value.Type, n) == n ? n : null;
  }

  private static bool Eligible(IrGlobalVariable array)
    => array.ValueType == IrType.I16 && array.Count is >= _WORD_BITS and <= short.MaxValue
       && array.IsZeroInitialized && !array.HasConstantInitializer
       && !array.Name.StartsWith("rt_", StringComparison.Ordinal)
       && !array.Name.StartsWith("rt.", StringComparison.Ordinal)
       && !array.Name.StartsWith(".", StringComparison.Ordinal);

  private static Layout? ProveLayout(Kernel kernel) {
    var layout = new Layout([], [], []);
    var ranges = new Dictionary<IrFunction, IrRangeAnalysis?>();
    foreach (var array in Arrays(kernel)) {
      foreach (var user in array.Users) {
        if (user is IrCall call && BitsetSubstitution.WholeArrayZero(call, array)) {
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

  private static IEnumerable<IrGlobalVariable> Arrays(Kernel kernel)
    => new[] { kernel.Destination.Array, kernel.Left.Array, kernel.Right.Array }.Distinct();

  private static bool CollectAccess(Kernel kernel, Layout layout, Dictionary<IrFunction, IrRangeAnalysis?> ranges,
      IrGlobalVariable array, IrValue pointer, IrInstruction access) {
    if (access == kernel.Store || access == kernel.LeftLoad || access == kernel.RightLoad)
      return true;
    if (access.Parent?.Parent is not { } fn || access.Parent == kernel.Loop.Latch)
      return false;
    if (access is not IrLoad { Type: { } } && access is not IrStore)
      return false;
    if (access is IrLoad load && (load.Pointer != pointer || load.Type != IrType.I16)
        || access is IrStore store && (store.Pointer != pointer || store.Value.Type != IrType.I16
          || !BitsetSubstitution.BooleanStore(store, ranges)))
      return false;
    if (ScalarIndex(array, pointer, access, fn, ranges) is not { } index)
      return false;
    layout.Accesses.Add(new(access, array, index));
    return true;
  }

  private static IrValue? ScalarIndex(IrGlobalVariable array, IrValue pointer, IrInstruction access,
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
      return literal.Value >= 0 && literal.Value < array.Count ? literal : null;
    if (!ranges.TryGetValue(function, out var analysis)) {
      analysis = IrRangeAnalysis.Build(function);
      ranges.Add(function, analysis);
    }
    if (analysis is null)
      return null;
    var range = analysis.RangeAt(index, access.Parent!);
    return !range.IsEmpty && range.Lo >= 0 && range.Hi < array.Count ? index : null;
  }

  private static void Rewrite(IrModule module, IrFunction function, Kernel kernel, Layout layout) {
    var packed = Arrays(kernel).ToDictionary(array => array, array => new IrGlobalVariable(array.Name, IrType.I16) {
      Count = (array.Count + _WORD_BITS - 1) / _WORD_BITS,
      IsZeroInitialized = true,
    });
    foreach (var access in layout.Accesses)
      if (access.Instruction is IrLoad load)
        BitsetSubstitution.RewriteLoad(load, packed[access.Array], access.Index);
      else if (access.Instruction is IrStore store)
        BitsetSubstitution.RewriteStore(store, packed[access.Array], access.Index);
    foreach (var (call, array) in layout.ZeroFills)
      BitsetSubstitution.RewriteZeroFill(call, packed[array]);

    var block = kernel.Loop.Preheader;
    var jump = (IrBr)block.Terminator!;
    for (var word = kernel.First / _WORD_BITS; word <= kernel.Last / _WORD_BITS; ++word)
      EmitWord(block, jump, kernel, packed, word);

    var counter = kernel.Loop.Counter;
    var final = new IrConstantInt(counter.Type, kernel.Last + 1);
    foreach (var user in counter.Users.ToList())
      if (!kernel.Loop.Region.Contains(user.Parent!))
        user.ReplaceOperand(counter, final);
    jump.Target = kernel.Loop.Exit;
    function.RemoveBlock(kernel.Loop.Latch);
    function.RemoveBlock(kernel.Loop.Header);

    foreach (var gep in layout.Geps)
      if (gep.Parent is not null && gep.HasNoUsers)
        gep.EraseFromParent();
    foreach (var (original, replacement) in packed) {
      System.Diagnostics.Debug.Assert(original.HasNoUsers, "every access must be accounted for");
      module.RemoveGlobal(original);
      module.AddGlobal(replacement);
    }
  }

  private static void EmitWord(IrBasicBlock block, IrInstruction anchor, Kernel kernel,
      Dictionary<IrGlobalVariable, IrGlobalVariable> packed, int word) {
    var left = ReadPlane(block, anchor, packed[kernel.Left.Array], word, kernel.Left.Delta);
    var right = ReadPlane(block, anchor, packed[kernel.Right.Array], word, kernel.Right.Delta);
    IrValue result = block.InsertBefore(new IrBinary(kernel.Operation, left, right), anchor);
    var target = Address(block, anchor, packed[kernel.Destination.Array], word);

    var lo = Math.Max(0, kernel.First - word * _WORD_BITS);
    var hi = Math.Min(_WORD_BITS - 1, kernel.Last - word * _WORD_BITS);
    var mask = ((1 << (hi - lo + 1)) - 1) << lo;
    if (mask != 0xffff) {
      var old = block.InsertBefore(new IrLoad(IrType.I16, target), anchor);
      var keep = block.InsertBefore(new IrBinary(IrBinaryOp.And, old, Constant(0xffff ^ mask)), anchor);
      var update = block.InsertBefore(new IrBinary(IrBinaryOp.And, result, Constant(mask)), anchor);
      result = block.InsertBefore(new IrBinary(IrBinaryOp.Or, keep, update), anchor);
    }
    block.InsertBefore(new IrStore(result, target), anchor);
  }

  private static IrValue ReadPlane(IrBasicBlock block, IrInstruction anchor, IrGlobalVariable packed,
      int word, int delta) {
    IrValue Read(int at) => at < 0 || at >= packed.Count ? Constant(0)
      : block.InsertBefore(new IrLoad(IrType.I16, Address(block, anchor, packed, at)), anchor);
    var current = Read(word);
    if (delta == 0)
      return current;
    // LSB is the lowest cell. At a partial edge a missing adjacent word contributes no live bit:
    // ElementAt already proved every requested source cell lies inside its array.
    var primary = block.InsertBefore(new IrBinary(delta < 0 ? IrBinaryOp.Shl : IrBinaryOp.LShr,
      current, Constant(1)), anchor);
    var carry = block.InsertBefore(new IrBinary(delta < 0 ? IrBinaryOp.LShr : IrBinaryOp.Shl,
      Read(word + delta), Constant(_WORD_BITS - 1)), anchor);
    return block.InsertBefore(new IrBinary(IrBinaryOp.Or, primary, carry), anchor);
  }

  private static IrValue Address(IrBasicBlock block, IrInstruction anchor, IrGlobalVariable array, int word)
    => word == 0 ? array
      : block.InsertBefore(new IrGep(array, new IrConstantInt(IrType.I32, word), IrType.I16), anchor);

  private static IrConstantInt Constant(int value) => new(IrType.I16, value);
}
