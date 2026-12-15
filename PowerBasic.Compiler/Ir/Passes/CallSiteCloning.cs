using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0160 — bounded specialization of direct calls by proven value and memory facts.</summary>
public static class CallSiteCloning {

  private const string _MARKER = "$o0160$shape";
  private const int _MAX_BODY = 48;
  private const int _MAX_CLONES = 3;
  private const int _MAX_MODULE_GROWTH = 384;

  private sealed record Reload(IrLoad First, IrStore Store, IrLoad Last);
  private sealed record Shape(List<IrCall> Calls, bool?[] Outcomes, bool[] Disjoint, IrConstantInt?[] Bounds) {
    public int Benefit => this.Outcomes.Count(outcome => outcome.HasValue) + this.Disjoint.Count(fact => fact);
    // Exact loop bounds expose unrolling and bulk-memory idioms; this is a bounded static speed estimate.
    public int Score => this.Benefit + 24 * this.Bounds.Count(bound => bound is not null);
  }

  /// <summary>Rebinds only proven call shapes; the general definition and ABI are retained.</summary>
  public static int Run(IrModule module)
    => Run(module, new IrModuleAnalysisManager(module)).Changes;

  /// <summary>Uses the shared module graph and program-point facts for call specialization.</summary>
  public static IrModulePassResult Run(IrModule module, IrModuleAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(module);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(module, analyses.Module))
      throw new ArgumentException("Module analysis manager belongs to a different module.", nameof(analyses));
    if (!module.OwnsProcedureAbi)
      return IrModulePassResult.Unchanged;

