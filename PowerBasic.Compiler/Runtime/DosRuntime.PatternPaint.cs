using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  // CX = maximum palette attribute, or FFFFh for an unsupported mode.
  private static void EmitPaintPaletteLimit(Assembler asm) {
    var done = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Call(asm.Lbl("rt_graphics_mode"));
    asm.And(Reg.AL, (Imm)0x7F);
    foreach (var (mode, maximum) in new[] {
      (4, 3), (5, 3), (6, 1), (0x0D, 15), (0x0E, 15),
      (0x10, 15), (0x11, 1), (0x12, 15), (0x13, 255),
    }) {
      var next = asm.DefineLabel();
      asm.Cmp(Reg.AL, (Imm)mode);
      asm.Jne(next);
      asm.Mov(Reg.CX, maximum);
      asm.Jmp(done);
      asm.MarkLabel(next);
    }
    asm.Mov(Reg.CX, (Imm)0xFFFF);
    asm.MarkLabel(done);
    asm.Pop(Reg.AX);
  }

  // The bitmap uses an 80-byte stride, independent of graphics mode.
  // AX/BX are nonnegative, already-clipped logical coordinates.
  private static void EmitPaintTileVisit(Assembler asm, bool mark) {
    asm.Push(Reg.AX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Reg.DI, Reg.AX);
    asm.Mov(Reg.AX, Reg.BX);
    asm.Mov(Reg.CX, 80);
    asm.Mul(Reg.CX);
    asm.Mov(Reg.DX, Reg.DI);
    asm.Shr(Reg.DI, 3);
    asm.Add(Reg.DI, Reg.AX);
    asm.Mov(Reg.CX, Reg.DX);
    asm.And(Reg.CX, (Imm)7);
    asm.Mov(Reg.AL, (Imm)1);
    asm.Shl(Reg.AL, Reg.CL);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_pt_segment")));
    if (mark)
      asm.Or(Mem.Byte(Reg.DI).Seg(Reg.ES), Reg.AL);
    else
      asm.Test(Mem.Byte(Reg.DI).Seg(Reg.ES), Reg.AL);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.AX);
    asm.Ret();
  }

  private void EmitPaintTilePixels(Assembler asm) {
    asm.MarkLabel("rt_pt_seen");
    EmitPaintTileVisit(asm, mark: false);
    asm.MarkLabel("rt_pt_mark");
    EmitPaintTileVisit(asm, mark: true);

    // A span that is already the requested tile is a boundary, except
    // when its entire tile row matches the background slice.
    asm.MarkLabel("rt_pt_begin_run"); // BX = logical y
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    var rowPhysical = asm.DefineLabel();
    var compareRow = asm.DefineLabel();
    var rowDone = asm.DefineLabel();
    asm.Mov(Mem.Byte(asm.Lbl("rt_pt_run_continue")), (Imm)0);
    asm.Mov(Reg.AX, Reg.BX);
    asm.Cmp(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)0);
    asm.Je(rowPhysical);
    asm.Add(Reg.AX, Mem.Word(asm.Lbl("rt_view_y")));
    asm.MarkLabel(rowPhysical);
    asm.Xor(Reg.DX, Reg.DX);
    asm.Div(Mem.Word(asm.Lbl("rt_pt_rows")));
    asm.Mov(Reg.BX, Reg.DX);
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_pt_row_bytes")));
    asm.Mov(Reg.AX, Reg.BX);
    asm.Mul(Reg.CX);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_pt_bg_byte")));
    asm.MarkLabel(compareRow);
    asm.Cmp(Mem.Byte(Reg.BX, asm.Lbl("rt_pt_bytes")), Reg.AL);
    asm.Jne(rowDone);
    asm.Inc(Reg.BX);
    asm.Dec(Reg.CX);
    asm.Jnz(compareRow);
    asm.Mov(Mem.Byte(asm.Lbl("rt_pt_run_continue")), (Imm)1);
    asm.MarkLabel(rowDone);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();

    // Mark independently of the color we draw: zero bits, and colors
    // equal to existing pixels, must not create an endless flood.
    asm.MarkLabel("rt_pt_plot");
    asm.Call(asm.Lbl("rt_pt_mark"));
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.DI);
    var physical = asm.DefineLabel();
    var planar = asm.DefineLabel();
    var mono = asm.DefineLabel();
    var packed = asm.DefineLabel();
    var ready = asm.DefineLabel();
    asm.Cmp(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)0);
    asm.Je(physical);
    EmitViewportTranslation(asm);
    asm.MarkLabel(physical);
    asm.Mov(Reg.DI, Reg.AX);
    asm.Mov(Reg.AX, Reg.BX);
    asm.Xor(Reg.DX, Reg.DX);
    asm.Div(Mem.Word(asm.Lbl("rt_pt_rows")));
    asm.Mov(Reg.BX, Reg.DX);
    asm.Cmp(Mem.Word(asm.Lbl("rt_pt_palette")), (Imm)15);
    asm.Je(planar);
    asm.Mov(Reg.AL, Mem.Byte(Reg.BX, asm.Lbl("rt_pt_bytes")));
    asm.Cmp(Mem.Word(asm.Lbl("rt_pt_palette")), (Imm)255);
    asm.Je(packed);
    asm.Mov(Reg.CX, Reg.DI);
    asm.Cmp(Mem.Word(asm.Lbl("rt_pt_palette")), (Imm)1);
    asm.Je(mono);
    // CGA: four 2-bit pixels, high pair first.
    asm.And(Reg.CX, (Imm)3);
    asm.Xor(Reg.CX, (Imm)3);
    asm.Shl(Reg.CX, 1);
    asm.Shr(Reg.AL, Reg.CL);
    asm.And(Reg.AL, (Imm)3);
    asm.Jmp(packed);
    asm.MarkLabel(mono);
    asm.And(Reg.CX, (Imm)7);
    asm.Xor(Reg.CX, (Imm)7);
    asm.Shr(Reg.AL, Reg.CL);
    asm.And(Reg.AL, (Imm)1);
    asm.MarkLabel(packed);
    asm.Mov(Reg.DL, Reg.AL);
    asm.Jmp(ready);
    asm.MarkLabel(planar);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, Reg.DI);
    asm.And(Reg.CX, (Imm)7);
    asm.Mov(Reg.AL, (Imm)0x80);
    asm.Shr(Reg.AL, Reg.CL);
    asm.Xor(Reg.DX, Reg.DX);
    for (var plane = 0; plane < 4; ++plane) {
      var zero = asm.DefineLabel();
      asm.Test(Mem.Byte(Reg.BX, asm.Lbl("rt_pt_bytes"), plane), Reg.AL);
      asm.Jz(zero);
      asm.Or(Reg.DL, (Imm)(1 << plane));
      asm.MarkLabel(zero);
    }
    asm.MarkLabel(ready);
    asm.Mov(Mem.Byte(asm.Lbl("rt_pt_ink")), Reg.DL);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Push(Reg.DX);
    var write = asm.DefineLabel();
    var unchanged = asm.DefineLabel();
    asm.Cmp(Mem.Byte(asm.Lbl("rt_pt_run_continue")), (Imm)0);
    asm.Jne(write);
    asm.Push(Reg.AX);
    asm.Call(this.Point);
    asm.Cmp(Reg.AL, Mem.Byte(asm.Lbl("rt_pt_ink")));
    asm.Pop(Reg.AX);
    asm.Je(unchanged);
    asm.Mov(Mem.Byte(asm.Lbl("rt_pt_run_continue")), (Imm)1);
    asm.MarkLabel(write);
    asm.Mov(Reg.DL, Mem.Byte(asm.Lbl("rt_pt_ink")));
    asm.Call(this.Pset);
    asm.MarkLabel(unchanged);
    asm.Pop(Reg.DX);
    asm.Ret();

    foreach (var cell in new[] { "rt_pt_segment", "rt_pt_rows", "rt_pt_palette" }) {
      asm.MarkLabel(cell);
      asm.Dw(0);
    }
    asm.MarkLabel("rt_pt_ink");
    asm.Db(0);
    asm.MarkLabel("rt_pt_run_continue");
    asm.Db(0);
    asm.MarkLabel("rt_pt_bytes");
    for (var i = 0; i < 256; ++i)
      asm.Db(0);
  }

  private void EmitPatternPaint(Assembler asm) {
    asm.MarkLabel("rt_paint_pattern"); // AX=owned tile, BX=border, DX=owned background, CX=presence.
    var invalid = asm.DefineLabel();
    var oom = asm.DefineLabel();
    var backgroundReady = asm.DefineLabel();
    var rowsReady = asm.DefineLabel();
    var copy = asm.DefineLabel();
    var validateRow = asm.DefineLabel();
    var validateByte = asm.DefineLabel();
    var nextRow = asm.DefineLabel();
    var resetStreak = asm.DefineLabel();
    var allocate = asm.DefineLabel();
    var cleanup = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Mem.Word(asm.Lbl("rt_pt_handle")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_pt_background")), Reg.DX);
    asm.Mov(Mem.Word(asm.Lbl("rt_gpbord")), Reg.BX);
    asm.Mov(Mem.Byte(asm.Lbl("rt_pt_bg_byte")), (Imm)0);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Test(Reg.CX, Reg.CX);
    asm.Jz(backgroundReady);
    asm.Test(Reg.DX, Reg.DX);
    asm.Jz(invalid);
    asm.Mov(Reg.BX, Reg.DX);
    asm.Shl(Reg.BX, 2);
    asm.Cmp(this.Descriptor(Reg.BX, 2), (Imm)1);
    asm.Jne(invalid);
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
    asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Seg(Reg.ES));
    asm.Mov(Mem.Byte(asm.Lbl("rt_pt_bg_byte")), Reg.AL);
    asm.MarkLabel(backgroundReady);
    EmitPaintPaletteLimit(asm);
    asm.Cmp(Reg.CX, (Imm)0xFFFF);
    asm.Je(invalid);
    asm.Cmp(Mem.Word(asm.Lbl("rt_gpbord")), Reg.CX);
    asm.Ja(invalid);
    asm.Mov(Mem.Word(asm.Lbl("rt_pt_palette")), Reg.CX);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_pt_handle")));
    asm.Test(Reg.BX, Reg.BX);
    asm.Jz(invalid);
    asm.Shl(Reg.BX, 2);
    asm.Mov(Reg.CX, this.Descriptor(Reg.BX, 2));
    asm.Test(Reg.CX, Reg.CX);
    asm.Jz(invalid);
    asm.Mov(Reg.AX, Reg.CX);
    asm.Mov(Mem.Word(asm.Lbl("rt_pt_row_bytes")), (Imm)1);
    asm.Cmp(Mem.Word(asm.Lbl("rt_pt_palette")), (Imm)15);
    asm.Jne(rowsReady);
    asm.Test(Reg.AX, (Imm)3);
    asm.Jnz(invalid);
    asm.Shr(Reg.AX, 2);
    asm.Mov(Mem.Word(asm.Lbl("rt_pt_row_bytes")), (Imm)4);
    asm.MarkLabel(rowsReady);
    asm.Cmp(Reg.AX, (Imm)64);
    asm.Ja(invalid);
    asm.Mov(Mem.Word(asm.Lbl("rt_pt_rows")), Reg.AX);
    asm.Mov(Reg.SI, this.Descriptor(Reg.BX));
    asm.Mov(Reg.DI, Imm.OffsetOf(asm.Lbl("rt_pt_bytes")));
    asm.MarkLabel(copy);
    asm.Mov(Reg.AL, Mem.Byte(Reg.SI).Seg(Reg.ES));
    asm.Mov(Mem.Byte(Reg.DI), Reg.AL);
    asm.Inc(Reg.SI);
    asm.Inc(Reg.DI);
    asm.Dec(Reg.CX);
    asm.Jnz(copy);

    // Reject three consecutive complete rows equal to the background.
    asm.Mov(Reg.DI, Imm.OffsetOf(asm.Lbl("rt_pt_bytes")));
    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_pt_rows")));
    asm.Xor(Reg.BX, Reg.BX);
    asm.MarkLabel(validateRow);
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_pt_row_bytes")));
    asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_pt_bg_byte")));
    asm.Xor(Reg.DX, Reg.DX);
    asm.MarkLabel(validateByte);
    asm.Cmp(Mem.Byte(Reg.DI), Reg.AL);
    asm.Je(nextRow);
    asm.Mov(Reg.DX, 1);
    asm.MarkLabel(nextRow);
    asm.Inc(Reg.DI);
    asm.Dec(Reg.CX);
    asm.Jnz(validateByte);
    asm.Test(Reg.DX, Reg.DX);
    asm.Jnz(resetStreak);
    asm.Inc(Reg.BX);
    asm.Cmp(Reg.BX, (Imm)3);
    asm.Jae(invalid);
    var advance = asm.DefineLabel();
    asm.Jmp(advance);
    asm.MarkLabel(resetStreak);
    asm.Xor(Reg.BX, Reg.BX);
    asm.MarkLabel(advance);
    asm.Dec(Reg.SI);
    asm.Jnz(validateRow);
    asm.MarkLabel(allocate);

    // 640*480 bits. A private DOS block avoids growing every COM/MZ
    // image or reserving tens of kilobytes on the machine stack.
    asm.Mov(Reg.BX, 2400);
    asm.Mov(Reg.AH, (Imm)0x48);
    asm.Int(0x21);
    asm.Jc(oom);
    asm.Mov(Mem.Word(asm.Lbl("rt_pt_segment")), Reg.AX);
    asm.Mov(Reg.ES, Reg.AX);
    asm.Xor(Reg.DI, Reg.DI);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Mov(Reg.CX, 19200);
    asm.Cld();
    asm.Rep();
    asm.Stosw();
    asm.Call(asm.Lbl("rt_paint_status"));
    asm.Push(Reg.AX);
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_pt_segment")));
    asm.Mov(Reg.AH, (Imm)0x49);
    asm.Int(0x21);
    asm.Mov(Mem.Word(asm.Lbl("rt_pt_segment")), (Imm)0);
    asm.Pop(Reg.AX);
    asm.Jmp(cleanup);
    asm.MarkLabel(invalid);
    asm.Mov(Reg.AX, 5);
    asm.Jmp(cleanup);
    asm.MarkLabel(oom);
    asm.Mov(Reg.AX, 7);
    asm.MarkLabel(cleanup);
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_pt_handle")));
    asm.Call(asm.Lbl("rt_strfree"));
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_pt_background")));
    asm.Call(asm.Lbl("rt_strfree"));
    asm.Pop(Reg.AX);
    asm.Test(Reg.AX, Reg.AX);
    asm.Jz(done);
    asm.Call(this.Raise);
    asm.MarkLabel(done);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();

    foreach (var cell in new[] { "rt_pt_handle", "rt_pt_background", "rt_pt_row_bytes" }) {
      asm.MarkLabel(cell);
      asm.Dw(0);
    }
    asm.MarkLabel("rt_pt_bg_byte");
    asm.Db(0);
  }
}
