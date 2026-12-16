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

  /// <summary>Runs only where measured distributions justify an early packed rewrite.</summary>
  internal static int RunProfiled(IrFunction function, int vectorBytes) {
    if (vectorBytes < 8 || function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm
        || function.Module is not { } module)
      return 0;
    if (!function.Blocks.Any(HasSamples))
      return 0;
    // Integer recovery leaves the obsolete floating-point tree behind until DCE. The
    // runtime matcher requires every surviving instruction to belong to the packed computation;
    // run the ordinary effect-aware cleanup before matching rather than ignore extra work.
    var made = Dce.Run(function);
    // Raw FOR lowering separates the body and increment. Canonicalize the chain before
    // the scalar unroller can consume its profile; unprofiled functions keep their usual order.
    made += SimplifyCfg.Run(function);
    made += Dce.Run(function);
    foreach (var header in function.Blocks.ToList())
      if (ReferenceEquals(header.Parent, function) && HasSamples(header)
          && TryRewrite(module, function, header, vectorBytes))
        ++made;
    return made;
  }

  private static bool HasSamples(IrBasicBlock header)
    => IrProfileMetadata.TryGetLoopTripCounts(header, out var profile) && profile.TotalSamples >= 32;

  /// <summary>The preflight scan is a second walk over the arrays; below this many elements it does not pay.</summary>
  private const int MinimumCheckedTrip = 32;

  private static bool TryRewrite(IrModule module, IrFunction function, IrBasicBlock header, int vectorBytes) {
    if (MatchChecked(function, header) is { } checkedLoop) {
      var checkedWidth = ProfileGuidedLoopOptimization.ChooseVectorWidth(header, vectorBytes, checkedLoop.Trip, true);
      if (checkedWidth == 0 || checkedLoop.Trip < Math.Max(MinimumCheckedTrip, checkedWidth)
          || !RewriteChecked(module, checkedLoop with { Kernel = WidthKernel(checkedLoop.Kernel, checkedWidth, vectorBytes) }))
        return false;
      if (HasSamples(header))
        IrProfileMetadata.RemoveLoopTripCounts(header);
      return true;
    }
    if (Match(function, header) is not { } loop)
      return HasSamples(header) && TryRewriteRuntime(module, function, header, vectorBytes);
    var width = ProfileGuidedLoopOptimization.ChooseVectorWidth(header, vectorBytes, loop.Trip, false);
    if (width == 0 || loop.Trip < Math.Max(MinimumTrip, width / 2))
      return false;

    var kernelName = WidthKernel(loop.Kernel, width, vectorBytes);
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    EmitKernel(module, preheader, jump, kernelName, loop.C, loop.A, loop.B,
      new IrConstantInt(IrType.I16, loop.Trip));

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

  private static IrFunction PlainKernel(IrModule module, string name)
    => module.FindFunction(name) ?? module.AddFunction(new IrFunction(name, IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "c"), new IrArgument(IrType.Ptr, 1, "a"),
       new IrArgument(IrType.Ptr, 2, "b"), new IrArgument(IrType.I16, 3, "n")]));

  private static string WidthKernel(string kernel, int width, int maximumBytes)
    => width == maximumBytes ? kernel : $"{kernel}_w{width}";

  internal sealed record Element(IrValue Base, long Offset);

  internal sealed record RuntimeVersion(string Kernel, Element C, Element A, Element B,
    int MinimumCount, long MaximumCount);

  private static void EmitKernel(IrModule module, IrBasicBlock block, IrInstruction jump,
      string name, Element c, Element a, Element b, IrValue count) {
    var kernel = PlainKernel(module, name);
    IrValue Start(Element element) => block.InsertBefore(
      new IrGep(element.Base, new IrConstantInt(IrType.I32, element.Offset)), jump);
    block.InsertBefore(new IrCall(IrType.Void, kernel, [Start(c), Start(a), Start(b), count]), jump);
  }

  /// <summary>Emits the existing packed kernel with a count proven safe by the runtime version guard.</summary>
  internal static void EmitRuntime(IrModule module, IrBasicBlock block, IrInstruction jump,
      RuntimeVersion version, IrValue count)
    => EmitKernel(module, block, jump, version.Kernel, version.C, version.A, version.B, count);

  /// <summary>
  /// Plans a runtime packed path only for a straight-line elementwise loop over fixed objects.
  /// The guarded count is bounded both by those objects and by the signed counter's finite range.
  /// </summary>
  internal static RuntimeVersion? PlanRuntime(IrPhi counter, IrValue init,
      IReadOnlyList<IrBasicBlock> body, int vectorBytes) {
    if (vectorBytes < 8 || counter.Type != IrType.I16
        || init is not IrConstantInt { Value: >= 0 and < short.MaxValue } startValue)
      return null;
    var start = startValue.Value;
    var instructions = body.SelectMany(block => block.Instructions).ToList();
    var stores = instructions.OfType<IrStore>().ToList();
    if (stores is not [{ Value: IrBinary { Type: { IsInteger: true, Bits: 16 } } operation } store]
        || KernelFor(operation.Op) is not { } kernel
        || operation.Lhs is not IrLoad left || operation.Rhs is not IrLoad right
        || left.Type is not { IsInteger: true, Bits: 16 } || right.Type is not { IsInteger: true, Bits: 16 }
        || left.IsDeviceRead || right.IsDeviceRead
        || !instructions.Contains(left) || !instructions.Contains(right) || !instructions.Contains(operation)
        || instructions.Any(i => !IsRuntimePackedInstruction(i))
        || instructions.OfType<IrLoad>().Any(load => !ReferenceEquals(load, left) && !ReferenceEquals(load, right)))
      return null;

    // The destination may be exactly a source, but shifted aliases can observe earlier writes.
    if (RuntimeElement(store.Pointer, counter, start) is not { } c
        || RuntimeElement(left.Pointer, counter, start) is not { } a
        || RuntimeElement(right.Pointer, counter, start) is not { } b
        || ReferenceEquals(c.Element.Base, a.Element.Base) && c.Element.Offset != a.Element.Offset
        || ReferenceEquals(c.Element.Base, b.Element.Base) && c.Element.Offset != b.Element.Offset)
      return null;
    var max = Math.Min(short.MaxValue - start, Math.Min(c.Count, Math.Min(a.Count, b.Count)));
    var min = Math.Max(MinimumTrip, vectorBytes / 2);
    if (max < min)
      return null;
    var last = start + max - 1;
    if (!IsContiguous(store.Pointer, counter, start, last, c.Element.Offset)
        || !IsContiguous(left.Pointer, counter, start, last, a.Element.Offset)
        || !IsContiguous(right.Pointer, counter, start, last, b.Element.Offset))
      return null;
    return new(kernel, c.Element, a.Element, b.Element, min, max);
  }

  // Do not discard an operation that might trap or observe anything beyond the matched loads/store.
  private static bool IsRuntimePackedInstruction(IrInstruction instruction) => instruction switch {
    IrStore or IrLoad or IrGep or IrBr => true,
    IrBinary { Type.IsInteger: true, Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
      or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor or IrBinaryOp.Shl or IrBinaryOp.AShr or IrBinaryOp.LShr } => true,
    IrCast { Type.IsInteger: true, Value.Type.IsInteger: true,
      Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } => true,
    _ => false,
  };

  private static (Element Element, long Count)? RuntimeElement(IrValue pointer, IrPhi counter, long start) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr.Type.IsFarPointer)
      return null;
    var count = gep.BasePtr switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: 16 } } local => local.Count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: 16 }, Bytes: null, FloatingValues: null } global
        => global.Count,
      _ => 0,
    };
    if (count <= 0 || count > short.MaxValue
        || AffineRange(gep.ByteOffset, counter, start, start + 1) is not { } range
        || range.First < 0 || range.First % 2 != 0 || range.Last - range.First != 2
        || range.First / 2 >= count)
      return null;
    return (new Element(gep.BasePtr, range.First), count - range.First / 2);
  }

  private static bool IsContiguous(IrValue pointer, IrPhi counter, long start, long last, long offset)
    => pointer is IrGep gep && AffineRange(gep.ByteOffset, counter, start, last) is { } range
      && range.First == offset && range.Last == offset + 2 * (last - start);

  // Prove affine arithmetic over the entire guarded interval, not just at a few sample indices.
  // Every intermediate must fit its signed storage width, making casts and arithmetic exact.
  private static (long First, long Last)? AffineRange(IrValue value, IrPhi counter, long start, long last) {
    if (value.Type is not { IsInteger: true, Bits: >= 8 and <= 32 })
      return null;
    (long First, long Last)? result = value switch {
      _ when ReferenceEquals(value, counter) => (start, last),
      IrConstantInt constant => (constant.Value, constant.Value),
      IrCast { Op: IrCastOp.SExt or IrCastOp.Trunc } cast => AffineRange(cast.Value, counter, start, last),
      IrCast { Op: IrCastOp.ZExt } cast when AffineRange(cast.Value, counter, start, last) is { } range
        && range.First >= 0 && range.Last >= 0 => range,
      IrBinary binary => AffineBinary(binary, counter, start, last),
      _ => null,
    };
    if (result is not { } r)
      return null;
    var maximum = (1L << (value.Type.Bits - 1)) - 1;
    var minimum = value.Type.IsUnsigned ? 0 : -maximum - 1;
    return r.First >= minimum && r.First <= maximum && r.Last >= minimum && r.Last <= maximum ? r : null;
  }

  private static (long First, long Last)? AffineBinary(IrBinary binary, IrPhi counter, long start, long last) {
    if (AffineRange(binary.Lhs, counter, start, last) is not { } l
        || AffineRange(binary.Rhs, counter, start, last) is not { } r)
      return null;
    return binary.Op switch {
      IrBinaryOp.Add => (l.First + r.First, l.Last + r.Last),
      IrBinaryOp.Sub => (l.First - r.First, l.Last - r.Last),
      IrBinaryOp.Mul when l.First == l.Last || r.First == r.Last => (l.First * r.First, l.Last * r.Last),
      IrBinaryOp.Shl when r.First == r.Last && r.First is >= 0 and < 16
        => (l.First << (int)r.First, l.Last << (int)r.First),
      _ => null,
    };
  }

  private sealed record Loop(IrBasicBlock Preheader, IrBasicBlock Body, IrBasicBlock Exit, IrPhi Counter,
    long Trip, long ExitValue, string Kernel, Element C, Element A, Element B);

  private sealed record Shape(IrBasicBlock Preheader, IrBasicBlock Body, IrBasicBlock Exit, IrPhi Counter,
    IrCmp Compare, long Start, string Kernel, IrValue C, IrValue A, IrValue B);

  private static Loop? Match(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp { Rhs: IrConstantInt { Value: var limit } } }
        || MatchShape(function, header) is not { } shape)
      return null;
    var last = shape.Compare.Pred == IrCmpPred.Sle ? limit : limit - 1;
    if (last >= short.MaxValue)
      return null;
    var trip = last - shape.Start + 1;
    if (trip <= 0 || trip > short.MaxValue)
      return null;
    if (ElementAt(shape.C, shape.Counter, shape.Start) is not { } c
        || ElementAt(shape.A, shape.Counter, shape.Start) is not { } a
        || ElementAt(shape.B, shape.Counter, shape.Start) is not { } b
        || !LaneIndependent(c, a, trip) || !LaneIndependent(c, b, trip))
      return null;
    return new(shape.Preheader, shape.Body, shape.Exit, shape.Counter, trip, last + 1, shape.Kernel, c, a, b);
  }

  private static Shape? MatchShape(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || header.Instructions.Count != 3
        || header.Instructions[0] is not IrPhi counter || !ReferenceEquals(header.Instructions[1], compare)
        || counter.Type is not { IsInteger: true, Bits: 16 }
        || !ReferenceEquals(compare.Lhs, counter)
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

    // the body: one store of OP applied to at most two loads, nothing else but address arithmetic
    var stores = body.Instructions.OfType<IrStore>().ToList();
    if (stores is not [{ Value: IrBinary { Type: { IsInteger: true, Bits: 16 } } operation } store]
        || KernelFor(operation.Op) is not { } kernel
        || operation.Lhs is not IrLoad left || operation.Rhs is not IrLoad right
        || body.Instructions.Any(i => i is IrCall or IrPhi || i.IsTerminator && i is not IrBr))
      return null;
    foreach (var instruction in body.Instructions) {
      if (ReferenceEquals(instruction, store) || instruction is IrBr)
        continue;
      if (instruction is not (IrLoad or IrBinary or IrCast or IrGep))
        return null;
      // nothing computed in the loop may be read after it
      if (instruction.Users.Any(user => !ReferenceEquals(user.Parent, body) && !ReferenceEquals(user, counter)))
        return null;
    }
    if (body.Instructions.OfType<IrLoad>().Any(load => !ReferenceEquals(load, left) && !ReferenceEquals(load, right))
        || left.Type is not { Bits: 16 } || right.Type is not { Bits: 16 })
      return null;
    // the counter itself may be read after the loop, and nothing else from the header
    if (compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;

    return new(preheader, body, exit, counter, compare, start, kernel, store.Pointer, left.Pointer, right.Pointer);
  }

  private sealed record RuntimeLoop(Shape Shape, Element C, Element A, Element B, int Width, long Minimum, long Maximum);

  private static bool TryRewriteRuntime(IrModule module, IrFunction function, IrBasicBlock header, int vectorBytes) {
    if (header.IsSourceEmptyLoopHeader || MatchShape(function, header) is not { } shape
        || shape.Compare.Rhs is IrConstant || shape.Counter.Type != IrType.I16
        || shape.Compare.Rhs.Type != IrType.I16 || shape.Start is < 0 or >= short.MaxValue
        || shape.Exit.Predecessors.Count() != 1
        || !IsRuntimeBodyPure(shape)
        || function.AddressTakenBlocks().Contains(shape.Preheader)
        || shape.Compare.Rhs is IrInstruction { Parent: { } limitBlock }
          && (ReferenceEquals(limitBlock, header) || ReferenceEquals(limitBlock, shape.Body)))
      return false;

    var maximum = short.MaxValue - shape.Start;
    if (RuntimeElement(function, shape.C, shape.Counter, shape.Start, ref maximum) is not { } c
        || RuntimeElement(function, shape.A, shape.Counter, shape.Start, ref maximum) is not { } a
        || RuntimeElement(function, shape.B, shape.Counter, shape.Start, ref maximum) is not { } b
        || ReferenceEquals(c.Base, a.Base) && c.Offset != a.Offset
        || ReferenceEquals(c.Base, b.Base) && c.Offset != b.Offset)
      return false;

    var width = ProfileGuidedLoopOptimization.ChooseVectorWidth(header, vectorBytes, maximum, false);
    if (width == 0)
      return false;
    var minimum = Math.Max(MinimumTrip, width / 2);
    if (maximum < minimum)
      return false;
    RewriteRuntime(module, function, header, new(shape, c, a, b, width, minimum, maximum), vectorBytes);
    IrProfileMetadata.RemoveLoopTripCounts(header);
    return true;
  }

  // Every instruction must contribute to the two loads, one store or unit increment. Reject
  // extra computations (including potentially trapping division) rather than silently erase them.
  private static bool IsRuntimeBodyPure(Shape shape) {
    var required = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<IrValue>(shape.Body.Instructions.Where(i => i is IrStore));
    pending.Push(shape.Counter.IncomingFrom(shape.Body)!);
    while (pending.TryPop(out var value)) {
      if (value is not IrInstruction instruction || !ReferenceEquals(instruction.Parent, shape.Body)
          || !required.Add(instruction))
        continue;
      foreach (var operand in instruction.Operands)
        pending.Push(operand);
    }
    return shape.Body.Instructions.All(i => i is IrBr || required.Contains(i));
  }

  private static void RewriteRuntime(IrModule module, IrFunction function, IrBasicBlock header,
      RuntimeLoop loop, int vectorBytes) {
    var shape = loop.Shape;
    var preheader = shape.Preheader;
    var limit = shape.Compare.Rhs;
    var inclusive = shape.Compare.Pred == IrCmpPred.Sle ? 1 : 0;
    var upper = function.CreateBlock(header.Label + ".pgo.packed.upper");
    var fallback = function.CreateBlock(header.Label + ".pgo.packed.scalar");
    var fast = function.CreateBlock(header.Label + ".pgo.packed.fast");

    // Check bounds before doing narrow arithmetic: every admitted trip count and final counter fits i16.
    preheader.Terminator!.EraseFromParent();
    var enough = preheader.Append(new IrCmp(IrCmpPred.Sge, limit,
      new IrConstantInt(IrType.I16, shape.Start + loop.Minimum - inclusive)));
    preheader.Append(new IrCondBr(enough, upper, fallback));
    var fits = upper.Append(new IrCmp(IrCmpPred.Sle, limit,
      new IrConstantInt(IrType.I16, shape.Start + loop.Maximum - inclusive)));
    upper.Append(new IrCondBr(fits, fast, fallback));
    fallback.Append(new IrBr(header));
    shape.Counter.RenameIncomingBlock(preheader, fallback);

    var trip = fast.Append(new IrBinary(IrBinaryOp.Sub, limit,
      new IrConstantInt(IrType.I16, shape.Start - inclusive)));
    var final = fast.Append(new IrBinary(IrBinaryOp.Add, trip, new IrConstantInt(IrType.I16, shape.Start)));
    IrValue Address(Element element)
      => fast.Append(new IrGep(element.Base, new IrConstantInt(IrType.I32, element.Offset)));
    var kernel = PlainKernel(module, WidthKernel(shape.Kernel, loop.Width, vectorBytes));
    fast.Append(new IrCall(IrType.Void, kernel, [Address(loop.C), Address(loop.A), Address(loop.B), trip]));
    fast.Append(new IrBr(shape.Exit));

    // The existing exit has only the original header as predecessor. Incoming edge values
    // and ordinary outside uses must see the final counter from their respective path.
    var outside = shape.Counter.Users.Where(user => !ReferenceEquals(user.Parent, header)
      && !ReferenceEquals(user.Parent, shape.Body)
      && !(user is IrPhi && ReferenceEquals(user.Parent, shape.Exit))).ToList();
    foreach (var phi in shape.Exit.Phis.ToList())
      if (phi.IncomingFrom(header) is { } incoming)
        phi.AddIncoming(ReferenceEquals(incoming, shape.Counter) ? final : incoming, fast);
    if (outside.Count == 0)
      return;
    var merged = shape.Exit.AppendPhi(new IrPhi(IrType.I16));
    merged.AddIncoming(shape.Counter, header);
    merged.AddIncoming(final, fast);
    foreach (var user in outside)
      for (var i = 0; i < user.Operands.Count; ++i)
        if (ReferenceEquals(user.Operands[i], shape.Counter))
          user.SetOperand(i, merged);
  }

  /// <summary>Proves the packed access is a contiguous word range within one compiler-owned object.</summary>
  private static Element? RuntimeElement(IrFunction function, IrValue pointer, IrPhi counter, long start, ref long maximum) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr.Type.IsFarPointer)
      return null;
    var bytes = gep.BasePtr switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: 16 }, Count: var count } alloca
        when ReferenceEquals(alloca.Parent, function.Entry) => 2L * count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: 16 }, Count: var count, HasConstantInitializer: false }
        => 2L * count,
      _ => 0,
    };
    if (bytes <= 0 || bytes > ushort.MaxValue
        || AffineAt(gep.ByteOffset, counter, start, start) is not { Slope: 2 } affine)
      return null;
    var offset = (Int128)affine.Constant + 2 * start;
    if (offset < 0 || offset > bytes - 2 || (offset & 1) != 0)
      return null;
    var firstOffset = (long)offset;
    maximum = Math.Min(maximum, (bytes - firstOffset) / 2);
    // A conservative smaller range is still useful if an intermediate narrow expression would wrap.
    while (maximum > 0 && AffineAt(gep.ByteOffset, counter, start, start + maximum - 1) is null)
      maximum /= 2;
    return maximum > 0 ? new(gep.BasePtr, firstOffset) : null;
  }

  private readonly record struct Affine(long Slope, long Constant);

  /// <summary>Recognizes affine integer address arithmetic and proves every intermediate is wrap-free.</summary>
  private static Affine? AffineAt(IrValue value, IrPhi counter, long first, long last) {
    if (value.Type is not { IsInteger: true, Bits: >= 8 and <= 32 })
      return null;
    Affine? result;
    if (ReferenceEquals(value, counter))
      result = new(1, 0);
    else if (value is IrConstantInt literal)
      result = new(0, literal.Value);
    else if (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast) {
      result = AffineAt(cast.Value, counter, first, last);
      if (result is { } source && (cast.Op == IrCastOp.ZExt && !Fits(source, first, last, cast.Value.Type.Bits, false)
          || cast.Op == IrCastOp.SExt && !Fits(source, first, last, cast.Value.Type.Bits, true)))
        return null;
    } else if (value is IrBinary binary
        && AffineAt(binary.Lhs, counter, first, last) is { } left
        && AffineAt(binary.Rhs, counter, first, last) is { } right) {
      try {
        result = binary.Op switch {
          IrBinaryOp.Add => new(checked(left.Slope + right.Slope), checked(left.Constant + right.Constant)),
          IrBinaryOp.Sub => new(checked(left.Slope - right.Slope), checked(left.Constant - right.Constant)),
          IrBinaryOp.Mul when right.Slope == 0 => Scale(left, right.Constant),
          IrBinaryOp.Mul when left.Slope == 0 => Scale(right, left.Constant),
          IrBinaryOp.Shl when right is { Slope: 0, Constant: >= 0 } && right.Constant < binary.Type.Bits
            => Scale(left, 1L << (int)right.Constant),
          _ => null,
        };
      } catch (OverflowException) {
        return null;
      }
    } else
      return null;
    return result is { } affine && Fits(affine, first, last, value.Type.Bits, value.Type.Signed) ? affine : null;
  }

  private static Affine Scale(Affine value, long factor)
    => new(checked(value.Slope * factor), checked(value.Constant * factor));

  private static bool Fits(Affine value, long first, long last, int bits, bool signed) {
    var a = (Int128)value.Slope * first + value.Constant;
    var b = (Int128)value.Slope * last + value.Constant;
    var minimum = signed ? -(1L << (bits - 1)) : 0;
    var maximum = (1L << (signed ? bits - 1 : bits)) - 1;
    return a >= minimum && a <= maximum && b >= minimum && b <= maximum;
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
        || ElementAt(right.Pointer, counter, start) is not { } b
        || !LaneIndependent(c, a, trip) || !LaneIndependent(c, b, trip))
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

  // Distribution can expose a scalar recurrence with an otherwise packed-looking body.
  // Distinct objects and identical lanes are safe; shifted overlapping ranges are not.
  private static bool LaneIndependent(Element destination, Element source, long trips) {
    if (!ReferenceEquals(destination.Base, source.Base) || destination.Offset == source.Offset)
      return true;
    try {
      var bytes = checked(trips * 2);
      return checked(destination.Offset + bytes) <= source.Offset
        || checked(source.Offset + bytes) <= destination.Offset;
    } catch (OverflowException) {
      return false;
    }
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
  private static Element? ElementAt(IrValue pointer, IrPhi counter, long start) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr is not (IrAlloca or IrGlobalVariable)
        || gep.BasePtr.Type.IsFarPointer)
      return null;
    if (Evaluate(gep.ByteOffset, counter, start) is not { } first
        || Evaluate(gep.ByteOffset, counter, start + 1) is not { } second
        || Evaluate(gep.ByteOffset, counter, start + 2) is not { } third
        || second - first != 2 || third - second != 2)
      return null;
    return new(gep.BasePtr, first);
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
