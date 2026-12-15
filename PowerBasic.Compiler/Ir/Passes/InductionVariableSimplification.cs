using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0062 — replace a repeated affine expression of a counted-loop induction variable by its own
/// loop-carried recurrence.
///
/// <para>
/// For a counter <c>i[n+1] = i[n] + step</c>, every same-width integer expression
/// <c>f(i) = scale*i + offset</c> obeys
/// <c>f(i[n+1]) = f(i[n]) + scale*step</c> in the IR's modulo-2^width arithmetic. The pass therefore
/// computes the first value once, carries it through a header phi, and advances it with one add in the
/// latch. A body such as <c>j = 2*i + 3</c> loses the multiply and add on every iteration.
/// </para>
/// <para>
/// The constant counted-loop fast path accepts the loop counter, same-width integer constants, add/sub,
/// multiplication where one side is constant, and a constant left shift. Shared scalar evolution supplies
/// the counted-loop recurrence/trip proof; this pass keeps its own profitability-oriented affine expression
/// matcher because it also measures the arithmetic tree that will actually be rewritten.
/// O0110 extends that path to natural loops without an exact trip count and to invariant runtime
/// operands. Only pure, same-width arithmetic is prepared at the entering edge; neither the
/// counter nor the control flow is changed.
/// </para>
/// <para>
/// Profitability is equally conservative: a one-add offset such as <c>i + 3</c> is left alone because
/// turning one add into another add plus a carried phi buys nothing. Non-trivial constant scaling and
/// expression trees containing at least two arithmetic operations are reduced; a scale that collapses
/// to zero modulo the type width becomes a constant instead.
/// </para>
/// </summary>
public static class InductionVariableSimplification {

  private const int _MAX_AFFINE_DEPTH = 16;

  private readonly record struct Affine(
    long Scale,
    long Offset,
    int Cost,
    bool DependsOnCounter,
    bool HasExpensiveScale);

