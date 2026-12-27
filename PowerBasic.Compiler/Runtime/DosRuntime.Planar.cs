using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  /// <summary>
  /// Solid Mode 12h rectangles: configure VGA write mode 2 exactly once, broadcast
  /// each four-bit color into all four planes, and stream complete 8-pixel bytes
  /// with REP STOSB. Only the two boundary bytes need latch-preserving masks.
  /// The rectangle is filled column by column - the left boundary bytes of every
  /// row, then the full middle spans, then the right boundary bytes - so the bit
  /// mask is selected at most three times however tall the rectangle is (#983).
  /// The three parts cover disjoint bytes, so the order changes no pixel.
  /// Restores every VGA register and both index selectors that it touches.
  /// </summary>
  private void EmitPlanarLineFill(Assembler asm, Label planar, Label finish) {
    var single = asm.DefineLabel();
    var leftDone = asm.DefineLabel();
    var rightCounted = asm.DefineLabel();
    var middleDone = asm.DefineLabel();
    var middleRow = asm.DefineLabel();
    var end = asm.DefineLabel();

    var width = asm.Lbl("rt_planar_width");
    var stride = asm.Lbl("rt_planar_stride");
    var left = asm.Lbl("rt_planar_left");
    var right = asm.Lbl("rt_planar_right");
    var start = asm.Lbl("rt_planar_start");
    var rows = asm.Lbl("rt_planar_rows");

    asm.MarkLabel(planar);
    asm.Push(Reg.ES);
    asm.Push(Reg.DI);

    // Save indexed-port selectors and the four registers changed by this path.
    asm.Mov(Reg.DX, 0x3CE);
    asm.In(Reg.AL, Reg.DX);
    asm.Push(Reg.AX);
    asm.Mov(Reg.DX, 0x3C4);
    asm.In(Reg.AL, Reg.DX);
    asm.Push(Reg.AX);

    SaveAndSet(asm, 0x3CE, 5, -1); // Write mode 2, preserve read mode and the other bits.
    SaveAndSet(asm, 0x3CE, 3, 0);  // Replace (not AND/OR/XOR) without rotate.
    SaveAndSet(asm, 0x3CE, 8, 255);
    SaveAndSet(asm, 0x3C4, 2, 15); // All four planes, one host access.

    // Inclusive boundaries, in VGA bytes rather than BASIC pixels.
    asm.Mov(Reg.CL, (Imm)3);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gbx1")));
    asm.Shr(Reg.AX, Reg.CL);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gbx2")));
    asm.Shr(Reg.BX, Reg.CL);
    asm.Sub(Reg.BX, Reg.AX);
    asm.Inc(Reg.BX);
    asm.Mov(Mem.Word(width), Reg.BX);

    // Left mask: FF >> (x1 & 7); right mask: FF << (7 - (x2 & 7)).
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gbx1")));
    asm.And(Reg.CX, (Imm)7);
    asm.Mov(Reg.AH, (Imm)255);
    asm.Shr(Reg.AH, Reg.CL);
    asm.Mov(Mem.Byte(left), Reg.AH);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gbx2")));
    asm.And(Reg.BX, (Imm)7);
    asm.Mov(Reg.CX, 7);
    asm.Sub(Reg.CX, Reg.BX);
    asm.Mov(Reg.AH, (Imm)255);
    asm.Shl(Reg.AH, Reg.CL);
    asm.Mov(Mem.Byte(right), Reg.AH);

    // The first byte of the top row: 80*y1 + floor(x1/8). Every row advances exactly 80 bytes.
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gby1")));
    asm.Mov(Reg.CX, 80);
    asm.Mul(Reg.CX);
    asm.Mov(Reg.DI, Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gbx1")));
    asm.Mov(Reg.CL, (Imm)3);
    asm.Shr(Reg.AX, Reg.CL);
    asm.Add(Reg.DI, Reg.AX);
    asm.Mov(Mem.Word(start), Reg.DI);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gby2")));
    asm.Sub(Reg.AX, Mem.Word(asm.Lbl("rt_gby1")));
    asm.Inc(Reg.AX);
    asm.Mov(Mem.Word(rows), Reg.AX);
    asm.Mov(Reg.AX, 0xA000);
    asm.Mov(Reg.ES, Reg.AX);
    asm.Cld();

    asm.Cmp(Mem.Word(width), (Imm)1);
    asm.Je(single);

    // The left boundary bytes of every row, when the rectangle starts inside a byte.
    asm.Cmp(Mem.Byte(left), (Imm)255);
    asm.Je(leftDone);
    SetBitMask(asm, left);
    asm.Mov(Reg.DI, Mem.Word(start));
    EmitPlanarMaskedColumn(asm, rows);
    asm.Inc(Mem.Word(start));
    asm.Dec(Mem.Word(width));
    asm.MarkLabel(leftDone);

    // The right boundary byte is not part of the middle span when it is partial.
    asm.Cmp(Mem.Byte(right), (Imm)255);
    asm.Je(rightCounted);
    asm.Dec(Mem.Word(width));
    asm.MarkLabel(rightCounted);

    // The full bytes of every row, one REP STOSB per row under one bit mask.
    asm.Cmp(Mem.Word(width), (Imm)0);
    asm.Je(middleDone);
    SetBitMask(asm, 255);
    asm.Mov(Reg.AX, 80);
    asm.Sub(Reg.AX, Mem.Word(width));
    asm.Mov(Mem.Word(stride), Reg.AX);
    asm.Mov(Reg.DI, Mem.Word(start));
    asm.Mov(Reg.SI, Mem.Word(rows));
    asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_gcolor")));
    asm.MarkLabel(middleRow);
    asm.Mov(Reg.CX, Mem.Word(width));
    asm.Rep();
    asm.Stosb();
    asm.Add(Reg.DI, Mem.Word(stride));
    asm.Dec(Reg.SI);
    asm.Jnz(middleRow);
    asm.MarkLabel(middleDone);

    // The right boundary bytes of every row, just behind the middle span.
    asm.Cmp(Mem.Byte(right), (Imm)255);
    asm.Je(end);
    SetBitMask(asm, right);
    asm.Mov(Reg.DI, Mem.Word(start));
    asm.Add(Reg.DI, Mem.Word(width));
    EmitPlanarMaskedColumn(asm, rows);
    asm.Jmp(end);

    // The starting and ending pixels share one byte: combine masks first.
    asm.MarkLabel(single);
    asm.Mov(Reg.AL, Mem.Byte(left));
    asm.And(Reg.AL, Mem.Byte(right));
    asm.Mov(Reg.DX, 0x3CE);
    asm.Mov(Reg.AH, Reg.AL);
    asm.Mov(Reg.AL, (Imm)8);
    asm.Out(Reg.DX, Reg.AX);
    asm.Mov(Reg.DI, Mem.Word(start));
    EmitPlanarMaskedColumn(asm, rows);

    asm.MarkLabel(end);
    Restore(asm, 0x3C4, 2);
    Restore(asm, 0x3CE, 8);
    Restore(asm, 0x3CE, 3);
    Restore(asm, 0x3CE, 5);

    asm.Pop(Reg.BX); // Sequencer selector.
    asm.Mov(Reg.DX, 0x3C4);
    asm.Mov(Reg.AL, Reg.BL);
    asm.Out(Reg.DX, Reg.AL);
    asm.Pop(Reg.BX); // Graphics controller selector.
    asm.Mov(Reg.DX, 0x3CE);
    asm.Mov(Reg.AL, Reg.BL);
    asm.Out(Reg.DX, Reg.AL);

    asm.Pop(Reg.DI);
    asm.Pop(Reg.ES);
    asm.Jmp(finish); // Shared final cursor update and caller register restoration.

    asm.MarkLabel("rt_planar_width");
    asm.Dw(0);
    asm.MarkLabel("rt_planar_stride");
    asm.Dw(0);
    asm.MarkLabel("rt_planar_start");
    asm.Dw(0);
    asm.MarkLabel("rt_planar_rows");
    asm.Dw(0);
    asm.MarkLabel("rt_planar_left");
    asm.Db(0);
    asm.MarkLabel("rt_planar_right");
    asm.Db(0);
  }

  /// <summary>
  /// One partial byte in every row, from ES:DI down: a read of each fills the VGA latches, so the
  /// pixels the bit mask leaves out keep their colors, then the color is written under the mask.
  /// </summary>
  private static void EmitPlanarMaskedColumn(Assembler asm, Label rows) {
    var row = asm.DefineLabel();
    asm.Mov(Reg.SI, Mem.Word(rows));
    asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_gcolor")));
    asm.MarkLabel(row);
    asm.Mov(Reg.AH, Mem.Byte(Reg.DI).Seg(Reg.ES));
    asm.Mov(Mem.Byte(Reg.DI).Seg(Reg.ES), Reg.AL);
    asm.Add(Reg.DI, (Imm)80);
    asm.Dec(Reg.SI);
    asm.Jnz(row);
  }

  /// <summary>
  /// SCREEN 12 horizontal LINE with an arbitrary 16-bit style. Accumulate
  /// up to eight selected pixels in a VGA byte, then flush one masked Write
  /// Mode 3 transaction. The source's style rotates once PER POSITION, in
  /// drawing direction, including positions at which no pixel is written.
  /// </summary>
  private void EmitPlanarPatternedLine(Assembler asm, Label planar, Label finish) {
    var loop = asm.DefineLabel();
    var sameByte = asm.DefineLabel();
    var advanced = asm.DefineLabel();
    var done = asm.DefineLabel();
    var positiveStep = asm.DefineLabel();
    var finishMask = asm.DefineLabel();
    var noMask = asm.DefineLabel();

    var rowBase = asm.Lbl("rt_planar_line_rowbase");
    var step = asm.Lbl("rt_planar_line_step");
    var mask = asm.Lbl("rt_planar_line_mask");

    asm.MarkLabel(planar);
    asm.Push(Reg.ES);

    // Register indices and values are saved; drawing never assumes the
    // caller's VGA controller was in the BIOS default configuration.
    asm.Mov(Reg.DX, 0x3CE);
    asm.In(Reg.AL, Reg.DX);
    asm.Push(Reg.AX);
    asm.Mov(Reg.DX, 0x3C4);
    asm.In(Reg.AL, Reg.DX);
    asm.Push(Reg.AX);
    SaveAndSet(asm, 0x3CE, 5, -2); // Write Mode 3; preserve read mode.
    SaveAndSet(asm, 0x3CE, 3, 0);  // No rotation; replace rather than logical-op.
    SaveAndSet(asm, 0x3CE, 8, 255);
    SaveAndSet(asm, 0x3CE, 0, -3); // Color from rt_gcolor via Set/Reset.
    SaveAndSet(asm, 0x3C4, 2, 15); // All four planes.

    // One y*80 computation, and keep ES:A000 and the byte pointer live.
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy1")));
    asm.Mov(Reg.CX, 80);
    asm.Mul(Reg.CX);
    asm.Mov(Mem.Word(rowBase), Reg.AX);
    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_gx1")));
    asm.Mov(Reg.DI, Reg.SI);
    asm.Mov(Reg.CL, (Imm)3);
    asm.Shr(Reg.DI, Reg.CL);
    asm.Add(Reg.DI, Reg.AX);
    asm.Mov(Reg.AX, 0xA000);
    asm.Mov(Reg.ES, Reg.AX);
    asm.Mov(Mem.Byte(mask), (Imm)0);

    asm.Mov(Mem.Word(step), (Imm)1);
    asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_gx2")));
    asm.Jle(positiveStep);
    asm.Mov(Mem.Word(step), (Imm)0xFFFF);
    asm.MarkLabel(positiveStep);

    asm.MarkLabel(loop);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gstyle")));
    asm.Rol(Reg.AX, 1);
    asm.Mov(Mem.Word(asm.Lbl("rt_gstyle")), Reg.AX);
    asm.Test(Reg.AX, (Imm)1);
    asm.Jz(advanced);

    // A selected pixel contributes to its eight-pixel byte. The result
    // is accumulated in CPU memory, NOT written through VGA yet.
    asm.Mov(Reg.BX, Reg.SI);
    asm.Mov(Reg.CL, (Imm)3);
    asm.Shr(Reg.BX, Reg.CL);
    asm.Add(Reg.BX, Mem.Word(rowBase));
    asm.Cmp(Reg.BX, Reg.DI);
    asm.Je(sameByte);

    // Before advancing from an old byte, issue at most one masked write.
    // A read of the same destination fills all four VGA latches so the
    // untouched neighbors retain their original four-plane colors.
    asm.Cmp(Mem.Byte(mask), (Imm)0);
    asm.Je(noMask);
    asm.Mov(Reg.AH, Mem.Byte(Reg.DI).Seg(Reg.ES));
    asm.Mov(Reg.AL, Mem.Byte(mask));
    asm.Mov(Mem.Byte(Reg.DI).Seg(Reg.ES), Reg.AL);
    asm.MarkLabel(noMask);
    asm.Mov(Reg.DI, Reg.BX);
    asm.Mov(Mem.Byte(mask), (Imm)0);

    asm.MarkLabel(sameByte);
    asm.Mov(Reg.AL, (Imm)0x80);
    asm.Mov(Reg.CX, Reg.SI);
    asm.And(Reg.CX, (Imm)7);
    asm.Shr(Reg.AL, Reg.CL);
    asm.Or(Mem.Byte(mask), Reg.AL);

    asm.MarkLabel(advanced);
    asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_gx2")));
    asm.Je(done);
    asm.Add(Reg.SI, Mem.Word(step));
    asm.Jmp(loop);

    asm.MarkLabel(done);
    asm.Cmp(Mem.Byte(mask), (Imm)0);
    asm.Je(finishMask);
    asm.Mov(Reg.AH, Mem.Byte(Reg.DI).Seg(Reg.ES));
    asm.Mov(Reg.AL, Mem.Byte(mask));
    asm.Mov(Mem.Byte(Reg.DI).Seg(Reg.ES), Reg.AL);
    asm.MarkLabel(finishMask);

    Restore(asm, 0x3C4, 2);
    Restore(asm, 0x3CE, 0);
    Restore(asm, 0x3CE, 8);
    Restore(asm, 0x3CE, 3);
    Restore(asm, 0x3CE, 5);

    asm.Pop(Reg.BX); // Original SQ index.
    asm.Mov(Reg.DX, 0x3C4);
    asm.Mov(Reg.AL, Reg.BL);
    asm.Out(Reg.DX, Reg.AL);
    asm.Pop(Reg.BX); // Original GC index.
    asm.Mov(Reg.DX, 0x3CE);
    asm.Mov(Reg.AL, Reg.BL);
    asm.Out(Reg.DX, Reg.AL);

    // The original Bresenham primitive leaves the last point at the end,
    // even when the style mask suppresses every pixel.
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx2")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gx1")), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy2")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gy1")), Reg.AX);
    asm.Pop(Reg.ES);
    asm.Jmp(finish);

    asm.MarkLabel("rt_planar_line_rowbase");
    asm.Dw(0);
    asm.MarkLabel("rt_planar_line_step");
    asm.Dw(0);
    asm.MarkLabel("rt_planar_line_mask");
    asm.Db(0);
  }

  private static void SaveAndSet(Assembler asm, int port, int index, int value) {
    asm.Mov(Reg.DX, port);
    asm.Mov(Reg.AL, (Imm)index);
    asm.Out(Reg.DX, Reg.AL);
    asm.Inc(Reg.DX);
    asm.In(Reg.AL, Reg.DX);
    asm.Push(Reg.AX);
    if (value is -1 or -2) {
      asm.And(Reg.AL, (Imm)0xFC);
      asm.Or(Reg.AL, (Imm)(value == -2 ? 3 : 2));
    } else if (value == -3)
      asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_gcolor")));
    else if (value == -4)
      asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_planar_pset_mask")));
    else if (value == -5)
      asm.And(Reg.AL, (Imm)0xF7); // Force read mode 0, retain write mode and other bits.
    else if (value == -6)
      asm.And(Reg.AL, (Imm)0xFC); // Force write mode 0, retain read mode and other bits.
    else if (value == -7)
      asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_pp_logic"))); // VGA logical operation: replace/AND/OR/XOR.
    else if (value == -8)
      asm.Or(Reg.AL, (Imm)0x08); // Read Mode 1, preserving the active write mode.
    else
      asm.Mov(Reg.AL, (Imm)value);
    asm.Out(Reg.DX, Reg.AL);
  }

  private static void Restore(Assembler asm, int port, int index) {
    asm.Pop(Reg.BX);
    asm.Mov(Reg.DX, port);
    // VGA indexed registers occupy adjacent index/data ports. OUT DX,AX performs the same
    // ordered byte writes with AL=index and AH=data in one 8086 I/O instruction.
    asm.Mov(Reg.AH, Reg.BL);
    asm.Mov(Reg.AL, (Imm)index);
    asm.Out(Reg.DX, Reg.AX);
  }

  private static void SetBitMask(Assembler asm, Label mask) {
    asm.Mov(Reg.DX, 0x3CE);
    asm.Mov(Reg.AH, Mem.Byte(mask));
    asm.Mov(Reg.AL, (Imm)8);
    asm.Out(Reg.DX, Reg.AX);
  }

  private static void SetBitMask(Assembler asm, byte mask) {
    asm.Mov(Reg.DX, 0x3CE);
    asm.Mov(Reg.AX, (mask << 8) | 8);
    asm.Out(Reg.DX, Reg.AX);
  }
}
