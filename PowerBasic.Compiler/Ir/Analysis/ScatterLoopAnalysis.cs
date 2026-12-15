using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>O0259: identify a counted dword scatter whose only unknown dependence is the index
/// stream. The emitter must establish its in-bounds, injective mapping before writing anything.</summary>
internal static class ScatterLoopAnalysis {

  private const int _MIN_TRIPS = 32;
  private const int _MAX_ELEMENTS = int.MaxValue / 4;

  internal sealed record Candidate(IrPhi Counter, IrValue Indices, IrValue Source, IrValue Destination,
      int Start, int Trips, int DestinationCount) {
    public int VectorTrips => this.Trips & ~15;
  }

  public static Candidate? Match(IrFunction function, IrBasicBlock preheader, IrBasicBlock header) {
    if (function.HasErrorHandler || function.HasInlineAsm || header.Instructions.Count != 3
        || header.Instructions[0] is not IrPhi counter || !counter.Type.Equals(IrType.I32)
        || counter.IncomingFrom(preheader) is not IrConstantInt
        || CountedLoop.Match(function, header) is not { } loop || loop.Preheader != preheader
        || loop.Region.Count != 2 || !loop.RunsItsFullCount(function)
        || loop.Latch.Terminator is not IrBr { Target: var back } || back != header
        || header.Terminator is not IrCondBr { IfTrue: var body } || body != loop.Latch
        || loop.Test.Users.Any(user => user != header.Terminator)
        || loop.Test.Pred is not (IrCmpPred.Slt or IrCmpPred.Sle)
        || !loop.TryConstantProgression(out var start, out var step) || step.Value != 1
        || start.Value < 0 || start.Value > _MAX_ELEMENTS
        || loop.Trips < _MIN_TRIPS || loop.Trips > _MAX_ELEMENTS - start.Value)
      return null;

    var taken = function.AddressTakenBlocks();
    if (taken.Contains(header) || taken.Contains(body))
      return null;
    if (body.Instructions.OfType<IrStore>().ToList() is not [{ IsPackedMode13Write: false } store]
        || store.Value is not IrLoad { IsDeviceRead: false } value || !value.Type.Equals(IrType.I32)
        || IndexOf(store.Pointer) is not IrLoad { IsDeviceRead: false } index || !index.Type.Equals(IrType.I32)
        || !ReferenceEquals(IndexOf(value.Pointer), counter) || !ReferenceEquals(IndexOf(index.Pointer), counter)
        || body.Instructions.OfType<IrLoad>().Count() != 2
        || counter.IncomingFrom(body) is not IrBinary next
        || !ContainsOnlyCopy(body, counter, store, next))
      return null;

    var destination = ((IrGep)store.Pointer).BasePtr;
    var source = ((IrGep)value.Pointer).BasePtr;
    var indices = ((IrGep)index.Pointer).BasePtr;
    var end = start.Value + loop.Trips;
    if (Capacity(function, destination) is not { } destinationCount
        || Capacity(function, source) is not { } sourceCount || sourceCount < end
        || Capacity(function, indices) is not { } indexCount || indexCount < end
        || IrAliasAnalysis.MayAlias(store.Pointer, IrType.I32, value.Pointer, IrType.I32)
        || IrAliasAnalysis.MayAlias(store.Pointer, IrType.I32, index.Pointer, IrType.I32)
        || IrAliasAnalysis.MayAlias(value.Pointer, IrType.I32, index.Pointer, IrType.I32))
      return null;

    return new(counter, indices, source, destination, (int)start.Value, (int)loop.Trips, destinationCount);
  }

  private static IrValue? IndexOf(IrValue pointer) {
    if (pointer is not IrGep gep || gep.BasePtr.Type.IsFarPointer)
      return null;
    if (IrType.I32.Equals(gep.ElementType) && gep.ByteOffset.Type.Equals(IrType.I32))
      return gep.ByteOffset;
    if (gep.ElementType is not null || gep.ByteOffset is not IrBinary binary || !binary.Type.Equals(IrType.I32))
      return null;
    if (binary.Op == IrBinaryOp.Shl && binary.Rhs is IrConstantInt { Value: 2 })
      return binary.Lhs;
    if (binary.Op != IrBinaryOp.Mul)
      return null;
    return binary.Rhs is IrConstantInt { Value: 4 } ? binary.Lhs
      : binary.Lhs is IrConstantInt { Value: 4 } ? binary.Rhs : null;
  }

  private static int? Capacity(IrFunction function, IrValue root) {
    var count = root switch {
      IrGlobalVariable global when global.ValueType.Equals(IrType.I32) => global.Count,
      IrAlloca alloca when alloca.Parent == function.Blocks[0] && alloca.Allocated.Equals(IrType.I32) => alloca.Count,
      _ => 0,
    };
    return count is > 0 and <= _MAX_ELEMENTS ? count : null;
  }

  /// <summary>No other instruction may observe a partially updated destination or escape the loop.</summary>
  private static bool ContainsOnlyCopy(IrBasicBlock body, IrPhi counter, IrStore store, IrBinary next) {
    var needed = new HashSet<IrInstruction>();
    void Visit(IrValue value) {
      if (value is not IrInstruction instruction || instruction.Parent != body || !needed.Add(instruction))
        return;
      foreach (var operand in instruction.Operands)
        Visit(operand);
    }
    Visit(store);
    Visit(next);
    return body.Instructions.All(instruction => instruction is IrBr
      || needed.Contains(instruction) && instruction is (IrStore or IrLoad or IrGep or IrBinary)
      && instruction.Users.All(user => user.Parent == body || instruction == next && user == counter));
  }
}
