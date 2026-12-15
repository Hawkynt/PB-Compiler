using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0160 — bounded specialization of direct calls by proven value and memory facts.</summary>
public static class CallSiteCloning {

  private const string _MARKER = "$o0160$shape";
  private const int _MAX_BODY = 48;
  private const int _MAX_CLONES = 3;
  private const int _MAX_MODULE_GROWTH = 384;

  private sealed record Reload(IrLoad First, IrStore Store, IrLoad Last);
  private sealed record Shape(string Key, List<IrCall> Calls, bool?[] Outcomes, bool[] Disjoint) {
    public int Benefit => this.Outcomes.Count(outcome => outcome.HasValue) + this.Disjoint.Count(fact => fact);
  }

  /// <summary>Rebinds only proven call shapes; the general definition and ABI are retained.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    if (!module.OwnsProcedureAbi)
      return 0;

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
      var calls = IrCallGraph.Build(module).DirectCallsTo(source);
      if (calls.Count < 2 || calls.Any(call => !IsExactCall(source, call)))
        continue;

      var comparisons = source.AllInstructions.OfType<IrCmp>().Where(cmp => !cmp.HasNoUsers).ToArray();
      var reloads = FindReloads(source).ToArray();
      if (comparisons.Length + reloads.Length == 0)
        continue;
      var shapes = FindShapes(source, calls, comparisons, reloads);
      if (shapes.Count < 2)
        continue;

      // Keep at least one group on the original. Static call frequency is a deliberately
      // conservative proxy: require the number of eliminated operations to pay for the body.
      var ranked = shapes.OrderByDescending(shape => shape.Benefit * shape.Calls.Count).ToList();
      foreach (var shape in ranked.Take(Math.Min(_MAX_CLONES, ranked.Count - 1))) {
        if (shape.Benefit == 0 || size > budget || shape.Benefit * shape.Calls.Count < size - shape.Benefit)
          continue;
        Clone(module, source, shape, comparisons, reloads);
        budget -= size;
        ++changed;
      }
    }
    return changed;
  }

  private static bool CanClone(IrModule module, IrFunction source)
    => !source.IsDeclaration && !source.NoInline && !source.IsVarArgs && !source.ReturnsClosure
       && !source.HasErrorHandler && !source.HasInlineAsm && !source.MayGainCallers
       && source.ClonedFrom is null && !source.Name.Equals("main", StringComparison.OrdinalIgnoreCase)
       && !source.Name.Contains(_MARKER, StringComparison.Ordinal)
       && !module.Functions.Any(function => function.Name.StartsWith(source.Name + _MARKER, StringComparison.Ordinal))
       && source.AddressTakenBlocks().Count == 0
       && source.AllInstructions.Count() <= _MAX_BODY
       && source.AllInstructions.All(instruction => instruction is IrFNeg or IrBinary or IrCmp or IrCast
         or IrAlloca or IrLoad or IrStore or IrGep or IrFarPtr or IrSelect or IrCall or IrRet or IrBr
         or IrCondBr or IrSwitch or IrUnreachable or IrPhi);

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
      IReadOnlyList<IrCmp> comparisons, IReadOnlyList<Reload> reloads) {
    var shapes = new Dictionary<string, Shape>(StringComparer.Ordinal);
    foreach (var call in calls) {
      var outcomes = new bool?[comparisons.Count];
      var disjoint = new bool[reloads.Count];
      if (call.Parent is { Parent: { } caller } block && !ReferenceEquals(caller, source)
          && !caller.HasErrorHandler && !caller.HasInlineAsm && caller.ClonedFrom is null) {
        var analyses = new IrAnalysisManager(caller);
        var facts = analyses.Get(IrAnalyses.Facts);
        for (var i = 0; i < comparisons.Count; ++i)
          outcomes[i] = Decide(comparisons[i], call, block, facts);
        for (var i = 0; i < reloads.Count; ++i) {
          var reload = reloads[i];
          disjoint[i] = IrAliasAnalysis.Alias(
            ArgumentAt(call, reload.First.Pointer)!, reload.First.Type,
            ArgumentAt(call, reload.Store.Pointer)!, reload.Store.Value.Type,
            analyses.Get(IrAnalyses.PointerIdentity)) == IrAliasResult.NoAlias;
        }
      }

      var key = string.Concat(outcomes.Select(outcome => outcome is true ? '1' : outcome is false ? '0' : '?'))
        + string.Concat(disjoint.Select(fact => fact ? '1' : '?'));
      if (!shapes.TryGetValue(key, out var shape))
        shapes.Add(key, shape = new Shape(key, [], outcomes, disjoint));
      shape.Calls.Add(call);
    }
    return shapes.Values.ToList();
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
        && left.Type.Bits < 64 && right.Type.Bits < 64) {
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

  private static void Clone(IrModule module, IrFunction source, Shape shape,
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
      seed[source.Parameters[i]] = parameters[i];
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

    foreach (var call in shape.Calls)
      call.SetOperand(0, clone);
  }
}
