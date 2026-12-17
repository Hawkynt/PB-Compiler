using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  private IndirectTargetClustering? _indirectTargetClustering;

  private IEnumerable<ProcedureSymbol> OrderIndirectTargets(IEnumerable<ProcedureSymbol> procedures)
    => !this.Optimize || this._isUnit || this._allowExternalCalls
      ? procedures
      : (this._indirectTargetClustering ??= new(model, this.PostLinkProfile)).Order(procedures);
}

/// <summary>
/// O0397: a placement hint from bound procedure-address assignments. The destination symbol, not
/// its spelling or an individual array index, identifies the callback group. No call is rewritten.
/// </summary>
internal sealed class IndirectTargetClustering {

  private readonly Dictionary<ProcedureSymbol, HashSet<ProcedureSymbol>> _groups =
    new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<ProcedureSymbol, int> _sourceIndex = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<ProcedureSymbol, ulong> _heat = new(ReferenceEqualityComparer.Instance);

  internal IndirectTargetClustering(SemanticModel model, PostLinkProfile? profile) {
    // Most programs never take a procedure address. Do not walk their bodies a second time.
    if (model.LambdaProcs.Count == 0 && !model.IntrinsicBindings.Values.Any(intrinsic =>
        intrinsic.Name is "CODEPTR" or "CODEPTR32"))
      return;

    var uniqueNames = model.ProcedureList.GroupBy(proc => proc.Name, StringComparer.OrdinalIgnoreCase)
      .Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    for (var index = 0; index < model.ProcedureList.Count; ++index) {
      var proc = model.ProcedureList[index];
      this._sourceIndex[proc] = index;
      if (profile is not null && uniqueNames.Contains(proc.Name))
        this._heat[proc] = profile.BlockCounts.GetValueOrDefault(new(proc.Name, 0));
    }

    var byVariable = new Dictionary<VariableSymbol, HashSet<ProcedureSymbol>>(ReferenceEqualityComparer.Instance);
    this.Collect(model, model.MainBody, byVariable);
    foreach (var proc in model.ProcedureList)
      if (proc.Body is { } body)
        this.Collect(model, body, byVariable);

    foreach (var group in byVariable.Values)
      if (group.Count > 1)
        this.Merge(group);
  }

  private void Collect(SemanticModel model, IReadOnlyList<Statement> body,
      Dictionary<VariableSymbol, HashSet<ProcedureSymbol>> byVariable) {
    foreach (var node in AstWalker.DescendantNodes(body)) {
      if (node is not AssignStmt assignment)
        continue;
      while (model.DesugaredStatements.TryGetValue(assignment, out var rewritten) && rewritten is AssignStmt bound)
        assignment = bound;
      if (assignment.Target is not (NameExpr or CallOrIndexExpr)
          || !model.VariableBindings.TryGetValue(assignment.Target, out var variable)
          || TargetOf(model, assignment.Value) is not { IsExternal: false } target
          || !this._sourceIndex.ContainsKey(target))
        continue;
      if (!byVariable.TryGetValue(variable, out var targets))
        byVariable[variable] = targets = new(ReferenceEqualityComparer.Instance);
      targets.Add(target);
    }
  }

  private static ProcedureSymbol? TargetOf(SemanticModel model, Expression value) {
    while (model.Desugared.TryGetValue(value, out var rewritten))
      value = rewritten;
    if (model.LambdaProcs.TryGetValue(value, out var lambda))
      return lambda;
    if (value is not CallOrIndexExpr { Arguments: [NameExpr reference] } pointer
        || !(pointer.Name.Equals("CODEPTR", StringComparison.OrdinalIgnoreCase)
             || pointer.Name.Equals("CODEPTR32", StringComparison.OrdinalIgnoreCase)))
      return null;
    return model.CallBindings.GetValueOrDefault(reference);
  }

  private void Merge(HashSet<ProcedureSymbol> group) {
    // A target shared between two callback variables joins their components; a definition can only
    // be emitted once. Snapshot the input since the union can grow while finding existing groups.
    foreach (var target in group.ToArray())
      if (this._groups.TryGetValue(target, out var previous))
        group.UnionWith(previous);
    foreach (var target in group)
      this._groups[target] = group;
  }

  internal IEnumerable<ProcedureSymbol> Order(IEnumerable<ProcedureSymbol> procedures) {
    if (this._groups.Count == 0) {
      foreach (var procedure in procedures)
        yield return procedure;
      yield break;
    }

    var original = procedures.ToArray();
    var available = new HashSet<ProcedureSymbol>(original, ReferenceEqualityComparer.Instance);
    foreach (var procedure in original) {
      if (!available.Remove(procedure))
        continue;
      if (!this._groups.TryGetValue(procedure, out var group)) {
        yield return procedure;
        continue;
      }
      // Anchor the component at its first surviving member in the original order. Only symbols
      // already selected for this emission can participate, including when ordering far thunks.
      foreach (var member in group.Where(member => ReferenceEquals(member, procedure) || available.Contains(member))
          .OrderByDescending(member => this._heat.GetValueOrDefault(member))
          .ThenBy(member => this._sourceIndex[member])) {
        available.Remove(member);
        yield return member;
      }
    }
  }
}
