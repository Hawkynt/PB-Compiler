using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0161 — per-procedure mod/ref summaries, computed once over the call graph so every other pass can
/// ask "does calling this touch memory?" instead of assuming the worst.
///
/// <para>
/// A function-local pass cannot in general see through an internal call, so this module analysis
/// propagates callee facts through the call graph. That is what allows an unused call to a small BASIC
/// FUNCTION to disappear without pretending every call is harmless.
/// </para>
/// <para>
/// The memory summary is deliberately coarse: reads, definitions and whether an unused call
/// may be discarded. Those are derived from the shared operation-effect contract and propagated to
/// callers by fixpoint. Anything it cannot see through remains maximally conservative: an unmodeled
/// external declaration, an indirect call, an armed error handler or inline assembly. The checked
/// exception is the
/// checked effect contract in <see cref="IrEffects.ForExternalCall"/> - externals whose semantics are
/// known rather than guessed - which is also what lets <see cref="Gvn"/> number a call and
/// <see cref="Licm"/> hoist one.
/// </para>
/// <para>
/// Recursion is why the fixpoint starts from "pure" and only ever adds impurity. Starting from
/// "impure" and removing would need a proof about the cycle before entering it; starting clean and
/// propagating outward reaches the same answer and terminates, because each round can only ever set
/// bits.
/// </para>
/// </summary>
public sealed class FunctionSummaries {

  /// <summary>What calling a function may do to memory, plus whether an unused call may disappear.</summary>
  public readonly record struct Summary(bool ReadsMemory, bool WritesMemory, bool CanDiscard) {
    /// <summary>True only when every invocation is proven to return; false means unknown.</summary>
    public bool MustTerminate { get; init; }

    /// <summary>True when the body neither reads nor writes modeled memory.</summary>
    public bool IsPure => !this.ReadsMemory && !this.WritesMemory;

    /// <summary>True only when normal return is proven independently of memory purity.</summary>
    public bool AlwaysReturns { get; init; }
  }

  /// <summary>
  /// Whether a call to this EXTERNAL has no modeled observable effects and is deterministic, so equal calls may be
  /// merged. Compatibility wrapper for existing callers; the semantic source of truth is <see cref="IrEffects"/>.
  /// </summary>
  public static bool IsPureExternal(string name)
    => IrEffects.ForExternalCall(name).CanCse;

  /// <summary>
  /// Whether a call to this EXTERNAL may additionally execute on a path the source program did not take.
  /// Compatibility wrapper for existing callers; the semantic source of truth is <see cref="IrEffects"/>.
  /// </summary>
  public static bool IsSpeculatableExternal(string name)
    => IrEffects.ForExternalCall(name).CanSpeculate;

  private readonly Dictionary<IrFunction, Summary> _summaries = new(ReferenceEqualityComparer.Instance);

  /// <summary>The summary for a function - maximally impure for anything not in the module.</summary>
  public Summary For(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    return this._summaries.TryGetValue(function, out var summary)
      ? summary
      : FromEffects(IrEffectSummary.UnknownExternal);
  }

  /// <summary>Possible effects through a formal pointer, independent of effects on other memory.</summary>
  public readonly record struct ParameterSummary(bool ReadsMemory, bool WritesMemory, bool MayEscape);

  private readonly Dictionary<IrArgument, ParameterSummary> _parameters = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrFunction, IrConstantInt> _constantReturns = new(ReferenceEqualityComparer.Instance);

