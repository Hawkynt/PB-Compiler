using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

/// <summary>
/// 64-bit (QUAD) integer helpers. Values normally ride the x87 stack; for
/// \, MOD and the bitwise operators they are spilled into the 8-byte memory
/// cells rt_q0 (left) / rt_q1 (right) and processed as four words.
/// All routines: rt_q0 = rt_q0 OP rt_q1, registers preserved.
/// </summary>
public sealed partial class DosRuntime {

  public Label QuadDiv { get; private set; } = null!;
  public Label QuadMod { get; private set; } = null!;
  public Label QuadAnd { get; private set; } = null!;
  public Label QuadOr { get; private set; } = null!;
  public Label QuadXor { get; private set; } = null!;
  public Label QuadNot { get; private set; } = null!;
  public Label QuadEqv { get; private set; } = null!;
  public Label QuadImp { get; private set; } = null!;

  private void EmitQuadProcedures(Assembler asm) {
    this.EmitFixHelpers(asm);
    this.EmitQwordProcedures(asm);
    var q0 = asm.Lbl("rt_q0");
    var q1 = asm.Lbl("rt_q1");

    // ---- word-wise bitwise family ------------------------------------------
    void EmitWordwise(string name, Action<Mem, Reg> op, bool notLeftFirst = false, bool notResult = false) {
      asm.MarkLabel(name);
      asm.Push(Reg.AX);
      for (var w = 0; w < 8; w += 2) {
        asm.Mov(Reg.AX, Mem.Word(q1, w));
        if (notLeftFirst) {
          asm.Not(Mem.Word(q0, w));
        }
        op(Mem.Word(q0, w), Reg.AX);
        if (notResult)
          asm.Not(Mem.Word(q0, w));
      }
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    this.QuadAnd = asm.Lbl("rt_qand");
    EmitWordwise("rt_qand", (m, r) => asm.And(m, r));
    this.QuadOr = asm.Lbl("rt_qor");
    EmitWordwise("rt_qor", (m, r) => asm.Or(m, r));
    this.QuadXor = asm.Lbl("rt_qxor");
    EmitWordwise("rt_qxor", (m, r) => asm.Xor(m, r));
    this.QuadEqv = asm.Lbl("rt_qeqv");
    EmitWordwise("rt_qeqv", (m, r) => asm.Xor(m, r), notResult: true);
    this.QuadImp = asm.Lbl("rt_qimp");
    EmitWordwise("rt_qimp", (m, r) => asm.Or(m, r), notLeftFirst: true);

    this.QuadNot = asm.MarkLabel("rt_qnot");
    for (var w = 0; w < 8; w += 2)
      asm.Not(Mem.Word(q0, w));
    asm.Ret();

    // ---- signed 64 / 64 division --------------------------------------------
    // shared core: |q0| / |q1| -> quotient in q0, remainder in q2; SI bit0 set
    // when the quotient must be negated, bit1 when the remainder must be.
    var q2 = asm.Lbl("rt_q2");

    void EmitNegate(Label cell) { // two's complement of a 4-word cell
      asm.Not(Mem.Word(cell, 0));
      asm.Not(Mem.Word(cell, 2));
      asm.Not(Mem.Word(cell, 4));
      asm.Not(Mem.Word(cell, 6));
      asm.Add(Mem.Word(cell, 0), (Imm)1);
      asm.Adc(Mem.Word(cell, 2), (Imm)0);
      asm.Adc(Mem.Word(cell, 4), (Imm)0);
      asm.Adc(Mem.Word(cell, 6), (Imm)0);
    }

    asm.MarkLabel("rt_qdivcore");
    {
      var leftPositive = asm.DefineLabel();
      var rightPositive = asm.DefineLabel();
      var loop = asm.DefineLabel();
      var next = asm.DefineLabel();
      var subtract = asm.DefineLabel();

      asm.Xor(Reg.SI, Reg.SI);
      asm.Test(Mem.Word(q0, 6), (Imm)0x8000);
      asm.Jz(leftPositive);
      asm.Mov(Reg.SI, 3);                 // negative dividend: flip quotient and remainder
      EmitNegate(q0);
      asm.MarkLabel(leftPositive);
      asm.Test(Mem.Word(q1, 6), (Imm)0x8000);
      asm.Jz(rightPositive);
      asm.Xor(Reg.SI, 1);                 // negative divisor flips just the quotient
      EmitNegate(q1);
      asm.MarkLabel(rightPositive);

      // QWORD division enters here with SI cleared: no operand was negated, so nothing is flipped
      asm.MarkLabel("rt_qudivcore");
      // q2 (remainder) = 0; 64 restoring-division iterations, quotient builds in q0
      asm.Mov(Mem.Word(q2, 0), (Imm)0);
      asm.Mov(Mem.Word(q2, 2), (Imm)0);
      asm.Mov(Mem.Word(q2, 4), (Imm)0);
      asm.Mov(Mem.Word(q2, 6), (Imm)0);
      asm.Mov(Reg.CX, 64);
      asm.MarkLabel(loop);
      asm.Shl(Mem.Word(q0, 0), 1);        // shift remainder:dividend left one bit
      asm.Rcl(Mem.Word(q0, 2), 1);
      asm.Rcl(Mem.Word(q0, 4), 1);
      asm.Rcl(Mem.Word(q0, 6), 1);
      asm.Rcl(Mem.Word(q2, 0), 1);
      asm.Rcl(Mem.Word(q2, 2), 1);
      asm.Rcl(Mem.Word(q2, 4), 1);
      asm.Rcl(Mem.Word(q2, 6), 1);
      // compare remainder with divisor, high word first
      asm.Mov(Reg.AX, Mem.Word(q2, 6));
      asm.Cmp(Reg.AX, Mem.Word(q1, 6));
      asm.Jb(next);
      asm.Ja(subtract);
      asm.Mov(Reg.AX, Mem.Word(q2, 4));
      asm.Cmp(Reg.AX, Mem.Word(q1, 4));
      asm.Jb(next);
      asm.Ja(subtract);
      asm.Mov(Reg.AX, Mem.Word(q2, 2));
      asm.Cmp(Reg.AX, Mem.Word(q1, 2));
      asm.Jb(next);
      asm.Ja(subtract);
      asm.Mov(Reg.AX, Mem.Word(q2, 0));
      asm.Cmp(Reg.AX, Mem.Word(q1, 0));
      asm.Jb(next);
      asm.MarkLabel(subtract);
      asm.Mov(Reg.AX, Mem.Word(q1, 0));
      asm.Sub(Mem.Word(q2, 0), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(q1, 2));
      asm.Sbb(Mem.Word(q2, 2), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(q1, 4));
      asm.Sbb(Mem.Word(q2, 4), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(q1, 6));
      asm.Sbb(Mem.Word(q2, 6), Reg.AX);
      asm.Or(Mem.Word(q0, 0), (Imm)1);    // quotient bit (just shifted in as 0)
      asm.MarkLabel(next);
      var coreDone = asm.DefineLabel();   // the body exceeds LOOP's 8-bit range
      asm.Dec(Reg.CX);
      asm.Jz(coreDone);
      asm.Jmp(loop);
      asm.MarkLabel(coreDone);
      asm.Ret();
    }

    this.QuadDiv = asm.MarkLabel("rt_qdiv");
    {
      var done = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.CX);
      asm.Push(Reg.SI);
      asm.Call(asm.Lbl("rt_qdivcore"));
      asm.Test(Reg.SI, (Imm)1);
      asm.Jz(done);
      EmitNegate(q0);
      asm.MarkLabel(done);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    this.QuadMod = asm.MarkLabel("rt_qmod");
    {
      var done = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.CX);
      asm.Push(Reg.SI);
      asm.Call(asm.Lbl("rt_qdivcore"));
      // remainder (q2) -> q0, sign of the dividend
      asm.Mov(Reg.AX, Mem.Word(q2, 0));
      asm.Mov(Mem.Word(q0, 0), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(q2, 2));
      asm.Mov(Mem.Word(q0, 2), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(q2, 4));
      asm.Mov(Mem.Word(q0, 4), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(q2, 6));
      asm.Mov(Mem.Word(q0, 6), Reg.AX);
      asm.Test(Reg.SI, (Imm)2);
      asm.Jz(done);
      EmitNegate(q0);
      asm.MarkLabel(done);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }
  }

