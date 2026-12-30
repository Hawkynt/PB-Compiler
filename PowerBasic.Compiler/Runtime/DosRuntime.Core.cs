using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Runtime;

/// <summary>
/// Emits the DOS runtime kernel into the program image. Register conventions
/// (callee preserves everything it does not return in):
///   PrintStr:     DS:SI = text, CX = length (writes to the current output
///                 handle rt_curout; in capture mode appends to rt_capbuf)
///   PrintInt16:   AX = signed value      (PB style: sign/space prefix, trailing space)
///   PrintInt32:   DX:AX = signed value   (same formatting)
///   PrintSingle:  value on ST(0), popped (7 significant digits)
///   PrintDouble:  value on ST(0), popped (15 significant digits)
///   PrintNewLine: - (resets the print column)
///   PrintZone:    advances to the next 14-column print zone
///   Pow:          ST(1)=base, ST(0)=exponent -> result ST(0)
///   LongMul/Div/Mod: left DX:AX, right CX:BX -> result DX:AX
///   Exit:         AL = exit code
/// String/file/array routine conventions are documented in the partials
/// (DosRuntime.Strings.cs, DosRuntime.Files.cs, DosRuntime.Arrays.cs).
/// Memory model: CS=DS=SS single segment, SP grows down from 0xFFFE; the far
/// string heap lives at CS+0x1000, the far array heap at CS+0x2000 (one full
/// 64 KiB segment each, reserved via MinExtraParagraphs).
/// </summary>
public sealed partial class DosRuntime {

  /// <summary>Paragraphs to reserve beyond the 64 KiB main segment: string heap + array heap.</summary>
  public const int ExtraHeapParagraphs = 0x2000;

  /// <summary>Marks the startup's <c>ADD AX,1000h</c> that puts the string heap behind the 64 KiB main segment.</summary>
  public const string HeapBaseLabel = "rt_heapbase";

  /// <summary>The DGROUP cell holding the heaps' paragraph offset from the main segment, under <see cref="HeapBaseInCell"/>.</summary>
  public const string HeapBaseCellLabel = "rt_heapbase_paras";

  /// <summary>The startup reads the heaps' paragraph offset from <see cref="HeapBaseCellLabel"/>, which its owner defines and fills in.</summary>
  public bool HeapBaseInCell { get; set; }

  /// <summary>
  /// Dialect whose runtime behavior to replicate. Turbo Basic formats every
  /// float with 16 significant digits, zero-padded three-digit exponents
  /// ("1E+016") and switches to exponent notation below 0.1; its VAL wraps
  /// radix values to 16 bits. Label names are dialect-independent.
  /// </summary>
  public Syntax.Dialect Dialect { get; set; } = Syntax.Dialect.Pb35;

  /// <summary>
  /// <c>$COMPAT &lt;dialect&gt;</c> override: the dialect whose numeric PRINT formatting (significant
  /// digits, exponent <c>E</c>/<c>D</c> marker, exponent pad width, fixed/scientific threshold) the
  /// float formatter replicates, independent of <see cref="Dialect"/>. Null = format like
  /// <see cref="Dialect"/>. Set by codegen from <c>$COMPAT</c>, which the back-emitter emits so a
  /// transpiled-to-pb35 program still prints floats the way its source dialect did.
  /// </summary>
  public Syntax.Dialect? CompatDialect { get; set; }

  /// <summary>The dialect that governs runtime quirk emulation (PRINT formatting, the BASCOM ^Z-on-close): the <c>$COMPAT</c> override when set, else the compile dialect.</summary>
  private Syntax.Dialect EffectiveDialect => this.CompatDialect ?? this.Dialect;

  /// <summary>pb36 P3 gate: virtual BSS only applies to directly written images (the $LINK path lays out its own image).</summary>
  public bool EnableBss { get; set; }

  /// <summary>
  /// #955: the string descriptor table lives behind the image instead of in it, sized by
  /// <see cref="PlaceBss"/> from the room the 64 KiB segment leaves. Only a directly written image
  /// knows that room; a $LINK image and a unit keep the fixed in-image table.
  /// </summary>
  public bool EnableStringTableBehindImage { get; set; }

