using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Runtime;

/// <summary>
/// Dynamic string runtime. Representation: a string value is a 2-byte handle,
/// an index into the descriptor table <c>rt_strtab</c> in DS (entries of
/// [offset word][length word]; 512 in a linked image, sized behind a self-contained one, #955); the character data lives in the far string
/// heap segment (CS+0x1000). Handle 0 is the empty string; a descriptor with
/// length 0 is free. Heap blocks carry a 4-byte header [handle][capacity] while descriptors keep the logical length, so the
/// compacting collector (bump allocator + compaction on exhaustion) can walk
/// and relocate live blocks. O0252: the reserved 64 KiB segment and the
/// allocator's FFF0h ceiling leave readable slack after rt_strtop, not after
/// every block. A scan may use that slack only after proving its logical end
/// equals rt_strtop; the extra lane must never participate in its result.
///
/// Ownership: every string value in generated code is an owned temporary;
/// routines marked "consumes" free their handle inputs. Register conventions
/// (registers not listed as outputs are preserved; LTrim/RTrim additionally
/// clobber CX/DX, StrI16 clobbers DX, Val clobbers AX):
///   StrAlloc:    CX=length -> AX=handle (data uninitialized; 0 for CX=0)
///   StrFree:     AX=handle (0 ok)
///   StrDup:      AX=handle -> AX=copy
///   StrMem:      DX=segment, SI=offset, CX=length -> AX (source must not be
///                inside the string heap - allocation may compact)
///   StrCat:      AX=left, DX=right -> AX (consumes both)
///   StrCmp:      AX=left, DX=right -> AX=-1/0/1 bytewise (consumes both)
///   StrMid:      AX=handle, CX=start(1-based), DX=length -> AX (consumes; clamps)
///   StrLeft/StrRight: AX=handle, CX=count -> AX (consumes)
///   Instr:       AX=haystack, DX=needle, CX=start -> AX=position/0 (consumes both)
///   StrUpr/StrLwr: AX=handle -> AX (transforms in place)
///   LTrim/RTrim: AX=handle -> AX (consumes)
///   StrFill:     CX=count, DL=char -> AX
///   Chr:         DL=char -> AX
///   Repeat:      AX=handle, CX=count -> AX (consumes)
///   Asc:         AX=handle -> AX=first byte or 0 (consumes)
///   Len:         AX=handle -> AX=length (consumes)
///   Val:         AX=handle -> ST0 (consumes; integer and simple x.y forms)
///   ValMem:      DX=segment, SI=offset, CX=length -> ST0 (Val of those bytes; no allocation)
///   Radix:       DX:AX=value, CL=bits/digit (1/3/4), CH=min digits -> AX
///   StrI16:      AX=value -> AX=STR$ text (clobbers DX)
///   StrI32:      DX:AX=value -> AX=STR$ text
///   StrF64:      ST0=value (popped) -> AX=STR$ text
///   StrPrint:    AX=handle - writes to current output (consumes)
///   StrAssign:   BX=ptr to handle cell in DS, AX=new handle (frees old)
///   StrAssignEs: BX=ptr to handle cell in ES, AX=new handle (frees old)
///   StoreFixed:  AX=handle, DX:DI=dest, CX=field length (copy + blank pad; consumes)
///   MidSet:      AX=target handle, CX=start, BX=length limit, DX=value handle
///                (in-place replace; consumes the value handle only)
/// </summary>
public sealed partial class DosRuntime {

  /// <summary>Descriptors of the fixed in-image table, and the fewest a table behind the image gets.</summary>
  private const int _STRING_HANDLES = 512;

  /// <summary>#955: the most descriptors a table behind the image gets (handle * 4 stays well inside a word).</summary>
  internal const int MaxStringHandles = 8192;

  /// <summary>The constant label holding the descriptor table's size in bytes: the scan limit of every free-descriptor search.</summary>
  internal const string StringTableLimitLabel = "rt_strtab_limit";

  private bool _stringTableBehindImage;

  private static Imm StringTableLimit(Assembler asm) => Imm.OffsetOf(asm.Lbl(StringTableLimitLabel));

  /// <summary>O24 multi-concat: maximum leaf operands the single-allocation concat builder accepts.</summary>
  internal const int _STRCATN_MAX = 64;

  public Label StrAlloc { get; private set; } = null!;
  public Label StrFree { get; private set; } = null!;
  public Label StrDup { get; private set; } = null!;
  public Label StrMem { get; private set; } = null!;
  public Label StrCat { get; private set; } = null!;
  public Label StrCatLit { get; private set; } = null!;
  public Label StrCatVar { get; private set; } = null!;
  public Label StrCatN { get; private set; } = null!;
  public Label StrCmp { get; private set; } = null!;
  public Label StrCmpEq { get; private set; } = null!;
  public Label CharAt { get; private set; } = null!;
  public Label LastChar { get; private set; } = null!;
  public Label ScanChar { get; private set; } = null!;
  public Label StrMid { get; private set; } = null!;
  public Label StrLeft { get; private set; } = null!;
  public Label StrRight { get; private set; } = null!;
  public Label Instr { get; private set; } = null!;
  public Label StrUpr { get; private set; } = null!;
  public Label StrLwr { get; private set; } = null!;
  public Label LTrim { get; private set; } = null!;
  public Label RTrim { get; private set; } = null!;
  public Label StrFill { get; private set; } = null!;
  public Label Chr { get; private set; } = null!;
  public Label Repeat { get; private set; } = null!;
  public Label Asc { get; private set; } = null!;
  public Label Len { get; private set; } = null!;
  public Label Val { get; private set; } = null!;

  /// <summary>Whether the <c>valmem</c> section holds <c>rt_val_mem</c> (O0286); set only when a READ was rewritten to it.</summary>
  public bool EmitInPlaceValue { get; set; }
  public Label Radix { get; private set; } = null!;
  public Label StrI16 { get; private set; } = null!;
  public Label StrI32 { get; private set; } = null!;
  public Label StrF64 { get; private set; } = null!;
  public Label StrF32 { get; private set; } = null!;
  public Label StrPrint { get; private set; } = null!;
  public Label StrAssign { get; private set; } = null!;
  public Label StrAssignEs { get; private set; } = null!;
  public Label StoreFixed { get; private set; } = null!;
  public Label MidSet { get; private set; } = null!;

  private Mem Descriptor(Reg index, int delta = 0) => Mem.Word(index, this._asmStrTab, delta);
  private Label _asmStrTab = null!;

  private void EmitStringProcedures(Assembler asm) {
    this._asmStrTab = asm.Lbl("rt_strtab");
    this.EmitStrAlloc(asm);
    this.EmitStrFree(asm);
    this.EmitStrCompact(asm);
    this.EmitStrCopyInto(asm);
    this.EmitStrMem(asm);
    this.EmitStrDup(asm);
    this.EmitStrCat(asm);
    this.EmitStrCatLit(asm);
    this.EmitStrCatVar(asm);
    this.EmitStrCatN(asm);
    this.EmitStrAppendRoom(asm);
    this.EmitStrReserve(asm);
    this.EmitStrCmp(asm);
    this.EmitStrMid(asm);
    this.EmitStrLeftRight(asm);
    this.EmitInstr(asm);
    this.EmitStrCase(asm);
    this.EmitTrims(asm);
    this.EmitStrFill(asm);
    this.EmitRepeat(asm);
    this.EmitAscLen(asm);
    this.EmitVal(asm);
    this.EmitRadix(asm);
    this.EmitStrFromNumber(asm);
    this.EmitStrPrint(asm);
    this.EmitStrAssign(asm);
    this.EmitStoreFixed(asm);
    this.EmitMidSet(asm);
  }

  // Private entries share the caller's ES residency. Keep them in their own trimmer section
  // so an image that never forms a run pays no code-size cost.
  private void EmitStringResidentProcedures(Assembler asm) {
    if (!this.EnableTargetOptimizations)
      return;
    this.EmitStrAlloc(asm, resident: true);
    this.EmitStrFree(asm, resident: true);
    this.EmitStrMem(asm, resident: true);
    this.EmitStrDup(asm, resident: true);
    this.EmitStrCat(asm, resident: true);
    this.EmitStrCatLit(asm, resident: true);
    this.EmitStrCatVar(asm, resident: true);
    this.EmitStrCatN(asm, resident: true);
  }

  /// <summary>Console/string bookkeeping cells - small, needed by the entry stub and PrintStr.</summary>
  private void EmitStringCells(Assembler asm) {
    asm.Align(2);
    asm.MarkLabel("rt_strseg");
    asm.Dw(0);
    asm.MarkLabel("rt_strtop");
    asm.Dw(0);
    asm.MarkLabel("rt_curout");
    asm.Dw(0);
    asm.MarkLabel("rt_col");           // the SCREEN print column (POS(0), LOCATE, screen PRINT)
    asm.Dw(0);
    asm.MarkLabel("rt_colptr");        // offset of the ACTIVE print column; defaults to the screen column
    asm.Dw(asm.Lbl("rt_col"));
    asm.MarkLabel("rt_filecol");       // per-file print columns (PB file numbers 1..15; [0] unused)
    for (var i = 0; i < 16; ++i)
      asm.Dw(0);
    asm.MarkLabel("rt_lcol");          // the PRINTER print column (LPOS, LPRINT), counted apart from
    asm.Dw(0);                         // the screen's so a comma zone on one does not move the other
    asm.MarkLabel("rt_caplen");
    asm.Dw(0);
    asm.MarkLabel("rt_capmode");
    asm.Db(0, 0);
    asm.MarkLabel("rt_st0");
    asm.Dw(0);
    asm.MarkLabel("rt_st1");
    asm.Dw(0);
    asm.MarkLabel("rt_st2");
    asm.Dw(0);
    asm.MarkLabel("rt_st3");
    asm.Dw(0);
    asm.MarkLabel("rt_st4");           // O24 multi-concat: result handle across the copy/free passes
    asm.Dw(0);
    this.ZeroBlob(asm, "rt_capbuf", 64);
    // O24 multi-concat operand list: up to _STRCATN_MAX staged leaf handles (words)
    this.ZeroBlob(asm, "rt_catlist", _STRCATN_MAX * 2);
  }

  /// <summary>The string descriptor table - needed only by the string kernel itself. Behind the image
  /// <see cref="PlaceBss"/> places and sizes it; in the image it is the fixed 2 KiB of 512 entries.</summary>
  private void EmitStringTable(Assembler asm) {
    if (this.EnableStringTableBehindImage) {
      this._stringTableBehindImage = true;
      asm.Lbl("rt_strtab");
      return;
    }
    asm.Align(2);
    this.ZeroBlob(asm, "rt_strtab", _STRING_HANDLES * 4);
    var limit = asm.Lbl(StringTableLimitLabel);
    limit.IsConstant = true;
    limit.Position = _STRING_HANDLES * 4;
  }

