using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Emit;

/// <summary>Builds a separate 8086 DOS launcher that samples an unchanged MZ child via IRQ0.</summary>
public static class DosSampleLauncher {
  internal const int BufferBytes = 8192;
  private const int _HEADER_BYTES = 44;
  private const int _STACK_BYTES = 2048;

  /// <summary>Creates a DOS EXE that runs the baseline and writes a bounded binary capture.</summary>
  public static byte[] Build(string executableName, string captureName, string fingerprint) {
    _ValidateName(executableName, nameof(executableName));
    _ValidateName(captureName, nameof(captureName));
    if (string.Equals(executableName, captureName, StringComparison.OrdinalIgnoreCase))
      throw new ArgumentException("capture must not overwrite the baseline executable", nameof(captureName));
    ArgumentNullException.ThrowIfNull(fingerprint);
    if (fingerprint.Length != 64 || !fingerprint.All(Uri.IsHexDigit))
      throw new ArgumentException("expected a SHA-256 fingerprint", nameof(fingerprint));

    var asm = new Assembler();
    var handler = asm.DefineLabel();
    var oldVector = asm.DefineLabel();
    var parent = asm.DefineLabel();
    var header = asm.DefineLabel();
    var buffer = asm.DefineLabel();
    var target = asm.DefineLabel();
    var capture = asm.DefineLabel();
    var execParameters = asm.DefineLabel();
    var savedSp = asm.DefineLabel();
    var exitCode = asm.DefineLabel();
    var restore = asm.DefineLabel();
    var flush = asm.DefineLabel();
    var failed = asm.DefineLabel();

    _EmitLaunch(asm, handler, oldVector, parent, target, execParameters, savedSp, exitCode, restore, flush, failed);
    _EmitFlush(asm, flush, capture, header, exitCode, failed);
    EmitTimerHandler(asm, handler, oldVector, parent, header, buffer);
    _EmitRestore(asm, restore, oldVector);

    asm.MarkLabel(oldVector);
    asm.Dw(0);
    asm.Dw(0);
    asm.MarkLabel(parent);
    asm.Dw(0);
    asm.MarkLabel(savedSp);
    asm.Dw(0);
    asm.MarkLabel(exitCode);
    asm.Db(0);
    asm.MarkLabel(execParameters);
    foreach (var word in new ushort[] { 0, 0x80, 0, 0x5C, 0, 0x6C, 0 })
      asm.Dw((ushort)word);
    asm.MarkLabel(target);
    asm.Db(executableName);
    asm.Db(0);
    asm.MarkLabel(capture);
    asm.Db(captureName);
    asm.Db(0);
    asm.MarkLabel(header);
    asm.Db("PBCSMP2");
    asm.Db(0);
    asm.Db(Convert.FromHexString(fingerprint));
    asm.Dw(0);
    asm.Dw(0);
    asm.MarkLabel(buffer);
    asm.Db(new byte[BufferBytes]);

    var image = asm.ToArray();
    var stack = (image.Length + _STACK_BYTES + 1) & ~1;
    var paragraphs = (ushort)((stack - image.Length + 15) / 16);
    return new MzExeWriter(image) {
      StackPointer = checked((ushort)stack),
      MinExtraParagraphs = paragraphs,
      MaxExtraParagraphs = paragraphs,
    }.ToArray();
  }

  private static void _EmitLaunch(Assembler asm, Label handler, Label oldVector, Label parent,
      Label target, Label parameters, Label savedSp, Label exitCode, Label restore, Label flush, Label failed) {
    // At MZ entry DS is the PSP. Forward its ordinary command tail and default FCBs unchanged.
    asm.Mov(Reg.AX, Reg.DS);
    asm.Push(Reg.CS);
    asm.Pop(Reg.DS);
    asm.Mov(Mem.Word(parent), Reg.AX);
    asm.Mov(Mem.Word(parameters, 4), Reg.AX);
    asm.Mov(Mem.Word(parameters, 8), Reg.AX);
    asm.Mov(Mem.Word(parameters, 12), Reg.AX);

    asm.Mov(Reg.AX, 0x3508);
    asm.Int(0x21);
    asm.Mov(Mem.Word(oldVector), Reg.BX);
    asm.Mov(Mem.Word(oldVector, 2), Reg.ES);
    asm.Mov(Reg.DX, Imm.OffsetOf(handler));
    asm.Mov(Reg.AX, 0x2508);
    asm.Int(0x21);

    asm.Mov(Mem.Word(savedSp), Reg.SP);
    asm.Push(Reg.DS);
    asm.Pop(Reg.ES);
    asm.Mov(Reg.DX, Imm.OffsetOf(target));
    asm.Mov(Reg.BX, Imm.OffsetOf(parameters));
    asm.Mov(Reg.AX, 0x4B00);
    asm.Int(0x21);
    // DOS 2.x can clobber SS:SP. MOV and CLI/STI preserve EXEC's carry result.
    asm.Mov(Reg.AX, Reg.CS);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Mov(Reg.ES, Reg.AX);
    asm.Cli();
    asm.Mov(Reg.SS, Reg.AX);
    asm.Mov(Reg.SP, Mem.Word(savedSp));
    asm.Sti();
    var execFailed = asm.DefineLabel();
    asm.Jc(execFailed);
    asm.Mov(Reg.AH, 0x4D);
    asm.Int(0x21);
    asm.Mov(Mem.Byte(exitCode), Reg.AL);
    asm.Call(restore);
    asm.Jmp(flush);
    asm.MarkLabel(execFailed);
    asm.Call(restore);
    asm.Jmp(failed);
  }

