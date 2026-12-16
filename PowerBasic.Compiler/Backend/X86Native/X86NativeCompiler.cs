using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Backend.X86Native;

/// <summary>
/// Compiles an optimized IR module - the program and the portable runtime defined into it - to i386
/// or x64 machine code, with no tool but its own assembler.
///
/// <para>
/// <b>Storage.</b> Every SSA value and local has a slot in its function's frame, addressed from the
/// frame pointer; arguments are written into an area the caller reserves on the stack, and a result
/// comes back through one static return area, which the caller reads before anything else can run.
/// Integers are computed in <c>eax</c>/<c>rax</c> with <c>ecx</c>/<c>edx</c> beside them; floats on
/// the x87 stack, loaded from and rounded back into the IEEE format their IR type names - the same
/// 80-bit arithmetic the DOS programs get.
/// </para>
///
/// <para>
/// <b>The operating system</b> is reached only through the two primitives the portable runtime is
/// written against: <c>sys_write(buffer, length)</c> and <c>sys_exit(code)</c>, each a Linux system
/// call emitted in place. Everything else - <c>PRINT</c>'s formatting, BASIC's errors - is the
/// portable runtime (<c>Runtime/Portable</c>), IR compiled here like the program.
/// </para>
/// </summary>
public static partial class X86NativeCompiler {

  /// <summary>
  /// The program's code and data, and its two ways in: <see cref="Start"/>, the executable's entry,
  /// and <see cref="Export"/>, <c>pb_main</c>, which a C program calls.
  /// </summary>
  public sealed record Program(X86Assembler Assembler, X86Label Start, X86Label Export);

  public static Program? TryCompile(IrModule module, X86Machine machine, out string? declined)
    => TryCompile(module, machine, new IrBackendOptions(), out declined);

  public static Program? TryCompile(IrModule module, X86Machine machine, IrBackendOptions options,
      out string? declined) {
    ArgumentNullException.ThrowIfNull(module);
    ArgumentNullException.ThrowIfNull(options);
    if (IrExtendedTypes.Find(module) is { } extended) {
      declined = $"native x86: no lowering for extended IR type {extended}";
      return null;
    }

    return TryCompile(module, machine, options, null, null, out declined);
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
    return TryCompile(compilation.Module, machine, compilation.Options, sites, profilePath, out declined);
  }

  private static Program? TryCompile(IrModule module, X86Machine machine, IrBackendOptions options, IrProfileSites? sites,
      string? profilePath, out string? declined) {
    try {
      var scatter = options.Optimize && options.OptimizeForSpeed && options.RuntimeTarget.HasAvx512;
      var generator = new ModuleGenerator(module, machine, scatter);
      if (sites is not null)
        generator.ConfigureProfile(sites, profilePath!);
      var program = generator.Generate();
      declined = null;
      return program;
    } catch (DeclinedException exception) {
      declined = exception.Message;
      return null;
    }
  }

  private sealed class DeclinedException(string message) : Exception(message);

  private static DeclinedException Decline(string message) => new(message);

  /// <summary>What an IR value is at the machine level.</summary>
  private abstract record Operand;

  /// <summary>An integer constant.</summary>
  private sealed record ConstantOperand(long Value) : Operand;

  /// <summary>A value stored in memory.</summary>
  private sealed record MemoryOperand(X86Mem Place) : Operand;

  /// <summary>A value that IS the address of some memory: a local, a global, a folded offset of one.</summary>
  private sealed record AddressOperand(X86Mem Place) : Operand;
}
