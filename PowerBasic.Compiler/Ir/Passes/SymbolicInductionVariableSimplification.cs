using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>Extends O0062 to invariant SSA coefficients and width-changing affine expressions.</summary>
internal static class SymbolicInductionVariableSimplification {
  private abstract record Recipe(IrType Type);
  private sealed record Leaf(IrValue Value) : Recipe(Value.Type);
  private sealed record Binary(IrBinaryOp Op, Recipe Left, Recipe Right) : Recipe(Left.Type);
  private sealed record Cast(IrCastOp Op, Recipe Input, IrType Target) : Recipe(Target);
  private sealed record Counter(IrLoopAnalysis.Loop Loop, IrPhi Phi, IrValue Start, IrValue Step, IrBinary Update,
    bool Decrements);
  private sealed record Form(Recipe First, Recipe Delta, bool Varies, int Cost, bool Expensive, bool Extended);

  internal static int Run(IrLoopAnalysis loops, IrScalarEvolution evolution, IrDominators dominators) {
    var changed = 0;
    foreach (var loop in loops.Loops) {
      if (loop.Preheader is not { } preheader || loop.Latches.Count != 1)
        continue;
      var recurrences = evolution.RecurrencesFor(loop);
      // A runtime-step dispatch can compare the step in the header and the counter in a
      // successor. A unique additive recurrence still suffices for modular strength reduction.
      var counter = loop.Header.Terminator is IrCondBr { Condition: IrCmp cmp }
        ? new[] { cmp.Lhs, cmp.Rhs }.OfType<IrPhi>()
          .Select(phi => CounterFor(phi, loop, preheader, evolution)).FirstOrDefault(c => c is not null)
        : null;
      counter ??= recurrences.Count == 1 ? CounterFor(recurrences[0].Phi, loop, preheader, evolution) : null;
      if (counter is null || !Supported(counter.Phi.Type)
          || !Available(counter.Start, loop, preheader, dominators)
          || !Available(counter.Step, loop, preheader, dominators)
          || !ReferenceEquals(counter.Phi.IncomingFrom(preheader), counter.Start)
          || !ReferenceEquals(counter.Phi.IncomingFrom(loop.Latches[0]), counter.Update)
          || !(ReferenceEquals(counter.Update.Lhs, counter.Phi) && ReferenceEquals(counter.Update.Rhs, counter.Step)
            || !counter.Decrements && ReferenceEquals(counter.Update.Rhs, counter.Phi)
              && ReferenceEquals(counter.Update.Lhs, counter.Step)))
        continue;

      var trips = evolution.ExactTripCount(loop);
      var roots = loop.Blocks.SelectMany(block => block.Instructions)
        .OfType<IrBinary>()
        .Where(IsValueRoot)
        .Select(root => (Root: root, Form: Analyze(root, counter, preheader, dominators, trips, 16)))
        .Where(pair => pair.Form is { Varies: true, Extended: true } form
          && (form.Expensive || form.Cost >= 2 || IsZero(form.Delta)))
        .OrderByDescending(pair => pair.Form!.Cost).ToList();
      var emitted = new Dictionary<Recipe, IrValue>();
      var carried = new Dictionary<(Recipe First, Recipe Delta), IrValue>();
      foreach (var (root, form) in roots) {
        if (root.Parent is null || !IsValueRoot(root))
          continue;
        var affine = form!;
        var key = (affine.First, affine.Delta);
        if (!carried.TryGetValue(key, out var replacement)) {
          var first = Emit(affine.First, preheader, emitted);
          if (IsZero(affine.Delta)) {
            replacement = first;
          } else {
            var delta = Emit(affine.Delta, preheader, emitted);
            var phi = loop.Header.AppendPhi(new IrPhi(root.Type) {
              Name = root.Name is null ? null : $"{root.Name}.iv",
            });
            var latch = loop.Latches[0];
            var next = latch.InsertBefore(new IrBinary(IrBinaryOp.Add, phi, delta), latch.Terminator!);
            phi.AddIncoming(first, preheader);
            phi.AddIncoming(next, latch);
            replacement = phi;
          }
          carried.Add(key, replacement);
        }
        root.ReplaceAllUsesWith(replacement);
        EraseDead(root, loop);
        ++changed;
      }
    }
    return changed;
  }

