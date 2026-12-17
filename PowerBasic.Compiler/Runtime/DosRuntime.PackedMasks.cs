using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {

  private static readonly (string Suffix, IrCmpPred Predicate)[] _extraWordPredicates = [
    ("ne", IrCmpPred.Ne), ("le", IrCmpPred.Sle), ("ge", IrCmpPred.Sge),
    ("ugt", IrCmpPred.Ugt), ("uge", IrCmpPred.Uge), ("ult", IrCmpPred.Ult), ("ule", IrCmpPred.Ule),
  ];

  private static readonly (string Suffix, IrCmpPred Predicate)[] _zeroPredicates = [
    ("eq", IrCmpPred.Eq), ("ne", IrCmpPred.Ne), ("gt", IrCmpPred.Sgt),
    ("ge", IrCmpPred.Sge), ("lt", IrCmpPred.Slt), ("le", IrCmpPred.Sle),
  ];

  private void EmitPacked16Predicates(Assembler asm) {
    var width = Math.Min(16, this.Target.PackedIntegerWidthBytes);
    foreach (var (suffix, predicate) in _extraWordPredicates)
      this.EmitPackedKernel(asm, "rt_packed16_" + suffix, a => EmitScalarMask(a, predicate), width,
        (a, vector) => EmitLoadedWordMask(a, vector, predicate));
  }

  private void EmitPacked16ZeroSelect(Assembler asm) {
    var width = Math.Min(16, this.Target.PackedIntegerWidthBytes);
    foreach (var (suffix, predicate) in _zeroPredicates)
      this.EmitPackedKernel(asm, "rt_packed16_select0_" + suffix, a => EmitScalarZeroSelect(a, predicate), width,
        (a, vector) => EmitVectorZeroSelect(a, vector, predicate));
  }

  private void EmitPacked16UnsignedMinMax(Assembler asm) {
    var width = Math.Min(16, this.Target.PackedIntegerWidthBytes);
    this.EmitPackedKernel(asm, "rt_packed16_umin", a => EmitScalarUnsignedMinMax(a, IrCmpPred.Ult), width,
      (a, vector) => EmitVectorUnsignedMinMax(a, vector, IrCmpPred.Ult));
    this.EmitPackedKernel(asm, "rt_packed16_umax", a => EmitScalarUnsignedMinMax(a, IrCmpPred.Ugt), width,
      (a, vector) => EmitVectorUnsignedMinMax(a, vector, IrCmpPred.Ugt));
  }

  private static void EmitBranchWhenFalse(Assembler asm, IrCmpPred predicate, Label target) {
    switch (predicate) {
      case IrCmpPred.Eq: asm.Jne(target); break;
      case IrCmpPred.Ne: asm.Je(target); break;
      case IrCmpPred.Sgt: asm.Jle(target); break;
      case IrCmpPred.Sge: asm.Jl(target); break;
      case IrCmpPred.Slt: asm.Jge(target); break;
      case IrCmpPred.Sle: asm.Jg(target); break;
      case IrCmpPred.Ugt: asm.Jbe(target); break;
      case IrCmpPred.Uge: asm.Jb(target); break;
      case IrCmpPred.Ult: asm.Jae(target); break;
      case IrCmpPred.Ule: asm.Ja(target); break;
      default: throw new ArgumentOutOfRangeException(nameof(predicate));
    }
  }

  private static void EmitScalarMask(Assembler asm, IrCmpPred predicate) {
    var done = asm.DefineLabel();
    asm.Cmp(Reg.AX, Mem.Word(Reg.SI));
    asm.Mov(Reg.AX, 0);
    EmitBranchWhenFalse(asm, predicate, done);
    asm.Mov(Reg.AX, -1);
    asm.MarkLabel(done);
  }

  private static void EmitScalarZeroSelect(Assembler asm, IrCmpPred predicate) {
    var zero = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Cmp(Reg.AX, 0);
    EmitBranchWhenFalse(asm, predicate, zero);
    asm.Mov(Reg.AX, Mem.Word(Reg.SI));
    asm.Jmp(done);
    asm.MarkLabel(zero);
    asm.Xor(Reg.AX, Reg.AX);
    asm.MarkLabel(done);
  }

  private static void EmitScalarUnsignedMinMax(Assembler asm, IrCmpPred predicate) {
    var other = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Cmp(Reg.AX, Mem.Word(Reg.SI));
    EmitBranchWhenFalse(asm, predicate, other);
    asm.Jmp(done);
    asm.MarkLabel(other);
    asm.Mov(Reg.AX, Mem.Word(Reg.SI));
    asm.MarkLabel(done);
  }

  private static (Reg Right, Reg Scratch) WordMaskRegisters(Reg vector)
    => vector == Reg.XMM0 ? (Reg.XMM1, Reg.XMM2) : (Reg.MM1, Reg.MM2);

  private static void LoadWordVector(Assembler asm, Reg vector, Reg pointer, bool xmm) {
    if (xmm)
      asm.Movdqu(vector, Mem.At(pointer));
    else
      asm.Movq(vector, Mem.At(pointer));
  }

  private static void CopyWordVector(Assembler asm, Reg destination, Reg source, bool xmm) {
    if (xmm)
      asm.Movdqa(destination, source);
    else
      asm.Movq(destination, source);
  }

  private static void EmitLoadedWordMask(Assembler asm, Reg vector, IrCmpPred predicate) {
    var xmm = vector == Reg.XMM0;
    var (right, scratch) = WordMaskRegisters(vector);
    LoadWordVector(asm, right, Reg.SI, xmm);
    EmitWordMask(asm, vector, right, scratch, predicate, xmm);
  }

  private static void EmitVectorZeroSelect(Assembler asm, Reg vector, IrCmpPred predicate) {
    var xmm = vector == Reg.XMM0;
    var (right, scratch) = WordMaskRegisters(vector);
    asm.EmitPacked(0xEF, right, right);
    EmitWordMask(asm, vector, right, scratch, predicate, xmm);
    LoadWordVector(asm, right, Reg.SI, xmm);
    asm.EmitPacked(0xDB, vector, right);
  }

  private static void EmitVectorUnsignedMinMax(Assembler asm, Reg vector, IrCmpPred predicate) {
    var xmm = vector == Reg.XMM0;
    var (right, scratch) = WordMaskRegisters(vector);
    LoadWordVector(asm, right, Reg.SI, xmm);
    EmitWordMask(asm, vector, right, scratch, predicate, xmm);
    LoadWordVector(asm, scratch, Reg.BX, xmm);
    LoadWordVector(asm, right, Reg.SI, xmm);
    asm.EmitPacked(0xDB, scratch, vector);
    asm.EmitPacked(0xDF, vector, right);
    asm.EmitPacked(0xEB, vector, scratch);
  }

  /// <summary>Leaves a word-wide truth mask in left; right and scratch are dead afterwards.</summary>
  private static void EmitWordMask(Assembler asm, Reg left, Reg right, Reg scratch, IrCmpPred predicate, bool xmm) {
    if (predicate is IrCmpPred.Ugt or IrCmpPred.Uge or IrCmpPred.Ult or IrCmpPred.Ule) {
      // Flipping the sign bit maps unsigned order to signed order without changing equality.
      asm.EmitPacked(0x75, scratch, scratch);
      if (xmm)
        asm.PsllwX(scratch, 15);
      else
        asm.Psllw(scratch, 15);
      asm.EmitPacked(0xEF, left, scratch);
      asm.EmitPacked(0xEF, right, scratch);
    }
    var reverse = predicate is IrCmpPred.Slt or IrCmpPred.Sge or IrCmpPred.Ult or IrCmpPred.Uge;
    var (destination, source) = reverse ? (right, left) : (left, right);
    var opcode = predicate is IrCmpPred.Eq or IrCmpPred.Ne ? (byte)0x75 : (byte)0x65;
    asm.EmitPacked(opcode, destination, source);
    if (predicate is IrCmpPred.Ne or IrCmpPred.Sle or IrCmpPred.Sge or IrCmpPred.Ule or IrCmpPred.Uge) {
      asm.EmitPacked(0x75, scratch, scratch);
      asm.EmitPacked(0xEF, destination, scratch);
    }
    if (reverse)
      CopyWordVector(asm, left, destination, xmm);
  }
}