  private static void _EmitFlush(Assembler asm, Label flush, Label capture, Label header, Label exitCode,
      Label failed) {
    asm.MarkLabel(flush);
    asm.Mov(Reg.DX, Imm.OffsetOf(capture));
    asm.Xor(Reg.CX, Reg.CX);
    asm.Mov(Reg.AH, 0x3C);
    asm.Int(0x21);
    asm.Jc(failed);
    asm.Mov(Reg.BX, Reg.AX);
    asm.Mov(Reg.DX, Imm.OffsetOf(header));
    asm.Mov(Reg.CX, Mem.Word(header, 42));
    asm.Add(Reg.CX, _HEADER_BYTES);
    asm.Mov(Reg.AH, 0x40);
    asm.Int(0x21);
    var writeFailed = asm.DefineLabel();
    asm.Jc(writeFailed);
    asm.Cmp(Reg.AX, Reg.CX);
    asm.Jnz(writeFailed);
    asm.Mov(Reg.AH, 0x3E);
    asm.Int(0x21);
    asm.Jc(failed);
    asm.Mov(Reg.AL, Mem.Byte(exitCode));
    var exit = asm.DefineLabel();
    asm.Jmp(exit);
    asm.MarkLabel(writeFailed);
    asm.Mov(Reg.AH, 0x3E);
    asm.Int(0x21);
    asm.MarkLabel(failed);
    asm.Mov(Reg.AL, 1);
    asm.MarkLabel(exit);
    asm.Mov(Reg.AH, 0x4C);
    asm.Int(0x21);
  }

  internal static void EmitTimerHandler(Assembler asm, Label handler, Label oldVector, Label parent,
      Label header, Label buffer) {
    asm.MarkLabel(handler);
    asm.Pushf();
    asm.Push(Reg.BP);
    asm.Mov(Reg.BP, Reg.SP);
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.ES);

    // Saved IP and CS are above our saved BP and FLAGS; no interrupt-time DOS call is safe.
    var done = asm.DefineLabel();
    var known = asm.DefineLabel();
    asm.Mov(Reg.BX, Mem.Word(header, 42).Cs());
    asm.Cmp(Reg.BX, BufferBytes);
    asm.Jae(done);
    asm.Mov(Reg.AX, Mem.Word(Reg.BP, 6));
    asm.Mov(Reg.BX, Reg.SS);
    asm.Cmp(Reg.AX, Reg.BX);
    asm.Jnz(done);
    asm.Mov(Reg.BX, Mem.Word(header, 40).Cs());
    asm.Test(Reg.BX, Reg.BX);
    asm.Jnz(known);

    // PBC's MZ image starts one PSP (16 paragraphs) after its PSP. The parent field
    // distinguishes the direct EXEC child from the launcher, TSRs and nested children.
    asm.Cmp(Reg.AX, 0x10);
    asm.Jb(done);
    asm.Sub(Reg.AX, 0x10);
    asm.Mov(Reg.ES, Reg.AX);
    asm.Cmp(Mem.Word(0).Es(), 0x20CD);
    asm.Jnz(done);
    asm.Mov(Reg.BX, Mem.Word(parent).Cs());
    asm.Cmp(Mem.Word(0x16).Es(), Reg.BX);
    asm.Jnz(done);
    asm.Add(Reg.AX, 0x10);
    asm.Mov(Mem.Word(header, 40).Cs(), Reg.AX);
    asm.Mov(Reg.BX, Reg.AX);
    asm.MarkLabel(known);
    asm.Cmp(Reg.AX, Reg.BX);
    asm.Jnz(done);

    asm.Mov(Reg.BX, Mem.Word(header, 42).Cs());
    asm.Mov(Reg.AX, Mem.Word(Reg.BP, 4));
    asm.Mov(Mem.Word(Reg.BX, buffer).Cs(), Reg.AX);
    asm.Add(Reg.BX, 2);
    asm.Mov(Mem.Word(header, 42).Cs(), Reg.BX);

    asm.MarkLabel(done);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Pop(Reg.BP);
    asm.Popf();
    // The old BIOS handler acknowledges IRQ0 and advances the system clock.
    asm.JmpFar(Mem.Dword(oldVector).Cs());
  }

  private static void _EmitRestore(Assembler asm, Label restore, Label oldVector) {
    asm.MarkLabel(restore);
    asm.Push(Reg.DS);
    asm.Lds(Reg.DX, Mem.Dword(oldVector));
    asm.Mov(Reg.AX, 0x2508);
    asm.Int(0x21);
    asm.Pop(Reg.DS);
    asm.Ret();
  }

  private static void _ValidateName(string name, string parameter) {
    ArgumentException.ThrowIfNullOrWhiteSpace(name, parameter);
    var parts = name.Split('.');
    if (parts.Length != 2 || parts[0].Length is < 1 or > 8 || parts[1].Length is < 1 or > 3
        || !parts.All(part => part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
      throw new ArgumentException("expected a simple DOS 8.3 filename", parameter);
  }
}
