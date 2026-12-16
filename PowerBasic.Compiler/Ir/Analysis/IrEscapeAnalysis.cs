namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// O0260 — interprocedural reference capture, distinct from memory access and object ownership.
/// Uses the same explicit pointer-use walk as the stricter local memory-observer analysis.
/// </summary>
public sealed class IrEscapeAnalysis {
  private readonly HashSet<IrFunction> _functions = new(ReferenceEqualityComparer.Instance);
  private readonly HashSet<IrFunction> _visibleBodies = new(ReferenceEqualityComparer.Instance);
  private readonly HashSet<IrArgument> _nonCapturing = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrFunction, IrPointerEscapeAnalysis> _walks = new(ReferenceEqualityComparer.Instance);

  private IrEscapeAnalysis() { }

  /// <summary>Computes a snapshot of parameter capture facts over the module's direct calls.</summary>
  public static IrEscapeAnalysis Compute(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var result = new IrEscapeAnalysis();
    foreach (var function in module.Functions) {
      result._functions.Add(function);
      if (function.IsDeclaration || function.HasInlineAsm || function.HasErrorHandler
          || function.AllInstructions.Any(static instruction => instruction is IrInlineAsm))
        continue;
      result._visibleBodies.Add(function);
      foreach (var parameter in function.Parameters)
        if (parameter.Type.IsPointer)
          result._nonCapturing.Add(parameter);
    }
    result.Solve();
    return result;
  }

  /// <summary>True when every explicit use of the formal reference is proven not to capture it.</summary>
  public bool ParameterDoesNotEscape(IrFunction function, int index) {
    ArgumentNullException.ThrowIfNull(function);
    return this._functions.Contains(function)
      && index >= 0 && index < function.Parameters.Count
      && (this._nonCapturing.Contains(function.Parameters[index]) || IsBorrowedLength(function, index));
  }

  /// <summary>
  /// True for a procedure-local reference whose explicit uses do not escape.
  /// Does not prove that the underlying object is fresh, uniquely owned, or not read or written by a callee.
  /// </summary>
  public bool DoesNotEscape(IrValue value) {
    ArgumentNullException.ThrowIfNull(value);
    if (!value.Type.IsPointer)
      return false;
    if (value is IrArgument { Parent: { } function } argument)
      return this.ParameterDoesNotEscape(function, argument.Index);
    if (value is not (IrAlloca or IrCall) || value is not IrInstruction { Parent.Parent: { } owner }
        || !this._visibleBodies.Contains(owner))
      return false;

    if (!this._walks.TryGetValue(owner, out var walk))
      this._walks[owner] = walk = new(owner, (call, pointer) =>
        this.CheckCall(call, pointer, parameter => this._nonCapturing.Contains(parameter)));
    return walk.DoesNotEscape(value);
  }

  private void Solve() {
    // Each formal is walked once. A direct forwarding use creates a dependency on the callee
    // formal, not on its memory effects. Propagate negative facts backwards, including through SCCs.
    var dependents = new Dictionary<IrArgument, List<IrArgument>>(ReferenceEqualityComparer.Instance);
    var escaped = new Queue<IrArgument>();
    foreach (var parameter in this._nonCapturing.ToArray()) {
      var walk = new IrPointerEscapeAnalysis(parameter.Parent!, (call, pointer) =>
        this.CheckCall(call, pointer, calleeParameter => {
          if (!dependents.TryGetValue(calleeParameter, out var callers))
            dependents[calleeParameter] = callers = [];
          callers.Add(parameter);
          return true;
        }));
      if (!walk.DoesNotEscape(parameter))
        escaped.Enqueue(parameter);
    }

    while (escaped.TryDequeue(out var parameter)) {
      if (!this._nonCapturing.Remove(parameter) || !dependents.TryGetValue(parameter, out var callers))
        continue;
      foreach (var caller in callers)
        escaped.Enqueue(caller);
    }
  }

  private bool CheckCall(IrCall call, IrValue pointer, Func<IrArgument, bool> accept) {
    if (ReferenceEquals(call.Callee, pointer) || call.Callee is not IrFunction callee
        || !this._functions.Contains(callee) || callee.IsVarArgs
        || call.ArgCount != callee.Parameters.Count)
      return false;

    var matched = false;
    for (var index = 0; index < call.ArgCount; ++index) {
      if (!ReferenceEquals(call.GetOperand(index + 1), pointer))
        continue;
      matched = true;
      var formal = callee.Parameters[index];
      if (!formal.Type.IsPointer
          || (!IsBorrowedLength(callee, index) && (!this._visibleBodies.Contains(callee) || !accept(formal))))
        return false;
    }
    return matched;
  }

  // This is a checked runtime ABI contract, not an inference from mod/ref or purity:
  // rt_str_len_borrow observes the descriptor without storing, returning or consuming its handle.
  private static bool IsBorrowedLength(IrFunction function, int index)
    => index == 0 && function.IsDeclaration && !function.IsVarArgs
      && function.Name == "rt_str_len_borrow" && function.ReturnType.Equals(IrType.I32)
      && function.Parameters.Count == 1 && function.Parameters[0].Type.Equals(IrType.Ptr);
}
