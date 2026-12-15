using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace PowerBasic.Compiler.Emit;

/// <summary>Point samples captured from one exact, single-segment DOS MZ image.</summary>
public sealed class DosSampleCapture {
  private const string _MAGIC = "PBCSAMPLE1";
  private readonly string _fingerprint;
  private readonly ushort _loadSegment;
  private readonly (ushort Segment, ushort Offset)[] _samples;

  private DosSampleCapture(string fingerprint, ushort loadSegment, (ushort, ushort)[] samples) {
    this._fingerprint = fingerprint;
    this._loadSegment = loadSegment;
    this._samples = samples;
  }

  /// <summary>Fingerprint of the unrelocated linked image, independent of the DOS load segment.</summary>
  public static string Fingerprint(LinkedImage image) {
    ArgumentNullException.ThrowIfNull(image);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    hash.AppendData(image.Code);
    hash.AppendData(image.Data);
    return Convert.ToHexString(hash.GetHashAndReset());
  }

  /// <summary>Reads either an external text capture or a native binary capture from a seekable stream.</summary>
  public static DosSampleCapture Read(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    if (!stream.CanSeek)
      throw new ArgumentException("sample capture stream must be seekable", nameof(stream));
    var start = stream.Position;
    Span<byte> prefix = stackalloc byte[8];
    var length = stream.ReadAtLeast(prefix, prefix.Length, throwIfEndOfStream: false);
    stream.Position = start;
    if (length == prefix.Length && prefix.SequenceEqual("PBCSMP2\0"u8))
      return _ReadBinary(stream);
    using var reader = new StreamReader(stream, leaveOpen: true);
    return Read(reader);
  }

  private static DosSampleCapture _ReadBinary(Stream stream) {
    Span<byte> header = stackalloc byte[44];
    if (stream.ReadAtLeast(header, header.Length, throwIfEndOfStream: false) != header.Length)
      throw new InvalidDataException("truncated binary sample header");
    var loadSegment = BinaryPrimitives.ReadUInt16LittleEndian(header[40..]);
    var byteCount = BinaryPrimitives.ReadUInt16LittleEndian(header[42..]);
    if ((byteCount & 1) != 0 || byteCount > DosSampleLauncher.BufferBytes || (loadSegment == 0 && byteCount != 0))
      throw new InvalidDataException("invalid binary sample count or load segment");
    var bytes = new byte[byteCount];
    if (stream.ReadAtLeast(bytes, byteCount, throwIfEndOfStream: false) != byteCount || stream.ReadByte() != -1)
      throw new InvalidDataException("binary sample length does not match the header");
    var samples = new (ushort, ushort)[byteCount / 2];
    for (var index = 0; index < samples.Length; ++index)
      samples[index] = (loadSegment, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(index * 2)));
    return new(Convert.ToHexString(header[8..40]), loadSegment, samples);
  }

  /// <summary>Reads the versioned text capture; malformed lines are never silently discarded.</summary>
  public static DosSampleCapture Read(TextReader reader) {
    ArgumentNullException.ThrowIfNull(reader);
    var header = _Fields(reader.ReadLine());
    if (header.Length != 2 || header[0] != _MAGIC || header[1].Length != 64
        || !header[1].All(Uri.IsHexDigit))
      throw new InvalidDataException("invalid DOS sample fingerprint header");

    var baseLine = _Fields(reader.ReadLine());
    if (baseLine.Length != 2 || baseLine[0] != "BASE" || !_TryHexWord(baseLine[1], out var loadSegment))
      throw new InvalidDataException("invalid DOS sample load segment");

    var samples = new List<(ushort, ushort)>();
    for (var lineNumber = 3; reader.ReadLine() is { } line; ++lineNumber) {
      var fields = _Fields(line);
      if (fields.Length != 2 || !_TryHexWord(fields[0], out var segment)
          || !_TryHexWord(fields[1], out var offset))
        throw new InvalidDataException($"invalid DOS sample on line {lineNumber}");
      samples.Add((segment, offset));
    }

    return new(header[1], loadSegment, samples.ToArray());
  }

  /// <summary>Rejects mismatched builds and ignores samples taken outside the program's near code.</summary>
  public PostLinkProfile Attribute(LinkedImage image) {
    ArgumentNullException.ThrowIfNull(image);
    if (!string.Equals(this._fingerprint, Fingerprint(image), StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("DOS sample capture does not match the baseline linked image");

    return PostLinkSampleAttribution.Attribute(image, this._samples
      .Where(sample => sample.Segment == this._loadSegment && sample.Offset < image.Code.Length)
      .Select(sample => new PostLinkIpSample(sample.Offset)));
  }

  private static string[] _Fields(string? line)
    => line?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];

  private static bool _TryHexWord(string text, out ushort value) {
    value = 0;
    return text.Length == 4 && ushort.TryParse(text, NumberStyles.AllowHexSpecifier,
      CultureInfo.InvariantCulture, out value);
  }
}
