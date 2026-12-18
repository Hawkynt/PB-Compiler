using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// pb36 R4 auto-vectorisation: a counted loop <c>FOR i = lo TO hi : c(i) = a(i) OP b(i) : NEXT</c> over
/// 16-bit elements becomes one call to a packed kernel (<c>rt_packed16_add</c> and its siblings), which
/// the DOS runtime emits at a cost-selected legal width - AVX-512, AVX2, SSE2 or MMX - and a
/// masked, overlapping vector or scalar tail. OP is + - AND OR XOR or *, each of which the packed unit computes per 16-bit lane with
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
/// <item>the body stores exactly once, loads at most twice (three for a coalesced multiply-add), calls nothing, and computes nothing else
/// but the element offsets - so an overflow or bounds check, which is a branch, keeps the loop;</item>
/// <item>every element address is a near byte-offset GEP off a loop-invariant base that steps by
/// exactly two bytes per iteration.</item>
/// </list>
/// <para>
/// A destination that is also a source is fine: every lane is read before it is written, at the same
/// index, just as in the loop. Unknown write/read aliasing selects the original loop unless the
/// complete byte ranges are disjoint at runtime (O0152). The pass only runs where the native back end has asked for it with a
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
public static partial class PackedLoopVectorization {

  /// <summary>Loops shorter than this stay scalar, as they did in the direct emitter.</summary>
  private const int MinimumTrip = 8;

  /// <summary>Rewrites qualifying loops of <paramref name="function"/>; returns how many.</summary>
  public static int Run(IrFunction function, int vectorBytes, bool enableSwar = false)
    => Run(function, vectorBytes, new TargetCost(CpuTier.P6, CostObjective.Speed), enableSwar);

