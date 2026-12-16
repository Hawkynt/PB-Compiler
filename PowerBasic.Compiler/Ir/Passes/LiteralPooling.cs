using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0011 — shares contained and overlapping literal bytes after string folding has finished. Only bounded,
/// read-only runtime consumers are eligible; observable or escaping addresses remain distinct.
/// </summary>
public static class LiteralPooling {

  public static int Run(IrModule module) => Run(module, false);

  public static int Run(IrModule module, bool placeHotLiterals) {
    ArgumentNullException.ThrowIfNull(module);
    var opaque = module.Functions.Any(function => function.HasInlineAsm);
    if (!placeHotLiterals || opaque)
      foreach (var global in module.Globals)
        global.HotLiteralRegion = null;
    if (opaque)
      return 0;

    var literals = module.Globals.Where(IsCandidate)
      .OrderByDescending(global => global.Bytes!.Length)
      .ThenBy(global => global.Name, StringComparer.Ordinal)
      .ToArray();
    // O0394: a pool never spans two placement regions, so each one keeps its own island.
    if (placeHotLiterals)
      LiteralPoolPlacement.Classify(literals);
    var pools = new List<LiteralPool>();
    foreach (var literal in literals) {
      var host = pools.FirstOrDefault(pool => pool.Region == literal.HotLiteralRegion
        && pool.Bytes.AsSpan().IndexOf(literal.Bytes!) >= 0);
      if (host is null)
        pools.Add(new(literal.Bytes!, [literal], literal.HotLiteralRegion));
      else
        host.Members.Add(literal);
    }

    // Complete the layout before touching IR: an intermediate GEP would otherwise hide the
    // original read-only proof and a subsequent prepend would have to rebase that pointer.
    var packed = new List<LiteralPool>();
    foreach (var pool in pools) {
      var current = pool;
      while (TryMerge(current, packed, out var merged))
        current = merged;
      packed.Add(current);
    }

    return packed.Sum(pool => Apply(module, pool));
  }

  private static bool TryMerge(LiteralPool current, List<LiteralPool> hosts, out LiteralPool merged) {
    var bestIndex = -1;
    var bestSaving = 0;
    var existingFirst = true;
    for (var i = 0; i < hosts.Count; ++i) {
      var host = hosts[i];
      if (host.Region != current.Region)
        continue;
      var saving = GetSaving(host.Bytes, current.Bytes, out var hostFirst);
      if (saving <= bestSaving)
        continue;
      bestIndex = i;
      bestSaving = saving;
      existingFirst = hostFirst;
    }

    if (bestIndex < 0) {
      merged = current;
      return false;
    }

    var best = hosts[bestIndex];
    var left = existingFirst ? best.Bytes : current.Bytes;
    var right = existingFirst ? current.Bytes : best.Bytes;
    var bytes = left;
    if (bestSaving != right.Length) {
      bytes = new byte[left.Length + (right.Length - bestSaving)];
      left.CopyTo(bytes, 0);
      right.AsSpan(bestSaving).CopyTo(bytes.AsSpan(left.Length));
    }
    best.Members.AddRange(current.Members);
    hosts.RemoveAt(bestIndex);
    merged = new(bytes, best.Members, best.Region);
    return true;
  }

  private static int GetSaving(byte[] host, byte[] current, out bool hostFirst) {
    hostFirst = true;
    if (host.AsSpan().IndexOf(current) >= 0)
      return current.Length;
    if (current.AsSpan().IndexOf(host) >= 0) {
      hostFirst = false;
      return host.Length;
    }

    // Native consumers use 16-bit offsets. Do not grow a shared byte vector past that boundary.
    // The necessary minimum saving also avoids an overlap search for impossible pairs.
    var requiredSaving = (long)host.Length + current.Length - ushort.MaxValue;
    if (requiredSaving >= Math.Min(host.Length, current.Length))
      return 0;
    var forward = ConstantDataMerging.SuffixPrefixOverlap(host, current);
    var backward = ConstantDataMerging.SuffixPrefixOverlap(current, host);
    hostFirst = forward >= backward;
    var saving = Math.Max(forward, backward);
    return saving >= requiredSaving ? saving : 0;
  }

  private static int Apply(IrModule module, LiteralPool pool) {
    if (pool.Members.Count == 1)
      return 0;

    // Do not change Bytes on an interned global: its old byte vector is the cache key.
    // A synthesized pool must not be interned either, since an equal but unsafe literal may exist.
    var host = pool.Members.FirstOrDefault(member => ReferenceEquals(member.Bytes, pool.Bytes));
    var target = host ?? new IrGlobalVariable(pool.Members[0].Name, IrType.I8) {
      Bytes = pool.Bytes,
      Count = pool.Bytes.Length,
      IsZeroInitialized = false,
      HotLiteralRegion = pool.Region,
    };

    foreach (var literal in pool.Members) {
      if (ReferenceEquals(literal, host))
        continue;
      var offset = pool.Bytes.AsSpan().IndexOf(literal.Bytes!);
      foreach (var user in literal.Users.Distinct<IrInstruction>(ReferenceEqualityComparer.Instance).ToArray()) {
        IrValue pointer = target;
        if (offset != 0)
          pointer = user.Parent!.InsertBefore(new IrGep(target, new IrConstantInt(IrType.I32, offset)), user);
        user.ReplaceOperand(literal, pointer);
      }
      module.RemoveGlobal(literal);
    }
    if (host is null)
      module.AddGlobal(target);
    return pool.Members.Count - 1;
  }

  private sealed record LiteralPool(byte[] Bytes, List<IrGlobalVariable> Members, LiteralPoolRegion? Region);

  private static bool IsCandidate(IrGlobalVariable global) {
    if (!global.Name.StartsWith(".str", StringComparison.Ordinal)
        || global.Bytes is not { Length: > 0 } bytes || global.ValueType != IrType.I8 || global.HasNoUsers)
      return false;
    return global.Users.All(user => IsBoundedRead(user, global, bytes.Length));
  }

  private static bool IsBoundedRead(IrInstruction user, IrGlobalVariable literal, int size) {
    if (user.Parent is null || user is not IrCall { Callee: IrFunction { IsDeclaration: true } callee } call)
      return false;
    var pointerIndex = callee.Name switch {
      "rt_print_str" or "rt_str_const" when call.ArgCount == 2 => 1,
      "rt_fprint_str" or "rt_str_append_lit" when call.ArgCount == 3 => 2,
      _ => 0,
    };
    if (pointerIndex == 0 || !ReferenceEquals(call.GetOperand(pointerIndex), literal)
        || call.GetOperand(pointerIndex + 1) is not IrConstantInt { Value: var length }
        || length < 0 || length > size)
      return false;
    // Reject a second occurrence in another argument position: that is not a proven byte read.
    return call.Operands.Count(operand => ReferenceEquals(operand, literal)) == 1;
  }
}
