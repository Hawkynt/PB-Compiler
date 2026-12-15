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