  private void EmitStrAlloc(Assembler asm, bool resident = false) {
    if (resident)
      asm.MarkLabel("rt_stralloc_resident");
    else
      this.StrAlloc = asm.MarkLabel("rt_stralloc");
    var empty = asm.DefineLabel();
    var scan = asm.DefineLabel();
    var found = asm.DefineLabel();
    var full = asm.DefineLabel();
    var fits = asm.DefineLabel();
    var oom = asm.DefineLabel();

    asm.Test(Reg.CX, Reg.CX);   // (Jcxz reaches only +-128 - the body outgrew it)
    asm.Jz(empty);
    // $STRING n caps individual string length (default 32750) -> Error 14
    var lengthOk = asm.DefineLabel();
    asm.Cmp(Reg.CX, Mem.Word(asm.Lbl("rt_strmaxlen")));
    asm.Jbe(lengthOk);
    asm.Mov(Reg.AX, 15);        // "String too long" (oracle-verified)
    asm.Call(asm.Lbl("rt_raise"));
    asm.MarkLabel(lengthOk);
    asm.Push(Reg.BX);
    asm.Push(Reg.DX);
    asm.Push(Reg.DI);
    if (!resident)
      asm.Push(Reg.ES);
    if (!resident)
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));

    asm.Mov(Reg.BX, 4);
    asm.MarkLabel(scan);
    asm.Cmp(this.Descriptor(Reg.BX, 2), (Imm)0);
    asm.Je(found);
    asm.Add(Reg.BX, 4);
    asm.Cmp(Reg.BX, StringTableLimit(asm));
    asm.Jb(scan);
    asm.Jmp(asm.Lbl("rt_err_oss"));

    asm.MarkLabel(found);
    asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_strtop")));
    asm.Mov(Reg.DX, Reg.DI);
    asm.Add(Reg.DX, Reg.CX);
    asm.Jc(full);
    asm.Add(Reg.DX, 4);
    asm.Jc(full);
    asm.Cmp(Reg.DX, 0xFFF0);
    asm.Jbe(fits);

    asm.MarkLabel(full);
    asm.Call(asm.Lbl("rt_strcompact"));
    if (resident)
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));  // compaction is a residency barrier
    asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_strtop")));
    asm.Mov(Reg.DX, Reg.DI);
    asm.Add(Reg.DX, Reg.CX);
    asm.Jc(oom);
    asm.Add(Reg.DX, 4);
    asm.Jc(oom);
    asm.Cmp(Reg.DX, 0xFFF0);
    asm.Ja(oom);

    asm.MarkLabel(fits);
    asm.Mov(Reg.AX, Reg.BX);
    asm.Shr(Reg.AX, 2);
    asm.Mov(Mem.Word(Reg.DI).Es(), Reg.AX);
    asm.Mov(Mem.Word(Reg.DI, 2).Es(), Reg.CX);
    asm.Add(Reg.DI, 4);
    asm.Mov(this.Descriptor(Reg.BX), Reg.DI);
    asm.Mov(this.Descriptor(Reg.BX, 2), Reg.CX);
    asm.Mov(Mem.Word(asm.Lbl("rt_strtop")), Reg.DX);
    if (!resident)
      asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.BX);
    asm.Ret();

    asm.MarkLabel(empty);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Ret();

    asm.MarkLabel(oom);
    asm.Jmp(asm.Lbl("rt_err_oss"));
  }

  private void EmitStrFree(Assembler asm, bool resident = false) {
    if (resident)
      asm.MarkLabel("rt_strfree_resident");
    else
      this.StrFree = asm.MarkLabel("rt_strfree");
    var done = asm.DefineLabel();
    var restore = asm.DefineLabel();
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(done);
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.DI);
    if (!resident)
      asm.Push(Reg.ES);
    if (!resident)
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Cmp(this.Descriptor(Reg.BX, 2), (Imm)0);
    asm.Je(restore);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Mov(Mem.Word(Reg.DI, -4).Es(), (Imm)0);
    asm.Mov(this.Descriptor(Reg.BX, 2), (Imm)0);
    asm.MarkLabel(restore);
    if (!resident)
      asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.MarkLabel(done);
    asm.Ret();
  }

  /// <summary>Compacts the string heap: walks blocks, slides live ones down, fixes descriptors.</summary>
  private void EmitStrCompact(Assembler asm) {
    asm.MarkLabel("rt_strcompact");
    var loop = asm.DefineLabel();
    var same = asm.DefineLabel();
    var dead = asm.DefineLabel();
    var done = asm.DefineLabel();

    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Xor(Reg.SI, Reg.SI);
    asm.Xor(Reg.DI, Reg.DI);

    asm.MarkLabel(loop);
    asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_strtop")));
    asm.Jae(done);
    asm.Mov(Reg.AX, Mem.Word(Reg.SI).Es());
    asm.Mov(Reg.CX, Mem.Word(Reg.SI, 2).Es());
    asm.Add(Reg.CX, 4);
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(dead);
    // Remember the physical block end, but move only logical bytes and reclaim spare capacity.
    asm.Mov(Reg.DX, Reg.SI);
    asm.Add(Reg.DX, Reg.CX);
    asm.Push(Reg.DX);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Mov(Mem.Word(Reg.SI, 2).Es(), Reg.CX);
    asm.Add(Reg.CX, 4);
    asm.Mov(Reg.DX, Reg.DI);
    asm.Add(Reg.DX, 4);
    asm.Mov(this.Descriptor(Reg.BX), Reg.DX);
    asm.Cmp(Reg.SI, Reg.DI);
    asm.Je(same);
    asm.Push(Reg.DS);
    asm.Mov(Reg.AX, Reg.ES);
    asm.Mov(Reg.DS, Reg.AX);
    this.EmitRepMovsbWidened(asm);
    asm.Pop(Reg.DS);
    asm.Pop(Reg.SI);
    asm.Jmp(loop);
    asm.MarkLabel(same);
    asm.Add(Reg.DI, Reg.CX);
    asm.Pop(Reg.SI);
    asm.Jmp(loop);
    asm.MarkLabel(dead);
    asm.Add(Reg.SI, Reg.CX);
    asm.Jmp(loop);

    asm.MarkLabel(done);
    asm.Mov(Mem.Word(asm.Lbl("rt_strtop")), Reg.DI);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();
  }

  /// <summary>BX=source handle, DI=heap write offset (ES=string segment): copies the data, advances DI. Clobbers BX.</summary>
  private void EmitStrCopyInto(Assembler asm) {
    asm.MarkLabel("rt_strcopyinto");
    var done = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Push(Reg.CX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DS);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
    asm.Jcxz(done);
    asm.Mov(Reg.AX, Reg.ES);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Rep();
    asm.Movsb();
    asm.MarkLabel(done);
    asm.Pop(Reg.DS);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.AX);
    asm.Ret();
  }

  private void EmitStrMem(Assembler asm, bool resident = false) {
    if (resident)
      asm.MarkLabel("rt_strmem_resident");
    else
      this.StrMem = asm.MarkLabel("rt_strmem");
    var done = asm.DefineLabel();
    asm.Call(resident ? asm.Lbl("rt_stralloc_resident") : this.StrAlloc);
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(done);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.DS);
    if (!resident)
      asm.Push(Reg.ES);
    if (!resident)
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Mov(Reg.DS, Reg.DX);
    asm.Rep();
    asm.Movsb();
    if (!resident)
      asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private void EmitStrDup(Assembler asm, bool resident = false) {
    if (resident)
      asm.MarkLabel("rt_strdup_resident");
    else
      this.StrDup = asm.MarkLabel("rt_strdup");
    var ret = asm.DefineLabel();
    var nocopy = asm.DefineLabel();
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(ret);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.DS);
    if (!resident)
      asm.Push(Reg.ES);
    if (!resident)
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Mov(Reg.DX, Reg.BX);                 // source descriptor offset survives the alloc
    asm.Call(resident ? asm.Lbl("rt_stralloc_resident") : this.StrAlloc);
    asm.Mov(Reg.BX, Reg.DX);
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX)); // re-fetched - alloc may have compacted
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Jcxz(nocopy);
    asm.Push(Reg.DS);
    asm.Mov(Reg.BX, Reg.ES);
    asm.Mov(Reg.DS, Reg.BX);
    asm.Rep();
    asm.Movsb();
    asm.Pop(Reg.DS);
    asm.MarkLabel(nocopy);
    if (!resident)
      asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.MarkLabel(ret);
    asm.Ret();
  }

  private void EmitStrCat(Assembler asm, bool resident = false) {
    if (resident)
      asm.MarkLabel("rt_strcat_resident");
    else
      this.StrCat = asm.MarkLabel("rt_strcat");
    var leftSet = asm.DefineLabel();
    var go = asm.DefineLabel();
    var oom = asm.DefineLabel();
    asm.Test(Reg.AX, Reg.AX);
    asm.Jnz(leftSet);
    asm.Mov(Reg.AX, Reg.DX);
    asm.Ret();
    asm.MarkLabel(leftSet);
    asm.Test(Reg.DX, Reg.DX);
    asm.Jnz(go);
    asm.Ret();

    asm.MarkLabel(go);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.DI);
    if (!resident)
      asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_st1")), Reg.DX);
    if (!resident)
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Mov(Reg.BX, Reg.DX);
    asm.Shl(Reg.BX, 2);
    asm.Add(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Jc(oom);
    asm.Call(resident ? asm.Lbl("rt_stralloc_resident") : this.StrAlloc);
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), Reg.AX);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(asm.Lbl("rt_strcopyinto"));
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_st1")));
    asm.Call(asm.Lbl("rt_strcopyinto"));
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(resident ? asm.Lbl("rt_strfree_resident") : this.StrFree);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st1")));
    asm.Call(resident ? asm.Lbl("rt_strfree_resident") : this.StrFree);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st2")));
    if (!resident)
      asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
    asm.MarkLabel(oom);
    asm.Jmp(asm.Lbl("rt_err_oss"));
  }

  /// <summary>
  /// O9 in-place self-append of a string LITERAL. AX = target handle, DS:SI = literal bytes,
  /// CX = literal length -> AX = result handle. When the target has spare capacity or is topmost and
  /// there is room (and the $STRING length cap is not exceeded) the literal bytes are appended
  /// straight after the target's data: the block grows in place keeping the SAME handle, so an
  /// O(n) `s$ = s$ + "..."` build loop stays O(n) instead of recopying the whole string each
  /// append. Otherwise it falls back to the exact StrMem+StrCat path. DS is the program data
  /// segment throughout (the literal and the runtime cells live there); the heap is rt_strseg.
  /// </summary>
  private void EmitStrCatLit(Assembler asm, bool resident = false) {
    if (resident)
      asm.MarkLabel("rt_strcatlit_resident");
    else
      this.StrCatLit = asm.MarkLabel("rt_strcatlit");
    var haveLit = asm.DefineLabel();
    var fromEmpty = asm.DefineLabel();
    var fallback = asm.DefineLabel();

    asm.Test(Reg.CX, Reg.CX);
    asm.Jnz(haveLit);
    asm.Ret();                                        // empty literal: target unchanged
    asm.MarkLabel(haveLit);
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(fromEmpty);                                // empty target: result is just the literal

    asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.AX);     // stash target handle
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), Reg.SI);     // stash literal offset
    asm.Mov(Mem.Word(asm.Lbl("rt_st3")), Reg.CX);     // stash literal length

    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));         // di = target data ptr
    asm.Mov(Reg.DX, this.Descriptor(Reg.BX, 2));      // dx = target length
    asm.Call(asm.Lbl("rt_strappend_room"));
    asm.Jc(fallback);

    asm.Push(Reg.AX);
    if (!resident) {
      asm.Push(Reg.ES);
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    }
    asm.Rep();
    asm.Movsb();                                      // append at logical end, not physical heap top
    if (!resident)
      asm.Pop(Reg.ES);
    asm.Pop(Reg.AX);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Shl(Reg.BX, 2);
    asm.Mov(this.Descriptor(Reg.BX, 2), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Jmp(asm.Lbl("rt_strreserve"));

    asm.MarkLabel(fallback);
    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_st2")));     // literal offset
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_st3")));     // literal length
    asm.Push(Reg.DS);
    asm.Pop(Reg.DX);                                  // dx = ds (literal segment) - no MOV DX,DS
    asm.Call(resident ? asm.Lbl("rt_strmem_resident") : this.StrMem);                            // ax = literal temp handle
    asm.Mov(Reg.DX, Reg.AX);                          // right operand = the literal temp
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));     // left operand = target (read before StrCat)
    asm.Call(resident ? asm.Lbl("rt_strcat_resident") : this.StrCat);                            // frees both, ax = result
    asm.Jmp(asm.Lbl("rt_strreserve"));

    asm.MarkLabel(fromEmpty);
    asm.Push(Reg.DS);
    asm.Pop(Reg.DX);                                  // dx = ds
    asm.Call(resident ? asm.Lbl("rt_strmem_resident") : this.StrMem);                            // materialize the literal as the result
    asm.Jmp(asm.Lbl("rt_strreserve"));
  }

  /// <summary>
  /// O9 in-place self-append of a string VARIABLE. AX = target handle, DX = source handle ->
  /// AX = result handle. When the target has spare capacity or is topmost (with room, under the
  /// $STRING cap) the source's bytes are copied straight after the target's data (a heap->heap
  /// move) and the block grows in place, keeping the SAME handle - the source is NOT freed (a
  /// variable owns it). This also covers the self-double `s$ = s$ + s$` (source == target): the
  /// destination begins exactly where the source ends, and REP MOVSB copies forward, so no byte
  /// is read after being overwritten. Otherwise it falls back to StrDup(source) + StrCat, which
  /// frees the target and the dup but not the source - the exact result of the old path.
  /// </summary>
  private void EmitStrCatVar(Assembler asm, bool resident = false) {
    if (resident)
      asm.MarkLabel("rt_strcatvar_resident");
    else
      this.StrCatVar = asm.MarkLabel("rt_strcatvar");
    var haveRhs = asm.DefineLabel();
    var fromEmpty = asm.DefineLabel();
    var retAx = asm.DefineLabel();
    var fallback = asm.DefineLabel();

    asm.Test(Reg.DX, Reg.DX);
    asm.Jnz(haveRhs);
    asm.Ret();                                        // source 0: target unchanged
    asm.MarkLabel(haveRhs);
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(fromEmpty);                                // empty target: result is a copy of source

    asm.Mov(Reg.BX, Reg.DX);                          // source length & data ptr (DS = program seg)
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));      // cx = source length
    asm.Test(Reg.CX, Reg.CX);
    asm.Jz(retAx);                                    // empty source: target unchanged
    asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.AX);     // target handle
    asm.Mov(Mem.Word(asm.Lbl("rt_st1")), Reg.DX);     // source handle
    asm.Mov(Mem.Word(asm.Lbl("rt_st3")), Reg.CX);     // source length
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));         // si = source data ptr
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), Reg.SI);     // stash source data ptr

    asm.Mov(Reg.BX, Reg.AX);                          // target descriptor
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));         // di = target data ptr
    asm.Mov(Reg.DX, this.Descriptor(Reg.BX, 2));
    asm.Call(asm.Lbl("rt_strappend_room"));
    asm.Jc(fallback);

    asm.Push(Reg.AX);
    asm.Push(Reg.DS);
    if (!resident) {
      asm.Push(Reg.ES);
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    }
    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_st2")));
    asm.Mov(Reg.AX, Reg.ES);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Rep();
    asm.Movsb();                                      // source and destination may share a handle
    if (!resident)
      asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.Pop(Reg.AX);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Shl(Reg.BX, 2);
    asm.Mov(this.Descriptor(Reg.BX, 2), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Jmp(asm.Lbl("rt_strreserve"));

    asm.MarkLabel(retAx);
    asm.Ret();                                        // empty source: AX = target unchanged

    asm.MarkLabel(fallback);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st1")));     // dup the source (so StrCat won't free it)
    asm.Call(resident ? asm.Lbl("rt_strdup_resident") : this.StrDup);                            // ax = dup of source
    asm.Mov(Reg.DX, Reg.AX);                          // right = the dup
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));     // left = target
    asm.Call(resident ? asm.Lbl("rt_strcat_resident") : this.StrCat);                            // frees target and dup, ax = result
    asm.Jmp(asm.Lbl("rt_strreserve"));

    asm.MarkLabel(fromEmpty);
    asm.Mov(Reg.AX, Reg.DX);                          // empty target: result = a copy of source
    asm.Call(resident ? asm.Lbl("rt_strdup_resident") : this.StrDup);
    asm.Jmp(asm.Lbl("rt_strreserve"));
  }

  /// <summary>
  /// DI = target data, DX = logical length, CX = suffix length. Returns CF clear with AX = new
  /// length and DI = append destination, or CF set for the existing allocating fallback.
  /// Only the physical topmost block can grow; any block can use its existing capacity.
  /// </summary>
  private void EmitStrAppendRoom(Assembler asm) {
    asm.MarkLabel("rt_strappend_room");
    var ready = asm.DefineLabel();
    var fallback = asm.DefineLabel();

    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.AX, Reg.DX);
    asm.Add(Reg.AX, Reg.CX);
    asm.Jc(fallback);
    asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_strmaxlen")));
    asm.Ja(fallback);
    asm.Cmp(Reg.AX, Mem.Word(Reg.DI, -2).Es());
    asm.Jbe(ready);

    asm.Mov(Reg.BX, Mem.Word(Reg.DI, -2).Es());
    asm.Add(Reg.BX, Reg.DI);
    asm.Cmp(Reg.BX, Mem.Word(asm.Lbl("rt_strtop")));
    asm.Jne(fallback);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Add(Reg.BX, Reg.DI);
    asm.Jc(fallback);
    asm.Cmp(Reg.BX, 0xFFF0);
    asm.Ja(fallback);
    asm.Mov(Mem.Word(Reg.DI, -2).Es(), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_strtop")), Reg.BX);

    asm.MarkLabel(ready);
    asm.Add(Reg.DI, Reg.DX);
    asm.Pop(Reg.ES);
    asm.Clc();
    asm.Ret();

    asm.MarkLabel(fallback);
    asm.Pop(Reg.ES);
    asm.Stc();
    asm.Ret();
  }

  /// <summary>
  /// AX = result handle. Opportunistically doubles an exact-size topmost block without allocating
  /// another descriptor or moving data. Failure to reserve is never an error.
  /// </summary>
  private void EmitStrReserve(Assembler asm) {
    asm.MarkLabel("rt_strreserve");
    var done = asm.DefineLabel();
    var restore = asm.DefineLabel();
    var capped = asm.DefineLabel();

    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(done);
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Cmp(Reg.CX, Mem.Word(Reg.DI, -2).Es());
    asm.Jne(restore);
    asm.Mov(Reg.DX, Reg.DI);
    asm.Add(Reg.DX, Reg.CX);
    asm.Cmp(Reg.DX, Mem.Word(asm.Lbl("rt_strtop")));
    asm.Jne(restore);
    asm.Mov(Reg.BX, Reg.CX);
    asm.Add(Reg.BX, Reg.CX);
    asm.Jc(restore);
    asm.Cmp(Reg.BX, Mem.Word(asm.Lbl("rt_strmaxlen")));
    asm.Jbe(capped);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_strmaxlen")));
    asm.MarkLabel(capped);
    asm.Mov(Reg.DX, Reg.DI);
    asm.Add(Reg.DX, Reg.BX);
    asm.Jc(restore);
    asm.Cmp(Reg.DX, 0xFFF0);
    asm.Ja(restore);
    asm.Mov(Mem.Word(Reg.DI, -2).Es(), Reg.BX);
    asm.Mov(Mem.Word(asm.Lbl("rt_strtop")), Reg.DX);

    asm.MarkLabel(restore);
    asm.Pop(Reg.ES);
    asm.MarkLabel(done);
    asm.Ret();
  }

  /// <summary>
  /// O24 multi-concat single-allocation builder. CX = operand count N (>= 1), N owned string
  /// handles staged in rt_catlist[0..N-1] (word indices, the same descriptor handles every other
  /// operand produces) -> AX = result handle. Builds the whole chain with ONE heap allocation and
  /// one byte-copy per operand: pass 1 sums every operand's length, StrAlloc reserves the result
  /// once, pass 2 copies each operand's bytes in order (rt_strcopyinto re-reads the descriptor, so
  /// a compaction during the alloc is harmless - the operands stay live and are relocated with their
  /// handles intact), pass 3 frees every operand handle. This consumes all operands exactly as the
  /// equivalent chain of StrCat calls would, so the result string and the freed temporaries are
  /// identical - only the allocations (1 vs N-1) and the bytes copied (O(n) vs O(n^2)) differ.
  /// Handle 0 (the empty string) reads length 0, copies nothing and frees nothing, so empty
  /// operands need no special casing. DS is the program data segment throughout (rt_catlist and the
  /// runtime cells live there); the heap is rt_strseg.
  /// </summary>
  private void EmitStrCatN(Assembler asm, bool resident = false) {
    if (resident)
      asm.MarkLabel("rt_strcatn_resident");
    else
      this.StrCatN = asm.MarkLabel("rt_strcatn");
    var sumLoop = asm.DefineLabel();
    var copyLoop = asm.DefineLabel();
    var copyDone = asm.DefineLabel();
    var freeLoop = asm.DefineLabel();
    var oom = asm.DefineLabel();

    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    if (!resident)
      asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st3")), Reg.CX);     // operand count

    // pass 1: total length = sum of every operand's descriptor length
    asm.Xor(Reg.DX, Reg.DX);                          // dx = running total length
    asm.Xor(Reg.SI, Reg.SI);                          // si = operand byte index (2 per operand)
    asm.MarkLabel(sumLoop);
    asm.Mov(Reg.BX, Mem.Word(Reg.SI, asm.Lbl("rt_catlist")));  // bx = handle
    asm.Shl(Reg.BX, 2);
    asm.Add(Reg.DX, this.Descriptor(Reg.BX, 2));      // += operand length
    asm.Jc(oom);
    asm.Inc(Reg.SI);                                  // advance to the next handle word (INC twice,
    asm.Inc(Reg.SI);                                  // not ADD SI,2 - the O5 residency test keys on that)
    asm.Dec(Reg.CX);
    asm.Jnz(sumLoop);

    // allocate the result once (DX = total length); may compact, descriptors survive
    asm.Mov(Reg.CX, Reg.DX);
    asm.Call(resident ? asm.Lbl("rt_stralloc_resident") : this.StrAlloc);
    asm.Mov(Mem.Word(asm.Lbl("rt_st4")), Reg.AX);     // result handle (0 when total length is 0)

    // pass 2: copy each operand's bytes into the result, in order
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(copyDone);                                 // empty result: nothing to copy
    if (!resident)
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));         // di = result data ptr (heap write cursor)
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_st3")));
    asm.Xor(Reg.SI, Reg.SI);
    asm.MarkLabel(copyLoop);
    asm.Push(Reg.CX);
    asm.Push(Reg.SI);
    asm.Mov(Reg.BX, Mem.Word(Reg.SI, asm.Lbl("rt_catlist")));  // bx = handle (rt_strcopyinto shifts/clobbers BX)
    asm.Call(asm.Lbl("rt_strcopyinto"));              // copies the operand, advances DI
    asm.Pop(Reg.SI);
    asm.Pop(Reg.CX);
    asm.Inc(Reg.SI);
    asm.Inc(Reg.SI);
    asm.Loop(copyLoop);
    asm.MarkLabel(copyDone);

    // pass 3: free every operand handle (consumed, like a chain of StrCat would)
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_st3")));
    asm.Xor(Reg.SI, Reg.SI);
    asm.MarkLabel(freeLoop);
    asm.Push(Reg.CX);
    asm.Push(Reg.SI);
    asm.Mov(Reg.AX, Mem.Word(Reg.SI, asm.Lbl("rt_catlist")));
    asm.Call(resident ? asm.Lbl("rt_strfree_resident") : this.StrFree);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.CX);
    asm.Inc(Reg.SI);
    asm.Inc(Reg.SI);
    asm.Loop(freeLoop);

    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st4")));     // result handle
    if (!resident)
      asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();

    asm.MarkLabel(oom);
    asm.Jmp(asm.Lbl("rt_err_oss"));
  }

  private void EmitStrCmp(Assembler asm) {
    this.StrCmp = asm.MarkLabel("rt_strcmp");
    this.EmitStrCmpBody(asm, wide: false);
  }

  private void EmitStrCmpWide(Assembler asm) {
    // Do not add even dead bytes to the faithful runtime's fixed layout.
    if (!this.EnableTargetOptimizations)
      return;
    asm.MarkLabel("rt_strcmpwide");
    this.EmitStrCmpBody(asm, wide: true);
  }

  private void EmitStrCmpBody(Assembler asm, bool wide) {
    var minOk = asm.DefineLabel();
    var prefix = asm.DefineLabel();
    var diff = asm.DefineLabel();
    var less = asm.DefineLabel();
    var equal = asm.DefineLabel();
    var greater = asm.DefineLabel();
    var output = asm.DefineLabel();

    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_st1")), Reg.DX);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.AX, this.Descriptor(Reg.BX, 2));   // left length
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
    asm.Mov(Reg.BX, Reg.DX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DX, this.Descriptor(Reg.BX, 2));   // right length
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Mov(Reg.CX, Reg.AX);
    asm.Cmp(Reg.CX, Reg.DX);
    asm.Jbe(minOk);
    asm.Mov(Reg.CX, Reg.DX);
    asm.MarkLabel(minOk);
    asm.Jcxz(prefix);
    asm.Push(Reg.DS);
    asm.Mov(Reg.BX, Reg.ES);
    asm.Mov(Reg.DS, Reg.BX);
    if (wide)
      EmitWideOrderingScan(asm, prefix, diff);
    else {
      asm.Repe();
      asm.Cmpsb();
      asm.Pop(Reg.DS);
      asm.Jne(diff);
    }
    asm.MarkLabel(prefix);
    asm.Cmp(Reg.AX, Reg.DX);
    asm.Je(equal);
    asm.Jb(less);
    asm.Jmp(greater);
    asm.MarkLabel(diff);
    asm.Jb(less);
    asm.MarkLabel(greater);
    asm.Mov(Reg.AX, 1);
    asm.Jmp(output);
    asm.MarkLabel(less);
    asm.Mov(Reg.AX, -1);
    asm.Jmp(output);
    asm.MarkLabel(equal);
    asm.Xor(Reg.AX, Reg.AX);
    asm.MarkLabel(output);
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(this.StrFree);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st1")));
    asm.Call(this.StrFree);
    asm.Pop(Reg.AX);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  /// <summary>Compare the common prefix in words, but derive ordering from unsigned bytes.</summary>
  private static void EmitWideOrderingScan(Assembler asm, Label prefix, Label diff) {
    var tail = asm.DefineLabel();
    var mismatch = asm.DefineLabel();
    var prefixPop = asm.DefineLabel();
    var diffPop = asm.DefineLabel();

    asm.Mov(Reg.BX, Reg.CX);                        // preserve the common length's parity
    asm.Shr(Reg.CX, 1);
    asm.Jz(tail);
    asm.Repe();
    asm.Cmpsw();
    asm.Jne(mismatch);
    asm.MarkLabel(tail);
    asm.Test(Reg.BL, (Imm)1);
    asm.Jz(prefixPop);
    asm.Cmpsb();
    asm.Jne(diffPop);
    asm.MarkLabel(prefixPop);
    asm.Pop(Reg.DS);
    asm.Jmp(prefix);

    asm.MarkLabel(mismatch);
    // CMPSW orders little-endian words, not strings. Rewind to the first differing word.
    asm.Sub(Reg.SI, 2);
    asm.Sub(Reg.DI, 2);
    asm.Cmpsb();
    asm.Jne(diffPop);
    asm.Cmpsb();
    asm.MarkLabel(diffPop);
    asm.Pop(Reg.DS);                                // preserve the byte comparison's flags
    asm.Jmp(diff);
  }

  /// <summary>
  /// O0298: equality-only string compare with a length short-circuit. For <c>=</c> / <c>&lt;&gt;</c> two
  /// strings of different lengths are unequal, so no byte needs examining - the common negative case
  /// becomes two descriptor reads and one compare. Returns AX = 0 (equal) or 1 (unequal); consumes
  /// (frees) both operands exactly like <see cref="EmitStrCmp"/>. Emitted only when referenced, which
  /// the emitter does solely under <c>--optimize</c>, so the faithful build keeps the full compare.
  /// </summary>
  private void EmitStrCmpEq(Assembler asm) {
    this.StrCmpEq = asm.MarkLabel("rt_strcmpeq");
    var unequal = asm.DefineLabel();
    var equal = asm.DefineLabel();
    var output = asm.DefineLabel();

    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_st1")), Reg.DX);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.AX, this.Descriptor(Reg.BX, 2));   // left length
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));      // left pointer
    asm.Mov(Reg.BX, Reg.DX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DX, this.Descriptor(Reg.BX, 2));   // right length
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));      // right pointer
    asm.Cmp(Reg.AX, Reg.DX);
    asm.Jne(unequal);                               // different lengths -> unequal, no byte scan
    asm.Mov(Reg.CX, Reg.AX);
    asm.Jcxz(equal);                                // equal lengths, both empty -> equal
    asm.Push(Reg.DS);
    asm.Mov(Reg.BX, Reg.ES);
    asm.Mov(Reg.DS, Reg.BX);
    // With equal lengths a differing word/dword decides inequality regardless of byte order.
    // The operand-size override leaves SI, DI and CX at 16 bits; only the comparison widens.
    var tail = asm.DefineLabel();
    var finish = asm.DefineLabel();
    if (this.Use32BitFastPath) {
      asm.Shr(Reg.CX, 2);
      asm.Jz(tail);
      asm.Repe();
      asm.Cmpsd();
      asm.Jne(finish);
      asm.MarkLabel(tail);
      asm.Mov(Reg.CX, Reg.AX);
      asm.And(Reg.CX, (Imm)3);
      asm.Jz(finish);
      asm.Repe();
      asm.Cmpsb();
    } else {
      asm.Shr(Reg.CX, 1);
      asm.Jz(tail);                                 // length 1: no whole word to compare
      asm.Repe();
      asm.Cmpsw();
      asm.Jne(finish);                              // mismatching word -> unequal, ZF already clear
      asm.MarkLabel(tail);
      asm.Test(Reg.AL, (Imm)1);                     // odd length? (AX still holds it)
      asm.Jz(finish);                               // even -> ZF set -> equal
      asm.Cmpsb();                                  // the trailing byte decides
    }
    asm.MarkLabel(finish);
    asm.Pop(Reg.DS);                                // POP does not disturb ZF
    asm.Jne(unequal);
    asm.MarkLabel(equal);
    asm.Xor(Reg.AX, Reg.AX);                         // 0 = equal
    asm.Jmp(output);
    asm.MarkLabel(unequal);
    asm.Mov(Reg.AX, 1);                             // nonzero = unequal
    asm.MarkLabel(output);
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(this.StrFree);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st1")));
    asm.Call(this.StrFree);
    asm.Pop(Reg.AX);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  /// <summary>
  /// O0297: the i-th byte of a string, the value of <c>ASC(MID$(s$, i, 1))</c> / <c>ASC(s$, i)</c>,
  /// read directly from the source buffer instead of allocating a one-character substring and reading
  /// its head. AX = handle, CX = index (1-based); returns AX = the byte, or 0 when the string is empty
  /// or i is past its end. The start clamps to 1 exactly like <see cref="EmitStrMid"/>, so a value of
  /// i &lt; 1 reads the first character. Consumes (frees) the handle like the substring path it replaces.
  /// Emitted only when referenced, which the emitter does solely under <c>--optimize</c>.
  /// </summary>
  private void EmitCharAt(Assembler asm) {
    this.CharAt = asm.MarkLabel("rt_charat");
    var idxOk = asm.DefineLabel();
    var zero = asm.DefineLabel();
    var output = asm.DefineLabel();

    asm.Push(Reg.BX);
    asm.Push(Reg.SI);
    asm.Push(Reg.ES);
    asm.Push(Reg.AX);                               // save the handle for the free below
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(zero);                                   // null handle -> 0
    asm.Cmp(Reg.CX, 1);
    asm.Jge(idxOk);
    asm.Mov(Reg.CX, 1);                             // MID$ clamps start to 1
    asm.MarkLabel(idxOk);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Cmp(Reg.CX, this.Descriptor(Reg.BX, 2));    // i > length -> past the end -> 0
    asm.Jg(zero);
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));       // buffer pointer
    asm.Add(Reg.SI, Reg.CX);
    asm.Dec(Reg.SI);                                // SI = ptr + i - 1
    asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Es());
    asm.Xor(Reg.AH, Reg.AH);
    asm.Jmp(output);
    asm.MarkLabel(zero);
    asm.Xor(Reg.AX, Reg.AX);
    asm.MarkLabel(output);
    asm.Pop(Reg.BX);                                // BX = handle
    asm.Push(Reg.AX);                               // save the byte
    asm.Mov(Reg.AX, Reg.BX);
    asm.Call(this.StrFree);
    asm.Pop(Reg.AX);                                // restore the byte
    asm.Pop(Reg.ES);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  /// <summary>
  /// O0302: INSTR of a single-character needle, <c>INSTR(s$, "c")</c>, as a hardware byte scan
  /// (<c>REPNE SCASB</c>) rather than the general per-position substring probe. AX = haystack handle,
  /// DX = the needle byte (DL); returns AX = the 1-based position of the first occurrence, or 0.
  /// Consumes (frees) the haystack like <see cref="EmitInstr"/>; the one-byte needle is passed as a
  /// value, so it never allocates. Emitted only when referenced, which the emitter does under --optimize.
  /// </summary>
  /// <summary>
  /// O0297: the last byte of a string, the value of <c>ASC(RIGHT$(s$, 1))</c> / <c>RIGHT$(s$, 1)</c>,
  /// read directly from the tail of the source buffer. AX = handle; returns AX = the last byte, or 0
  /// for an empty string. Consumes (frees) the handle like the substring path it replaces.
  /// </summary>
  private void EmitLastChar(Assembler asm) {
    this.LastChar = asm.MarkLabel("rt_lastchar");
    var zero = asm.DefineLabel();
    var output = asm.DefineLabel();

    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.SI);
    asm.Push(Reg.ES);
    asm.Push(Reg.AX);                              // save the handle for the free
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(zero);                                  // null handle -> 0
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));  // length
    asm.Jcxz(zero);                                // empty -> 0
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));     // buffer base
    asm.Add(Reg.SI, Reg.CX);
    asm.Dec(Reg.SI);                               // SI = base + length - 1 (last byte)
    asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Es());
    asm.Xor(Reg.AH, Reg.AH);
    asm.Jmp(output);
    asm.MarkLabel(zero);
    asm.Xor(Reg.AX, Reg.AX);
    asm.MarkLabel(output);
    asm.Pop(Reg.BX);                                // BX = handle
    asm.Push(Reg.AX);                               // save the byte
    asm.Mov(Reg.AX, Reg.BX);
    asm.Call(this.StrFree);
    asm.Pop(Reg.AX);                                // restore the byte
    asm.Pop(Reg.ES);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  private void EmitScanChar(Assembler asm) {
    this.ScanChar = asm.MarkLabel("rt_scanchar");
    var startOk = asm.DefineLabel();
    var zero = asm.DefineLabel();
    var output = asm.DefineLabel();

    asm.Push(Reg.BX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Push(Reg.AX);                              // save the handle for the free
    asm.Cmp(Reg.CX, 1);                            // clamp the 1-based start to >= 1 (INSTR semantics)
    asm.Jge(startOk);
    asm.Mov(Reg.CX, 1);
    asm.MarkLabel(startOk);
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(zero);                                  // null handle -> 0
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));      // SI = buffer base (for the position calc)
    asm.Mov(Reg.AX, this.Descriptor(Reg.BX, 2));   // AX = length
    asm.Dec(Reg.CX);                               // CX = start - 1 (0-based offset)
    asm.Sub(Reg.AX, Reg.CX);                        // AX = chars remaining from the start
    asm.Jle(zero);                                  // start past the end (or empty) -> 0
    asm.Mov(Reg.DI, Reg.SI);
    asm.Add(Reg.DI, Reg.CX);                        // DI = base + (start - 1)
    asm.Mov(Reg.CX, Reg.AX);                        // CX = scan count
    if (this.EnableTargetOptimizations)
      this.EmitVersionedCharScan(asm, zero, output);
    else {
      asm.Mov(Reg.AX, Reg.DX);                      // AL = byte to find
      asm.Cld();
      asm.Repne();
      asm.Scasb();
      asm.Jne(zero);
      asm.Mov(Reg.AX, Reg.DI);
      asm.Sub(Reg.AX, Reg.SI);
      asm.Jmp(output);
    }
    asm.MarkLabel(zero);
    asm.Xor(Reg.AX, Reg.AX);
    asm.MarkLabel(output);
    asm.Pop(Reg.BX);                                // BX = handle
    asm.Push(Reg.AX);                               // save the position
    asm.Mov(Reg.AX, Reg.BX);
    asm.Call(this.StrFree);
    asm.Pop(Reg.AX);                                // restore the position
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  /// <summary>
  /// O0252: ES:DI = first byte, SI = original base, CX = positive logical count, DL = needle.
  /// Compare pairs in order; round up only for a proven topmost allocation. AX holds the exclusive
  /// logical end, so the high lane of a padded word can never be reported as a match.
  /// </summary>
  private void EmitVersionedCharScan(Assembler asm, Label none, Label output) {
    var scalar = asm.DefineLabel();
    var words = asm.DefineLabel();
    var loop = asm.DefineLabel();
    var tail = asm.DefineLabel();
    var low = asm.DefineLabel();
    var high = asm.DefineLabel();
    var found = asm.DefineLabel();

    asm.Cld();
    asm.Cmp(Reg.DI, Reg.SI);
    asm.Jb(scalar);                                 // start address wrapped before reaching this scan
    asm.Mov(Reg.AX, Reg.DI);
    asm.Add(Reg.AX, Reg.CX);
    asm.Jc(scalar);                                 // unproven or wrapping range: no wide load
    asm.Cmp(Reg.AX, 0xFFF0);
    asm.Ja(scalar);                                 // outside the allocator's reserved-slack contract
    asm.Shr(Reg.CX, 1);                             // complete words; CF = odd logical count
    asm.Jnc(words);
    asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_strtop")));
    asm.Jne(words);                                 // interior block has no guaranteed padding
    asm.Inc(Reg.CX);                                // one extra lane in the unused heap suffix

    asm.MarkLabel(words);
    asm.Jcxz(tail);
    asm.MarkLabel(loop);
    asm.Mov(Reg.BX, Mem.Word(Reg.DI).Es());
    asm.Cmp(Reg.BL, Reg.DL);
    asm.Je(low);
    asm.Cmp(Reg.BH, Reg.DL);
    asm.Je(high);
    asm.Add(Reg.DI, 2);
    asm.Loop(loop);

    asm.MarkLabel(tail);
    asm.Cmp(Reg.DI, Reg.AX);
    asm.Jae(none);                                  // no scalar remainder (including a padded word)
    asm.Cmp(Reg.DL, Mem.Byte(Reg.DI).Es());
    asm.Jne(none);
    asm.MarkLabel(low);
    asm.Inc(Reg.DI);
    asm.Jmp(found);
    asm.MarkLabel(high);
    asm.Add(Reg.DI, 2);
    asm.Cmp(Reg.DI, Reg.AX);
    asm.Ja(none);                                   // a match in the padding is not a logical match
    asm.Jmp(found);

    asm.MarkLabel(scalar);
    asm.Mov(Reg.AX, Reg.DX);
    asm.Repne();
    asm.Scasb();
    asm.Jne(none);
    asm.MarkLabel(found);
    asm.Mov(Reg.AX, Reg.DI);
    asm.Sub(Reg.AX, Reg.SI);                        // 1-based position
    asm.Jmp(output);
  }

  private void EmitStrMid(Assembler asm) {
    this.StrMid = asm.MarkLabel("rt_strmid");
    var startOk = asm.DefineLabel();
    var lenPos = asm.DefineLabel();
    var lenOk = asm.DefineLabel();
    var empty = asm.DefineLabel();
    var output = asm.DefineLabel();

    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.AX);
    asm.Cmp(Reg.CX, 1);
    asm.Jge(startOk);
    asm.Mov(Reg.CX, 1);
    asm.MarkLabel(startOk);
    asm.Test(Reg.DX, Reg.DX);
    asm.Jns(lenPos);
    asm.Xor(Reg.DX, Reg.DX);
    asm.MarkLabel(lenPos);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.AX, this.Descriptor(Reg.BX, 2));   // source length
    asm.Sub(Reg.AX, Reg.CX);
    asm.Js(empty);
    asm.Inc(Reg.AX);                                // available
    asm.Cmp(Reg.DX, Reg.AX);
    asm.Jbe(lenOk);
    asm.Mov(Reg.DX, Reg.AX);
    asm.MarkLabel(lenOk);
    asm.Test(Reg.DX, Reg.DX);
    asm.Jz(empty);
    asm.Mov(Mem.Word(asm.Lbl("rt_st1")), Reg.CX);   // start
    asm.Mov(Reg.CX, Reg.DX);
    asm.Call(this.StrAlloc);
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), Reg.AX);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));       // re-fetched after alloc
    asm.Add(Reg.SI, Mem.Word(asm.Lbl("rt_st1")));
    asm.Dec(Reg.SI);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Push(Reg.DS);
    asm.Mov(Reg.BX, Reg.ES);
    asm.Mov(Reg.DS, Reg.BX);
    asm.Rep();
    asm.Movsb();
    asm.Pop(Reg.DS);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(this.StrFree);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st2")));
    asm.Jmp(output);
    asm.MarkLabel(empty);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(this.StrFree);
    asm.Xor(Reg.AX, Reg.AX);
    asm.MarkLabel(output);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  private void EmitStrLeftRight(Assembler asm) {
    this.StrLeft = asm.MarkLabel("rt_strleft");
    asm.Mov(Reg.DX, Reg.CX);
    asm.Mov(Reg.CX, 1);
    asm.Jmp(this.StrMid);

    this.StrRight = asm.MarkLabel("rt_strright");
    asm.Push(Reg.BX);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DX, this.Descriptor(Reg.BX, 2));
    asm.Pop(Reg.BX);
    asm.Sub(Reg.DX, Reg.CX);
    asm.Inc(Reg.DX);          // start = len - count + 1 (StrMid clamps low values)
    asm.Xchg(Reg.CX, Reg.DX);
    asm.Jmp(this.StrMid);
  }

  private void EmitInstr(Assembler asm) {
    this.Instr = asm.MarkLabel("rt_instr");
    var clamped = asm.DefineLabel();
    var probe = asm.DefineLabel();
    var found = asm.DefineLabel();
    var none = asm.DefineLabel();
    var output = asm.DefineLabel();

    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_st1")), Reg.DX);
    asm.Cmp(Reg.CX, 1);
    asm.Jge(clamped);
    asm.Mov(Reg.CX, 1);
    asm.MarkLabel(clamped);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.AX, this.Descriptor(Reg.BX, 2));   // haystack length
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), Reg.SI);
    asm.Mov(Reg.BX, Reg.DX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DX, this.Descriptor(Reg.BX, 2));   // needle length
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
    asm.Mov(Mem.Word(asm.Lbl("rt_st3")), Reg.SI);
    asm.Test(Reg.DX, Reg.DX);
    asm.Jz(none);
    if (this.EnableTargetOptimizations) {
      var generic = asm.DefineLabel();
      asm.Cmp(Reg.DX, 1);
      asm.Jne(generic);
      asm.Dec(Reg.CX);
      asm.Sub(Reg.AX, Reg.CX);                      // remaining haystack bytes from the clamped start
      asm.Jle(none);
      asm.Mov(Reg.DL, Mem.Byte(Reg.SI).Es());        // read needle only when haystack is nonempty
      asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_st2")));
      asm.Mov(Reg.DI, Reg.SI);
      asm.Add(Reg.DI, Reg.CX);
      asm.Mov(Reg.CX, Reg.AX);
      this.EmitVersionedCharScan(asm, none, output);
      asm.MarkLabel(generic);
    }
    asm.Sub(Reg.AX, Reg.DX);                        // last valid 0-based start
    asm.Js(none);
    asm.Dec(Reg.CX);                                // 0-based probe position
    asm.MarkLabel(probe);
    asm.Cmp(Reg.CX, Reg.AX);
    asm.Jg(none);
    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_st2")));
    asm.Add(Reg.SI, Reg.CX);
    asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_st3")));
    if (this.EnableTargetOptimizations) {
      var verify = asm.DefineLabel();
      asm.Cmp(Reg.CX, Reg.AX);
      asm.Jge(verify);                              // only one legal candidate remains
      asm.Cmp(Reg.SI, (Imm)0xFFFF);
      asm.Je(verify);                               // don't cross a segment boundary
      asm.Mov(Reg.BL, Mem.Byte(Reg.DI).Es());
      asm.Mov(Reg.BH, Reg.BL);
      asm.Xor(Reg.BX, Mem.Word(Reg.SI).Es());
      EmitSwarWordHasZero(asm, Reg.BX, Reg.DI);
      var candidate = asm.DefineLabel();
      asm.Jnz(candidate);
      asm.Add(Reg.CX, 2);                           // neither first byte can match
      asm.Jmp(probe);
      asm.MarkLabel(candidate);
      asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_st3")));
      asm.MarkLabel(verify);
    }
    asm.Push(Reg.CX);
    asm.Mov(Reg.CX, Reg.DX);
    asm.Push(Reg.DS);
    asm.Mov(Reg.BX, Reg.ES);
    asm.Mov(Reg.DS, Reg.BX);
    asm.Repe();
    asm.Cmpsb();
    asm.Pop(Reg.DS);
    asm.Pop(Reg.CX);
    asm.Je(found);
    asm.Inc(Reg.CX);
    asm.Jmp(probe);
    asm.MarkLabel(found);
    asm.Inc(Reg.CX);
    asm.Mov(Reg.AX, Reg.CX);
    asm.Jmp(output);
    asm.MarkLabel(none);
    asm.Xor(Reg.AX, Reg.AX);
    asm.MarkLabel(output);
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(this.StrFree);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st1")));
    asm.Call(this.StrFree);
    asm.Pop(Reg.AX);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  private void EmitStrCase(Assembler asm) {
    void Emit(bool toUpper) {
      var ret = asm.DefineLabel();
      var done = asm.DefineLabel();
      var next = asm.DefineLabel();
      var loop = asm.DefineLabel();
      asm.Test(Reg.AX, Reg.AX);
      asm.Jz(ret);
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.SI);
      asm.Push(Reg.ES);
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
      asm.Mov(Reg.BX, Reg.AX);
      asm.Shl(Reg.BX, 2);
      asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
      asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
      asm.Jcxz(done);
      asm.MarkLabel(loop);
      asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Es());
      asm.Cmp(Reg.AL, toUpper ? 'a' : 'A');
      asm.Jb(next);
      asm.Cmp(Reg.AL, toUpper ? 'z' : 'Z');
      asm.Ja(next);
      if (toUpper)
        asm.Sub(Reg.AL, 32);
      else
        asm.Add(Reg.AL, 32);
      asm.Mov(Mem.Byte(Reg.SI).Es(), Reg.AL);
      asm.MarkLabel(next);
      asm.Inc(Reg.SI);
      asm.Loop(loop);
      asm.MarkLabel(done);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.MarkLabel(ret);
      asm.Ret();
    }

    this.StrUpr = asm.MarkLabel("rt_strupr");
    Emit(toUpper: true);
    this.StrLwr = asm.MarkLabel("rt_strlwr");
    Emit(toUpper: false);
  }

  private void EmitTrims(Assembler asm) {
    this.LTrim = asm.MarkLabel("rt_ltrim");
    {
      var ret = asm.DefineLabel();
      var scan = asm.DefineLabel();
      var done = asm.DefineLabel();
      asm.Test(Reg.AX, Reg.AX);
      asm.Jnz(scan);
      asm.MarkLabel(ret);
      asm.Ret();
      asm.MarkLabel(scan);
      asm.Push(Reg.BX);
      asm.Push(Reg.SI);
      asm.Push(Reg.ES);
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
      asm.Mov(Reg.BX, Reg.AX);
      asm.Shl(Reg.BX, 2);
      asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
      asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
      asm.Xor(Reg.DX, Reg.DX);
      var loop = asm.DefineLabel();
      asm.MarkLabel(loop);
      asm.Jcxz(done);
      if (this.EnableTargetOptimizations) {
        var scalar = asm.DefineLabel();
        asm.Cmp(Reg.CX, 2);
        asm.Jb(scalar);
        asm.Cmp(Reg.SI, (Imm)0xFFFF);
        asm.Je(scalar);
        asm.Cmp(Mem.Word(Reg.SI).Es(), (Imm)0x2020);
        asm.Jne(scalar);
        asm.Add(Reg.SI, 2);
        asm.Add(Reg.DX, 2);
        asm.Sub(Reg.CX, 2);
        asm.Jmp(loop);
        asm.MarkLabel(scalar);
      }
      asm.Cmp(Mem.Byte(Reg.SI).Es(), (byte)' ');
      asm.Jne(done);
      asm.Inc(Reg.SI);
      asm.Inc(Reg.DX);
      asm.Dec(Reg.CX);
      asm.Jmp(loop);
      asm.MarkLabel(done);
      asm.Mov(Reg.CX, Reg.DX);
      asm.Inc(Reg.CX);          // start = leading spaces + 1
      asm.Mov(Reg.DX, 0x7FFF);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.BX);
      asm.Jmp(this.StrMid);
    }

    this.RTrim = asm.MarkLabel("rt_rtrim");
    {
      var scan = asm.DefineLabel();
      var done = asm.DefineLabel();
      var loop = asm.DefineLabel();
      asm.Test(Reg.AX, Reg.AX);
      asm.Jnz(scan);
      asm.Ret();
      asm.MarkLabel(scan);
      asm.Push(Reg.BX);
      asm.Push(Reg.SI);
      asm.Push(Reg.ES);
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
      asm.Mov(Reg.BX, Reg.AX);
      asm.Shl(Reg.BX, 2);
      asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
      asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
      asm.Add(Reg.SI, Reg.CX);  // one past the end
      asm.MarkLabel(loop);
      asm.Jcxz(done);
      asm.Cmp(Mem.Byte(Reg.SI, -1).Es(), (byte)' ');
      asm.Jne(done);
      asm.Dec(Reg.SI);
      asm.Dec(Reg.CX);
      asm.Jmp(loop);
      asm.MarkLabel(done);
      asm.Mov(Reg.DX, Reg.CX);  // remaining length
      asm.Mov(Reg.CX, 1);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.BX);
      asm.Jmp(this.StrMid);
    }
  }

  private void EmitStrFill(Assembler asm) {
    this.StrFill = asm.MarkLabel("rt_strfill");
    var go = asm.DefineLabel();
    asm.Test(Reg.CX, Reg.CX);
    asm.Jg(go);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Ret();
    asm.MarkLabel(go);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Call(this.StrAlloc);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Push(Reg.AX);
    asm.Mov(Reg.AL, Reg.DL);
    asm.Rep();
    asm.Stosb();
    asm.Pop(Reg.AX);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();

    this.Chr = asm.MarkLabel("rt_chr");
    asm.Push(Reg.CX);
    asm.Mov(Reg.CX, 1);
    asm.Call(this.StrFill);
    asm.Pop(Reg.CX);
    asm.Ret();
  }

  private void EmitStringReuseProcedures(Assembler asm) {
    this.EmitReuseFill(asm);
    this.EmitReuseIntegerString(asm);
  }

  private void EmitReuseFill(Assembler asm) {
    asm.MarkLabel("rt_str_refill");
    var refillDone = asm.DefineLabel();
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(refillDone);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Mov(Reg.AL, Reg.DL);
    asm.Rep();
    asm.Stosb();
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.MarkLabel(refillDone);
    asm.Ret();

    // The descriptor records capacity; only the private prefix view sees logical length.
    asm.MarkLabel("rt_str_reuse_fill");
    var reuseDone = asm.DefineLabel();
    var grow = asm.DefineLabel();
    var reuse = asm.DefineLabel();
    asm.Test(Reg.CX, Reg.CX);
    asm.Jle(reuseDone);
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(grow);
    asm.Push(Reg.BX);
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Cmp(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Pop(Reg.ES);
    asm.Pop(Reg.BX);
    asm.Jbe(reuse);
    asm.Call(this.StrFree);
    asm.MarkLabel(grow);
    asm.Call(this.StrFill);
    asm.Ret();
    asm.MarkLabel(reuse);
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Mov(Reg.AL, Reg.DL);
    asm.Rep();
    asm.Stosb();
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.MarkLabel(reuseDone);
    asm.Ret();
  }

  private void EmitRepeat(Assembler asm) {
    this.Repeat = asm.MarkLabel("rt_repeat");
    var go = asm.DefineLabel();
    var loop = asm.DefineLabel();
    var oom = asm.DefineLabel();
    asm.Test(Reg.CX, Reg.CX);
    asm.Jg(go);
    asm.Call(this.StrFree);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Ret();
    asm.MarkLabel(go);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_st1")), Reg.CX);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.AX, this.Descriptor(Reg.BX, 2));
    asm.Mul(Reg.CX);
    asm.Test(Reg.DX, Reg.DX);
    asm.Jnz(oom);
    asm.Mov(Reg.CX, Reg.AX);
    asm.Call(this.StrAlloc);
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), Reg.AX);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_st1")));
    asm.MarkLabel(loop);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(asm.Lbl("rt_strcopyinto"));
    asm.Loop(loop);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(this.StrFree);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st2")));
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
    asm.MarkLabel(oom);
    asm.Jmp(asm.Lbl("rt_err_oss"));
  }

  private void EmitAscLen(Assembler asm) {
    this.Asc = asm.MarkLabel("rt_asc");
    {
      var ret = asm.DefineLabel();
      asm.Test(Reg.AX, Reg.AX);
      asm.Jz(ret);
      asm.Push(Reg.BX);
      asm.Push(Reg.SI);
      asm.Push(Reg.ES);
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
      asm.Mov(Reg.BX, Reg.AX);
      asm.Shl(Reg.BX, 2);
      asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
      asm.Mov(Reg.BX, Reg.AX);                       // handle for the free below
      asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Es());
      asm.Xor(Reg.AH, Reg.AH);
      asm.Push(Reg.AX);
      asm.Mov(Reg.AX, Reg.BX);
      asm.Call(this.StrFree);
      asm.Pop(Reg.AX);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.BX);
      asm.MarkLabel(ret);
      asm.Ret();
    }

    this.Len = asm.MarkLabel("rt_len");
    {
      var ret = asm.DefineLabel();
      asm.Test(Reg.AX, Reg.AX);
      asm.Jz(ret);
      asm.Push(Reg.BX);
      asm.Push(Reg.SI);
      asm.Mov(Reg.BX, Reg.AX);
      asm.Shl(Reg.BX, 2);
      asm.Mov(Reg.SI, this.Descriptor(Reg.BX, 2));
      asm.Call(this.StrFree);
      asm.Mov(Reg.AX, Reg.SI);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.BX);
      asm.MarkLabel(ret);
      asm.Ret();
    }
  }

  private void EmitVal(Assembler asm) {
    this.Val = asm.MarkLabel("rt_val");
    var spaces = asm.DefineLabel();
    var sign = asm.DefineLabel();
    var plus = asm.DefineLabel();
    var digits = asm.DefineLabel();
    var point = asm.DefineLabel();
    var noFrac = asm.DefineLabel();
    var scale = asm.DefineLabel();
    var scaleLoop = asm.DefineLabel();
    var applySign = asm.DefineLabel();
    var finish = asm.DefineLabel();
    var expCheck = asm.DefineLabel();
    var exponent = asm.DefineLabel();
    var expDigits = asm.DefineLabel();
    var expApply = asm.DefineLabel();
    var expUp = asm.DefineLabel();
    var expDown = asm.DefineLabel();
    var radix = asm.DefineLabel();
    var radixBase = asm.DefineLabel();
    var radixLoop = asm.DefineLabel();
    var radixDigit09 = asm.DefineLabel();
    var radixGot = asm.DefineLabel();
    var radixFix = asm.DefineLabel();
    var radixFix32 = asm.DefineLabel();
    var expSkipSign = asm.DefineLabel();
    var expPositive = asm.DefineLabel();
    var radixNotHex = asm.DefineLabel();
    var radixNotOctal = asm.DefineLabel();
    var noRadix = asm.DefineLabel();
    var expNonZero = asm.DefineLabel();
    var begin = asm.DefineLabel();
    var toScale = asm.DefineLabel();
    var prefix = asm.DefineLabel();

    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), (Imm)0);   // seen-decimal-point flag
    asm.Fldz();
    asm.Test(Reg.AX, Reg.AX);
    asm.Jnz(begin);
    asm.Jmp(finish);
    asm.MarkLabel(begin);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
    asm.Xor(Reg.DX, Reg.DX);                        // DL=sign, DH=fraction digit count

    asm.MarkLabel(spaces);
    asm.MarkLabel("rt_val_spaces");                // O0286 rt_val_mem enters here (no bytes)
    asm.Jcxz(toScale);
    asm.Cmp(Mem.Byte(Reg.SI).Es(), (byte)' ');
    asm.Jne(sign);
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);
    asm.Jmp(spaces);

    asm.MarkLabel(sign);
    asm.Cmp(Mem.Byte(Reg.SI).Es(), (byte)'-');
    asm.Jne(plus);
    asm.Mov(Reg.DL, 1);
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);
    asm.Jmp(prefix);
    asm.MarkLabel(toScale);
    asm.Jmp(scale);
    asm.MarkLabel(plus);
    asm.Cmp(Mem.Byte(Reg.SI).Es(), (byte)'+');
    asm.Jne(prefix);
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);

    // a leading '&' selects literal-style radix parsing (&H hex, &O/& octal, &B binary)
    asm.MarkLabel(prefix);
    asm.Jcxz(toScale);
    asm.Cmp(Mem.Byte(Reg.SI).Es(), (byte)'&');
    asm.Jne(noRadix);
    asm.Jmp(radix);
    asm.MarkLabel(noRadix);

    asm.MarkLabel(digits);
    asm.Jcxz(toScale);
    asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Es());
    asm.Cmp(Reg.AL, '.');
    asm.Je(point);
    asm.Cmp(Reg.AL, '0');
    asm.Jb(expCheck);
    asm.Cmp(Reg.AL, '9');
    asm.Ja(expCheck);
    asm.Sub(Reg.AL, '0');
    asm.Xor(Reg.AH, Reg.AH);
    asm.Mov(Mem.Word(this._scratch), Reg.AX);
    asm.Fmul(Mem.Qword(asm.Lbl("rt_const_ten_m64")));
    asm.Fiadd(Mem.Word(this._scratch));
    asm.Cmp(Mem.Word(asm.Lbl("rt_st2")), (Imm)0);
    asm.Je(noFrac);
    asm.Add(Reg.DH, (Imm)1);
    asm.MarkLabel(noFrac);
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);
    asm.Jmp(digits);

    asm.MarkLabel(point);
    asm.Cmp(Mem.Word(asm.Lbl("rt_st2")), (Imm)0);
    asm.Jne(toScale);
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), 1);
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);
    asm.Jmp(digits);

    // E/e/D/d introduces a decimal exponent ("1E3", "1.5e-2", "1D20")
    asm.MarkLabel(expCheck);
    asm.Cmp(Reg.AL, 'E');
    asm.Je(exponent);
    asm.Cmp(Reg.AL, 'e');
    asm.Je(exponent);
    asm.Cmp(Reg.AL, 'D');
    asm.Je(exponent);
    asm.Cmp(Reg.AL, 'd');
    asm.Je(exponent);
    asm.Jmp(scale);

    asm.MarkLabel(exponent);
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);
    asm.Xor(Reg.BX, Reg.BX);                        // exponent magnitude
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), (Imm)0);   // reuse: exponent-negative flag
    asm.Jcxz(expApply);
    asm.Cmp(Mem.Byte(Reg.SI).Es(), (byte)'+');
    asm.Je(expSkipSign);
    asm.Cmp(Mem.Byte(Reg.SI).Es(), (byte)'-');
    asm.Jne(expDigits);
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), 1);
    asm.MarkLabel(expSkipSign);
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);
    asm.MarkLabel(expDigits);
    asm.Jcxz(expApply);
    asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Es());
    asm.Cmp(Reg.AL, '0');
    asm.Jb(expApply);
    asm.Cmp(Reg.AL, '9');
    asm.Ja(expApply);
    asm.Sub(Reg.AL, '0');
    asm.Xor(Reg.AH, Reg.AH);
    asm.Mov(Mem.Word(this._scratch, 2), Reg.AX);
    asm.Mov(Reg.AX, Reg.BX);                        // BX = BX*10 + digit
    asm.Shl(Reg.AX, 2);
    asm.Add(Reg.AX, Reg.BX);
    asm.Shl(Reg.AX, 1);
    asm.Add(Reg.AX, Mem.Word(this._scratch, 2));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);
    asm.Jmp(expDigits);

    asm.MarkLabel(expApply);
    asm.Mov(Reg.AX, Reg.BX);                        // AX = signed exponent - fraction digits
    asm.Cmp(Mem.Word(asm.Lbl("rt_st2")), (Imm)0);
    asm.Je(expPositive);
    asm.Neg(Reg.AX);
    asm.MarkLabel(expPositive);
    asm.Mov(Reg.BL, Reg.DH);
    asm.Xor(Reg.BH, Reg.BH);
    asm.Sub(Reg.AX, Reg.BX);
    asm.Jnz(expNonZero);
    asm.Jmp(applySign);
    asm.MarkLabel(expNonZero);
    asm.Jns(expUp);
    asm.Neg(Reg.AX);
    asm.MarkLabel(expDown);
    asm.Fdiv(Mem.Qword(asm.Lbl("rt_const_ten_m64")));
    asm.Dec(Reg.AX);
    asm.Jnz(expDown);
    asm.Jmp(applySign);
    asm.MarkLabel(expUp);
    asm.Fmul(Mem.Qword(asm.Lbl("rt_const_ten_m64")));
    asm.Dec(Reg.AX);
    asm.Jnz(expUp);
    asm.Jmp(applySign);

    // radix parsing follows source-literal rules: 16-bit window signed
    // (VAL("&HFFFF") = -1), wider values widen like literals (&H10000 = 65536)
    asm.MarkLabel(radix);
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);
    asm.Mov(Mem.Word(this._scratch, 2), (Imm)8);    // default: bare & is octal
    asm.Jcxz(radixFix);
    asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Es());
    asm.And(Reg.AL, 0xDF);                          // ASCII uppercase
    asm.Cmp(Reg.AL, 'H');
    asm.Jne(radixNotHex);
    asm.Mov(Mem.Word(this._scratch, 2), (Imm)16);
    asm.Jmp(radixBase);
    asm.MarkLabel(radixNotHex);
    asm.Cmp(Reg.AL, 'O');
    asm.Jne(radixNotOctal);
    asm.Jmp(radixBase);
    asm.MarkLabel(radixNotOctal);
    asm.Cmp(Reg.AL, 'B');
    asm.Jne(radixLoop);                             // bare &777: digit, keep base 8
    asm.Mov(Mem.Word(this._scratch, 2), (Imm)2);
    asm.MarkLabel(radixBase);
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);
    asm.MarkLabel(radixLoop);
    asm.Jcxz(radixFix);
    asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Es());
    asm.Cmp(Reg.AL, '0');
    asm.Jb(radixFix);
    asm.Cmp(Reg.AL, '9');
    asm.Jbe(radixDigit09);
    asm.And(Reg.AL, 0xDF);
    asm.Cmp(Reg.AL, 'A');
    asm.Jb(radixFix);
    asm.Cmp(Reg.AL, 'F');
    asm.Ja(radixFix);
    asm.Sub(Reg.AL, (byte)('A' - 10));
    asm.Jmp(radixGot);
    asm.MarkLabel(radixDigit09);
    asm.Sub(Reg.AL, '0');
    asm.MarkLabel(radixGot);
    asm.Xor(Reg.AH, Reg.AH);
    asm.Cmp(Reg.AX, Mem.Word(this._scratch, 2));
    asm.Jae(radixFix);                              // digit not valid in this base
    asm.Mov(Mem.Word(this._scratch), Reg.AX);
    asm.Fimul(Mem.Word(this._scratch, 2));
    asm.Fiadd(Mem.Word(this._scratch));
    asm.Inc(Reg.SI);
    asm.Dec(Reg.CX);
    asm.Jmp(radixLoop);

    asm.MarkLabel(radixFix);
    if (this.EffectiveDialect <= Dialect.Pb21) {
      // TB and PB 2.x wrap radix values to 16 bits (VAL("&H10000") = 0,
      // VAL("&HFFFF") = -1); the literal-style wider windows arrived with PB 3.x.
      // EffectiveDialect honours $COMPAT so a transpiled-to-pb35 program wraps the same way.
      asm.Fld(Mem.Qword(asm.Lbl("rt_const_65536")));
      asm.Fxch();
      asm.MarkLabel("rt_val_tbwrap");
      asm.Fprem();
      asm.FstswAx();
      asm.Test(Reg.AX, 0x0400);              // C2 set -> partial remainder, loop
      asm.Jnz(asm.Lbl("rt_val_tbwrap"));
      asm.Fstp(St.St1);                      // drop the 65536 divisor
    }
    asm.Fcom(Mem.Qword(asm.Lbl("rt_const_65536")));
    asm.FstswAx();
    asm.Sahf();
    asm.Jae(radixFix32);
    asm.Fcom(Mem.Qword(asm.Lbl("rt_const_32768")));
    asm.FstswAx();
    asm.Sahf();
    asm.Jb(applySign);
    asm.Fsub(Mem.Qword(asm.Lbl("rt_const_65536")));
    asm.Jmp(applySign);
    asm.MarkLabel(radixFix32);
    asm.Fcom(Mem.Qword(asm.Lbl("rt_const_2p32")));
    asm.FstswAx();
    asm.Sahf();
    asm.Jae(applySign);
    asm.Fcom(Mem.Qword(asm.Lbl("rt_const_2p31")));
    asm.FstswAx();
    asm.Sahf();
    asm.Jb(applySign);
    asm.Fsub(Mem.Qword(asm.Lbl("rt_const_2p32")));
    asm.Jmp(applySign);

    asm.MarkLabel(scale);
    asm.MarkLabel(scaleLoop);
    asm.Test(Reg.DH, Reg.DH);
    asm.Jz(applySign);
    asm.Fdiv(Mem.Qword(asm.Lbl("rt_const_ten_m64")));
    asm.Sub(Reg.DH, (Imm)1);
    asm.Jmp(scaleLoop);

    asm.MarkLabel(applySign);
    asm.Test(Reg.DL, Reg.DL);
    asm.Jz(finish);
    asm.Fchs();

    asm.MarkLabel(finish);
    asm.MarkLabel("rt_val_finish");                // and leaves through here
    asm.Pop(Reg.ES);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Call(this.StrFree);
    asm.Ret();
  }

  /// <summary>
  /// O0286 <c>rt_val_mem</c>: SI:DX = far bytes, CX = their count -> ST0, the VAL of exactly those bytes,
  /// without first copying them into a string the parse would free straight away. It parses through
  /// <c>rt_val</c>'s own body with a null handle pushed, so the shared exit releases nothing. A count
  /// above the <c>$STRING</c> cap takes the original path instead: <c>rt_strmem</c> raises the same
  /// "String too long" the copy would have raised, and a count of zero answers rt_val's null-handle 0.
  /// Its own section, and empty unless <see cref="EmitInPlaceValue"/> is set: an untrimmed (faithful)
  /// image carries every section, and a build the rewrite never touched must stay byte-identical.
  /// </summary>
  private void EmitValMem(Assembler asm) {
    if (!this.EmitInPlaceValue)
      return;
    var spaces = asm.Lbl("rt_val_spaces");
    var finish = asm.Lbl("rt_val_finish");
    var inPlace = asm.DefineLabel();
    var parse = asm.DefineLabel();
    asm.MarkLabel("rt_val_mem");
    asm.Cmp(Reg.CX, Mem.Word(asm.Lbl("rt_strmaxlen")));
    asm.Jbe(inPlace);
    asm.Call(this.StrMem);
    asm.Jmp(this.Val);

    asm.MarkLabel(inPlace);
    asm.Xor(Reg.AX, Reg.AX);                        // the handle the shared exit frees: none
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st2")), (Imm)0);   // seen-decimal-point flag
    asm.Fldz();
    asm.Test(Reg.CX, Reg.CX);
    asm.Jnz(parse);
    asm.Jmp(finish);
    asm.MarkLabel(parse);
    asm.Mov(Reg.ES, Reg.DX);
    asm.Xor(Reg.DX, Reg.DX);                        // DL=sign, DH=fraction digit count
    asm.Jmp(spaces);
  }

  private void EmitRadix(Assembler asm) {
    this.Radix = asm.MarkLabel("rt_radix");
    var digit = asm.DefineLabel();
    var isNumeral = asm.DefineLabel();
    var shift = asm.DefineLabel();
    var build = asm.DefineLabel();

    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Mov(Reg.SI, Imm.OffsetOf(this._numBuffer, 34));
    asm.Xor(Reg.DI, Reg.DI);                        // emitted digit count

    // genuine HEX$/OCT$/BIN$ render at a 16-bit width whenever the 32-bit value
    // fits in [-32768, 65535] - a small negative arrives sign-extended as
    // DX=FFFF with AX's high bit set, so fold the redundant FFFF away and let
    // the digit loop stop after the low word. (DX=0000 already renders 16-bit;
    // any other DX is a genuine 32-bit magnitude and is left intact.)
    var keep32 = asm.DefineLabel();
    asm.Cmp(Reg.DX, 0xFFFF);
    asm.Jne(keep32);
    asm.Cmp(Reg.AX, 0x8000);                        // unsigned: AX>=8000 => negative 16-bit
    asm.Jb(keep32);
    asm.Xor(Reg.DX, Reg.DX);
    asm.MarkLabel(keep32);

    asm.MarkLabel(digit);
    asm.Push(Reg.CX);
    asm.Mov(Reg.BX, 1);
    asm.Shl(Reg.BX, Reg.CL);
    asm.Dec(Reg.BX);
    asm.And(Reg.BX, Reg.AX);
    asm.Cmp(Reg.BL, (Imm)10);
    asm.Jb(isNumeral);
    asm.Add(Reg.BL, (Imm)7);
    asm.MarkLabel(isNumeral);
    asm.Add(Reg.BL, (Imm)'0');
    asm.Dec(Reg.SI);
    asm.Mov(Mem.Byte(Reg.SI), Reg.BL);
    asm.Inc(Reg.DI);
    asm.Mov(Reg.BX, Reg.CX);
    asm.And(Reg.BX, 0xFF);
    asm.MarkLabel(shift);
    asm.Shr(Reg.DX, 1);
    asm.Rcr(Reg.AX, 1);
    asm.Dec(Reg.BX);
    asm.Jnz(shift);
    asm.Pop(Reg.CX);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Or(Reg.BX, Reg.DX);
    asm.Jnz(digit);
    asm.Mov(Reg.BL, Reg.CH);
    asm.Xor(Reg.BH, Reg.BH);
    asm.Cmp(Reg.DI, Reg.BX);
    asm.Jb(digit);

    asm.MarkLabel(build);
    asm.Mov(Reg.CX, Reg.DI);
    asm.Mov(Reg.DX, Reg.DS);
    asm.Call(this.StrMem);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  /// <summary>STR$ via capture mode: routes the print formatters into rt_capbuf, strips the trailing space.</summary>
  private void EmitStrFromNumber(Assembler asm) {
    this.StrI16 = asm.MarkLabel("rt_str_i16");
    asm.Cwd();
    // falls through into rt_str_i32
    this.StrI32 = asm.MarkLabel("rt_str_i32");
    asm.Mov(Mem.Byte(asm.Lbl("rt_capmode")), (Imm)1);
    asm.Mov(Mem.Word(asm.Lbl("rt_caplen")), (Imm)0);
    asm.Call(this.PrintInt32);
    asm.Jmp(asm.Lbl("rt_str_cap"));

    this.StrF32 = asm.MarkLabel("rt_str_f32");
    asm.Mov(Mem.Byte(asm.Lbl("rt_capmode")), (Imm)1);
    asm.Mov(Mem.Word(asm.Lbl("rt_caplen")), (Imm)0);
    asm.Call(this.PrintSingle);
    asm.Jmp(asm.Lbl("rt_str_cap"));

    this.StrF64 = asm.MarkLabel("rt_str_f64");
    asm.Mov(Mem.Byte(asm.Lbl("rt_capmode")), (Imm)1);
    asm.Mov(Mem.Word(asm.Lbl("rt_caplen")), (Imm)0);
    asm.Call(this.PrintDouble);

    asm.MarkLabel("rt_str_cap");
    asm.Mov(Mem.Byte(asm.Lbl("rt_capmode")), (Imm)0);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_caplen")));
    asm.Dec(Reg.CX);                                // strip the PRINT trailing space
    asm.Mov(Reg.SI, Imm.OffsetOf(asm.Lbl("rt_capbuf")));
    asm.Mov(Reg.DX, Reg.DS);
    asm.Call(this.StrMem);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Ret();

    // The same formatter as STR$, but copy its bounded result to the supplied frame object.
    // DX:AX = number, BX:DI = destination, AX = length (at most eleven bytes).
    asm.MarkLabel("rt_str_i32_frame");
    asm.Mov(Mem.Byte(asm.Lbl("rt_capmode")), (Imm)1);
    asm.Mov(Mem.Word(asm.Lbl("rt_caplen")), (Imm)0);
    asm.Call(this.PrintInt32);
    asm.Mov(Mem.Byte(asm.Lbl("rt_capmode")), (Imm)0);
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_caplen")));
    asm.Dec(Reg.CX);
    asm.Mov(Reg.AX, Reg.CX);
    asm.Mov(Reg.SI, Imm.OffsetOf(asm.Lbl("rt_capbuf")));
    asm.Push(Reg.ES);
    asm.Push(Reg.BX);
    asm.Pop(Reg.ES);
    asm.Cld();
    asm.Rep();
    asm.Movsb();
    asm.Pop(Reg.ES);
    asm.Ret();
  }

  /// <summary>Formats into private storage whose block header retains physical capacity.</summary>
  private void EmitReuseIntegerString(Assembler asm) {
    var format = asm.DefineLabel();
    var grow = asm.DefineLabel();
    var copy = asm.DefineLabel();
    asm.MarkLabel("rt_str_reuse_i32");
    asm.Mov(Mem.Word(asm.Lbl("rt_caplen")), (Imm)0);
    asm.Jmp(format);
    // SI=literal bytes, DI=bounded literal length. Seed capture before formatting the number.
    asm.MarkLabel("rt_str_reuse_prefix_i32");
    asm.Mov(Mem.Word(asm.Lbl("rt_caplen")), Reg.DI);
    asm.Push(Reg.CX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Push(Reg.DS);
    asm.Pop(Reg.ES);
    asm.Mov(Reg.CX, Reg.DI);
    asm.Mov(Reg.DI, Imm.OffsetOf(asm.Lbl("rt_capbuf")));
    asm.Rep();
    asm.Movsb();
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.CX);
    asm.MarkLabel(format);
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, Reg.BX);
    asm.Mov(Reg.DX, Reg.CX);
    asm.Mov(Mem.Byte(asm.Lbl("rt_capmode")), (Imm)1);
    asm.Call(this.PrintInt32);
    asm.Mov(Mem.Byte(asm.Lbl("rt_capmode")), (Imm)0);
    asm.Pop(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_caplen")));
    asm.Dec(Reg.CX);
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(grow);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Cmp(Reg.CX, Mem.Word(Reg.DI, -2).Es());
    asm.Jbe(copy);
    asm.Call(this.StrFree);
    asm.MarkLabel(grow);
    asm.Call(this.StrAlloc);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.MarkLabel(copy);
    // Compaction walks the block header; ordinary readers see only the descriptor length.
    asm.Mov(this.Descriptor(Reg.BX, 2), Reg.CX);
    asm.Mov(Reg.SI, Imm.OffsetOf(asm.Lbl("rt_capbuf")));
    asm.Rep();
    asm.Movsb();
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  private void EmitStrPrint(Assembler asm) {
    this.StrPrint = asm.MarkLabel("rt_str_print");
    var ret = asm.DefineLabel();
    var bytes = asm.DefineLabel();
    var capture = asm.DefineLabel();
    var copy = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(ret);
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
    asm.Call(bytes);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Call(this.StrFree);
    asm.MarkLabel(ret);
    asm.Ret();

    // O0287's raw consumer supplies the segment explicitly; share the dynamic-string output path
    // (not the literal printer, which has different graphics handling). There is no handle to free.
    asm.MarkLabel("rt_str_print_frame");
    asm.Push(Reg.ES);
    asm.Push(Reg.DX);
    asm.Pop(Reg.ES);
    asm.Call(bytes);
    asm.Pop(Reg.ES);
    asm.Ret();

    asm.MarkLabel(bytes);
    asm.Jcxz(done);
    asm.Cmp(Mem.Byte(asm.Lbl("rt_capmode")), (Imm)0);
    asm.Jne(capture);
    asm.Mov(Reg.DX, Reg.SI);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_curout")));
    asm.Mov(Reg.AX, Reg.ES);
    asm.Push(Reg.DS);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Mov(Reg.AH, 0x40);
    asm.Int(0x21);
    asm.Pop(Reg.DS);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_colptr")));   // advance the ACTIVE column (screen or per-file)
    asm.Add(Mem.Word(Reg.BX), Reg.CX);
    asm.Jmp(done);
    asm.MarkLabel(capture);
    asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_caplen")));
    asm.Add(Mem.Word(asm.Lbl("rt_caplen")), Reg.CX);
    asm.Lea(Reg.DI, Mem.At(Reg.DI, asm.Lbl("rt_capbuf")));
    asm.MarkLabel(copy);
    asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Es());
    asm.Mov(Mem.Byte(Reg.DI), Reg.AL);
    asm.Inc(Reg.SI);
    asm.Inc(Reg.DI);
    asm.Loop(copy);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private void EmitStrAssign(Assembler asm) {
    this.StrAssign = asm.MarkLabel("rt_str_assign");
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    asm.Call(this.StrFree);
    asm.Pop(Reg.AX);
    asm.Mov(Mem.Word(Reg.BX), Reg.AX);
    asm.Ret();

    this.StrAssignEs = asm.MarkLabel("rt_str_assign_es");
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX).Es());
    asm.Call(this.StrFree);
    asm.Pop(Reg.AX);
    asm.Mov(Mem.Word(Reg.BX).Es(), Reg.AX);
    asm.Ret();
  }

  private void EmitStoreFixed(Assembler asm) {
    this.StoreFixed = asm.MarkLabel("rt_store_fixed");
    var copyDone = asm.DefineLabel();
    var padDone = asm.DefineLabel();
    var clamp = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.DS);
    asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.AX);
    asm.Mov(Reg.ES, Reg.DX);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.AX, this.Descriptor(Reg.BX, 2));
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
    asm.Cmp(Reg.AX, Reg.CX);
    asm.Jbe(clamp);
    asm.Mov(Reg.AX, Reg.CX);
    asm.MarkLabel(clamp);
    asm.Sub(Reg.CX, Reg.AX);                        // pad count
    asm.Push(Reg.CX);
    asm.Mov(Reg.CX, Reg.AX);
    asm.Jcxz(copyDone);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Push(Reg.DS);
    asm.Mov(Reg.DS, Reg.BX);
    this.EmitRepMovsbWidened(asm);
    asm.Pop(Reg.DS);
    asm.MarkLabel(copyDone);
    asm.Pop(Reg.CX);
    asm.Jcxz(padDone);
    asm.Mov(Reg.AL, ' ');
    asm.Rep();
    asm.Stosb();
    asm.MarkLabel(padDone);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(this.StrFree);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();
  }

  private void EmitMidSet(Assembler asm) {
    this.MidSet = asm.MarkLabel("rt_midset");
    var clamped = asm.DefineLabel();
    var fitsTarget = asm.DefineLabel();
    var fitsLimit = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.DX);   // replacement (freed at the end)
    asm.Mov(Mem.Word(asm.Lbl("rt_st1")), Reg.BX);   // length limit
    asm.Cmp(Reg.CX, 1);
    asm.Jge(clamped);
    asm.Mov(Reg.CX, 1);
    asm.MarkLabel(clamped);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(done);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.AX, this.Descriptor(Reg.BX, 2));    // target length
    asm.Mov(Reg.DI, this.Descriptor(Reg.BX));
    asm.Add(Reg.DI, Reg.CX);
    asm.Dec(Reg.DI);
    asm.Sub(Reg.AX, Reg.CX);
    asm.Js(done);
    asm.Inc(Reg.AX);                                // available room in the target
    asm.Mov(Reg.BX, Reg.DX);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));    // replacement length
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
    asm.Cmp(Reg.CX, Reg.AX);
    asm.Jbe(fitsTarget);
    asm.Mov(Reg.CX, Reg.AX);
    asm.MarkLabel(fitsTarget);
    asm.Cmp(Reg.CX, Mem.Word(asm.Lbl("rt_st1")));
    asm.Jbe(fitsLimit);
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_st1")));
    asm.MarkLabel(fitsLimit);
    asm.Jcxz(done);
    asm.Mov(Reg.BX, Reg.ES);
    asm.Push(Reg.DS);
    asm.Mov(Reg.DS, Reg.BX);
    asm.Rep();
    asm.Movsb();
    asm.Pop(Reg.DS);
    asm.MarkLabel(done);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
    asm.Call(this.StrFree);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();
  }
}
