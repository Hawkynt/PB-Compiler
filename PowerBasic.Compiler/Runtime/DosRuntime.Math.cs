using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

public sealed partial class DosRuntime {
  private void EmitPow(Assembler asm) {
    this.Pow = asm.MarkLabel("rt_pow");
    asm.Fxch();
    asm.Fld1();
    asm.Fxch();
    asm.Fyl2x();
    asm.Fmulp();
    asm.MarkLabel("rt_pow2");
    asm.Fld(St.St0);
    asm.Frndint();
    asm.Fxch();
    asm.Fsub(St.St0, St.St1);
    asm.F2xm1();
    asm.Fld1();
    asm.Faddp();
    asm.Fscale();
    asm.Fstp(St.St1);
    asm.Ret();
  }

  /// <summary>
  /// <c>rt_rndaway</c>: ST(0) rounded half AWAY from zero, the BASCOM lineage's float-to-integer rule
  /// (QuickBASIC 1.0-3.0, BASICA/GW). <c>CINT(2.5)</c> is 3 and <c>CINT(-2.5)</c> is -3, where PB and
  /// QB 4.x take the FPU's round-to-nearest-EVEN and answer 2 and -2.
  ///
  /// <para>
  /// A section of its own, deliberately. The trimmer works at section granularity and emits only what
  /// a program references, so putting this beside <c>rt_trunc</c> in "rounding" would add its bytes to
  /// every program that rounds at all - and the golden gate requires byte identity with the genuine
  /// compiler for programs that have nothing to do with BASCOM.
  /// </para>
  /// <para>
  /// The body is <see cref="EmitRounding"/>'s <c>rt_round</c> without the decimal-places scaling:
  /// remember the sign, bias the magnitude by a half, truncate, put the sign back. The direct emitter
  /// writes the same sequence inline; this exists because the ROUTED path reaches it through a call,
  /// the IR having named the rule abstractly so each back end can render it its own way.
  /// </para>
  /// </summary>
  private void EmitRoundAway(Assembler asm) {
    var positive = asm.DefineLabel();
    asm.MarkLabel("rt_rndaway");
    asm.Push(Reg.AX);
    asm.Ftst();
    // The core scratch buffer is 16 bytes, followed by rt_strseg in the faithful layout.
    // The status word is dead once SAHF has read it, so reuse the first word before rt_trunc.
    asm.Fstsw(Mem.Word(this._scratch));
    asm.Mov(Reg.AX, Mem.Word(this._scratch));
    asm.Sahf();
    asm.Pushf();                                   // CF = the operand was negative
    asm.Fabs();
    asm.Fld(Mem.Qword(asm.Lbl("rt_half")));
    asm.Faddp(St.St1);
    asm.Call(asm.Lbl("rt_trunc"));
    asm.Popf();
    asm.Jnc(positive);
    asm.Fchs();
    asm.MarkLabel(positive);
    asm.Pop(Reg.AX);
    asm.Ret();
  }

