using System.Globalization;
using System.Text.RegularExpressions;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Runtime;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>A named scenario target. The same profile configures the compiler and the estimator.</summary>
internal sealed record OptimizationBatteryTarget(string Cpu, TargetCost Cost, int VectorBits = 0) {
  public bool IsNative => this.VectorBits != 0;
  public RuntimeTarget Hardware => RuntimeTarget.For(this.Cpu);
  public static OptimizationBatteryTarget Parse(string name) => name.ToLowerInvariant() switch {
    "8086-speed" => new("8086", TargetCost.For(86, true, false)),
    "386-speed" => new("80386", TargetCost.For(386, true, false)),
    "pentium-speed" => new("80586", TargetCost.For(586, true, false)),
    "p6-speed" => new("686", TargetCost.For(686, true, false)),
    "generic-size" => new("8086", TargetCost.For(86, false, true)),
    "x86-64-sse2" => new("SSE2", TargetCost.For(686, true, false), 128),
    "x86-64-avx2" => new("AVX2", TargetCost.For(686, true, false), 256),
    "x86-64-avx512" => new("AVX512", TargetCost.For(686, true, false), 512),
    _ => throw new InvalidOperationException($"unsupported optimization battery target '{name}'"),
  };

  public string ConfigureSource(string source) {
    var body = Regex.Replace(source, @"^[ \t]*\$(CPU|OPTIMIZE)\b[^\r\n]*\r?$", "",
      RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);
    var objective = this.Cost.Objective == CostObjective.Size ? "SIZE" : "SPEED";
    return $"$CPU {this.Cpu}\n$OPTIMIZE {objective}\n{body}";
  }
}

/// <summary>Static serial estimates over complete x86-16 instructions, not a simulator or throughput model.
/// Encoding reference: Intel SDM volume 2, instruction format and opcode maps.
/// Unknown encodings are errors rather than an assumed cheap instruction.</summary>
internal static class OptimizationBatteryCycles {
  public static long Estimate(ReadOnlySpan<byte> code, TargetCost cost) {
    ArgumentNullException.ThrowIfNull(cost);
    long cycles = 0;
    for (var offset = 0; offset < code.Length;) {
      var (length, price) = _Decode(code[offset..], cost);
      if (length <= 0 || length > code.Length - offset)
        throw new InvalidOperationException($"unsupported or truncated instruction at +0x{offset:X} (0x{code[offset]:X2})");
      cycles += price;
      offset += length;
    }
    return cycles;
  }