  /// <summary>Whether anything lives behind the image, zeroed by the entry stub (virtual BSS or the descriptor table).</summary>
  public bool HasVirtualTail => this.EnableBss || this.EnableStringTableBehindImage;

  /// <summary>Legacy compatibility gate. New runtime code should query <see cref="Target"/>.</summary>
  public bool Cpu386 { get; set; }

  /// <summary>R1 ($OPTION VIDEO): console PRINT writes glyphs straight into B800 text memory - the classic direct-video speedup. The fast path handles the common straight text run (printables only, no line wrap); control characters, wraps and non-console handles keep the exact DOS path, and the BIOS cursor is resynced so mixed output stays coherent.</summary>
  public bool EnableFastVideo { get; set; }

  /// <summary>C6: on DOS 5+, link UMBs and allocate high-then-low so DOS 48h blocks (HUGE arrays) land in upper memory, freeing conventional; the previous link/strategy are restored at exit. Off by default; the optimizer turns it on for pb36 standalone images.</summary>
  public bool EnableUmb { get; set; }

  /// <summary>
  /// Whether the image is a flat COM, which must size its own memory block. DOS gives a COM every free
  /// paragraph; an EXE gets what its header asks for. Left alone, a COM would leave nothing for SHELL,
  /// CHAIN or anything else that allocates, so the entry stub shrinks the block to what the EXE header
  /// would have reserved (<c>rt_com_paragraphs</c>, bound by <see cref="BindComParagraphs"/> once the
  /// trimmed runtime's heaps are known) - and stops with DOS error 8 when not even that is free.
  /// </summary>
  public bool ResizeComBlock { get; set; }

  /// <summary>
  /// Target-aware forward byte copy of CX bytes (DS:SI -> ES:DI, DF clear). Long runs first consume
  /// the widest legal vector width, then DWORDs on 386+ or words on earlier CPUs when optimizing
  /// (O0015, O0242); every forward block-copy caller shares this path. The remaining
  /// bytes use MOVSB. Borrowed vector state is preserved by <see cref="EmitVectorCopyPrefix"/>.
  /// </summary>
  private void EmitRepMovsbWidened(Assembler asm) {
    if (!this.EnableTargetOptimizations) {
      asm.Rep();
      asm.Movsb();
      return;
    }

    this.EmitVectorCopyPrefix(asm);
    var dword = this.Use32BitFastPath;
    asm.Push(Reg.CX);
    asm.Shr(Reg.CX, dword ? 2 : 1);
    asm.Rep();
    if (dword)
      asm.Movsd();
    else
      asm.Movsw();
    asm.Pop(Reg.CX);
    asm.And(Reg.CX, (Imm)(dword ? 3 : 1));
    asm.Rep();
    asm.Movsb();
  }

  /// <summary>
  /// Target-aware zero fill of CX words at ES:DI. Vectors consume the bulk, 386+ uses STOSD for
  /// pairs, and the odd word remains STOSW. AX/EAX end zeroed just like the legacy implementation.
  /// </summary>
  private void EmitRepStoswZeroWidened(Assembler asm) {
    this.EmitVectorZeroPrefix(asm, unitBytes: 2);
    if (!this.Use32BitFastPath) {
      asm.Xor(Reg.AX, Reg.AX);
      asm.Rep();
      asm.Stosw();
      return;
    }
    var even = asm.DefineLabel();
    asm.Xor(Reg.EAX, Reg.EAX);
    asm.Shr(Reg.CX, 1);
    asm.Rep();
    asm.Stosd();
    asm.Jnc(even);
    asm.Stosw();
    asm.MarkLabel(even);
  }

  public Label PrintStr { get; private set; } = null!;
  public Label PrintInt16 { get; private set; } = null!;
  public Label PrintInt32 { get; private set; } = null!;
  public Label PrintSingle { get; private set; } = null!;
  public Label PrintDouble { get; private set; } = null!;
  public Label PrintNewLine { get; private set; } = null!;
  public Label PrintZone { get; private set; } = null!;
  public Label Pow { get; private set; } = null!;
  public Label Floor { get; private set; } = null!;
  public Label Trunc { get; private set; } = null!;