  /// <summary>
  /// The QWORD (unsigned 64-bit) routines, on the same cells and convention as the QUAD ones:
  /// rt_q0 = rt_q0 OP rt_q1, registers preserved. The x87 reads and writes only SIGNED integers, so
  /// an unsigned value above 2^63 cannot ride it; these work on the four words instead. Add, subtract
  /// and multiply wrap modulo 2^64.
  /// </summary>
  private void EmitQwordProcedures(Assembler asm) {
    var q0 = asm.Lbl("rt_q0");
    var q1 = asm.Lbl("rt_q1");
    var q2 = asm.Lbl("rt_q2");

    // add and subtract: the carry threads from the low word up (MOV leaves the flags alone)
    void EmitCarried(string name, bool subtract) {
      asm.MarkLabel(name);
      asm.Push(Reg.AX);
      for (var w = 0; w < 8; w += 2) {
        asm.Mov(Reg.AX, Mem.Word(q1, w));
        if (subtract && w == 0)
          asm.Sub(Mem.Word(q0, w), Reg.AX);
        else if (subtract)
          asm.Sbb(Mem.Word(q0, w), Reg.AX);
        else if (w == 0)
          asm.Add(Mem.Word(q0, w), Reg.AX);
        else
          asm.Adc(Mem.Word(q0, w), Reg.AX);
      }
      asm.Pop(Reg.AX);
      asm.Ret();
    }
    EmitCarried("rt_qadd", subtract: false);
    EmitCarried("rt_qsub", subtract: true);

    // multiply: the low 64 bits of the product, as the sum of the 16x16 partial products a[i]*b[j]
    // with i+j < 4, each added into q2 at word i+j with its carry rippled up to the top word
    asm.MarkLabel("rt_qmulu");
    asm.Push(Reg.AX);
    asm.Push(Reg.DX);
    for (var w = 0; w < 8; w += 2)
      asm.Mov(Mem.Word(q2, w), (Imm)0);
    for (var i = 0; i < 4; ++i)
      for (var j = 0; i + j < 4; ++j) {
        var at = (i + j) * 2;
        asm.Mov(Reg.AX, Mem.Word(q0, i * 2));
        asm.Mul(Mem.Word(q1, j * 2));
        asm.Add(Mem.Word(q2, at), Reg.AX);
        if (at + 2 < 8)
          asm.Adc(Mem.Word(q2, at + 2), Reg.DX);
        for (var k = at + 4; k < 8; k += 2)
          asm.Adc(Mem.Word(q2, k), (Imm)0);
      }
    for (var w = 0; w < 8; w += 2) {
      asm.Mov(Reg.AX, Mem.Word(q2, w));
      asm.Mov(Mem.Word(q0, w), Reg.AX);
    }
    asm.Pop(Reg.DX);
    asm.Pop(Reg.AX);
    asm.Ret();

    // divide and remainder: the signed routines' restoring core, entered past its sign handling
    void EmitUnsignedDivision(string name, bool remainder) {
      asm.MarkLabel(name);
      asm.Push(Reg.AX);
      asm.Push(Reg.CX);
      asm.Push(Reg.SI);
      asm.Xor(Reg.SI, Reg.SI);
      asm.Call(asm.Lbl("rt_qudivcore"));
      if (remainder)
        for (var w = 0; w < 8; w += 2) {
          asm.Mov(Reg.AX, Mem.Word(q2, w));
          asm.Mov(Mem.Word(q0, w), Reg.AX);
        }
      asm.Pop(Reg.SI);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }
    EmitUnsignedDivision("rt_qudiv", remainder: false);
    EmitUnsignedDivision("rt_qumod", remainder: true);

    // compare: rt_q0 against rt_q1 unsigned, high word first, leaving CF and ZF as one CMP would
    asm.MarkLabel("rt_qucmp");
    {
      var done = asm.DefineLabel();
      asm.Push(Reg.AX);
      foreach (var w in new[] { 6, 4, 2, 0 }) {
        asm.Mov(Reg.AX, Mem.Word(q0, w));
        asm.Cmp(Reg.AX, Mem.Word(q1, w));
        if (w != 0)
          asm.Jne(done);
      }
      asm.MarkLabel(done);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    // ST0 (a float in [0, 2^64)) rounded to an integer and moved down by 2^63, so that FISTP stores a
    // signed value whose bits, with the top one flipped back, are the unsigned answer. Rounding first
    // keeps the subtraction exact: an integer below 2^64 minus 2^63 needs at most 64 bits.
    asm.MarkLabel("rt_qubias");
    asm.Frndint();
    asm.Fsub(Mem.Dword(asm.Lbl("rt_const_two63")));
    asm.Ret();
    asm.MarkLabel("rt_const_two63");
    asm.Dd(9223372036854775808f);
  }

  public Label FixDown { get; private set; } = null!;
  public Label FixUp { get; private set; } = null!;

  /// <summary>
  /// FIX scaling: rt_fixdn divides ST0 by 10^pbvFixDigits (load path),
  /// rt_fixup multiplies and rounds to the nearest integer (store path).
  /// </summary>
  private void EmitFixHelpers(Assembler asm) {
    void EmitScale(bool divide) {
      var apply = asm.DefineLabel();
      var loop = asm.DefineLabel();
      asm.Push(Reg.CX);
      asm.Mov(Reg.CL, Mem.Byte(asm.Lbl("rt_pbv_fixdigits")));
      asm.Xor(Reg.CH, Reg.CH);
      asm.Fld1();
      asm.Jcxz(apply);
      asm.MarkLabel(loop);
      asm.Fmul(Mem.Qword(asm.Lbl("rt_const_ten_m64")));
      asm.Loop(loop);
      asm.MarkLabel(apply);          // ST0 = 10^digits, ST1 = value
      if (divide)
        asm.Fdivp();
      else {
        asm.Fmulp();
        asm.Frndint();               // round-to-nearest (default control word)
      }
      asm.Pop(Reg.CX);
      asm.Ret();
    }

    this.FixDown = asm.MarkLabel("rt_fixdn");
    EmitScale(divide: true);
    this.FixUp = asm.MarkLabel("rt_fixup");
    EmitScale(divide: false);
  }

  private void EmitQuadData(Assembler asm) {
    asm.Align(2);
    this.ZeroBlob(asm, "rt_q0", 8);
    this.ZeroBlob(asm, "rt_q1", 8);
    this.ZeroBlob(asm, "rt_q2", 8);
  }
}
