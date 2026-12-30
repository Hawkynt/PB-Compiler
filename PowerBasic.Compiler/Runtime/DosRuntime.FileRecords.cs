using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Runtime;

/// <summary>
/// What a file's mode decides, read off PBC 3.50 (#1005): which statements it takes (error 54 for the
/// others), where SEEK, GET and PUT count from, what LOC, SEEK and EOF answer, and how a RANDOM file moves
/// from record to record. The Microsoft dialects keep the byte and record numbering of their own.
/// <list type="bullet">
///   <item><c>rt_fmode</c> and <c>rt_reclen</c> hold a file's mode and record length, <c>rt_fshort</c> -1
///   after a GET that found less than it wanted; all are indexed by the file number doubled.</item>
///   <item><c>rt_recfile</c> is that index for the transfer under way.</item>
/// </list>
/// </summary>
public sealed partial class DosRuntime {

  /// <summary>File modes as a set; the bit is the number OPEN stores.</summary>
  [Flags]
  private enum FileModes { Input = 1, Output = 2, Append = 4, Random = 8, Binary = 16 }

  /// <summary>Whether files follow PBC 3.50's rules rather than a Microsoft dialect's.</summary>
  private bool PowerBasicFiles => this.EffectiveDialect.Family() == DialectFamily.Borland;

  /// <summary>Error 54 unless file AX is open in one of <paramref name="modes"/>; a file that is not open is left to the caller's 52.</summary>
  private void RequireMode(Assembler asm, FileModes modes) {
    if (!this.PowerBasicFiles)
      return;
    asm.Push(Reg.BX);
    asm.Mov(Reg.BL, (Imm)(int)modes);
    asm.Call(asm.Lbl("rt_fallow"));
    asm.Pop(Reg.BX);
  }

  private void EmitFilePositions(Assembler asm) {
    var badMode = asm.Lbl("rt_err_filemode");
    if (this.PowerBasicFiles) {
      // AX = file number, BL = the modes allowed
      asm.MarkLabel("rt_fallow");
      var pass = asm.DefineLabel();
      asm.Push(Reg.CX);
      asm.Push(Reg.SI);
      asm.Cmp(Reg.AX, 15);
      asm.Ja(pass);
      asm.Mov(Reg.SI, Reg.AX);
      asm.Shl(Reg.SI, 1);
      asm.Cmp(Mem.Word(Reg.SI, asm.Lbl("rt_file_table")), (Imm)0);
      asm.Je(pass);
      asm.Mov(Reg.CL, Mem.Byte(Reg.SI, asm.Lbl("rt_fmode")));
      asm.Shr(Reg.BL, Reg.CL);
      asm.Test(Reg.BL, (Imm)1);
      asm.Jz(badMode);
      asm.MarkLabel(pass);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.CX);
      asm.Ret();
      asm.MarkLabel(badMode);
      asm.Mov(Reg.AX, 54);
      asm.Jmp(asm.Lbl("rt_raise"));
    }

    // rt_fsetpos (GET, PUT) and rt_fseekstmt (SEEK): AX = file number, DX:CX = the position
    if (this.PowerBasicFiles) {
      this.FSetPos = asm.MarkLabel("rt_fsetpos");
      asm.MarkLabel("rt_fseekstmt");
      this.EmitSeekEntry(asm, recordsFromOne: true, bytesFromOne: false);
    } else {
      this.FSetPos = asm.MarkLabel("rt_fsetpos");
      this.EmitSeekEntry(asm, recordsFromOne: true, bytesFromOne: true);
      asm.MarkLabel("rt_fseekstmt");
      this.EmitSeekEntry(asm, recordsFromOne: true, bytesFromOne: false);
    }

