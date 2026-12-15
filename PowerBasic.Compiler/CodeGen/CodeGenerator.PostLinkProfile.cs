using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  /// <summary>
  /// Optional stable block/edge profile consumed by the final linker pass. Profile collection and
  /// persistence are separate concerns; setting this affects only post-link physical code layout.
  /// </summary>
  public PostLinkProfile? PostLinkProfile { get; set; }

  /// <summary>Staleness report from the most recent profile-aware link.</summary>
  public ProfileMatchReport? PostLinkProfileMatchReport { get; private set; }
}