  /// <summary>
  /// The Microsoft Binary Format conversions BASICA/GW floats are stored in. The x87 cannot compute
  /// on those bits at all - the exponent is biased differently and the sign lives in the mantissa's
  /// top byte - so every load converts to IEEE and every store converts back.
  ///
  /// <para>
  /// Routines rather than an inline expansion, for the reason <c>rt_rndaway</c> is one: the
  /// conversion BRANCHES (zero is a special case on both sides, and so is the sign), while the
  /// instruction selector emits within a single block. They take the cell's NEAR OFFSET rather than
  /// the value, so an MBF number never becomes a register-resident SSA value - it is read and written
  /// where it lives, which is also why nothing downstream needs an MBF representation.
  /// </para>
  /// <para>
  /// A section of its own so the trimmer leaves it out of every program that is not BASICA/GW; the
  /// golden gate wants byte identity for the rest.
  /// </para>
  /// </summary>
  private void EmitMbf(Assembler asm) {
    this.EmitMbfSingleLoad(asm);

    // rt_mbfst: AX = offset of the MBF32 cell, ST(0) = the value to store
    var storeSmall = asm.DefineLabel();
    var storeEncode = asm.DefineLabel();
    var storeZero = asm.DefineLabel();
    var storeOverflow = asm.DefineLabel();
    var storeNoSign = asm.DefineLabel();
    var storeDone = asm.DefineLabel();
    asm.MarkLabel("rt_mbfst");
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.SI);
    asm.Mov(Reg.SI, Reg.AX);
    asm.Fst(Mem.Dword(this._scratch));                     // inspect without losing the x87 value
    asm.Mov(Reg.BX, Mem.Word(this._scratch, 2));
    asm.Mov(Reg.CL, (Imm)7);
    asm.Shr(Reg.BX, Reg.CL);                               // exponent (bits 7..14) into BL
    asm.And(Reg.BX, (Imm)0xFF);
    asm.Cmp(Reg.BL, (Imm)1);
    asm.Jbe(storeSmall);
    asm.Fstp(Mem.Dword(this._scratch));                    // ordinary IEEE single has MBF's precision
    asm.Mov(Reg.CH, (Imm)2);                               // MBF exponent = IEEE exponent + 2
    asm.Jmp(storeEncode);
    asm.MarkLabel(storeSmall);
    asm.Fstp(Mem.Tbyte(this._scratch));                     // inspect the unrounded x87 exponent
    asm.Mov(Reg.BX, Mem.Word(this._scratch, 8));
    asm.And(Reg.BX, (Imm)0x7FFF);                          // discard the sign
    asm.Cmp(Reg.BX, (Imm)0x3F7F);                          // 16383 - 128: smallest MBF32 exponent
    asm.Jb(storeZero);                                     // GW-BASIC flushes before rounding up
    asm.Fld(Mem.Tbyte(this._scratch));
    asm.Fadd(St.St0, St.St0);
    asm.Fadd(St.St0, St.St0);                              // make MBF's low range IEEE-normal before rounding
    asm.Fstp(Mem.Dword(this._scratch));
    asm.Xor(Reg.CH, Reg.CH);                               // scaled IEEE exponent is the MBF exponent
    asm.MarkLabel(storeEncode);
    asm.Mov(Reg.AX, Mem.Word(this._scratch));              // mantissa low 16
    asm.Mov(Reg.DX, Mem.Word(this._scratch, 2));           // sign | exponent | mantissa hi
    asm.Mov(Reg.BX, Reg.DX);
    asm.Mov(Reg.CL, (Imm)7);
    asm.Shr(Reg.BX, Reg.CL);
    asm.And(Reg.BX, (Imm)0xFF);
    asm.Or(Reg.BL, Reg.BL);                                // IEEE exponent 0 -> MBF is 0
    asm.Jz(storeZero);
    asm.Cmp(Reg.BL, (Imm)253);                             // MBF exponent = IEEE exponent + 2
    asm.Ja(storeOverflow);                                 // 254/255 cannot fit, including IEEE infinity/NaN
    asm.And(Reg.DL, (Imm)0x7F);                            // mantissa[22:16] (drops the exponent's low bit)
    asm.Test(Reg.DH, (Imm)0x80);                           // sign
    asm.Jz(storeNoSign);
    asm.Or(Reg.DL, (Imm)0x80);
    asm.MarkLabel(storeNoSign);
    asm.Add(Reg.BL, Reg.CH);                               // normal +2, scaled low range +0
    asm.Mov(Reg.DH, Reg.BL);                               // exponent into byte 3
    asm.Jmp(storeDone);
    asm.MarkLabel(storeOverflow);
    asm.Mov(Reg.AX, (Imm)6);
    asm.Call(asm.Lbl("rt_raise"));
    asm.MarkLabel(storeZero);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Xor(Reg.DX, Reg.DX);
    asm.MarkLabel(storeDone);
    asm.Mov(Mem.Word(Reg.SI, 0), Reg.AX);
    asm.Mov(Mem.Word(Reg.SI, 2), Reg.DX);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();