    this.EmitFileLocation(asm);
    this.EmitRecordProcedures(asm);
  }

  /// <summary>
  /// A position in DX:CX counted down to 0 and handed to <c>rt_fseek_core</c> with SI = the record length,
  /// 1 for bytes. PowerBASIC refuses one in front of the file with error 63; the Microsoft dialects take
  /// GET's as the front of it.
  /// </summary>
  private void EmitSeekEntry(Assembler asm, bool recordsFromOne, bool bytesFromOne) {
    var (bytes, counted, inFile) = (asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel());
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Call(this.FHandle);
    asm.Mov(Reg.SI, Reg.AX);
    asm.Shl(Reg.SI, 1);
    asm.Mov(Mem.Word(Reg.SI, asm.Lbl("rt_fshort")), (Imm)0);
    if (this.PowerBasicFiles) {
      asm.Cmp(Mem.Word(Reg.SI, asm.Lbl("rt_fmode")), (Imm)3);
      asm.Jne(bytes);
      asm.Mov(Reg.SI, Mem.Word(Reg.SI, asm.Lbl("rt_reclen")));
    } else {
      asm.Mov(Reg.SI, Mem.Word(Reg.SI, asm.Lbl("rt_reclen")));
      asm.Cmp(Reg.SI, 2);
      asm.Jb(bytes);
    }
    if (recordsFromOne) {
      asm.Sub(Reg.CX, (Imm)1);
      asm.Sbb(Reg.DX, (Imm)0);
    }
    asm.Jmp(counted);
    asm.MarkLabel(bytes);
    asm.Mov(Reg.SI, 1);
    if (bytesFromOne) {
      asm.Sub(Reg.CX, (Imm)1);
      asm.Sbb(Reg.DX, (Imm)0);
    }
    asm.MarkLabel(counted);
    if (this.PowerBasicFiles || bytesFromOne) {
      asm.Test(Reg.DX, Reg.DX);
      asm.Jns(inFile);
      if (this.PowerBasicFiles) {
        asm.Mov(Reg.AX, 63);
        asm.Jmp(asm.Lbl("rt_raise"));
      } else {
        asm.Xor(Reg.CX, Reg.CX);
        asm.Xor(Reg.DX, Reg.DX);
      }
      asm.MarkLabel(inFile);
    }
    asm.Jmp(asm.Lbl("rt_fseek_core"));
  }

  /// <summary>
  /// <c>rt_fpos</c> (SEEK) and <c>rt_floc</c> (LOC): AX = file number -> DX:AX. A RANDOM file always
  /// stands at the front of a record, so the records behind it are its last one.
  /// </summary>
  private void EmitFileLocation(Assembler asm) {
    this.FPos = asm.MarkLabel("rt_fpos");
    if (!this.PowerBasicFiles) {
      asm.MarkLabel("rt_floc");
      asm.Jmp(asm.Lbl("rt_fbyte"));
      return;
    }
    var (bytes, records, divide, whole) = (asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel());
    asm.Push(Reg.SI);
    asm.Mov(Reg.SI, Reg.AX);
    asm.Shl(Reg.SI, 1);
    asm.Call(asm.Lbl("rt_fbyte"));            // error 52 for a file that is not open
    asm.Mov(Mem.Word(asm.Lbl("rt_recfile")), Reg.SI);
    asm.Cmp(Mem.Word(Reg.SI, asm.Lbl("rt_fmode")), (Imm)3);
    asm.Pop(Reg.SI);
    asm.Jne(bytes);
    asm.Call(asm.Lbl("rt_floc_records"));
    asm.Add(Reg.AX, (Imm)1);
    asm.Adc(Reg.DX, (Imm)0);
    asm.MarkLabel(bytes);
    asm.Ret();

    asm.MarkLabel("rt_floc");
    asm.Push(Reg.SI);
    asm.Mov(Reg.SI, Reg.AX);
    asm.Shl(Reg.SI, 1);
    asm.Call(asm.Lbl("rt_fbyte"));
    asm.Mov(Mem.Word(asm.Lbl("rt_recfile")), Reg.SI);
    asm.Cmp(Mem.Word(Reg.SI, asm.Lbl("rt_fmode")), (Imm)4);
    asm.Je(whole);
    asm.Mov(Reg.SI, Mem.Word(Reg.SI, asm.Lbl("rt_reclen")));
    asm.Test(Reg.SI, Reg.SI);
    asm.Jnz(divide);
    asm.Mov(Reg.SI, 128);                     // a sequential file is counted in blocks
    asm.Jmp(divide);
    asm.MarkLabel(whole);
    asm.Pop(Reg.SI);
    asm.Ret();

    asm.MarkLabel("rt_floc_records");
    asm.Push(Reg.SI);
    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_recfile")));
    asm.Mov(Reg.SI, Mem.Word(Reg.SI, asm.Lbl("rt_reclen")));
    asm.MarkLabel(divide);                    // DX:AX / SI, the caller's SI on the stack
    asm.Push(Reg.CX);
    asm.Push(Reg.AX);
    asm.Mov(Reg.AX, Reg.DX);
    asm.Xor(Reg.DX, Reg.DX);
    asm.Div(Reg.SI);
    asm.Mov(Reg.CX, Reg.AX);
    asm.Pop(Reg.AX);
    asm.Div(Reg.SI);
    asm.Mov(Reg.DX, Reg.CX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.SI);
    asm.Ret();
  }

  /// <summary>One GET or PUT: checked, moved, and the file left at the front of the next record.</summary>
  private void EmitRecordProcedures(Assembler asm) {
    // AX = file number, CX = bytes -> BX = DOS handle. A record longer than the file's is error 59.
    asm.MarkLabel("rt_frec_begin");
    {
      var fits = asm.DefineLabel();
      this.RequireMode(asm, FileModes.Random | FileModes.Binary);
      asm.Call(this.FHandle);
      asm.Push(Reg.SI);
      asm.Mov(Reg.SI, Reg.AX);
      asm.Shl(Reg.SI, 1);
      asm.Mov(Mem.Word(asm.Lbl("rt_recfile")), Reg.SI);
      if (this.PowerBasicFiles) {
        asm.Cmp(Mem.Word(Reg.SI, asm.Lbl("rt_fmode")), (Imm)3);
        asm.Jne(fits);
        asm.Cmp(Reg.CX, Mem.Word(Reg.SI, asm.Lbl("rt_reclen")));
        asm.Jbe(fits);
        asm.Mov(Reg.AX, 59);
        asm.Jmp(asm.Lbl("rt_raise"));
        asm.MarkLabel(fits);
      }
      asm.Pop(Reg.SI);
      asm.Ret();
    }

    // after a read: AX bytes came of the CX wanted. Keeps every register.
    asm.MarkLabel("rt_frec_note");
    {
      var full = asm.DefineLabel();
      asm.Push(Reg.SI);
      asm.Push(Reg.DX);
      asm.Xor(Reg.DX, Reg.DX);
      asm.Cmp(Reg.AX, Reg.CX);
      asm.Jae(full);
      asm.Dec(Reg.DX);
      asm.MarkLabel(full);
      asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_recfile")));
      asm.Mov(Mem.Word(Reg.SI, asm.Lbl("rt_fshort")), Reg.DX);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.SI);
      asm.Ret();
    }

    // BX = DOS handle, SI:DX = buffer, CX = bytes. What the file no longer has reads as zeros.
    asm.MarkLabel("rt_frec_read");
    {
      var full = asm.DefineLabel();
      asm.Call(this.FRead);
      asm.Call(asm.Lbl("rt_frec_note"));
      asm.Cmp(Reg.AX, Reg.CX);
      asm.Jae(full);
      asm.Push(Reg.AX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DI);
      asm.Push(Reg.ES);
      asm.Mov(Reg.ES, Reg.SI);
      asm.Mov(Reg.DI, Reg.DX);
      asm.Add(Reg.DI, Reg.AX);
      asm.Sub(Reg.CX, Reg.AX);
      asm.Xor(Reg.AX, Reg.AX);
      asm.Cld();
      asm.Rep();
      asm.Stosb();
      asm.Pop(Reg.ES);
      asm.Pop(Reg.DI);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.AX);
      asm.MarkLabel(full);
      asm.Jmp(asm.Lbl("rt_frec_next"));
    }

    asm.MarkLabel("rt_frec_write");
    {
      var nothing = asm.DefineLabel();
      asm.Mov(Reg.AX, Reg.CX);
      asm.Call(asm.Lbl("rt_frec_note"));
      asm.Jcxz(nothing);                      // DOS would cut the file off here
      asm.Call(this.FWrite);
      asm.MarkLabel(nothing);
    }

    // AX bytes of the record have gone by: over the rest of it, in a RANDOM file
    asm.MarkLabel("rt_frec_next");
    if (this.PowerBasicFiles) {
      var done = asm.DefineLabel();
      asm.Push(Reg.SI);
      asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_recfile")));
      asm.Cmp(Mem.Word(Reg.SI, asm.Lbl("rt_fmode")), (Imm)3);
      asm.Jne(done);
      asm.Push(Reg.AX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Mov(Reg.DX, Mem.Word(Reg.SI, asm.Lbl("rt_reclen")));
      asm.Sub(Reg.DX, Reg.AX);
      asm.Xor(Reg.CX, Reg.CX);
      asm.Mov(Reg.AX, 0x4201);
      asm.Int(0x21);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.AX);
      asm.MarkLabel(done);
      asm.Pop(Reg.SI);
    }
    asm.Ret();
  }

  /// <summary>
  /// <c>rt_fchars</c>, INPUT$(n, #f): AX = file number, CX = n -> AX = the string. All n or none: error 62
  /// where the file, or byte 26 in a text file, ends before them, 5 for a negative n and 15 when no string
  /// can be that long, each with the file where it was.
  /// </summary>
  private void EmitFileCharacters(Assembler asm) {
    asm.MarkLabel("rt_fchars");
    if (!this.PowerBasicFiles) {
      asm.Jmp(asm.Lbl("rt_fgetstr"));
      return;
    }
    var (counted, stringFits, pastEnd, enough, done) = (asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel());
    asm.Test(Reg.CX, Reg.CX);
    asm.Jns(counted);
    asm.Mov(Reg.AX, 5);
    asm.Jmp(asm.Lbl("rt_raise"));
    asm.MarkLabel(counted);
    this.RequireMode(asm, FileModes.Input | FileModes.Random);
    asm.Cmp(Reg.CX, Mem.Word(asm.Lbl("rt_strmaxlen")));
    asm.Jbe(stringFits);
    asm.Mov(Reg.AX, 15);
    asm.Jmp(asm.Lbl("rt_raise"));
    asm.MarkLabel(stringFits);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    asm.Push(Reg.ES);
    asm.Mov(Reg.BX, Reg.AX);                  // the file number throughout
    asm.Call(this.Lof);
    asm.Mov(Reg.SI, Reg.AX);
    asm.Mov(Reg.DI, Reg.DX);
    asm.Mov(Reg.AX, Reg.BX);
    asm.Call(asm.Lbl("rt_fbyte"));
    asm.Sub(Reg.SI, Reg.AX);
    asm.Sbb(Reg.DI, Reg.DX);                  // DI:SI = the bytes left
    asm.Js(pastEnd);
    asm.Jnz(enough);
    asm.Cmp(Reg.SI, Reg.CX);
    asm.Jae(enough);
    asm.MarkLabel(pastEnd);
    asm.Jcxz(enough);
    asm.Mov(Reg.AX, 62);
    asm.Jmp(asm.Lbl("rt_raise"));
    asm.MarkLabel(enough);
    asm.Mov(Reg.AX, Reg.BX);
    asm.Call(asm.Lbl("rt_fgettext"));
    asm.Jcxz(done);
    asm.Shl(Reg.BX, 1);
    asm.Cmp(Mem.Word(Reg.BX, asm.Lbl("rt_fmode")), (Imm)0);
    asm.Jne(done);
    asm.Mov(Reg.DX, Reg.AX);                  // the string
    asm.Mov(Reg.SI, Reg.AX);
    asm.Shl(Reg.SI, 2);
    asm.Mov(Reg.DI, this.Descriptor(Reg.SI));
    asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_strseg")));
    asm.Mov(Reg.SI, Reg.CX);
    asm.Mov(Reg.AL, 26);
    asm.Cld();
    asm.Repne();
    asm.Scasb();
    asm.Mov(Reg.AX, Reg.DX);
    asm.Jne(done);
    asm.Call(this.StrFree);                   // and the file back to where it was
    asm.Mov(Reg.BX, Mem.Word(Reg.BX, asm.Lbl("rt_file_table")));
    asm.Mov(Reg.DX, Reg.SI);
    asm.Neg(Reg.DX);
    asm.Mov(Reg.CX, -1);
    asm.Mov(Reg.AX, 0x4201);
    asm.Int(0x21);
    asm.Mov(Reg.AX, 62);
    asm.Jmp(asm.Lbl("rt_raise"));
    asm.MarkLabel(done);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
  }
}
