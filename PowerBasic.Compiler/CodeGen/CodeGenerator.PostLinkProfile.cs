using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  /// <summary>
  /// Optional stable block/edge profile consumed by the final linker pass. Profile collection and
  /// persistence are separate concerns; setting this affects only physical code layout, including
  /// the entry-block weights used by O0397 when emitting a standalone image.
  /// </summary>
  public PostLinkProfile? PostLinkProfile { get; set; }
}
