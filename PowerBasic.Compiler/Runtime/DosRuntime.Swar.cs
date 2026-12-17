using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  private enum ByteOperation { Add, Sub, And, Or, Xor, Not }

  // One definition per label: with packed integers the O0074 byte lanes (PADDB, PSUBB and the shared
  // bitwise ops) implement the same DI=c, BX=a, SI=b, CX=count contract; SWAR words serve the rest.
  private void EmitPacked8(Assembler asm) {
    var width = this.Target.PackedIntegerWidthBytes;
    foreach (var (name, byteOpcode, _, byteOp, _, _) in _widePackedKernels) {
      if (width >= 8)
        EmitWidePackedKernel(asm, $"rt_packed8_{name}", byteOpcode, byteOp, width, elementBytes: 1);
      else
        this.EmitByteKernel(asm, $"rt_packed8_{name}", Enum.Parse<ByteOperation>(name, ignoreCase: true));
    }
    this.EmitByteKernel(asm, "rt_packed8_not", ByteOperation.Not);
  }

  /// <summary>DI=c, BX=a, SI=b, CX=byte count; all pointers near, in DS.</summary>
  private void EmitByteKernel(Assembler asm, string label, ByteOperation operation) {
    asm.MarkLabel(label);
    var width = this.Target.Has32BitGeneralPurpose ? 4 : 2;
    var acc = width == 4 ? Reg.EAX : Reg.AX;
    var scratch = width == 4 ? Reg.EDX : Reg.DX;
    var left = width == 4 ? Mem.Dword(Reg.BX) : Mem.Word(Reg.BX);
    var right = width == 4 ? Mem.Dword(Reg.SI) : Mem.Word(Reg.SI);
    var destination = width == 4 ? Mem.Dword(Reg.DI) : Mem.Word(Reg.DI);
    var tail = asm.DefineLabel();
    var top = asm.DefineLabel();
    var scalar = asm.DefineLabel();
    var done = asm.DefineLabel();

    asm.Push(Reg.CX);
    asm.Shr(Reg.CX, 1);
    if (width == 4)
      asm.Shr(Reg.CX, 1);
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(tail);
    asm.MarkLabel(top);
    asm.Mov(acc, left);
    if (operation is ByteOperation.Add or ByteOperation.Sub)
      EmitIsolatedArithmetic(asm, operation, acc, scratch, left, right, width);
    else
      EmitByteOperation(asm, operation, acc, right);
    asm.Mov(destination, acc);
    asm.Add(Reg.BX, width);
    asm.Add(Reg.SI, width);
    asm.Add(Reg.DI, width);
    asm.Loop(top);

    asm.MarkLabel(tail);
    asm.Pop(Reg.CX);
    asm.And(Reg.CX, width - 1);
    asm.Jz(done);
    asm.MarkLabel(scalar);
    asm.Mov(Reg.AL, Mem.Byte(Reg.BX));
    EmitByteOperation(asm, operation, Reg.AL, Mem.Byte(Reg.SI));
    asm.Mov(Mem.Byte(Reg.DI), Reg.AL);
    asm.Inc(Reg.BX);
    asm.Inc(Reg.SI);
    asm.Inc(Reg.DI);
    asm.Loop(scalar);
    asm.MarkLabel(done);
    asm.Ret();
  }

  private static void EmitIsolatedArithmetic(Assembler asm, ByteOperation operation, Reg acc,
      Reg scratch, Mem left, Mem right, int width) {
    var high = width == 4 ? unchecked((int)0x80808080) : 0x8080;
    var low = width == 4 ? 0x7f7f7f7f : 0x7f7f;
    asm.Mov(scratch, right);
    asm.And(scratch, low);
    if (operation == ByteOperation.Add) {
      // The sum of two seven-bit fields fits in one byte.
      asm.And(acc, low);
      asm.Add(acc, scratch);
    } else {
      // A set high bit prevents a borrow from leaving each byte.
      asm.Or(acc, high);
      asm.Sub(acc, scratch);
    }
    // Both original operands are still in memory, even for an in-place loop.
    asm.Mov(scratch, left);
    asm.Xor(scratch, right);
    asm.And(scratch, high);
    if (operation == ByteOperation.Sub)
      asm.Xor(scratch, high);
    asm.Xor(acc, scratch);
  }

  private static void EmitByteOperation(Assembler asm, ByteOperation operation, Reg acc, Mem right) {
    switch (operation) {
      case ByteOperation.Add: asm.Add(acc, right); break;
      case ByteOperation.Sub: asm.Sub(acc, right); break;
      case ByteOperation.And: asm.And(acc, right); break;
      case ByteOperation.Or: asm.Or(acc, right); break;
      case ByteOperation.Xor: asm.Xor(acc, right); break;
      case ByteOperation.Not: asm.Not(acc); break;
    }
  }
}
