using PowerBasic.Compiler.Emit.Commodore;
using static PowerBasic.Compiler.Backend.Mos6502.M6502Op;
using Zp = PowerBasic.Compiler.Backend.Mos6502.Mos6502ZeroPage;

namespace PowerBasic.Compiler.Backend.Mos6502;

public sealed partial class Mos6502Runtime {

  // Device 8 only: the cassette buffer is outside the PRG and unused by the serial-bus KERNAL.
  private const int ChainTrampoline = 0x033C;
  private static readonly M6502Address ChainStatus = M6502Address.Absolute(0x03FA);
  private static readonly M6502Address ChainFile = M6502Address.Absolute(0x03FB);

  /// <summary>
  /// Verify the entire PRG before touching program memory, then reopen it and copy its machine
  /// code from a bounded trampoline. The BASIC context is restored before the destructive
  /// phase, so the new startup saves the original caller, not the abandoned compiled program.
  /// </summary>
  private void EmitChainPrg() {
    var path = asm.NewLabel("rt.chain.path");
    var file = asm.NewLabel("rt.chain.file");
    var index = asm.NewLabel("rt.chain.index");
    var cursor = asm.NewLabel("rt.chain.cursor");
    var status = asm.NewLabel("rt.chain.status");
    var expected = asm.NewLabel("rt.chain.header");
    var trampoline = asm.NewLabel("rt.chain.trampoline");
    var nameLoop = asm.NewLabel("rt.chain.nameLoop");
    var nameDone = asm.NewLabel("rt.chain.nameDone");
    var scan = asm.NewLabel("rt.chain.scan");
    var noCarry = asm.NewLabel("rt.chain.noCarry");
    var copy = asm.NewLabel("rt.chain.copy");
    var openHeader = asm.NewLabel("rt.chain.openHeader");
    var readHeader = asm.NewLabel("rt.chain.readHeader");
    var close = asm.NewLabel("rt.chain.close");
    var missing = asm.NewLabel("rt.chain.missing");
    var headerError = asm.NewLabel("rt.chain.headerError");
    var headerIo = asm.NewLabel("rt.chain.headerIo");
    var returnErrno = asm.NewLabel("rt.chain.returnErrno");
    var invalid = asm.NewLabel("rt.chain.invalid");
    var tooLarge = asm.NewLabel("rt.chain.tooLarge");
    var ioError = asm.NewLabel("rt.chain.ioError");
    var fail = asm.NewLabel("rt.chain.fail");
    ReadOnlySpan<byte> header = [(byte)(C64Prg.LoadAddress & 0xFF), (byte)(C64Prg.LoadAddress >> 8), .. C64Prg.BasicStub];
    var code = BuildChainTrampoline();

    this.Copy16(Zp.Arg, path);
    asm.Immediate(Ldy, 0);
    asm.Bind(nameLoop);
    asm.IndirectY(Lda, Zp.Arg);
    asm.Branch(Beq, nameDone);
    asm.Immediate(Cpy, 16);
    asm.Branch(Bcs, invalid);
    foreach (var character in (ReadOnlySpan<char>)['*', '?', ':', '/', ',', '@']) {
      asm.Immediate(Cmp, character);
      asm.Branch(Beq, invalid);
    }
    asm.Emit(Iny);
    asm.Jump(nameLoop);
    asm.Bind(nameDone);
    asm.Immediate(Cpy, 0);
    asm.Branch(Beq, invalid);

    asm.Call(openHeader);
    asm.Branch(Bcs, fail);
    this.LoadWord(cursor, C64Prg.CodeOrigin);
    asm.Bind(scan);
    asm.Memory(Lda, cursor.Plus(1));
    asm.Immediate(Cmp, C64Prg.MemoryTop >> 8);
    asm.Branch(Bcs, tooLarge);
    asm.Call(Chrin);
    asm.Call(Readst);
    asm.Memory(Sta, status);
    asm.Immediate(M6502Op.And, 0x82);
    asm.Branch(Bne, ioError);
    asm.Memory(Inc, cursor);
    asm.Branch(Bne, noCarry);
    asm.Memory(Inc, cursor.Plus(1));
    asm.Bind(noCarry);
    asm.Memory(Lda, status);
    asm.Immediate(M6502Op.And, 0x40);
    asm.Branch(Beq, scan);

    asm.Call(close);
    asm.Call(this.Routine(M6502Routine.FileCloseAll));
    asm.Call(openHeader);
    asm.Branch(Bcs, fail);
    // Keep only the input channel open, and leave it positioned after the validated header.
    asm.Call(Clrchn);
    asm.Immediate(Lda, CommandChannel);
    asm.Call(Close);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, this.Files.CommandOpen);
    asm.Memory(Ldx, file);
    asm.Call(Chkin);
    asm.Branch(Bcs, ioError);
    asm.Memory(Lda, file);
    asm.Memory(Sta, ChainFile);
    asm.Immediate(Ldx, 0);
    asm.Bind(copy);
    asm.Memory(Lda, trampoline, M6502Index.X);
    asm.Memory(Sta, M6502Address.Absolute(ChainTrampoline), M6502Index.X);
    asm.Emit(Inx);
    asm.Immediate(Cpx, code.Length);
    asm.Branch(Bne, copy);
    this.CopyPageZero(from: this._savedZeroPage, to: M6502Address.CompilerZeroPage(Zp.First));
    asm.Memory(Lda, this._savedPort);
    asm.Memory(Sta, ProcessorPort);
    asm.Memory(Ldx, this._savedStack);
    asm.Emit(Txs);
    asm.Jump(M6502Address.Absolute(ChainTrampoline));