  /// <summary>Returns conservative facts for an unknown or unsupported formal parameter.</summary>
  public ParameterSummary ForParameter(IrFunction function, int index) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentOutOfRangeException.ThrowIfNegative(index);
    ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, function.Parameters.Count);
    return this._parameters.TryGetValue(function.Parameters[index], out var summary)
      ? summary : new(true, true, true);
  }

  /// <summary>A literal integer common to every explicit return, or null when unknown.</summary>
  public IrConstantInt? ConstantIntegerReturn(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    return this._constantReturns.GetValueOrDefault(function);
  }

  /// <summary>Computes summaries for every function in <paramref name="module"/>.</summary>
  public static FunctionSummaries Compute(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    return Compute(module, IrCallGraph.Build(module));
  }

  /// <summary>Computes summaries while reusing the module's cached direct-call graph.</summary>
  internal static FunctionSummaries Compute(IrModule module, IrCallGraph callGraph) {
    ArgumentNullException.ThrowIfNull(module);
    ArgumentNullException.ThrowIfNull(callGraph);
    var result = new FunctionSummaries();
    foreach (var function in module.Functions) {
      result._summaries[function] = function.IsDeclaration
        ? FromEffects(IrEffects.ForCall(function))
        : function.HasErrorHandler || function.HasInlineAsm
          ? FromEffects(IrEffectSummary.UnknownExternal)
          : new(false, false, true); // optimistic effects, not termination
      if (function.NoInline)
        result._summaries[function] = result._summaries[function] with { CanDiscard = false };
    }

    for (var changed = true; changed;) {
      changed = false;
      foreach (var function in module.Functions) {
        if (function.IsDeclaration)
          continue;
        var current = result._summaries[function];
        if (current is { ReadsMemory: true, WritesMemory: true, CanDiscard: false })
          continue;

        var merged = current;
        foreach (var instruction in function.AllInstructions)
          if (instruction is not IrCall { Callee: IrFunction })
            merged = MergeOperation(merged, instruction);
        foreach (var callee in callGraph.DirectCalleesOf(function))
          merged = Union(merged, result.For(callee));
        if (merged == current)
          continue;
        result._summaries[function] = merged;
        changed = true;
      }
    }
    // Effects and termination have opposite fixpoint directions. Do not let a pure
    // recursive cycle bootstrap a return proof from the optimistic mod/ref seed.
    var terminating = IrTerminationAnalysis.Compute(module);
    foreach (var function in module.Functions) {
      var summary = result._summaries[function];
      var mustTerminate = terminating.Contains(function);
      result._summaries[function] = summary with {
        MustTerminate = mustTerminate,
        CanDiscard = summary.CanDiscard && mustTerminate,
      };
    }

    result.ProveReturns(module, callGraph);
    result.RecordLocalFacts(module);
    return result;
  }

  // A separate least fixpoint: a cycle is not evidence that a call returns.
  private void ProveReturns(IrModule module, IrCallGraph graph) {
    var candidates = new HashSet<IrFunction>(ReferenceEqualityComparer.Instance);
    foreach (var function in module.Functions) {
      if (function.IsDeclaration) {
        if (IrEffects.ForCall(function).CanCse)
          this._summaries[function] = this.For(function) with { AlwaysReturns = true };
      } else if (HasReturningCfg(function, this.For(function).MustTerminate) && !graph.HasIndirectCallsFrom(function)
                 && function.AllInstructions.All(i => i is IrCall { Callee: IrFunction }
                   || (IrEffects.ForInstruction(i).Effects & (IrEffectKind.MayTrap | IrEffectKind.MayThrow
                     | IrEffectKind.MayBlock | IrEffectKind.MaySynchronize)) == 0)) {
        candidates.Add(function);
      }
    }

    for (var changed = true; changed;) {
      changed = false;
      foreach (var function in candidates.ToArray()) {
        if (!graph.DirectCalleesOf(function).All(callee => this.For(callee).AlwaysReturns))
          continue;
        this._summaries[function] = this.For(function) with { AlwaysReturns = true };
        candidates.Remove(function);
        changed = true;
      }
    }

    foreach (var function in module.Functions)
      if (!this.For(function).AlwaysReturns)
        this._summaries[function] = this.For(function) with { CanDiscard = false };
  }

  // A cycle is accepted only when O0261 proved every loop finite: with no other way out of a block
  // than a branch or a return, a finite run then has to end at a return.
  private static bool HasReturningCfg(IrFunction function, bool loopsTerminate) {
    if (function.HasErrorHandler || function.HasInlineAsm)
      return false;
    // Reverse topological elimination: all successors must themselves lead to a return.
    var remaining = new Dictionary<IrBasicBlock, int>(ReferenceEqualityComparer.Instance);
    var predecessors = new Dictionary<IrBasicBlock, List<IrBasicBlock>>(ReferenceEqualityComparer.Instance);
    foreach (var block in function.Blocks)
      predecessors.Add(block, []);
    var ready = new Queue<IrBasicBlock>();
    foreach (var block in function.Blocks) {
      if (block.Terminator is IrRet) {
        ready.Enqueue(block);
        continue;
      }
      if (block.Terminator is not (IrBr or IrCondBr or IrSwitch))
        return false;
      var successors = block.Successors.ToArray();
      if (successors.Length == 0)
        return false;
      remaining.Add(block, successors.Length);
      foreach (var successor in successors) {
        if (!predecessors.TryGetValue(successor, out var incoming))
          return false;
        incoming.Add(block);
      }
    }
    if (loopsTerminate)
      return true;
    var visited = 0;
    while (ready.TryDequeue(out var block)) {
      ++visited;
      foreach (var predecessor in predecessors[block])
        if (--remaining[predecessor] == 0)
          ready.Enqueue(predecessor);
    }
    return visited == function.Blocks.Count;
  }

  private void RecordLocalFacts(IrModule module) {
    foreach (var function in module.Functions) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm
          || function.AllInstructions.Any(i => i is IrInlineAsm))
        continue;
      var escape = new IrPointerEscapeAnalysis();
      foreach (var parameter in function.Parameters)
        if (parameter.Type.IsPointer && escape.DoesNotEscape(parameter))
          this._parameters[parameter] = GetLocalParameterEffects(parameter);

      IrConstantInt? constant = null;
      foreach (var ret in function.AllInstructions.OfType<IrRet>()) {
        if (ret.Value is not IrConstantInt value || !value.Type.Equals(function.ReturnType)
            || constant is not null && constant.Value != value.Value) {
          constant = null;
          break;
        }
        constant = value;
      }
      if (constant is not null)
        this._constantReturns[function] = constant;
    }
  }

  private static ParameterSummary GetLocalParameterEffects(IrArgument parameter) {
    var reads = false;
    var writes = false;
    var seen = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    var work = new Queue<IrValue>();
    work.Enqueue(parameter);
    while (work.TryDequeue(out var pointer)) {
      if (!seen.Add(pointer))
        continue;
      foreach (var user in pointer.Users)
        switch (user) {
          case IrLoad:
            reads = true;
            break;
          case IrStore:
            writes = true;
            break;
          case IrGep or IrCast:
            work.Enqueue(user);
            break;
        }
    }
    return new(reads, writes, false);
  }

  private static Summary MergeOperation(Summary current, IrInstruction instruction)
    => Union(current, FromEffects(IrEffects.ForInstruction(instruction)));

  private static Summary FromEffects(IrEffectSummary effects)
    => new(effects.MayReadMemory, effects.DefinesMemory, effects.CanDiscard);

  private static Summary Union(Summary a, Summary b)
    => new(
      a.ReadsMemory || b.ReadsMemory,
      a.WritesMemory || b.WritesMemory,
      a.CanDiscard && b.CanDiscard);

  /// <summary>
  /// Removes calls whose result nothing uses and whose callee has no non-discardable effects. Returns how many went.
  ///
  /// This is the first consumer of the summaries and the reason they exist: a BASIC FUNCTION that only
  /// computes is exactly the shape the optimizer leaves behind after propagating its result away, and
  /// without a summary there is no way to tell it from one that prints.
  ///
  /// <para>
  /// A <c>NOINLINE</c> callee is exempt, including when reached through a wrapper. The modifier's
  /// contract is that the call survives, and the shape it most often guards is a
  /// procedure that exists only to be a barrier: an empty <c>SUB</c> taking a variable BYREF so the
  /// optimizer cannot know its value. Removing that call removes the barrier, and everything the
  /// programmer wanted to inspect folds away behind it.
  /// </para>
  /// </summary>
  public static int RemoveDeadPureCalls(IrModule module)
    => RemoveDeadPureCalls(module, Compute(module));

  /// <summary>Analysis-aware module-pass entry using the shared cached function summaries.</summary>
  public static IrModulePassResult RemoveDeadPureCalls(IrModule module, IrModuleAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(module);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(module, analyses.Module))
      throw new ArgumentException("Module analysis manager belongs to a different module.", nameof(analyses));

    var removed = RemoveDeadPureCalls(module, analyses.Get(IrModuleAnalyses.FunctionSummaries));
    return removed == 0 ? IrModulePassResult.Unchanged : IrModulePassResult.Changed(removed);
  }

  private static int RemoveDeadPureCalls(IrModule module, FunctionSummaries summaries) {
    var removed = 0;
    foreach (var function in module.Functions) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var instruction in function.AllInstructions.ToList())
        if (instruction is IrCall { Callee: IrFunction callee } call
            && call.HasNoUsers
            && !callee.NoInline
            && summaries.For(callee).CanDiscard) {
          call.EraseFromParent();
          ++removed;
        }
    }
    return removed;
  }
}
