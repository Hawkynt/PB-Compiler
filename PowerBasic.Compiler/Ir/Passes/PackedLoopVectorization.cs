using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// pb36 R4 auto-vectorisation: a counted loop <c>FOR i = lo TO hi : c(i) = a(i) OP b(i) : NEXT</c> over
/// 16-bit elements becomes one call to a packed kernel (<c>rt_packed16_add</c> and its siblings), which
/// the DOS runtime emits with the widest SIMD the target declares - AVX-512, AVX2, SSE2 or MMX - and a
/// scalar tail. OP is + - AND OR XOR or *, each of which the packed unit computes per 16-bit lane with
/// the same wrap-around as the scalar instruction, so the result is identical to the loop's.
///
/// <para>
/// This is the direct emitter's vectoriser moved to where the loop is visible: a counted loop in SSA,
/// after inlining and propagation have exposed it, rather than a FOR statement in the syntax tree. The
/// recognised shape is deliberately narrow, and every uncertainty keeps the loop:
/// </para>
/// <list type="bullet">
/// <item>the header holds only the counter's phi and its compare against a constant limit, entered from
/// a single preheader with a constant start, and the body is one block that branches back;</item>
/// <item>the body stores exactly once, loads at most twice, calls nothing, and computes nothing else
/// but the element offsets - so an overflow or bounds check, which is a branch, keeps the loop;</item>
/// <item>every element address is a byte offset off an alloca or a global - near memory - that steps by
/// exactly two bytes per iteration.</item>
/// </list>
/// <para>
/// A destination that is also a source is fine: every lane is read before it is written, at the same
/// index, just as in the loop. The pass only runs where the native back end has asked for it with a
/// vector width, because the kernels are a fact about the DOS runtime and nothing else.
/// </para>
/// <para>
/// O0308: under <c>$ERROR OVERFLOW</c> an add or subtract carries a signed-overflow test whose failing
/// side raises Error 6, which the packed unit cannot do per lane. Such a loop is kept whole and put
/// behind a checked kernel (<c>rt_packed16_add_checked</c>): it scans the elements once, read-only,
/// for any overflow, and only if there is none computes them packed and answers 0. Otherwise it
/// answers 1 having written nothing, and the original loop runs and raises at the element it always
/// did. The scan is a second pass over the arrays, so it is only paid where the vectors win it back:
/// at least 32 elements and two whole vectors.
/// </para>
/// </summary>
public static class PackedLoopVectorization {

  /// <summary>Loops shorter than this stay scalar, as they did in the direct emitter.</summary>
  private const int MinimumTrip = 8;

  /// <summary>Rewrites qualifying loops of <paramref name="function"/>; returns how many.</summary>
  public static int Run(IrFunction function, int vectorBytes) {
    ArgumentNullException.ThrowIfNull(function);
    if (vectorBytes < 8 || function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm
        || function.Module is not { } module)
      return 0;
    var made = 0;
    foreach (var header in function.Blocks.ToList())
      if (ReferenceEquals(header.Parent, function) && TryRewrite(module, function, header, vectorBytes))
        ++made;
    return made;
  }

  /// <summary>The preflight scan is a second walk over the arrays; below this many elements it does not pay.</summary>
  private const int MinimumCheckedTrip = 32;

