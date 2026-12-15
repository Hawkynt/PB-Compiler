using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  private void EmitGraphicsWindow(Assembler asm) {
    // Config is transactional: validate and normalize both pending axes
    // before replacing the active transform. The signed y extent encodes
    // the Cartesian direction without changing any raster routine.
    asm.MarkLabel("rt_window_config");
    var reset = asm.DefineLabel();
    var invalid = asm.DefineLabel();
    var done = asm.DefineLabel();
    var screenY = asm.DefineLabel();
    var ready = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.SI);
    asm.Cmp(Reg.AX, (Imm)0);
    asm.Je(reset);
    asm.Mov(Reg.SI, Reg.AX);
    foreach (var cell in new[] { "rt_window_px1", "rt_window_py1", "rt_window_px2", "rt_window_py2" }) {
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(cell), 6));
      asm.And(Reg.AX, (Imm)0x7FF0);
      asm.Cmp(Reg.AX, (Imm)0x7FF0);
      asm.Je(invalid);
    }
    foreach (var (a, b) in new[] { ("rt_window_px1", "rt_window_px2"), ("rt_window_py1", "rt_window_py2") }) {
      var ordered = asm.DefineLabel();
      asm.Fld(Mem.Qword(asm.Lbl(a)));
      asm.Fcomp(Mem.Qword(asm.Lbl(b)));
      asm.FstswAx();
      asm.Sahf();
      asm.Je(invalid);
      asm.Jb(ordered);
      for (var offset = 0; offset < 8; offset += 2) {
        asm.Mov(Reg.AX, Mem.Word(asm.Lbl(a), offset));
        asm.Mov(Reg.BX, Mem.Word(asm.Lbl(b), offset));
        asm.Mov(Mem.Word(asm.Lbl(a), offset), Reg.BX);
        asm.Mov(Mem.Word(asm.Lbl(b), offset), Reg.AX);
      }
      asm.MarkLabel(ordered);
    }
    void Axis(string start, string end, string origin, string delta) {
      asm.Fld(Mem.Qword(asm.Lbl(start)));
      asm.Fstp(Mem.Qword(asm.Lbl(origin)));
      asm.Fld(Mem.Qword(asm.Lbl(end)));
      asm.Fsub(Mem.Qword(asm.Lbl(start)));
      asm.Fstp(Mem.Qword(asm.Lbl(delta)));
    }
    Axis("rt_window_px1", "rt_window_px2", "rt_window_xbase", "rt_window_xdelta");
    asm.Cmp(Reg.SI, (Imm)2);
    asm.Je(screenY);
    Axis("rt_window_py2", "rt_window_py1", "rt_window_ybase", "rt_window_ydelta");
    asm.Jmp(ready);
    asm.MarkLabel(screenY);
    Axis("rt_window_py1", "rt_window_py2", "rt_window_ybase", "rt_window_ydelta");
    asm.MarkLabel(ready);
    asm.Mov(Reg.AX, Reg.SI);
    asm.Mov(Mem.Byte(asm.Lbl("rt_window_active")), Reg.AL);
    asm.Jmp(done);
    asm.MarkLabel(reset);
    asm.Mov(Mem.Byte(asm.Lbl("rt_window_active")), (Imm)0);
    asm.Jmp(done);
    asm.MarkLabel(invalid);
    asm.Mov(Reg.AX, 5);
    asm.Call(this.Raise);
    asm.MarkLabel(done);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();

    // AX axis: x=0, y=1, radius=2 (horizontal extent, no origin).
    // Input ST0 is consumed. Return a signed viewport-pixel word.
    asm.MarkLabel("rt_window_map");
    var convert = asm.DefineLabel();
    var full = asm.DefineLabel();
    var yAxis = asm.DefineLabel();
    var xReady = asm.DefineLabel();
    var yReady = asm.DefineLabel();
    var radius = asm.DefineLabel();
    var scaled = asm.DefineLabel();
    var positive = asm.DefineLabel();
    var negative = asm.DefineLabel();
    var maximum = asm.DefineLabel();
    var minimum = asm.DefineLabel();
    var mapped = asm.DefineLabel();
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Mov(Reg.SI, Reg.AX);
    asm.Cmp(Mem.Byte(asm.Lbl("rt_window_active")), (Imm)0);
    asm.Je(convert);
    asm.Cmp(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)0);
    asm.Je(full);
    asm.Cmp(Reg.SI, (Imm)1);
    asm.Je(yAxis);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_view_left")));
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_view_right")));
    asm.Sub(Reg.CX, Reg.AX);
    asm.Jmp(xReady);
    asm.MarkLabel(yAxis);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_view_top")));
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_view_bottom")));
    asm.Sub(Reg.CX, Reg.AX);
    asm.Jmp(yReady);
    asm.MarkLabel(full);
    EmitGraphicsDimensions(asm);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Dec(Reg.CX);
    asm.Dec(Reg.DX);
    asm.Cmp(Reg.SI, (Imm)1);
    asm.Jne(xReady);
    asm.Mov(Reg.CX, Reg.DX);
    asm.Jmp(yReady);
    asm.MarkLabel(xReady);
    asm.Cmp(Reg.SI, (Imm)2);
    asm.Je(radius);
    asm.Fsub(Mem.Qword(asm.Lbl("rt_window_xbase")));
    asm.Jmp(radius); // x and radius share the scale; radius omits the origin below.
    asm.MarkLabel(radius);
    asm.Fdiv(Mem.Qword(asm.Lbl("rt_window_xdelta")));
    var xOrigin = asm.DefineLabel();
    asm.Cmp(Reg.SI, (Imm)2);
    asm.Jne(xOrigin);
    asm.Xor(Reg.AX, Reg.AX);
    asm.MarkLabel(xOrigin);
    asm.Jmp(scaled);
    asm.MarkLabel(yReady);
    asm.Fsub(Mem.Qword(asm.Lbl("rt_window_ybase")));
    asm.Fdiv(Mem.Qword(asm.Lbl("rt_window_ydelta")));
    asm.MarkLabel(scaled);
    asm.Mov(Mem.Word(asm.Lbl("rt_window_span")), Reg.CX);
    asm.Mov(Mem.Word(asm.Lbl("rt_window_origin")), Reg.AX);
    asm.Fimul(Mem.Word(asm.Lbl("rt_window_span")));
    asm.Fiadd(Mem.Word(asm.Lbl("rt_window_origin")));
    asm.MarkLabel(convert);
    // Use a wider conversion and saturate rather than wrapping coordinates
    // outside the word domain back into the framebuffer.
    asm.Fistp(Mem.Dword(asm.Lbl("rt_window_result")));
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_window_result")));
    asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_window_result"), 2));
    asm.Test(Reg.DX, Reg.DX);
    asm.Jz(positive);
    asm.Cmp(Reg.DX, (Imm)0xFFFF);
    asm.Je(negative);
    asm.Test(Reg.DX, (Imm)0x8000);
    asm.Jnz(minimum);
    asm.Jmp(maximum);
    asm.MarkLabel(positive);
    asm.Cmp(Reg.AX, (Imm)0x7FFF);
    asm.Jbe(mapped);
    asm.Jmp(maximum);
    asm.MarkLabel(negative);
    asm.Cmp(Reg.AX, (Imm)0x8000);
    asm.Jae(mapped);
    asm.Jmp(minimum);
    asm.MarkLabel(maximum);
    asm.Mov(Reg.AX, (Imm)0x7FFF);
    asm.Jmp(mapped);
    asm.MarkLabel(minimum);
    asm.Mov(Reg.AX, (Imm)0x8000);
    asm.MarkLabel(mapped);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();

    foreach (var cell in new[] {
      "rt_window_px1", "rt_window_py1", "rt_window_px2", "rt_window_py2",
      "rt_window_xbase", "rt_window_xdelta", "rt_window_ybase", "rt_window_ydelta",
    }) {
      asm.MarkLabel(cell);
      asm.Dd(0u);
      asm.Dd(0u);
    }
    asm.MarkLabel("rt_window_span");
    asm.Dw(0);
    asm.MarkLabel("rt_window_origin");
    asm.Dw(0);
    asm.MarkLabel("rt_window_result");
    asm.Dd(0u);
  }
}
