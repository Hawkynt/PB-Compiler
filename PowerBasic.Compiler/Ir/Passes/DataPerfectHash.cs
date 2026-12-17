namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>A bounded, collision-free bit-window mapping from integer keys to original data indices.</summary>
internal sealed record DataPerfectHash(int Shift, byte[] Indices) {

  private const int _MIN_KEYS = 8;
  private const int _MAX_KEYS = 256;

  /// <summary>Finds the smallest compact table, or leaves the existing dispatch strategy in place.</summary>
  public static DataPerfectHash? TryCreate(long[] keys, int bits, bool isStringFeature = false) {
    if (keys.Length < (isStringFeature ? 4 : _MIN_KEYS) || keys.Length > _MAX_KEYS || bits is not (8 or 16))
      return null;

    for (var width = 1; width <= Math.Min(8, bits); ++width) {
      var size = 1 << width;
      if (size < keys.Length || size > 2 * keys.Length)
        continue;
      for (var shift = 0; shift <= bits - width; ++shift) {
        var indices = new byte[size];
        var occupied = new bool[size];
        var distinct = true;
        for (var i = 0; i < keys.Length; ++i) {
          var slot = (int)((keys[i] >> shift) & (size - 1));
          if (occupied[slot]) {
            distinct = false;
            break;
          }
          occupied[slot] = true;
          indices[slot] = (byte)i;
        }
        if (!distinct)
          continue;
        // A small low-bit set already has a cheap backend dispatch. Avoid replacing
        // it with two dependent memory reads merely to use another hash.
        if (!isStringFeature && shift == 0 && keys.Length < 16)
          return null;
        return new(shift, indices);
      }
    }
    return null;
  }
}
