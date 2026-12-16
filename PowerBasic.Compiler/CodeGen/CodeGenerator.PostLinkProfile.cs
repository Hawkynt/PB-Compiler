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
  /// persistence are separate concerns; setting this affects only post-link physical code layout.
  /// </summary>
  public PostLinkProfile? PostLinkProfile { get; set; }

  /// <summary>Emit an exact linked baseline suitable for recording DOS near-code samples.</summary>
  public bool CapturePostLinkSamples { get; set; }

  /// <summary>Optional capture from that exact baseline, attributed before any layout changes.</summary>
  public DosSampleCapture? PostLinkSamples { get; set; }

  /// <summary>Fingerprint of the baseline emitted for sample collection.</summary>
  public string? PostLinkSampleFingerprint { get; private set; }

  private bool UsesDosSampleLink => this.CapturePostLinkSamples || this.PostLinkSamples is not null;
}
