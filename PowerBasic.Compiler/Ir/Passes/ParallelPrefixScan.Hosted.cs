using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

public static partial class ParallelPrefixScan {
  private sealed record HostedScan(CountedLoop Loop, IrValue Input, long InputOffset,
    IrValue Output, long OutputOffset, int Width, int Operator);

  /// <summary>Versions proven contiguous scans for the opt-in hosted C/LLVM runtime.</summary>
  public static int RunHosted(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var changed = 0;
    foreach (var fn in module.Functions.Where(fn => !fn.IsDeclaration).ToList()) {
      if (fn.HasErrorHandler || fn.HasInlineAsm)
        continue;
      foreach (var header in fn.Blocks.ToList()) {
        if (TryHostedScan(fn, header) is not { } scan)
          continue;
        ApplyHostedScan(module, scan);
        ++changed;
      }
    }
    return changed;
  }

  private static HostedScan? TryHostedScan(IrFunction fn, IrBasicBlock header) {
    if (CountedLoop.Match(fn, header) is not { } loop
        || loop.Trips < ParallelLoopVersioning.MinimumTrips || loop.Region.Count != 2
        || loop.Header.Phis.Count() != 1 || loop.Header.Instructions.Count != 3
        || loop.Header.Terminator is not IrCondBr branch || !ReferenceEquals(branch.IfTrue, loop.Latch)
        || loop.Latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, header)
        || loop.Preheader.Terminator is not IrBr enter || !ReferenceEquals(enter.Target, header)
        || loop.Exit.Phis.Any(phi => phi.IncomingFrom(header) is not null)
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary next
        || !ReferenceEquals(next.Parent, loop.Latch))
      return null;

    // No alternative entry into the iteration body and no observable SSA live-outs.
    if (fn.Blocks.Any(block => !ReferenceEquals(block, header)
          && block.Terminator is { } term && term.Successors.Contains(loop.Latch))
        || loop.Region.SelectMany(block => block.Instructions)
          .Any(inst => inst.Users.Any(user => user.Parent is not { } parent || !loop.Region.Contains(parent))))
      return null;

    if (IrLoopDependenceAnalysis.Analyze(fn, header) is not { IsComplete: true } facts
        || facts.Accesses.Count != 3 || facts.Dependences.Count != 1)
      return null;
    var edge = facts.Dependences[0];
    if (edge is not { Kind: IrDependenceKind.Flow, Direction: IrDependenceDirection.Less, Distance: 1 }
        || edge.Source.Instruction is not IrStore store || edge.Sink.Instruction is not IrLoad previous
        || store.Value is not IrBinary update || !IsAssociativeInteger(update)
        || !ReferenceEquals(store.Parent, loop.Latch) || !ReferenceEquals(previous.Parent, loop.Latch)
        || !ReferenceEquals(update.Parent, loop.Latch) || previous.IsDeviceRead)
      return null;

    var other = ReferenceEquals(update.Lhs, previous) ? update.Rhs
      : ReferenceEquals(update.Rhs, previous) ? update.Lhs : null;
    if (other is not IrLoad input || ReferenceEquals(input, previous) || input.IsDeviceRead
        || !ReferenceEquals(input.Parent, loop.Latch)
        || !previous.Type.SameStorage(update.Type) || !input.Type.SameStorage(update.Type)
        || update.Type.Bits is not (8 or 16 or 32 or 64))
      return null;

    if (!HasOnlyScanInstructions(loop, next, previous, input, update, store))
      return null;

    var width = update.Type.Bits / 8;
    var inputAccess = facts.Accesses.Single(access => ReferenceEquals(access.Instruction, input));
    if (!TrySlice(loop, inputAccess, width, false, out var src, out var srcOffset)
        || !TrySlice(loop, edge.Source, width, true, out var dst, out var dstOffset)
        || !TrySlice(loop, edge.Sink, width, false, out var seed, out var seedOffset)
        || ReferenceEquals(src, dst) || !ReferenceEquals(seed, dst) || seedOffset != dstOffset - width)
      return null;