    this.EmitMbfDoubleLoad(asm);
    this.EmitMbfDoubleStore(asm);
  }

  /// <summary>MBF32 near cell in AX to an exact x87 value, including MBF's low exponent range.</summary>
  private void EmitMbfSingleLoad(Assembler asm) {
    var zero = asm.DefineLabel();
    var noSign = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.MarkLabel("rt_mbfld");
    asm.Push(Reg.BX);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Mov(Reg.AL, Mem.Byte(Reg.BX, 3));
    asm.Or(Reg.AL, Reg.AL);
    asm.Jz(zero);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    asm.Mov(Mem.Word(this._scratch, 5), Reg.AX);
    asm.Mov(Reg.AL, Mem.Byte(Reg.BX, 2));
    asm.Mov(Reg.DL, Reg.AL);
    asm.And(Reg.AL, (Imm)0x7F);
    asm.Or(Reg.AL, (Imm)0x80);                            // restore the hidden significand bit
    asm.Mov(Mem.Byte(this._scratch, 7), Reg.AL);
    asm.Mov(Mem.Word(this._scratch), (Imm)0);
    asm.Mov(Mem.Word(this._scratch, 2), (Imm)0);
    asm.Mov(Mem.Byte(this._scratch, 4), (Imm)0);          // the low 40 x87 significand bits are zero
    asm.Mov(Reg.AL, Mem.Byte(Reg.BX, 3));
    asm.Xor(Reg.AH, Reg.AH);
    asm.Add(Reg.AX, (Imm)0x3F7E);                        // MBF exponent bias to x87 exponent bias
    asm.Test(Reg.DL, (Imm)0x80);
    asm.Jz(noSign);
    asm.Or(Reg.AH, (Imm)0x80);
    asm.MarkLabel(noSign);
    asm.Mov(Mem.Word(this._scratch, 8), Reg.AX);
    asm.Fld(Mem.Tbyte(this._scratch));
    asm.Jmp(done);
    asm.MarkLabel(zero);
    asm.Fldz();
    asm.MarkLabel(done);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  /// <summary>MBF64 near cell in AX to an exact x87 value in ST(0).</summary>
  private void EmitMbfDoubleLoad(Assembler asm) {
    var zero = asm.DefineLabel();
    var noSign = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.MarkLabel("rt_mbfld8");
    asm.Push(Reg.BX);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Mov(Reg.AL, Mem.Byte(Reg.BX, 7));
    asm.Or(Reg.AL, Reg.AL);
    asm.Jz(zero);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX));
    asm.Mov(Mem.Word(this._scratch, 1), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX, 2));
    asm.Mov(Mem.Word(this._scratch, 3), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(Reg.BX, 4));
    asm.Mov(Mem.Word(this._scratch, 5), Reg.AX);
    asm.Mov(Reg.AL, Mem.Byte(Reg.BX, 6));
    asm.Mov(Reg.DL, Reg.AL);
    asm.And(Reg.AL, (Imm)0x7F);
    asm.Or(Reg.AL, (Imm)0x80);
    asm.Mov(Mem.Byte(this._scratch, 7), Reg.AL);
    asm.Mov(Mem.Byte(this._scratch), (Imm)0);
    asm.Mov(Reg.AL, Mem.Byte(Reg.BX, 7));
    asm.Xor(Reg.AH, Reg.AH);
    asm.Add(Reg.AX, (Imm)0x3F7E);
    asm.Test(Reg.DL, (Imm)0x80);
    asm.Jz(noSign);
    asm.Or(Reg.AH, (Imm)0x80);
    asm.MarkLabel(noSign);
    asm.Mov(Mem.Word(this._scratch, 8), Reg.AX);
    asm.Fld(Mem.Tbyte(this._scratch));
    asm.Jmp(done);
    asm.MarkLabel(zero);
    asm.Fldz();
    asm.MarkLabel(done);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  /// <summary>ST(0) to an MBF64 near cell in AX, rounded to the historical 56-bit precision.</summary>
  private void EmitMbfDoubleStore(Assembler asm) {
    var zero = asm.DefineLabel();
    var overflow = asm.DefineLabel();
    var noSign = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.MarkLabel("rt_mbfst8");
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.SI);
    asm.Mov(Reg.SI, Reg.AX);
    asm.Fstp(Mem.Tbyte(this._scratch));
    this.EmitRoundMbfDoubleScratch(asm, zero, overflow);
    asm.Mov(Reg.AX, Mem.Word(this._scratch, 1));
    asm.Mov(Mem.Word(Reg.SI), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(this._scratch, 3));
    asm.Mov(Mem.Word(Reg.SI, 2), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(this._scratch, 5));
    asm.Mov(Mem.Word(Reg.SI, 4), Reg.AX);
    asm.Mov(Reg.AL, Mem.Byte(this._scratch, 7));
    asm.And(Reg.AL, (Imm)0x7F);
    asm.Test(Reg.DH, (Imm)0x80);
    asm.Jz(noSign);
    asm.Or(Reg.AL, (Imm)0x80);
    asm.MarkLabel(noSign);
    asm.Mov(Mem.Byte(Reg.SI, 6), Reg.AL);
    asm.Mov(Mem.Byte(Reg.SI, 7), Reg.BL);
    asm.Jmp(done);
    asm.MarkLabel(overflow);
    asm.Mov(Reg.AX, (Imm)6);
    asm.Call(asm.Lbl("rt_raise"));
    asm.MarkLabel(zero);
    asm.Xor(Reg.AX, Reg.AX);
    for (var offset = 0; offset < 8; offset += 2)
      asm.Mov(Mem.Word(Reg.SI, offset), Reg.AX);
    asm.MarkLabel(done);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
  }

  /// <summary>Rounds the tbyte scratch value to MBF64 and returns its exponent in BX, sign in DX.</summary>
  private void EmitRoundMbfDoubleScratch(Assembler asm, Label zero, Label overflow) {
    var rounded = asm.DefineLabel();
    var notTie = asm.DefineLabel();
    asm.Mov(Reg.DX, Mem.Word(this._scratch, 8));
    asm.Mov(Reg.BX, Reg.DX);
    asm.And(Reg.BX, (Imm)0x7FFF);
    asm.Or(Reg.BX, Reg.BX);
    asm.Jz(zero);
    asm.Add(Mem.Word(this._scratch), (Imm)0x80);
    asm.Jnc(rounded);
    foreach (var offset in new[] { 2, 4, 6 }) {
      asm.Inc(Mem.Word(this._scratch, offset));
      asm.Jnz(rounded);
    }
    asm.Mov(Mem.Word(this._scratch, 6), (Imm)0x8000);
    asm.Inc(Reg.BX);
    asm.MarkLabel(rounded);
    asm.Cmp(Mem.Byte(this._scratch), (Imm)0);
    asm.Jnz(notTie);
    asm.And(Mem.Byte(this._scratch, 1), (Imm)0xFE);
    asm.MarkLabel(notTie);
    asm.Cmp(Reg.BX, (Imm)0x3F7E);
    asm.Jbe(zero);
    asm.Sub(Reg.BX, (Imm)0x3F7E);
    asm.Cmp(Reg.BX, (Imm)0xFF);
    asm.Ja(overflow);
  }

  private void EmitRounding(Assembler asm) {
    void Emit(string label, int rcBits) {
      asm.MarkLabel(label);
      asm.Fnstcw(Mem.Word(this._scratch, 12));
      asm.Mov(Reg.AX, Mem.Word(this._scratch, 12));
      asm.Or(Reg.AX, 0x0C00);
      if (rcBits != 0x0C00) {
        asm.And(Reg.AX, ~0x0C00 & 0xFFFF);
        asm.Or(Reg.AX, rcBits);
      }
      asm.Mov(Mem.Word(this._scratch, 14), Reg.AX);
      asm.Fldcw(Mem.Word(this._scratch, 14));
      asm.Frndint();
      asm.Fldcw(Mem.Word(this._scratch, 12));
      asm.Ret();
    }

    this.Floor = asm.Lbl("rt_floor");
    Emit("rt_floor", 0x0400);
    this.Trunc = asm.Lbl("rt_trunc");
    Emit("rt_trunc", 0x0C00);
    this.Ceil = asm.Lbl("rt_ceil");
    Emit("rt_ceil", 0x0800);

    this.Round = asm.MarkLabel("rt_round");
    {
      var scaleLoop = asm.DefineLabel();
      var scaled = asm.DefineLabel();
      var wasPositive = asm.DefineLabel();
      asm.Push(Reg.AX);

      asm.Fld1();
      asm.Jcxz(scaled);
      asm.MarkLabel(scaleLoop);
      asm.Fld(Mem.Qword(asm.Lbl("rt_ten")));
      asm.Fmulp(St.St1);
      asm.Loop(scaleLoop);
      asm.MarkLabel(scaled);

      asm.Fxch();
      asm.Fmul(St.St0, St.St1);
      asm.Ftst();
      asm.Fstsw(Mem.Word(this._scratch, 16));
      asm.Mov(Reg.AX, Mem.Word(this._scratch, 16));
      asm.Sahf();
      asm.Pushf();

      asm.Fabs();
      asm.Fld(Mem.Qword(asm.Lbl("rt_half")));
      asm.Faddp(St.St1);
      asm.Call(asm.Lbl("rt_trunc"));

      asm.Popf();
      asm.Jnc(wasPositive);
      asm.Fchs();
      asm.MarkLabel(wasPositive);

      asm.Fdiv(St.St0, St.St1);
      asm.Fxch();
      asm.Fstp(St.St0);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    asm.MarkLabel("rt_ten");
    asm.Dq(10.0);
    asm.MarkLabel("rt_l32max");
    asm.Dq(2147483647.0);
    asm.MarkLabel("rt_l32min");
    asm.Dq(-2147483648.0);
    asm.MarkLabel("rt_half");
    asm.Dq(0.5);
  }

  private void EmitLongHelpers(Assembler asm) {
    this.LongMul = asm.MarkLabel("rt_lmul");
    asm.Push(Reg.SI);
    asm.Mov(Reg.SI, Reg.AX);
    asm.Mov(Reg.AX, Reg.DX);
    asm.Mul(Reg.BX);
    asm.Xchg(Reg.AX, Reg.CX);
    asm.Mul(Reg.SI);
    asm.Add(Reg.CX, Reg.AX);
    asm.Mov(Reg.AX, Reg.SI);
    asm.Mul(Reg.BX);
    asm.Add(Reg.DX, Reg.CX);
    asm.Pop(Reg.SI);
    asm.Ret();

    this.LongDiv = asm.MarkLabel("rt_ldiv");
    this.EmitLongDivide(asm, wantRemainder: false);

    this.LongMod = asm.MarkLabel("rt_lmod");
    this.EmitLongDivide(asm, wantRemainder: true);

    this.LongDivU = asm.MarkLabel("rt_uldiv");
    asm.Mov(Mem.Word(this._scratch), Reg.BX);
    asm.Or(Mem.Word(this._scratch), Reg.CX);
    asm.Jnz(asm.Lbl("rt_uldiv_ok"));
    asm.Mov(Reg.AX, 11);
    asm.Call(asm.Lbl("rt_raise"));
    asm.MarkLabel("rt_uldiv_ok");
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.BP);
    asm.Xor(Reg.SI, Reg.SI);
    asm.Jmp(asm.Lbl("rt_ld_core"));

    this.LongModU = asm.MarkLabel("rt_ulmod");
    asm.Mov(Mem.Word(this._scratch), Reg.BX);
    asm.Or(Mem.Word(this._scratch), Reg.CX);
    asm.Jnz(asm.Lbl("rt_ulmod_ok"));
    asm.Mov(Reg.AX, 11);
    asm.Call(asm.Lbl("rt_raise"));
    asm.MarkLabel("rt_ulmod_ok");
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.BP);
    asm.Xor(Reg.SI, Reg.SI);
    asm.Jmp(asm.Lbl("rt_lm_core"));
  }

  private void EmitLongDivide(Assembler asm, bool wantRemainder) {
    var suffix = wantRemainder ? "m" : "d";

    var divisorOk = asm.DefineLabel();
    asm.Mov(Mem.Word(this._scratch), Reg.BX);
    asm.Or(Mem.Word(this._scratch), Reg.CX);
    asm.Jnz(divisorOk);
    asm.Mov(Reg.AX, 11);
    asm.Call(asm.Lbl("rt_raise"));
    asm.MarkLabel(divisorOk);

    // Any normalized 386-or-newer target gets the native 32-bit divide, including 586+ targets
    // that the old exact-string 386-generation test accidentally classified as pre-386 - but only
    // when optimization is on, because the legacy routine computes the same quotient more slowly.
    if (this.Use32BitFastPath) {
      var legacy = asm.DefineLabel();
      var fast = asm.DefineLabel();
      asm.Mov(Mem.Word(this._scratch), Reg.BX);
      asm.Mov(Mem.Word(this._scratch, 2), Reg.CX);
      asm.Mov(Reg.EBX, Mem.Dword(this._scratch));
      asm.Mov(Mem.Word(this._scratch), Reg.AX);
      asm.Mov(Mem.Word(this._scratch, 2), Reg.DX);
      asm.Mov(Reg.EAX, Mem.Dword(this._scratch));
      asm.Or(Reg.EBX, Reg.EBX);
      asm.Jz(legacy);
      asm.Cmp(Reg.EBX, (Imm)(-1));
      asm.Jne(fast);
      asm.Cmp(Reg.EAX, Mem.Dword(asm.Lbl("rt_const_min32")));
      asm.Je(legacy);
      asm.MarkLabel(fast);
      asm.Cdq();
      asm.Idiv(Reg.EBX);
      if (wantRemainder)
        asm.Mov(Reg.EAX, Reg.EDX);
      asm.Mov(Mem.Dword(this._scratch), Reg.EAX);
      asm.Mov(Reg.AX, Mem.Word(this._scratch));
      asm.Mov(Reg.DX, Mem.Word(this._scratch, 2));
      if (!wantRemainder) {
        asm.Mov(Mem.Dword(this._scratch), Reg.EDX);
        asm.Mov(Reg.BX, Mem.Word(this._scratch));
        asm.Mov(Reg.CX, Mem.Word(this._scratch, 2));
      }
      asm.Ret();
      asm.MarkLabel(legacy);
      asm.Mov(Reg.AX, Mem.Word(this._scratch));
      asm.Mov(Reg.DX, Mem.Word(this._scratch, 2));
    }

    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.BP);

    asm.Xor(Reg.SI, Reg.SI);
    asm.Test(Reg.DX, Reg.DX);
    asm.Jns(asm.Lbl($"rt_l{suffix}_p1"));
    asm.Mov(Reg.SI, 3);
    asm.Not(Reg.DX);
    asm.Not(Reg.AX);
    asm.Add(Reg.AX, 1);
    asm.Adc(Reg.DX, (Imm)0);
    asm.MarkLabel($"rt_l{suffix}_p1");
    asm.Test(Reg.CX, Reg.CX);
    asm.Jns(asm.Lbl($"rt_l{suffix}_p2"));
    asm.Xor(Reg.SI, 1);
    asm.Not(Reg.CX);
    asm.Not(Reg.BX);
    asm.Add(Reg.BX, 1);
    asm.Adc(Reg.CX, (Imm)0);
    asm.MarkLabel($"rt_l{suffix}_p2");

    asm.MarkLabel($"rt_l{suffix}_core");
    asm.Xor(Reg.DI, Reg.DI);
    asm.Xor(Reg.BP, Reg.BP);
    asm.Push(Reg.CX);
    asm.Push(Reg.BX);
    asm.Mov(Reg.CX, 32);
    asm.MarkLabel($"rt_l{suffix}_loop");
    asm.Shl(Reg.AX, 1);
    asm.Rcl(Reg.DX, 1);
    asm.Rcl(Reg.BP, 1);
    asm.Rcl(Reg.DI, 1);
    asm.Mov(Reg.BX, Reg.SP);
    asm.Cmp(Reg.DI, Mem.Word(Reg.BX, 2));
    asm.Jb(asm.Lbl($"rt_l{suffix}_next"));
    asm.Ja(asm.Lbl($"rt_l{suffix}_sub"));
    asm.Cmp(Reg.BP, Mem.Word(Reg.BX));
    asm.Jb(asm.Lbl($"rt_l{suffix}_next"));
    asm.MarkLabel($"rt_l{suffix}_sub");
    asm.Sub(Reg.BP, Mem.Word(Reg.BX));
    asm.Sbb(Reg.DI, Mem.Word(Reg.BX, 2));
    asm.Or(Reg.AX, 1);
    asm.MarkLabel($"rt_l{suffix}_next");
    asm.Loop(asm.Lbl($"rt_l{suffix}_loop"));
    asm.Pop(Reg.BX);
    asm.Pop(Reg.CX);

    if (wantRemainder) {
      asm.Mov(Reg.AX, Reg.BP);
      asm.Mov(Reg.DX, Reg.DI);
      asm.Test(Reg.SI, 2);
      asm.Jz(asm.Lbl($"rt_l{suffix}_done"));
    } else {
      asm.Test(Reg.SI, 1);
      asm.Jz(asm.Lbl($"rt_l{suffix}_done"));
    }
    asm.Not(Reg.DX);
    asm.Not(Reg.AX);
    asm.Add(Reg.AX, 1);
    asm.Adc(Reg.DX, (Imm)0);
    asm.MarkLabel($"rt_l{suffix}_done");
    asm.Pop(Reg.BP);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Ret();
  }

  public void EmitConstants(Assembler asm) {
    asm.MarkLabel("rt_crlf");
    asm.Db(0x0D, 0x0A);
    asm.MarkLabel("rt_spaces");
    asm.Db(new string(' ', 16));
    asm.MarkLabel("rt_files_free");
    asm.Db("Bytes free");
    this.EmitErrorMessages(asm);
    asm.Align(2);
    asm.MarkLabel("rt_const_ten_m64");
    asm.Dq(10.0);
    asm.MarkLabel("rt_const_half_m64");
    asm.Dq(0.5);
    // Keep the same full significand as SoftwareX87Engine.LoadPiOver2/LoadPiOver4.
    // A binary64 reduction constant already loses observable MBF64 bits before FPTAN runs.
    asm.MarkLabel("rt_const_pi2_m80");
    asm.Dq(0xC90FDAA22168C235UL);
    asm.Dw(0x3FFF);
    asm.MarkLabel("rt_const_pi4_m80");
    asm.Dq(0xC90FDAA22168C235UL);
    asm.Dw(0x3FFE);
    asm.MarkLabel("rt_const_65536");
    asm.Dq(65536.0);
    asm.MarkLabel("rt_const_2p31");
    asm.Dq(2147483648.0);
    asm.MarkLabel("rt_const_2p32");
    asm.Dq(4294967296.0);
    asm.MarkLabel("rt_const_min32");
    asm.Dd(0x80000000u);
    this.EmitMiscConstants(asm);
  }
}