    var budget = _MAX_MODULE_GROWTH - module.Functions
      .Where(function => function.Name.Contains(_MARKER, StringComparison.Ordinal))
      .Sum(function => function.AllInstructions.Count());
    var changed = 0;
    foreach (var source in module.Functions.ToList()) {
      if (budget <= 0)
        break;
      if (!CanClone(module, source))
        continue;
      var size = source.AllInstructions.Count();
      if (size > budget)
        continue;
      var graph = analyses.Get(IrModuleAnalyses.CallGraph);
      var calls = graph.DirectCallsTo(source);
      if (calls.Count == 0 || calls.Any(call => !IsExactCall(source, call)) || IsRecursive(graph, source))
        continue;

      var comparisons = source.AllInstructions.OfType<IrCmp>().Where(cmp => !cmp.HasNoUsers).ToArray();
      var reloads = FindReloads(source).ToArray();
      if (comparisons.Length + reloads.Length == 0)
        continue;
      var functionAnalyses = analyses.Get(IrModuleAnalyses.FunctionAnalyses);
      var loops = functionAnalyses[source].Get(IrAnalyses.Loops);
      var loopParameters = FindLoopParameters(loops, comparisons);
      var shapes = FindShapes(source, calls, comparisons, reloads, loopParameters, functionAnalyses);
      // Keep at least one group on the original. Static call frequency is a deliberately
      // conservative proxy: require the number of eliminated operations to pay for the body.
      var ranked = shapes.OrderByDescending(shape => (long)shape.Score * shape.Calls.Count).ToList();
      var clones = 0;
      foreach (var shape in ranked.Take(Math.Min(_MAX_CLONES, Math.Max(0, ranked.Count - 1)))) {
        if (shape.Score == 0 || size > budget || (long)shape.Score * shape.Calls.Count < size - shape.Benefit)
          continue;
        var clone = Clone(module, source, shape, comparisons, reloads);
        foreach (var call in shape.Calls)
          call.SetOperand(0, clone);
        budget -= size;
        ++clones;
        ++changed;
      }
      if (clones < _MAX_CLONES && size <= budget
          && TryCloneGuarded(module, source, calls, comparisons, reloads, size, loops, functionAnalyses)) {
        budget -= size;
        ++clones;
        ++changed;
      }
      if (clones > 0)
        // Rebinding or versioning a call changes module summaries and can change caller CFGs.
        analyses.Invalidate(IrModulePreservedAnalyses.None);
    }
    return changed == 0 ? IrModulePassResult.Unchanged : IrModulePassResult.Changed(changed);
  }

  private static bool CanClone(IrModule module, IrFunction source)
    => !source.IsDeclaration && !source.NoInline && !source.IsVarArgs && !source.ReturnsClosure
       && !source.HasErrorHandler && !source.HasInlineAsm && !source.MayGainCallers
       && source.ClonedFrom is null && !ContextSensitiveCloning.IsGeneratedClone(source)
       && !source.Name.Equals("main", StringComparison.OrdinalIgnoreCase)
       && !source.Name.Contains(_MARKER, StringComparison.Ordinal)
       && !module.Functions.Any(function => function.Name.StartsWith(source.Name + _MARKER, StringComparison.Ordinal))
       && source.AddressTakenBlocks().Count == 0
       && source.AllInstructions.Count() <= _MAX_BODY
       && source.AllInstructions.All(instruction => instruction is IrFNeg or IrBinary or IrCmp or IrCast
         or IrAlloca or IrLoad or IrStore or IrGep or IrFarPtr or IrSelect or IrCall or IrRet or IrBr
         or IrCondBr or IrSwitch or IrUnreachable or IrPhi);

  private static bool IsRecursive(IrCallGraph graph, IrFunction source) {
    var seen = new HashSet<IrFunction>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<IrFunction>(graph.DirectCalleesOf(source));
    while (pending.TryPop(out var function)) {
      if (ReferenceEquals(function, source))
        return true;
      if (seen.Add(function))
        foreach (var callee in graph.DirectCalleesOf(function))
          pending.Push(callee);
    }
    return false;
  }

  private static bool IsExactCall(IrFunction source, IrCall call)
    => call.ArgCount == source.Parameters.Count && Equals(call.Type, source.ReturnType)
       && call.Convention == source.Convention
       && Enumerable.Range(0, call.ArgCount).All(index =>
         Equals(call.GetOperand(index + 1).Type, source.Parameters[index].Type));

  private static IEnumerable<Reload> FindReloads(IrFunction source) {
    foreach (var block in source.Blocks) {
      var instructions = block.Instructions.ToList();
      for (var i = 2; i < instructions.Count; ++i)
        if (instructions[i - 2] is IrLoad first && instructions[i - 1] is IrStore store
            && instructions[i] is IrLoad last && !last.HasNoUsers
            && first.Pointer is IrArgument && store.Pointer is IrArgument
            && !ReferenceEquals(first.Pointer, store.Pointer)
            && ReferenceEquals(first.Pointer, last.Pointer) && Equals(first.Type, last.Type)
            && first.Type.IsInteger && store.Value.Type.IsInteger)
          yield return new(first, store, last);
    }
  }

  private static List<Shape> FindShapes(IrFunction source, IReadOnlyList<IrCall> calls,
      IReadOnlyList<IrCmp> comparisons, IReadOnlyList<Reload> reloads, IReadOnlySet<int> loopParameters,
      IReadOnlyDictionary<IrFunction, IrAnalysisManager> functionAnalyses) {
    var shapes = new Dictionary<string, Shape>(StringComparer.Ordinal);
    foreach (var call in calls) {
      var outcomes = new bool?[comparisons.Count];
      var disjoint = new bool[reloads.Count];
      var bounds = new IrConstantInt?[source.Parameters.Count];
      if (call.Parent is { Parent: { } caller } block && !ReferenceEquals(caller, source)
          && !caller.HasErrorHandler && !caller.HasInlineAsm && caller.ClonedFrom is null
          && !ContextSensitiveCloning.IsGeneratedClone(caller)) {
        var analyses = functionAnalyses[caller];
        var facts = analyses.Get(IrAnalyses.Facts);
        foreach (var index in loopParameters) {
          var actual = call.GetOperand(index + 1);
          var range = facts.RangeAt(actual, block);
          if (!range.IsEmpty && range.Lo == range.Hi && ValueRange.OfType(actual.Type).Contains(range.Lo))
            bounds[index] = new IrConstantInt(actual.Type, range.Lo);
        }
        for (var i = 0; i < comparisons.Count; ++i)
          outcomes[i] = Decide(comparisons[i], call, block, facts);
        for (var i = 0; i < reloads.Count; ++i) {
          var reload = reloads[i];
          disjoint[i] = IsDisjoint(call, reload, analyses.Get(IrAnalyses.PointerIdentity));
        }
      }

      var key = string.Concat(outcomes.Select(outcome => outcome is true ? '1' : outcome is false ? '0' : '?'))
        + string.Concat(disjoint.Select(fact => fact ? '1' : '?'))
        + string.Join(";", bounds.Select(bound => bound is null ? "?" :
          bound.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
      if (!shapes.TryGetValue(key, out var shape))
        shapes.Add(key, shape = new Shape([], outcomes, disjoint, bounds));
      shape.Calls.Add(call);
    }
    return shapes.Values.ToList();
  }

  private static HashSet<int> FindLoopParameters(IrLoopAnalysis loops, IReadOnlyList<IrCmp> comparisons) {
    return comparisons.Where(cmp => loops.Loops.Any(loop => loop.Blocks.Contains(cmp.Parent!)))
      .SelectMany(cmp => new[] { cmp.Lhs, cmp.Rhs })
      .OfType<IrArgument>()
      .Where(argument => argument.Type.IsInteger && argument.Type.Bits is > 1 and < 64)
      .Select(argument => argument.Index).ToHashSet();
  }

  private static IrValue? ArgumentAt(IrCall call, IrValue value)
    => value switch {
      IrArgument argument => call.GetOperand(argument.Index + 1),
      IrConstantInt => value,
      _ => null,
    };

  private static bool? Decide(IrCmp comparison, IrCall call, IrBasicBlock block, IrValueFacts facts) {
    if (comparison.Lhs.Type.IsInteger && comparison.Rhs.Type.IsInteger
        && ArgumentAt(call, comparison.Lhs) is { } left && ArgumentAt(call, comparison.Rhs) is { } right
        && Equals(left.Type, right.Type) && left.Type.Bits is > 1 and < 64) {
      var l = facts.RangeAt(left, block);
      var r = facts.RangeAt(right, block);
      // Signed ordering of an unsigned mathematical interval is valid only below its sign bit.
      if (comparison.Pred is IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge) {
        if ((!left.Type.Signed && l.Hi >= (1L << (left.Type.Bits - 1)))
            || (!right.Type.Signed && r.Hi >= (1L << (right.Type.Bits - 1))))
          return null;
      }
      return IrRangeAnalysis.DecideFrom(comparison.Pred, l, r);
    }

    return IrAlignmentAnalysis.DecideWithMinimum(comparison,
      pointer => pointer is IrArgument && ArgumentAt(call, pointer) is { } actual
        ? facts.AlignmentAt(actual, block) : 1);
  }

  private static IrFunction Clone(IrModule module, IrFunction source, Shape shape,
      IReadOnlyList<IrCmp> comparisons, IReadOnlyList<Reload> reloads) {
    var parameters = source.Parameters.Select(parameter =>
      new IrArgument(parameter.Type, parameter.Index, parameter.Name)).ToList();
    var ordinal = 1;
    while (module.FindFunction(source.Name + _MARKER + ordinal) is not null)
      ++ordinal;
    var clone = module.AddFunction(new IrFunction(source.Name + _MARKER + ordinal, source.ReturnType, parameters) {
      Convention = source.Convention,
      ClonedFrom = source.Name,
    });
    var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < parameters.Count; ++i)
      seed[source.Parameters[i]] = shape.Bounds[i] is { } bound ? bound : parameters[i];
    IrCloner.Clone(clone, source.Blocks, seed, "", out var values);

    for (var i = 0; i < comparisons.Count; ++i)
      if (shape.Outcomes[i] is { } outcome) {
        var comparison = (IrCmp)values[comparisons[i]];
        comparison.ReplaceAllUsesWith(IrBuilder.ConstBool(outcome));
        comparison.EraseFromParent();
      }
    // Process backwards so a first load can itself be the last load of an earlier triple.
    for (var i = reloads.Count - 1; i >= 0; --i)
      if (shape.Disjoint[i]) {
        var last = (IrLoad)values[reloads[i].Last];
        last.ReplaceAllUsesWith(values[reloads[i].First]);
        last.EraseFromParent();
      }

    return clone;
  }

  private static bool TryCloneGuarded(IrModule module, IrFunction source, IReadOnlyList<IrCall> calls,
      IReadOnlyList<IrCmp> comparisons, IReadOnlyList<Reload> reloads, int size, IrLoopAnalysis loops,
      IReadOnlyDictionary<IrFunction, IrAnalysisManager> functionAnalyses) {
    // A runtime guard is not worth a single straight-line reload. A natural loop gives a
    // static reuse opportunity; charge fourteen operations for the guard and one body copy.
    for (var index = 0; index < reloads.Count; ++index) {
      var reload = reloads[index];
      if (!loops.Loops.Any(loop => loop.Blocks.Contains(reload.Last.Parent!)))
        continue;
      var guarded = calls.Where(call => ReferenceEquals(call.Callee, source) && CanGuard(call, reload, functionAnalyses)).ToList();
      if (guarded.Count == 0 || 24L * guarded.Count < 14L * guarded.Count + size - 1)
        continue;
      var disjoint = new bool[reloads.Count];
      disjoint[index] = true;
      var shape = new Shape([], new bool?[comparisons.Count], disjoint, new IrConstantInt?[source.Parameters.Count]);
      var clone = Clone(module, source, shape, comparisons, reloads);
      foreach (var call in guarded)
        SpeculativeDevirtualization.VersionCall(call, clone, block => BuildGuard(block, call, reload), ".o0160");
      return true;
    }
    return false;
  }

  private static bool IsDisjoint(IrCall call, Reload reload, IrPointerIdentityAnalysis identities) {
    var left = ArgumentAt(call, reload.First.Pointer)!;
    var right = ArgumentAt(call, reload.Store.Pointer)!;
    if (left.Type.AddressSpace != 0 || right.Type.AddressSpace != 0
        || IrAliasAnalysis.Alias(left, reload.First.Type, right, reload.Store.Value.Type, identities)
          != IrAliasResult.NoAlias)
      return false;
    if (identities.TryResolve(left) is not { IsUniqueObject: true } a
        || identities.TryResolve(right) is not { IsUniqueObject: true } b)
      return false;
    if (!ReferenceEquals(a.Root, b.Root))
      return true;
    if (a.ByteOffset is not { } offsetA || b.ByteOffset is not { } offsetB
        || IrAliasAnalysis.StorageBytes(reload.First.Type) is not { } widthA
        || IrAliasAnalysis.StorageBytes(reload.Store.Value.Type) is not { } widthB)
      return false;
    // A mathematical GEP displacement can wrap in a near address. Reject distances
    // whose modular interpretation could overlap the other access on a 16-bit target.
    var distance = (Int128)offsetB - offsetA;
    return distance >= widthA && distance <= 65536 - widthB
      || distance <= -widthB && distance >= widthA - 65536;
  }

  private static bool CanGuard(IrCall call, Reload reload,
      IReadOnlyDictionary<IrFunction, IrAnalysisManager> functionAnalyses) {
    if (call.Parent is not { Parent: { } caller, Terminator: not null }
        || ReferenceEquals(caller, call.Callee) || caller.HasErrorHandler || caller.HasInlineAsm
        || caller.ClonedFrom is not null || ContextSensitiveCloning.IsGeneratedClone(caller)
        || caller.AddressTakenBlocks().Count != 0)
      return false;
    var left = ArgumentAt(call, reload.First.Pointer)!;
    var right = ArgumentAt(call, reload.Store.Pointer)!;
    if (left.Type.AddressSpace != 0 || right.Type.AddressSpace != 0
        || IrAliasAnalysis.StorageBytes(reload.First.Type) is not (> 0 and <= 8)
        || IrAliasAnalysis.StorageBytes(reload.Store.Value.Type) is not (> 0 and <= 8))
      return false;
    var identity = functionAnalyses[caller].Get(IrAnalyses.PointerIdentity);
    // A 16-bit offset is not a full segmented address. Require a common known object root
    // (therefore one segment), and use a widened low-offset test even on flat targets.
    // On flat targets disjoint low-offset intervals are sufficient, not necessary.
    return identity.TryResolve(left) is { IsUniqueObject: true } a
      && identity.TryResolve(right) is { IsUniqueObject: true } b
      && ReferenceEquals(a.Root, b.Root)
      && IrAliasAnalysis.Alias(left, reload.First.Type, right, reload.Store.Value.Type, identity)
        == IrAliasResult.MayAlias;
  }

  private static IrValue BuildGuard(IrBasicBlock block, IrCall call, Reload reload) {
    var left = ArgumentAt(call, reload.First.Pointer)!;
    var right = ArgumentAt(call, reload.Store.Pointer)!;
    var a = LowOffset(block, left);
    var b = LowOffset(block, right);
    var endA = block.Append(new IrBinary(IrBinaryOp.Add, a,
      IrBuilder.ConstI32(IrAliasAnalysis.StorageBytes(reload.First.Type)!.Value)));
    var endB = block.Append(new IrBinary(IrBinaryOp.Add, b,
      IrBuilder.ConstI32(IrAliasAnalysis.StorageBytes(reload.Store.Value.Type)!.Value)));
    var validA = block.Append(new IrCmp(IrCmpPred.Sle, endA, IrBuilder.ConstI32(65536)));
    var validB = block.Append(new IrCmp(IrCmpPred.Sle, endB, IrBuilder.ConstI32(65536)));
    var beforeA = block.Append(new IrCmp(IrCmpPred.Sle, endA, b));
    var beforeB = block.Append(new IrCmp(IrCmpPred.Sle, endB, a));
    var valid = block.Append(new IrBinary(IrBinaryOp.And, validA, validB));
    var disjoint = block.Append(new IrBinary(IrBinaryOp.Or, beforeA, beforeB));
    return block.Append(new IrBinary(IrBinaryOp.And, valid, disjoint));
  }

  private static IrValue LowOffset(IrBasicBlock block, IrValue pointer) {
    var low = block.Append(new IrCast(IrCastOp.PtrToInt, pointer, IrType.U16));
    return block.Append(new IrCast(IrCastOp.ZExt, low, IrType.I32));
  }
}
