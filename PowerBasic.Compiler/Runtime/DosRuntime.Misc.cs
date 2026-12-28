using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

/// <summary>
/// Console, keyboard, timing and conversion helpers. Conventions:
///   InKey:   -> AX=string handle ("" / 1 char / CHR$(0)+scan for extended keys)
///   Rnd:     -> ST0 = next SINGLE in [0,1) (xorshift-style LCG on rt_rndseed)
///   Timer:   -> ST0 = BIOS tick count / 18.2065 (seconds since midnight)
///   Cv:      AX=string handle (consumed), CX=byte count -> value bytes
///            zero-padded at rt_scratch
///   Locate:  AX=row, CX=column (1-based; 0 = keep current)
///   Cls:     clears the text screen via BIOS scroll, cursor home
///   Sound:   AX=frequency (Hz), DX=duration in BIOS ticks (PIT-programmed)
///   Delay:   ST0=seconds (popped) - busy-waits on the BIOS tick counter
/// </summary>
public sealed partial class DosRuntime {

  public Label InKey { get; private set; } = null!;
  public Label Rnd { get; private set; } = null!;
  public Label Timer { get; private set; } = null!;
  public Label Cv { get; private set; } = null!;
  public Label Locate { get; private set; } = null!;
  public Label Cls { get; private set; } = null!;
  public Label Sound { get; private set; } = null!;
  public Label Delay { get; private set; } = null!;

  /// <summary>SLEEP's blocking key read - see EmitMiscProcedures.</summary>
  public Label SleepKey { get; private set; } = null!;
  public Label ScreenMode { get; private set; } = null!;
  public Label Spc { get; private set; } = null!;
  public Label Tab { get; private set; } = null!;
  public Label UseFmt { get; private set; } = null!;
  public Label ReadData { get; private set; } = null!;

  private static void EmitEventKeyProcedures(Assembler asm, bool enhanced) {
    // Only inspect the BIOS queue head; leave unmatched keys for ordinary input.
    asm.MarkLabel(enhanced ? "rt_event_key_peek_enhanced" : "rt_event_key_peek");
    var none = asm.DefineLabel();
    asm.Mov(Reg.AH, (Imm)(enhanced ? 0x11 : 1));
    asm.Int(0x16);
    asm.Jz(none);
    int[] scanCodes = [0x3B, 0x3C, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x42,
      0x43, 0x44, 0x48, 0x4B, 0x4D, 0x50, 0x85, 0x86];
    for (var i = 0; i < (enhanced ? scanCodes.Length : 14); ++i) {
      var next = asm.DefineLabel();
      asm.Cmp(Reg.AX, scanCodes[i] << 8);
      if (enhanced && (i < 10 || i >= 14)) {
        // BIOS translates modified function keys to distinct scan/character words.
        var match = asm.DefineLabel();
        asm.Je(match);
        var shifted = i < 10 ? 0x54 + i : 0x87 + i - 14;
        var controlled = i < 10 ? 0x5E + i : 0x89 + i - 14;
        var alternate = i < 10 ? 0x68 + i : 0x8B + i - 14;
        asm.Cmp(Reg.AX, shifted << 8);
        asm.Je(match);
        asm.Cmp(Reg.AX, controlled << 8);
        asm.Je(match);
        asm.Cmp(Reg.AX, alternate << 8);
        asm.Jne(next);
        asm.MarkLabel(match);
      } else
        asm.Jne(next);
      asm.Mov(Reg.AX, i + 1);
      asm.Ret();
      asm.MarkLabel(next);
    }
    asm.MarkLabel(none);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Ret();

    asm.MarkLabel(enhanced ? "rt_event_key_take_enhanced" : "rt_event_key_take");
    asm.Mov(Reg.AH, (Imm)(enhanced ? 0x10 : 0));
    asm.Int(0x16);
    asm.Ret();
  }