  public static (bool Ok, string Detail) Evaluate(string verb, string argument, ReadOnlySpan<byte> optimized,
      ReadOnlySpan<byte> plain, TargetCost cost) {
    try {
      var after = Estimate(optimized, cost);
      if (verb.Equals("estimated-cycles<=", StringComparison.OrdinalIgnoreCase)) {
        if (!long.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var limit))
          return (false, $"'{argument}' is not a nonnegative cycle count");
        return (after <= limit, $"{after} estimated cycles (limit {limit})");
      }
      if (!verb.Equals("estimated-cycles-better-than-unoptimized", StringComparison.OrdinalIgnoreCase)
          || argument.Length != 0)
        return (false, $"invalid cycle assertion '{verb} {argument}'");
      var before = Estimate(plain, cost);
      return (after < before, $"{before} -> {after} estimated cycles");
    } catch (InvalidOperationException exception) {
      return (false, exception.Message);
    }
  }

  private static (int Length, int Cycles) _Decode(ReadOnlySpan<byte> code, TargetCost cost) {
    var simple = cost.ScalarAluCycles;
    var memory = cost.ScalarMemoryAccessCycles;
    var transfer = cost.TakenTransferCycles;
    var prefix = 0;
    var wide = false;
    while (prefix < code.Length && code[prefix] is 0x26 or 0x2E or 0x36 or 0x3E or 0x64 or 0x65 or 0x66) {
      if (code[prefix] is 0x64 or 0x65 or 0x66 && cost.Tier < CpuTier.I80386)
        return default;
      wide |= code[prefix++] == 0x66;
      if (prefix == 15)
        return default;
    }
    if (prefix == code.Length)
      return default;
    var bytes = code[prefix..];
    var op = bytes[0];
    var word = wide ? 4 : 2;
    var immediate = (op & 1) == 0 ? 1 : word;
    // The emitter's frame clear materializes CX, zeros AX, then uses REP STOSW.
    // Charge all three instructions and the known number of memory writes. An arbitrary REP
    // remains unsupported: its iteration count is not recoverable from the opcode alone.
    if (prefix == 0 && bytes is [0xB9, var lo, var hi, 0x31 or 0x33, 0xC0, 0xF3, 0xAB, ..])
      return (7, 3 * simple + (lo | hi << 8) * (simple + memory));
    var (length, price) = op switch {
      >= 0x40 and <= 0x4F or >= 0x90 and <= 0x97 or 0x98 or 0x99 or 0xF8 or 0xF9 or 0xFC or 0xFD or 0x9E or 0x9F => (1, simple),
      >= 0x50 and <= 0x5F or 0x06 or 0x07 or 0x0E or 0x16 or 0x17 or 0x1E or 0x1F or 0x9C or 0x9D => (1, simple + memory),
      >= 0xB0 and <= 0xB7 => (2, simple),
      >= 0xB8 and <= 0xBF => (1 + word, simple),
      >= 0xA0 and <= 0xA3 => (3, simple + memory),
      >= 0x70 and <= 0x7F or 0xE0 or 0xE1 or 0xE2 or 0xE3 or 0xEB => (2, transfer),
      0xE9 => (1 + word, transfer),
      0xE8 => (1 + word, transfer + memory),
      0xC3 => (1, transfer + memory),
      0x9B => (1, cost.X87WaitCycles),
      >= 0xD8 and <= 0xDF when !wide => _X87(bytes, cost),
      0xC2 => (3, transfer + memory),
      0x68 when cost.Tier >= CpuTier.I80286 => (1 + word, simple + memory),
      0x6A when cost.Tier >= CpuTier.I80286 => (2, simple + memory),
      0x0F when bytes.Length >= 2 && bytes[1] is >= 0x80 and <= 0x8F && cost.Tier >= CpuTier.I80386
        => (2 + word, transfer),
      0x0F when bytes.Length >= 2 && bytes[1] == 0xAF && !wide && cost.Tier >= CpuTier.I80386
        => _ModRm(bytes[1..], 0, cost.Mul16Cycles, memory, 1, 1),
      0x0F when bytes.Length >= 2 && bytes[1] is 0xB6 or 0xB7 or 0xBE or 0xBF && cost.Tier >= CpuTier.I80386
        => _ModRm(bytes[1..], 0, simple, memory, 1, 1),
      0x0F when bytes.Length >= 2 && bytes[1] is >= 0x90 and <= 0x9F && cost.Tier >= CpuTier.I80386
        => _ModRm(bytes[1..], 0, simple, memory, 1, 1),
      0x69 or 0x6B when !wide && cost.Tier >= CpuTier.I80286
        => _ModRm(bytes, op == 0x69 ? 2 : 1, cost.Mul16Cycles, memory, 1),
      <= 0x3D when (op & 7) <= 3 => _ModRm(bytes, 0, simple, memory, (op & 0x38) == 0x38 || (op & 2) != 0 ? 1 : 2),
      <= 0x3D when (op & 7) is 4 or 5 => (1 + immediate, simple),
      0x84 or 0x85 or 0x88 or 0x89 or 0x8A or 0x8B or 0x8C or 0x8E => _ModRm(bytes, 0, simple, memory, 1),
      0x8D => _ModRm(bytes, 0, simple, memory, 0),
      0x86 or 0x87 => _ModRm(bytes, 0, simple, memory, 2),
      0x80 or 0x81 or 0x83 when bytes.Length >= 2
        => _ModRm(bytes, op == 0x81 ? word : 1, simple, memory, (bytes[1] & 0x38) == 0x38 ? 1 : 2),
      0xC6 or 0xC7 when bytes.Length >= 2 && (bytes[1] & 0x38) == 0 => _ModRm(bytes, immediate, simple, memory, 1),
      0xA8 or 0xA9 => (1 + immediate, simple),
      0xF6 or 0xF7 when bytes.Length >= 2 => _Unary(bytes, cost, immediate, wide),
      0xD0 or 0xD1 => _ModRm(bytes, 0, simple, memory, 2),
      0xC0 or 0xC1 when cost.Tier >= CpuTier.I80286 => _ModRm(bytes, 1, simple, memory, 2),
      0x8F when bytes.Length >= 2 && (bytes[1] & 0x38) == 0
        => _ModRm(bytes, 0, simple + memory, memory, 1),
      0xFF when bytes.Length >= 2 && (bytes[1] & 0x38) == 0x30
        => _ModRm(bytes, 0, simple + memory, memory, 1),
      0xFE or 0xFF when bytes.Length >= 2 && (bytes[1] & 0x38) <= 8 => _ModRm(bytes, 0, simple, memory, 2),
      _ => default,
    };
    return length == 0 || length + prefix > 15 ? default : (length + prefix, price);
  }

  private static (int Length, int Cycles) _X87(ReadOnlySpan<byte> bytes, TargetCost cost) {
    if (bytes.Length < 2)
      return default;
    var op = bytes[0];
    var modrm = bytes[1];
    var field = (modrm >> 3) & 7;
    // The D8/DC real and DA/DE integer memory arithmetic groups share the same operation field.
    int Arithmetic() => field switch {
      0 or 4 or 5 => cost.X87AddCycles,
      1 => cost.X87MultiplyCycles,
      2 or 3 => cost.X87CompareCycles,
      6 or 7 => cost.X87DivideCycles,
      _ => 0,
    };
    if (modrm >= 0xC0) {
      // Register arithmetic and the pop variants; reserved encodings are not arithmetic.
      var cycles = (op, modrm) switch {
        (0xD8, _) => Arithmetic(),
        (0xDC, _) when field is not (2 or 3) => Arithmetic(),
        (0xDE, 0xD9) => cost.X87CompareCycles,
        (0xDE, _) when field is not (2 or 3) => Arithmetic(),
        (0xD9, >= 0xC0 and <= 0xCF) => cost.X87StackCycles,
        (0xD9, >= 0xE8 and <= 0xEE) => cost.X87StackCycles,
        (0xD9, 0xE0 or 0xE1) => cost.X87StackCycles,
        (0xD9, 0xE4) => cost.X87CompareCycles,
        (0xDD, >= 0xD0 and <= 0xDF) => cost.X87StackCycles,
        (0xDF, 0xE0) => cost.X87StackCycles,
        _ => 0,
      };
      return cycles == 0 ? default : (2, cycles);
    }
    var price = (op, field) switch {
      (0xD8 or 0xDA or 0xDC or 0xDE, _) => Arithmetic(),
      (0xD9 or 0xDD, 0) or (0xDB, 5) => cost.X87RealLoadCycles,
      (0xD9 or 0xDD, 2 or 3) or (0xDB, 7) => cost.X87RealStoreCycles,
      (0xDB or 0xDF, 0) or (0xDF, 5) => cost.X87IntegerLoadCycles,
      (0xDB or 0xDF, 2 or 3) or (0xDF, 7) => cost.X87IntegerStoreCycles,
      (0xD9, 5 or 7) or (0xDD, 7) => cost.X87StackCycles,
      _ => 0,
    };
    return price == 0 ? default : _ModRm(bytes, 0, price, cost.ScalarMemoryAccessCycles, 1);
  }

  private static (int Length, int Cycles) _Unary(ReadOnlySpan<byte> bytes, TargetCost cost, int immediate, bool wide)
    => ((bytes[1] >> 3) & 7) switch {
      0 => _ModRm(bytes, immediate, cost.ScalarAluCycles, cost.ScalarMemoryAccessCycles, 1),
      2 or 3 => _ModRm(bytes, 0, cost.ScalarAluCycles, cost.ScalarMemoryAccessCycles, 2),
      4 or 5 when bytes[0] == 0xF7 && !wide
        => _ModRm(bytes, 0, cost.Mul16Cycles, cost.ScalarMemoryAccessCycles, 1),
      6 or 7 when bytes[0] == 0xF7 && !wide
        => _ModRm(bytes, 0, cost.Div16Cycles, cost.ScalarMemoryAccessCycles, 1),
      _ => default,
    };

  private static (int Length, int Cycles) _ModRm(ReadOnlySpan<byte> bytes, int immediate, int cycles,
      int memoryCycles, int accesses, int extraOpcodeBytes = 0) {
    if (bytes.Length < 2)
      return default;
    var modrm = bytes[1];
    var mod = modrm >> 6;
    var displacement = mod switch {
      0 when (modrm & 7) == 6 => 2,
      1 => 1,
      2 => 2,
      _ => 0,
    };
    return (2 + displacement + immediate + extraOpcodeBytes, cycles + (mod == 3 ? 0 : accesses * memoryCycles));
  }
}