  private static bool TryRewrite(IrModule module, IrFunction function, IrBasicBlock header, int vectorBytes) {
    if (MatchReduction(function, header) is { } reduction)
      return reduction.Trip >= Math.Max(MinimumTrip, vectorBytes / 2) && RewriteReduction(module, reduction);
    if (MatchChecked(function, header) is { } checkedLoop)
      return checkedLoop.Trip >= Math.Max(MinimumCheckedTrip, vectorBytes) && RewriteChecked(module, checkedLoop);
    if (Match(function, header) is not { } loop || loop.Trip < Math.Max(MinimumTrip, vectorBytes / loop.ElementBytes))
      return false;

    if (loop.Limit is not null)
      return RewriteRuntime(module, function, header, loop, Math.Max(MinimumTrip, vectorBytes / loop.ElementBytes));

    var kernel = module.FindFunction(loop.Kernel) ?? module.AddFunction(new IrFunction(loop.Kernel, IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "c"), new IrArgument(IrType.Ptr, 1, "a"),
       new IrArgument(loop.Scalar is null ? IrType.Ptr : IrType.I16, 2, "b"),
       new IrArgument(IrType.I16, 3, "n")]));
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    IrValue Start(IrValue basePtr, long offset) {
      var address = new IrGep(basePtr, new IrConstantInt(IrType.I32, offset));
      preheader.InsertBefore(address, jump);
      return address;
    }
    var destination = Start(loop.C.Base, loop.C.Offset);
    var left = Start(loop.A.Base, loop.A.Offset);
    var right = loop.Scalar ?? Start(loop.B!.Base, loop.B!.Offset);
    preheader.InsertBefore(new IrCall(IrType.Void, kernel,
      [destination, left, right, new IrConstantInt(IrType.I16, loop.Trip)]), jump);

    // leave by the exit, carrying the counter's final value to anyone who reads it after the loop
    var exitValue = new IrConstantInt(loop.Counter.Type, loop.ExitValue);
    foreach (var phi in loop.Exit.Phis.ToList())
      if (phi.IncomingFrom(header) is { } incoming) {
        phi.RemoveIncoming(header);
        phi.AddIncoming(ReferenceEquals(incoming, loop.Counter) ? exitValue : incoming, preheader);
      }
    foreach (var user in loop.Counter.Users.ToList())
      if (!ReferenceEquals(user.Parent, header) && !ReferenceEquals(user.Parent, loop.Body))
        for (var i = 0; i < user.Operands.Count; ++i)
          if (ReferenceEquals(user.Operands[i], loop.Counter))
            user.SetOperand(i, exitValue);
    ((IrBr)jump).Target = loop.Exit;

    function.RemoveBlock(loop.Body);
    function.RemoveBlock(header);
    return true;
  }

  private sealed record Element(IrValue Base, long Offset);

  private sealed record Loop(IrBasicBlock Preheader, IrBasicBlock Body, IrBasicBlock Exit, IrPhi Counter,
    long Trip, long ExitValue, string Kernel, Element C, Element A, Element? B, int ElementBytes, IrValue? Scalar,
    long Start, IrValue? Limit, bool Inclusive);

  private static Loop? Match(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || header.Instructions.Count != 3
        || header.Instructions[0] is not IrPhi counter || !ReferenceEquals(header.Instructions[1], compare)
        || counter.Type is not { IsInteger: true, Signed: true, Bits: 16 }
        || !ReferenceEquals(compare.Lhs, counter) || compare.Rhs.Type != counter.Type
        || compare.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt))
      return null;
    var body = branch.IfTrue;
    var exit = branch.IfFalse;
    if (ReferenceEquals(body, header) || ReferenceEquals(exit, header) || ReferenceEquals(body, exit)
        || body.Terminator is not IrBr { Target: var back } || !ReferenceEquals(back, header)
        || body.Predecessors.Count() != 1 || function.AddressTakenBlocks().Contains(body)
        || function.AddressTakenBlocks().Contains(header))
      return null;
    var predecessors = header.Predecessors.ToList();
    if (predecessors.Count != 2 || counter.IncomingBlocks.Count != 2)
      return null;
    var preheader = predecessors.Single(p => !ReferenceEquals(p, body));
    if (preheader.Terminator is not IrBr
        || counter.IncomingFrom(preheader) is not IrConstantInt { Value: var start }
        || counter.IncomingFrom(body) is not IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } next
        || !ReferenceEquals(next.Lhs, counter) || !ReferenceEquals(next.Parent, body))
      return null;

    // the trip, in the loop's own signed 16-bit arithmetic; a limit at the top of the range would make
    // the BASIC loop wrap rather than end, and that is not this pass's to reason about
    var inclusive = compare.Pred == IrCmpPred.Sle;
    var runtimeLimit = compare.Rhs is IrConstantInt ? null : compare.Rhs;
    if (runtimeLimit is not null && (exit.Predecessors.Count() != 1
        || runtimeLimit is IrInstruction def && (ReferenceEquals(def.Parent, header)
          || ReferenceEquals(def.Parent, body))))
      return null;
    var last = compare.Rhs is IrConstantInt constant
      ? constant.Value - (inclusive ? 0 : 1) : short.MaxValue - 1L;
    if (last >= short.MaxValue || start < short.MinValue || start > short.MaxValue)
      return null;
    var trip = last - start + 1;
    if (runtimeLimit is not null)
      trip = Math.Min(trip, short.MaxValue);
    if (trip <= 0 || trip > short.MaxValue)
      return null;

    // the body: one store of OP applied to at most two loads, nothing else but address arithmetic
    var stores = body.Instructions.OfType<IrStore>().ToList();
    if (stores is not [var store] || store.IsPackedMode13Write || MatchOperation(store.Value) is not { } operation
        || operation.Left is not IrLoad left || left.IsDeviceRead
        || !ReferenceEquals(left.Parent, body)
        || body.Instructions.Any(i => i is IrCall or IrPhi || i.IsTerminator && i is not IrBr))
      return null;
    var kernel = operation.Kernel;
    foreach (var instruction in body.Instructions) {
      if (ReferenceEquals(instruction, store) || instruction is IrBr)
        continue;
      if (instruction is not (IrLoad or IrBinary or IrCast or IrGep or IrCmp or IrSelect)
          || !IrEffects.ForInstruction(instruction).CanDiscard)
        return null;
      // nothing computed in the loop may be read after it
      if (instruction.Users.Any(user => !ReferenceEquals(user.Parent, body) && !ReferenceEquals(user, counter)))
        return null;
    }
    var right = operation.Right as IrLoad;
    var arrayRight = right is not null && ReferenceEquals(right.Parent, body);
    if (body.Instructions.OfType<IrLoad>().Any(load => !ReferenceEquals(load, left)
          && !(arrayRight && ReferenceEquals(load, right)))
        || !left.Type.SameStorage(operation.Type) || !operation.Right.Type.SameStorage(operation.Type)
        || right?.IsDeviceRead == true)
      return null;
    var elementBytes = operation.Type.Bits / 8;
    // For a runtime bound, first establish the start and stride, then cap the guarded range
    // by the declared objects. A second proof below covers every possible packed iteration.
    var proofTrips = runtimeLimit is null ? trip : 1;
    if (ElementAt(store.Pointer, counter, start, proofTrips, elementBytes) is not { } c
        || ElementAt(left.Pointer, counter, start, proofTrips, elementBytes) is not { } a)
      return null;
    trip = Math.Min(trip, Math.Min(Available(c, elementBytes), Available(a, elementBytes)));
    Element? b = null;
    IrValue? scalar = null;
    if (arrayRight) {
      b = ElementAt(right!.Pointer, counter, start, proofTrips, elementBytes);
      if (b is null)
        return null;
      trip = Math.Min(trip, Available(b, elementBytes));
    } else {
      // An SSA value defined before the loop is stable even if the original variable is mutable.
      if (elementBytes != 2 || operation.IsSelection || operation.Right is not (IrConstantInt or IrArgument)
          && !(operation.Right is IrInstruction { Parent: { } definition }
            && !ReferenceEquals(definition, header) && !ReferenceEquals(definition, body)))
        return null;
      scalar = operation.Right;
      kernel += "_scalar";
    }
    if (trip <= 0 || runtimeLimit is null && trip != proofTrips
        || ElementAt(store.Pointer, counter, start, trip, elementBytes) is null
        || ElementAt(left.Pointer, counter, start, trip, elementBytes) is null
        || arrayRight && ElementAt(right!.Pointer, counter, start, trip, elementBytes) is null
        || !Independent(c, a, trip * elementBytes) || b is not null && !Independent(c, b, trip * elementBytes)
        || compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;

    return new(preheader, body, exit, counter, trip, last + 1, kernel, c, a, b, elementBytes, scalar,
      start, runtimeLimit, inclusive);
  }

  private static bool RewriteRuntime(IrModule module, IrFunction function, IrBasicBlock header, Loop loop,
      int minimumTrip) {
    var limit = loop.Limit!;
    var type = loop.Counter.Type;
    var packed = function.CreateBlock(header.Label + ".packed");
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    var adjustment = loop.Inclusive ? 1 : 0;
    var lower = new IrConstantInt(type, loop.Start + minimumTrip - adjustment);
    var upper = new IrConstantInt(type, loop.Start + loop.Trip - adjustment);
    var enough = preheader.InsertBefore(new IrCmp(IrCmpPred.Sge, limit, lower), jump);
    var fits = preheader.InsertBefore(new IrCmp(IrCmpPred.Sle, limit, upper), jump);
    var safe = preheader.InsertBefore(new IrBinary(IrBinaryOp.And, enough, fits), jump);
    jump.EraseFromParent();
    preheader.Append(new IrCondBr(safe, packed, header));

    IrValue Start(Element element) => packed.Append(new IrGep(element.Base,
      new IrConstantInt(IrType.I32, element.Offset)));
    var count = packed.Append(new IrBinary(IrBinaryOp.Sub, limit,
      new IrConstantInt(type, loop.Start - adjustment)));
    IrValue final = loop.Inclusive
      ? packed.Append(new IrBinary(IrBinaryOp.Add, limit, new IrConstantInt(type, 1))) : limit;
    var kernel = module.FindFunction(loop.Kernel) ?? module.AddFunction(new IrFunction(loop.Kernel, IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "c"), new IrArgument(IrType.Ptr, 1, "a"),
       new IrArgument(loop.Scalar is null ? IrType.Ptr : IrType.I16, 2, "b"),
       new IrArgument(IrType.I16, 3, "n")]));
    packed.Append(new IrCall(IrType.Void, kernel, [Start(loop.C), Start(loop.A),
      loop.Scalar ?? Start(loop.B!), count]));
    packed.Append(new IrBr(loop.Exit));

    // The guard leaves the original loop intact, including zero trips and out-of-range behavior.
    var oldPhis = loop.Exit.Phis.ToList();
    foreach (var phi in oldPhis)
      if (phi.IncomingFrom(header) is { } incoming)
        phi.AddIncoming(ReferenceEquals(incoming, loop.Counter) ? final : incoming, packed);
    var live = loop.Counter.Users.Where(user => !ReferenceEquals(user.Parent, header)
      && !ReferenceEquals(user.Parent, loop.Body) && !(user is IrPhi phi && oldPhis.Contains(phi))).ToList();
    if (live.Count > 0) {
      var merged = loop.Exit.AppendPhi(new IrPhi(type));
      merged.AddIncoming(loop.Counter, header);
      merged.AddIncoming(final, packed);
      foreach (var user in live)
        user.ReplaceOperand(loop.Counter, merged);
    }
    return true;
  }

  private static long Available(Element element, int elementBytes) {
    var size = element.Base switch {
      IrGlobalVariable { Bytes: { } bytes } => bytes.LongLength,
      IrGlobalVariable global => (long)(IrAliasAnalysis.StorageBytes(global.ValueType) ?? 0) * global.Count,
      IrAlloca alloca => (long)(IrAliasAnalysis.StorageBytes(alloca.Allocated) ?? 0) * alloca.Count,
      _ => 0,
    };
    return element.Offset < 0 || element.Offset > size ? 0 : (size - element.Offset) / elementBytes;
  }

  private sealed record Operation(IrValue Left, IrValue Right, IrType Type, string Kernel, bool IsSelection = false);

  private static Operation? MatchOperation(IrValue value) {
    if (value is IrBinary { Type: { IsInteger: true, Bits: 8 or 16 or 32 } } binary
        && KernelFor(binary.Op, binary.Type.Bits) is { } kernel)
      return new(binary.Lhs, binary.Rhs, binary.Type, kernel);
    // BASIC promotes byte arithmetic before truncating to byte storage. The low bits of these
    // wrap operations are independent of sign/zero extension, so recognize the narrow lane.
    if (value is IrCast { Op: IrCastOp.Trunc, Type: { IsInteger: true, Bits: 8 },
          Value: IrBinary wide } truncation && KernelFor(wide.Op, 8) is { } narrowKernel
        && ByteLoad(wide.Lhs) is { } narrowLeft && ByteLoad(wide.Rhs) is { } narrowRight)
      return new(narrowLeft, narrowRight, truncation.Type, narrowKernel);
    // PB unchecked BYTE +/- is normally lowered through the x87, not an integer
    // promotion. IntegerRecovery intentionally only handles signed conversions.
    // Two unsigned bytes have an exact integral sum/difference in [-255, 510],
    // so the rounding store (a signed word followed by its low byte on x86)
    // has precisely the packed operation's modular result, including underflow.
    if (value is IrCast { Op: IrCastOp.FPToUIRound, Type: { IsInteger: true, Signed: false, Bits: 8 },
          Value: IrBinary { Op: IrBinaryOp.FAdd or IrBinaryOp.FSub, Type.IsIeeeFloat: true } floating } rounded
        && UnsignedByteFloatLoad(floating.Lhs) is { } floatLeft
        && UnsignedByteFloatLoad(floating.Rhs) is { } floatRight)
      return new(floatLeft, floatRight, rounded.Type,
        floating.Op == IrBinaryOp.FAdd ? "rt_packed8_add" : "rt_packed8_sub");
    if (value is not IrSelect { Type: { IsInteger: true, Signed: true, Bits: 16 },
          Condition: IrCmp compare } select
        || compare.Pred is not (IrCmpPred.Sgt or IrCmpPred.Sge or IrCmpPred.Slt or IrCmpPred.Sle)
        || compare.Lhs.Type != select.Type || compare.Rhs.Type != select.Type)
      return null;
    var forward = ReferenceEquals(select.IfTrue, compare.Lhs) && ReferenceEquals(select.IfFalse, compare.Rhs);
    var reverse = ReferenceEquals(select.IfTrue, compare.Rhs) && ReferenceEquals(select.IfFalse, compare.Lhs);
    if (!forward && !reverse)
      return null;
    var maximum = forward == (compare.Pred is IrCmpPred.Sgt or IrCmpPred.Sge);
    return new(compare.Lhs, compare.Rhs, select.Type, maximum ? "rt_packed16_max" : "rt_packed16_min", true);
  }

  private static IrLoad? ByteLoad(IrValue value) => value switch {
    IrLoad { Type: { IsInteger: true, Bits: 8 } } load => load,
    IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt,
      Value: IrLoad { Type: { IsInteger: true, Bits: 8 } } load } => load,
    _ => null,
  };

  private static IrLoad? UnsignedByteFloatLoad(IrValue value) => value switch {
    IrCast { Op: IrCastOp.UIToFP, Type.IsIeeeFloat: true,
      Value: IrLoad { Type: { IsInteger: true, Signed: false, Bits: 8 } } load } => load,
    IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc, Type.IsIeeeFloat: true } precision
      => UnsignedByteFloatLoad(precision.Value),
    _ => null,
  };

  private sealed record Reduction(IrBasicBlock Preheader, IrBasicBlock Header, IrBasicBlock Body,
    IrBasicBlock Exit, IrPhi Counter, IrPhi Accumulator, IrValue Seed, long Trip, long ExitValue,
    string Kernel, Element Source);

  private static Reduction? MatchReduction(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || header.Instructions.Count != 4 || header.Phis.Count() != 2
        || compare.Lhs is not IrPhi { Type: { IsInteger: true, Bits: 16 } } counter
        || !ReferenceEquals(counter.Parent, header)
        || compare.Rhs is not IrConstantInt { Value: var limit }
        || compare.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt)
        || compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;
    var accumulator = header.Phis.Single(phi => !ReferenceEquals(phi, counter));
    var body = branch.IfTrue;
    var exit = branch.IfFalse;
    if (accumulator.Type is not { IsInteger: true, Bits: 16 }
        || ReferenceEquals(body, header) || ReferenceEquals(exit, header) || ReferenceEquals(body, exit)
        || body.Terminator is not IrBr { Target: var back } || !ReferenceEquals(back, header)
        || body.Predecessors.Count() != 1 || function.AddressTakenBlocks().Contains(body)
        || function.AddressTakenBlocks().Contains(header))
      return null;
    var predecessors = header.Predecessors.ToList();
    if (predecessors.Count != 2 || !predecessors.Contains(body)
        || counter.IncomingBlocks.Count != 2 || accumulator.IncomingBlocks.Count != 2)
      return null;
    var preheader = predecessors.Single(p => !ReferenceEquals(p, body));
    if (preheader.Terminator is not IrBr
        || counter.IncomingFrom(preheader) is not IrConstantInt { Value: var start }
        || counter.IncomingFrom(body) is not IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } next
        || !ReferenceEquals(next.Lhs, counter) || !ReferenceEquals(next.Parent, body)
        || accumulator.IncomingFrom(preheader) is not { } seed
        || accumulator.IncomingFrom(body) is not IrBinary operation || !ReferenceEquals(operation.Parent, body)
        || operation.Op is not (IrBinaryOp.Add or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor))
      return null;
    var last = compare.Pred == IrCmpPred.Sle ? limit : limit - 1;
    var trip = last - start + 1;
    if (last >= short.MaxValue || trip <= 0 || trip > short.MaxValue)
      return null;

    var other = ReferenceEquals(operation.Lhs, accumulator) ? operation.Rhs
      : ReferenceEquals(operation.Rhs, accumulator) ? operation.Lhs : null;
    if (other is not IrLoad load || load.IsDeviceRead || !ReferenceEquals(load.Parent, body)
        || load.Type != accumulator.Type || operation.Type != accumulator.Type
        || ElementAt(load.Pointer, counter, start, trip) is not { } source || Available(source, 2) < trip)
      return null;
    foreach (var instruction in body.Instructions) {
      if (instruction is IrBr)
        continue;
      if (instruction is not (IrLoad or IrBinary or IrCast or IrGep)
          || !IrEffects.ForInstruction(instruction).CanDiscard
          || instruction is IrLoad && !ReferenceEquals(instruction, load)
          || instruction.Users.Any(user => !ReferenceEquals(user.Parent, body)
            && !ReferenceEquals(user, counter) && !ReferenceEquals(user, accumulator)))
        return null;
    }
    if (accumulator.Users.Any(user => ReferenceEquals(user.Parent, body) && !ReferenceEquals(user, operation)
        || ReferenceEquals(user.Parent, header)))
      return null;
    return new(preheader, header, body, exit, counter, accumulator, seed, trip, last + 1,
      KernelFor(operation.Op, 16)! + "_reduce", source);
  }

  private static bool RewriteReduction(IrModule module, Reduction loop) {
    var kernel = module.FindFunction(loop.Kernel) ?? module.AddFunction(new IrFunction(loop.Kernel, loop.Accumulator.Type,
      [new IrArgument(IrType.Ptr, 0, "a"), new IrArgument(loop.Accumulator.Type, 1, "seed"),
       new IrArgument(IrType.I16, 2, "n")]));
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    var source = preheader.InsertBefore(new IrGep(loop.Source.Base,
      new IrConstantInt(IrType.I32, loop.Source.Offset)), jump);
    var result = preheader.InsertBefore(new IrCall(loop.Accumulator.Type, kernel,
      [source, loop.Seed, new IrConstantInt(IrType.I16, loop.Trip)]), jump);
    var exitValue = new IrConstantInt(loop.Counter.Type, loop.ExitValue);
    foreach (var phi in loop.Exit.Phis.ToList())
      if (phi.IncomingFrom(loop.Header) is { } incoming) {
        phi.RemoveIncoming(loop.Header);
        phi.AddIncoming(ReferenceEquals(incoming, loop.Counter) ? exitValue
          : ReferenceEquals(incoming, loop.Accumulator) ? result : incoming, preheader);
      }
    loop.Counter.ReplaceAllUsesWith(exitValue);
    loop.Accumulator.ReplaceAllUsesWith(result);
    ((IrBr)jump).Target = loop.Exit;
    loop.Header.Parent!.RemoveBlock(loop.Body);
    loop.Header.Parent!.RemoveBlock(loop.Header);
    return true;
  }

  private sealed record CheckedLoop(IrBasicBlock Preheader, IrBasicBlock Header, IrBasicBlock Exit,
    long Trip, string Kernel, Element C, Element A, Element B);

  /// <summary>
  /// The <c>$ERROR OVERFLOW</c> shape: header, a body that computes <c>a OP b</c> and its signed-overflow
  /// test, a trap block that raises Error 6 and rejoins, and a latch that stores and steps.
  /// </summary>
  private static CheckedLoop? MatchChecked(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || header.Instructions.Count != 3
        || header.Instructions[0] is not IrPhi counter || !ReferenceEquals(header.Instructions[1], compare)
        || counter.Type is not { IsInteger: true, Bits: 16 }
        || !ReferenceEquals(compare.Lhs, counter) || compare.Rhs is not IrConstantInt { Value: var limit }
        || compare.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt))
      return null;
    var body = branch.IfTrue;
    var exit = branch.IfFalse;
    if (body.Terminator is not IrCondBr { Condition: IrCmp overflow } test
        || body.Predecessors.Count() != 1)
      return null;
    var trap = test.IfTrue;
    var latch = test.IfFalse;
    if (IrRaise.Code(trap) != 6
        || latch.Terminator is not IrBr { Target: var back } || !ReferenceEquals(back, header)
        || latch.Instructions.Count != 3 || latch.Instructions[0] is not IrStore store
        || latch.Instructions[1] is not IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } next
        || !ReferenceEquals(next.Lhs, counter))
      return null;
    var blocks = new[] { header, body, trap, latch };
    var addressTaken = function.AddressTakenBlocks();
    if (blocks.Any(addressTaken.Contains) || blocks.Distinct().Count() != 4 || blocks.Contains(exit))
      return null;
    var predecessors = header.Predecessors.ToList();
    if (predecessors.Count != 2 || !predecessors.Contains(latch))
      return null;
    var preheader = predecessors.Single(p => !ReferenceEquals(p, latch));
    if (preheader.Terminator is not IrBr || counter.IncomingFrom(preheader) is not IrConstantInt { Value: var start }
        || !ReferenceEquals(counter.IncomingFrom(latch), next))
      return null;
    // the counter's final value would need a phi at the exit; only a loop whose counter dies qualifies
    if (counter.Users.Any(user => !blocks.Contains(user.Parent!)))
      return null;

    var last = compare.Pred == IrCmpPred.Sle ? limit : limit - 1;
    if (last >= short.MaxValue)
      return null;
    var trip = last - start + 1;
    if (trip <= 0 || trip > short.MaxValue)
      return null;

    if (store.Value is not IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub, Type: { IsInteger: true, Bits: 16 } } operation
        || !ReferenceEquals(operation.Parent, body)
        || operation.Lhs is not IrLoad left || operation.Rhs is not IrLoad right
        || !IsSignedOverflowTest(overflow, operation))
      return null;
    foreach (var instruction in body.Instructions) {
      if (instruction is IrCondBr)
        continue;
      if (instruction is not (IrLoad or IrBinary or IrCast or IrGep or IrCmp)
          || !IrEffects.ForInstruction(instruction).CanDiscard)
        return null;
      if (instruction.Users.Any(user => !ReferenceEquals(user.Parent, body) && !ReferenceEquals(user, store)
            && !ReferenceEquals(user.Parent, latch)))
        return null;
    }
    if (body.Instructions.OfType<IrLoad>().Any(load => !ReferenceEquals(load, left) && !ReferenceEquals(load, right)))
      return null;
    if (ElementAt(store.Pointer, counter, start, trip) is not { } c
        || ElementAt(left.Pointer, counter, start, trip) is not { } a
        || ElementAt(right.Pointer, counter, start, trip) is not { } b
        || Available(c, 2) < trip || Available(a, 2) < trip || Available(b, 2) < trip
        || !Independent(c, a, trip * 2) || !Independent(c, b, trip * 2))
      return null;
    var kernel = operation.Op == IrBinaryOp.Add ? "rt_packed16_add_checked" : "rt_packed16_sub_checked";
    return new(preheader, header, exit, trip, kernel, c, a, b);
  }

  /// <summary>
  /// Whether <paramref name="test"/> is exactly the lowering's signed-overflow test of
  /// <paramref name="operation"/>: <c>(NOT (a XOR b) AND (s XOR a)) &lt; 0</c> for a sum,
  /// <c>((a XOR b) AND (a XOR s)) &lt; 0</c> for a difference. Anything else is a check the preflight
  /// does not model, and the loop keeps it.
  /// </summary>
  private static bool IsSignedOverflowTest(IrCmp test, IrBinary operation) {
    if (test is not { Pred: IrCmpPred.Slt, Rhs: IrConstantInt { Value: 0 }, Lhs: IrBinary { Op: IrBinaryOp.And } both })
      return false;
    var (a, b, s) = (operation.Lhs, operation.Rhs, (IrValue)operation);
    bool IsXor(IrValue v, IrValue x, IrValue y) => v is IrBinary { Op: IrBinaryOp.Xor } xor
      && ((ReferenceEquals(xor.Lhs, x) && ReferenceEquals(xor.Rhs, y)) || (ReferenceEquals(xor.Lhs, y) && ReferenceEquals(xor.Rhs, x)));
    bool IsNotXor(IrValue v, IrValue x, IrValue y) => v is IrBinary { Op: IrBinaryOp.Xor, Rhs: IrConstantInt { Value: -1 } } not
      && IsXor(not.Lhs, x, y);
    return operation.Op == IrBinaryOp.Add
      ? (IsNotXor(both.Lhs, a, b) && IsXor(both.Rhs, s, a)) || (IsNotXor(both.Rhs, a, b) && IsXor(both.Lhs, s, a))
      : (IsXor(both.Lhs, a, b) && IsXor(both.Rhs, a, s)) || (IsXor(both.Rhs, a, b) && IsXor(both.Lhs, a, s));
  }

  /// <summary>Puts the loop behind the checked kernel: 0 means done packed, anything else runs the loop.</summary>
  private static bool RewriteChecked(IrModule module, CheckedLoop loop) {
    var kernel = module.FindFunction(loop.Kernel) ?? module.AddFunction(new IrFunction(loop.Kernel, IrType.I16,
      [new IrArgument(IrType.Ptr, 0, "c"), new IrArgument(IrType.Ptr, 1, "a"),
       new IrArgument(IrType.Ptr, 2, "b"), new IrArgument(IrType.I16, 3, "n")]));
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    IrValue Start(IrValue basePtr, long offset)
      => preheader.InsertBefore(new IrGep(basePtr, new IrConstantInt(IrType.I32, offset)), jump);
    var destination = Start(loop.C.Base, loop.C.Offset);
    var left = Start(loop.A.Base, loop.A.Offset);
    var right = Start(loop.B.Base, loop.B.Offset);
    var answer = preheader.InsertBefore(new IrCall(IrType.I16, kernel,
      [destination, left, right, new IrConstantInt(IrType.I16, loop.Trip)]), jump);
    var done = preheader.InsertBefore(new IrCmp(IrCmpPred.Eq, answer, new IrConstantInt(IrType.I16, 0)), jump);
    // the exit gains the preheader as a predecessor, carrying whatever the header would have handed it
    foreach (var phi in loop.Exit.Phis.ToList())
      if (phi.IncomingFrom(loop.Header) is { } incoming)
        phi.AddIncoming(incoming, preheader);
    jump.EraseFromParent();
    preheader.Append(new IrCondBr(done, loop.Exit, loop.Header));
    return true;
  }

  /// <summary>The 16-bit lane kernel, shared with the extended-vector legalizer.</summary>
  internal static string? KernelFor(IrBinaryOp op) => KernelFor(op, 16);

  private static string? KernelFor(IrBinaryOp op, int bits) {
    var suffix = op switch {
      IrBinaryOp.Add => "add",
      IrBinaryOp.Sub => "sub",
      IrBinaryOp.And => "and",
      IrBinaryOp.Or => "or",
      IrBinaryOp.Xor => "xor",
      IrBinaryOp.Mul when bits == 16 => "mul",
      _ => null,
    };
    return suffix is null ? null : $"rt_packed{bits}_{suffix}";
  }

  // Shifted overlapping slices have a loop-carried dependency; exactly in-place lanes do not.
  private static bool Independent(Element destination, Element source, long length)
    => !ReferenceEquals(destination.Base, source.Base) || destination.Offset == source.Offset
       || destination.Offset + length <= source.Offset || source.Offset + length <= destination.Offset;

  /// <summary>Proves the first byte offset and exact stride over the entire iteration range.</summary>
  private static Element? ElementAt(IrValue pointer, IrPhi counter, long start, long trips, int elementBytes = 2) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr is not (IrAlloca or IrGlobalVariable)
        || gep.BasePtr.Type.IsFarPointer
        || !IrLoopDependenceAnalysis.TryAffineOffset(counter, gep.ByteOffset, start, trips,
          out var first, out var stride) || stride != elementBytes)
      return null;
    return new(gep.BasePtr, first);
  }
}