  /// <summary>CEIL: FRNDINT toward +infinity, the same shape as INT and FIX next to it.</summary>
  public Label Ceil { get; private set; } = null!;

  /// <summary>ROUND: ST0 = value, CX = decimal places -> ST0 rounded, halves away from zero.</summary>
  public Label Round { get; private set; } = null!;
  public Label LongMul { get; private set; } = null!;
  public Label LongDiv { get; private set; } = null!;
  public Label LongMod { get; private set; } = null!;
  public Label LongDivU { get; private set; } = null!;
  public Label LongModU { get; private set; } = null!;
  public Label Exit { get; private set; } = null!;

  private Label _numBuffer = null!;
  private Label _scratch = null!;
  private readonly List<(Label Label, int Bytes)> _bss = [];

  /// <summary>
  /// pb36 P3: emits a zero-initialized blob as virtual BSS - the label points
  /// past the image end (assigned by <see cref="PlaceBss"/>) and the entry
  /// stub zeroes the whole region before any runtime store, so the bytes never
  /// hit the disk image. Other dialects keep the in-image zero bytes.
  /// </summary>
  private Label ZeroBlob(Assembler asm, string name, int bytes) {
    if (this.EnableBss) {
      var label = asm.Lbl(name);
      // A virtual BSS symbol is still an IMAGE ADDRESS: late layout passes and flat COM
      // rebasing must move every reference to it. Only pure scalar pseudo-labels (such as
      // rt_bss_words and frame sizes) are IsConstant.
      this._bss.Add((label, bytes));
      return label;
    }
    var bound = asm.MarkLabel(name);
    asm.Db(new byte[bytes]);
    return bound;
  }

  /// <summary>Binds the paragraph count the COM entry stub resizes its block to; see <see cref="ResizeComBlock"/>.</summary>
  public static void BindComParagraphs(Assembler asm, int paragraphs) {
    ArgumentNullException.ThrowIfNull(asm);
    var label = asm.Lbl("rt_com_paragraphs");
    label.IsConstant = true;                      // a count: never relocates
    label.Position = paragraphs;
  }

  /// <summary>
  /// Lays the recorded BSS blobs, then the string descriptor table, out behind the image and patches the
  /// entry stub's zero range; call once after all emission. <paramref name="stackReserve"/> is the stack
  /// the program asks for ($STACK) or its largest routed frame: the table takes half of what the segment
  /// leaves beyond it, never fewer than 512 descriptors (the room the in-image table took) and never more
  /// than 8192.
  /// </summary>
  public void PlaceBss(Assembler asm, int stackReserve = 0) {
    ArgumentNullException.ThrowIfNull(asm);
    if (!this.HasVirtualTail)
      return;
    var start = (asm.Position + 1) & ~1;
    var cursor = start;
    foreach (var (label, bytes) in this._bss) {
      label.Position = cursor;
      cursor += (bytes + 1) & ~1;
    }
    if (this._stringTableBehindImage) {
      cursor = (cursor + 3) & ~3;
      var room = 0xFFFE - 256 - Math.Max(stackReserve, 0) - cursor;
      var bytes = Math.Clamp(room / 2 & ~3, _STRING_HANDLES * 4, MaxStringHandles * 4);
      asm.Lbl("rt_strtab").Position = cursor;     // address: relocates with the image
      var limit = asm.Lbl(StringTableLimitLabel);
      limit.IsConstant = true;                    // a byte count: never relocates
      limit.Position = bytes;
      cursor += bytes;
    }
    var offLabel = asm.Lbl("rt_bss_off");
    offLabel.Position = start;                    // address: relocates with the image
    var wordsLabel = asm.Lbl("rt_bss_words");
    wordsLabel.IsConstant = true;                 // count: never relocates
    wordsLabel.Position = (cursor - start) / 2;
    var endLabel = asm.Lbl("rt_bss_end");
    endLabel.Position = cursor;                   // address: relocates with the image
  }

