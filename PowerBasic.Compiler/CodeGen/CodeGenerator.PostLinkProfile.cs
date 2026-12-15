using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  /// <summary>
  /// Optional stable block/edge profile consumed by the final linker pass. Profile collection and
  /// persistence are separate concerns; setting this affects only post-link physical code layout.
  /// </summary>
  public PostLinkProfile? PostLinkProfile { get; set; }

  /// <summary>Optional O0268 call counters for optimized linked images; absent pairs use static estimates.</summary>
  public IrProfile? FunctionClusteringProfile { get; set; }
}