  private void EmitCls(Assembler asm) {
    this.Cls = asm.MarkLabel("rt_cls");
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, 1);
    var defaultClear = asm.DefineLabel();
    asm.Cmp(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)0);
    asm.Jne(defaultClear);
    asm.Cmp(Mem.Byte(asm.Lbl("rt_text_view_active")), (Imm)0);
    asm.Je(defaultClear);
    asm.Mov(Reg.AX, 2);
    asm.MarkLabel(defaultClear);
    asm.Call(asm.Lbl("rt_cls_mode"));
    asm.Pop(Reg.AX);
    asm.Ret();
    asm.MarkLabel("rt_cls_mode");
    {
      var text = asm.DefineLabel();
      var invalid = asm.DefineLabel();
      var done = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Cmp(Reg.AX, (Imm)2);
      asm.Ja(invalid);
      asm.Mov(Reg.CX, Reg.AX);
      asm.Mov(Reg.AH, (Imm)0x0F);
      asm.Int(0x10);
      asm.And(Reg.AL, (Imm)0x7F);
      asm.Cmp(Reg.AL, (Imm)3);
      asm.Jbe(text);
      asm.Cmp(Reg.AL, (Imm)7);
      asm.Je(text);
      asm.Cmp(Reg.CX, (Imm)2);
      asm.Je(text);
      asm.Mov(Reg.AX, Reg.CX);
      asm.Call(asm.Lbl("rt_cls_graphics"));
      asm.Jmp(done);
      asm.MarkLabel(invalid);
      asm.Mov(Reg.AX, 5);
      asm.Call(this.Raise);
      asm.Jmp(done);
      asm.MarkLabel(text);
      asm.Mov(Reg.AX, Reg.CX);
      asm.Call(asm.Lbl("rt_console_clear"));
      asm.MarkLabel(done);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }
  }

  private void EmitColorFields(Assembler asm) {
    asm.MarkLabel("rt_color_fg");
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Mov(Reg.CX, 1);
    asm.Call(asm.Lbl("rt_color_fields"));
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Ret();

    // AX=foreground, DX=background, CX=presence bits.
    asm.MarkLabel("rt_color_fields");
    var text = asm.DefineLabel();
    var foregroundValid = asm.DefineLabel();
    var backgroundValid = asm.DefineLabel();
    var foregroundReady = asm.DefineLabel();
    var backgroundReady = asm.DefineLabel();
    var invalid = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.SI);
    asm.Mov(Reg.SI, Reg.AX); // BIOS AH=0F changes BH.
    asm.Mov(Reg.AH, (Imm)0x0F);
    asm.Int(0x10);
    asm.And(Reg.AL, (Imm)0x7F);
    asm.Cmp(Reg.AL, (Imm)3);
    asm.Jbe(text);
    asm.Cmp(Reg.AL, (Imm)7);
    asm.Je(text);
    // Keep existing foreground behavior in graphics modes.
    asm.Test(Reg.CX, (Imm)1);
    asm.Jz(done);
    foreach (var mode in new[] { 4, 5, 6, 0x11 }) {
      asm.Cmp(Reg.AL, (Imm)mode);
      asm.Je(done);
    }
    asm.Mov(Mem.Word(asm.Lbl("rt_fgcolor")), Reg.SI);
    asm.Jmp(done);

    asm.MarkLabel(text);
    asm.Test(Reg.CX, (Imm)1);
    asm.Jz(foregroundValid);
    asm.Cmp(Reg.SI, (Imm)31);
    asm.Ja(invalid);
    asm.MarkLabel(foregroundValid);
    asm.Test(Reg.CX, (Imm)2);
    asm.Jz(backgroundValid);
    asm.Cmp(Reg.DX, (Imm)7);
    asm.Ja(invalid);
    asm.MarkLabel(backgroundValid);
    asm.Mov(Reg.BL, Mem.Byte(asm.Lbl("rt_text_attr")));
    asm.Test(Reg.CX, (Imm)1);
    asm.Jz(foregroundReady);
    asm.Mov(Reg.AX, Reg.SI);
    asm.And(Reg.BL, (Imm)0x70); // retain background, replace ink and blink
    asm.And(Reg.AL, (Imm)0x0F);
    asm.Or(Reg.BL, Reg.AL);
    asm.Test(Reg.SI, (Imm)16);
    asm.Jz(foregroundReady);
    asm.Or(Reg.BL, (Imm)0x80);
    asm.MarkLabel(foregroundReady);
    asm.Test(Reg.CX, (Imm)2);
    asm.Jz(backgroundReady);
    asm.Mov(Reg.AL, Reg.DL);
    asm.Shl(Reg.AL, 4);
    asm.And(Reg.BL, (Imm)0x8F);
    asm.Or(Reg.BL, Reg.AL);
    asm.MarkLabel(backgroundReady);
    asm.Mov(Mem.Byte(asm.Lbl("rt_text_attr")), Reg.BL);
    asm.Mov(Mem.Byte(asm.Lbl("rt_text_color_explicit")), (Imm)1);
    asm.Mov(Mem.Word(asm.Lbl("rt_console_writer")), Imm.OffsetOf(asm.Lbl("rt_console_paged_print")));
    asm.Jmp(done);
    asm.MarkLabel(invalid);
    asm.Mov(Reg.AX, 5);
    asm.Call(asm.Lbl("rt_raise"));
    asm.MarkLabel(done);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();
  }

  private void EmitMiscProcedures(Assembler asm) {
    this.InKey = asm.MarkLabel("rt_inkey");
    {
      var none = asm.DefineLabel();
      var extended = asm.DefineLabel();
      var make = asm.DefineLabel();
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.Mov(Reg.AH, (Imm)1);
      asm.Int(0x16);
      asm.Jz(none);
      asm.Xor(Reg.AH, Reg.AH);
      asm.Int(0x16);
      asm.Test(Reg.AL, Reg.AL);
      asm.Jz(extended);
      asm.Mov(Mem.Byte(this._scratch), Reg.AL);
      asm.Mov(Reg.CX, 1);
      asm.Jmp(make);
      asm.MarkLabel(extended);
      asm.Mov(Mem.Byte(this._scratch), (Imm)0);
      asm.Mov(Mem.Byte(this._scratch, 1), Reg.AH);
      asm.Mov(Reg.CX, 2);
      asm.MarkLabel(make);
      asm.Mov(Reg.SI, Imm.OffsetOf(this._scratch));
      asm.Mov(Reg.DX, Reg.DS);
      asm.Call(this.StrMem);
      asm.Jmp(asm.Lbl("rt_inkey_done"));
      asm.MarkLabel(none);
      asm.Xor(Reg.AX, Reg.AX);
      asm.MarkLabel("rt_inkey_done");
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Ret();
    }

    EmitEventKeyProcedures(asm, enhanced: false);
    EmitEventKeyProcedures(asm, enhanced: true);

    // The status service leaves the byte in the receive buffer; timeout is not a ready event.
    asm.MarkLabel("rt_event_com_ready");
    {
      var none = asm.DefineLabel();
      asm.Mov(Reg.DX, Reg.AX);
      asm.Dec(Reg.DX);                       // BASIC ports are one-based; BIOS ports are zero-based
      asm.Mov(Reg.AX, 0x0300);
      asm.Int(0x14);
      asm.And(Reg.AX, 0x8100);
      asm.Cmp(Reg.AX, 0x0100);
      asm.Jne(none);
      asm.Mov(Reg.AX, 1);
      asm.Ret();
      asm.MarkLabel(none);
      asm.Xor(Reg.AX, Reg.AX);
      asm.Ret();
    }

    asm.MarkLabel("rt_event_pen_ready");
    {
      var none = asm.DefineLabel();
      asm.Mov(Reg.AX, 0x0400);
      asm.Int(0x10);
      asm.Cmp(Reg.AH, (Imm)1);
      asm.Jne(none);
      asm.Mov(Reg.AX, 1);
      asm.Ret();
      asm.MarkLabel(none);
      asm.Xor(Reg.AX, Reg.AX);
      asm.Ret();
    }

    // One BIOS sample returns all four active-low switches. Return active-high masks.
    asm.MarkLabel("rt_event_strig_mask");
    {
      var none = asm.DefineLabel();
      asm.Mov(Reg.AX, 0x8400);
      asm.Xor(Reg.DX, Reg.DX);
      asm.Int(0x15);
      asm.Jc(none);
      asm.And(Reg.AX, 0x00F0);
      asm.Xor(Reg.AX, (Imm)0x00F0);
      asm.Ret();
      asm.MarkLabel(none);
      asm.Xor(Reg.AX, Reg.AX);
      asm.Ret();
    }

    // The signaler may run with a foreign DS. The word lives in CS, and XCHG consumes it
    // atomically with respect to a signal arriving from an interrupt.
    var userEvent = asm.DefineLabel();
    asm.MarkLabel("SetUevent");
    asm.MarkLabel("rt_event_uevent_signal");
    asm.Mov(Mem.Word(userEvent).Cs(), (Imm)1);
    asm.Ret();
    asm.MarkLabel("rt_event_uevent_take");
    asm.Xor(Reg.AX, Reg.AX);
    asm.Xchg(Reg.AX, Mem.Word(userEvent).Cs());
    asm.Ret();
    asm.MarkLabel(userEvent);
    asm.Dw(0);

    this.Rnd = asm.MarkLabel("rt_rnd");
    {
      // seed = seed * 1103515245 + 12345; mantissa = high 15 bits / 32768
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_rndseed")));
      asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_rndseed"), 2));
      asm.Mov(Reg.BX, unchecked((int)(1103515245 & 0xFFFF)));
      asm.Mov(Reg.CX, unchecked((int)((1103515245 >> 16) & 0xFFFF)));
      asm.Call(this.LongMul);
      asm.Add(Reg.AX, 12345);
      asm.Adc(Reg.DX, (Imm)0);
      asm.Mov(Mem.Word(asm.Lbl("rt_rndseed")), Reg.AX);
      asm.Mov(Mem.Word(asm.Lbl("rt_rndseed"), 2), Reg.DX);
      asm.And(Reg.DX, 0x7FFF);
      asm.Mov(Mem.Word(this._scratch), Reg.DX);
      asm.Fild(Mem.Word(this._scratch));
      asm.Fdiv(Mem.Qword(asm.Lbl("rt_const_32768")));
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    this.Timer = asm.MarkLabel("rt_timer");
    {
      asm.Push(Reg.AX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Xor(Reg.AH, Reg.AH);
      asm.Int(0x1A);                       // CX:DX = ticks since midnight
      asm.Mov(Mem.Word(this._scratch), Reg.DX);
      asm.Mov(Mem.Word(this._scratch, 2), Reg.CX);
      asm.Fild(Mem.Dword(this._scratch));
      asm.Fdiv(Mem.Qword(asm.Lbl("rt_const_tickrate")));
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    this.Cv = asm.MarkLabel("rt_cv");
    {
      // AX=handle (consumed), CX=count -> bytes at rt_scratch (zero padded)
      var copy = asm.DefineLabel();
      var pad = asm.DefineLabel();
      var fill = asm.DefineLabel();
      var done = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.Push(Reg.DI);
      asm.Push(Reg.ES);
      asm.Mov(Reg.DI, Imm.OffsetOf(this._scratch));
      asm.Mov(Reg.BX, Reg.AX);
      asm.Shl(Reg.BX, 1);
      asm.Shl(Reg.BX, 1);
      asm.Mov(Reg.SI, this.Descriptor(Reg.BX));        // data offset
      asm.Mov(Reg.DX, this.Descriptor(Reg.BX, 2));     // length
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
      asm.MarkLabel(copy);
      asm.Jcxz(done);
      asm.Test(Reg.DX, Reg.DX);
      asm.Jz(pad);
      asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Es());
      asm.Mov(Mem.Byte(Reg.DI), Reg.AL);
      asm.Inc(Reg.SI);
      asm.Inc(Reg.DI);
      asm.Dec(Reg.DX);
      asm.Dec(Reg.CX);
      asm.Jmp(copy);
      asm.MarkLabel(pad);
      asm.Jcxz(done);
      asm.MarkLabel(fill);
      asm.Mov(Mem.Byte(Reg.DI), (Imm)0);
      asm.Inc(Reg.DI);
      asm.Loop(fill);
      asm.MarkLabel(done);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.DI);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Call(this.StrFree);
      asm.Ret();
    }

    this.Locate = asm.MarkLabel("rt_locate");
    {
      var keepRow = asm.DefineLabel();
      var keepCol = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.AX);
      asm.Mov(Mem.Word(asm.Lbl("rt_st1")), Reg.CX);
      asm.Mov(Reg.AH, (Imm)3);
      asm.Mov(Reg.BH, Mem.Byte(asm.Lbl("rt_graphics_page")));
      asm.Int(0x10);                       // DH=row, DL=column (current)
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st0")));
      asm.Test(Reg.AX, Reg.AX);
      asm.Jz(keepRow);
      asm.Dec(Reg.AX);
      asm.Mov(Reg.DH, Reg.AL);
      asm.MarkLabel(keepRow);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st1")));
      asm.Test(Reg.AX, Reg.AX);
      asm.Jz(keepCol);
      asm.Dec(Reg.AX);
      asm.Mov(Reg.DL, Reg.AL);
      asm.Mov(Mem.Word(asm.Lbl("rt_col")), Reg.AX);  // POS(0) follows the LOCATE column (0-based)
      asm.MarkLabel(keepCol);
      asm.Mov(Reg.AH, (Imm)2);
      asm.Mov(Reg.BH, Mem.Byte(asm.Lbl("rt_graphics_page")));
      asm.Int(0x10);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    this.Sound = asm.MarkLabel("rt_sound");
    {
      // AX=frequency, DX=duration in ticks: PIT channel 2 + speaker gate
      var wait = asm.DefineLabel();
      var off = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.Mov(Reg.SI, Reg.DX);             // duration
      asm.Mov(Reg.BX, Reg.AX);             // frequency
      asm.Test(Reg.BX, Reg.BX);
      asm.Jz(off);
      asm.Mov(Reg.AL, (Imm)0xB6);
      asm.Out(0x43, Reg.AL);
      asm.Mov(Reg.DX, 0x0012);             // 1193180 / freq
      asm.Mov(Reg.AX, 0x3540);
      asm.Div(Reg.BX);
      asm.Out(0x42, Reg.AL);
      asm.Mov(Reg.AL, Reg.AH);
      asm.Out(0x42, Reg.AL);
      asm.In(Reg.AL, 0x61);
      asm.Or(Reg.AL, (Imm)3);
      asm.Out(0x61, Reg.AL);
      asm.MarkLabel(off);
      // busy wait SI ticks
      asm.Xor(Reg.AH, Reg.AH);
      asm.Int(0x1A);
      asm.Mov(Reg.CX, Reg.DX);             // start tick (low word is enough)
      asm.MarkLabel(wait);
      asm.Test(Reg.SI, Reg.SI);
      asm.Jz(asm.Lbl("rt_sound_off"));
      asm.Xor(Reg.AH, Reg.AH);
      asm.Int(0x1A);
      asm.Sub(Reg.DX, Reg.CX);
      asm.Cmp(Reg.DX, Reg.SI);
      asm.Jb(wait);
      asm.MarkLabel("rt_sound_off");
      asm.In(Reg.AL, 0x61);
      asm.And(Reg.AL, (Imm)0xFC);
      asm.Out(0x61, Reg.AL);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    this.Delay = asm.MarkLabel("rt_delay");
    {
      // ST0 = seconds (popped); busy-wait on the BIOS tick counter
      var wait = asm.DefineLabel();
      var done = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Fmul(Mem.Qword(asm.Lbl("rt_const_tickrate")));
      asm.Fistp(Mem.Word(this._scratch));
      asm.Mov(Reg.BX, Mem.Word(this._scratch));   // tick budget
      asm.Xor(Reg.AH, Reg.AH);
      asm.Int(0x1A);
      asm.Mov(Reg.CX, Reg.DX);                    // start
      asm.MarkLabel(wait);
      asm.Test(Reg.BX, Reg.BX);
      asm.Jz(done);
      asm.Xor(Reg.AH, Reg.AH);
      asm.Int(0x1A);
      asm.Sub(Reg.DX, Reg.CX);
      asm.Cmp(Reg.DX, Reg.BX);
      asm.Jb(wait);
      asm.MarkLabel(done);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    // SLEEP with no count, or a count of zero: block until a key is pressed, and CONSUME it.
    //
    // rt_instat only peeks and rt_inkey answers with a string handle, so neither is this: spinning on
    // the first would leave the key in the buffer for a later INKEY$ to find, and the second would
    // allocate and leak a handle on every SLEEP. The read itself is two instructions, which is why the
    // direct emitter writes them inline; the routed path has no way to spell an INT, so they need a
    // name. Nothing else changes - the reachability trimmer drops the section for a program that never
    // sleeps.
    this.SleepKey = asm.MarkLabel("rt_sleepkey");
    {
      asm.Push(Reg.AX);
      asm.Xor(Reg.AH, Reg.AH);                    // BIOS blocking read
      asm.Int(0x16);
      asm.Pop(Reg.AX);
      asm.Ret();
    }
  }

  /// <summary>PCOPY: one text-mode video page copied over another.</summary>
  public Label PCopy { get; private set; } = null!;

  /// <summary>
  /// <c>PCOPY source, destination</c> - one text page over another.
  ///
  /// A text page is 4096 bytes at B800, of which 80x25x2 = 4000 are on screen and the rest is the
  /// slack that makes the page start on a round boundary. The whole 4096 is copied: that is what
  /// "copy the page" means, and the visible result is the same either way.
  ///
  /// Both segments are B800, so DS moves there for the duration and comes back afterwards - the
  /// string heap and every runtime cell live through DS and would be unreachable meanwhile.
  /// Graphics modes instead copy physical pixels through explicit BIOS page arguments.
  /// </summary>
  private void EmitPCopy(Assembler asm) {
    this.PCopy = asm.MarkLabel("rt_pcopy");
    var invalid = asm.DefineLabel();
    var graphics = asm.DefineLabel();
    var row = asm.DefineLabel();
    var column = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.DS);
    asm.Push(Reg.ES);
    EmitGraphicsPageLimit(asm);
    asm.Cmp(Reg.AX, Reg.CX);
    asm.Ja(invalid);
    asm.Cmp(Reg.DX, Reg.CX);
    asm.Ja(invalid);
    asm.Cmp(Reg.AX, Reg.DX);
    asm.Je(done);
    asm.Mov(Reg.SI, Reg.AX);
    asm.Mov(Reg.DI, Reg.DX);
    asm.Call(asm.Lbl("rt_graphics_mode"));
    asm.Cmp(Reg.AL, (Imm)3);
    asm.Jne(graphics);

    asm.Cld();
    asm.Mov(Reg.CL, (Imm)12);
    asm.Shl(Reg.SI, Reg.CL);
    asm.Shl(Reg.DI, Reg.CL);
    asm.Mov(Reg.AX, 0xB800);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Mov(Reg.ES, Reg.AX);
    asm.Mov(Reg.CX, (Imm)2048);
    asm.Rep();
    asm.Movsw();
    asm.Jmp(done);

    // BIOS pixel services operate on explicit pages, independently of VIEW.
    asm.MarkLabel(graphics);
    EmitGraphicsDimensions(asm);
    asm.Mov(Mem.Word(asm.Lbl("rt_pc_width")), Reg.CX);
    asm.Mov(Mem.Word(asm.Lbl("rt_pc_height")), Reg.DX);
    asm.Xor(Reg.DX, Reg.DX);
    asm.MarkLabel(row);
    asm.Xor(Reg.CX, Reg.CX);
    asm.MarkLabel(column);
    asm.Mov(Reg.BX, Reg.SI);
    asm.Mov(Reg.BH, Reg.BL);
    asm.Mov(Reg.AH, (Imm)0x0D);
    asm.Int(0x10);
    asm.Mov(Reg.BX, Reg.DI);
    asm.Mov(Reg.BH, Reg.BL);
    asm.Mov(Reg.AH, (Imm)0x0C);
    asm.Int(0x10);
    asm.Inc(Reg.CX);
    asm.Cmp(Reg.CX, Mem.Word(asm.Lbl("rt_pc_width")));
    asm.Jb(column);
    asm.Inc(Reg.DX);
    asm.Cmp(Reg.DX, Mem.Word(asm.Lbl("rt_pc_height")));
    asm.Jb(row);
    asm.Jmp(done);
    asm.MarkLabel(invalid);
    asm.Mov(Reg.AX, 5);
    asm.Call(this.Raise);
    asm.MarkLabel(done);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DS);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();
    asm.MarkLabel("rt_pc_width");
    asm.Dw(0);
    asm.MarkLabel("rt_pc_height");
    asm.Dw(0);
  }

  private static void EmitGraphicsClear(Assembler asm) {
    asm.MarkLabel("rt_cls_graphics"); // AX = 0 full active page, 1 current viewport.
    var full = asm.DefineLabel();
    var ready = asm.DefineLabel();
    var row = asm.DefineLabel();
    var column = asm.DefineLabel();
    asm.Cmp(Reg.AX, (Imm)0);
    asm.Je(full);
    asm.Cmp(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)0);
    asm.Je(full);
    foreach (var (source, offset, target) in new[] {
      ("rt_view_left", "rt_view_x", "rt_clear_left"),
      ("rt_view_right", "rt_view_x", "rt_clear_right"),
      ("rt_view_top", "rt_view_y", "rt_clear_top"),
      ("rt_view_bottom", "rt_view_y", "rt_clear_bottom"),
    }) {
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(source)));
      asm.Add(Reg.AX, Mem.Word(asm.Lbl(offset)));
      asm.Mov(Mem.Word(asm.Lbl(target)), Reg.AX);
    }
    asm.Jmp(ready);
    asm.MarkLabel(full);
    EmitGraphicsDimensions(asm);
    asm.Dec(Reg.CX);
    asm.Dec(Reg.DX);
    asm.Mov(Mem.Word(asm.Lbl("rt_clear_left")), (Imm)0);
    asm.Mov(Mem.Word(asm.Lbl("rt_clear_top")), (Imm)0);
    asm.Mov(Mem.Word(asm.Lbl("rt_clear_right")), Reg.CX);
    asm.Mov(Mem.Word(asm.Lbl("rt_clear_bottom")), Reg.DX);
    asm.MarkLabel(ready);
    asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_clear_top")));
    asm.MarkLabel(row);
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_clear_left")));
    asm.MarkLabel(column);
    asm.Mov(Reg.BH, Mem.Byte(asm.Lbl("rt_graphics_page")));
    asm.Mov(Reg.AX, 0x0C00);
    asm.Int(0x10);
    asm.Inc(Reg.CX);
    asm.Cmp(Reg.CX, Mem.Word(asm.Lbl("rt_clear_right")));
    asm.Jbe(column);
    asm.Inc(Reg.DX);
    asm.Cmp(Reg.DX, Mem.Word(asm.Lbl("rt_clear_bottom")));
    asm.Jbe(row);
    asm.Ret();
    foreach (var cell in new[] { "rt_clear_left", "rt_clear_top", "rt_clear_right", "rt_clear_bottom" }) {
      asm.MarkLabel(cell);
      asm.Dw(0);
    }
  }

  public Label Pset { get; private set; } = null!;
  public Label Point { get; private set; } = null!;

  /// <summary>Mode-aware pixel primitives with direct packed access for mode 13h and a BIOS fallback.</summary>
  private void EmitPixelProcedures(Assembler asm) {
    EmitGraphicsMode(asm);
    this.EmitSetPixel(asm);
    EmitPackedPixelWriter(asm);
    this.EmitReadPixel(asm);
  }

  private void EmitScreenMode(Assembler asm) {
    this.ScreenMode = asm.MarkLabel("rt_screenmode");
    {
      // AX = PB SCREEN number -> BIOS video mode (QB-compatible mapping)
      var set = asm.DefineLabel();
      var mapped = asm.DefineLabel();
      var done = asm.DefineLabel();
      void Map(int pb, int bios) {
        var next = asm.DefineLabel();
        asm.Cmp(Reg.AX, pb);
        asm.Jne(next);
        asm.Mov(Reg.AX, bios);
        asm.Jmp(mapped);
        asm.MarkLabel(next);
      }
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.Mov(Reg.SI, Reg.AX);              // keep the PB SCREEN number across INT 10h AH=0Fh (which clobbers BH)
      Map(0, 0x03);
      Map(1, 0x04);
      Map(2, 0x06);
      Map(7, 0x0D);
      Map(8, 0x0E);
      Map(9, 0x10);
      Map(11, 0x11);
      Map(12, 0x12);
      Map(13, 0x13);
      asm.Jmp(set); // Keep the existing forwarding behavior for unmapped requests.
      asm.MarkLabel(mapped);
      // A same-mode SCREEN is a no-op, not a BIOS reset that erases video memory.
      // Read hardware state rather than caching it: inline assembly can change modes too.
      asm.Mov(Reg.DL, Reg.AL);
      asm.Mov(Reg.AH, (Imm)0x0F);
      asm.Int(0x10);
      asm.And(Reg.AL, (Imm)0x7F);
      asm.Cmp(Reg.AL, Reg.DL);
      asm.Je(done);
      asm.Mov(Reg.AL, Reg.DL);
      asm.MarkLabel(set);
      asm.Xor(Reg.AH, Reg.AH);
      asm.Int(0x10);
      asm.Mov(Mem.Byte(asm.Lbl("rt_graphics_page")), (Imm)0);
      asm.Mov(Mem.Byte(asm.Lbl("rt_page_explicit")), (Imm)0);
      asm.Mov(Mem.Byte(asm.Lbl("rt_text_view_active")), (Imm)0);
      asm.Mov(Mem.Byte(asm.Lbl("rt_text_attr")), (Imm)7);
      asm.Mov(Mem.Byte(asm.Lbl("rt_text_color_explicit")), (Imm)0);
      asm.Mov(Mem.Word(asm.Lbl("rt_console_writer")), (Imm)0);
      asm.Mov(Mem.Byte(asm.Lbl("rt_window_active")), (Imm)0);

      // QuickBASIC establishes a mode-specific default foreground whenever SCREEN changes mode.
      // Keep the VGA modes we accelerate exact; the older CGA/mono values preserve the documented
      // defaults instead of accidentally inheriting the previous mode's COLOR.
      var fgReady = asm.DefineLabel();
      var fgNotText = asm.DefineLabel();
      var fgNotCga1 = asm.DefineLabel();
      var fgNotCga2 = asm.DefineLabel();
      var fgNotMono = asm.DefineLabel();
      asm.Mov(Reg.AX, 15);
      asm.Cmp(Reg.SI, 0);
      asm.Jne(fgNotText);
      asm.Mov(Reg.AX, 7);
      asm.Jmp(fgReady);
      asm.MarkLabel(fgNotText);
      asm.Cmp(Reg.SI, 1);
      asm.Jne(fgNotCga1);
      asm.Mov(Reg.AX, 3);
      asm.Jmp(fgReady);
      asm.MarkLabel(fgNotCga1);
      asm.Cmp(Reg.SI, 2);
      asm.Jne(fgNotCga2);
      asm.Mov(Reg.AX, 1);
      asm.Jmp(fgReady);
      asm.MarkLabel(fgNotCga2);
      asm.Cmp(Reg.SI, 11);
      asm.Jne(fgNotMono);
      asm.Mov(Reg.AX, 1);
      asm.MarkLabel(fgNotMono);
      asm.MarkLabel(fgReady);
      asm.Mov(Mem.Word(asm.Lbl("rt_fgcolor")), Reg.AX);

      asm.MarkLabel(done);
      asm.Mov(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)0);
      asm.Mov(Mem.Word(asm.Lbl("rt_window_draw_pending")), (Imm)0);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

  }

  private void EmitMiscProcedures2(Assembler asm) {
    this.Spc = asm.MarkLabel("rt_spc");
    {
      // CX = space count (chunks of the 16-space constant)
      var loop = asm.DefineLabel();
      var done = asm.DefineLabel();
      var chunk = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.MarkLabel(loop);
      asm.Jcxz(done);
      asm.Mov(Reg.DX, Reg.CX);            // DX = remaining
      asm.Cmp(Reg.DX, 16);
      asm.Jbe(chunk);
      asm.Mov(Reg.DX, 16);
      asm.MarkLabel(chunk);
      asm.Sub(Reg.CX, Reg.DX);
      asm.Push(Reg.CX);
      asm.Mov(Reg.CX, Reg.DX);
      asm.Mov(Reg.SI, Imm.OffsetOf(asm.Lbl("rt_spaces")));
      asm.Call(this.PrintStr);
      asm.Pop(Reg.CX);
      asm.Jmp(loop);
      asm.MarkLabel(done);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    this.Tab = asm.MarkLabel("rt_tab");
    {
      // CX = 1-based target column; anything outside 1 to 256 is column 1. A column already passed
      // starts a new line first, as PBC 3.50 does (#1004).
      var inRange = asm.DefineLabel();
      var pad = asm.DefineLabel();
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Dec(Reg.CX);
      asm.Test(Reg.CH, Reg.CH);
      asm.Jz(inRange);
      asm.Xor(Reg.CX, Reg.CX);
      asm.MarkLabel(inRange);
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_colptr")));   // the ACTIVE column (screen or per-file)
      asm.Cmp(Mem.Word(Reg.BX), Reg.CX);
      asm.Jbe(pad);
      asm.Call(this.PrintNewLine);                       // leaves the column at 0
      asm.MarkLabel(pad);
      asm.Sub(Reg.CX, Mem.Word(Reg.BX));
      asm.Call(this.Spc);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Ret();
    }

    this.UseFmt = asm.MarkLabel("rt_usefmt");
    {
      // DX:AX = scaled value, CH = field width (chars incl. point), CL = decimals.
      // Renders right-aligned fixed-point text and prints it.
      var positive = asm.DefineLabel();
      var digitLoop = asm.DefineLabel();
      var padZero = asm.DefineLabel();
      var zeroDone = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.Push(Reg.DI);
      asm.Mov(Mem.Word(asm.Lbl("rt_st0")), Reg.CX);   // CL=decimals, CH=width
      asm.Xor(Reg.DI, Reg.DI);                        // sign flag
      asm.Test(Reg.DX, Reg.DX);
      asm.Jns(positive);
      asm.Mov(Reg.DI, 1);
      asm.Not(Reg.DX);
      asm.Neg(Reg.AX);
      asm.Sbb(Reg.DX, -1);
      asm.MarkLabel(positive);
      asm.Mov(Reg.SI, Imm.OffsetOf(this._numBuffer, 34));
      asm.Mov(Reg.CX, 10);
      asm.MarkLabel(digitLoop);
      asm.Mov(Reg.BX, Reg.AX);
      asm.Mov(Reg.AX, Reg.DX);
      asm.Xor(Reg.DX, Reg.DX);
      asm.Div(Reg.CX);
      asm.Xchg(Reg.AX, Reg.BX);
      asm.Div(Reg.CX);
      asm.Add(Reg.DX, '0');
      asm.Dec(Reg.SI);
      asm.Mov(Mem.Byte(Reg.SI), Reg.DL);
      asm.Mov(Reg.DX, Reg.BX);
      asm.Mov(Reg.BX, Reg.AX);
      asm.Or(Reg.BX, Reg.DX);
      asm.Jnz(digitLoop);
      // pad with zeros until count > decimals (so "0.05" renders fully)
      asm.MarkLabel(padZero);
      asm.Mov(Reg.AX, Imm.OffsetOf(this._numBuffer, 34));
      asm.Sub(Reg.AX, Reg.SI);                        // AX = digit count
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_st0")));
      asm.And(Reg.BX, 0x7F);                          // decimals (bit 7 = grouping flag)
      asm.Cmp(Reg.AX, Reg.BX);
      asm.Jg(zeroDone);
      asm.Dec(Reg.SI);
      asm.Mov(Mem.Byte(Reg.SI), '0');
      asm.Jmp(padZero);
      asm.MarkLabel(zeroDone);
      // AX = digit count, BX = decimals, SI = first digit, DI = sign
      asm.Call(asm.Lbl("rt_usefmt_out"));
      asm.Pop(Reg.DI);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    asm.MarkLabel("rt_usefmt_out");
    {
      // print: left padding to width, '-', integer digits (with optional
      // thousands separators), '.', decimal digits.
      //   AX = digit count, BX = decimals, SI = first digit, DI = sign,
      //   rt_st0: CH = width, CL bit7 = grouping, CL bits0..6 = decimals
      var noSign = asm.DefineLabel();
      var noFrac = asm.DefineLabel();
      var noCommas = asm.DefineLabel();
      var plainInt = asm.DefineLabel();
      var intDone = asm.DefineLabel();

      asm.Mov(Mem.Word(asm.Lbl("rt_st1")), Reg.AX);   // total digits
      asm.Mov(Reg.DX, Reg.AX);
      asm.Sub(Reg.DX, Reg.BX);
      asm.Mov(Mem.Word(asm.Lbl("rt_st2")), Reg.DX);   // integer digits

      // comma count = grouping ? (intdigits - 1) / 3 : 0
      asm.Xor(Reg.CX, Reg.CX);
      asm.Test(Mem.Byte(asm.Lbl("rt_st0")), (Imm)0x80);
      asm.Jz(noCommas);
      asm.Mov(Reg.AX, Reg.DX);
      asm.Dec(Reg.AX);
      asm.Js(noCommas);
      asm.Push(Reg.BX);
      asm.Push(Reg.DX);
      asm.Xor(Reg.DX, Reg.DX);
      asm.Mov(Reg.BX, 3);
      asm.Div(Reg.BX);
      asm.Mov(Reg.CX, Reg.AX);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.BX);
      asm.MarkLabel(noCommas);
      asm.Mov(Mem.Word(asm.Lbl("rt_st3")), Reg.CX);   // commas

      // printed length = digits + commas + sign + (decimals ? 1 : 0)
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_st1")));
      asm.Add(Reg.AX, Reg.CX);
      asm.Add(Reg.AX, Reg.DI);
      asm.Test(Reg.BX, Reg.BX);
      asm.Jz(asm.Lbl("rt_uf_nopoint"));
      asm.Inc(Reg.AX);
      asm.MarkLabel("rt_uf_nopoint");

      // padding = width - printed length
      asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_st0")));
      asm.Mov(Reg.DL, Reg.DH);
      asm.Xor(Reg.DH, Reg.DH);
      asm.Sub(Reg.DX, Reg.AX);
      asm.Mov(Reg.CX, Reg.DX);
      asm.Cmp(Reg.CX, (Imm)0);
      asm.Jle(asm.Lbl("rt_uf_sign"));
      asm.Call(this.Spc);
      asm.MarkLabel("rt_uf_sign");
      asm.Test(Reg.DI, Reg.DI);
      asm.Jz(noSign);
      asm.Push(Reg.SI);
      asm.Mov(Mem.Byte(this._scratch), '-');
      asm.Mov(Reg.SI, Imm.OffsetOf(this._scratch));
      asm.Mov(Reg.CX, 1);
      asm.Call(this.PrintStr);
      asm.Pop(Reg.SI);
      asm.MarkLabel(noSign);

      // integer digits
      asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_st2")));   // remaining integer digits
      asm.Cmp(Mem.Word(asm.Lbl("rt_st3")), (Imm)0);
      asm.Je(plainInt);
      // grouped: lead chunk = ((intdigits - 1) mod 3) + 1, then ",ddd" chunks
      asm.Push(Reg.BX);
      asm.Mov(Reg.AX, Reg.DX);
      asm.Dec(Reg.AX);
      asm.Push(Reg.DX);
      asm.Xor(Reg.DX, Reg.DX);
      asm.Mov(Reg.BX, 3);
      asm.Div(Reg.BX);
      asm.Mov(Reg.CX, Reg.DX);
      asm.Inc(Reg.CX);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.BX);
      asm.MarkLabel("rt_uf_group");
      asm.Call(this.PrintStr);
      asm.Add(Reg.SI, Reg.CX);
      asm.Sub(Reg.DX, Reg.CX);
      asm.Jz(intDone);
      asm.Push(Reg.SI);
      asm.Mov(Mem.Byte(this._scratch), ',');
      asm.Mov(Reg.SI, Imm.OffsetOf(this._scratch));
      asm.Mov(Reg.CX, 1);
      asm.Call(this.PrintStr);
      asm.Pop(Reg.SI);
      asm.Mov(Reg.CX, 3);
      asm.Jmp(asm.Lbl("rt_uf_group"));

      asm.MarkLabel(plainInt);
      asm.Mov(Reg.CX, Reg.DX);
      asm.Call(this.PrintStr);
      asm.Add(Reg.SI, Reg.CX);
      asm.MarkLabel(intDone);

      asm.Test(Reg.BX, Reg.BX);
      asm.Jz(noFrac);
      asm.Push(Reg.SI);
      asm.Mov(Mem.Byte(this._scratch), '.');
      asm.Mov(Reg.SI, Imm.OffsetOf(this._scratch));
      asm.Mov(Reg.CX, 1);
      asm.Call(this.PrintStr);
      asm.Pop(Reg.SI);
      asm.Mov(Reg.CX, Reg.BX);
      asm.Call(this.PrintStr);
      asm.MarkLabel(noFrac);
      asm.Ret();
    }

    this.ReadData = asm.MarkLabel("rt_readdata");
    {
      var outOfData = asm.DefineLabel();
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_dataptr")));
      asm.Cmp(Reg.BX, Imm.OffsetOf(asm.Lbl("rt_dataend")));
      asm.Jae(outOfData);
      asm.Mov(Reg.CX, Mem.Word(Reg.BX));
      asm.Lea(Reg.SI, Mem.At(Reg.BX, 2));
      asm.Add(Reg.BX, 2);
      asm.Add(Reg.BX, Reg.CX);
      asm.Mov(Mem.Word(asm.Lbl("rt_dataptr")), Reg.BX);
      asm.Mov(Reg.DX, Reg.DS);
      asm.Call(this.StrMem);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Ret();
      asm.MarkLabel(outOfData);
      asm.Mov(Reg.AX, 4);                  // PB error 4: out of data
      asm.Jmp(asm.Lbl("rt_raise"));
    }
  }

  private void EmitMiscData(Assembler asm) {
    asm.Align(2);
    asm.MarkLabel("rt_rndseed");
    asm.Dd(0x12345678u);
  }

  private void EmitMiscConstants(Assembler asm) {
    asm.Align(2);
    asm.MarkLabel("rt_const_tickrate");
    asm.Dq(18.2065);
    asm.MarkLabel("rt_const_32768");
    asm.Dq(32768.0);
  }
}