  /// <summary>Emits the entry stub: segment setup, heap segment registers, FPU init, jump to user main.</summary>
  public void EmitEntry(Assembler asm, Label userMain) {
    asm.Push(Reg.DS);
    asm.Mov(Reg.AX, Reg.CS);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Mov(Reg.ES, Reg.AX);
    if (this.ResizeComBlock) {
      // a COM's CS is its PSP, which is its memory block: AH=4Ah resizes ES to BX paragraphs
      var sized = asm.DefineLabel();
      asm.Mov(Reg.BX, Imm.OffsetOf(asm.Lbl("rt_com_paragraphs")));
      asm.Mov(Reg.AH, 0x4A);
      asm.Int(0x21);
      asm.Jnc(sized);
      asm.Mov(Reg.AX, 0x4C08);                    // DOS error 8: insufficient memory
      asm.Int(0x21);
      asm.MarkLabel(sized);
    }
    // BSS initialization can itself borrow SIMD registers, so enable their architectural state first.
    this.EmitTargetCpuStateInit(asm);
    if (this.HasVirtualTail) {
      asm.Mov(Reg.DI, Imm.OffsetOf(asm.Lbl("rt_bss_off")));
      asm.Mov(Reg.CX, Imm.OffsetOf(asm.Lbl("rt_bss_words")));
      this.EmitRepStoswZeroWidened(asm);
    }
    if (this.EnableUmb) {
      var noUmb = asm.DefineLabel();
      asm.Mov(Reg.AH, 0x30);
      asm.Int(0x21);
      asm.Cmp(Reg.AL, (Imm)5);
      asm.Jb(noUmb);
      asm.Mov(Reg.AX, 0x5802);
      asm.Int(0x21);
      asm.Jc(noUmb);
      asm.Xor(Reg.AH, Reg.AH);
      asm.Mov(Mem.Word(asm.Lbl("rt_umb_oldlink")), Reg.AX);
      asm.Mov(Reg.AX, 0x5800);
      asm.Int(0x21);
      asm.Jc(noUmb);
      asm.Mov(Mem.Word(asm.Lbl("rt_umb_oldstrat")), Reg.AX);
      asm.Mov(Reg.AX, 0x5803);
      asm.Mov(Reg.BX, 1);
      asm.Int(0x21);
      asm.Mov(Reg.AX, 0x5801);
      asm.Mov(Reg.BX, 0x0080);
      asm.Int(0x21);
      asm.Mov(Mem.Word(asm.Lbl("rt_umb_active")), 1);
      asm.MarkLabel(noUmb);
    }
    asm.Pop(Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_pspseg")), Reg.AX);
    asm.Mov(Reg.AX, Reg.CS);
    asm.Mov(Mem.Word(asm.Lbl("rt_defseg")), Reg.AX);
    // the heaps sit behind the main segment and any far segments of a multi-segment link,
    // whose linker raises this immediate by their paragraphs (CodeGenerator.PlaceHeapsBehindFarSegments)
    asm.MarkLabel(HeapBaseLabel);
    // a program with $SEGMENTs keeps the paragraph in a cell its image layout fills in (#891): the
    // optimizer may rewrite this instruction, the cell it reads stays where it is
    if (this.HeapBaseInCell)
      asm.Add(Reg.AX, Mem.Word(asm.Lbl(HeapBaseCellLabel)));
    else
      asm.Add(Reg.AX, 0x1000);
    asm.Mov(Mem.Word(asm.Lbl("rt_strseg")), Reg.AX);
    asm.Add(Reg.AX, 0x1000);
    asm.Mov(Mem.Word(asm.Lbl("rt_arrseg")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_curout")), 1);
    this.EmitInternalsInit(asm);
    asm.Finit();
    asm.Jmp(userMain);
  }

  internal (string Name, Action<Assembler> Emit)[] ProcedureSections() => [
    ("exit", this.EmitExit),
    ("errors", this.EmitErrors),
    ("print_str", this.EmitPrintStr),
    ("console_pages", this.EmitPagedConsole),
    ("print_nl", this.EmitPrintNewLine),
    ("print_zone", this.EmitPrintZone),
    ("print_i16", this.EmitPrintInt16),
    ("print_i32", this.EmitPrintInt32),
    ("print_flt", this.EmitPrintFloat),
    ("pow", this.EmitPow),
    ("rounding", this.EmitRounding),
    ("round_away", this.EmitRoundAway),
    ("mbf", this.EmitMbf),
    ("mbf_narrow", this.EmitMbfSingleNarrow),
    ("ports", this.EmitPortOut),
    ("wide_shift", this.EmitWideShift),
    ("long_helpers", this.EmitLongHelpers),
    ("memory", this.EmitMemoryProcedures),
    ("memory_units", this.EmitCountedMemoryProcedures),
    ("packed16", this.EmitPacked16),
    .. this.PackedSelectSections(),
    ("pack_unsigned", asm => this.EmitSaturatingPack(asm, "rt_packed16_pack_unsigned", signed: false)),
    ("pack_signed", asm => this.EmitSaturatingPack(asm, "rt_packed16_pack_signed", signed: true)),
    ("addsat_unsigned", asm => this.EmitSaturatingPack(asm, "rt_packed8_addsat_unsigned", false, 1, 0xDC)),
    ("subsat_unsigned", asm => this.EmitSaturatingPack(asm, "rt_packed8_subsat_unsigned", false, 1, 0xD8, true)),
    ("addsat_signed", asm => this.EmitSaturatingPack(asm, "rt_packed8_addsat_signed", true, 1, 0xEC)),
    ("subsat_signed", asm => this.EmitSaturatingPack(asm, "rt_packed8_subsat_signed", true, 1, 0xE8, true)),
    ("interleaved8", this.EmitInterleaved8),
    ("packed8", this.EmitPacked8),
    ("packed8_widened", this.EmitPacked8Widened),
    ("packed16_compare", this.EmitPacked16Compare),
    ("packed16_minmax", this.EmitPacked16MinMax),
    ("packed16_abs", this.EmitPackedAbs16),
    ("packed16_count", this.EmitPacked16Count),
    ("packed16_predicates", this.EmitPacked16Predicates),
    ("packed16_zero_select", this.EmitPacked16ZeroSelect),
    ("packed16_unsigned_minmax", this.EmitPacked16UnsignedMinMax),
    ("packed16_blend", this.EmitPacked16Blend),
    ("packed16_overlap", this.EmitPacked16Overlap),
    ("packed_minmax", this.EmitPackedMinMax),
    ("packed16_xmm", asm => this.EmitPacked16AtWidth(asm, "_xmm", 16)),
    ("packed16_ymm", asm => this.EmitPacked16AtWidth(asm, "_ymm", 32)),
    ("packed16_w16", this.EmitPacked16Width16),
    ("packed16_w32", this.EmitPacked16Width32),
    ("packed16_madd", this.EmitPackedMultiplyAdd),
    ("instr_const", this.EmitConstantInstr),
    ("strings", this.EmitStringProcedures),
    ("strreuse", this.EmitStringReuseProcedures),
    ("strings_resident", this.EmitStringResidentProcedures),
    ("video_resident", this.EmitPackedVideoResidentProcedures),
    ("strviews", this.EmitStringViewProcedures),
    ("binary_strings", this.EmitBinaryStringProcedures),
    ("mke", this.EmitMke),
    ("strings2", this.EmitString2Procedures),
    ("trig", this.EmitTrig),
    ("strcmpeq", this.EmitStrCmpEq),
    ("valmem", this.EmitValMem),
    ("strcmpwide", this.EmitStrCmpWide),
    ("charat", this.EmitCharAt),
    ("lastchar", this.EmitLastChar),
    ("scanchar", this.EmitScanChar),
    ("arraynum", this.EmitArrayNum),
    ("files", this.EmitFileProcedures),
    ("bsave", this.EmitBsaveProcedures),
    ("arrays", this.EmitArrayProcedures),
    ("array_alloc_nz", this.EmitArrayAllocNoZero),
    ("array_realloc", this.EmitArrayRealloc),
    ("array_ptr", this.EmitArrayPointerHelpers),
    ("lowlevel", this.EmitLowLevelProcedures),
    ("unwind", this.EmitUnwindProcedures),
    ("misc", this.EmitMiscProcedures),
    ("cls", this.EmitCls),
    ("pixels", this.EmitPixelProcedures),
    ("viewport", this.EmitViewport),
    ("pcopy", this.EmitPCopy),
    ("screen_pages", this.EmitGraphicsPages),
    ("graphics_clear", EmitGraphicsClear),
    ("screen_mode", this.EmitScreenMode),
    ("color", this.EmitColorFields),
    ("misc2", this.EmitMiscProcedures2),
    ("graphics_window", this.EmitGraphicsWindow),
    ("graphics", this.EmitGraphicsProcedures),
    ("paint", this.EmitPaint),
    ("paint_pattern", this.EmitPatternPaint),
    ("getput", this.EmitGetPutProcedures),
    ("extras", this.EmitExtraProcedures),
    ("using_dyn", this.EmitUsingDyn),
    ("capture", this.EmitCaptureProcedures),
    ("quad", this.EmitQuadProcedures),
    ("qword", this.EmitQwordProcedures),
    ("print_u64", this.EmitQwordPrint),
    ("fre", this.EmitFreProcedures),
    ("arrblock", this.EmitArrayBlockProcedures),
    ("arrblock_nz", this.EmitUninitializedArrayBlockProcedure),
    ("dosblock", this.EmitDosBlockProcedures),
    ("ems", this.EmitEmsProcedures),
    ("pagedcopy", this.EmitPagedCopyProcedures),
    ("fields", this.EmitFieldProcedures),
    ("chain", this.EmitChainProcedures),
  ];

  /// <summary>
  /// Sections the untrimmed layout leaves out of its whole-runtime block and emits after the user
  /// code only when something calls them, by the entry labels a caller can name. They were added
  /// after that layout was settled; emitting them unconditionally would move every byte behind
  /// them in every unoptimized program for routines almost none of them use.
  /// </summary>
  internal static readonly IReadOnlyDictionary<string, string[]> OnDemandSections =
    new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) {
      ["qword"] = ["rt_qmul", "rt_qudiv", "rt_qumod"],
      ["print_u64"] = ["rt_print_u64", "rt_str_u64"],
      ["fre"] = ["rt_fre"],
      ["mke"] = ["rt_mke"],
      ["unwind"] = ["rt_unwind_to", "rt_unwind_push", "rt_unwind_pop"],
      ["arrblock"] = ["rt_blk_alloc", "rt_blk_free", "rt_blk_resize"],
      ["arrblock_nz"] = ["rt_blk_alloc_nz"],
      ["dosblock"] = ["rt_dosblk_alloc", "rt_dosblk_free", "rt_dosblk_resize",
        "rt_blk_alloc", "rt_blk_alloc_nz", "rt_blk_free", "rt_blk_resize"],   // the arrays' entries call these
    };

  public void EmitProcedures(Assembler asm, Func<string, bool>? filter = null, Action<string, int, int>? onSection = null,
      bool isolateShutdown = false)
    => this.EmitProcedureSections(asm, this.ProcedureSections().Where(section => filter == null || filter(section.Name)),
      onSection, isolateShutdown);

  /// <summary>Emits pre-bound runtime sections in the layout chosen after trimming.</summary>
  internal void EmitOrderedProcedures(Assembler asm, IReadOnlyList<string> order, bool isolateShutdown = false) {
    var sections = this.ProcedureSections().ToDictionary(section => section.Name, StringComparer.OrdinalIgnoreCase);
    this.EmitProcedureSections(asm, order.Select(name => sections[name]), null, isolateShutdown);
  }

  private void EmitProcedureSections(Assembler asm, IEnumerable<(string Name, Action<Assembler> Emit)> sections,
      Action<string, int, int>? onSection, bool isolateShutdown) {
    this._numBuffer = asm.Lbl("rt_numbuf");
    this._scratch = asm.Lbl("rt_scratch");
    this._asmStrTab = asm.Lbl("rt_strtab");
    if (isolateShutdown) {
      // The exit label can be referenced by earlier sections, before its body is emitted.
      this.Exit = asm.Lbl("rt_exit");
      sections = [.. sections.Where(section => section.Name != "exit"), .. sections.Where(section => section.Name == "exit")];
    }
    foreach (var (name, emit) in sections) {
      var start = asm.Position;
      emit(asm);
      onSection?.Invoke(name, start, asm.Position);
    }
  }

  /// <summary>Property name -> runtime label name, learned once from a throwaway emission (cannot drift).</summary>
  private static readonly Lazy<IReadOnlyDictionary<string, string>> _labelNames = new(() => {
    var probe = new Assembler();
    var reference = new DosRuntime();
    reference.EmitEntry(probe, probe.DefineLabel());
    reference.EmitProcedures(probe);
    reference.EmitConstants(probe);
    reference.EmitData(probe);

    var names = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var property in typeof(DosRuntime).GetProperties().Where(p => p.PropertyType == typeof(Label))) {
      var bound = (Label?)property.GetValue(reference)
        ?? throw new InvalidOperationException($"runtime label {property.Name} was never assigned");
      names[property.Name] = bound.Name ?? throw new InvalidOperationException($"runtime label {property.Name} is unnamed");
    }
    return names;
  });

  public void BindDeferred(Assembler asm) {
    ArgumentNullException.ThrowIfNull(asm);
    foreach (var property in typeof(DosRuntime).GetProperties().Where(p => p.PropertyType == typeof(Label)))
      property.SetValue(this, asm.Lbl(_labelNames.Value[property.Name]));
  }

  public void BindExternal(Assembler asm) {
    ArgumentNullException.ThrowIfNull(asm);
    var probe = new Assembler();
    var reference = new DosRuntime();
    reference.EmitEntry(probe, probe.DefineLabel());
    reference.EmitProcedures(probe);
    reference.EmitConstants(probe);
    reference.EmitData(probe);

    foreach (var property in typeof(DosRuntime).GetProperties().Where(p => p.PropertyType == typeof(Label))) {
      var bound = (Label?)property.GetValue(reference)
        ?? throw new InvalidOperationException($"runtime label {property.Name} was never assigned");
      property.SetValue(this, asm.External(bound.Name ?? throw new InvalidOperationException($"runtime label {property.Name} is unnamed")));
    }
  }

  internal (string Name, Action<Assembler> Emit)[] DataSections() => [
    ("core_data", this.EmitCoreData),
    ("str_cells", this.EmitStringCells),
    ("str_tab", this.EmitStringTable),
    ("file_data", this.EmitFileData),
    ("arr_data", this.EmitArrayData),
    ("lowlevel_data", this.EmitLowLevelData),
    ("misc_data", this.EmitMiscData),
    ("internals_data", this.EmitInternalsData),
    ("quad_data", this.EmitQuadData),
    ("ems_data", this.EmitEmsData),
    ("field_data", this.EmitFieldData),
    ("chain_data", this.EmitChainData),
  ];

  public void EmitData(Assembler asm, Func<string, bool>? filter = null, Action<string, int, int>? onSection = null) {
    foreach (var (name, emit) in this.DataSections()) {
      if (filter != null && !filter(name))
        continue;
      var start = asm.Position;
      emit(asm);
      onSection?.Invoke(name, start, asm.Position);
    }
  }

  private void EmitCoreData(Assembler asm) {
    asm.Align(2);
    this._numBuffer = this.ZeroBlob(asm, "rt_numbuf", 36);
    this._scratch = this.ZeroBlob(asm, "rt_scratch", 16);
  }

  internal byte[]? ProfileSnapshot { get; set; }
  internal string? ProfileOutput { get; set; }
  internal bool SampleProfile { get; set; }

  private void EmitProfileFlush(Assembler asm) {
    if (this.SampleProfile) {
      asm.Call(asm.Lbl("rt_profile_sample_flush"));
      return;
    }
    if (this.ProfileSnapshot is { } snapshot && this.ProfileOutput is not null)
      EmitProfileFile(asm, snapshot.Length);
  }

  internal static void EmitProfileFile(Assembler asm, int length) {
    var done = asm.DefineLabel();
    asm.Push(Reg.AX); // preserve BASIC's process exit code
    asm.Push(Reg.DS);
    asm.Push(Reg.CS);
    asm.Pop(Reg.DS);
    asm.Mov(Reg.DX, Imm.OffsetOf(asm.Lbl("rt_profile_path")));
    asm.Xor(Reg.CX, Reg.CX);
    asm.Mov(Reg.AH, 0x3C);
    asm.Int(0x21);
    asm.Jc(done);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Mov(Reg.DX, Imm.OffsetOf(asm.Lbl("rt_profile_data")));
    asm.Mov(Reg.CX, length);
    asm.Mov(Reg.AH, 0x40);
    asm.Int(0x21);
    asm.Mov(Reg.AH, 0x3E);
    asm.Int(0x21);
    asm.MarkLabel(done);
    asm.Pop(Reg.DS);
    asm.Pop(Reg.AX);
  }

  private void EmitExit(Assembler asm) {
    this.Exit = asm.MarkLabel("rt_exit");
    this.EmitProfileFlush(asm);
    this.EmitRestoreUmbAllocationState(asm);
    asm.Mov(Reg.AH, 0x4C);
    asm.Int(0x21);
  }

  private void EmitErrors(Assembler asm) {
    void Emit(string label, string message) {
      asm.MarkLabel(label);
      asm.Mov(Reg.DX, Imm.OffsetOf(asm.Lbl(label + "_msg")));
      asm.Mov(Reg.CX, message.Length + 2);
      asm.Mov(Reg.BX, 1);
      asm.Mov(Reg.AH, 0x40);
      asm.Int(0x21);
      asm.Mov(Reg.AL, (Imm)3);
      asm.Jmp(this.Exit);
    }

    Emit("rt_err_oss", "OUT OF STRING SPACE");
    // An allocation the far array heap cannot satisfy is run-time error 7, and one past a segment is 9,
    // as in PBC 3.50 (#980): trappable under ON ERROR, the fatal message without a handler.
    asm.MarkLabel("rt_err_arr_big");
    asm.Mov(Reg.AX, 9);
    asm.Jmp(asm.Lbl("rt_err_arr_ax"));
    asm.MarkLabel("rt_err_arr");
    asm.Mov(Reg.AX, 7);
    asm.MarkLabel("rt_err_arr_ax");
    var fatal = asm.DefineLabel();
    asm.Cmp(Mem.Word(asm.Lbl("rt_onerr")), (Imm)0);
    asm.Je(fatal);
    asm.Jmp(asm.Lbl("rt_raise"));
    asm.MarkLabel(fatal);
    Emit("rt_err_arr_fatal", "OUT OF ARRAY SPACE");
    asm.MarkLabel("rt_err_io");
    asm.Mov(Reg.AX, 57);
    asm.Jmp(asm.Lbl("rt_raise"));
    // a file number that is out of range or names no open file: 52, bad file name or number
    asm.MarkLabel("rt_err_badfile");
    asm.Mov(Reg.AX, 52);
    asm.Jmp(asm.Lbl("rt_raise"));
    // a DOS function's error code in AX, as the BASIC error genuine PBC 3.50 raises for it: file not
    // found 53, path not found 76, too many files 67, access denied 75, bad handle 52; anything else
    // is the device I/O error, 57
    asm.MarkLabel("rt_err_dos");
    foreach (var (dos, basic) in (ReadOnlySpan<(int, int)>)[(2, 53), (3, 76), (4, 67), (5, 75), (6, 52), (16, 75), (18, 53)]) {
      var other = asm.DefineLabel();
      asm.Cmp(Reg.AX, dos);
      asm.Jne(other);
      asm.Mov(Reg.AX, basic);
      asm.Jmp(asm.Lbl("rt_raise"));
      asm.MarkLabel(other);
    }
    asm.Mov(Reg.AX, 57);
    asm.Jmp(asm.Lbl("rt_raise"));
  }

  private void EmitErrorMessages(Assembler asm) {
    void Emit(string label, string message) {
      asm.MarkLabel(label + "_msg");
      asm.Db(message);
      asm.Db(0x0D, 0x0A);
    }

    Emit("rt_err_oss", "OUT OF STRING SPACE");
    Emit("rt_err_arr_fatal", "OUT OF ARRAY SPACE");
    Emit("rt_err_run", "RUNTIME ERROR");
  }
}
