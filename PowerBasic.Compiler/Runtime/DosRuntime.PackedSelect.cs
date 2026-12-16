using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {

  // Each variant is independently trimmable; no unused selection kernel enters an executable.
  private IEnumerable<(string Name, Action<Assembler> Emit)> PackedSelectSections() {
    foreach (var kind in PackedSelectKind.All)
      yield return (kind.Label, asm => this.EmitPackedSelect(asm, kind));
  }

  // DI=destination, BX/SI=compare operands, AX/DX=selected operands, CX=word count.
  private void EmitPackedSelect(Assembler asm, PackedSelectKind kind) {
    asm.MarkLabel(kind.Label);
    var width = this.Target.HasSse2 ? 16 : this.Target.HasMmx ? 8 : 0;
    if (width != 0) {
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);
      for (var i = 0; i < (width == 16 ? 3 : 2); ++i)
        asm.Shr(Reg.CX, 1);
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      asm.MarkLabel(top);
      EmitSelectVector(asm, kind, width);
      StepSelectPointers(asm, kind, width);
      asm.Loop(top);
      if (width == 8)
        asm.Emms();
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, width / 2 - 1);
    }
    EmitSelectTail(asm, kind);
  }

  private static void EmitSelectVector(Assembler asm, PackedSelectKind kind, int width) {
    var (left, right, yes, no) = width == 16
      ? (Reg.XMM0, Reg.XMM1, Reg.XMM2, Reg.XMM3) : (Reg.MM0, Reg.MM1, Reg.MM2, Reg.MM3);
    void Load(Reg vector, Reg address) {
      if (width == 16)
        asm.Movdqu(vector, Mem.At(address));
      else
        asm.Movq(vector, Mem.At(address));
    }

    Load(left, Reg.BX);
    if (kind.ZeroCompare)
      asm.EmitPacked(0xEF, right, right); // PXOR
    else
      Load(right, Reg.SI);
    var reversed = kind.Predicate is IrCmpPred.Slt or IrCmpPred.Sge;
    var inverted = kind.Predicate is IrCmpPred.Ne or IrCmpPred.Sle or IrCmpPred.Sge;
    var mask = reversed ? right : left;
    var other = reversed ? left : right;
    asm.EmitPacked(kind.Predicate is IrCmpPred.Eq or IrCmpPred.Ne ? (byte)0x75 : (byte)0x65, mask, other);

    // Load both arms before the store; explicit unaligned loads also keep the SSE2 compare register-only.
    asm.Push(Reg.DI);
    asm.Mov(Reg.DI, Reg.AX);
    Load(yes, Reg.DI);
    if (!kind.ZeroFalse) {
      asm.Mov(Reg.DI, Reg.DX);
      Load(no, Reg.DI);
    }
    asm.Pop(Reg.DI);
    Reg result;
    if (kind.ZeroFalse && inverted) {
      asm.EmitPacked(0xDF, mask, yes); // PANDN: ~mask & yes
      result = mask;
    } else {
      if (inverted)
        (yes, no) = (no, yes);
      asm.EmitPacked(0xDB, yes, mask); // PAND
      if (!kind.ZeroFalse) {
        asm.EmitPacked(0xDF, mask, no);
        asm.EmitPacked(0xEB, yes, mask); // POR
      }
      result = yes;
    }
    if (width == 16)
      asm.MovdquStore(Mem.At(Reg.DI), result);
    else
      asm.MovqStore(Mem.At(Reg.DI), result);
  }

  private static void EmitSelectTail(Assembler asm, PackedSelectKind kind) {
    var done = asm.DefineLabel();
    var word = asm.DefineLabel();
    var yes = asm.DefineLabel();
    var store = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(word);
    asm.Push(Reg.BX);
    asm.Push(Reg.DI);
    asm.Push(Reg.AX);
    asm.Mov(Reg.DI, Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    if (kind.ZeroCompare)
      asm.Cmp(Reg.AX, 0);
    else
      asm.Cmp(Reg.AX, Mem.Word(Reg.SI));
    switch (kind.Predicate) {
      case IrCmpPred.Eq: asm.Je(yes); break;
      case IrCmpPred.Ne: asm.Jne(yes); break;
      case IrCmpPred.Sgt: asm.Jg(yes); break;
      case IrCmpPred.Sge: asm.Jge(yes); break;
      case IrCmpPred.Slt: asm.Jl(yes); break;
      case IrCmpPred.Sle: asm.Jle(yes); break;
    }
    if (kind.ZeroFalse)
      asm.Xor(Reg.BX, Reg.BX);
    else {
      asm.Mov(Reg.DI, Reg.DX);
      asm.Mov(Reg.BX, Mem.Word(Reg.DI));
    }
    asm.Jmp(store);
    asm.MarkLabel(yes);
    asm.Mov(Reg.BX, Mem.Word(Reg.DI));
    asm.MarkLabel(store);
    asm.Pop(Reg.AX);
    asm.Pop(Reg.DI);
    asm.Mov(Mem.Word(Reg.DI), Reg.BX);
    asm.Pop(Reg.BX);
    StepSelectPointers(asm, kind, 2);
    asm.Loop(word);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private static void StepSelectPointers(Assembler asm, PackedSelectKind kind, int bytes) {
    asm.Add(Reg.DI, bytes);
    asm.Add(Reg.BX, bytes);
    if (!kind.ZeroCompare)
      asm.Add(Reg.SI, bytes);
    asm.Add(Reg.AX, bytes);
    if (!kind.ZeroFalse)
      asm.Add(Reg.DX, bytes);
  }
}
