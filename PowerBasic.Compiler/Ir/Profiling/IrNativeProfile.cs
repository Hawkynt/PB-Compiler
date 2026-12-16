using System.Text;

namespace PowerBasic.Compiler.Ir.Profiling;

/// <summary>A native counter vector paired with a versioned IR identity map.</summary>
public static class IrNativeProfile {
  internal const int HeaderSize = 12;
  private static ReadOnlySpan<byte> Magic => "PBPROF01"u8;

  /// <summary>Load either the native snapshot or the ordinary JSON profile from a seekable stream.</summary>
  public static IrProfile LoadAny(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    if (!stream.CanRead || !stream.CanSeek)
      throw new ArgumentException("profile stream must be readable and seekable", nameof(stream));
    using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
    var position = stream.Position;
    var native = reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic);
    stream.Position = position;
    return native ? Load(stream) : IrProfile.Load(stream);
  }

  /// <summary>Load and validate a native snapshot without closing the stream.</summary>
  public static IrProfile Load(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    if (!stream.CanRead)
      throw new ArgumentException("profile stream must be readable", nameof(stream));
    using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
    try {
      if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
        throw new InvalidDataException("invalid native profile magic");
      var count = reader.ReadUInt32();
      if (count > int.MaxValue || (stream.CanSeek && count * 8UL > (ulong)(stream.Length - stream.Position)))
        throw new InvalidDataException("invalid native profile count");
      var counts = new List<ulong>();
      for (uint i = 0; i < count; ++i)
        counts.Add(reader.ReadUInt64());
      return Resolve(IrProfile.Load(stream), counts);
    } catch (EndOfStreamException exception) {
      throw new InvalidDataException("truncated native profile", exception);
    }
  }

  private static IrProfile Resolve(IrProfile map, IReadOnlyList<ulong> counts) {
    var result = new IrProfile();
    var seen = new HashSet<ulong>();
    ulong ResolveIndex(ulong index) {
      if (index >= (ulong)counts.Count || !seen.Add(index))
        throw new InvalidDataException("invalid or duplicate native profile index");
      return counts[(int)index];
    }
    foreach (var (key, index) in map.BlockCounts)
      result.AddBlockCount(key.FunctionName, key.BlockId, ResolveIndex(index));
    foreach (var (key, index) in map.EdgeCounts)
      result.AddEdgeCount(key.FunctionName, key.SourceBlockId, key.TargetBlockId, ResolveIndex(index));
    foreach (var (key, index) in map.CallCounts)
      result.AddCallCount(key.CallerName, key.BlockId, key.CallOrdinal, key.CalleeName, ResolveIndex(index));
    if (seen.Count != counts.Count)
      throw new InvalidDataException("native profile does not map every counter");
    return result;
  }

  internal static byte[] CreateSnapshot(IReadOnlyList<object> sites) {
    var map = new IrProfile();
    for (var i = 0; i < sites.Count; ++i)
      switch (sites[i]) {
        case IrProfileBlockKey key: map.AddBlockCount(key.FunctionName, key.BlockId, (ulong)i); break;
        case IrProfileEdgeKey key: map.AddEdgeCount(key.FunctionName, key.SourceBlockId, key.TargetBlockId, (ulong)i); break;
        case IrProfileCallKey key: map.AddCallCount(key.CallerName, key.BlockId, key.CallOrdinal, key.CalleeName, (ulong)i); break;
        default: throw new ArgumentException("unknown native profile site", nameof(sites));
      }
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
    writer.Write(Magic.ToArray());
    writer.Write(sites.Count);
    for (var i = 0; i < sites.Count; ++i)
      writer.Write(0UL);
    writer.Flush();
    map.Save(stream);
    return stream.ToArray();
  }
}
