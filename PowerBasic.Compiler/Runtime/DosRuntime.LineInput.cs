using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

/// <summary>
/// <c>LINE INPUT</c> and <c>INPUT</c>, from a file or the console, read as genuine PBC 3.50 reads them
/// (#996). A line or field may be as long as a string may be: it is gathered in <c>rt_linebuf</c> 255
/// bytes at a time and appended to the string in <c>rt_line_text</c>.
/// <list type="bullet">
///   <item>A CR ends a line, with the LF behind it if there is one. An LF on its own stays in a line and
///   is dropped from a field; from the console, whose input a pipe may bring, it ends both.</item>
///   <item>Byte 26 ends the file.</item>
///   <item>A field skips the blanks and tabs in front of it. Text runs to a comma or the end of the line
///   and keeps its trailing blanks; a number ends at a blank as well.</item>
///   <item>A quoted text runs to its closing quote, across lines. What follows the quote, past blanks
///   and one separator, is the next field.</item>
/// </list>
/// </summary>
public sealed partial class DosRuntime {

  /// <summary>The bytes <c>rt_linebuf</c> gathers; the one after them is where a byte is read to.</summary>
  private const int LineChunk = 255;

  /// <summary><c>rt_linput</c>: AX = file number, 0 the console -> AX = the line as a handle.</summary>
  private void EmitLineReader(Assembler asm) {
    var (loop, store, carriageReturn, finish) = (asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel());
    asm.Call(asm.Lbl("rt_line_begin"));
    asm.MarkLabel(loop);
    asm.Cmp(Reg.AL, (Imm)13);
    asm.Je(carriageReturn);
    asm.Cmp(Reg.AL, (Imm)10);
    asm.Jne(store);
    asm.Test(Reg.BX, Reg.BX);
    asm.Jz(finish);
    asm.MarkLabel(store);
    asm.Call(asm.Lbl("rt_line_put"));
    asm.Call(asm.Lbl("rt_line_get"));
    asm.Jnc(loop);
    asm.Jmp(finish);
    asm.MarkLabel(carriageReturn);
    asm.Call(asm.Lbl("rt_line_eatlf"));
    asm.MarkLabel(finish);
    asm.Jmp(asm.Lbl("rt_line_end"));
  }

  /// <summary><c>rt_ftoken</c> and <c>rt_fnumber</c>: AX = file number, 0 the console -> AX = the field as a handle.</summary>
  private void EmitFieldReader(Assembler asm, bool number) {
    var (lead, skip, loop, next, finish) = (asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel());
    var (carriageReturn, quoted, trail, lineFeed) = (asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel(), asm.DefineLabel());
    asm.Call(asm.Lbl("rt_line_begin"));
    asm.MarkLabel(lead);
    asm.Cmp(Reg.AL, (Imm)' ');
    asm.Je(skip);
    asm.Cmp(Reg.AL, (Imm)9);
    asm.Je(skip);
    if (!number) {
      asm.Cmp(Reg.AL, (Imm)'"');
      asm.Je(quoted);
    }
    asm.MarkLabel(loop);
    asm.Cmp(Reg.AL, (Imm)',');
    asm.Je(finish);
    asm.Cmp(Reg.AL, (Imm)13);
    asm.Je(carriageReturn);
    asm.Cmp(Reg.AL, (Imm)10);
    asm.Je(lineFeed);
    asm.Cmp(Reg.AL, (Imm)9);
    asm.Je(next);
    if (number) {
      asm.Cmp(Reg.AL, (Imm)' ');
      asm.Je(trail);
    }
    asm.Call(asm.Lbl("rt_line_put"));
    asm.MarkLabel(next);
    asm.Call(asm.Lbl("rt_line_get"));
    asm.Jnc(loop);
    asm.Jmp(finish);

    asm.MarkLabel(skip);
    asm.Call(asm.Lbl("rt_line_get"));
    asm.Jnc(lead);
    asm.Jmp(finish);

    asm.MarkLabel(lineFeed);
    asm.Test(Reg.BX, Reg.BX);
    asm.Jnz(next);
    asm.Jmp(finish);

    if (!number) {
      asm.MarkLabel(quoted);
      asm.Call(asm.Lbl("rt_line_get"));
      asm.Jc(finish);
      asm.Cmp(Reg.AL, (Imm)'"');
      asm.Je(trail);
      asm.Call(asm.Lbl("rt_line_put"));
      asm.Jmp(quoted);
    }

    // past the content: blanks and one separator belong to this field, anything else to the next
    asm.MarkLabel(trail);
    asm.Call(asm.Lbl("rt_line_get"));
    asm.Jc(finish);
    asm.Cmp(Reg.AL, (Imm)' ');
    asm.Je(trail);
    asm.Cmp(Reg.AL, (Imm)9);
    asm.Je(trail);
    asm.Cmp(Reg.AL, (Imm)',');
    asm.Je(finish);
    asm.Cmp(Reg.AL, (Imm)10);
    asm.Je(finish);
    asm.Cmp(Reg.AL, (Imm)13);
    asm.Je(carriageReturn);
    asm.Call(asm.Lbl("rt_line_unget"));
    asm.Jmp(finish);

    asm.MarkLabel(carriageReturn);
    asm.Call(asm.Lbl("rt_line_eatlf"));
    asm.MarkLabel(finish);
    asm.Jmp(asm.Lbl("rt_line_end"));
  }