    // The old image is intact on every failure before the trampoline starts.
    asm.Bind(invalid);
    asm.Immediate(Lda, 8);
    asm.Jump(fail);
    asm.Bind(tooLarge);
    asm.Call(close);
    asm.Immediate(Lda, 27);
    asm.Jump(fail);
    asm.Bind(ioError);
    asm.Call(close);
    asm.Immediate(Lda, 5);
    asm.Bind(fail);
    asm.Immediate(Eor, 0xFF);
    asm.Emit(Clc);
    asm.Immediate(Adc, 1);
    asm.Memory(Sta, Zp.Ret);
    asm.Immediate(Lda, 0xFF);
    for (var i = 1; i < 4; ++i)
      asm.Memory(Sta, Zp.Ret.Plus(i));
    asm.Emit(Rts);

    asm.Bind(openHeader);
    this.Copy16(path, Zp.Arg);
    asm.Immediate(Lda, 5);                    // PRG read mode
    asm.Memory(Sta, Zp.Arg.Plus(2));
    asm.Call(this.Routine(M6502Routine.FileOpen));
    asm.Memory(Lda, Zp.Ret.Plus(3));
    asm.Branch(Bmi, missing);
    asm.Memory(Lda, Zp.Ret);
    asm.Memory(Sta, file);
    asm.Emit(Tax);
    asm.Call(Chkin);
    asm.Branch(Bcs, headerIo);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, index);
    asm.Bind(readHeader);
    asm.Call(Chrin);
    asm.Emit(Pha);
    asm.Call(Readst);
    asm.Memory(Sta, status);
    asm.Emit(Pla);
    asm.Memory(Ldx, index);
    asm.Memory(Cmp, expected, M6502Index.X);
    asm.Branch(Bne, headerError);
    asm.Memory(Lda, status);
    asm.Immediate(M6502Op.And, 0x82);
    asm.Branch(Bne, headerIo);
    asm.Memory(Lda, status);
    asm.Branch(Bne, headerError);             // EOF in header: there is no executable body
    asm.Memory(Inc, index);
    asm.Memory(Lda, index);
    asm.Immediate(Cmp, header.Length);
    asm.Branch(Bne, readHeader);
    asm.Emit(Clc);
    asm.Emit(Rts);
    asm.Bind(headerError);
    asm.Call(close);
    asm.Immediate(Lda, 8);
    asm.Jump(returnErrno);
    asm.Bind(headerIo);
    asm.Call(close);
    asm.Immediate(Lda, 5);
    asm.Jump(returnErrno);
    asm.Bind(missing);
    asm.Immediate(Lda, 2);
    asm.Bind(returnErrno);
    asm.Emit(Sec);
    asm.Emit(Rts);

    asm.Bind(close);
    asm.Call(Clrchn);
    asm.Memory(Lda, file);
    asm.Memory(Sta, Zp.Arg);
    asm.Call(this.Routine(M6502Routine.FileClose));
    asm.Emit(Rts);

    asm.Bind(path);
    asm.Bytes([0, 0]);
    asm.Bind(file);
    asm.Bytes([0]);
    asm.Bind(index);
    asm.Bytes([0]);
    asm.Bind(cursor);
    asm.Bytes([0, 0]);
    asm.Bind(status);
    asm.Bytes([0]);
    asm.Bind(expected);
    asm.Bytes(header);
    asm.Bind(trampoline);
    asm.Bytes(code);
  }

  /// <summary>
  /// Assembled at its execution address; no reference may point into the old image.
  /// The store operand is the destination cursor. KERNAL calls can use the original stack,
  /// but no compiler-owned zero-page scratch remains after restoring BASIC's context.
  /// </summary>
  private static byte[] BuildChainTrampoline() {
    var loader = new Mos6502Assembler();
    var loop = loader.NewLabel("loop");
    var store = loader.NewLabel("store");
    var noCarry = loader.NewLabel("noCarry");
    var popFailure = loader.NewLabel("popFailure");
    var failure = loader.NewLabel("failure");
    loader.Bind(loop);
    loader.Memory(Lda, store.Plus(2));
    loader.Immediate(Cmp, C64Prg.MemoryTop >> 8);
    loader.Branch(Bcs, failure);
    loader.Call(Chrin);
    loader.Emit(Pha);
    loader.Call(Readst);
    loader.Memory(Sta, ChainStatus);
    loader.Immediate(M6502Op.And, 0x82);
    loader.Branch(Bne, popFailure);
    loader.Emit(Pla);
    loader.Bind(store);
    loader.Memory(Sta, M6502Address.Absolute(C64Prg.CodeOrigin));
    loader.Memory(Inc, store.Plus(1));
    loader.Branch(Bne, noCarry);
    loader.Memory(Inc, store.Plus(2));
    loader.Bind(noCarry);
    loader.Memory(Lda, ChainStatus);
    loader.Immediate(M6502Op.And, 0x40);
    loader.Branch(Beq, loop);
    loader.Call(Clrchn);
    loader.Memory(Lda, ChainFile);
    loader.Call(Close);
    loader.Jump(M6502Address.Absolute(C64Prg.CodeOrigin));
    loader.Bind(popFailure);
    loader.Emit(Pla);
    loader.Bind(failure);
    loader.Call(Clrchn);
    loader.Memory(Lda, ChainFile);
    loader.Call(Close);
    // No original code survives a partial load; return to the original BASIC caller.
    foreach (var character in "\r?CHAIN I/O ERROR\r") {
      loader.Immediate(Lda, character is >= 'A' and <= 'Z' ? character | 0x80 : character);
      loader.Call(Chrout);
    }
    loader.Emit(Rts);
    var image = loader.Assemble(ChainTrampoline);
    if (image.End > ChainStatus.Offset)
      throw new InvalidOperationException("CHAIN trampoline exceeds the cassette buffer");
    return image.Bytes;
  }
}
