using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Backend;

/// <summary>Execution resources in the representative scalar target model.</summary>
public enum ModuloResource { Integer, Multiply, Memory }

/// <summary>Issue slots per cycle and independent execution resource capacities.</summary>
public readonly record struct ModuloResourceModel(int IssueWidth, int IntegerUnits, int MultiplyUnits, int MemoryUnits) {
  public static ModuloResourceModel For(TargetCost cost) {
    ArgumentNullException.ThrowIfNull(cost);
    return cost.Tier switch {
      CpuTier.Pentium => new(2, 2, 1, 1),
      CpuTier.P6 => new(3, 2, 1, 1),
      _ => new(1, 1, 1, 1),
    };
  }

  public int Capacity(ModuloResource resource) => resource switch {
    ModuloResource.Integer => this.IntegerUnits,
    ModuloResource.Multiply => this.MultiplyUnits,
    ModuloResource.Memory => this.MemoryUnits,
    _ => throw new ArgumentOutOfRangeException(nameof(resource)),
  };
}

/// <summary>Result latency and consecutive cycles of execution-resource occupancy (not issue slots).</summary>
public readonly record struct ModuloOperation(ModuloResource Resource, int Latency, int Occupancy) {
  public static ModuloOperation For(ModuloResource resource, TargetCost cost) {
    ArgumentNullException.ThrowIfNull(cost);
    // Representative conservative costs, not a cycle-accurate microarchitecture simulator.
    return resource switch {
      ModuloResource.Integer => new(resource, 1, 1),
      ModuloResource.Multiply => new(resource, cost.Mul16Cycles,
        cost.Tier >= CpuTier.Pentium ? 1 : cost.Mul16Cycles),
      ModuloResource.Memory => cost.PrefetchBound ? new(resource, 4, 4) : new(resource, 3, 1),
      _ => throw new ArgumentOutOfRangeException(nameof(resource)),
    };
  }
}

/// <summary>Consumer in iteration i+Distance must follow producer in iteration i by at least Latency cycles.</summary>
/// <remarks>Use the producer's result latency for a data edge, and the required separation for an effect edge.</remarks>
public readonly record struct ModuloDependency(
  int Producer, int Consumer, int Latency, int Distance, bool CarriesValue = true);

/// <summary>A periodic schedule; offsets and version counts are indexed by the original operation index.</summary>
public sealed record ModuloSchedule(int InitiationInterval, IReadOnlyList<int> CycleOffsets,
  IReadOnlyList<int> ValueVersions);

/// <summary>
/// O0267: bounded modulo scheduling of a proven dependence graph. No machine IR is mutated.
/// Phase assignment reserves resources modulo II; integer difference constraints place the stages.
/// </summary>
public static class ModuloScheduler {
  private const int _MAX_OPERATIONS = 32;
  private const int _MAX_II = 256;
  private const int _MAX_EDGE_VALUE = 1024;
  private const int _SEARCH_BUDGET = 50_000;

  /// <summary>
  /// Finds the first feasible II within the limits, or null when the graph exceeds the search budget
  /// or no plan exists. The caller must supply all dependencies, including memory and implicit effects.
  /// </summary>
  public static ModuloSchedule? TrySchedule(IReadOnlyList<ModuloOperation> operations,
      IReadOnlyList<ModuloDependency> dependencies, ModuloResourceModel model, int maxII) {
    ArgumentNullException.ThrowIfNull(operations);
    ArgumentNullException.ThrowIfNull(dependencies);
    Validate(operations, dependencies, model, maxII);
    if (operations.Count == 0 || operations.Count > _MAX_OPERATIONS
        || dependencies.Count > _MAX_OPERATIONS * _MAX_OPERATIONS)
      return null;

    var minimum = DivideUp(operations.Count, model.IssueWidth);
    foreach (var group in operations.GroupBy(operation => operation.Resource))
      minimum = Math.Max(minimum, DivideUp(group.Sum(operation => operation.Occupancy), model.Capacity(group.Key)));

    var budget = _SEARCH_BUDGET;
    for (var ii = minimum; ii <= maxII && budget > 0; ++ii) {
      // A positive-weight dependence cycle cannot be repaired by assigning different phases.
      if (SolveConstraints(operations.Count, dependencies, ii, null) is null)
        continue;
      var search = new PhaseSearch(operations, dependencies, model, ii);
      if (search.Find(0, ref budget) is { } cycles)
        return new(ii, Array.AsReadOnly(cycles), Array.AsReadOnly(ValueVersions(cycles, dependencies, ii)));
    }
    return null;
  }

