namespace PowerBasic.Compiler.Emit.Omf;

/// <summary>
/// Lowers a parsed <see cref="OmfModule"/> to a synthetic <see cref="PbuFile"/> so the
/// existing <see cref="Linker"/> lays it out and resolves it like any other unit
/// (docs/LINKER.md). Code-class segments are concatenated into the unit's code, data/
/// const into its data, BSS into its bss; PUBDEFs become exports, EXTDEFs imports, and
/// FIXUPPs are translated to the unit fixup kinds - external references become
/// import calls/offsets, intra-module segment references are pre-relocated by the
/// target segment's base so the linker's per-unit base add composes correctly.
/// Far (segment / seg:off) and data-segment fixups are lowered too. While the program lives in
/// one combined segment loaded at a single paragraph, a far reference's segment is just that
/// load segment (an MZ relocation). Segments a compact/medium/large-model compiler addresses
/// through their own frame (<see cref="OmfSegment.IsFar"/>) are kept apart as
/// <see cref="PbuFile.FarSegments"/>, and every fixup that touches one honours its FIXUPP frame
/// (<see cref="PbuFixupKind.FarOffset"/>/<see cref="PbuFixupKind.FarSegment"/>), so the linker can
/// give each its own paragraph once the image outgrows 64 KiB (docs/LINKER.md).
/// </summary>
public static class OmfToPbu {

