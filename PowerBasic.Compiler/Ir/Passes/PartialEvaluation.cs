using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0164: specialize mixed static/dynamic direct calls and simplify their residual bodies.</summary>
public static class PartialEvaluation {

  private const int _MAX_CLONES_PER_SOURCE = 3;
  private const int _MAX_INSTRUCTIONS = 1024;
  private const string _MARKER = "$o0164$partial";

  private sealed record Binding(int Index, IrConstant Value);

  private sealed record CallGroup(Binding[] Bindings, List<IrCall> Calls);

  /// <summary>Returns the number of residual definitions created in the owned module.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    if (!module.OwnsProcedureAbi || IrExtendedTypes.Find(module) is not null)
      return 0;

    var remaining = _MAX_INSTRUCTIONS - module.Functions
      .Where(IsResidual).Sum(function => function.AllInstructions.Count());
    var count = 0;
    var graph = IrCallGraph.Build(module);
    foreach (var source in module.Functions.ToArray()) {
      if (remaining <= 0)
        break;
      if (!CanSpecialize(source) || module.Functions.Any(f => IsResidual(f) && f.ClonedFrom == source.Name))
        continue;

      var size = source.AllInstructions.Count();
      if (size > remaining)
        continue;

      if (!graph.IsFullyVisible(source))
        continue;

      var calls = graph.DirectCallsTo(source);
      if (calls.Count < 2 || calls.Any(call => !HasExactSignature(source, call)))
        continue;

      var before = count;
      foreach (var group in FindGroups(source, calls).Take(_MAX_CLONES_PER_SOURCE)) {
        if (size > remaining)
          break;
        CreateResidual(module, source, group);
        remaining -= size;
        ++count;
      }
      if (count != before)
        graph = IrCallGraph.Build(module);
    }
    return count;
  }

  private static bool IsResidual(IrFunction function)
    => function.Name.Contains(_MARKER, StringComparison.Ordinal);

  private static bool CanSpecialize(IrFunction source)
    => !source.IsDeclaration && !source.IsVarArgs && !source.NoInline && !source.ReturnsClosure
       && !source.HasErrorHandler && !source.HasInlineAsm && !source.MayGainCallers
       && source.ClonedFrom is null && !IsResidual(source) && !ContextSensitiveCloning.IsGeneratedClone(source)
       && source.Parameters.Count >= 2
       && source.AllInstructions.All(CanClone);

  // IrCloner handles these ordinary IR instructions. Nonlocal control flow and opaque instructions
  // are intentionally not candidates, even when a particular backend could emit them.
  private static bool CanClone(IrInstruction instruction)
    => instruction is (IrPhi or IrFNeg or IrBinary or IrCmp or IrCast or IrAlloca or IrLoad or IrStore
       or IrGep or IrFarPtr or IrSelect or IrCall or IrRet or IrBr or IrCondBr or IrSwitch or IrUnreachable)
       && !instruction.Operands.Any(operand => operand is IrBlockAddress);

  private static bool HasExactSignature(IrFunction source, IrCall call)
    => call.ArgCount == source.Parameters.Count && Equals(call.Type, source.ReturnType)
       && call.Convention == source.Convention
       && source.Parameters.Select((parameter, index) => Equals(parameter.Type, call.GetOperand(index + 1).Type))
         .All(matches => matches);

  private static bool IsStatic(IrValue value) => value is IrConstantInt or IrConstantFloat;

  private static bool SameBits(IrValue left, IrValue right) => (left, right) switch {
    (IrConstantInt a, IrConstantInt b) => Equals(a.Type, b.Type) && a.ZeroExtended == b.ZeroExtended,
    (IrConstantFloat a, IrConstantFloat b) => a.SameBits(b),
    _ => false,
  };

  private static string BindingKey(Binding binding) => binding.Value switch {
    IrConstantInt integer => $"{binding.Index}:i{integer.ZeroExtended:X}",
    IrConstantFloat real => $"{binding.Index}:f{real.BitPatternKey()}",
    _ => throw new InvalidOperationException("not a scalar literal"),
  };

  private static IEnumerable<CallGroup> FindGroups(IrFunction source, IReadOnlyList<IrCall> calls) {
    var shared = new bool[source.Parameters.Count];
    for (var index = 0; index < shared.Length; ++index) {
      var first = calls[0].GetOperand(index + 1);
      shared[index] = IsStatic(first) && calls.All(call => SameBits(first, call.GetOperand(index + 1)));
    }

    var groups = new Dictionary<string, CallGroup>(StringComparer.Ordinal);
    var ordered = new List<CallGroup>();
    foreach (var call in calls) {
      // Calls made by the original itself (or by generated bodies) remain generic. No unfolding
      // or cascading specialization is necessary to reduce static expressions within this body.
      if (call.Parent?.Parent is not { } caller || ReferenceEquals(caller, source)
          || caller.ClonedFrom is not null || IsResidual(caller) || ContextSensitiveCloning.IsGeneratedClone(caller)
          || caller.HasErrorHandler || caller.HasInlineAsm)
        continue;

      var bindings = call.Args.Select((argument, index) => (argument, index))
        .Where(item => IsStatic(item.argument))
        .Select(item => new Binding(item.index, (IrConstant)item.argument)).ToArray();
      if (bindings.Length == 0 || bindings.Length == source.Parameters.Count)
        continue;

      // If every site agrees, ordinary IPCP can substitute the fact without copying a body.
      if (!bindings.Any(binding => !source.Parameters[binding.Index].HasNoUsers && !shared[binding.Index]))
        continue;

      var key = string.Join(";", bindings.Select(BindingKey));
      if (!groups.TryGetValue(key, out var group)) {
        if (ordered.Count >= _MAX_CLONES_PER_SOURCE)
          continue;
        groups.Add(key, group = new CallGroup(bindings, []));
        ordered.Add(group);
      }
      group.Calls.Add(call);
    }
    return ordered;
  }

  private static void CreateResidual(IrModule module, IrFunction source, CallGroup group) {
    var staticValues = group.Bindings.ToDictionary(binding => binding.Index, binding => binding.Value);
    var parameters = new List<IrArgument>();
    var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    foreach (var parameter in source.Parameters) {
      if (staticValues.TryGetValue(parameter.Index, out var literal)) {
        seed[parameter] = literal;
        continue;
      }

      var residualParameter = new IrArgument(parameter.Type, parameters.Count, parameter.Name);
      parameters.Add(residualParameter);
      seed[parameter] = residualParameter;
    }

    var ordinal = 1;
    string name;
    do
      name = $"{source.Name}{_MARKER}{ordinal++}";
    while (module.FindFunction(name) is not null);

    var residual = module.AddFunction(new IrFunction(name, source.ReturnType, parameters) {
      Convention = source.Convention,
      ClonedFrom = source.Name,
    });
    IrCloner.Clone(residual, source.Blocks, seed, "");

    foreach (var call in group.Calls) {
      call.SetOperand(0, residual);
      foreach (var index in staticValues.Keys.OrderByDescending(index => index))
        call.RemoveOperandAt(index + 1);
    }

    // Static operations use the same width, rounding and trap rules as the ordinary optimizer.
    // Unknown values and observable operations remain in the residual IR.
    for (var iteration = 0; iteration < 8; ++iteration)
      if (Sccp.Run(residual) + InstCombine.Run(residual) + SimplifyCfg.Run(residual) + Dce.Run(residual) == 0)
        break;
  }
}
