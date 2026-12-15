using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>Instruction-boundary-aware static cost proxy for the x64 battery. Only known scalar
/// forms and unmasked packed integer add/move forms are admitted. Intel SDM Vol. 2, instruction
/// format and PADDB/PADDW/PADDD/PADDQ, MOVDQU and VMOVDQU instruction entries.</summary>
internal static class OptimizationBatteryNativeMetrics {
  internal sealed record Metrics(long Cycles, int Loads, int VectorBits, int Lanes, IReadOnlySet<string> Mnemonics) {
    public double CyclesPerElement => (double)this.Cycles / this.Lanes;
    public double LoadsPerElement => (double)this.Loads / this.Lanes;
  }

  private readonly record struct Instruction(int Length, int Cycles, int Loads = 0,
    int VectorBits = 0, int ElementBits = 0, string? Mnemonic = null);

  public static Metrics Measure(ReadOnlySpan<byte> code, OptimizationBatteryTarget profile, bool allowCalls = false) {
    if (!profile.IsNative)
      throw new ArgumentException("expected a native profile", nameof(profile));
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    long cycles = 0;
    var loads = 0;
    var width = 0;
    var element = 0;
    var moveWidth = 0;
    for (var offset = 0; offset < code.Length;) {
      var instruction = _Decode(code[offset..], profile, allowCalls);
      if (instruction.Length <= 0 || instruction.Length > code.Length - offset || instruction.Length > 15)
        throw new InvalidOperationException($"unsupported or truncated x64 instruction at +0x{offset:X}");
      if (instruction.VectorBits != 0) {
        if (moveWidth != 0 && moveWidth != instruction.VectorBits)
          throw new InvalidOperationException("mixed vector widths in one estimate");
        moveWidth = instruction.VectorBits;
        if (instruction.ElementBits != 0) {
          if (element != 0 && element != instruction.ElementBits)
            throw new InvalidOperationException("mixed vector element sizes in one estimate");
          (width, element) = (instruction.VectorBits, instruction.ElementBits);
        }
      }
      if (instruction.Mnemonic is { } name)
        names.Add(name);
      cycles += instruction.Cycles;
      loads += instruction.Loads;
      offset += instruction.Length;
    }
    return new(cycles, loads, width, element == 0 ? 1 : width / element, names);
  }

