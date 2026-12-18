namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>Physical layout of one compiler-owned worker payload; never applies to source arrays.</summary>
public sealed record IrWorkerStorageLayout(int StrideBytes, int AlignmentBytes);

/// <summary>
/// O0317 — cache-line isolation for compiler-owned per-worker state on hosted targets.
/// <para>
/// The per-worker partial accumulators of the O0312 reduction are already private to each thread
/// through the OpenMP reduction clause in <c>runtime/pbc_parallel.c</c>, so that lowering needs
/// no padding. This policy is the single place any future shared per-worker slot array takes its
/// alignment and stride from; DOS targets (16-bit pointers, no coherent multi-core cache) decline.
/// </para>
/// </summary>
public static class FalseSharingAvoidance {

  /// <summary>Current opt-in hosted policy (C/LLVM): 64-bit pointers, 64-byte cache lines.</summary>
  public static IrDataLayoutTarget HostedTarget { get; } = new(64, CacheLineBytes: 64);

  /// <summary>
  /// Aligns each worker slot to a cache line and rounds its stride up to whole lines. Returns null
  /// for a DOS-class target, an unknown or non-power-of-two line, an empty payload or a stride that
  /// does not fit in <see cref="int"/>.
  /// </summary>
  public static IrWorkerStorageLayout? TryCreate(IrDataLayoutTarget target, int payloadBytes) {
    ArgumentNullException.ThrowIfNull(target);
    var line = target.CacheLineBytes;
    if (target.PointerBits <= 16 || payloadBytes <= 0 || line < 8 || (line & (line - 1)) != 0)
      return null;
    var stride = ((long)payloadBytes + line - 1) / line * line;
    return stride <= int.MaxValue ? new((int)stride, line) : null;
  }
}