    var op = update.Op switch {
      IrBinaryOp.Add => 0, IrBinaryOp.Mul => 1, IrBinaryOp.And => 2,
      IrBinaryOp.Or => 3, IrBinaryOp.Xor => 4,
      _ => throw new InvalidOperationException("unsupported scan operator"),
    };
    return new(loop, src, srcOffset, dst, dstOffset, width, op);
  }

  private static bool HasOnlyScanInstructions(CountedLoop loop, IrBinary next, IrLoad previous,
      IrLoad input, IrBinary update, IrStore store) {
    var allowed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) {
      next, previous, input, update, store,
    };
    // O0172 proves these address expressions affine and wrap-free.
    void AddAddress(IrValue value) {
      if (value is not IrInstruction instruction || !ReferenceEquals(instruction.Parent, loop.Latch)
          || !allowed.Add(instruction))
        return;
      foreach (var operand in instruction.Operands)
        AddAddress(operand);
    }
    AddAddress(previous.Pointer);
    AddAddress(input.Pointer);
    AddAddress(store.Pointer);
    return loop.Latch.Instructions.All(inst => inst.IsTerminator || allowed.Contains(inst));
  }

  private static bool TrySlice(CountedLoop loop, IrLoopMemoryAccess access, int width, bool needsSeed,
      out IrValue root, out long offset) {
    if (!IrLoopDependenceAnalysis.TryGetContiguousSlice(loop, access, out root, out offset)
        || !Equals(root.Type, IrType.Ptr))
      return false;
    var count = root switch {
      IrGlobalVariable global when !global.HasConstantInitializer
        && global.ValueType.SameStorage(access.AccessType) => global.Count,
      IrAlloca local when local.Allocated.SameStorage(access.AccessType) => local.Count,
      _ => 0,
    };
    return offset >= (needsSeed ? width : 0) && offset % width == 0
      && offset / width <= count - loop.Trips;
  }

  private static void ApplyHostedScan(IrModule module, HostedScan scan) {
    var loop = scan.Loop;
    var guard = module.FindFunction("rt_parallel_should_run") ?? module.AddFunction(new IrFunction(
      "rt_parallel_should_run", IrType.I32, [new IrArgument(IrType.I64, 0, "trips")]));
    var runtime = module.FindFunction("rt_parallel_scan") ?? module.AddFunction(new IrFunction(
      "rt_parallel_scan", IrType.Void, [
        new IrArgument(IrType.Ptr, 0, "input"), new IrArgument(IrType.Ptr, 1, "output"),
        new IrArgument(IrType.I64, 2, "trips"), new IrArgument(IrType.I32, 3, "width"),
        new IrArgument(IrType.I32, 4, "op"),
      ]));
    var preheader = loop.Preheader;
    preheader.Terminator!.EraseFromParent();
    var trips = new IrConstantInt(IrType.I64, loop.Trips);
    var should = preheader.Append(new IrCall(IrType.I32, guard, [trips]));
    var condition = preheader.Append(new IrCmp(IrCmpPred.Ne, should, new IrConstantInt(IrType.I32, 0)));
    var parallel = preheader.Parent!.CreateBlock(loop.Header.Label + ".scan.parallel");
    preheader.Append(new IrCondBr(condition, parallel, loop.Header));

    var input = parallel.Append(new IrGep(scan.Input, new IrConstantInt(IrType.I64, scan.InputOffset)));
    var output = parallel.Append(new IrGep(scan.Output, new IrConstantInt(IrType.I64, scan.OutputOffset)));
    parallel.Append(new IrCall(IrType.Void, runtime, [
      input, output, trips, new IrConstantInt(IrType.I32, scan.Width),
      new IrConstantInt(IrType.I32, scan.Operator),
    ]));
    parallel.Append(new IrBr(loop.Exit));
  }
}
