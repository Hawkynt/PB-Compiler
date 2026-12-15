using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  /// <summary>
  /// Optional stable block/edge profile consumed by the final linker pass. Profile collection and
  /// persistence are separate concerns; setting this affects only post-link physical code layout.
  /// </summary>
  public PostLinkProfile? PostLinkProfile { get; set; }

  /// <summary>Optional workload collection for linked native images; takes precedence over PostLinkProfile.</summary>
  public ScenarioLayoutProfile? LayoutScenarios { get; set; }

  public uint ScenarioPageSize { get; set; } = 4096;

  /// <summary>Results of the last successful scenario-weighted link, or null when not performed.</summary>
  public ScenarioLayoutReport? LastScenarioLayout { get; private set; }
}
