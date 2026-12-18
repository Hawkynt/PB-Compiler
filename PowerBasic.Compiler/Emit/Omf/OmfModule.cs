namespace PowerBasic.Compiler.Emit.Omf;

/// <summary>A segment defined by an OMF module (SEGDEF).</summary>
public sealed class OmfSegment {
  public required string Name { get; init; }
  public required string ClassName { get; init; }
  /// <summary>Enumerated bytes written into the segment (LEDATA/LIDATA), zero-extended to <see cref="Length"/>.</summary>
  public byte[] Data { get; set; } = [];
  public int Length { get; set; }
  /// <summary>True for a code-class segment (CODE / ends in CODE / _TEXT), else treated as data.</summary>
  public bool IsCode =>
    this.ClassName.Contains("CODE", StringComparison.OrdinalIgnoreCase)
    || this.Name.EndsWith("_TEXT", StringComparison.OrdinalIgnoreCase)
    || this.Name.Equals("CODE", StringComparison.OrdinalIgnoreCase);
  /// <summary>True for an uninitialised segment (BSS / STACK) - contributes size, no bytes.</summary>
  public bool IsBss =>
    this.ClassName.Contains("BSS", StringComparison.OrdinalIgnoreCase)
    || this.ClassName.Contains("STACK", StringComparison.OrdinalIgnoreCase);
  /// <summary>Index (1-based) of the GRPDEF group this segment belongs to, or 0 when ungrouped.</summary>
  public int Group { get; set; }
  /// <summary>
  /// True for a segment that a compact/medium/large-model compiler addresses through its OWN
  /// frame: an ungrouped far-data segment (class <c>FAR_DATA</c>/<c>FAR_BSS</c>, the names MS C,
  /// Borland and Watcom give <c>far</c> globals) or a medium/large-model code segment
  /// (<c>MODULE_TEXT</c>, as opposed to the small-model <c>_TEXT</c>). Such a segment may get its
  /// own paragraph when the image outgrows 64 KiB (docs/LINKER.md "Multi-segment images").
  /// </summary>
  public bool IsFar =>
    this.Group == 0
    && (this.ClassName.EndsWith("FAR_DATA", StringComparison.OrdinalIgnoreCase)
      || this.ClassName.EndsWith("FAR_BSS", StringComparison.OrdinalIgnoreCase)
      || (this.IsCode && this.Name.Length > "_TEXT".Length && this.Name.EndsWith("_TEXT", StringComparison.OrdinalIgnoreCase)));
}

/// <summary>A segment group (GRPDEF), e.g. DGROUP: its members share one frame.</summary>
public sealed record OmfGroup(string Name, IReadOnlyList<int> SegmentIndices);

/// <summary>A public symbol the module exports (PUBDEF): segment-relative offset.</summary>
public sealed record OmfPublic(string Name, int SegmentIndex, int Offset);

/// <summary>How a fixup's target is named.</summary>
public enum OmfTargetKind { Segment, External }

/// <summary>
/// FIXUPP location type (the LOC field). <see cref="Offset16"/> is a near 16-bit offset;
/// <see cref="Base16"/> is a segment word and <see cref="Pointer32"/> a far seg:off. The
/// converter measures each against its FIXUPP frame - the load segment inside the single
/// combined segment, or a far segment's own paragraph (see <see cref="OmfToPbu"/>).
/// </summary>
public enum OmfLocation { LoByte = 0, Offset16 = 1, Base16 = 2, Pointer32 = 3, HiByte = 4, LoaderOffset16 = 5, Other = 0xFF }

/// <summary>
/// A relocation (FIXUPP): patch the location at <see cref="DataOffset"/> inside segment
/// <see cref="SegmentIndex"/>. <see cref="Location"/> says what kind of location it is.
/// <see cref="SelfRelative"/> = the location is a self-relative displacement (near
/// call/jmp); otherwise an absolute offset. <see cref="Displacement"/> is the target's
/// additive offset from the FIXUPP record (e.g. <c>&amp;arr[3]</c>) when not carried in the
/// located bytes.
/// <see cref="FrameMethod"/>/<see cref="FrameDatum"/> carry the FIXUPP frame (F0 SEGDEF, F1 GRPDEF,
/// F2 EXTDEF, F4 the location's segment, F5 the target's frame, F6 none) - the segment a far
/// reference's offset is measured against and whose paragraph a segment word receives.
/// </summary>
public sealed record OmfFixup(int SegmentIndex, int DataOffset, bool SelfRelative, OmfTargetKind TargetKind, int TargetIndex, OmfLocation Location = OmfLocation.Offset16, int Displacement = 0, int FrameMethod = OmfFrame.Target, int FrameDatum = 0);

/// <summary>FIXUPP frame methods (the F field).</summary>
public static class OmfFrame {
  public const int Segment = 0, Group = 1, External = 2, Location = 4, Target = 5, None = 6;
}

/// <summary>A parsed OMF object module (one .OBJ, or one member of a .LIB).</summary>
public sealed class OmfModule {
  public string Name { get; set; } = "";
  /// <summary>Segments in definition order; OMF segment indices are 1-based into this list.</summary>
  public List<OmfSegment> Segments { get; } = [];
  public List<OmfPublic> Publics { get; } = [];
  /// <summary>EXTDEF names; OMF external indices are 1-based into this list.</summary>
  public List<string> Externals { get; } = [];
  public List<OmfFixup> Fixups { get; } = [];
  /// <summary>GRPDEF groups; OMF group indices are 1-based into this list.</summary>
  public List<OmfGroup> Groups { get; } = [];
}
