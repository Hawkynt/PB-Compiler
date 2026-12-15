using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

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