  /// <summary>Simplifies profitable affine derived induction values in <paramref name="fn"/>.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "ivsimplify", Run);
  }

  /// <summary>Simplifies derived induction values using cached loop/scalar-evolution facts.</summary>
  internal static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.Entry is null || fn.HasErrorHandler || fn.HasInlineAsm)
      return IrPassResult.Unchanged;

    var loops = analyses.Get(IrAnalyses.Loops);
    var scalarEvolution = analyses.Get(IrAnalyses.ScalarEvolution);
    // General roots go first: reducing just the constant-scaled child of a runtime-base
    // expression would hide the whole profitable affine tree behind a new phi.
    var changed = analyses.Get(IrAnalyses.Dominators) is { } dominators
      ? ReduceGeneral(fn, loops, scalarEvolution, dominators)
      : 0;
    foreach (var header in fn.Blocks.ToList()) {
      if (header.Parent is null
          || CountedLoop.Match(fn, header, loops, scalarEvolution) is not { } loop
          || !loop.TryConstantProgression(out var start, out var step))
        continue;

      var candidates = loop.Region
        .SelectMany(block => block.Instructions)
        .OfType<IrBinary>()
        .Where(root => root.Parent is not null && !root.HasNoUsers && root.Users.All(user => user is not IrPhi))
        .Select(root => (Root: root, Form: TryAffine(root, loop.Counter, root.Type, _MAX_AFFINE_DEPTH, out var form) ? form : (Affine?)null))
        .Where(candidate => candidate.Form is { } form && IsProfitable(form))
        .Select(candidate => (candidate.Root, Form: candidate.Form!.Value))
        .OrderByDescending(candidate => candidate.Form.Cost)
        .ToList();

      // One recurrence per (scale, width), not one per root. Two affine values with the same scale
      // differ by a constant at every iteration, so the second is the first plus that constant - and
      // an add where the value is used costs less than a second loop-carried register. Minting a phi
      // each time and leaving O0111 to merge them also relocates the compensating add into the loop
      // HEADER, which is where LoopUnroll requires nothing but phis, the compare and the branch.
      var carried = new Dictionary<(long Scale, string Type), (IrValue Value, long First)>();
      foreach (var (root, form) in candidates) {
        // A larger affine root may have been rewritten first and erased, dropping the only use of one
        // of its children. Do not mint a recurrence for work that is already dead.
        if (root.Parent is null || root.HasNoUsers || root.Users.Any(user => user is IrPhi))
          continue;

        Rewrite(loop, root, form, start, step, carried);
        ++changed;
      }
    }

    return changed == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(changed, IrAnalysisSets.Cfg);
  }

  private static bool TryAffine(IrValue value, IrPhi counter, IrType type, int depth, out Affine affine) {
    affine = default;
    if (depth <= 0 || !type.IsInteger || !Equals(value.Type, type))
      return false;

    if (ReferenceEquals(value, counter)) {
      affine = new(Scale: 1, Offset: 0, Cost: 0, DependsOnCounter: true, HasExpensiveScale: false);
      return true;
    }

    if (value is IrConstantInt constant) {
      affine = new(Scale: 0, Offset: IrConstFold.Wrap(constant.Value, type), Cost: 0,
        DependsOnCounter: false, HasExpensiveScale: false);
      return true;
    }

    if (value is not IrBinary binary
        || !TryAffine(binary.Lhs, counter, type, depth - 1, out var left)
        || !TryAffine(binary.Rhs, counter, type, depth - 1, out var right))
      return false;

    switch (binary.Op) {
      case IrBinaryOp.Add:
        affine = Add(left, right, type, subtractRight: false);
        return true;

      case IrBinaryOp.Sub:
        affine = Add(left, right, type, subtractRight: true);
        return true;

      case IrBinaryOp.Mul when !left.DependsOnCounter:
        affine = Scale(right, left.Offset, type, left.Cost + right.Cost + 1);
        return true;

      case IrBinaryOp.Mul when !right.DependsOnCounter:
        affine = Scale(left, right.Offset, type, left.Cost + right.Cost + 1);
        return true;

      case IrBinaryOp.Shl when !right.DependsOnCounter && right.Offset >= 0 && right.Offset < type.Bits:
        affine = Scale(left, unchecked(1L << (int)right.Offset), type, left.Cost + right.Cost + 1);
        return true;

      default:
        return false;
    }
  }

  private static Affine Add(Affine left, Affine right, IrType type, bool subtractRight) {
    var sign = subtractRight ? -1L : 1L;
    return new(
      Scale: WrapAdd(left.Scale, unchecked(sign * right.Scale), type),
      Offset: WrapAdd(left.Offset, unchecked(sign * right.Offset), type),
      Cost: left.Cost + right.Cost + 1,
      DependsOnCounter: left.DependsOnCounter || right.DependsOnCounter,
      HasExpensiveScale: left.HasExpensiveScale || right.HasExpensiveScale);
  }

  private static Affine Scale(Affine value, long factor, IrType type, int cost) => new(
    Scale: IrConstFold.Wrap(unchecked(value.Scale * factor), type),
    Offset: IrConstFold.Wrap(unchecked(value.Offset * factor), type),
    Cost: cost,
    DependsOnCounter: value.DependsOnCounter,
    HasExpensiveScale: value.HasExpensiveScale || (value.DependsOnCounter && factor is not (0 or 1)));

  private static bool IsProfitable(Affine form)
    => form.DependsOnCounter && (form.Scale == 0 || form.HasExpensiveScale || form.Cost >= 2);

  private static void Rewrite(
      CountedLoop loop,
      IrBinary root,
      Affine form,
      IrConstantInt start,
      IrConstantInt step,
      Dictionary<(long Scale, string Type), (IrValue Value, long First)> carried) {
    var type = root.Type;
    var first = IrConstFold.Wrap(unchecked(form.Scale * start.Value + form.Offset), type);
    var delta = IrConstFold.Wrap(unchecked(form.Scale * step.Value), type);
    var key = (form.Scale, type.ToString());

    IrValue replacement;
    if (delta == 0) {
      replacement = new IrConstantInt(type, first);
    } else if (carried.TryGetValue(key, out var existing)) {
      // Same scale, same step, so the two run in lockstep and their difference is the difference of
      // their first values. The add goes where the root was, not into the header: it belongs to the
      // iteration that reads it.
      var offset = IrConstFold.Wrap(unchecked(first - existing.First), type);
      if (offset == 0) {
        replacement = existing.Value;
      } else {
        var shifted = new IrBinary(IrBinaryOp.Add, existing.Value, new IrConstantInt(type, offset)) {
          Name = root.Name,
        };
        root.Parent!.InsertBefore(shifted, root);
        replacement = shifted;
      }
    } else {
      var derived = loop.Header.AppendPhi(new IrPhi(type) {
        Name = root.Name is null ? null : $"{root.Name}.iv",
      });
      var next = new IrBinary(IrBinaryOp.Add, derived, new IrConstantInt(type, delta));
      loop.Latch.InsertBefore(next, loop.Latch.Terminator!);
      derived.AddIncoming(new IrConstantInt(type, first), loop.Preheader);
      derived.AddIncoming(next, loop.Latch);
      carried[key] = (derived, first);
      replacement = derived;
    }

    var left = root.Lhs;
    var right = root.Rhs;
    root.ReplaceAllUsesWith(replacement);
    if (!root.HasNoUsers)
      return;

    root.EraseFromParent();
    EraseDeadArithmetic(left);
    EraseDeadArithmetic(right);
  }

  /// <summary>
  /// Removes only pure arithmetic that became unused because an affine root disappeared. This keeps
  /// nested canonical forms such as <c>(i &lt;&lt; 1) + i + 3</c> from being reconsidered as separate
  /// derived IVs later in the same candidate snapshot; ordinary DCE remains responsible for everything
  /// outside this expression tree.
  /// </summary>
  private static void EraseDeadArithmetic(IrValue value) {
    if (value is not IrBinary { Parent: not null, HasNoUsers: true } binary)
      return;
    var left = binary.Lhs;
    var right = binary.Rhs;
    binary.EraseFromParent();
    EraseDeadArithmetic(left);
    EraseDeadArithmetic(right);
  }

  private static long WrapAdd(long left, long right, IrType type)
    => IrConstFold.Wrap(unchecked(left + right), type);

  private readonly record struct GeneralForm(bool Depends, int Cost, bool HasScale) {
    public bool IsProfitable => this.Depends && (this.HasScale || this.Cost >= 2);
  }

  /// <summary>
  /// General additive recurrences do not need a trip count: the identity holds in the integer ring
  /// even on an iteration that exits early or wraps. Keep the constant fast path for sharing.
  /// </summary>
  private static int ReduceGeneral(IrFunction fn, IrLoopAnalysis loops, IrScalarEvolution evolution,
      IrDominators dominators) {
    var changed = 0;
    foreach (var loop in loops.Loops.OrderByDescending(loop => loop.Depth)) {
      if (loop.UniqueEnteringBlock is not { Terminator: not null } entry || loop.Latches is not [var latch])
        continue;
      var counted = CountedLoop.Match(fn, loop.Header, loops, evolution);
      var useConstantPath = counted is not null && counted.TryConstantProgression(out _, out _);
      foreach (var counter in loop.Header.Phis.ToList()) {
        if (counter.Type is not { IsInteger: true, Bits: 8 or 16 or 32 or 64 }
            || counter.IncomingFrom(entry) is not { } start || !Equals(start.Type, counter.Type)
            || !IsAvailable(start, loop, entry, dominators)
            || counter.IncomingFrom(latch) is not IrBinary update || !ReferenceEquals(update.Parent, latch))
          continue;
        var subtract = update.Op == IrBinaryOp.Sub && ReferenceEquals(update.Lhs, counter);
        if (!subtract && (update.Op != IrBinaryOp.Add
            || evolution.RecurrenceFor(counter)?.Update != update))
          continue;
        var step = ReferenceEquals(update.Lhs, counter) ? update.Rhs : update.Lhs;
        if (!Equals(step.Type, counter.Type) || !IsAvailable(step, loop, entry, dominators))
          continue;

        var candidates = fn.Blocks.Where(loop.Contains).SelectMany(block => block.Instructions)
          .OfType<IrBinary>()
          .Where(root => !root.HasNoUsers && root.Users.All(user => user is not IrPhi))
          .Select(root => (Root: root, Form: Classify(root, counter, loop, entry, dominators, _MAX_AFFINE_DEPTH)))
          .Where(candidate => candidate.Form is { IsProfitable: true })
          .OrderByDescending(candidate => candidate.Form!.Value.Cost)
          .ToList();

        foreach (var (root, _) in candidates) {
          if (root.Parent is null || root.HasNoUsers || root.Users.Any(user => user is IrPhi)
              || Classify(root, counter, loop, entry, dominators, _MAX_AFFINE_DEPTH) is not { IsProfitable: true })
            continue;
          // Leave the constant counted-loop cases to the existing sharing-aware matcher.
          if (useConstantPath && ReferenceEquals(counted!.Counter, counter)
              && TryAffine(root, counter, root.Type, _MAX_AFFINE_DEPTH, out _))
            continue;
          var delta = subtract ? Build(entry, IrBinaryOp.Sub, new IrConstantInt(counter.Type, 0), step) : step;
          RewriteGeneral(loop, entry, latch, root, counter, start, delta);
          ++changed;
        }
      }
    }
    return changed;
  }

  private static bool IsAvailable(IrValue value, IrLoopAnalysis.Loop loop, IrBasicBlock entry,
      IrDominators dominators)
    => IrScalarEvolution.IsLoopInvariant(value, loop)
       && (value is not IrInstruction || value is IrInstruction { Parent: { } block }
           && dominators.Dominates(block, entry));

  private static GeneralForm? Classify(IrValue value, IrPhi counter, IrLoopAnalysis.Loop loop,
      IrBasicBlock entry, IrDominators dominators, int depth) {
    if (depth <= 0 || !Equals(value.Type, counter.Type))
      return null;
    if (ReferenceEquals(value, counter))
      return new(true, 0, false);
    if (IsAvailable(value, loop, entry, dominators))
      return new(false, 0, false);
    if (value is not IrBinary { Parent: { } parent } binary || !loop.Contains(parent)
        || Classify(binary.Lhs, counter, loop, entry, dominators, depth - 1) is not { } left
        || Classify(binary.Rhs, counter, loop, entry, dominators, depth - 1) is not { } right)
      return null;

    var depends = left.Depends || right.Depends;
    var hasScale = left.HasScale || right.HasScale;
    var cost = left.Cost + right.Cost + 1;
    return binary.Op switch {
      IrBinaryOp.Add or IrBinaryOp.Sub => new(depends, cost, hasScale),
      IrBinaryOp.Mul when !left.Depends || !right.Depends => new(depends, cost, hasScale || depends),
      IrBinaryOp.Shl when binary.Rhs is IrConstantInt shift && shift.Value >= 0 && shift.Value < value.Type.Bits
        => new(depends, cost, hasScale || depends),
      _ => null,
    };
  }

  private static void RewriteGeneral(IrLoopAnalysis.Loop loop, IrBasicBlock entry, IrBasicBlock latch,
      IrBinary root, IrPhi counter, IrValue start, IrValue step) {
    var (first, delta) = Expand(root, counter, start, step, loop, entry);
    IrValue replacement = first;
    if (delta is not IrConstantInt { IsZero: true }) {
      var derived = loop.Header.AppendPhi(new IrPhi(root.Type) {
        Name = root.Name is null ? null : $"{root.Name}.iv",
      });
      var next = latch.InsertBefore(new IrBinary(IrBinaryOp.Add, derived, delta), latch.Terminator!);
      derived.AddIncoming(first, entry);
      derived.AddIncoming(next, latch);
      replacement = derived;
    }
    var left = root.Lhs;
    var right = root.Rhs;
    root.ReplaceAllUsesWith(replacement);
    root.EraseFromParent();
    EraseDeadGeneral(left, loop);
    EraseDeadGeneral(right, loop);
  }

  /// <summary>Expand a proven affine tree into its value on entry and its constant-in-the-loop delta.</summary>
  private static (IrValue First, IrValue Delta) Expand(IrValue value, IrPhi counter, IrValue start,
      IrValue step, IrLoopAnalysis.Loop loop, IrBasicBlock entry) {
    if (ReferenceEquals(value, counter))
      return (start, step);
    if (IrScalarEvolution.IsLoopInvariant(value, loop))
      return (value, new IrConstantInt(value.Type, 0));

    var binary = (IrBinary)value;
    var left = Expand(binary.Lhs, counter, start, step, loop, entry);
    var right = Expand(binary.Rhs, counter, start, step, loop, entry);
    var first = Build(entry, binary.Op, left.First, right.First);
    // At most one factor varies, so the cross term is zero. No memory operation is expanded.
    var delta = binary.Op switch {
      IrBinaryOp.Mul => Build(entry, IrBinaryOp.Add,
        Build(entry, IrBinaryOp.Mul, left.Delta, right.First),
        Build(entry, IrBinaryOp.Mul, left.First, right.Delta)),
      IrBinaryOp.Shl => Build(entry, IrBinaryOp.Shl, left.Delta, right.First),
      _ => Build(entry, binary.Op, left.Delta, right.Delta),
    };
    return (first, delta);
  }

  private static IrValue Build(IrBasicBlock entry, IrBinaryOp op, IrValue left, IrValue right) {
    if (left is IrConstantInt l && right is IrConstantInt r) {
      var result = op switch {
        IrBinaryOp.Add => unchecked(l.Value + r.Value),
        IrBinaryOp.Sub => unchecked(l.Value - r.Value),
        IrBinaryOp.Mul => unchecked(l.Value * r.Value),
        IrBinaryOp.Shl => unchecked(l.Value << (int)r.Value),
        _ => throw new InvalidOperationException("Not affine arithmetic"),
      };
      return new IrConstantInt(left.Type, IrConstFold.Wrap(result, left.Type));
    }
    if (right is IrConstantInt { IsZero: true } && op is IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Shl)
      return left;
    if (left is IrConstantInt { IsZero: true } && op == IrBinaryOp.Add)
      return right;
    if (op == IrBinaryOp.Mul) {
      if (left is IrConstantInt { IsZero: true } || right is IrConstantInt { IsZero: true })
        return new IrConstantInt(left.Type, 0);
      if (left is IrConstantInt { Value: 1 })
        return right;
      if (right is IrConstantInt { Value: 1 })
        return left;
    }
    if (left is IrConstantInt { IsZero: true } && op == IrBinaryOp.Shl)
      return left;
    return entry.InsertBefore(new IrBinary(op, left, right), entry.Terminator!);
  }

  private static void EraseDeadGeneral(IrValue value, IrLoopAnalysis.Loop loop) {
    if (value is not IrBinary { Parent: { } parent, HasNoUsers: true } binary || !loop.Contains(parent)
        || binary.Op is not (IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl))
      return;
    var left = binary.Lhs;
    var right = binary.Rhs;
    binary.EraseFromParent();
    EraseDeadGeneral(left, loop);
    EraseDeadGeneral(right, loop);
  }
}
