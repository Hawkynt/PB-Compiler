using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  /// <summary>
  /// Optional IR profile for the optimizing pipeline's native block layout. Stable identities are
  /// matched against the surviving CFG; unset or unusable profiles leave selection order unchanged.
  /// Set this before compilation starts.
  /// </summary>
  public IrProfile? LayoutProfile { get; set; }

  /// <summary>
  /// Optional stable block/edge profile consumed by the final linker pass. Profile collection and
  /// persistence are separate concerns; setting this affects only physical code layout, including
  /// the entry-block weights used by O0397 when emitting a standalone image.
  /// </summary>
  public PostLinkProfile? PostLinkProfile { get; set; }

  /// <summary>Emit an exact linked baseline suitable for recording DOS near-code samples.</summary>
  public bool CapturePostLinkSamples { get; set; }

  /// <summary>Optional capture from that exact baseline, attributed before any layout changes.</summary>
  public DosSampleCapture? PostLinkSamples { get; set; }

  /// <summary>Fingerprint of the baseline emitted for sample collection.</summary>
  public string? PostLinkSampleFingerprint { get; private set; }

  private bool UsesDosSampleLink => this.CapturePostLinkSamples || this.PostLinkSamples is not null;
  /// <summary>Optional O0268 call counters for optimized linked images; absent pairs use static estimates.</summary>
  public IrProfile? FunctionClusteringProfile { get; set; }

  /// <summary>Optional O0268 edge observations matching the final IR's stable identities for O0368.</summary>
  public Ir.Profiling.IrProfile? CaseArmProfile { get; set; }

  /// <summary>Optional paged-host geometry for O0374 when linking with a profile.</summary>
  public PostLinkPageModel? PostLinkPageModel { get; set; }

  /// <summary>Optional workload collection for linked native images; takes precedence over PostLinkProfile.</summary>
  public ScenarioLayoutProfile? LayoutScenarios { get; set; }

  public uint ScenarioPageSize { get; set; } = 4096;

  /// <summary>Results of the last successful scenario-weighted link, or null when not performed.</summary>
  public ScenarioLayoutReport? LastScenarioLayout { get; private set; }

  /// <summary>Staleness report from the most recent profile-aware link.</summary>
  public ProfileMatchReport? PostLinkProfileMatchReport { get; private set; }
}
