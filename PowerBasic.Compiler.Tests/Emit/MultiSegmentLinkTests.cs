using System.Text;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Emit.Omf;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;

namespace PowerBasic.Compiler.Tests.Emit;

/// <summary>
/// Multi-segment images larger than 64 KiB (#587, docs/LINKER.md "Multi-segment images"): a
/// hand-built large-model OMF object whose far code and far data segments are addressed through
/// their own FIXUPP frames. While everything fits one 64 KiB segment the far segments fold into
/// it (every frame is the load segment); once they do not, each gets its own paragraph behind the
/// 64 KiB main segment and every far reference is measured against its real frame.
/// </summary>
[TestFixture]
public sealed class MultiSegmentLinkTests {

  // --- minimal OMF record builders (checksum byte 0 = "ignore") ---
  private static byte[] Record(byte type, params byte[][] parts) {
    var body = parts.SelectMany(p => p).ToArray();
    var len = body.Length + 1;
    return [type, (byte)len, (byte)(len >> 8), .. body, 0];
  }
  private static byte[] Str(string s) { var b = Encoding.ASCII.GetBytes(s); return [(byte)b.Length, .. b]; }
  private static byte[] U16(int v) => [(byte)v, (byte)(v >> 8)];
  private static byte[] B(params byte[] v) => v;

  private const int Seg = 0, Ext = 2, FrameTarget = 5, FrameGroup = 1;

  /// <summary>One FIXUP subrecord with an explicit frame (F0 SEGDEF / F1 GRPDEF / F5 target) and target (T0 SEGDEF / T2 EXTDEF).</summary>
  private static byte[] Fixup(int loc, int siteOff, int frameMethod, int frameDatum, int targetMethod, int targetDatum, int? disp = null, bool selfRel = false) {
    var locat = 0x80 | (selfRel ? 0 : 0x40) | (loc << 2) | ((siteOff >> 8) & 0x3);
    var fixdat = (frameMethod << 4) | (disp is null ? 0x04 : 0) | targetMethod;
    List<byte> sub = [(byte)locat, (byte)siteOff, (byte)fixdat];
    if (frameMethod is 0 or 1 or 2) sub.Add((byte)frameDatum);
    sub.Add((byte)targetDatum);
    if (disp is { } d) sub.AddRange(U16(d));
    return [.. sub];
  }

  private const int Value1 = 1234, Value2 = 4321;

  // _TEXT (near, seg 1): _farsum: CALL FAR XFAR_TEXT:0 ; RET - the BASIC program calls this near.
  private static readonly byte[] _nearEntry = [0x9A, 0x00, 0x00, 0x00, 0x00, 0xC3];

  // XFAR_TEXT (far code, seg 2): PUSH DS ; PUSH SI ; MOV AX,SEG FARD1 ; MOV DS,AX ;
  // MOV AX,[v1] ; LDS SI,[p] ; ADD AX,[SI] ; POP SI ; POP DS ; RETF   (v1 + *p)
  private static readonly byte[] _farCode =
    [0x1E, 0x56, 0xB8, 0x00, 0x00, 0x8E, 0xD8, 0xA1, 0x00, 0x00, 0xC5, 0x36, 0x00, 0x00, 0x03, 0x04, 0x5E, 0x1F, 0xCB];

