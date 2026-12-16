using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {

  /// <summary>DI = destination, BX/SI = compared arrays, AX/DX = true/false arrays, CX = trip count.</summary>
  private void EmitPacked16Blend(Assembler asm) {
    var width = Math.Min(16, this.Target.PackedIntegerWidthBytes);
    foreach (var (suffix, predicate) in _zeroPredicates.Concat(
        _extraWordPredicates.Where(p => p.Predicate is IrCmpPred.Ugt or IrCmpPred.Uge or IrCmpPred.Ult or IrCmpPred.Ule)))
      EmitBlendKernel(asm, "rt_packed16_blend_" + suffix, width, predicate);
  }

  private static void EmitBlendKernel(Assembler asm, string label, int width, IrCmpPred predicate) {
    asm.MarkLabel(label);
    if (width > 0) {
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);
      for (var lanes = width / 2; lanes > 1; lanes >>= 1)
        asm.Shr(Reg.CX, 1);
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      asm.MarkLabel(top);
      EmitBlendVector(asm, width == 16, predicate);
      AdvanceBlendPointers(asm, width);
      asm.Loop(top);
      if (width == 8)
        asm.Emms();
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width / 2 - 1);
    }
    EmitBlendTail(asm, predicate);
  }

  private static void AdvanceBlendPointers(Assembler asm, int bytes) {
    asm.Add(Reg.BX, bytes);
    asm.Add(Reg.SI, bytes);
    asm.Add(Reg.AX, bytes);
    asm.Add(Reg.DX, bytes);
    asm.Add(Reg.DI, bytes);
  }

  private static void EmitBlendVector(Assembler asm, bool xmm, IrCmpPred predicate) {
    var (mask, right, scratch) = xmm ? (Reg.XMM0, Reg.XMM1, Reg.XMM2) : (Reg.MM0, Reg.MM1, Reg.MM2);
    LoadWordVector(asm, mask, Reg.BX, xmm);
    LoadWordVector(asm, right, Reg.SI, xmm);
    EmitWordMask(asm, mask, right, scratch, predicate, xmm);
    // AX and DX carry near pointers but cannot address memory in 16-bit mode.
    asm.Push(Reg.BX);
    asm.Mov(Reg.BX, Reg.AX);
    LoadWordVector(asm, right, Reg.BX, xmm);
    asm.Mov(Reg.BX, Reg.DX);
    LoadWordVector(asm, scratch, Reg.BX, xmm);
    asm.Pop(Reg.BX);
    asm.EmitPacked(0xDB, right, mask);
    asm.EmitPacked(0xDF, mask, scratch);
    asm.EmitPacked(0xEB, mask, right);
    if (xmm)
      asm.MovdquStore(Mem.At(Reg.DI), mask);
    else
      asm.MovqStore(Mem.At(Reg.DI), mask);
  }

  private static void EmitBlendTail(Assembler asm, IrCmpPred predicate) {
    var done = asm.DefineLabel();
    var word = asm.DefineLabel();
    var other = asm.DefineLabel();
    var selected = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(word);
    asm.Push(Reg.BX);
    asm.Push(Reg.DI);
    asm.Mov(Reg.DI, Mem.Word(Reg.BX));
    asm.Cmp(Reg.DI, Mem.Word(Reg.SI));
    EmitBranchWhenFalse(asm, predicate, other);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Jmp(selected);
    asm.MarkLabel(other);
    asm.Mov(Reg.BX, Reg.DX);
    asm.MarkLabel(selected);
    asm.Mov(Reg.BX, Mem.Word(Reg.BX));
    asm.Pop(Reg.DI);
    asm.Mov(Mem.Word(Reg.DI), Reg.BX);
    asm.Pop(Reg.BX);
    AdvanceBlendPointers(asm, 2);
    asm.Loop(word);
    asm.MarkLabel(done);
    asm.Ret();
  }
}
