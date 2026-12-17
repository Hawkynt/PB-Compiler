using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  private RuntimeTarget _target = RuntimeTarget.Baseline;

  /// <summary>The normalized architecture/feature surface available to every emitted runtime section.</summary>
  public RuntimeTarget Target {
    get => this._target;
    set {
      this._target = value;
      this.Cpu386 = value.Has32BitGeneralPurpose;
    }
  }

  /// <summary>
  /// Whether the runtime may trade bytes for cycles - widening a bulk step, taking a native 32-bit
  /// divide instead of the legacy one. This is the <c>$OPTIMIZE</c> question and is deliberately
  /// separate from <see cref="Target"/>, which answers the <c>$CPU</c>/<c>$FLOAT</c> one. The two
  /// must not be conflated: with optimization off the runtime still honours the declared target for
  /// what it may legally encode - native x87 for <c>$FLOAT NPX</c>, the SSE/AVX architectural state -
  /// yet must not rewrite a copy the user did not ask to have rewritten.
  /// </summary>
  public bool EnableTargetOptimizations { get; set; }

  /// <summary>O0142: minimum byte count permitted by the target cost model, or null to disable.</summary>
  internal int? NonTemporalStoreThresholdBytes { get; set; }
  /// <summary>O0244: the target encoding cost model, or null when optimization is disabled.</summary>
  internal TargetCost? MicroOpSelectionCost { get; set; }

  /// <summary>Counted branch whose arithmetic flags are dead on both successors.
  /// Keep literal LOOP emission separate: unlike DEC, LOOP preserves all flags.</summary>
  private void EmitCountedBranchDeadFlags(Assembler asm, Label target) {
    // Same policy as Assembler.LoopWithDeadFlags (O0092): only a SPEED objective may expand LOOP.
    if (this.MicroOpSelectionCost is not { Objective: CostObjective.Speed } cost || cost.PreferLoopInstruction) {
      asm.Loop(target);
      return;
    }

    asm.Dec(Reg.CX);
    asm.Jnz(target);
  }

  /// <summary>Permit the conditional 32/80-byte planar PAINT prefetch, independently of other optimizations.</summary>
  public bool EnableAdaptivePaintPrefetch { get; set; } = true;

  /// <summary>True when a 32-bit-wide step is both encodable on the target and wanted here.</summary>
  private bool Use32BitFastPath => this.EnableTargetOptimizations && this.Target.Has32BitGeneralPurpose;

  /// <summary>The bulk vector width to use, or zero when this compilation declines the trade.</summary>
  private int BulkVectorWidthBytes => this.EnableTargetOptimizations ? this.Target.MaxRuntimeBulkVectorWidthBytes : 0;

  /// <summary>
  /// Copies as many complete vectors as worthwhile from DS:SI to ES:DI, leaves the byte remainder in
  /// CX and preserves the vector register it borrows. The save lives on SS rather than in runtime BSS,
  /// so even the entry-time BSS zeroer can use the same machinery safely.
  /// </summary>
  private void EmitVectorCopyPrefix(Assembler asm) {
    var width = this.BulkVectorWidthBytes;
    if (width < 16 || PreferredBulkVector(this.Target) is not { } vector)
      return;

    var scalarTail = asm.DefineLabel();
    var loop = asm.DefineLabel();
    asm.Cmp(Reg.CX, width * 2); // do not pay spill/restore for one vector
    asm.Jb(scalarTail);

    this.SpillVector(asm, vector, width);
    asm.MarkLabel(loop);
    LoadVector(asm, vector, Mem.At(Reg.SI));
    StoreVector(asm, Mem.At(Reg.DI).Es(), vector);
    asm.Add(Reg.SI, width);
    asm.Add(Reg.DI, width);
    asm.Sub(Reg.CX, width);
    asm.Cmp(Reg.CX, width);
    asm.Jae(loop);
    this.RestoreVector(asm, vector, width);

    asm.MarkLabel(scalarTail);
  }

  /// <summary>
  /// Zeroes as many complete vectors as worthwhile at ES:DI. CX counts units rather than bytes and
  /// is left holding the scalar tail. The borrowed vector register is restored exactly.
  /// </summary>
  private void EmitVectorZeroPrefix(Assembler asm, int unitBytes) {
    var width = this.BulkVectorWidthBytes;
    if (width < 16 || PreferredBulkVector(this.Target) is not { } vector)
      return;

    var unitsPerVector = width / unitBytes;
    var scalarTail = asm.DefineLabel();
    var loop = asm.DefineLabel();
    asm.Cmp(Reg.CX, unitsPerVector * 2);
    asm.Jb(scalarTail);

    this.SpillVector(asm, vector, width);
    asm.VectorZeroTarget(vector);
    asm.MarkLabel(loop);
    StoreVector(asm, Mem.At(Reg.DI).Es(), vector);
    asm.Add(Reg.DI, width);
    asm.Sub(Reg.CX, unitsPerVector);
    asm.Cmp(Reg.CX, unitsPerVector);
    asm.Jae(loop);
    this.RestoreVector(asm, vector, width);

    asm.MarkLabel(scalarTail);
  }

  /// <summary>Streams complete aligned vectors of zeroes into newly allocated array RAM.
  /// AL is zero on entry; CX/DI describe the remaining ordinary byte tail on exit.</summary>
  private void EmitStreamingArrayZeroPrefix(Assembler asm) {
    if (!this.EnableTargetOptimizations || !this.Target.HasSse
        || this.NonTemporalStoreThresholdBytes is not { } threshold)
      return;

    var scalar = asm.DefineLabel();
    var peel = asm.DefineLabel();
    var aligned = asm.DefineLabel();
    var loop = asm.DefineLabel();
    asm.Cmp(Reg.CX, (Imm)threshold);
    asm.Jb(scalar);

    // In real mode ES has a paragraph-aligned base. The threshold guarantees enough
    // bytes to peel at most fifteen before entering the complete-vector loop.
    asm.MarkLabel(peel);
    asm.Test(Reg.DI, (Imm)15);
    asm.Jz(aligned);
    asm.Stosb();
    asm.Dec(Reg.CX);
    asm.Jmp(peel);
    asm.MarkLabel(aligned);

    // Legacy SSE encodings preserve the upper lanes on AVX targets as well.
    const Reg vector = Reg.XMM0;
    this.SpillVector(asm, vector, 16);
    asm.VectorZeroTarget(vector);
    asm.MarkLabel(loop);
    asm.MovntpsTargetStore(Mem.At(Reg.DI).Es(), vector);
    asm.Add(Reg.DI, 16);
    asm.Sub(Reg.CX, 16);
    asm.Cmp(Reg.CX, 16);
    asm.Jae(loop);
    asm.Sfence();
    this.RestoreVector(asm, vector, 16);

    asm.MarkLabel(scalar);
    asm.Xor(Reg.AL, Reg.AL); // restore the legacy flags before the ordinary tail
  }

  /// <summary>Zero-fills CX bytes at ES:DI, using vector, DWORD, then byte stores as available.</summary>
  private void EmitRepStosbZeroWidened(Assembler asm) {
    this.EmitVectorZeroPrefix(asm, unitBytes: 1);
    if (!this.Use32BitFastPath) {
      asm.Xor(Reg.AL, Reg.AL);
      asm.Rep();
      asm.Stosb();
      return;
    }

    asm.Xor(Reg.EAX, Reg.EAX);
    asm.Push(Reg.CX);
    asm.Shr(Reg.CX, 2);
    asm.Rep();
    asm.Stosd();
    asm.Pop(Reg.CX);
    asm.And(Reg.CX, (Imm)3);
    asm.Rep();
    asm.Stosb();
  }

  private void SpillVector(Assembler asm, Reg vector, int width) {
    asm.Push(Reg.BP);
    asm.Mov(Reg.BP, Reg.SP);
    asm.Sub(Reg.SP, width);
    StoreVector(asm, Mem.At(Reg.BP, -width).Ss(), vector);
  }

  private void RestoreVector(Assembler asm, Reg vector, int width) {
    LoadVector(asm, vector, Mem.At(Reg.BP, -width).Ss());
    asm.Mov(Reg.SP, Reg.BP);
    asm.Pop(Reg.BP);
  }

  private static Reg? PreferredBulkVector(RuntimeTarget target) => target.MaxRuntimeBulkVectorWidthBytes switch {
    >= 64 => Reg.ZMM0,
    >= 32 => Reg.YMM0,
    >= 16 => Reg.XMM0,
    _ => null,
  };

  private static void LoadVector(Assembler asm, Reg vector, Mem source) {
    if (vector.IsZmm())
      asm.Vmovdqu512Target(vector, source);
    else if (vector.IsYmm())
      asm.VmovdquTarget(vector, source);
    else
      asm.MovupsTarget(vector, source); // SSE1 is sufficient for an untyped 16-byte copy.
  }

  private static void StoreVector(Assembler asm, Mem destination, Reg vector) {
    if (vector.IsZmm())
      asm.Vmovdqu512TargetStore(destination, vector);
    else if (vector.IsYmm())
      asm.VmovdquTargetStore(destination, vector);
    else
      asm.MovupsTargetStore(destination, vector);
  }
}
