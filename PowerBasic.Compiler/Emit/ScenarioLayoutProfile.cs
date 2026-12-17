using System.Text;
using System.Text.Json;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Emit;

/// <summary>One representative workload and its relative importance.</summary>
public sealed record ScenarioLayoutScenario(string Name, uint Weight, PostLinkProfile Profile);

/// <summary>Versioned collection of independently recorded workloads.</summary>
public sealed class ScenarioLayoutProfile {

  public const string FormatName = "pb-layout-scenarios";
  public const int CurrentVersion = 1;

  public IReadOnlyList<ScenarioLayoutScenario> Scenarios { get; }

  public ScenarioLayoutProfile(IEnumerable<ScenarioLayoutScenario> scenarios) {
    ArgumentNullException.ThrowIfNull(scenarios);
    var names = new HashSet<string>(StringComparer.Ordinal);
    var entries = new List<ScenarioLayoutScenario>();
    foreach (var scenario in scenarios) {
      ArgumentNullException.ThrowIfNull(scenario);
      if (string.IsNullOrWhiteSpace(scenario.Name) || !names.Add(scenario.Name))
        throw new ArgumentException("scenario names must be nonempty and unique", nameof(scenarios));
      if (scenario.Weight == 0)
        throw new ArgumentOutOfRangeException(nameof(scenarios), "scenario weights must be positive");
      ArgumentNullException.ThrowIfNull(scenario.Profile);
      entries.Add(scenario);
    }
    this.Scenarios = Array.AsReadOnly(entries.OrderBy(scenario => scenario.Name, StringComparer.Ordinal).ToArray());
  }

  /// <summary>Writes scenarios in ordinal name order, retaining the existing IR profile format.</summary>
  public void Save(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    if (!stream.CanWrite)
      throw new ArgumentException("scenario stream must be writable", nameof(stream));
    using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
    writer.WriteStartObject();
    writer.WriteString("format", FormatName);
    writer.WriteNumber("version", CurrentVersion);
    writer.WriteStartArray("scenarios");
    foreach (var scenario in this.Scenarios) {
      writer.WriteStartObject();
      writer.WriteString("name", scenario.Name);
      writer.WriteNumber("weight", scenario.Weight);
      writer.WritePropertyName("profile");
      using var buffer = new MemoryStream();
      ToStorageProfile(scenario.Profile).Save(buffer);
      buffer.Position = 0;
      using var document = JsonDocument.Parse(buffer);
      document.RootElement.WriteTo(writer);
      writer.WriteEndObject();
    }
    writer.WriteEndArray();
    writer.WriteEndObject();
    writer.Flush();
  }

  public static ScenarioLayoutProfile Load(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    if (!stream.CanRead)
      throw new ArgumentException("scenario stream must be readable", nameof(stream));
    try {
      using var document = JsonDocument.Parse(stream);
      var root = document.RootElement;
      if (root.GetProperty("format").GetString() != FormatName
          || root.GetProperty("version").GetInt32() != CurrentVersion)
        throw new InvalidDataException("unsupported layout scenario format or version");
      var scenarios = new List<ScenarioLayoutScenario>();
      foreach (var entry in root.GetProperty("scenarios").EnumerateArray()) {
        using var buffer = new MemoryStream(Encoding.UTF8.GetBytes(entry.GetProperty("profile").GetRawText()));
        scenarios.Add(new(entry.GetProperty("name").GetString()!, entry.GetProperty("weight").GetUInt32(),
          FromStorageProfile(IrProfile.Load(buffer))));
      }
      return new(scenarios);
    } catch (Exception exception) when (exception is JsonException or InvalidOperationException
        or KeyNotFoundException or FormatException or ArgumentException) {
      throw new InvalidDataException("invalid layout scenario profile", exception);
    }
  }
  // Reuse the versioned counter codec without conflating IR and machine-block identities.
  private static IrProfile ToStorageProfile(PostLinkProfile profile) {
    var storage = new IrProfile();
    foreach (var (block, count) in profile.BlockCounts)
      storage.AddBlockCount(block.Function, block.BlockId, count);
    foreach (var (edge, count) in profile.EdgeCounts) {
      if (!string.Equals(edge.Source.Function, edge.Target.Function, StringComparison.Ordinal))
        throw new InvalidDataException("scenario edges cannot cross function boundaries");
      storage.AddEdgeCount(edge.Source.Function, edge.Source.BlockId, edge.Target.BlockId, count);
    }
    return storage;
  }

  private static PostLinkProfile FromStorageProfile(IrProfile storage) {
    if (storage.CallCounts.Count != 0)
      throw new InvalidDataException("post-link scenario profiles cannot contain IR call counters");
    var profile = new PostLinkProfile();
    foreach (var (block, count) in storage.BlockCounts)
      profile.AddBlockCount(new(block.FunctionName, block.BlockId), count);
    foreach (var (edge, count) in storage.EdgeCounts)
      profile.AddEdgeCount(new(edge.FunctionName, edge.SourceBlockId), new(edge.FunctionName, edge.TargetBlockId), count);
    return profile;
  }
}

/// <summary>Distinct code pages touched before and after placement for one workload.</summary>
public sealed record ScenarioLayoutResult(string Name, uint Weight, int BeforePages, int AfterPages);

/// <summary>Combined objective and unaggregated workload results.</summary>
public sealed record ScenarioLayoutReport(
  uint PageSize, decimal BeforeCost, decimal AfterCost, IReadOnlyList<ScenarioLayoutResult> Scenarios);