  private static void Validate(IReadOnlyList<ModuloOperation> operations,
      IReadOnlyList<ModuloDependency> dependencies, ModuloResourceModel model, int maxII) {
    foreach (var operation in operations)
      if (!Enum.IsDefined(operation.Resource) || operation.Latency is < 1 or > _MAX_EDGE_VALUE
          || operation.Occupancy is < 1 or > _MAX_EDGE_VALUE)
        throw new ArgumentOutOfRangeException(nameof(operations));
    foreach (var edge in dependencies)
      if (edge.Producer < 0 || edge.Producer >= operations.Count
          || edge.Consumer < 0 || edge.Consumer >= operations.Count
          || edge.Latency is < 0 or > _MAX_EDGE_VALUE || edge.Distance is < 0 or > _MAX_EDGE_VALUE
          || edge.CarriesValue && edge.Latency < operations[edge.Producer].Latency)
        throw new ArgumentOutOfRangeException(nameof(dependencies));
    if (model.IssueWidth <= 0 || model.IntegerUnits <= 0 || model.MultiplyUnits <= 0 || model.MemoryUnits <= 0)
      throw new ArgumentOutOfRangeException(nameof(model));
    if (maxII is < 1 or > _MAX_II)
      throw new ArgumentOutOfRangeException(nameof(maxII));
  }

  // With fixed phases p, t = p + II * stage. Substitution gives an integer lower bound on
  // stage[consumer] - stage[producer]. Longest-path relaxation from a synthetic zero source
  // either constructs those stages or detects a positive cycle. Without phases it tests RecMII.
  private static int[]? SolveConstraints(int count, IReadOnlyList<ModuloDependency> edges, int ii, int[]? phases) {
    var offsets = new int[count];
    for (var pass = 0; pass < count; ++pass) {
      var changed = false;
      foreach (var edge in edges) {
        var weight = edge.Latency - edge.Distance * ii;
        if (phases is not null)
          weight = DivideUp(weight + phases[edge.Producer] - phases[edge.Consumer], ii);
        var required = offsets[edge.Producer] + weight;
        if (required <= offsets[edge.Consumer])
          continue;
        offsets[edge.Consumer] = required;
        changed = true;
      }
      if (!changed)
        return offsets;
    }
    return null;
  }

  // C# truncates towards zero, which is already ceil for a negative numerator.
  private static int DivideUp(int numerator, int denominator)
    => numerator <= 0 ? numerator / denominator : 1 + (numerator - 1) / denominator;

  private static int[] ValueVersions(int[] cycles, IReadOnlyList<ModuloDependency> edges, int ii) {
    var versions = new int[cycles.Length];
    foreach (var edge in edges) {
      if (!edge.CarriesValue)
        continue;
      var lifetime = cycles[edge.Consumer] - cycles[edge.Producer] + edge.Distance * ii;
      // A use in the same cycle as a later definition still needs the old version.
      versions[edge.Producer] = Math.Max(versions[edge.Producer], 1 + lifetime / ii);
    }
    return versions;
  }

  private sealed class PhaseSearch(IReadOnlyList<ModuloOperation> operations,
      IReadOnlyList<ModuloDependency> dependencies, ModuloResourceModel model, int ii) {
    private readonly int[] _phases = new int[operations.Count];
    private readonly int[] _issued = new int[ii];
    private readonly int[,] _reserved = new int[3, ii];

    public int[]? Find(int index, ref int budget) {
      if (budget <= 0)
        return null;
      --budget;
      if (index == operations.Count) {
        var stages = SolveConstraints(operations.Count, dependencies, ii, this._phases);
        if (stages is null)
          return null;
        for (var i = 0; i < stages.Length; ++i)
          stages[i] = stages[i] * ii + this._phases[i];
        var first = stages.Min();
        for (var i = 0; i < stages.Length; ++i)
          stages[i] -= first;
        return stages;
      }

      // Rotating the whole reservation table changes no constraint, so fix the first phase at zero.
      var operation = operations[index];
      var limit = index == 0 ? 1 : ii;
      for (var phase = 0; phase < limit && budget > 0; ++phase) {
        if (!this.Fits(operation, phase))
          continue;
        this._phases[index] = phase;
        this.Reserve(operation, phase, 1);
        var result = this.Find(index + 1, ref budget);
        this.Reserve(operation, phase, -1);
        if (result is not null)
          return result;
      }
      return null;
    }

    private bool Fits(ModuloOperation operation, int phase) {
      if (this._issued[phase] >= model.IssueWidth)
        return false;
      var capacity = model.Capacity(operation.Resource);
      var fullTurns = operation.Occupancy / ii;
      var remainder = operation.Occupancy % ii;
      for (var offset = 0; offset < ii; ++offset)
        if (this._reserved[(int)operation.Resource, (phase + offset) % ii]
            > capacity - fullTurns - (offset < remainder ? 1 : 0))
          return false;
      return true;
    }

    private void Reserve(ModuloOperation operation, int phase, int delta) {
      this._issued[phase] += delta;
      for (var offset = 0; offset < operation.Occupancy; ++offset)
        this._reserved[(int)operation.Resource, (phase + offset) % ii] += delta;
    }
  }
}
