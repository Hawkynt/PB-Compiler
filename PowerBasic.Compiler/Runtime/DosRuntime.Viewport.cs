using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  // Logical viewport coordinates are used throughout the raster algorithms.
  // Translate only at pixel access, after clipping, so additions cannot wrap.
  private static void EmitViewportBoundsCheck(Assembler asm, Label outside) {
    var done = asm.DefineLabel();
    asm.Cmp(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)0);
    asm.Je(done);
    asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_view_left")));
    asm.Jl(outside);
    asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_view_right")));
    asm.Jg(outside);
    asm.Cmp(Reg.BX, Mem.Word(asm.Lbl("rt_view_top")));
    asm.Jl(outside);
    asm.Cmp(Reg.BX, Mem.Word(asm.Lbl("rt_view_bottom")));
    asm.Jg(outside);
    asm.MarkLabel(done);
  }

  private static void EmitViewportTranslation(Assembler asm) {
    asm.Add(Reg.AX, Mem.Word(asm.Lbl("rt_view_x")));
    asm.Add(Reg.BX, Mem.Word(asm.Lbl("rt_view_y")));
  }

  private void EmitViewport(Assembler asm) {
    asm.MarkLabel("rt_view"); // AX=0 reset, 1 relative, 2 absolute; BX=fill, DX=border, CX=presence.
    var reset = asm.DefineLabel();
    var invalid = asm.DefineLabel();
    var done = asm.DefineLabel();
    var absolute = asm.DefineLabel();
    var ready = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Cmp(Reg.AX, (Imm)0);
    asm.Je(reset);
    asm.Mov(Reg.SI, Reg.AX);
    asm.Mov(Reg.DI, Reg.CX);
    asm.Mov(Mem.Word(asm.Lbl("rt_view_fill")), Reg.BX);
    asm.Mov(Mem.Word(asm.Lbl("rt_view_border")), Reg.DX);
    EmitPaintPaletteLimit(asm);
    asm.Cmp(Reg.CX, (Imm)0xFFFF);
    asm.Je(invalid);
    foreach (var (flag, color) in new[] { (1, "rt_view_fill"), (2, "rt_view_border") }) {
      var omitted = asm.DefineLabel();
      asm.Test(Reg.DI, (Imm)flag);
      asm.Jz(omitted);
      asm.Cmp(Mem.Word(asm.Lbl(color)), Reg.CX);
      asm.Ja(invalid);
      asm.MarkLabel(omitted);
    }
    EmitValidateGetViewportRectangle(asm, invalid);

    // Temporarily use physical coordinates for the optional decoration.
    asm.Mov(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)0);
    EmitViewportDecoration(asm);
    foreach (var (source, target) in new[] {
      ("rt_view_req_x1", "rt_view_left"), ("rt_view_req_y1", "rt_view_top"),
      ("rt_view_req_x2", "rt_view_right"), ("rt_view_req_y2", "rt_view_bottom"),
    }) {
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(source)));
      asm.Mov(Mem.Word(asm.Lbl(target)), Reg.AX);
    }
    asm.Mov(Mem.Word(asm.Lbl("rt_view_x")), (Imm)0);
    asm.Mov(Mem.Word(asm.Lbl("rt_view_y")), (Imm)0);
    asm.Cmp(Reg.SI, (Imm)2);
    asm.Je(absolute);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_view_left")));
    asm.Mov(Mem.Word(asm.Lbl("rt_view_x")), Reg.AX);
    asm.Sub(Mem.Word(asm.Lbl("rt_view_right")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_view_left")), (Imm)0);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_view_top")));
    asm.Mov(Mem.Word(asm.Lbl("rt_view_y")), Reg.AX);
    asm.Sub(Mem.Word(asm.Lbl("rt_view_bottom")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_view_top")), (Imm)0);
    asm.MarkLabel(absolute);
    asm.Mov(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)1);
    asm.Jmp(ready);
    asm.MarkLabel(reset);
    asm.Mov(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)0);
    asm.Mov(Mem.Word(asm.Lbl("rt_window_draw_pending")), (Imm)0);
    asm.Jmp(done);
    asm.MarkLabel(invalid);
    asm.Mov(Reg.AX, (Imm)5);
    asm.Call(this.Raise);
    asm.Jmp(done);
    asm.MarkLabel(ready);
    asm.Mov(Mem.Word(asm.Lbl("rt_window_draw_pending")), (Imm)0);
    // Start the graphics cursor at the centre of the new logical viewport.
    foreach (var (lo, hi, cursor) in new[] {
      ("rt_view_left", "rt_view_right", "rt_gx1"), ("rt_view_top", "rt_view_bottom", "rt_gy1"),
    }) {
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(lo)));
      asm.Add(Reg.AX, Mem.Word(asm.Lbl(hi)));
      asm.Shr(Reg.AX, 1);
      asm.Mov(Mem.Word(asm.Lbl(cursor)), Reg.AX);
    }
    asm.MarkLabel(done);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();

    asm.MarkLabel("rt_window_active");
    asm.Db(0);
    asm.MarkLabel("rt_view_active");
    asm.Db(0);
    foreach (var cell in new[] {
      "rt_view_left", "rt_view_top", "rt_view_right", "rt_view_bottom",
      "rt_view_x", "rt_view_y", "rt_view_fill", "rt_view_border",
      "rt_view_req_x1", "rt_view_req_y1", "rt_view_req_x2", "rt_view_req_y2",
    }) {
      asm.MarkLabel(cell);
      asm.Dw(0);
    }
  }

  private static void EmitValidateGetViewportRectangle(Assembler asm, Label invalid) {
    EmitGraphicsDimensions(asm);
    foreach (var (lo, hi, size) in new[] {
      ("rt_view_req_x1", "rt_view_req_x2", Reg.CX), ("rt_view_req_y1", "rt_view_req_y2", Reg.DX),
    }) {
      var ordered = asm.DefineLabel();
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(lo)));
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl(hi)));
      asm.Cmp(Reg.AX, Reg.BX);
      asm.Jle(ordered);
      asm.Xchg(Reg.AX, Reg.BX);
      asm.Mov(Mem.Word(asm.Lbl(lo)), Reg.AX);
      asm.Mov(Mem.Word(asm.Lbl(hi)), Reg.BX);
      asm.MarkLabel(ordered);
      asm.Cmp(Reg.AX, (Imm)0);
      asm.Jl(invalid);
      asm.Cmp(Reg.BX, size);
      asm.Jge(invalid);
    }
  }

  private void EmitViewportDecoration(Assembler asm) {
    var row = asm.DefineLabel();
    var column = asm.DefineLabel();
    var next = asm.DefineLabel();
    var border = asm.DefineLabel();
    var draw = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_view_req_y1")));
    asm.Dec(Reg.DI);
    asm.MarkLabel(row);
    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_view_req_x1")));
    asm.Dec(Reg.SI);
    asm.MarkLabel(column);
    asm.Cmp(Reg.DI, Mem.Word(asm.Lbl("rt_view_req_y1")));
    asm.Jl(border);
    asm.Cmp(Reg.DI, Mem.Word(asm.Lbl("rt_view_req_y2")));
    asm.Jg(border);
    asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_view_req_x1")));
    asm.Jl(border);
    asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_view_req_x2")));
    asm.Jg(border);
    asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_view_fill")));
    asm.Jmp(draw);
    asm.MarkLabel(border);
    asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_view_border")));
    asm.MarkLabel(draw);
    asm.Cmp(Reg.DX, (Imm)0xFFFF);
    asm.Je(next);
    asm.Mov(Reg.AX, Reg.SI);
    asm.Mov(Reg.BX, Reg.DI);
    asm.Call(this.Pset);
    asm.MarkLabel(next);
    asm.Inc(Reg.SI);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_view_req_x2")));
    asm.Inc(Reg.AX);
    asm.Cmp(Reg.SI, Reg.AX);
    asm.Jle(column);
    asm.Inc(Reg.DI);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_view_req_y2")));
    asm.Inc(Reg.AX);
    asm.Cmp(Reg.DI, Reg.AX);
    asm.Jle(row);
    asm.MarkLabel(done);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
  }
}
