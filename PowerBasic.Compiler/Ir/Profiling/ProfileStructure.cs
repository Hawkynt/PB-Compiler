using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PowerBasic.Compiler.Ir.Profiling;

/// <summary>Observation counts retained or discarded during cross-build profile ingestion.</summary>
public sealed record ProfileMatchReport(int MatchedBlocks, int DiscardedBlocks,
  int MatchedEdges, int DiscardedEdges, int MatchedCalls, int DiscardedCalls, int UnprofiledBlocks) {

  public bool IsStale => this.DiscardedBlocks != 0 || this.DiscardedEdges != 0 || this.DiscardedCalls != 0;
}

internal static class ProfileStructure {

  internal static string Fingerprint<T>(T structure)
    => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(structure))));

  internal static bool Matches(IReadOnlyDictionary<string, string>? previous,
      IReadOnlyDictionary<string, string> current, string function)
    => previous is not null && previous.TryGetValue(function, out var before)
      && current.TryGetValue(function, out var after) && before == after;
}
