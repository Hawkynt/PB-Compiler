using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  // Maximum page index on a standard 256 KiB VGA adapter. Only the
  // EGA-compatible modes have multiple graphics pages.
  private static void EmitGraphicsPageLimit(Assembler asm) {
    var eight = asm.DefineLabel();
    var four = asm.DefineLabel();
    var two = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Call(asm.Lbl("rt_graphics_mode"));
    asm.And(Reg.AL, (Imm)0x7F);
    asm.Xor(Reg.CX, Reg.CX);
    asm.Cmp(Reg.AL, (Imm)0x0D);
    asm.Je(eight);
    asm.Cmp(Reg.AL, (Imm)0x0E);
    asm.Je(four);
    asm.Cmp(Reg.AL, (Imm)0x10);
    asm.Je(two);
    // The existing SCREEN text mapping uses 80-column color text.
    asm.Cmp(Reg.AL, (Imm)3);
    asm.Jne(done);
    asm.MarkLabel(eight);
    asm.Mov(Reg.CX, 7);
    asm.Jmp(done);
    asm.MarkLabel(four);
    asm.Mov(Reg.CX, 3);
    asm.Jmp(done);
    asm.MarkLabel(two);
    asm.Mov(Reg.CX, 1);
    asm.MarkLabel(done);
    asm.Pop(Reg.AX);
  }

  // Preflight explicit page arguments against the requested BASIC mode.
  // Keep the live-mode check in rt_screen_pages for calls without a mode
  // and for legacy unmapped SCREEN requests.
  private void EmitScreenPagePreflight(Assembler asm) {
    asm.MarkLabel("rt_screen_validate_pages"); // AX=mode, BX=active, DX=visual, CX=presence.
    var ready = asm.DefineLabel();
    var activeValid = asm.DefineLabel();
    var invalid = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Push(Reg.SI);
    foreach (var (mode, maximum) in new[] {
      (0, 7), (1, 0), (2, 0), (7, 7), (8, 3), (9, 1), (11, 0), (12, 0), (13, 0),
    }) {
      var next = asm.DefineLabel();
      asm.Cmp(Reg.AX, (Imm)mode);
      asm.Jne(next);
      asm.Mov(Reg.SI, maximum);
      asm.Jmp(ready);
      asm.MarkLabel(next);
    }
    asm.Jmp(done);
    asm.MarkLabel(ready);
    asm.Test(Reg.CX, (Imm)1);
    asm.Jz(activeValid);
    asm.Cmp(Reg.BX, Reg.SI);
    asm.Ja(invalid);
    asm.MarkLabel(activeValid);
    asm.Test(Reg.CX, (Imm)2);
    asm.Jz(done);
    asm.Cmp(Reg.DX, Reg.SI);
    asm.Jbe(done);
    asm.MarkLabel(invalid);
    asm.Mov(Reg.AX, 5);
    asm.Call(asm.Lbl("rt_raise"));
    asm.MarkLabel(done);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.AX);
    asm.Ret();
  }

  private void EmitGraphicsPages(Assembler asm) {
    this.EmitScreenPagePreflight(asm);
    asm.MarkLabel("rt_screen_pages"); // AX=active, DX=visual, CX=presence bits.
    var activeValid = asm.DefineLabel();
    var visualValid = asm.DefineLabel();
    var keepActive = asm.DefineLabel();
    var keepVisual = asm.DefineLabel();
    var invalid = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Mov(Reg.SI, Reg.CX);
    EmitGraphicsPageLimit(asm);
    asm.Test(Reg.SI, (Imm)1);
    asm.Jz(activeValid);
    asm.Cmp(Reg.AX, Reg.CX);
    asm.Ja(invalid);
    asm.MarkLabel(activeValid);
    asm.Test(Reg.SI, (Imm)2);
    asm.Jz(visualValid);
    asm.Cmp(Reg.DX, Reg.CX);
    asm.Ja(invalid);
    asm.MarkLabel(visualValid);
    asm.Mov(Mem.Byte(asm.Lbl("rt_page_explicit")), (Imm)1);
    asm.Mov(Mem.Word(asm.Lbl("rt_console_writer")), Imm.OffsetOf(asm.Lbl("rt_console_paged_print")));
    asm.Test(Reg.SI, (Imm)1);
    asm.Jz(keepActive);
    asm.Mov(Mem.Byte(asm.Lbl("rt_graphics_page")), Reg.AL);
    asm.MarkLabel(keepActive);
    asm.Test(Reg.SI, (Imm)2);
    asm.Jz(keepVisual);
    asm.Mov(Reg.AX, Reg.DX);
    asm.Mov(Reg.AH, (Imm)5);
    asm.Int(0x10);
    asm.MarkLabel(keepVisual);
    asm.Mov(Reg.AH, (Imm)3);
    asm.Mov(Reg.BH, Mem.Byte(asm.Lbl("rt_graphics_page")));
    asm.Int(0x10);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Mov(Reg.AL, Reg.DL);
    asm.Mov(Mem.Word(asm.Lbl("rt_col")), Reg.AX);
    asm.Mov(Mem.Byte(asm.Lbl("rt_view_active")), (Imm)0);
    asm.Jmp(done);
    asm.MarkLabel(invalid);
    asm.Mov(Reg.AX, (Imm)5);
    asm.Call(this.Raise);
    asm.MarkLabel(done);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();
  }
}