  /// <summary>Uses the target's profitability policy after proving the exact loop trip count.</summary>
  public static int Run(IrFunction function, int vectorBytes, TargetCost cost, bool enableSwar = false) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(cost);
    return IrFunctionPassPipeline.RunStandalone(function, "packed-vectorization",
      (fn, analyses) => Run(fn, vectorBytes, cost, analyses, enableSwar));
  }

  /// <summary>Rewrites qualifying loops using the executor-owned analysis cache.</summary>
  public static IrPassResult Run(IrFunction function, int vectorBytes, IrAnalysisManager analyses)
    => Run(function, vectorBytes, new TargetCost(CpuTier.P6, CostObjective.Speed), analyses);

  /// <summary>Rewrites qualifying loops under the target's policy, using the executor-owned analysis cache.</summary>
  public static IrPassResult Run(IrFunction function, int vectorBytes, TargetCost cost, IrAnalysisManager analyses,
      bool enableSwar = false) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(cost);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(function, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if ((vectorBytes < 8 && !enableSwar) || function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm
        || function.Module is not { } module)
      return IrPassResult.Unchanged;

    var made = 0;
    foreach (var header in function.Blocks.ToList()) {
      if (!ReferenceEquals(header.Parent, function)
          || !((vectorBytes >= 8 && (SaturatingPack.TryRewrite(module, function, header, vectorBytes)
                || TryRewriteMinMax(module, function, header, vectorBytes / 2)))
            || TryRewrite(module, header, vectorBytes, cost, analyses, enableSwar)))
        continue;
      ++made;
      // Rewriting changes the CFG, so the next loop must not use the old dominance/alignment facts.
      analyses.Invalidate(IrPreservedAnalyses.None);
    }
    return made == 0 ? IrPassResult.Unchanged : IrPassResult.Changed(made);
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
          && TryRewriteProfiled(module, function, header, vectorBytes))
        ++made;
    return made;
  }

  private static bool HasSamples(IrBasicBlock header)
    => IrProfileMetadata.TryGetLoopTripCounts(header, out var profile) && profile.TotalSamples >= 32;

  /// <summary>The preflight scan is a second walk over the arrays; below this many elements it does not pay.</summary>
  private const int MinimumCheckedTrip = 32;

  /// <summary>O0272: a measured trip distribution chooses the width, and may version a runtime count.</summary>
  private static bool TryRewriteProfiled(IrModule module, IrFunction function, IrBasicBlock header, int vectorBytes) {
    if (MatchWordReduction(function, header) is { } reduction) {
      var reductionWidth = ProfileGuidedLoopOptimization.ChooseVectorWidth(header, vectorBytes, reduction.Trip, false);
      if (reductionWidth == 0 || reduction.Trip < Math.Max(MinimumTrip, reductionWidth / 2))
        return false;
      RewriteWordReduction(module, reduction with { Kernel = WidthKernel(reduction.Kernel, reductionWidth, vectorBytes) });
      if (HasSamples(header))
        IrProfileMetadata.RemoveLoopTripCounts(header);
      return true;
    }
    if (MatchChecked(function, header) is { } checkedLoop) {
      var checkedWidth = ProfileGuidedLoopOptimization.ChooseVectorWidth(header, vectorBytes, checkedLoop.Trip, true);
      if (checkedWidth == 0 || checkedLoop.Trip < Math.Max(MinimumCheckedTrip, checkedWidth)
          || !StaticallySafe(checkedLoop.C, checkedLoop.A, checkedLoop.Trip)
          || !StaticallySafe(checkedLoop.C, checkedLoop.B, checkedLoop.Trip)
          || !RewriteChecked(module, checkedLoop with { Kernel = WidthKernel(checkedLoop.Kernel, checkedWidth, vectorBytes) }))
        return false;
      if (HasSamples(header))
        IrProfileMetadata.RemoveLoopTripCounts(header);
      return true;
    }
    if (MatchProfiled(function, header) is not { } loop)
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

  private static string KernelAtWidth(string kernel, int width, int maximumBytes)
    => width == maximumBytes ? kernel : width == 16 ? kernel + "_xmm" : kernel + "_ymm";

  // O0147: the DOS runtime carries narrower (and O0251 aligned) entries only for the six binary word kernels.
  private static bool HasWidthVariants(Loop loop) => loop.A is not null && loop.B is not null
    && loop.Kernel is "rt_packed16_add" or "rt_packed16_sub" or "rt_packed16_and" or "rt_packed16_or"
      or "rt_packed16_xor" or "rt_packed16_mul";

  // Reserve only loops that this target-specific pass can actually version.
  internal static bool CanVersion(IrFunction function, IrBasicBlock header, int vectorBytes)
    => vectorBytes >= 8 && function.Module is not null && !function.HasInlineAsm && !function.HasErrorHandler
      && Match(function, header, vectorBytes / 2) is { } loop && Profitable(loop, Math.Max(MinimumTrip, vectorBytes / 2))
      && loop.Exit.Predecessors.Count() == 1
      && NeedsVersion(loop) && !Unversionable(loop);

  private static bool CanOverlapTail(Loop loop) {
    if (loop.A is not { } a || loop.B is not { } b || loop.C.Segment is not null || loop.RuntimeLimit is not null
        || !_overlapKernels.Contains(loop.Kernel))
      return false;
    var bytes = loop.Trip * 2;
    var instructions = loop.Body.SelectMany(body => body.Instructions).ToList();
    if (instructions.OfType<IrLoad>().Any(load => load.IsDeviceRead)
        || instructions.OfType<IrStore>().Any(store => store.IsPackedMode13Write))
      return false;
    return InStorage(loop.C, bytes) && InStorage(a, bytes) && InStorage(b, bytes)
      && Disjoint(loop.C, a, bytes) && Disjoint(loop.C, b, bytes);
  }

  private static bool Profitable(Loop loop, int minimum) => loop.RuntimeLimit is not null || loop.Trip >= minimum;

  private static bool IsByteKernel(Loop loop) => loop.Kernel.StartsWith("rt_packed8_", StringComparison.Ordinal);

  // O0144 interleaved loops touch one array in place over a constant trip and never need a guard;
  // O0153 byte kernels carry their own constant-trip overlap proof.
  private static bool Unversionable(Loop loop) => loop.RuntimeLimit is null && loop.A is { } a && loop.B is { } b
    && !IsByteKernel(loop) && (ProvablyUnversionable(loop.C, a, loop.Trip) || ProvablyUnversionable(loop.C, b, loop.Trip));

  private static bool NeedsVersion(Loop loop) => loop.A is { } a && loop.B is { } b && !IsByteKernel(loop)
    && (loop.RuntimeLimit is not null || loop.C.Segment is not null
      || !StaticallySafe(loop.C, a, loop.Trip) || !StaticallySafe(loop.C, b, loop.Trip));

  private static bool TryRewrite(IrModule module, IrBasicBlock header, int maximumBytes,
      TargetCost cost, IrAnalysisManager analyses, bool enableSwar) {
    var function = analyses.Function;
    // O0272 already acted on this loop's profile; its retained scalar loop is the guard-failure path.
    if (IrProfileMetadata.IsLoopTripProfileConsumed(header))
      return false;
    // O0272: a measured trip distribution owns the elementwise and checked loops its matchers recognize.
    if (maximumBytes >= 8 && HasSamples(header)
        && (MatchChecked(function, header) is not null || MatchShape(function, header) is not null))
      return TryRewriteProfiled(module, function, header, maximumBytes);
    var lanes = maximumBytes / 2;
    // O0074: a signed-word select of its own compare operands is one min/max lane operation,
    // cheaper than the general select kernel's compare and blend.
    if (lanes >= 4 && MatchShape(function, header) is { Kernel: "rt_packed16_max" or "rt_packed16_min" }
        && TryRewriteProfiled(module, function, header, maximumBytes))
      return true;
    if (lanes >= 4 && PackedSelectVectorization.TryRewrite(module, function, header, lanes))
      return true;
    if (lanes >= 4 && TryRewriteReduction(module, analyses, header, lanes))
      return true;
    if (lanes >= 4 && MatchChecked(function, header) is { } checkedLoop)
      return StaticallySafe(checkedLoop.C, checkedLoop.A, checkedLoop.Trip)
        && StaticallySafe(checkedLoop.C, checkedLoop.B, checkedLoop.Trip)
        && cost.ChoosePackedIntegerWidth((int)checkedLoop.Trip, maximumBytes, checkedLoop: true) is var checkedWidth and not 0
        && RewriteChecked(module, checkedLoop with {
          Kernel = KernelAtWidth(checkedLoop.Kernel, checkedWidth, maximumBytes),
        });
    var loop = lanes >= 4 ? MatchAbs(function, header) ?? Match(function, header, lanes) : null;
    // O0153: byte lanes in general registers when no packed word kernel applies
    if (loop is null && enableSwar)
      loop = Match(function, header, lanes, byteLanes: true);
    // O0074: byte and dword lanes, broadcasts, min/max and the other word reductions the matchers
    // above do not cover take the constant-trip path that O0272's profiled loops use.
    // O0150/O0148: comparison masks, zero selects, blends, unsigned min/max and the promoted byte
    // sums come last, so a shape the recognizers above also vectorize keeps their kernel.
    if (loop is null)
      return maximumBytes >= 8 && (TryRewriteProfiled(module, function, header, maximumBytes)
        || TryRewriteLanes(module, function, header, maximumBytes));
    // O0146: statically bounded runtime counts over known arrays keep a scalar remainder loop
    if (loop.Tail is { } tail)
      return RewriteRuntime(module, function, header, loop, tail);
    if (loop.RuntimeLimit is null && loop.C.Segment is null && HasWidthVariants(loop)) {
      // O0147: an exact trip selects the cheapest legal width, not necessarily the widest.
      var width = cost.ChoosePackedIntegerWidth((int)loop.Trip, maximumBytes, checkedLoop: false,
        overlapTail: maximumBytes < 64 && CanOverlapTail(loop));
      if (width == 0)
        return false;
      var kernelName = KernelAtWidth(loop.Kernel, width, maximumBytes);
      // O0255: at the full width below AVX-512BW's masked tail, a remainder over proven disjoint,
      // in-bounds storage becomes one final overlapping vector instead of a scalar tail.
      if (width == maximumBytes && maximumBytes < 64 && loop.Trip % (width / 2) != 0 && CanOverlapTail(loop))
        kernelName += "_overlap";
      // O0251: a real-mode segment base is a multiple of 16, not necessarily 32 or 64.
      // Use existing congruence facts only where offset alignment proves linear alignment.
      else if (width == 16) {
        var alignment = analyses.Get(IrAnalyses.Alignment);
        bool IsAligned(Element element) => element.Offset % 16 == 0
          && alignment.MinimumAt(element.Base, loop.Preheader) >= 16;
        if (IsAligned(loop.C) && IsAligned(loop.A!) && IsAligned(loop.B!))
          kernelName += "_aligned";
      }
      loop = loop with { Kernel = kernelName };
    } else if (!Profitable(loop, IsByteKernel(loop) ? MinimumTrip : Math.Max(MinimumTrip, lanes)))
      return false;

    if (Unversionable(loop))
      return false;
    if (NeedsVersion(loop))
      return RewriteVersioned(module, function, header, loop, Math.Max(MinimumTrip, lanes));
    return Rewrite(module, function, header, loop);
  }

  private static bool Rewrite(IrModule module, IrFunction function, IrBasicBlock header, Loop loop) {
    var isInterleaved = loop.A is null;
    var kernel = isInterleaved
      ? module.FindFunction(loop.Kernel) ?? module.AddFunction(new IrFunction(loop.Kernel, IrType.Void,
          [new IrArgument(IrType.Ptr, 0, "c"), new IrArgument(IrType.I16, 1, "n")]))
      : loop.D is not null
        ? module.FindFunction(loop.Kernel) ?? module.AddFunction(new IrFunction(loop.Kernel, IrType.Void,
            [new IrArgument(IrType.Ptr, 0, "c"), new IrArgument(IrType.Ptr, 1, "a"),
             new IrArgument(IrType.Ptr, 2, "b"), new IrArgument(IrType.I16, 3, "n"), new IrArgument(IrType.Ptr, 4, "d")]))
        : GetOrCreateKernel(module, loop.Kernel);
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    IrValue Start(IrValue basePtr, long offset) {
      var address = new IrGep(basePtr, new IrConstantInt(IrType.I32, offset));
      preheader.InsertBefore(address, jump);
      return address;
    }
    var destination = Start(loop.C.Base, loop.C.Offset);
    var count = new IrConstantInt(IrType.I16, loop.Trip);
    IrValue[] args = isInterleaved
      ? [destination, count]
      : loop.D is { } addend
        ? [destination, Start(loop.A!.Base, loop.A.Offset), Start(loop.B!.Base, loop.B.Offset), count,
            Start(addend.Base, addend.Offset)]
        : [destination, Start(loop.A!.Base, loop.A.Offset), Start(loop.B!.Base, loop.B.Offset), count];
    preheader.InsertBefore(new IrCall(IrType.Void, kernel, args), jump);

    // leave by the exit, carrying the counter's final value to anyone who reads it after the loop
    var exitValue = new IrConstantInt(loop.Counter.Type, loop.ExitValue);
    foreach (var phi in loop.Exit.Phis.ToList())
      if (phi.IncomingFrom(header) is { } incoming) {
        phi.RemoveIncoming(header);
        phi.AddIncoming(ReferenceEquals(incoming, loop.Counter) ? exitValue : incoming, preheader);
      }
    foreach (var user in loop.Counter.Users.ToList())
      if (!ReferenceEquals(user.Parent, header) && !loop.Body.Contains(user.Parent!))
        for (var i = 0; i < user.Operands.Count; ++i)
          if (ReferenceEquals(user.Operands[i], loop.Counter))
            user.SetOperand(i, exitValue);
    ((IrBr)jump).Target = loop.Exit;

    foreach (var block in loop.Body)
      function.RemoveBlock(block);
    function.RemoveBlock(header);
    return true;
  }

  /// <summary>The elementwise kernel; an O0074 broadcast one takes the invariant word in place of the third array.</summary>
  internal static IrFunction GetOrCreateKernel(IrModule module, string name, bool broadcast = false)
    => module.FindFunction(name) ?? module.AddFunction(new IrFunction(name, IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "c"), new IrArgument(IrType.Ptr, 1, "a"),
       new IrArgument(broadcast ? IrType.I16 : IrType.Ptr, 2, "b"), new IrArgument(IrType.I16, 3, "n")]));

  /// <summary>O0258: the conditional store is an in-place, wrapping signed word absolute value.</summary>
  private static Loop? MatchAbs(IrFunction function, IrBasicBlock header) {
    // Unary negation does not always carry a distinct overflow guard in the IR. Until
    // it does, decline ABS for any module that armed overflow checking, including inlined code.
    if (function.Module?.HasOverflowChecking == true
        || header.Instructions.Count != 3 || header.Instructions[0] is not IrPhi counter
        || counter.Type != IrType.I16
        || header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || !ReferenceEquals(header.Instructions[1], compare)
        || !ReferenceEquals(compare.Lhs, counter) || compare.Rhs is not IrConstantInt { Value: var limit }
        || compare.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt)
        || branch.IfTrue.Terminator is not IrCondBr { Condition: IrCmp sign } test)
      return null;
    var body = branch.IfTrue;
    var negative = test.IfTrue;
    var nonNegative = test.IfFalse;
    if (sign.Pred is not IrCmpPred.Slt || sign.Rhs is not IrConstantInt { Value: 0 }
        || sign.Lhs is not IrLoad { Type: { IsInteger: true, Signed: true, Bits: 16 } } input
        || negative.Terminator is not IrBr { Target: var latch })
      return null;
    var extras = new List<IrBasicBlock> { negative, latch };
    if (!ReferenceEquals(nonNegative, latch)) {
      if (nonNegative.Instructions is not [IrBr skip] || !ReferenceEquals(skip.Target, latch))
        return null;
      extras.Add(nonNegative);
    }
    var blocks = new[] { header, body }.Concat(extras).ToArray();
    var addressed = function.AddressTakenBlocks();
    if (blocks.Distinct().Count() != blocks.Length || blocks.Contains(branch.IfFalse)
        || blocks.Any(addressed.Contains)
        || !body.Predecessors.SequenceEqual([header]) || !negative.Predecessors.SequenceEqual([body])
        || (!ReferenceEquals(nonNegative, latch) && !nonNegative.Predecessors.SequenceEqual([body]))
        || !latch.Predecessors.ToHashSet().SetEquals([negative, ReferenceEquals(nonNegative, latch) ? body : nonNegative])
        || latch.Instructions is not [IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } next, IrBr back]
        || !ReferenceEquals(next.Lhs, counter) || !ReferenceEquals(back.Target, header))
      return null;
    var predecessors = header.Predecessors.ToList();
    if (predecessors.Count != 2 || !predecessors.Contains(latch) || counter.IncomingBlocks.Count != 2
        || !ReferenceEquals(counter.IncomingFrom(latch), next))
      return null;
    var preheader = predecessors.Single(p => !ReferenceEquals(p, latch));
    if (blocks.Contains(preheader) || preheader.Terminator is not IrBr
        || counter.IncomingFrom(preheader) is not IrConstantInt { Value: var start })
      return null;
    var last = compare.Pred == IrCmpPred.Sle ? limit : limit - 1;
    var trip = last - start + 1;
    if (start < short.MinValue || last >= short.MaxValue || trip <= 0 || trip > short.MaxValue)
      return null;

    if (negative.Instructions.OfType<IrStore>().ToList() is not
        [{ Value: IrBinary { Op: IrBinaryOp.Sub, Type: { IsInteger: true, Bits: 16 },
          Lhs: IrConstantInt { Value: 0 }, Rhs: IrLoad operand } } store]
        || operand.Type != IrType.I16 || !ReferenceEquals(input.Parent, body)
        || (operand != input && !ReferenceEquals(operand.Parent, negative))
        || input.IsDeviceRead || operand.IsDeviceRead)
      return null;
    if (!AbsBodyIsPure(body, negative, test, sign, input, operand, store, blocks, counter))
      return null;
    if (AbsElementAt(input.Pointer, counter, start, last) is not { } element
        || AbsElementAt(operand.Pointer, counter, start, last) != element
        || AbsElementAt(store.Pointer, counter, start, last) != element)
      return null;
    if (compare.Users.Any(user => !ReferenceEquals(user, branch))
        || next.Users.Any(user => !ReferenceEquals(user, counter)))
      return null;
    return new(preheader, [body, .. extras], branch.IfFalse, counter, trip, last + 1,
      "rt_packed16_abs", element, element, element, null, start, compare.Pred == IrCmpPred.Sle);
  }

  private static bool AbsBodyIsPure(IrBasicBlock body, IrBasicBlock negative, IrCondBr test, IrCmp sign,
      IrLoad input, IrLoad operand, IrStore store, IrBasicBlock[] blocks, IrPhi counter) {
    foreach (var instruction in body.Instructions.Concat(negative.Instructions)) {
      if (instruction == test || instruction is IrBr || instruction == sign || instruction == input
          || instruction == operand || instruction == store) {
        if (instruction.Users.Any(user => !blocks.Contains(user.Parent!)))
          return false;
        continue;
      }
      if (instruction is not (IrGep or IrCast or IrBinary {
            Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl })
          || instruction.Users.Any(user => !blocks.Contains(user.Parent!)))
        return false;
    }
    return counter.IncomingBlocks.All(block => block.Parent is not null);
  }

  /// <summary>Prove the address stays inside a single ordinary word array and advances two bytes.</summary>
  private static Element? AbsElementAt(IrValue pointer, IrPhi counter, long start, long last) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr.Type.IsFarPointer)
      return null;
    var count = gep.BasePtr switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: 16 } } local => local.Count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: 16 }, HasConstantInitializer: false } global => global.Count,
      _ => 0,
    };
    if (count == 0 || AffineBounds(gep.ByteOffset, counter, start, last) is not { } range
        || range.First < 0 || (range.First & 1) != 0 || range.Last > 2L * count - 2
        || range.Last > 65534 || range.Last - range.First != 2 * (last - start))
      return null;
    return new(gep.BasePtr, range.First);
  }

  /// <summary>Endpoint bounds for a genuinely affine, non-wrapping expression, not a few sampled offsets.</summary>
  private static (long First, long Last)? AffineBounds(IrValue value, IrPhi counter, long start, long last) {
    if (ReferenceEquals(value, counter))
      return (start, last);
    if (!value.Type.IsInteger || value.Type.Bits is < 2 or > 32)
      return null;
    (long First, long Last)? result = null;
    if (value is IrConstantInt constant)
      result = (constant.Value, constant.Value);
    else if (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast
        && AffineBounds(cast.Value, counter, start, last) is { } source) {
      // Only value-preserving casts: sign-changing extension or truncation can hide a discontinuity.
      if ((cast.Op != IrCastOp.ZExt || Math.Min(source.First, source.Last) >= 0)
          && (cast.Op != IrCastOp.SExt || cast.Value.Type.Signed))
        result = source;
    } else if (value is IrBinary binary
        && AffineBounds(binary.Lhs, counter, start, last) is { } left
        && AffineBounds(binary.Rhs, counter, start, last) is { } right) {
      try {
        result = binary.Op switch {
          IrBinaryOp.Add => (checked(left.First + right.First), checked(left.Last + right.Last)),
          IrBinaryOp.Sub => (checked(left.First - right.First), checked(left.Last - right.Last)),
          IrBinaryOp.Mul when left.First == left.Last || right.First == right.Last
            => (checked(left.First * right.First), checked(left.Last * right.Last)),
          IrBinaryOp.Shl when right.First == right.Last && right.First >= 0 && right.First < binary.Type.Bits
            => (checked(left.First * (1L << (int)right.First)), checked(left.Last * (1L << (int)right.First))),
          _ => null,
        };
      } catch (OverflowException) {
        return null;
      }
    }
    var min = value.Type.Signed ? -(1L << (value.Type.Bits - 1)) : 0;
    var max = (1L << (value.Type.Bits - (value.Type.Signed ? 1 : 0))) - 1;
    return result is { } bounds && Math.Min(bounds.First, bounds.Last) >= min
      && Math.Max(bounds.First, bounds.Last) <= max ? bounds : null;
  }

  // The original loop remains the scalar fallback. Only its exit gains a new predecessor.
  private static bool RewriteVersioned(IrModule module, IrFunction function, IrBasicBlock header, Loop loop,
      int minimumTrip) {
    if (loop.Exit.Predecessors.Count() != 1)
      return false;
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    var segmented = loop.C.Segment is not null;
    IrValue Start(Element element) => segmented
      ? MaterializeFirst(element.Base, loop, jump)
      : preheader.InsertBefore(new IrGep(element.Base, new IrConstantInt(IrType.I32, element.Offset)), jump);
    var c = Start(loop.C);
    var a = Start(loop.A!);
    var b = Start(loop.B!);
    var (trip, exitValue, tripGuard) = BuildTrip(loop, jump, minimumTrip);
    var guard = BuildDependenceGuard(module, loop, jump, c, a, b, trip, tripGuard);
    var packed = function.CreateBlock("packed.fast." + header.Label);
    var kernel = segmented ? DeclareSegmentKernel(module, loop.Kernel) : GetOrCreateKernel(module, loop.Kernel);
    IrValue[] args = segmented ? [c, a, b, trip, loop.C.Segment!] : [c, a, b, trip];
    packed.Append(new IrCall(IrType.Void, kernel, args));
    packed.Append(new IrBr(loop.Exit));

    JoinExit(loop, header, packed, exitValue);
    jump.EraseFromParent();
    preheader.Append(new IrCondBr(guard, packed, header));
    return true;
  }

  private static IrFunction DeclareSegmentKernel(IrModule module, string name) {
    var label = name + "_segment";
    return module.FindFunction(label) ?? module.AddFunction(new IrFunction(label, IrType.Void,
      Enumerable.Range(0, 5).Select(i => new IrArgument(IrType.I16, i))));
  }

  private static (IrValue Trip, IrValue Exit, IrValue Guard) BuildTrip(Loop loop, IrInstruction anchor,
      int minimumTrip) {
    if (loop.RuntimeLimit is not { } limit)
      return (new IrConstantInt(IrType.I16, loop.Trip), new IrConstantInt(IrType.I16, loop.ExitValue),
        new IrConstantInt(IrType.I1, 1));
    var block = loop.Preheader;
    var delta = loop.Inclusive ? 1 : 0;
    var minimum = loop.Initial + minimumTrip - delta;
    var maximum = Math.Min(short.MaxValue - delta, loop.Initial + short.MaxValue - delta);
    if (minimum > maximum)
      return (new IrConstantInt(IrType.I16, 0), limit, new IrConstantInt(IrType.I1, 0));
    var enough = block.InsertBefore(new IrCmp(IrCmpPred.Sge, limit, new IrConstantInt(IrType.I16, minimum)), anchor);
    var fits = block.InsertBefore(new IrCmp(IrCmpPred.Sle, limit, new IrConstantInt(IrType.I16, maximum)), anchor);
    var exit = loop.Inclusive
      ? (IrValue)block.InsertBefore(new IrBinary(IrBinaryOp.Add, limit, new IrConstantInt(IrType.I16, 1)), anchor)
      : limit;
    var trip = block.InsertBefore(new IrBinary(IrBinaryOp.Sub, exit,
      new IrConstantInt(IrType.I16, loop.Initial)), anchor);
    return (trip, exit, block.InsertBefore(new IrBinary(IrBinaryOp.And, enough, fits), anchor));
  }

  private static IrValue BuildDependenceGuard(IrModule module, Loop loop, IrInstruction anchor, IrValue c, IrValue a, IrValue b,
      IrValue trip, IrValue guard) {
    var block = loop.Preheader;
    var segmented = loop.C.Segment is not null;
    // An inclusive last byte fits in a word for every valid nonempty trip. Unsigned end >= start
    // excludes wrap, including the odd starting offset whose final word would cross the boundary.
    IrValue lastByte;
    if (trip is IrConstantInt constant)
      lastByte = new IrConstantInt(IrType.I16, unchecked((short)(2 * constant.Value - 1)));
    else {
      var twice = block.InsertBefore(new IrBinary(IrBinaryOp.Add, trip, trip), anchor);
      lastByte = block.InsertBefore(new IrBinary(IrBinaryOp.Sub, twice, new IrConstantInt(IrType.I16, 1)), anchor);
    }
    (IrValue Start, IrValue End, IrValue Valid) Range(IrValue pointer) {
      IrValue offset = segmented ? pointer
        : block.InsertBefore(new IrCast(IrCastOp.PtrToInt, pointer, IrType.U16), anchor);
      var end = block.InsertBefore(new IrBinary(IrBinaryOp.Add, offset, lastByte), anchor);
      var valid = block.InsertBefore(new IrCmp(IrCmpPred.Ule, offset, end), anchor);
      return (offset, end, valid);
    }

    var destination = Range(c);
    void And(IrValue condition)
      => guard = block.InsertBefore(new IrBinary(IrBinaryOp.And, guard, condition), anchor);
    if (loop.C.Segment is { } segment)
      And(BuildRamSegmentGuard(module, block, anchor, segment));
    void Check(Element source, IrValue address) {
      if (loop.RuntimeLimit is null && StaticallySafe(loop.C, source, loop.Trip))
        return;
      if (segmented)
        And(block.InsertBefore(new IrCmp(IrCmpPred.Eq, loop.C.Segment!, source.Segment!), anchor));
      And(LoopVersioning.BuildDisjointRangeGuard(block, anchor, destination, Range(address), inclusiveWordEnd: true));
    }
    Check(loop.A!, a);
    Check(loop.B!, b);
    return guard;
  }

  // DIM AT can address hardware. Only the program's own data and array heap segments are ordinary RAM.
  private static IrValue BuildRamSegmentGuard(IrModule module, IrBasicBlock block, IrInstruction anchor,
      IrValue segment) {
    var varseg = module.FindFunction("rt_varseg") ?? module.AddFunction(new IrFunction("rt_varseg", IrType.I16));
    var heap = module.FindGlobal("rt_arrseg") ?? module.AddGlobal(new IrGlobalVariable("rt_arrseg", IrType.I16));
    var dataSegment = block.InsertBefore(new IrCall(IrType.I16, varseg, []), anchor);
    var heapSegment = block.InsertBefore(new IrLoad(IrType.I16, heap), anchor);
    var inData = block.InsertBefore(new IrCmp(IrCmpPred.Eq, segment, dataSegment), anchor);
    var inHeap = block.InsertBefore(new IrCmp(IrCmpPred.Eq, segment, heapSegment), anchor);
    return block.InsertBefore(new IrBinary(IrBinaryOp.Or, inData, inHeap), anchor);
  }

  private static void JoinExit(Loop loop, IrBasicBlock header, IrBasicBlock packed, IrValue exitValue) {
    foreach (var phi in loop.Exit.Phis.ToList())
      if (phi.IncomingFrom(header) is { } incoming)
        phi.AddIncoming(ReferenceEquals(incoming, loop.Counter) ? exitValue : incoming, packed);

    var escaping = loop.Counter.Users.Where(user => !ReferenceEquals(user.Parent, header)
      && !loop.Body.Contains(user.Parent!)
      && !(ReferenceEquals(user.Parent, loop.Exit) && user is IrPhi)).ToList();
    if (escaping.Count == 0)
      return;
    var joined = loop.Exit.AppendPhi(new IrPhi(loop.Counter.Type));
    joined.AddIncoming(loop.Counter, header);
    joined.AddIncoming(exitValue, packed);
    foreach (var user in escaping)
      user.ReplaceOperand(loop.Counter, joined);
  }

  internal sealed record Element(IrValue Base, long Offset, IrValue? Segment = null);

  private static bool StaticallySafe(Element destination, Element source, long trip) {
    if (destination.Segment is not null || source.Segment is not null)
      return false;
    var bytes = trip * 2;
    if (!WithinObject(destination, bytes) || !WithinObject(source, bytes))
      return false;
    if (ReferenceEquals(destination.Base, source.Base))
      return destination.Offset == source.Offset || destination.Offset + bytes <= source.Offset
        || source.Offset + bytes <= destination.Offset;
    return IrAliasAnalysis.Alias(destination.Base, IrType.I16, source.Base, IrType.I16) == IrAliasResult.NoAlias;
  }

  private static bool WithinObject(Element element, long bytes)
    => Extent(element) is { } size && element.Offset >= 0 && element.Offset + bytes <= Math.Min(size, 65536);

  private static long? Extent(Element element) => element.Base switch {
    IrAlloca allocation => (long?)IrAliasAnalysis.StorageBytes(allocation.Allocated) * allocation.Count,
    IrGlobalVariable { Bytes: { } data } => data.LongLength,
    IrGlobalVariable global => (long?)IrAliasAnalysis.StorageBytes(global.ValueType) * global.Count,
    _ => null,
  };

  /// <summary>
  /// A constant-trip word stream that provably leaves its declared object, or that overlaps the
  /// destination's other window of the same object: a runtime overlap check could never pass.
  /// </summary>
  private static bool ProvablyUnversionable(Element destination, Element source, long trip) {
    if (destination.Segment is not null || source.Segment is not null)
      return false;
    var bytes = trip * 2;
    if (Extent(destination) is not null && !WithinObject(destination, bytes)
        || Extent(source) is not null && !WithinObject(source, bytes))
      return true;
    return ReferenceEquals(destination.Base, source.Base) && destination.Offset != source.Offset
      && destination.Offset < source.Offset + bytes && source.Offset < destination.Offset + bytes;
  }

  private sealed record Loop(IrBasicBlock Preheader, IReadOnlyList<IrBasicBlock> Body, IrBasicBlock Exit, IrPhi Counter,
    long Trip, long ExitValue, string Kernel, Element C, Element? A, Element? B,
    IrValue? RuntimeLimit, long Initial, bool Inclusive, RuntimeTail? Tail = null, Element? D = null);

  private sealed record RuntimeTail(IrValue Limit, long Start, long MinimumLimit, long MaximumLimit, bool Inclusive);

  private static Loop? Match(IrFunction function, IrBasicBlock header, int lanes, bool byteLanes = false) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || header.Instructions.Count != 3
        || header.Instructions[0] is not IrPhi counter || !ReferenceEquals(header.Instructions[1], compare)
        || counter.Type != IrType.I16
        || !ReferenceEquals(compare.Lhs, counter) || compare.Rhs.Type != IrType.I16
        || compare.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt))
      return null;
    var exit = branch.IfFalse;
    var body = new List<IrBasicBlock>();
    var taken = function.AddressTakenBlocks();
    if (ReferenceEquals(exit, header) || taken.Contains(header))
      return null;
    for (var at = branch.IfTrue; !ReferenceEquals(at, header); ) {
      if (body.Count == 3 || body.Contains(at) || ReferenceEquals(at, exit) || taken.Contains(at)
          || at.Predecessors.Count() != 1 || at.Terminator is not IrBr onward)
        return null;
      body.Add(at);
      at = onward.Target;
    }
    if (body.Count == 0)
      return null;
    var latch = body[^1];
    var predecessors = header.Predecessors.ToList();
    if (predecessors.Count != 2 || !predecessors.Contains(latch) || counter.IncomingBlocks.Count != 2)
      return null;
    var preheader = predecessors.Single(p => !ReferenceEquals(p, latch));
    if (preheader.Terminator is not IrBr
        || counter.IncomingFrom(preheader) is not IrConstantInt { Value: var start }
        || counter.IncomingFrom(latch) is not IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } next
        || !ReferenceEquals(next.Lhs, counter) || !ReferenceEquals(next.Parent, latch))
      return null;

    var inclusive = compare.Pred == IrCmpPred.Sle;
    var dominators = IrDominators.Build(function)!;
    bool Available(IrValue value) => value is IrConstantInt or IrArgument or IrGlobalVariable
      || value is IrInstruction { Parent: { } definition } && dominators.Dominates(definition, preheader);
    var runtimeLimit = compare.Rhs is IrConstantInt ? null : compare.Rhs;
    long trip = 0, last = 0;
    if (compare.Rhs is IrConstantInt { Value: var limit }) {
      // the trip, in the loop's own signed 16-bit arithmetic; a limit at the top of the range would make
      // the BASIC loop wrap rather than end, and that is not this pass's to reason about
      last = inclusive ? limit : limit - 1;
      if (last >= short.MaxValue
          || start is < short.MinValue or > short.MaxValue || limit is < short.MinValue or > short.MaxValue
          || IrTripCount.Calculate(counter.Type, start, limit, 1, compare.Pred) is not { } exact
          || exact <= 0 || exact > short.MaxValue)
        return null;
      trip = exact;
    } else if (!Available(compare.Rhs))
      return null;

    if (byteLanes)
      return runtimeLimit is null && body is [var bytes]
        ? MatchBytes(preheader, bytes, exit, counter, compare, branch, next, start, trip, last + 1)
        : null;

    // O0144 shares the counted-loop and exit proof with the contiguous kernels.
    if (compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;
    if (runtimeLimit is null && body is [var single]
        && MatchInterleaved(single, counter, start, last, trip, Math.Min(lanes * 2, 16)) is { } interleaved)
      return new(preheader, body, exit, counter, trip, last + 1, interleaved.Kernel, interleaved.Address, null, null,
        null, start, inclusive);


    // the body: one store of OP applied to at most two loads, or O0265's single-use product feeding
    // an add with the same lanes; nothing else but address arithmetic
    var instructions = body.SelectMany(block => block.Instructions).ToList();
    var stores = instructions.OfType<IrStore>().ToList();
    if (stores is not [{ Value: IrBinary { Type: { IsInteger: true, Bits: 16 } } operation } store]
        || instructions.Any(i => i is IrCall or IrPhi || i.IsTerminator && i is not IrBr))
      return null;
    var kernel = KernelFor(operation.Op);
    IrLoad? addend = null;
    IrLoad left, right;
    if (kernel is not null && operation.Lhs is IrLoad l && operation.Rhs is IrLoad r)
      (left, right) = (l, r);
    else if (runtimeLimit is null && MatchMultiplyAdd(operation, store) is { } chain) {
      (left, right, addend) = chain;
      kernel = "rt_packed16_madd";
    } else
      return null;
    foreach (var instruction in instructions) {
      if (ReferenceEquals(instruction, store) || instruction is IrBr)
        continue;
      if (instruction is not (IrLoad or IrBinary or IrCast or IrGep or IrFarPtr))
        return null;
      // the packed path skips the body, so nothing in it may fault (an unused division still can)
      if (instruction is not IrLoad && !IrEffects.ForInstruction(instruction).CanDiscard)
        return null;
      // nothing computed in the loop may be read after it
      if (instruction.Users.Any(user => !body.Contains(user.Parent!) && !ReferenceEquals(user, counter)))
        return null;
    }
    if (instructions.OfType<IrLoad>().Any(load => !ReferenceEquals(load, left) && !ReferenceEquals(load, right)
          && !ReferenceEquals(load, addend))
        || left.Type is not { Bits: 16 } || right.Type is not { Bits: 16 }
        || left.IsDeviceRead || right.IsDeviceRead || addend is { IsDeviceRead: true } || store.IsPackedMode13Write)
      return null;
    if (addend is not null) {
      // O0265 has no runtime version: every stream must be provably safe over the constant trip.
      if (ElementAt(store.Pointer, counter, start) is not { } destination || !Available(destination.Base)
          || ElementAt(left.Pointer, counter, start) is not { } first || !Available(first.Base)
          || ElementAt(right.Pointer, counter, start) is not { } second || !Available(second.Base)
          || ElementAt(addend.Pointer, counter, start) is not { } third || !Available(third.Base)
          || !StaticallySafe(destination, first, trip) || !StaticallySafe(destination, second, trip)
          || !StaticallySafe(destination, third, trip))
        return null;
      return new(preheader, body, exit, counter, trip, last + 1, kernel, destination, first, second,
        null, start, inclusive, D: third);
    }
    // O0146: when every stream is a known array, its bounded runtime-count plan decides alone;
    // other runtime counts fall through to O0152's dependence-checked versioning.
    if (runtimeLimit is not null && RuntimeElementAt(store.Pointer, counter, start) is { } knownC
        && RuntimeElementAt(left.Pointer, counter, start) is { } knownA
        && RuntimeElementAt(right.Pointer, counter, start) is { } knownB)
      return PlanRuntime(runtimeLimit, start, inclusive, lanes, knownC, knownA, knownB) is { } tail
        ? new(preheader, body, exit, counter, trip, last + 1, kernel, knownC, knownA, knownB,
            runtimeLimit, start, inclusive, tail)
        : null;
    Element? Address(IrValue pointer) {
      if (pointer is IrFarPtr far && Available(far.Segment) && far.Offset.Type.SameStorage(IrType.I16)
          && Stride(far.Offset, counter, Available) == 2)
        return new(far.Offset, 0, far.Segment);
      return ElementAt(pointer, counter, start) is { } element && Available(element.Base) ? element : null;
    }
    if (Address(store.Pointer) is not { } c || Address(left.Pointer) is not { } a
        || Address(right.Pointer) is not { } b
        || (c.Segment is null) != (a.Segment is null) || (c.Segment is null) != (b.Segment is null))
      return null;
    // the counter itself may be read after the loop, and nothing else from the header
    if (compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;

    return new(preheader, body, exit, counter, trip, last + 1, kernel, c, a, b, runtimeLimit, start, inclusive);
  }

  private static (IrLoad Left, IrLoad Right, IrLoad Addend)? MatchMultiplyAdd(IrBinary operation, IrStore store) {
    if (operation.Op != IrBinaryOp.Add || operation.Users.Any(user => !ReferenceEquals(user, store)))
      return null;
    var (product, addend) = operation.Lhs is IrLoad ? (operation.Rhs, operation.Lhs) : (operation.Lhs, operation.Rhs);
    if (product is not IrBinary { Op: IrBinaryOp.Mul, Type: { IsInteger: true, Bits: 16 },
          Lhs: IrLoad left, Rhs: IrLoad right } multiply
        || addend is not IrLoad { Type: { IsInteger: true, Bits: 16 } } load
        || multiply.Users.Any(user => !ReferenceEquals(user, operation)))
      return null;
    return (left, right, load);
  }

  /// <summary>O0146: bound the entire access range and count before making a packed call.</summary>
  private static RuntimeTail? PlanRuntime(IrValue limit, long start, bool inclusive, int lanes,
      Element c, Element a, Element b) {
    if (limit.Type != IrType.I16 || start is < short.MinValue or > short.MaxValue
        || (ReferenceEquals(c.Base, a.Base) && c.Offset != a.Offset)
        || (ReferenceEquals(c.Base, b.Base) && c.Offset != b.Offset))
      return null;

    var capacity = Math.Min(Capacity(c), Math.Min(Capacity(a), Capacity(b)));
    var maxTrip = Math.Min(short.MaxValue, capacity);
    var adjustment = inclusive ? 1 : 0;
    var minimum = start + Math.Max(MinimumTrip, lanes) - adjustment;
    var maximum = Math.Min(short.MaxValue - adjustment, start + maxTrip - adjustment);
    return minimum <= maximum ? new(limit, start, minimum, maximum, inclusive) : null;
  }

  /// <summary>
  /// Reserve potential native vector loops before the early scalar runtime unroller duplicates
  /// their bodies. At this stage the body may still be a chain of blocks and carry dead arithmetic
  /// shadows; the late matcher makes the final decision after canonicalization.
  /// </summary>
  internal static bool ShouldDeferRuntimeUnroll(IrPhi counter, IrValue initial, IrValue limit,
      IrCmpPred predicate, IReadOnlyList<IrBasicBlock> body, int vectorBytes) {
    if (vectorBytes < 8 || counter.Type != IrType.I16 || initial is not IrConstantInt { Value: var start }
        || limit is IrConstantInt || predicate is not (IrCmpPred.Sle or IrCmpPred.Slt)
        || counter.Parent?.Parent is not { HasInlineAsm: false, HasErrorHandler: false })
      return false;

    var instructions = body.SelectMany(block => block.Instructions).ToList();
    if (instructions.Any(instruction => instruction is IrCall)
        || instructions.OfType<IrStore>().ToList() is not [{ Value: IrBinary { Type: { IsInteger: true, Bits: 16 } } operation } store]
        || KernelFor(operation.Op) is null
        || operation.Lhs is not IrLoad left || operation.Rhs is not IrLoad right
        || instructions.OfType<IrLoad>().Any(load => !ReferenceEquals(load, left) && !ReferenceEquals(load, right))
        || left.Type is not { IsInteger: true, Bits: 16 } || right.Type is not { IsInteger: true, Bits: 16 }
        || RuntimeElementAt(store.Pointer, counter, start) is not { } c
        || RuntimeElementAt(left.Pointer, counter, start) is not { } a
        || RuntimeElementAt(right.Pointer, counter, start) is not { } b)
      return false;
    return PlanRuntime(limit, start, predicate == IrCmpPred.Sle, vectorBytes / 2, c, a, b) is not null;
  }

  private static long Capacity(Element element) {
    var count = element.Base switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: 16 } } slot => slot.Count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: 16 } } global => global.Count,
      _ => 0,
    };
    return element.Offset < 0 || element.Offset % 2 != 0
      ? 0
      : Math.Max(0, Math.Min(count, 32768L) - element.Offset / 2);
  }

  /// <summary>
  /// The scalar loop is still the fallback. The packed path enters its header with the final
  /// counter, so the existing comparison exits immediately and all original SSA users see NEXT's value.
  /// </summary>
  private static bool RewriteRuntime(IrModule module, IrFunction function, IrBasicBlock header,
      Loop loop, RuntimeTail tail) {
    var kernel = GetOrCreateKernel(module, loop.Kernel);
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    var lower = preheader.InsertBefore(new IrCmp(IrCmpPred.Sge, tail.Limit,
      new IrConstantInt(IrType.I16, tail.MinimumLimit)), jump);
    var upper = preheader.InsertBefore(new IrCmp(IrCmpPred.Sle, tail.Limit,
      new IrConstantInt(IrType.I16, tail.MaximumLimit)), jump);
    var safe = preheader.InsertBefore(new IrBinary(IrBinaryOp.And, lower, upper), jump);

    var fast = function.CreateBlock($"packed.tail.{header.Label}");
    IrValue Start(Element element)
      => fast.Append(new IrGep(element.Base, new IrConstantInt(IrType.I32, element.Offset)));
    var end = tail.Inclusive
      ? fast.Append(new IrBinary(IrBinaryOp.Add, tail.Limit, new IrConstantInt(IrType.I16, 1)))
      : tail.Limit;
    var count = fast.Append(new IrBinary(IrBinaryOp.Sub, end, new IrConstantInt(IrType.I16, tail.Start)));
    fast.Append(new IrCall(IrType.Void, kernel, [Start(loop.C), Start(loop.A!), Start(loop.B!), count]));
    fast.Append(new IrBr(header));
    loop.Counter.AddIncoming(end, fast);
    jump.EraseFromParent();
    preheader.Append(new IrCondBr(safe, fast, header));
    return true;
  }


  private static string WidthKernel(string kernel, int width, int maximumBytes)
    => width == maximumBytes ? kernel : $"{kernel}_w{width}";

  /// <summary>An O0130 runtime version: B is the right array, or null with the invariant word in Scalar.</summary>
  internal sealed record RuntimeVersion(string Kernel, Element C, Element A, Element? B, IrValue? Scalar,
    int MinimumCount, long MaximumCount);

  private static void EmitKernel(IrModule module, IrBasicBlock block, IrInstruction jump,
      string name, Element c, Element a, Element? b, IrValue? scalar, IrValue count) {
    var kernel = GetOrCreateKernel(module, name, scalar is not null);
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
        || ProfiledAffineRange(gep.ByteOffset, counter, start, start + 1) is not { } range
        || range.First < 0 || range.First % elementBytes != 0 || range.Last - range.First != elementBytes
        || range.First / elementBytes >= count)
      return null;
    return (new Element(gep.BasePtr, range.First), count - range.First / elementBytes);
  }

  private static bool IsContiguous(IrValue pointer, IrPhi counter, long start, long last, long offset, int elementBytes)
    => pointer is IrGep gep && ProfiledAffineRange(gep.ByteOffset, counter, start, last) is { } range
      && range.First == offset && range.Last == offset + elementBytes * (last - start);

  // Prove affine arithmetic over the entire guarded interval, not just at a few sample indices.
  // Every intermediate must fit its signed storage width, making casts and arithmetic exact.
  private static (long First, long Last)? ProfiledAffineRange(IrValue value, IrPhi counter, long start, long last) {
    if (value.Type is not { IsInteger: true, Bits: >= 8 and <= 32 })
      return null;
    (long First, long Last)? result = value switch {
      _ when ReferenceEquals(value, counter) => (start, last),
      IrConstantInt constant => (constant.Value, constant.Value),
      IrCast { Op: IrCastOp.SExt or IrCastOp.Trunc } cast => ProfiledAffineRange(cast.Value, counter, start, last),
      IrCast { Op: IrCastOp.ZExt } cast when ProfiledAffineRange(cast.Value, counter, start, last) is { } range
        && range.First >= 0 && range.Last >= 0 => range,
      IrBinary binary => ProfiledAffineBinary(binary, counter, start, last),
      _ => null,
    };
    if (result is not { } r)
      return null;
    var maximum = (1L << (value.Type.Bits - 1)) - 1;
    var minimum = value.Type.IsUnsigned ? 0 : -maximum - 1;
    return r.First >= minimum && r.First <= maximum && r.Last >= minimum && r.Last <= maximum ? r : null;
  }

  private static (long First, long Last)? ProfiledAffineBinary(IrBinary binary, IrPhi counter, long start, long last) {
    if (ProfiledAffineRange(binary.Lhs, counter, start, last) is not { } l
        || ProfiledAffineRange(binary.Rhs, counter, start, last) is not { } r)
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

  private sealed record ProfiledLoop(IrBasicBlock Preheader, IrBasicBlock Body, IrBasicBlock Exit, IrPhi Counter,
    long Trip, long ExitValue, string Kernel, Element C, Element A, Element? B, IrValue? Scalar, int ElementBytes);

  private sealed record Shape(IrBasicBlock Preheader, IrBasicBlock Body, IrBasicBlock Exit, IrPhi Counter,
    IrCmp Compare, long Start, string Kernel, IrValue C, IrValue A, IrValue? B, IrValue? Scalar, int ElementBytes);

  private static ProfiledLoop? MatchProfiled(IrFunction function, IrBasicBlock header) {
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
    if (ProfiledElementAt(shape.C, shape.Counter, shape.Start, trip, bytes) is not { } c
        || ProfiledElementAt(shape.A, shape.Counter, shape.Start, trip, bytes) is not { } a
        || Available(c, bytes) < trip || Available(a, bytes) < trip
        || !LaneIndependent(c, a, trip, bytes))
      return null;
    Element? b = null;
    if (shape.B is not null
        && ((b = ProfiledElementAt(shape.B, shape.Counter, shape.Start, trip, bytes)) is null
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

  private sealed record ProfiledRuntimeLoop(Shape Shape, Element C, Element A, Element? B, int Width, long Minimum, long Maximum);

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
    RewriteProfiledRuntime(module, function, header, new(shape, c, a, b, width, minimum, maximum), vectorBytes);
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

  private static void RewriteProfiledRuntime(IrModule module, IrFunction function, IrBasicBlock header,
      ProfiledRuntimeLoop loop, int vectorBytes) {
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
    var kernel = GetOrCreateKernel(module, WidthKernel(shape.Kernel, loop.Width, vectorBytes), shape.Scalar is not null);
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

  private readonly record struct AffineForm(long Slope, long Constant);

  /// <summary>Recognizes affine integer address arithmetic and proves every intermediate is wrap-free.</summary>
  private static AffineForm? AffineAt(IrValue value, IrPhi counter, long first, long last) {
    if (value.Type is not { IsInteger: true, Bits: >= 8 and <= 32 })
      return null;
    AffineForm? result;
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
          IrBinaryOp.Mul when right.Slope == 0 => ScaleForm(left, right.Constant),
          IrBinaryOp.Mul when left.Slope == 0 => ScaleForm(right, left.Constant),
          IrBinaryOp.Shl when right is { Slope: 0, Constant: >= 0 } && right.Constant < binary.Type.Bits
            => ScaleForm(left, 1L << (int)right.Constant),
          _ => null,
        };
      } catch (OverflowException) {
        return null;
      }
    } else
      return null;
    return result is { } affine && Fits(affine, first, last, value.Type.Bits, value.Type.Signed) ? affine : null;
  }

  private static AffineForm ScaleForm(AffineForm value, long factor)
    => new(checked(value.Slope * factor), checked(value.Constant * factor));

  private static bool Fits(AffineForm value, long first, long last, int bits, bool signed) {
    var a = (Int128)value.Slope * first + value.Constant;
    var b = (Int128)value.Slope * last + value.Constant;
    var minimum = signed ? -(1L << (bits - 1)) : 0;
    var maximum = (1L << (signed ? bits - 1 : bits)) - 1;
    return a >= minimum && a <= maximum && b >= minimum && b <= maximum;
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
    if (ProfiledElementAt(store.Pointer, counter, start, trip) is not { } c
        || ProfiledElementAt(left.Pointer, counter, start, trip) is not { } a
        || ProfiledElementAt(right.Pointer, counter, start, trip) is not { } b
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
        && LaneByteLoad(wide.Lhs) is { } narrowLeft && LaneByteLoad(wide.Rhs) is { } narrowRight)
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

  private static IrLoad? LaneByteLoad(IrValue value) => value switch {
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

  private sealed record WordReduction(IrBasicBlock Preheader, IrBasicBlock Header, IrBasicBlock Body,
    IrBasicBlock Exit, IrPhi Counter, IrPhi Accumulator, IrValue Seed, long Trip, long ExitValue,
    string Kernel, Element Source);

  /// <summary>
  /// O0074: <c>s = s OP a(i)</c> over words for an associative, lane-wise OP (AND OR XOR), with a
  /// constant trip. The kernel answers the folded accumulator; the counter leaves at its final value.
  /// The wrapping word sum is O0145's (<c>rt_packed16_sum</c>), which runs first.
  /// </summary>
  private static WordReduction? MatchWordReduction(IrFunction function, IrBasicBlock header) {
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
        || operation.Op is not (IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor))
      return null;
    var last = compare.Pred == IrCmpPred.Sle ? limit : limit - 1;
    var trip = last - start + 1;
    if (last >= short.MaxValue || trip <= 0 || trip > short.MaxValue)
      return null;

    var other = ReferenceEquals(operation.Lhs, accumulator) ? operation.Rhs
      : ReferenceEquals(operation.Rhs, accumulator) ? operation.Lhs : null;
    if (other is not IrLoad load || load.IsDeviceRead || !ReferenceEquals(load.Parent, body)
        || load.Type != accumulator.Type || operation.Type != accumulator.Type
        || ProfiledElementAt(load.Pointer, counter, start, trip) is not { } source || Available(source, 2) < trip)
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

  private static void RewriteWordReduction(IrModule module, WordReduction loop) {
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
  /// offset O0272's wrap-proving affine evaluation (AffineAt) accepts over the whole counter range.
  /// </summary>
  private static Element? ProfiledElementAt(IrValue pointer, IrPhi counter, long start, long trips, int elementBytes = 2) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr is not (IrAlloca or IrGlobalVariable)
        || gep.BasePtr.Type.IsFarPointer || trips <= 0
        || AffineAt(gep.ByteOffset, counter, start, start + trips - 1) is not { } affine
        || affine.Slope != elementBytes)
      return null;
    return new(gep.BasePtr, affine.Slope * start + affine.Constant);
  }

  /// <summary>
  /// The base and first byte offset of an element address that steps two bytes per iteration: a
  /// byte-offset GEP off an alloca or a global whose offset is an affine function of the counter.
  /// </summary>
  private static Element? ElementAt(IrValue pointer, IrPhi counter, long start) {
    if (pointer is not IrGep { ElementType: null } gep
        || gep.BasePtr is not (IrAlloca or IrGlobalVariable or IrArgument or IrLoad)
        || gep.BasePtr.Type != IrType.Ptr
        || gep.BasePtr is IrInstruction definition
          && (ReferenceEquals(definition.Parent, counter.Parent) || ReferenceEquals(definition.Parent, gep.Parent)))
      return null;
    if (Affine(gep.ByteOffset, counter, start) is not { Step: 2 } affine)
      return null;
    return new(gep.BasePtr, affine.First);
  }

  /// <summary>
  /// O0146: the first element of a known array whose offset is proven affine, without wrap, over
  /// every counter value that the largest in-bounds runtime trip can reach.
  /// </summary>
  private static Element? RuntimeElementAt(IrValue pointer, IrPhi counter, long start) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr is not (IrAlloca or IrGlobalVariable)
        || gep.BasePtr.Type.IsFarPointer)
      return null;
    // Prove the first address before deriving the largest possible in-bounds trip count.
    if (start is < short.MinValue or > short.MaxValue
        || RuntimeAffine(gep.ByteOffset, counter, start, start) is not { Scale: 2 } affine)
      return null;
    var element = new Element(gep.BasePtr, affine.Scale * start + affine.Bias);
    var maxTrip = Math.Min(Capacity(element), Math.Min(short.MaxValue, short.MaxValue - start));
    return maxTrip > 0 && RuntimeAffine(gep.ByteOffset, counter, start, start + maxTrip - 1) is { Scale: 2 }
      ? element
      : null;
  }

  /// <summary>
  /// Proves the stride over the guarded counter interval, including address arithmetic narrowed by
  /// earlier passes. Every intermediate must fit its signed type; zero extension also needs
  /// nonnegative inputs. Sampling a few values cannot establish these properties.
  /// </summary>
  private static (long Scale, long Bias)? RuntimeAffine(IrValue value, IrPhi counter, long first, long last) {
    if (value.Type is not { IsInteger: true, Signed: true, Bits: 16 or 32 })
      return null;
    if (ReferenceEquals(value, counter))
      return (1, 0);
    if (value is IrConstantInt constant)
      return (0, value.Type.Bits == 16 ? unchecked((short)constant.ZeroExtended) : unchecked((int)constant.ZeroExtended));
    if (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast
        && RuntimeAffine(cast.Value, counter, first, last) is { } source) {
      if (cast.Op == IrCastOp.ZExt && Math.Min(source.Scale * first + source.Bias,
            source.Scale * last + source.Bias) < 0)
        return null;
      return Fits(source, value.Type.Bits, first, last) ? source : null;
    }
    if (value is not IrBinary binary || RuntimeAffine(binary.Lhs, counter, first, last) is not { } l
        || RuntimeAffine(binary.Rhs, counter, first, last) is not { } r)
      return null;
    (long Scale, long Bias)? form = binary.Op switch {
      IrBinaryOp.Add => (l.Scale + r.Scale, l.Bias + r.Bias),
      IrBinaryOp.Sub => (l.Scale - r.Scale, l.Bias - r.Bias),
      IrBinaryOp.Mul when r.Scale == 0 => (l.Scale * r.Bias, l.Bias * r.Bias),
      IrBinaryOp.Mul when l.Scale == 0 => (r.Scale * l.Bias, r.Bias * l.Bias),
      IrBinaryOp.Shl when r.Scale == 0 && r.Bias >= 0 && r.Bias < value.Type.Bits - 1
        => (l.Scale << (int)r.Bias, l.Bias << (int)r.Bias),
      _ => null,
    };
    return form is { } f && Fits(f, value.Type.Bits, first, last) ? f : null;
  }

  private static bool Fits((long Scale, long Bias) form, int bits, long first, long last) {
    // Limit coefficients as well as evaluated values so combining two accepted forms cannot
    // overflow the compiler's long arithmetic, even if the guarded interval is a single point.
    if (form.Scale is < int.MinValue or > int.MaxValue || form.Bias is < int.MinValue or > int.MaxValue)
      return false;
    var minimum = bits == 16 ? short.MinValue : int.MinValue;
    var maximum = bits == 16 ? short.MaxValue : int.MaxValue;
    var a = form.Scale * first + form.Bias;
    var b = form.Scale * last + form.Bias;
    return a >= minimum && a <= maximum && b >= minimum && b <= maximum;
  }


  // All supported operations preserve the low 16 bits. Invariant operands may carry descriptor
  // lower bounds and base offsets; only a constant may scale a varying operand.
  private static ushort? Stride(IrValue value, IrPhi counter, Func<IrValue, bool> available) {
    if (ReferenceEquals(value, counter))
      return 1;
    if (!value.Type.IsInteger || value.Type.Bits < 16)
      return null;
    if (available(value))
      return 0;
    if (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast)
      return Stride(cast.Value, counter, available);
    if (value is not IrBinary binary || Stride(binary.Lhs, counter, available) is not { } left
        || Stride(binary.Rhs, counter, available) is not { } right)
      return null;
    return binary.Op switch {
      IrBinaryOp.Add => unchecked((ushort)(left + right)),
      IrBinaryOp.Sub => unchecked((ushort)(left - right)),
      IrBinaryOp.Mul when binary.Rhs is IrConstantInt scale => unchecked((ushort)(left * scale.Value)),
      IrBinaryOp.Mul when binary.Lhs is IrConstantInt scale => unchecked((ushort)(right * scale.Value)),
      IrBinaryOp.Shl when binary.Rhs is IrConstantInt { Value: >= 0 and < 16 } shift
        => unchecked((ushort)(left << (int)shift.Value)),
      _ => null,
    };
  }

  private static IrValue MaterializeFirst(IrValue value, Loop loop, IrInstruction anchor) {
    IrConstantInt Word(long bits) => new(IrType.I16, unchecked((short)bits));
    if (ReferenceEquals(value, loop.Counter))
      return Word(loop.Initial);
    if (value is IrConstantInt constant)
      return Word(constant.Value);
    var block = loop.Preheader;
    if (value is not IrInstruction instruction || !loop.Body.Contains(instruction.Parent!))
      return value.Type.Bits == 16 ? value : block.InsertBefore(new IrCast(IrCastOp.Trunc, value, IrType.I16), anchor);
    if (instruction is IrCast cast)
      return MaterializeFirst(cast.Value, loop, anchor);
    var binary = (IrBinary)instruction;
    var left = MaterializeFirst(binary.Lhs, loop, anchor);
    var right = MaterializeFirst(binary.Rhs, loop, anchor);
    if (left is IrConstantInt l && right is IrConstantInt r)
      return Word(binary.Op switch {
        IrBinaryOp.Add => l.Value + r.Value,
        IrBinaryOp.Sub => l.Value - r.Value,
        IrBinaryOp.Mul => l.Value * r.Value,
        IrBinaryOp.Shl => l.Value << (int)r.Value,
        _ => throw new InvalidOperationException("non-affine packed address"),
      });
    if (binary.Op is IrBinaryOp.Add or IrBinaryOp.Sub && right is IrConstantInt { IsZero: true })
      return left;
    if (binary.Op == IrBinaryOp.Add && left is IrConstantInt { IsZero: true })
      return right;
    return block.InsertBefore(new IrBinary(binary.Op, left, right), anchor);
  }

  // Near address arithmetic is modulo 2^16. Prove an affine expression structurally;
  // sampling three iterations is insufficient (for example a cubic can agree at all three).
  private static (ushort First, ushort Step)? Affine(IrValue value, IrPhi counter, long start) {
    if (ReferenceEquals(value, counter))
      return (unchecked((ushort)start), 1);
    if (!value.Type.IsInteger || value.Type.Bits < 16)
      return null;
    if (value is IrConstantInt constant)
      return (unchecked((ushort)constant.Value), 0);
    if (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast)
      return Affine(cast.Value, counter, start);
    if (value is not IrBinary binary || Affine(binary.Lhs, counter, start) is not { } left
        || Affine(binary.Rhs, counter, start) is not { } right)
      return null;
    return binary.Op switch {
      IrBinaryOp.Add => (unchecked((ushort)(left.First + right.First)), unchecked((ushort)(left.Step + right.Step))),
      IrBinaryOp.Sub => (unchecked((ushort)(left.First - right.First)), unchecked((ushort)(left.Step - right.Step))),
      IrBinaryOp.Mul when right.Step == 0 => Scale(left, right.First),
      IrBinaryOp.Mul when left.Step == 0 => Scale(right, left.First),
      IrBinaryOp.Shl when binary.Rhs is IrConstantInt { Value: >= 0 and < 16 } shift
        => Scale(left, 1 << (int)shift.Value),
      _ => null,
    };
  }

  private static (ushort First, ushort Step) Scale((ushort First, ushort Step) affine, int scale)
    => (unchecked((ushort)(affine.First * scale)), unchecked((ushort)(affine.Step * scale)));
}
