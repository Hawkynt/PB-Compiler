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
/// <para>
/// O0074 widens the recognized set: byte and dword lanes, a loop-invariant word right operand
/// (broadcast), signed-word min/max selections and associative word reductions. Each new kernel exists
/// at every width O0272 may select, and O0130's deferred runtime versions and O0272's profiled runtime
/// versions call the same elementwise kernels for a variable count.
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
    if (MatchReduction(function, header) is { } reduction) {
      var reductionWidth = ProfileGuidedLoopOptimization.ChooseVectorWidth(header, vectorBytes, reduction.Trip, false);
      if (reductionWidth == 0 || reduction.Trip < Math.Max(MinimumTrip, reductionWidth / 2))
        return false;
      RewriteReduction(module, reduction with { Kernel = WidthKernel(reduction.Kernel, reductionWidth, vectorBytes) });
      if (HasSamples(header))
        IrProfileMetadata.RemoveLoopTripCounts(header);
      return true;
    }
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
    if (width == 0 || loop.Trip < Math.Max(MinimumTrip, width / loop.ElementBytes))
      return false;

    var kernelName = WidthKernel(loop.Kernel, width, vectorBytes);
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    EmitKernel(module, preheader, jump, kernelName, loop.C, loop.A, loop.B, loop.Scalar,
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

  /// <summary>The elementwise kernel; a broadcast one takes the invariant word in place of the third array.</summary>
  private static IrFunction PlainKernel(IrModule module, string name, bool broadcast = false)
    => module.FindFunction(name) ?? module.AddFunction(new IrFunction(name, IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "c"), new IrArgument(IrType.Ptr, 1, "a"),
       new IrArgument(broadcast ? IrType.I16 : IrType.Ptr, 2, "b"), new IrArgument(IrType.I16, 3, "n")]));

  private static string WidthKernel(string kernel, int width, int maximumBytes)
    => width == maximumBytes ? kernel : $"{kernel}_w{width}";

  internal sealed record Element(IrValue Base, long Offset);

  /// <summary>An O0130 runtime version: B is the right array, or null with the invariant word in Scalar.</summary>
  internal sealed record RuntimeVersion(string Kernel, Element C, Element A, Element? B, IrValue? Scalar,
    int MinimumCount, long MaximumCount);

  private static void EmitKernel(IrModule module, IrBasicBlock block, IrInstruction jump,
      string name, Element c, Element a, Element? b, IrValue? scalar, IrValue count) {
    var kernel = PlainKernel(module, name, scalar is not null);
    IrValue Start(Element element) => block.InsertBefore(
      new IrGep(element.Base, new IrConstantInt(IrType.I32, element.Offset)), jump);
    block.InsertBefore(new IrCall(IrType.Void, kernel, [Start(c), Start(a), scalar ?? Start(b!), count]), jump);
  }

  /// <summary>Emits the existing packed kernel with a count proven safe by the runtime version guard.</summary>
  internal static void EmitRuntime(IrModule module, IrBasicBlock block, IrInstruction jump,
      RuntimeVersion version, IrValue count)
    => EmitKernel(module, block, jump, version.Kernel, version.C, version.A, version.B, version.Scalar, count);

  /// <summary>
  /// Plans a runtime packed path only for a straight-line elementwise loop over fixed objects.
  /// The guarded count is bounded both by those objects and by the signed counter's finite range.
  /// O0074's lane widths, broadcasts and selections take the same path as the word kernels.
  /// </summary>
  internal static RuntimeVersion? PlanRuntime(IrPhi counter, IrValue init,
      IReadOnlyList<IrBasicBlock> body, int vectorBytes) {
    if (vectorBytes < 8 || counter.Type != IrType.I16 || counter.Parent is not { } header
        || init is not IrConstantInt { Value: >= 0 and < short.MaxValue } startValue)
      return null;
    var start = startValue.Value;
    var instructions = body.SelectMany(block => block.Instructions).ToList();
    var inLoop = new HashSet<IrInstruction>(instructions, ReferenceEqualityComparer.Instance);
    inLoop.UnionWith(header.Instructions);
    var stores = instructions.OfType<IrStore>().ToList();
    if (stores is not [var store] || MatchElementwise(store, inLoop.Contains) is not { } operation)
      return null;
    var computation = OperationTree(store.Value, inLoop);
    if (instructions.Any(i => !IsRuntimePackedInstruction(i)
          && !(computation.Contains(i) && IrEffects.ForInstruction(i).CanDiscard))
        || instructions.OfType<IrLoad>().Any(load => !ReferenceEquals(load, operation.Left)
          && !ReferenceEquals(load, operation.Right)))
      return null;

    // The destination may be exactly a source, but shifted aliases can observe earlier writes.
    var bytes = operation.ElementBytes;
    if (RuntimeElement(store.Pointer, counter, start, bytes) is not { } c
        || RuntimeElement(operation.Left.Pointer, counter, start, bytes) is not { } a
        || ReferenceEquals(c.Element.Base, a.Element.Base) && c.Element.Offset != a.Element.Offset)
      return null;
    var max = Math.Min(short.MaxValue - start, Math.Min(c.Count, a.Count));
    (Element Element, long Count)? b = null;
    if (operation.Right is { } right) {
      if (RuntimeElement(right.Pointer, counter, start, bytes) is not { } source
          || ReferenceEquals(c.Element.Base, source.Element.Base) && c.Element.Offset != source.Element.Offset)
        return null;
      b = source;
      max = Math.Min(max, source.Count);
    }
    var min = Math.Max(MinimumTrip, vectorBytes / bytes);
    if (max < min)
      return null;
    var last = start + max - 1;
    if (!IsContiguous(store.Pointer, counter, start, last, c.Element.Offset, bytes)
        || !IsContiguous(operation.Left.Pointer, counter, start, last, a.Element.Offset, bytes)
        || operation.Right is not null && !IsContiguous(operation.Right.Pointer, counter, start, last, b!.Value.Element.Offset, bytes))
      return null;
    return new(operation.Kernel, c.Element, a.Element, b?.Element, operation.Scalar, min, max);
  }

  // The instructions computing the stored value from its loads: a selection's compare or BYTE's exact
  // floating-point intermediate belongs to the packed operation, not to unrelated work in the body.
  private static HashSet<IrInstruction> OperationTree(IrValue value, IReadOnlySet<IrInstruction> inLoop) {
    var tree = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<IrValue>([value]);
    while (pending.TryPop(out var next))
      if (next is IrInstruction instruction and not IrLoad and not IrPhi && inLoop.Contains(instruction)
          && tree.Add(instruction))
        foreach (var operand in instruction.Operands)
          pending.Push(operand);
    return tree;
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

  private static (Element Element, long Count)? RuntimeElement(IrValue pointer, IrPhi counter, long start, int elementBytes) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr.Type.IsFarPointer)
      return null;
    var count = gep.BasePtr switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: var bits } } local when bits == 8 * elementBytes => local.Count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: var bits }, Bytes: null, FloatingValues: null } global
        when bits == 8 * elementBytes => global.Count,
      _ => 0,
    };
    if (count <= 0 || count > short.MaxValue
        || AffineRange(gep.ByteOffset, counter, start, start + 1) is not { } range
        || range.First < 0 || range.First % elementBytes != 0 || range.Last - range.First != elementBytes
        || range.First / elementBytes >= count)
      return null;
    return (new Element(gep.BasePtr, range.First), count - range.First / elementBytes);
  }

  private static bool IsContiguous(IrValue pointer, IrPhi counter, long start, long last, long offset, int elementBytes)
    => pointer is IrGep gep && AffineRange(gep.ByteOffset, counter, start, last) is { } range
      && range.First == offset && range.Last == offset + elementBytes * (last - start);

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
    long Trip, long ExitValue, string Kernel, Element C, Element A, Element? B, IrValue? Scalar, int ElementBytes);

  private sealed record Shape(IrBasicBlock Preheader, IrBasicBlock Body, IrBasicBlock Exit, IrPhi Counter,
    IrCmp Compare, long Start, string Kernel, IrValue C, IrValue A, IrValue? B, IrValue? Scalar, int ElementBytes);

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
    var bytes = shape.ElementBytes;
    if (ElementAt(shape.C, shape.Counter, shape.Start, trip, bytes) is not { } c
        || ElementAt(shape.A, shape.Counter, shape.Start, trip, bytes) is not { } a
        || Available(c, bytes) < trip || Available(a, bytes) < trip
        || !LaneIndependent(c, a, trip, bytes))
      return null;
    Element? b = null;
    if (shape.B is not null
        && ((b = ElementAt(shape.B, shape.Counter, shape.Start, trip, bytes)) is null
          || Available(b, bytes) < trip || !LaneIndependent(c, b, trip, bytes)))
      return null;
    return new(shape.Preheader, shape.Body, shape.Exit, shape.Counter, trip, last + 1, shape.Kernel, c, a, b,
      shape.Scalar, bytes);
  }

  private static Shape? MatchShape(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || header.Instructions.Count != 3
        || header.Instructions[0] is not IrPhi counter || !ReferenceEquals(header.Instructions[1], compare)
        || counter.Type is not { IsInteger: true, Signed: true, Bits: 16 }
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
    if (stores is not [var store]
        || MatchElementwise(store, i => ReferenceEquals(i.Parent, body) || ReferenceEquals(i.Parent, header))
          is not { } operation
        || body.Instructions.Any(i => i is IrCall or IrPhi || i.IsTerminator && i is not IrBr))
      return null;
    foreach (var instruction in body.Instructions) {
      if (ReferenceEquals(instruction, store) || instruction is IrBr)
        continue;
      // nothing that may trap or touch a device can be dropped with the loop
      if (instruction is not (IrLoad or IrBinary or IrCast or IrGep or IrCmp or IrSelect)
          || !IrEffects.ForInstruction(instruction).CanDiscard)
        return null;
      // nothing computed in the loop may be read after it
      if (instruction.Users.Any(user => !ReferenceEquals(user.Parent, body) && !ReferenceEquals(user, counter)))
        return null;
    }
    if (body.Instructions.OfType<IrLoad>().Any(load => !ReferenceEquals(load, operation.Left)
          && !ReferenceEquals(load, operation.Right)))
      return null;
    // the counter itself may be read after the loop, and nothing else from the header
    if (compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;

    return new(preheader, body, exit, counter, compare, start, operation.Kernel, store.Pointer,
      operation.Left.Pointer, operation.Right?.Pointer, operation.Scalar, operation.ElementBytes);
  }

  /// <summary>
  /// O0074's elementwise operation of a store: the kernel, the left load, and either a right load in
  /// the loop or an invariant word broadcast to every lane.
  /// </summary>
  private sealed record Elementwise(string Kernel, IrLoad Left, IrLoad? Right, IrValue? Scalar, int ElementBytes);

  private static Elementwise? MatchElementwise(IrStore store, Func<IrInstruction, bool> inLoop) {
    if (store.IsPackedMode13Write || MatchOperation(store.Value) is not { } operation
        || operation.Left is not IrLoad left || left.IsDeviceRead || !inLoop(left)
        || !left.Type.SameStorage(operation.Type) || !operation.Right.Type.SameStorage(operation.Type))
      return null;
    var elementBytes = operation.Type.Bits / 8;
    if (operation.Right is IrLoad right && inLoop(right))
      return right.IsDeviceRead ? null : new(operation.Kernel, left, right, null, elementBytes);
    // An SSA value defined before the loop is stable even if the original variable is mutable.
    if (elementBytes != 2 || operation.IsSelection
        || operation.Right is not (IrConstantInt or IrArgument)
          && !(operation.Right is IrInstruction { Parent: not null } definition && !inLoop(definition)))
      return null;
    return new(operation.Kernel + "_scalar", left, null, operation.Right, elementBytes);
  }

  private sealed record RuntimeLoop(Shape Shape, Element C, Element A, Element? B, int Width, long Minimum, long Maximum);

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
    var bytes = shape.ElementBytes;
    if (RuntimeElement(function, shape.C, shape.Counter, shape.Start, bytes, ref maximum) is not { } c
        || RuntimeElement(function, shape.A, shape.Counter, shape.Start, bytes, ref maximum) is not { } a
        || ReferenceEquals(c.Base, a.Base) && c.Offset != a.Offset)
      return false;
    Element? b = null;
    if (shape.B is not null
        && ((b = RuntimeElement(function, shape.B, shape.Counter, shape.Start, bytes, ref maximum)) is null
          || ReferenceEquals(c.Base, b.Base) && c.Offset != b.Offset))
      return false;

    var width = ProfileGuidedLoopOptimization.ChooseVectorWidth(header, vectorBytes, maximum, false);
    if (width == 0)
      return false;
    var minimum = Math.Max(MinimumTrip, width / bytes);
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
    var kernel = PlainKernel(module, WidthKernel(shape.Kernel, loop.Width, vectorBytes), shape.Scalar is not null);
    fast.Append(new IrCall(IrType.Void, kernel,
      [Address(loop.C), Address(loop.A), shape.Scalar ?? Address(loop.B!), trip]));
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

  /// <summary>Proves the packed access is a contiguous lane range within one compiler-owned object.</summary>
  private static Element? RuntimeElement(IrFunction function, IrValue pointer, IrPhi counter, long start,
      int elementBytes, ref long maximum) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr.Type.IsFarPointer)
      return null;
    var bytes = gep.BasePtr switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: var bits }, Count: var count } alloca
        when bits == 8 * elementBytes && ReferenceEquals(alloca.Parent, function.Entry) => (long)elementBytes * count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: var bits }, Count: var count, HasConstantInitializer: false }
        when bits == 8 * elementBytes => (long)elementBytes * count,
      _ => 0,
    };
    if (bytes <= 0 || bytes > ushort.MaxValue
        || AffineAt(gep.ByteOffset, counter, start, start) is not { } affine || affine.Slope != elementBytes)
      return null;
    var offset = (Int128)affine.Constant + (Int128)elementBytes * start;
    if (offset < 0 || offset > bytes - elementBytes || offset % elementBytes != 0)
      return null;
    var firstOffset = (long)offset;
    maximum = Math.Min(maximum, (bytes - firstOffset) / elementBytes);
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
  private static bool LaneIndependent(Element destination, Element source, long trips, int elementBytes = 2) {
    if (!ReferenceEquals(destination.Base, source.Base) || destination.Offset == source.Offset)
      return true;
    try {
      var bytes = checked(trips * elementBytes);
      return checked(destination.Offset + bytes) <= source.Offset
        || checked(source.Offset + bytes) <= destination.Offset;
    } catch (OverflowException) {
      return false;
    }
  }

  /// <summary>The elements of the declared object from <paramref name="element"/>'s first byte on.</summary>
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

  /// <summary>O0074: the lane operation a stored value computes, or null.</summary>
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
    // PB unchecked BYTE +/- is normally lowered through the x87, not an integer promotion. Two
    // unsigned bytes have an exact integral sum/difference in [-255, 510], so the rounding store (a
    // signed word followed by its low byte on x86) has precisely the packed operation's modular
    // result, including underflow.
    // Float demotion may compute that sum in SINGLE and widen it again; integers this small are exact
    // in every IEEE format, so the widening casts change nothing.
    if (value is IrCast { Op: IrCastOp.FPToUIRound, Type: { IsInteger: true, Signed: false, Bits: 8 } } rounded
        && Widened(rounded.Value) is IrBinary { Op: IrBinaryOp.FAdd or IrBinaryOp.FSub, Type.IsIeeeFloat: true } floating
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

  private static IrValue Widened(IrValue value) {
    while (value is IrCast { Op: IrCastOp.FPExt, Type.IsIeeeFloat: true, Value.Type.IsIeeeFloat: true } widening)
      value = widening.Value;
    return value;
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

  /// <summary>
  /// O0074: <c>s = s OP a(i)</c> over words for an associative, lane-wise OP (+ AND OR XOR), with a
  /// constant trip. The kernel answers the folded accumulator; the counter leaves at its final value.
  /// </summary>
  private static Reduction? MatchReduction(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || header.Instructions.Count != 4 || header.Phis.Count() != 2
        || compare.Lhs is not IrPhi { Type: { IsInteger: true, Signed: true, Bits: 16 } } counter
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

  private static void RewriteReduction(IrModule module, Reduction loop) {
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

  /// <summary>
  /// The base and first byte offset of an element address that steps <paramref name="elementBytes"/>
  /// per iteration over all <paramref name="trips"/>: a byte-offset GEP off an alloca or a global whose
  /// offset O0272's wrap-proving affine evaluation accepts over the whole counter range.
  /// </summary>
  private static Element? ElementAt(IrValue pointer, IrPhi counter, long start, long trips, int elementBytes = 2) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr is not (IrAlloca or IrGlobalVariable)
        || gep.BasePtr.Type.IsFarPointer || trips <= 0
        || AffineAt(gep.ByteOffset, counter, start, start + trips - 1) is not { } affine
        || affine.Slope != elementBytes)
      return null;
    return new(gep.BasePtr, affine.Slope * start + affine.Constant);
  }
}