  public static (bool Ok, string Detail) EvaluateLoop(string verb, string argument,
      OptimizationBatteryTarget profile, Metrics measured, Metrics? plain = null) {
    switch (verb) {
      case "vectorized-loop" or "no-scalar-main-loop" when argument.Length == 0:
        return (measured.VectorBits > 0, $"observed vector arithmetic width: {measured.VectorBits} bits");
      case "require": {
        var parts = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts[0] != "vector-width" || !int.TryParse(parts[1], out var bits)
            || bits is not (128 or 256 or 512))
          return (false, $"unknown native requirement '{argument}'");
        if (bits > profile.VectorBits)
          return (false, $"target budget {profile.VectorBits} bits cannot satisfy {bits} bits");
        return (measured.VectorBits == bits, $"required {bits}-bit arithmetic, observed {measured.VectorBits} bits");
      }
      case "max-loads-per-iteration": {
        if (!double.TryParse(argument, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var limit) || !double.IsFinite(limit) || limit < 0)
          return (false, $"'{argument}' is not a finite nonnegative load count");
        return (measured.LoadsPerElement <= limit,
          FormattableString.Invariant($"{measured.LoadsPerElement:G} loads per element (limit {limit:G})"));
      }
      case "estimated-throughput-better-than-unoptimized" when argument.Length == 0:
        if (plain is null || plain.VectorBits != 0)
          return (false, "expected a scalar unoptimized loop");
        return (measured.CyclesPerElement < plain.CyclesPerElement,
          FormattableString.Invariant($"{plain.CyclesPerElement:G} -> {measured.CyclesPerElement:G} estimated cycles/element"));
      default:
        return (false, $"unsupported loop assertion '{verb} {argument}'");
    }
  }

  private static Instruction _Decode(ReadOnlySpan<byte> bytes, OptimizationBatteryTarget profile, bool allowCalls) {
    if (bytes.IsEmpty)
      return default;
    if (bytes[0] is 0xC4 or 0xC5 or 0x62)
      return _DecodeVector(bytes, profile);
    var prefix = 0;
    var operand16 = false;
    var operand64 = false;
    if (bytes[prefix] is 0x66 or 0xF2 or 0xF3) {
      if (bytes.Length < 2)
        return default;
      if (bytes[1] == 0x0F && (bytes[prefix] is 0x66 or 0xF3)
          && bytes.Length >= 3 && (bytes[2] is 0xFC or 0xFD or 0xFE or 0xD4 or 0x6F or 0x7F))
        return _DecodeVector(bytes, profile);
      if (bytes[prefix] != 0x66)
        return default;
      operand16 = true;
      ++prefix;
    }
    if (bytes[prefix] is >= 0x40 and <= 0x4F) {
      operand64 = (bytes[prefix++] & 8) != 0;
      if (prefix == bytes.Length)
        return default;
    }
    var word = operand16 && !operand64 ? 2 : 4;
    var instruction = _DecodeScalar(bytes[prefix..], profile.Cost, word, operand64, allowCalls);
    return instruction.Length == 0 ? default : instruction with { Length = instruction.Length + prefix };
  }

  private static Instruction _DecodeScalar(ReadOnlySpan<byte> bytes, TargetCost cost, int word, bool wide,
      bool allowCalls) {
    var op = bytes[0];
    var alu = cost.ScalarAluCycles;
    var mem = cost.ScalarMemoryAccessCycles;
    var transfer = cost.TakenTransferCycles;
    var imm = (op & 1) == 0 ? 1 : word;
    if (op == 0x0F)
      return _DecodeExtended(bytes, cost);
    return op switch {
      >= 0x50 and <= 0x57 => new(1, alu + mem),
      >= 0x58 and <= 0x5F => new(1, alu + mem, 1),
      0x90 or 0x98 or 0x99 => new(1, alu),
      >= 0xB0 and <= 0xB7 => new(2, alu),
      >= 0xB8 and <= 0xBF => new(1 + (wide ? 8 : word), alu),
      >= 0x70 and <= 0x7F or 0xEB => new(2, transfer),
      0xE9 => new(5, transfer),
      0xE8 when allowCalls => new(5, transfer + mem),
      0xC3 when allowCalls => new(1, transfer + mem, 1),
      0xC2 when allowCalls => new(3, transfer + mem, 1),
      <= 0x3D when (op & 7) <= 3 =>
        _ModRm(bytes, 0, alu, mem, 1, (op & 0x38) == 0x38 || (op & 2) != 0 ? 0 : 1),
      <= 0x3D when (op & 7) is 4 or 5 => new(1 + imm, alu),
      0x84 or 0x85 or 0x8A or 0x8B => _ModRm(bytes, 0, alu, mem, 1, 0),
      0x88 or 0x89 => _ModRm(bytes, 0, alu, mem, 0, 1),
      0x8D => _ModRm(bytes, 0, alu, mem, 0, 0),
      0x86 or 0x87 => _ModRm(bytes, 0, alu, mem, 1, 1),
      0x80 or 0x81 or 0x83 when bytes.Length >= 2 =>
        _ModRm(bytes, op == 0x81 ? word : 1, alu, mem, 1, (bytes[1] & 0x38) == 0x38 ? 0 : 1),
      0xC6 or 0xC7 when bytes.Length >= 2 && (bytes[1] & 0x38) == 0 =>
        _ModRm(bytes, imm, alu, mem, 0, 1),
      0xA8 or 0xA9 => new(1 + imm, alu),
      0x63 => _ModRm(bytes, 0, alu, mem, 1, 0),
      0x69 or 0x6B => _ModRm(bytes, op == 0x69 ? word : 1, cost.Mul16Cycles, mem, 1, 0),
      0xF6 or 0xF7 when bytes.Length >= 2 => _DecodeUnary(bytes, cost, imm),
      0xD0 or 0xD1 => _ModRm(bytes, 0, alu, mem, 1, 1),
      0xC0 or 0xC1 => _ModRm(bytes, 1, alu, mem, 1, 1),
      0xFE or 0xFF when bytes.Length >= 2 && (bytes[1] & 0x38) <= 8 =>
        _ModRm(bytes, 0, alu, mem, 1, 1),
      _ => default,
    };
  }

  private static Instruction _DecodeExtended(ReadOnlySpan<byte> bytes, TargetCost cost) {
    if (bytes.Length < 2)
      return default;
    var alu = cost.ScalarAluCycles;
    var mem = cost.ScalarMemoryAccessCycles;
    var result = bytes[1] switch {
      >= 0x80 and <= 0x8F => new Instruction(5, cost.TakenTransferCycles),
      >= 0x90 and <= 0x9F => _ModRm(bytes[1..], 0, alu, mem, 0, 1),
      0xB6 or 0xB7 or 0xBE or 0xBF => _ModRm(bytes[1..], 0, alu, mem, 1, 0),
      0xAF => _ModRm(bytes[1..], 0, cost.Mul16Cycles, mem, 1, 0),
      _ => default,
    };
    return result.Length == 0 ? default : result with { Length = result.Length + 1 };
  }

  private static Instruction _DecodeUnary(ReadOnlySpan<byte> bytes, TargetCost cost, int immediate)
    => ((bytes[1] >> 3) & 7) switch {
      0 => _ModRm(bytes, immediate, cost.ScalarAluCycles, cost.ScalarMemoryAccessCycles, 1, 0),
      2 or 3 => _ModRm(bytes, 0, cost.ScalarAluCycles, cost.ScalarMemoryAccessCycles, 1, 1),
      4 or 5 => _ModRm(bytes, 0, cost.Mul16Cycles, cost.ScalarMemoryAccessCycles, 1, 0),
      6 or 7 => _ModRm(bytes, 0, cost.Div16Cycles, cost.ScalarMemoryAccessCycles, 1, 0),
      _ => default,
    };

  private static Instruction _DecodeVector(ReadOnlySpan<byte> bytes, OptimizationBatteryTarget profile) {
    var (prefix, width, pp, family) = _VectorPrefix(bytes);
    if (prefix == 0 || width > profile.VectorBits || family > profile.VectorBits || bytes.Length <= prefix + 1)
      return default;
    var op = bytes[prefix];
    var element = pp == 1 ? op switch { 0xFC => 8, 0xFD => 16, 0xFE => 32, 0xD4 => 64, _ => 0 } : 0;
    // The AVX-512 profile requires F, not the optional BW or VL extensions.
    if (family == 512 && (width != 512 || element is 8 or 16 || pp == 3))
      return default;
    if (family == 512 && element != 0 && ((bytes[2] & 0x80) != 0) != (element == 64))
      return default;
    var isMove = (op is 0x6F or 0x7F) && pp == 2;
    if (element == 0 && !isMove)
      return default;
    var name = element switch {
      8 => "paddb", 16 => "paddw", 32 => "paddd", 64 => "paddq", _ => "movdqu",
    };
    var result = _ModRm(bytes[prefix..], 0, profile.Cost.ScalarAluCycles,
      profile.Cost.ScalarMemoryAccessCycles, op == 0x7F ? 0 : 1, op == 0x7F ? 1 : 0);
    return result.Length == 0 ? default : result with {
      Length = result.Length + prefix, VectorBits = width, ElementBits = element,
      Mnemonic = family == 128 ? name : "v" + name,
    };
  }

  private static (int Prefix, int Width, int Pp, int Family) _VectorPrefix(ReadOnlySpan<byte> bytes) {
    // Family is the minimum profile budget, including VEX.128 and EVEX.128/256.
    if (bytes.Length >= 3 && bytes[0] is 0x66 or 0xF3 && bytes[1] == 0x0F)
      return (2, 128, bytes[0] == 0x66 ? 1 : 2, 128);
    if (bytes.Length >= 3 && bytes[0] == 0xC5)
      return (2, (bytes[1] & 4) == 0 ? 128 : 256, bytes[1] & 3, 256);
    if (bytes.Length >= 4 && bytes[0] == 0xC4 && (bytes[1] & 31) == 1)
      return (3, (bytes[2] & 4) == 0 ? 128 : 256, bytes[2] & 3, 256);
    if (bytes.Length >= 5 && bytes[0] == 0x62 && (bytes[1] & 15) == 1
        && (bytes[2] & 4) != 0 && (bytes[3] & 0x97) == 0) {
      var ll = (bytes[3] >> 5) & 3;
      return ll == 3 ? default : (4, 128 << ll, bytes[2] & 3, 512);
    }
    return default;
  }

  private static Instruction _ModRm(ReadOnlySpan<byte> bytes, int immediate, int cycles, int memoryCycles,
      int loads, int stores) {
    if (bytes.Length < 2)
      return default;
    var modrm = bytes[1];
    var mod = modrm >> 6;
    var rm = modrm & 7;
    var length = 2;
    if (mod == 3)
      return new(length + immediate, cycles);
    var baseField = rm;
    if (rm == 4) {
      if (bytes.Length < 3)
        return default;
      baseField = bytes[length++] & 7;
    }
    length += mod switch { 0 when baseField == 5 => 4, 1 => 1, 2 => 4, _ => 0 };
    return new(length + immediate, cycles + memoryCycles * (loads + stores), loads);
  }
}