  /// <summary>
  /// The shared additive recurrence of <paramref name="phi"/>, or a decrementing counter
  /// <c>i = i - step</c> with a loop-invariant step. Scalar evolution models only additions; a
  /// runtime decrement stays a subtraction in the IR, and its delta is simply <c>0 - step</c>.
  /// </summary>
  private static Counter? CounterFor(IrPhi phi, IrLoopAnalysis.Loop loop, IrBasicBlock preheader,
      IrScalarEvolution evolution) {
    if (evolution.RecurrenceFor(phi) is { } recurrence)
      return ReferenceEquals(recurrence.Loop, loop)
        ? new(loop, phi, recurrence.Start, recurrence.Step, recurrence.Update, false)
        : null;
    var latch = loop.Latches[0];
    return ReferenceEquals(phi.Parent, loop.Header) && phi.Type.IsInteger
        && phi.IncomingFrom(preheader) is { } start
        && phi.IncomingFrom(latch) is IrBinary { Op: IrBinaryOp.Sub } update
        && ReferenceEquals(update.Parent, latch) && ReferenceEquals(update.Lhs, phi)
        && Equals(update.Type, phi.Type) && Equals(update.Rhs.Type, phi.Type)
        && IrScalarEvolution.IsLoopInvariant(update.Rhs, loop)
      ? new(loop, phi, start, update.Rhs, update, true)
      : null;
  }

  // Keep the symbolic extension on complete value expressions: a value that is stored, returned,
  // compared, passed to a call or converted to floating point, and possibly carried by a phi as
  // well - which is how a BASIC variable assigned in the body reaches the code after the loop.
  // Counter-indexed address trees are the input to packed-loop recognition, native address
  // induction and BASIC subscript reconstruction, and reach their consumer through an integer
  // cast, a GEP or further arithmetic. Partial arithmetic trees can likewise be target idioms
  // (e.g. the wide product in a multiply-high reciprocal division). Replacing either with a phi
  // prematurely destroys information those consumers require, so any such user disqualifies the
  // root. A value only carried by phis is O0111's reconstruction and is left to it.
  private static bool IsValueRoot(IrBinary root) {
    var observed = false;
    foreach (var user in root.Users)
      switch (user) {
        case IrStore store when ReferenceEquals(store.Value, root) && !ReferenceEquals(store.Pointer, root):
        case IrRet:
        case IrCmp:
        case IrCast { Op: IrCastOp.SIToFP or IrCastOp.UIToFP }:
        case IrCall call when !ReferenceEquals(call.Callee, root):
          observed = true;
          break;
        case IrPhi:
          break;
        default:
          return false;
      }
    return observed;
  }

  private static bool Supported(IrType type) => type.IsInteger && type.Bits is 8 or 16 or 32 or 64;

  private static bool Available(IrValue value, IrLoopAnalysis.Loop loop, IrBasicBlock preheader,
      IrDominators dominators) => value is IrConstantInt or IrArgument
    || value is IrInstruction { Parent: { } parent } && !loop.Contains(parent)
      && dominators.Dominates(parent, preheader);

  private static Form? Analyze(IrValue value, Counter counter, IrBasicBlock preheader,
      IrDominators dominators, long? trips, int depth) {
    if (depth <= 0 || !Supported(value.Type))
      return null;
    if (ReferenceEquals(value, counter.Phi))
      return new(new Leaf(counter.Start),
        counter.Decrements ? Combine(IrBinaryOp.Sub, Constant(counter.Phi.Type, 0), new Leaf(counter.Step))
          : new Leaf(counter.Step), true, 0, false,
        counter.Start is not IrConstantInt || counter.Step is not IrConstantInt);
    if (Available(value, counter.Loop, preheader, dominators))
      return new(new Leaf(value), Constant(value.Type, 0), false, 0, false, value is not IrConstantInt);

    if (value is IrCast cast) {
      var input = Analyze(cast.Value, counter, preheader, dominators, trips, depth - 1);
      return input is null ? null : Convert(cast, input, trips);
    }
    if (value is not IrBinary binary || !Equals(binary.Lhs.Type, value.Type)
        || !Equals(binary.Rhs.Type, value.Type))
      return null;
    var left = Analyze(binary.Lhs, counter, preheader, dominators, trips, depth - 1);
    var right = Analyze(binary.Rhs, counter, preheader, dominators, trips, depth - 1);
    if (left is null || right is null)
      return null;
    var cost = left.Cost + right.Cost + 1;
    var expensive = left.Expensive || right.Expensive;
    var extended = left.Extended || right.Extended;
    var varies = left.Varies || right.Varies;
    switch (binary.Op) {
      case IrBinaryOp.Add:
      case IrBinaryOp.Sub:
        return new(Combine(binary.Op, left.First, right.First), Combine(binary.Op, left.Delta, right.Delta),
          varies, cost, expensive, extended);
      case IrBinaryOp.Mul when !left.Varies || !right.Varies:
        var delta = left.Varies ? Combine(binary.Op, left.Delta, right.First)
          : Combine(binary.Op, left.First, right.Delta);
        var factor = left.Varies ? right.First : left.First;
        return new(Combine(binary.Op, left.First, right.First), delta, varies, cost,
          expensive || varies && !IsZero(factor) && !IsOne(factor), extended);
      case IrBinaryOp.Shl when !right.Varies && GetConstant(right.First) is { } shift
          && shift.Value >= 0 && shift.Value < value.Type.Bits:
        var scale = Constant(value.Type, unchecked(1L << (int)shift.Value));
        return new(Combine(IrBinaryOp.Mul, left.First, scale), Combine(IrBinaryOp.Mul, left.Delta, scale),
          left.Varies, cost, expensive || left.Varies && shift.Value != 0, extended);
      default:
        return null;
    }
  }

