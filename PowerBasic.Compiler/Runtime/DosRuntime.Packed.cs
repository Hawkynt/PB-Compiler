using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {

  /// <summary>The packed 16-bit kernels: routine label, the SIMD opcode (0F xx), and the scalar twin.</summary>
  private static readonly (string Label, byte Packed, Action<Assembler> Scalar)[] _packedKernels = [
    ("rt_packed16_add", 0xFD, asm => asm.Add(Reg.AX, Mem.Word(Reg.SI))),    // PADDW
    ("rt_packed16_sub", 0xF9, asm => asm.Sub(Reg.AX, Mem.Word(Reg.SI))),    // PSUBW
    ("rt_packed16_and", 0xDB, asm => asm.And(Reg.AX, Mem.Word(Reg.SI))),    // PAND
    ("rt_packed16_or", 0xEB, asm => asm.Or(Reg.AX, Mem.Word(Reg.SI))),      // POR
    ("rt_packed16_xor", 0xEF, asm => asm.Xor(Reg.AX, Mem.Word(Reg.SI))),    // PXOR
    ("rt_packed16_mul", 0xD5, asm => asm.Imul(Mem.Word(Reg.SI))),           // PMULLW; IMUL keeps the low word in AX
  ];

  /// <summary>
  /// R4 packed kernels, the target half of <c>Ir.Passes.PackedLoopVectorization</c>:
  /// <c>c(i) = a(i) OP b(i)</c> for CX 16-bit elements, DI -&gt; c, BX -&gt; a, SI -&gt; b, all in DS.
  ///
  /// <para>
  /// Each runs as many whole vectors as fit through the widest register the target declares - ZMM,
  /// YMM, XMM or MMX, the same order the direct emitter's vectoriser chose - then the remaining
  /// elements one word at a time. Every packed op is per-lane and wraps exactly like its scalar
  /// instruction, so the result is the loop's. MMX shares the x87 register file and is released with
  /// EMMS before returning; the wider registers are not the FPU's. A target without SIMD still gets the
  /// routine, as the scalar loop alone: the section's labels have to exist for the runtime trimmer's
  /// probe, which emits the runtime for the baseline CPU.
  /// </para>
  /// </summary>
  private void EmitPacked16(Assembler asm) {
    foreach (var (label, packed, scalar) in _packedKernels)
      this.EmitPackedKernel(asm, label, packed, scalar);
    EmitCheckedKernel(asm, "rt_packed16_add_checked", "rt_packed16_add", a => a.Add(Reg.AX, Mem.Word(Reg.SI)));
    EmitCheckedKernel(asm, "rt_packed16_sub_checked", "rt_packed16_sub", a => a.Sub(Reg.AX, Mem.Word(Reg.SI)));
  }

  /// <summary>
  /// O0308: the same registers as the plain kernel, answering AX = 0 when every element's sum or
  /// difference fits (and then computing them packed), or AX = 1 - having written nothing - when one
  /// overflows, so the caller's checked loop runs and raises Error 6 where it always did. The scan is
  /// the scalar instruction itself with JO, which is exactly the condition the loop tests.
  /// </summary>
  private static void EmitCheckedKernel(Assembler asm, string label, string plain, Action<Assembler> operation) {
    asm.MarkLabel(label);
    var scan = asm.DefineLabel();
    var clean = asm.DefineLabel();
    var overflow = asm.DefineLabel();
    asm.Push(Reg.BX);
    asm.Push(Reg.SI);
    asm.Push(Reg.CX);
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(clean);
    asm.MarkLabel(scan);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    operation(asm);
    asm.Jo(overflow);
    asm.Add(Reg.BX, 2);
    asm.Add(Reg.SI, 2);
    asm.Loop(scan);
    asm.MarkLabel(clean);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.BX);
    asm.Call(asm.Lbl(plain));
    asm.Xor(Reg.AX, Reg.AX);
    asm.Ret();
    asm.MarkLabel(overflow);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.BX);
    asm.Mov(Reg.AX, 1);
    asm.Ret();
  }

  private void EmitPackedMultiplyAdd(Assembler asm)
    => this.EmitPackedKernel(asm, "rt_packed16_madd", 0xD5, a => a.Imul(Mem.Word(Reg.SI)), true);

  private void EmitPackedKernel(Assembler asm, string label, byte packed, Action<Assembler> scalar)
    => this.EmitPackedKernel(asm, label, packed, scalar, false);

  private void EmitPackedKernel(Assembler asm, string label, byte packed, Action<Assembler> scalar, bool multiplyAdd) {
    asm.MarkLabel(label);
    if (multiplyAdd) {
      // The fifth near pointer arrives in AX. BP keeps it across scalar IMUL (which writes DX:AX).
      // Swap through BX when addressing it, so memory still uses DS rather than BP's default SS.
      asm.Push(Reg.BP);
      asm.Mov(Reg.BP, Reg.AX);
    }
    var width = this.Target.PackedIntegerWidthBytes;
    if (width > 0) {
      var (vector, laneShift) = width switch {
        64 => (Reg.ZMM0, 5),
        32 => (Reg.YMM0, 4),
        16 => (Reg.XMM0, 3),
        _ => (Reg.MM0, 2),
      };
      var lanes = Enumerable.Range(0, width / 2).ToArray();
      var tail = asm.DefineLabel();
      var top = asm.DefineLabel();
      asm.Push(Reg.CX);                            // the element count, for the tail
      for (var k = 0; k < laneShift; ++k)
        asm.Shr(Reg.CX, 1);                         // whole vectors
      asm.Or(Reg.CX, Reg.CX);
      asm.Jz(tail);
      asm.MarkLabel(top);
      EmitVectorLoad(asm, width, vector);
      vector = EmitVectorOperation(asm, width, vector, packed, Reg.SI, multiplyAdd, lanes);
      if (multiplyAdd) {
        asm.Xchg(Reg.BX, Reg.BP);
        vector = EmitVectorOperation(asm, width, vector, 0xFD, Reg.BX, true, lanes);
        asm.Xchg(Reg.BX, Reg.BP);
        asm.Add(Reg.BP, width);
      }
      EmitVectorStore(asm, width, vector);
      asm.Add(Reg.BX, width);
      asm.Add(Reg.SI, width);
      asm.Add(Reg.DI, width);
      asm.Loop(top);
      if (width == 8)
        asm.Emms();                                 // MMX aliases the x87 stack
      asm.MarkLabel(tail);
      asm.Pop(Reg.CX);
      asm.And(Reg.CX, (width / 2) - 1);             // the elements no whole vector covered
    }

    var done = asm.DefineLabel();
    var word = asm.DefineLabel();
    asm.Or(Reg.CX, Reg.CX);
    asm.Jz(done);
    asm.MarkLabel(word);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    scalar(asm);
    if (multiplyAdd) {
      asm.Xchg(Reg.BX, Reg.BP);
      asm.Add(Reg.AX, Mem.Word(Reg.BX));
      asm.Xchg(Reg.BX, Reg.BP);
      asm.Add(Reg.BP, 2);
    }
    asm.Mov(Mem.Word(Reg.DI), Reg.AX);
    asm.Add(Reg.BX, 2);
    asm.Add(Reg.SI, 2);
    asm.Add(Reg.DI, 2);
    asm.Loop(word);
    asm.MarkLabel(done);
    if (multiplyAdd)
      asm.Pop(Reg.BP);
    asm.Ret();
  }

  private static void EmitVectorLoad(Assembler asm, int width, Reg vector) {
    switch (width) {
      case 64: asm.Vmovdqu512(vector, Mem.At(Reg.BX)); break;
      case 32: asm.Vmovdqu(vector, Mem.At(Reg.BX)); break;
      case 16: asm.Movdqu(vector, Mem.At(Reg.BX)); break;
      default: asm.Movq(vector, Mem.At(Reg.BX)); break;
    }
  }

  // Every intermediate owns the same ordered lanes and dies at the next operation. The legacy
  // destination must be tied to the first source; the three-operand forms can choose that same
  // register without a move. Legacy SSE2 arithmetic requires an aligned memory operand, so the
  // new chain loads each potentially unaligned right operand into a separate scratch register.
  private static Reg EmitVectorOperation(Assembler asm, int width, Reg vector, byte op, Reg source,
      bool chain, ReadOnlyMemory<int> lanes) {
    var memory = Mem.At(source);
    Reg? scratch = width == 16 && chain ? Reg.XMM1 : null;
    // The accumulator's last use is this operation; the matcher established that the
    // intermediate does not escape. All the loads have the same logical lane order.
    var plan = PackedLaneAllocator.Allocate(new(vector, lanes, true), new(scratch, lanes, true),
      lanes.Span, free: null, destructive: width <= 16, commutative: false)
      ?? throw new InvalidOperationException("The packed kernel has no compatible accumulator.");
    if (scratch is { } register)
      asm.Movdqu(register, memory);
    switch (width) {
      case 64: asm.EvexPacked(op, plan.Destination, plan.FirstSource, memory); break;
      case 32: asm.VexPacked(op, plan.Destination, plan.FirstSource, memory); break;
      default:
        if (plan.SecondSource is { } second)
          asm.EmitPacked(op, plan.Destination, second);
        else
          asm.EmitPacked(op, plan.Destination, memory);
        break;
    }
    return plan.Destination;
  }

  private static void EmitVectorStore(Assembler asm, int width, Reg vector) {
    switch (width) {
      case 64: asm.Vmovdqu512Store(Mem.At(Reg.DI), vector); break;
      case 32: asm.VmovdquStore(Mem.At(Reg.DI), vector); break;
      case 16: asm.MovdquStore(Mem.At(Reg.DI), vector); break;
      default: asm.MovqStore(Mem.At(Reg.DI), vector); break;
    }
  }
}
