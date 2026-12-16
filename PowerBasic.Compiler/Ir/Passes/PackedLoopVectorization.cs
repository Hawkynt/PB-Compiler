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
    var lanes = vectorBytes / 2;
    if (MatchChecked(function, header) is { } checkedLoop)
      return checkedLoop.Trip >= Math.Max(MinimumCheckedTrip, 2 * lanes) && RewriteChecked(module, checkedLoop);
    if (Match(function, header) is not { } loop)
      return false;
    var minimumLanes = loop.Kernel.StartsWith("rt_packed8_", StringComparison.Ordinal) ? Math.Min(vectorBytes, 16) : lanes;
    if (loop.Trip < Math.Max(MinimumTrip, minimumLanes))
      return false;

    var kernel = module.FindFunction(loop.Kernel) ?? module.AddFunction(new IrFunction(loop.Kernel, IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "c"), new IrArgument(IrType.Ptr, 1, "a"),
       new IrArgument(IrType.Ptr, 2, "b"), new IrArgument(IrType.I16, 3, "n")]));
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    IrValue Start(IrValue basePtr, long offset) {
      var address = new IrGep(basePtr, new IrConstantInt(IrType.I32, offset));
      preheader.InsertBefore(address, jump);
      return address;
    }
    var destination = Start(loop.C.Base, loop.C.Offset);
    var left = Start(loop.A.Base, loop.A.Offset);
    var right = Start(loop.B.Base, loop.B.Offset);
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
    long Trip, long ExitValue, string Kernel, Element C, Element A, Element B);

  private static Loop? Match(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || header.Instructions.Count != 3
        || header.Instructions[0] is not IrPhi counter || !ReferenceEquals(header.Instructions[1], compare)
        || counter.Type is not { IsInteger: true, Bits: 16 }
        || !ReferenceEquals(compare.Lhs, counter) || compare.Rhs is not IrConstantInt { Value: var limit }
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
    var last = compare.Pred == IrCmpPred.Sle ? limit : limit - 1;
    if (last >= short.MaxValue)
      return null;
    var trip = last - start + 1;
    if (trip <= 0 || trip > short.MaxValue)
      return null;

    // the body: one store of OP applied to at most two loads, nothing else but address arithmetic
    var stores = body.Instructions.OfType<IrStore>().ToList();
    if (stores is not [var store]
        || body.Instructions.Any(i => i is IrCall or IrPhi || i.IsTerminator && i is not IrBr))
      return null;
    var elementBytes = store.Value.Type == IrType.U8 ? 1 : 2;
    string kernel;
    IrLoad left, right;
    if (elementBytes == 1) {
      if (MatchByteOperation(store.Value) is not { } match)
        return null;
      (kernel, left, right) = match;
    } else {
      if (store.Value is not IrBinary { Type: { IsInteger: true, Bits: 16 } } operation
          || KernelFor(operation.Op) is not { } wordKernel
          || operation.Lhs is not IrLoad wordLeft || operation.Rhs is not IrLoad wordRight
          || wordLeft.Type.Bits != 16 || wordRight.Type.Bits != 16)
        return null;
      (kernel, left, right) = (wordKernel, wordLeft, wordRight);
    }
    foreach (var instruction in body.Instructions) {
      if (ReferenceEquals(instruction, store) || instruction is IrBr)
        continue;
      if (instruction is not (IrLoad or IrBinary or IrCast or IrGep))
        return null;
      // nothing computed in the loop may be read after it
      if (instruction.Users.Any(user => !ReferenceEquals(user.Parent, body) && !ReferenceEquals(user, counter)))
        return null;
    }
    if (body.Instructions.OfType<IrLoad>().Any(load => !ReferenceEquals(load, left) && !ReferenceEquals(load, right)))
      return null;
    if (ElementAt(store.Pointer, counter, start, elementBytes, trip) is not { } c
        || ElementAt(left.Pointer, counter, start, elementBytes, trip) is not { } a
        || ElementAt(right.Pointer, counter, start, elementBytes, trip) is not { } b)
      return null;
    if (elementBytes == 1 && (!IsSafeByteRegion(c, trip) || !IsSafeByteRegion(a, trip)
        || !IsSafeByteRegion(b, trip) || OverlapsAtDifferentOffset(c, a, trip)
        || OverlapsAtDifferentOffset(c, b, trip)))
      return null;
    // the counter itself may be read after the loop, and nothing else from the header
    if (compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;

    return new(preheader, body, exit, counter, trip, last + 1, kernel, c, a, b);
  }

  // Match only the lane expressions implemented by the runtime. In particular, do not infer
  // a non-wrapping sum from the range of an already truncated result.
  private static (string Kernel, IrLoad Left, IrLoad Right)? MatchByteOperation(IrValue value) {
    IrValue lhs, rhs;
    bool subtract;
    if (value is IrCast { Op: IrCastOp.FPToUIRound or IrCastOp.FPToSIRound,
          Value: IrBinary { Op: IrBinaryOp.FAdd or IrBinaryOp.FSub } floating }) {
      // PB promotes even BYTE +/- to floating point. The closing unsigned store keeps the
      // low byte of an integer-valued result. Only recognize exact integer-to-float leaves:
      // each is at most 255, so every intermediate sum/difference fits even binary32 exactly.
      if (IntegerFloatLeaf(floating.Lhs) is not { } l || IntegerFloatLeaf(floating.Rhs) is not { } r)
        return null;
      (lhs, rhs, subtract) = (l, r, floating.Op == IrBinaryOp.FSub);
    } else {
      while (value is IrCast { Op: IrCastOp.Trunc, Type.Bits: >= 8 } trunc)
        value = trunc.Value;
      if (value is not IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub, Type: { IsInteger: true, Bits: >= 8 } } operation)
        return null;
      (lhs, rhs, subtract) = (operation.Lhs, operation.Rhs, operation.Op == IrBinaryOp.Sub);
    }

    if (!subtract && HalfByteLoad(lhs) is { } halfLeft && HalfByteLoad(rhs) is { } halfRight) {
      var leftRange = ValueRange.OfType(halfLeft.Type).Divide(ValueRange.Of(2));
      var rightRange = ValueRange.OfType(halfRight.Type).Divide(ValueRange.Of(2));
      var sum = leftRange.Add(rightRange);
      if (sum.Lo >= 0 && sum.Hi <= byte.MaxValue)
        return ("rt_packed8_half_add", halfLeft, halfRight);
    }
    if (ByteLoad(lhs) is not { } left || ByteLoad(rhs) is not { } right)
      return null;
    return (subtract ? "rt_packed8_sub_wide" : "rt_packed8_add_wide", left, right);
  }

  private static IrValue? IntegerFloatLeaf(IrValue value) {
    while (value is IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc } resize)
      value = resize.Value;
    if (value is not IrCast { Op: IrCastOp.UIToFP or IrCastOp.SIToFP } conversion)
      return null;
    // SIToFP from an actual eight-bit value would interpret its high bit as a sign.
    // Halves are at most 127 and may be interpreted either way.
    if (conversion.Op == IrCastOp.SIToFP && conversion.Value.Type.Bits == 8
        && HalfByteLoad(conversion.Value) is null)
      return null;
    return conversion.Value;
  }

  private static IrLoad? ByteLoad(IrValue value) {
    while (value is IrCast { Op: IrCastOp.ZExt } extension)
      value = extension.Value;
    return value is IrLoad { Type: { IsUnsigned: true, Bits: 8 } } load ? load : null;
  }

  private static IrLoad? HalfByteLoad(IrValue value) {
    while (value is IrCast { Op: IrCastOp.ZExt or IrCastOp.Trunc } cast && cast.Type.Bits >= 8)
      value = cast.Value;
    if (value is not IrBinary { Rhs: IrConstantInt constant } half)
      return null;
    if (half.Op is IrBinaryOp.UDiv or IrBinaryOp.SDiv && constant.Value == 2
        && (half.Op == IrBinaryOp.UDiv || half.Type.Bits > 8))
      return ByteLoad(half.Lhs);
    if (constant.Value != 1)
      return null;
    if (half.Op == IrBinaryOp.LShr || half.Op == IrBinaryOp.AShr && half.Type.Bits > 8) {
      if (ByteLoad(half.Lhs) is { } load)
        return load;
      // VerifiedArithmeticLowering's signed division by two: (x + ((x >> sign) & 1)) >> 1.
      // A zero-extended byte cannot have a set sign bit, so the bias is zero.
      if (half.Lhs is IrBinary { Op: IrBinaryOp.Add } add && ByteLoad(add.Lhs) is { } biased
          && add.Rhs is IrBinary { Op: IrBinaryOp.And, Rhs: IrConstantInt { Value: 1 } } mask
          && mask.Lhs is IrBinary { Op: IrBinaryOp.AShr, Rhs: IrConstantInt sign } shift
          && ReferenceEquals(shift.Lhs, add.Lhs) && shift.Type.Bits > 8 && sign.Value == shift.Type.Bits - 1)
        return biased;
    }
    return null;
  }

  private static bool IsSafeByteRegion(Element element, long trip) {
    // Distinct storage objects are disjoint only if the entire access stays inside them.
    var count = element.Base switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: 8 } } alloca => alloca.Count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: 8 }, Bytes: null } global => global.Count,
      _ => 0,
    };
    return element.Offset >= 0 && element.Offset <= Math.Min(65536, count) - trip;
  }

  private static bool OverlapsAtDifferentOffset(Element destination, Element source, long trip)
    => ReferenceEquals(destination.Base, source.Base) && destination.Offset != source.Offset
       && Math.Abs(destination.Offset - source.Offset) < trip;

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
      if (instruction is not (IrLoad or IrBinary or IrCast or IrGep or IrCmp))
        return null;
      if (instruction.Users.Any(user => !ReferenceEquals(user.Parent, body) && !ReferenceEquals(user, store)
            && !ReferenceEquals(user.Parent, latch)))
        return null;
    }
    if (body.Instructions.OfType<IrLoad>().Any(load => !ReferenceEquals(load, left) && !ReferenceEquals(load, right)))
      return null;
    if (ElementAt(store.Pointer, counter, start) is not { } c
        || ElementAt(left.Pointer, counter, start) is not { } a
        || ElementAt(right.Pointer, counter, start) is not { } b)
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

  internal static string? KernelFor(IrBinaryOp op) => op switch {
    IrBinaryOp.Add => "rt_packed16_add",
    IrBinaryOp.Sub => "rt_packed16_sub",
    IrBinaryOp.And => "rt_packed16_and",
    IrBinaryOp.Or => "rt_packed16_or",
    IrBinaryOp.Xor => "rt_packed16_xor",
    IrBinaryOp.Mul => "rt_packed16_mul",
    _ => null,
  };

  /// <summary>
  /// The base and first byte offset of an element address that steps two bytes per iteration: a
  /// byte-offset GEP off an alloca or a global whose offset is an affine function of the counter.
  /// </summary>
  private static Element? ElementAt(IrValue pointer, IrPhi counter, long start, int stride = 2, long trip = 0) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr is not (IrAlloca or IrGlobalVariable)
        || gep.BasePtr.Type.IsFarPointer)
      return null;
    if (Evaluate(gep.ByteOffset, counter, start) is not { } first
        || Evaluate(gep.ByteOffset, counter, start + 1) is not { } second
        || Evaluate(gep.ByteOffset, counter, start + 2) is not { } third
        || second - first != stride || third - second != stride
        || stride == 1 && OffsetRange(gep.ByteOffset, counter, new(start, start + trip - 1)) is null)
      return null;
    return new(gep.BasePtr, first);
  }

  // A byte-loop address must be affine throughout the trip, not merely at its first
  // three samples. Prove that every intermediate offset is representable without wrapping.
  private static ValueRange? OffsetRange(IrValue value, IrPhi counter, ValueRange indices) {
    ValueRange range;
    switch (value) {
      case IrConstantInt constant:
        range = ValueRange.Of(constant.Value);
        break;
      case IrPhi phi when ReferenceEquals(phi, counter):
        range = indices;
        break;
      case IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast
          when OffsetRange(cast.Value, counter, indices) is { } operand:
        // Zero/sign extension must preserve the mathematical value as well as fit its result type.
        if (cast.Op == IrCastOp.ZExt && operand.Lo < 0
            || cast.Op == IrCastOp.SExt && operand.Hi >= (1L << (cast.Value.Type.Bits - 1)))
          return null;
        range = operand;
        break;
      case IrBinary binary when OffsetRange(binary.Lhs, counter, indices) is { } left
          && OffsetRange(binary.Rhs, counter, indices) is { } right:
        range = binary.Op switch {
          IrBinaryOp.Add => left.Add(right),
          IrBinaryOp.Sub => left.Subtract(right),
          IrBinaryOp.Mul when binary.Lhs is IrConstantInt || binary.Rhs is IrConstantInt => left.Multiply(right),
          IrBinaryOp.Shl when binary.Rhs is IrConstantInt { Value: >= 0 and < 16 } shift
            => left.ShiftLeft(shift.Value),
          _ => ValueRange.Top,
        };
        break;
      default:
        return null;
    }
    return !range.IsTop && !range.IsEmpty && range.Fit(value.Type) == range ? range : null;
  }

  /// <summary>The value of a pure offset expression at a given counter value, or null when it is not one.</summary>
  private static long? Evaluate(IrValue value, IrPhi counter, long at) => value switch {
    _ when ReferenceEquals(value, counter) => at,
    IrConstantInt constant => constant.Value,
    IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast => Evaluate(cast.Value, counter, at),
    IrBinary binary when Evaluate(binary.Lhs, counter, at) is { } l && Evaluate(binary.Rhs, counter, at) is { } r
      => binary.Op switch {
        IrBinaryOp.Add => l + r,
        IrBinaryOp.Sub => l - r,
        IrBinaryOp.Mul => l * r,
        IrBinaryOp.Shl when r is >= 0 and < 16 => l << (int)r,
        _ => null,
      },
    _ => null,
  };
}