  private static Form? Convert(IrCast cast, Form input, long? trips) {
    if (cast.Op == IrCastOp.Trunc && cast.Type.Bits < cast.Value.Type.Bits)
      return new(ConvertRecipe(cast.Op, input.First, cast.Type), ConvertRecipe(cast.Op, input.Delta, cast.Type),
        input.Varies, input.Cost + 1, input.Expensive, true);
    if (cast.Op is not (IrCastOp.SExt or IrCastOp.ZExt) || cast.Type.Bits <= cast.Value.Type.Bits)
      return null;
    if (!input.Varies)
      return new(ConvertRecipe(cast.Op, input.First, cast.Type), Constant(cast.Type, 0),
        false, input.Cost + 1, input.Expensive, true);
    // Widening does not commute with modular wrap. Prove that the source progression stays
    // inside the appropriate signed/unsigned interval through the final header visit.
    if (trips is not { } count || GetConstant(input.First) is not { } first
        || GetConstant(input.Delta) is not { } delta)
      return null;
    var bits = cast.Value.Type.Bits;
    var unsigned = cast.Op == IrCastOp.ZExt;
    Int128 start = unsigned ? (Int128)first.ZeroExtended : IrConstFold.Wrap(first.Value, first.Type);
    Int128 step = IrConstFold.Wrap(delta.Value, delta.Type);
    var end = start + step * count;
    Int128 min = unsigned ? 0 : -((Int128)1 << (bits - 1));
    Int128 max = unsigned ? ((Int128)1 << bits) - 1 : ((Int128)1 << (bits - 1)) - 1;
    if (start < min || start > max || end < min || end > max)
      return null;
    return new(Constant(cast.Type, unchecked((long)start)), Constant(cast.Type, unchecked((long)step)),
      true, input.Cost + 1, input.Expensive, true);
  }

  private static Recipe Constant(IrType type, long value) => new Leaf(new IrConstantInt(type, IrConstFold.Wrap(value, type)));
  private static IrConstantInt? GetConstant(Recipe recipe) => (recipe as Leaf)?.Value as IrConstantInt;
  private static bool IsZero(Recipe recipe) => GetConstant(recipe)?.IsZero == true;
  private static bool IsOne(Recipe recipe) => GetConstant(recipe)?.Value == 1;

  private static Recipe Combine(IrBinaryOp op, Recipe left, Recipe right) {
    if (GetConstant(left) is { } l && GetConstant(right) is { } r)
      return Constant(left.Type, op switch {
        IrBinaryOp.Add => unchecked(l.Value + r.Value),
        IrBinaryOp.Sub => unchecked(l.Value - r.Value),
        IrBinaryOp.Mul => unchecked(l.Value * r.Value),
        _ => throw new InvalidOperationException(),
      });
    if (op == IrBinaryOp.Mul) {
      if (IsZero(left) || IsZero(right)) return Constant(left.Type, 0);
      if (IsOne(left)) return right;
      if (IsOne(right)) return left;
    }
    if (op == IrBinaryOp.Add && IsZero(left)) return right;
    if (op is IrBinaryOp.Add or IrBinaryOp.Sub && IsZero(right)) return left;
    return new Binary(op, left, right);
  }

  private static Recipe ConvertRecipe(IrCastOp op, Recipe input, IrType target) {
    if (GetConstant(input) is { } c)
      return Constant(target, op == IrCastOp.ZExt ? unchecked((long)c.ZeroExtended)
        : IrConstFold.Wrap(c.Value, c.Type));
    return new Cast(op, input, target);
  }

  private static IrValue Emit(Recipe recipe, IrBasicBlock preheader, Dictionary<Recipe, IrValue> emitted) {
    if (recipe is Leaf leaf)
      return leaf.Value;
    if (emitted.TryGetValue(recipe, out var existing))
      return existing;
    IrInstruction instruction = recipe switch {
      Binary b => new IrBinary(b.Op, Emit(b.Left, preheader, emitted), Emit(b.Right, preheader, emitted)),
      Cast c => new IrCast(c.Op, Emit(c.Input, preheader, emitted), c.Type),
      _ => throw new InvalidOperationException(),
    };
    preheader.InsertBefore(instruction, preheader.Terminator!);
    emitted.Add(recipe, instruction);
    return instruction;
  }

  private static void EraseDead(IrValue value, IrLoopAnalysis.Loop loop) {
    if (value is not IrInstruction { Parent: { } parent, HasNoUsers: true } instruction
        || !loop.Contains(parent)
        || instruction is not (IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl }
          or IrCast { Op: IrCastOp.Trunc or IrCastOp.SExt or IrCastOp.ZExt }))
      return;
    var operands = instruction.Operands.ToArray();
    instruction.EraseFromParent();
    foreach (var operand in operands)
      EraseDead(operand, loop);
  }
}