  public static PbuFile Convert(OmfModule m) {
    // 1. lay this module's own segments into combined code / data. The C runtime needs its
    //    DGROUP (group of _DATA/CONST/BSS) laid out and addressable off DS - which, in this
    //    single-segment model (CS=DS=SS=load segment), means every data/const/BSS segment is
    //    relocated into the one combined segment behind the code, exactly like our own data.
    //    BSS (uninitialised _BSS/STACK) is folded in as trailing ZERO bytes right after the
    //    initialised data rather than tracked as a separate size: that gives BSS a fixed
    //    intra-unit offset so a FIXUPP that targets a BSS cell (a CRT global such as printf's
    //    scratch) resolves through the ordinary DataOffset path, and the zero fill satisfies
    //    C's zero-initialised-BSS contract without the C startup having to clear it. (A real
    //    crt0 zeroes _BSS at entry; we never run crt0, so we materialise the zeros at link
    //    time - see docs/LINKER.md "C runtime".)
    //    A far segment (own frame) is laid nowhere here: it becomes one of the unit's FarSegments.
    var codeBase = new int[m.Segments.Count + 1];
    var dataBase = new int[m.Segments.Count + 1];
    var inCode = new bool[m.Segments.Count + 1];
    var farIndex = new int[m.Segments.Count + 1];
    Array.Fill(farIndex, -1);
    var farSegments = new List<PbuFarSegment>();
    var codeLen = 0; var dataLen = 0;
    for (var i = 0; i < m.Segments.Count; i++) {
      var s = m.Segments[i];
      if (!s.IsFar) continue;
      if (s.Length > 0x10000)
        throw new OmfException($"far segment {s.Name} is {s.Length} bytes - a segment holds at most 64 KiB");
      var bytes = new byte[s.Length];
      if (!s.IsBss) Array.Copy(s.Data, 0, bytes, 0, Math.Min(s.Data.Length, s.Length));
      farIndex[i + 1] = farSegments.Count;
      farSegments.Add(new PbuFarSegment(s.Name, bytes));
    }
    for (var i = 0; i < m.Segments.Count; i++) {
      var s = m.Segments[i];
      if (s.IsCode && !s.IsFar) { codeBase[i + 1] = codeLen; inCode[i + 1] = true; codeLen += s.Length; }
    }
    // initialised data first, then BSS (so a data fixup site never lands inside zero fill)
    for (var i = 0; i < m.Segments.Count; i++) {
      var s = m.Segments[i];
      if (s.IsCode || s.IsBss || s.IsFar) continue;
      dataBase[i + 1] = dataLen; dataLen += s.Length;
    }
    for (var i = 0; i < m.Segments.Count; i++) {
      var s = m.Segments[i];
      if (!s.IsBss || s.IsFar) continue;
      dataBase[i + 1] = dataLen; dataLen += s.Length;
    }

    var code = new byte[codeLen];
    var data = new byte[dataLen];
    for (var i = 0; i < m.Segments.Count; i++) {
      var s = m.Segments[i];
      if (s.IsFar) continue;
      if (s.IsCode) Array.Copy(s.Data, 0, code, codeBase[i + 1], Math.Min(s.Data.Length, s.Length));
      else if (!s.IsBss) Array.Copy(s.Data, 0, data, dataBase[i + 1], Math.Min(s.Data.Length, s.Length));
      // BSS contributes only its (already-zero) reservation in `data`
    }

    var pbu = new PbuFile { Name = m.Name.Length > 0 ? m.Name : "omf", Code = code, Data = data, BssSize = 0, Foreign = true };
    pbu.FarSegments.AddRange(farSegments);

    // 2. exports (publics) and imports (externals)
    foreach (var p in m.Publics) {
      if (p.SegmentIndex >= 1 && p.SegmentIndex <= m.Segments.Count && farIndex[p.SegmentIndex] >= 0) {
        pbu.Exports.Add(new PbuExport(p.Name, PbuExportKind.Function, 0, (uint)p.Offset) { FarSegment = farIndex[p.SegmentIndex] });
        continue;
      }
      var off = p.SegmentIndex >= 1 && inCode[p.SegmentIndex] ? codeBase[p.SegmentIndex] + p.Offset : p.Offset;
      pbu.Exports.Add(new PbuExport(p.Name, PbuExportKind.Function, 0, (uint)off));
    }
    // Only externals a FIXUPP actually targets impose a link dependency. Compilers
    // (notably Watcom) emit phantom EXTDEFs - memory-model markers such as
    // _small_code_ / _small_data_ that no fixup references - purely as a hint to
    // their own librarian about which runtime to pull. Importing those would
    // manufacture a dependency nothing can satisfy, so skip the unreferenced ones.
    var referenced = new HashSet<int>();
    foreach (var f in m.Fixups)
      if (f.TargetKind == OmfTargetKind.External && f.TargetIndex >= 1 && f.TargetIndex <= m.Externals.Count)
        referenced.Add(f.TargetIndex);
    var importIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    for (var e = 0; e < m.Externals.Count; e++) {
      if (!referenced.Contains(e + 1))
        continue; // unreferenced external - no relocation depends on it
      importIndex[m.Externals[e]] = pbu.Imports.Count;
      pbu.Imports.Add(new PbuImport(m.Externals[e], 0));
    }

    // 3. fixups. The near program is hosted in ONE combined segment loaded at a single
    //    paragraph (code, then data, then BSS - at most 64 KiB, the linker enforces it).
    //    Within one segment every FAR reference's segment value is simply that load
    //    segment, so a Base16 (segment word) location becomes an MZ relocation (the site
    //    holds 0; the DOS loader adds the load segment) and a Pointer32 (seg:off) splits
    //    into an offset half plus that segment relocation. An offset half - like a near
    //    Offset16 - is the target's offset inside the combined segment. A fixup site that
    //    sits in a data segment is patched in the data image (PbuFixup.InData). This hosts
    //    compact/large-model objects (far data and far pointers) inside the 64 KiB segment.
    //    A fixup that touches a far segment - its site, target or frame - or that asks for an
    //    external's frame is lowered with that frame instead (EmitFar).
    foreach (var f in m.Fixups) {
      if (f.SegmentIndex < 1 || f.SegmentIndex > m.Segments.Count)
        continue; // dangling site segment: nothing to patch
      if (m.Segments[f.SegmentIndex - 1].IsBss)
        continue; // a fixup into BSS has no bytes to patch
      if (NeedsFrame(f)) {
        EmitFar(f);
        continue;
      }
      var inData = !inCode[f.SegmentIndex];
      var blob = inData ? data : code;
      var unitOffset = (uint)((inData ? dataBase[f.SegmentIndex] : codeBase[f.SegmentIndex]) + f.DataOffset);
      var site = (int)unitOffset;
      switch (f.Location) {
        case OmfLocation.Offset16 or OmfLocation.LoaderOffset16:
          EmitOffset(f, blob, site, unitOffset, inData);
          break;
        case OmfLocation.Base16:
          EmitSegment(blob, site, unitOffset, inData);
          break;
        case OmfLocation.Pointer32: // seg:off - offset half at the site, segment half above it
          EmitOffset(f, blob, site, unitOffset, inData);
          EmitSegment(blob, site + 2, unitOffset + 2, inData);
          break;
        default:
          throw new OmfException($"module '{pbu.Name}' has an unsupported FIXUPP location ({f.Location})");
      }
    }
    return pbu;

    // -- the section (PbuSection.Code/Data or a far segment index) a segment was laid into --
    int SectionOf(int segment) => farIndex[segment] >= 0 ? farIndex[segment] : inCode[segment] ? PbuSection.Code : PbuSection.Data;
    int BaseOf(int segment) => farIndex[segment] >= 0 ? 0 : inCode[segment] ? codeBase[segment] : dataBase[segment];
    bool ValidSegment(int segment) => segment >= 1 && segment <= m.Segments.Count;

    // -- the frame a fixup is measured against: a far segment, the main segment (PbuSection.Code),
    //    or - for an external target - whatever frame the provider's symbol ends up in --
    int FrameOf(OmfFixup f) {
      switch (f.FrameMethod) {
        case OmfFrame.Segment when ValidSegment(f.FrameDatum):
          return farIndex[f.FrameDatum] >= 0 ? farIndex[f.FrameDatum] : PbuSection.Code;
        case OmfFrame.Location:
          return farIndex[f.SegmentIndex] >= 0 ? farIndex[f.SegmentIndex] : PbuSection.Code;
        case OmfFrame.Target or OmfFrame.External:
          if (f.TargetKind == OmfTargetKind.External)
            return PbuSection.OfTarget;
          return ValidSegment(f.TargetIndex) && farIndex[f.TargetIndex] >= 0 ? farIndex[f.TargetIndex] : PbuSection.Code;
        default: // F1 group (groups never hold a far segment), F3 absolute, F6 none
          return PbuSection.Code;
      }
    }

    bool NeedsFrame(OmfFixup f) {
      if (farIndex[f.SegmentIndex] >= 0 || FrameOf(f) >= 0)
        return true;
      if (f.TargetKind == OmfTargetKind.Segment)
        return ValidSegment(f.TargetIndex) && farIndex[f.TargetIndex] >= 0;
      // an external's segment word, or an absolute offset measured against the external's own
      // frame, depends on where its provider lands - near, or in a far segment of its own
      return f.Location is OmfLocation.Base16 or OmfLocation.Pointer32
        || (!f.SelfRelative && FrameOf(f) == PbuSection.OfTarget);
    }

    // -- lower a fixup through its frame (PbuFixupKind.FarOffset / FarSegment) --
    void EmitFar(OmfFixup f) {
      var site = SectionOf(f.SegmentIndex);
      var blob = site switch { PbuSection.Code => code, PbuSection.Data => data, _ => farSegments[site].Bytes };
      var offset = BaseOf(f.SegmentIndex) + f.DataOffset;
      var external = f.TargetKind == OmfTargetKind.External;
      int target, import = 0;
      if (external) {
        var name = f.TargetIndex >= 1 && f.TargetIndex <= m.Externals.Count ? m.Externals[f.TargetIndex - 1] : null;
        if (name == null || !importIndex.TryGetValue(name, out import)) return;
        target = PbuSection.OfTarget;
      } else {
        if (!ValidSegment(f.TargetIndex)) return;
        target = SectionOf(f.TargetIndex);
      }
      var frame = FrameOf(f);
      if (f.FrameMethod == OmfFrame.External && (!external || f.FrameDatum != f.TargetIndex))
        throw new OmfException($"module '{pbu.Name}' has a FIXUPP whose frame names a different external than its target");

      void Offset(int at) {
        if (f.SelfRelative && !external && f.TargetIndex == f.SegmentIndex) return; // same segment: already correct
        if (f.SelfRelative && external) { blob[at] = 0; blob[at + 1] = 0; } // like a near import call: no addend
        AddAtSite(blob, at, (external ? 0 : BaseOf(f.TargetIndex)) + f.Displacement);
        pbu.Fixups.Add(new PbuFixup((uint)at, PbuFixupKind.FarOffset, (ushort)import, site == PbuSection.Data) {
          Far = new PbuFarRef(site, target, external, frame, f.SelfRelative),
        });
      }
      void Segment(int at) {
        if (at + 1 < blob.Length) { blob[at] = 0; blob[at + 1] = 0; }
        pbu.Fixups.Add(new PbuFixup((uint)at, PbuFixupKind.FarSegment, (ushort)import, site == PbuSection.Data) {
          Far = new PbuFarRef(site, target, external, frame),
        });
      }

      if (offset < 0 || offset + 1 >= blob.Length) return;
      switch (f.Location) {
        case OmfLocation.Offset16 or OmfLocation.LoaderOffset16: Offset(offset); break;
        case OmfLocation.Base16: Segment(offset); break;
        case OmfLocation.Pointer32:
          Offset(offset);
          if (offset + 3 < blob.Length) Segment(offset + 2);
          break;
        default:
          throw new OmfException($"module '{pbu.Name}' has an unsupported FIXUPP location ({f.Location})");
      }
    }

    // -- lower one 16-bit offset location (near offset, or the offset half of a far ptr) --
    void EmitOffset(OmfFixup f, byte[] blob, int site, uint unitOffset, bool inData) {
      if (f.TargetKind == OmfTargetKind.External) {
        var name = f.TargetIndex >= 1 && f.TargetIndex <= m.Externals.Count ? m.Externals[f.TargetIndex - 1] : null;
        if (name == null || !importIndex.TryGetValue(name, out var imp)) return;
        // a near call carries no addend (the linker computes the displacement); an absolute
        // import offset keeps its located addend, plus any FIXUPP target displacement.
        if (!f.SelfRelative && f.Displacement != 0) AddAtSite(blob, site, f.Displacement);
        pbu.Fixups.Add(new PbuFixup(unitOffset, f.SelfRelative ? PbuFixupKind.ImportCall : PbuFixupKind.ImportOffset, (ushort)imp, inData));
      } else { // segment target inside this module (may be any code/data/BSS segment)
        var tgt = f.TargetIndex;
        if (tgt < 1 || tgt > m.Segments.Count) return;
        // a BSS target now has a fixed intra-unit offset (its zero-fill was laid behind the
        // initialised data above), so it relocates through the ordinary DataOffset path.
        if (f.SelfRelative && tgt == f.SegmentIndex && !inData) return; // same-segment self-relative: already correct
        // pre-add the target segment's intra-unit base (and any displacement) so the
        // linker's per-unit base add finishes it
        AddAtSite(blob, site, (inCode[tgt] ? codeBase[tgt] : dataBase[tgt]) + f.Displacement);
        pbu.Fixups.Add(new PbuFixup(unitOffset, inCode[tgt] ? PbuFixupKind.NearCode : PbuFixupKind.DataOffset, 0, inData));
      }
    }

    // -- lower a 16-bit segment word: one load segment, so zero it and let the loader add it --
    void EmitSegment(byte[] blob, int site, uint unitOffset, bool inData) {
      if (site >= 0 && site + 1 < blob.Length) { blob[site] = 0; blob[site + 1] = 0; }
      pbu.Fixups.Add(new PbuFixup(unitOffset, PbuFixupKind.Segment, 0, inData));
    }
  }

  private static void AddAtSite(byte[] image, int site, int addend) {
    if (site < 0 || site + 1 >= image.Length) return;
    var v = (ushort)((image[site] | (image[site + 1] << 8)) + addend);
    image[site] = (byte)v;
    image[site + 1] = (byte)(v >> 8);
  }
}