  /// <summary>
  /// A large-model object: near entry, far code, and two far-data segments of
  /// <paramref name="farDataLength"/> bytes each. The last 16 bytes of FARD1 hold a far pointer
  /// (Pointer32 into FARD2) and <see cref="Value1"/>; FARD2 ends with <see cref="Value2"/>, so the
  /// far routine returns their sum only if every frame resolved correctly.
  /// </summary>
  private static byte[] BuildLargeModelObject(int farDataLength) {
    var tail = farDataLength - 16;   // p at tail, v1 at tail+14; v2 at the same place in FARD2
    byte[] fard1Tail = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. U16(Value1)];
    byte[] fard2Tail = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. U16(Value2)];
    return [
      .. Record(0x80, Str("BIGFAR")),
      // names: 1 _TEXT 2 CODE 3 XFAR_TEXT 4 FARD1 5 FAR_DATA 6 FARD2
      .. Record(0x96, Str("_TEXT"), Str("CODE"), Str("XFAR_TEXT"), Str("FARD1"), Str("FAR_DATA"), Str("FARD2")),
      .. Record(0x98, B(0x28), U16(_nearEntry.Length), B(1), B(2), B(0)),  // seg 1 _TEXT/CODE
      .. Record(0x98, B(0x28), U16(_farCode.Length), B(3), B(2), B(0)),    // seg 2 XFAR_TEXT/CODE
      .. Record(0x98, B(0x60), U16(farDataLength), B(4), B(5), B(0)),      // seg 3 FARD1/FAR_DATA (para)
      .. Record(0x98, B(0x60), U16(farDataLength), B(6), B(5), B(0)),      // seg 4 FARD2/FAR_DATA (para)
      .. Record(0x90, B(0), B(1), Str("_farsum"), U16(0), B(0)),
      .. Record(0x90, B(0), B(2), Str("_farfunc"), U16(0), B(0)),
      .. Record(0xA0, B(1), U16(0), _nearEntry),
      // CALL FAR: seg:off of XFAR_TEXT:0 measured against the target's own frame
      .. Record(0x9C, Fixup(3, 1, FrameTarget, 0, Seg, 2)),
      .. Record(0xA0, B(2), U16(0), _farCode),
      .. Record(0x9C,
        Fixup(2, 3, Seg, 3, Seg, 3),                       // MOV AX,SEG FARD1 (frame FARD1)
        Fixup(1, 8, Seg, 3, Seg, 3, disp: tail + 14),      // [v1] in FARD1's frame
        Fixup(1, 12, FrameTarget, 0, Seg, 3, disp: tail)), // [p] in FARD1's frame
      .. Record(0xA0, B(3), U16(tail), fard1Tail),
      .. Record(0x9C, Fixup(3, 0, FrameTarget, 0, Seg, 4, disp: tail + 14)), // p = FARD2:v2
      .. Record(0xA0, B(4), U16(tail), fard2Tail),
      .. Record(0x8A, B(0)),
    ];
  }

  private static ushort Word(byte[] b, long at) => (ushort)(b[at] | b[at + 1] << 8);

  [Test]
  public void Read_GivenGroupedFarDataClass_ThenSegmentStaysNear() {
    // DGROUP membership wins over a FAR_DATA class: grouped segments share the group's frame.
    byte[] obj = [
      .. Record(0x80, Str("GRP")),
      .. Record(0x96, Str("FARD"), Str("FAR_DATA"), Str("DGROUP")),
      .. Record(0x98, B(0x60), U16(4), B(1), B(2), B(0)),
      .. Record(0x98, B(0x60), U16(4), B(1), B(2), B(0)),
      .. Record(0x9A, B(3), B(0xFF), B(1)),            // DGROUP = { seg 1 }
      .. Record(0x8A, B(0)),
    ];
    var module = OmfReader.ReadObject(obj);
    Assert.Multiple(() => {
      Assert.That(module.Groups, Has.Count.EqualTo(1));
      Assert.That(module.Groups[0].Name, Is.EqualTo("DGROUP"));
      Assert.That(module.Segments[0].IsFar, Is.False, "a DGROUP member is near");
      Assert.That(module.Segments[1].IsFar, Is.True, "an ungrouped FAR_DATA segment has its own frame");
    });
  }

  [Test]
  public void Read_GivenExplicitFrame_ThenFrameMethodAndDatumKept() {
    var module = OmfReader.ReadObject(BuildLargeModelObject(0x100));
    var segmentWord = module.Fixups.Single(f => f.Location == OmfLocation.Base16);
    var callFar = module.Fixups.First(f => f.Location == OmfLocation.Pointer32);
    Assert.Multiple(() => {
      Assert.That((segmentWord.FrameMethod, segmentWord.FrameDatum), Is.EqualTo((OmfFrame.Segment, 3)));
      Assert.That(callFar.FrameMethod, Is.EqualTo(OmfFrame.Target));
    });
  }

  [Test]
  public void Link_GivenFarSegmentsThatFit_ThenFoldedIntoTheSingleSegment() {
    // given: the far segments total far less than 64 KiB
    var unit = OmfToPbu.Convert(OmfReader.ReadObject(BuildLargeModelObject(0x100)));
    Assert.That(unit.FarSegments.Select(s => s.Name), Is.EqualTo(new[] { "XFAR_TEXT", "FARD1", "FARD2" }));
    var linker = new Linker();
    linker.AddUnit(unit);

    // when
    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [] });

    // then: no far area; every frame is the load segment, so offsets are image offsets
    var farCode = image.Code.Length;                       // XFAR_TEXT folds first behind the (empty) data
    var fard1 = farCode + ((_farCode.Length + 1) & ~1);
    var fard2 = fard1 + 0x100;
    var full = image.ToLoadImage();
    Assert.Multiple(() => {
      Assert.That(image.Far, Is.Empty);
      Assert.That(full.Length, Is.LessThan(0x10000));
      Assert.That(Word(full, 1), Is.EqualTo(farCode), "CALL FAR offset");
      Assert.That(Word(full, 3), Is.Zero, "CALL FAR segment = load segment");
      Assert.That(Word(full, farCode + 8), Is.EqualTo(fard1 + 0xF0 + 14), "[v1]");
      Assert.That(Word(full, fard1 + 0xF0), Is.EqualTo(fard2 + 0xF0 + 14), "far pointer offset");
      Assert.That(image.SegmentRelocationSites, Is.EquivalentTo(new[] { 3, farCode + 3, fard1 + 0xF2 }));
    });
  }

  [Test]
  public void Link_GivenFarSegmentsBeyond64KiB_ThenEachGetsItsOwnParagraphAndFrame() {
    // given: two 60 KiB far data segments - far more than one 64 KiB segment holds
    var unit = OmfToPbu.Convert(OmfReader.ReadObject(BuildLargeModelObject(0xF000)));
    var linker = new Linker();
    linker.AddUnit(unit);

    // when
    var image = linker.Link(new PbuFile { Name = "MAIN", Code = [] });

    // then: XFAR_TEXT at paragraph 1000h, FARD1 at the next paragraph behind it, FARD2 behind FARD1
    const int farCode = 0x1000, fard1 = 0x1002, fard2 = 0x1002 + 0xF00;
    var full = image.ToLoadImage();
    long Linear(int paragraph, int offset) => paragraph * 16L + offset;
    Assert.Multiple(() => {
      Assert.That(image.FarSegments.Select(s => s.Paragraph), Is.EqualTo(new[] { farCode, fard1, fard2 }));
      Assert.That(full.Length, Is.EqualTo(Linear(fard2, 0xF000)));
      Assert.That(Word(full, 1), Is.Zero, "CALL FAR offset within XFAR_TEXT's frame");
      Assert.That(Word(full, 3), Is.EqualTo(farCode), "CALL FAR segment = XFAR_TEXT's paragraph");
      Assert.That(Word(full, Linear(farCode, 3)), Is.EqualTo(fard1), "MOV AX,SEG FARD1");
      Assert.That(Word(full, Linear(farCode, 8)), Is.EqualTo(0xF000 - 2), "[v1] in FARD1's frame");
      Assert.That(Word(full, Linear(farCode, 12)), Is.EqualTo(0xF000 - 16), "[p] in FARD1's frame");
      Assert.That(Word(full, Linear(fard1, 0xF000 - 16)), Is.EqualTo(0xF000 - 2), "p's offset in FARD2's frame");
      Assert.That(Word(full, Linear(fard1, 0xF000 - 14)), Is.EqualTo(fard2), "p's segment = FARD2's paragraph");
      Assert.That(Word(full, Linear(fard1, 0xF000 - 2)), Is.EqualTo(Value1));
      Assert.That(Word(full, Linear(fard2, 0xF000 - 2)), Is.EqualTo(Value2));
      Assert.That(image.SegmentRelocationSites, Is.EquivalentTo(new long[] { 3, Linear(farCode, 3), Linear(fard1, 0xF000 - 14) }));
      Assert.That(image.ResolvedExports["_farfunc"], Is.EqualTo((uint)Linear(farCode, 0)));
    });

    // and: the MZ header records each relocation in its own 64 KiB window
    var writer = new MzExeWriter(full);
    writer.AddRelocations(image.SegmentRelocationSites);
    Assert.That(writer.Relocations, Is.EquivalentTo(new MzRelocation[] {
      new(0, 3), new(0x1000, 3), new(0x1000, (ushort)(Linear(fard1, 0xF000 - 14) - 0x10000)) }));
  }

  [Test]
  public void Link_GivenNearCallIntoFarSegmentBeyond64KiB_ThenRejected() {
    // a near call cannot leave the main segment: _farfunc ends in RETF and lives at paragraph 1000h
    var unit = OmfToPbu.Convert(OmfReader.ReadObject(BuildLargeModelObject(0xF000)));
    var main = new PbuFile { Name = "MAIN", Code = [0xE8, 0x00, 0x00] };
    main.Imports.Add(new PbuImport("_farfunc", 0));
    main.Fixups.Add(new PbuFixup(1, PbuFixupKind.ImportCall, 0));
    var linker = new Linker();
    linker.AddUnit(unit);

    var error = Assert.Throws<LinkException>(() => linker.Link(main));
    Assert.That(error!.Message, Does.Contain("_farfunc").And.Contain("XFAR_TEXT"));
  }

  [Test]
  public void Link_GivenFarOffsetOutsideItsFrame_ThenRejected() {
    // an offset into FARD2 measured against the main segment's frame (F1 = a group) cannot
    // reach once FARD2 lies beyond 64 KiB
    byte[] code = [0xB8, 0x00, 0x00, 0xC3];
    byte[] obj = [
      .. Record(0x80, Str("BADFRM")),
      .. Record(0x96, Str("_TEXT"), Str("CODE"), Str("FARD"), Str("FAR_DATA"), Str("DGROUP")),
      .. Record(0x98, B(0x28), U16(code.Length), B(1), B(2), B(0)),
      .. Record(0x98, B(0x60), U16(0xF000), B(3), B(4), B(0)),
      .. Record(0x98, B(0x60), U16(0xF000), B(3), B(4), B(0)),
      .. Record(0x9A, B(5), B(0xFF), B(1)),
      .. Record(0xA0, B(1), U16(0), code),
      .. Record(0x9C, Fixup(1, 1, FrameGroup, 1, Seg, 3)),
      .. Record(0x8A, B(0)),
    ];
    var linker = new Linker();
    linker.AddUnit(OmfToPbu.Convert(OmfReader.ReadObject(obj)));
    var error = Assert.Throws<LinkException>(() => linker.Link(new PbuFile { Name = "MAIN", Code = [] }));
    Assert.That(error!.Message, Does.Contain("outside the frame"));
  }

  [Test]
  public void EmitExecutable_GivenLargeModelObjectBeyond64KiB_WhenRun_ThenFarCallReadsBothFarSegments() {
    // given: a BASIC program calling the near entry of the 120 KiB large-model object, and
    // churning the string heap first - which the startup must have moved behind the far area
    var unit = OmfToPbu.Convert(OmfReader.ReadObject(BuildLargeModelObject(0xF000)));
    const string source = """
      DECLARE FUNCTION farsum CDECL ALIAS "_farsum" () AS INTEGER
      x$ = ""
      FOR i% = 1 TO 200
        x$ = x$ + "ab"
      NEXT
      PRINT farsum()
      PRINT LEN(x$)
      END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35), Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);

    // when
    var exe = generator.EmitExecutable([unit], []);

    // then: a valid MZ larger than 64 KiB whose relocations reach into the far segments
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    Assert.That(exe.Length, Is.GreaterThan(0x10000 + 2 * 0xF000));
    var relocations = Enumerable.Range(0, Word(exe, 6))
      .Select(i => (Offset: Word(exe, 0x1C + 4 * i), Segment: Word(exe, 0x1E + 4 * i))).ToArray();
    Assert.That(relocations, Does.Contain(((ushort)3, (ushort)0x1000)), "far code's MOV AX,SEG FARD1");
    var headerBytes = Word(exe, 8) * 16;
    Assert.That(Word(exe, headerBytes + 0x10000 + 3), Is.EqualTo(0x1002), "segment word in far code before load");

    Assume.That(DosBoxRunner.Executable, Is.Not.Null, "DOSBox not found - skipped");
    var output = DosBoxRunner.Run(exe).ReplaceLineEndings("\n");
    Assert.That(output, Does.Contain($" {Value1 + Value2} \n 400 "), $"output was [{output}]");
  }
}