  /// <summary>
  /// What the readers share. BX is the DOS handle and DI the count in <c>rt_linebuf</c> throughout; every
  /// routine but the last keeps both.
  /// </summary>
  private void EmitLineBytes(Assembler asm) {
    Mem Text() => Mem.Word(asm.Lbl("rt_line_text"));

    // the caller's registers go under the return address; AL = the first byte. At the end of the file
    // that is error 62; a read DOS refuses is an empty string.
    asm.MarkLabel("rt_line_begin");
    {
      var (some, refused) = (asm.DefineLabel(), asm.DefineLabel());
      asm.Pop(Reg.DX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.SI);
      asm.Push(Reg.DI);
      asm.Push(Reg.DX);
      this.RequireMode(asm, FileModes.Input | FileModes.Random);
      asm.Call(this.FHandle);
      asm.Xor(Reg.DI, Reg.DI);
      asm.Mov(Text(), (Imm)0);
      asm.Call(asm.Lbl("rt_line_get"));
      asm.Jnc(some);
      asm.Test(Reg.AX, Reg.AX);
      asm.Jnz(refused);
      asm.Mov(Reg.AX, 62);
      asm.Jmp(asm.Lbl("rt_raise"));
      asm.MarkLabel(refused);
      asm.Pop(Reg.DX);
      asm.Jmp(asm.Lbl("rt_line_end"));
      asm.MarkLabel(some);
      asm.Ret();
    }

    // AL = the next byte. CF with AX = 0 at the end of the file or at byte 26, which stays unread, and
    // with DOS's error in AX when it refuses the read.
    asm.MarkLabel("rt_line_get");
    {
      var end = asm.DefineLabel();
      asm.Mov(Reg.DX, Imm.OffsetOf(asm.Lbl("rt_linebuf"), LineChunk));
      asm.Mov(Reg.CX, 1);
      asm.Mov(Reg.AH, 0x3F);
      asm.Int(0x21);
      asm.Jc(end);
      asm.Cmp(Reg.AX, 1);                       // CF when nothing was read
      asm.Jb(end);
      asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_linebuf"), LineChunk));
      asm.Cmp(Reg.AL, (Imm)26);
      asm.Clc();
      asm.Jne(end);
      asm.Call(asm.Lbl("rt_line_unget"));
      asm.Xor(Reg.AX, Reg.AX);
      asm.Stc();
      asm.MarkLabel(end);
      asm.Ret();
    }

    // one byte back; a device ignores it
    asm.MarkLabel("rt_line_unget");
    asm.Mov(Reg.AX, 0x4201);
    asm.Mov(Reg.CX, -1);
    asm.Mov(Reg.DX, -1);
    asm.Int(0x21);
    asm.Ret();

    // after a CR: an LF goes with it, any other byte stays
    asm.MarkLabel("rt_line_eatlf");
    {
      var done = asm.DefineLabel();
      asm.Call(asm.Lbl("rt_line_get"));
      asm.Jc(done);
      asm.Cmp(Reg.AL, (Imm)10);
      asm.Jne(asm.Lbl("rt_line_unget"));
      asm.MarkLabel(done);
      asm.Ret();
    }

    // AL joins the text. A chunk that would pass the longest string is error 15 before it begins, with
    // its bytes unread, as in PBC 3.50: 40000 bytes give the error after 32640 and the rest next time.
    asm.MarkLabel("rt_line_put");
    {
      var (room, full) = (asm.DefineLabel(), asm.DefineLabel());
      asm.Test(Reg.DI, Reg.DI);
      asm.Jnz(room);
      asm.Mov(Reg.SI, Text());
      asm.Test(Reg.SI, Reg.SI);
      asm.Jz(room);
      asm.Shl(Reg.SI, 2);
      asm.Mov(Reg.CX, this.Descriptor(Reg.SI, 2));
      asm.Add(Reg.CX, LineChunk);
      asm.Cmp(Reg.CX, Mem.Word(asm.Lbl("rt_strmaxlen")));
      asm.Ja(full);
      asm.MarkLabel(room);
      asm.Mov(Mem.Byte(Reg.DI, asm.Lbl("rt_linebuf")), Reg.AL);
      asm.Inc(Reg.DI);
      asm.Cmp(Reg.DI, LineChunk);
      asm.Je(asm.Lbl("rt_line_flush"));
      asm.Ret();
      asm.MarkLabel(full);
      asm.Call(asm.Lbl("rt_line_unget"));
      asm.Mov(Reg.AX, Text());
      asm.Call(this.StrFree);
      asm.Mov(Reg.AX, 15);
      asm.Jmp(asm.Lbl("rt_raise"));
    }

    // the gathered bytes move to the end of the text, and DI starts again
    asm.MarkLabel("rt_line_flush");
    asm.Push(Reg.BX);
    asm.Mov(Reg.CX, Reg.DI);
    asm.Mov(Reg.SI, Imm.OffsetOf(asm.Lbl("rt_linebuf")));
    asm.Mov(Reg.AX, Text());
    asm.Call(asm.Lbl("rt_strcatlit"));
    asm.Mov(Text(), Reg.AX);
    asm.Xor(Reg.DI, Reg.DI);
    asm.Pop(Reg.BX);
    asm.Ret();

    // jumped to: AX = the text, and the registers rt_line_begin saved
    asm.MarkLabel("rt_line_end");
    asm.Call(asm.Lbl("rt_line_flush"));
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();
  }
}
