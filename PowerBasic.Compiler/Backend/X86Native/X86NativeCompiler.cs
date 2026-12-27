using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Backend.X86Native;

/// <summary>
/// Compiles an optimized IR module - the program and the portable runtime defined into it - to i386
/// or x64 machine code, with no tool but its own assembler.
///
/// <para>
/// <b>Storage.</b> Local variables and spilled SSA values have slots in the function's frame;
/// eligible integer temporaries occupy registers. Arguments are written into an area the caller reserves on the stack, and a result
/// comes back through one static return area, which the caller reads before anything else can run.
/// Integers are computed in <c>eax</c>/<c>rax</c> with <c>ecx</c>/<c>edx</c> beside them; floats on
/// the x87 stack, loaded from and rounded back into the IEEE format their IR type names - the same
/// 80-bit arithmetic the DOS programs get.
/// </para>
///
/// <para>
/// <b>The operating system</b> is reached through the system primitives of the portable runtime.
/// The selected ABI controls their native calls; PRINT formatting and BASIC errors remain in the
/// portable runtime (<c>Runtime/Portable</c>), compiled here like the program.
/// </para>
/// </summary>
public static partial class X86NativeCompiler {

  /// <summary>
  /// The program's code and data, and its two ways in: <see cref="Start"/>, the executable's entry,
  /// and <see cref="Export"/>, <c>pb_main</c>, which a C program calls.
  /// </summary>
  public sealed record Program(X86Assembler Assembler, X86Label Start, X86Label Export) {
    public X86OperatingSystem OperatingSystem { get; init; }
  }

  public static Program? TryCompile(IrModule module, X86Machine machine, out string? declined)
    => TryCompile(module, machine, new IrBackendOptions(), X86OperatingSystem.Linux, null, out declined);

  /// <summary>With a known executable text offset, try instruction-TLB-aware placement.</summary>
  public static Program? TryCompile(IrModule module, X86Machine machine, int? executableTextOffset, out string? declined)
    => TryCompile(module, machine, new IrBackendOptions(), X86OperatingSystem.Linux, executableTextOffset, out declined);

  public static Program? TryCompile(IrModule module, X86Machine machine, IrBackendOptions options,
      out string? declined)
    => TryCompile(module, machine, options, X86OperatingSystem.Linux, null, out declined);

  public static Program? TryCompile(IrModule module, X86Machine machine, X86OperatingSystem operatingSystem,
      out string? declined)
    => TryCompile(module, machine, new IrBackendOptions(), operatingSystem, null, out declined);

  public static Program? TryCompile(IrModule module, X86Machine machine, X86OperatingSystem operatingSystem,
      int? executableTextOffset, out string? declined)
    => TryCompile(module, machine, new IrBackendOptions(), operatingSystem, executableTextOffset, out declined);

  public static Program? TryCompile(IrModule module, X86Machine machine, IrBackendOptions options,
      X86OperatingSystem operatingSystem, int? executableTextOffset, out string? declined) {
    ArgumentNullException.ThrowIfNull(module);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentOutOfRangeException.ThrowIfNegative(executableTextOffset.GetValueOrDefault());
    if (!Enum.IsDefined(operatingSystem))
      throw new ArgumentOutOfRangeException(nameof(operatingSystem));
    if (IrExtendedTypes.Find(module) is { } extended) {
      declined = $"native x86: no lowering for extended IR type {extended}";
      return null;
    }

    return TryCompile(module, machine, options, operatingSystem, null, null, executableTextOffset, out declined);
  }

  /// <summary>Emit a training executable with the captured original IR sites.</summary>
  public static Program? TryCompile(IrBackendModule compilation, X86Machine machine, string profilePath,
      out string? declined) {
    ArgumentNullException.ThrowIfNull(compilation);
    ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
    if (profilePath.Contains('\0'))
      throw new ArgumentException("profile path contains a null character", nameof(profilePath));
    if (compilation.ProfileSites is not { } sites)
      throw new ArgumentException("compilation did not capture profile sites", nameof(compilation));
    return TryCompile(compilation.Module, machine, compilation.Options, X86OperatingSystem.Linux, sites, profilePath,
      null, out declined);
  }

  private static Program? TryCompile(IrModule module, X86Machine machine, IrBackendOptions options,
      X86OperatingSystem operatingSystem, IrProfileSites? sites, string? profilePath, int? executableTextOffset,
      out string? declined) {
    try {
      var scatter = options.Optimize && options.OptimizeForSpeed && options.RuntimeTarget.HasAvx512;
      Program program;
      // A training executable keeps the original placement its captured sites describe.
      // The iTLB model uses the Linux executable's text offset.
      var bits = NativeBitPlan.For(options.RuntimeTarget, options.IsaPolicy);
      if (sites is null && executableTextOffset is { } offset && operatingSystem == X86OperatingSystem.Linux)
        program = GenerateWithInstructionTlbPlacement(module, machine, scatter, offset, bits);
      else {
        var generator = new ModuleGenerator(module, machine, scatter, operatingSystem) { BitPlan = bits };
        if (sites is not null)
          generator.ConfigureProfile(sites, profilePath!);
        program = generator.Generate();
      }
      declined = null;
      return program;
    } catch (DeclinedException exception) {
      declined = exception.Message;
      return null;
    }
  }

  private static Program GenerateWithInstructionTlbPlacement(IrModule module, X86Machine machine, bool scatter,
      int textOffset, NativeBitPlan bits) {
    var placement = InstructionTlbPlacement.Plan(module);
    if (placement.Orders.Count == 0)
      return new ModuleGenerator(module, machine, scatter) { BitPlan = bits }.Generate();

    var original = new ModuleGenerator(module, machine, scatter, collectRanges: true) { BitPlan = bits };
    var baseline = original.Generate();
    var reordered = new ModuleGenerator(module, machine, scatter, orders: placement.Orders, collectRanges: true) { BitPlan = bits };
    try {
      var candidate = reordered.Generate();
      return placement.IsImprovement(original.Ranges!, reordered.Ranges!, textOffset) ? candidate : baseline;
    } catch (DeclinedException) {
      return baseline;
    }
  }

  private sealed class DeclinedException(string message) : Exception(message);

  private static DeclinedException Decline(string message) => new(message);

  /// <summary>What an IR value is at the machine level.</summary>
  private abstract record Operand;

  /// <summary>An integer constant.</summary>
  private sealed record ConstantOperand(long Value) : Operand;

  /// <summary>A native-width integer temporarily held in a physical register.</summary>
  private sealed record RegisterOperand(X86Reg Register) : Operand;

  /// <summary>A value stored in memory.</summary>
  private sealed record MemoryOperand(X86Mem Place) : Operand;

  /// <summary>A value that IS the address of some memory: a local, a global, a folded offset of one.</summary>
  private sealed record AddressOperand(X86Mem Place) : Operand;
}
