using static PowerBasic.Compiler.Backend.Mos6502.M6502Op;
using Zp = PowerBasic.Compiler.Backend.Mos6502.Mos6502ZeroPage;

namespace PowerBasic.Compiler.Backend.Mos6502;

/// <summary>Disk-backed overflow for the seekable file cache. The user file stays a raw SEQ file.</summary>
public sealed partial class Mos6502Runtime {
  // 254 divides a 1541 data sector exactly. Store 128 logical bytes per record to make the mapping
  // a shift, and a nonzero final byte so DOS cannot hide trailing binary zeros behind an early EOI.
  private const int _REL_RECORD_BYTES = 254, _REL_PAGE_BYTES = 128;
  private const string _REL_SCRATCH_NAME = "PBC-REL-SCRATCH";

  private sealed record SpillCells(M6502Label File, M6502Label Page, M6502Label High, M6502Label Dirty,
    M6502Label Wanted, M6502Label Offset, M6502Label Writing, M6502Label Transfer, M6502Label Failed,
    M6502Label Byte, M6502Label InputStatus, M6502Label Index, M6502Label Limit, M6502Label Buffer);

  private SpillCells? _spillCells;

  private SpillCells Spill => this._spillCells ??= new(asm.NewLabel("rt.spill.file"), asm.NewLabel("rt.spill.page"),
    asm.NewLabel("rt.spill.high"), asm.NewLabel("rt.spill.dirty"), asm.NewLabel("rt.spill.wanted"),
    asm.NewLabel("rt.spill.offset"), asm.NewLabel("rt.spill.writing"), asm.NewLabel("rt.spill.transfer"),
    asm.NewLabel("rt.spill.failed"), asm.NewLabel("rt.spill.byte"), asm.NewLabel("rt.spill.inputStatus"),
    asm.NewLabel("rt.spill.index"), asm.NewLabel("rt.spill.limit"), asm.NewLabel("rt.spill.buffer"));

  private void EmitSpillData() {
    var spill = this.Spill;
    foreach (var (cell, bytes) in (ReadOnlySpan<(M6502Label, int)>)[(spill.File, 1), (spill.Page, 1),
        (spill.High, 1), (spill.Dirty, 1), (spill.Wanted, 1), (spill.Offset, 2), (spill.Writing, 1),
        (spill.Transfer, 1), (spill.Failed, 1), (spill.Byte, 1), (spill.InputStatus, 1), (spill.Index, 1),
        (spill.Limit, 2), (spill.Buffer, _REL_PAGE_BYTES)]) {
      asm.Bind(cell);
      asm.Bytes(new byte[bytes]);
    }
  }

  /// <summary>Sets Ptr to the byte at offset, loading an overflow page if necessary; carry means failure.</summary>
  private void CacheAccess(M6502Address offset, bool writing) {
    this.Copy16(offset, this.Spill.Offset);
    asm.Immediate(Lda, writing ? 1 : 0);
    asm.Memory(Sta, this.Spill.Writing);
    asm.Call(this.Routine(M6502Routine.FileCacheAddress));
  }

  private void EmitCacheAccess() {
    var spill = this.Spill;
    var overflow = asm.NewLabel("rt.spill.address.overflow");
    var resident = asm.NewLabel("rt.spill.address.resident");
    var clean = asm.NewLabel("rt.spill.address.clean");
    var fail = asm.NewLabel("rt.spill.address.fail");
    asm.Memory(Lda, spill.Failed);
    asm.Branch(Bne, fail);
    asm.Memory(Lda, spill.Offset.Plus(1));
    asm.Immediate(Cmp, FileCacheBytes >> 8);
    asm.Branch(Bcs, overflow);
    this.CacheAddress(Zp.Ptr, spill.Offset);
    asm.Emit(Clc);
    asm.Emit(Rts);
    asm.Bind(overflow);
    // Record 1 begins at byte 4096; positions are bounded to 32767, so the record fits in one byte.
    asm.Memory(Lda, spill.Offset);
    asm.EmitAccumulator(Asl);
    asm.Memory(Lda, spill.Offset.Plus(1));
    asm.EmitAccumulator(Rol);
    asm.Emit(Sec);
    asm.Immediate(Sbc, FileCacheBytes / _REL_PAGE_BYTES - 1);
    asm.Memory(Sta, spill.Wanted);
    asm.Memory(Cmp, spill.Page);
    asm.Branch(Beq, resident);
    asm.Call(this.Routine(M6502Routine.FileSpillSwitch));
    asm.Branch(Bcs, fail);
    asm.Bind(resident);
    asm.Memory(Lda, spill.Writing);
    asm.Branch(Beq, clean);
    asm.Memory(Sta, spill.Dirty);
    asm.Bind(clean);
    asm.Memory(Lda, spill.Offset);
    asm.Immediate(M6502Op.And, _REL_PAGE_BYTES - 1);
    asm.Emit(Clc);
    asm.ImmediateLow(Adc, spill.Buffer);
    asm.Memory(Sta, Zp.Ptr);
    asm.ImmediateHigh(Lda, spill.Buffer);
    asm.Immediate(Adc, 0);
    asm.Memory(Sta, Zp.Ptr.Plus(1));
    asm.Emit(Clc);
    asm.Emit(Rts);
    asm.Bind(fail);
    asm.Immediate(Lda, 1);
    asm.Memory(Sta, spill.Failed);
    asm.Emit(Sec);
    asm.Emit(Rts);
  }

  private void EmitSpillSwitch() {
    var spill = this.Spill;
    var opened = asm.NewLabel("rt.spill.switch.opened");
    var existing = asm.NewLabel("rt.spill.switch.existing");
    var clear = asm.NewLabel("rt.spill.switch.clear");
    var restore = asm.NewLabel("rt.spill.switch.restore");
    var output = asm.NewLabel("rt.spill.switch.output");
    var done = asm.NewLabel("rt.spill.switch.done");
    var fail = asm.NewLabel("rt.spill.switch.fail");
    asm.Memory(Lda, spill.File);
    asm.Branch(Bne, opened);
    asm.Call(this.Routine(M6502Routine.FileSpillOpen));
    asm.Branch(Bcs, fail);
    asm.Bind(opened);
    asm.Call(this.Routine(M6502Routine.FileSpillFlush));
    asm.Branch(Bcs, fail);
    asm.Memory(Lda, spill.Wanted);
    asm.Memory(Sta, spill.Page);
    asm.Memory(Cmp, spill.High);
    asm.Branch(Bcc, existing);
    asm.Branch(Beq, existing);
    asm.Immediate(Ldx, _REL_PAGE_BYTES - 1);
    asm.Immediate(Lda, 0);
    asm.Bind(clear);
    asm.Memory(Sta, spill.Buffer, M6502Index.X);
    asm.Emit(Dex);
    asm.Branch(Bpl, clear);
    asm.Jump(restore);
    asm.Bind(existing);
    asm.Call(this.Routine(M6502Routine.FileSpillLoad));
    asm.Branch(Bcs, fail);
    // Import and export also have a sequential channel open. Restore it only after a page switch.
    asm.Bind(restore);
    asm.Memory(Lda, spill.Transfer);
    asm.Branch(Beq, done);
    asm.Memory(Ldx, this.Cache.File);
    asm.Immediate(Cmp, 2);
    asm.Branch(Beq, output);
    asm.Call(Chkin);
    asm.Emit(Rts);
    asm.Bind(output);
    asm.Call(Chkout);
    asm.Emit(Rts);
    asm.Bind(done);
    asm.Emit(Clc);
    asm.Emit(Rts);
    asm.Bind(fail);
    asm.Emit(Sec);
    asm.Emit(Rts);
  }

  private void EmitSpillOpen() {
    var spill = this.Spill;
    var files = this.Files;
    var find = asm.NewLabel("rt.spill.open.find");
    var next = asm.NewLabel("rt.spill.open.next");
    var found = asm.NewLabel("rt.spill.open.found");
    var probe = asm.NewLabel("rt.spill.open.probe");
    var close = asm.NewLabel("rt.spill.open.close");
    var fail = asm.NewLabel("rt.spill.open.fail");

    // Do not mistake a new user file with the reserved scratch name for an unused name.
    asm.Memory(Lda, this.Cache.NameLength);
    asm.Emit(Sec);
    asm.Immediate(Sbc, _REL_SCRATCH_NAME.Length);
    asm.Branch(Bcc, probe);
    asm.Emit(Tax);
    foreach (var character in _REL_SCRATCH_NAME) {
      asm.Memory(Lda, this.Cache.Name, M6502Index.X);
      asm.Immediate(Cmp, character);
      asm.Branch(Bne, probe);
      asm.Emit(Inx);
    }
    asm.Jump(fail);
    asm.Bind(probe);
    asm.Call(Clrchn);
    asm.Immediate(Ldx, LastFile);
    asm.Bind(find);
    asm.Emit(Txa);
    asm.Memory(Cmp, this.Cache.File);
    asm.Branch(Beq, next);
    asm.Memory(Lda, files.InUse, M6502Index.X);
    asm.Branch(Beq, found);
    asm.Bind(next);
    asm.Emit(Dex);
    asm.Immediate(Cpx, FirstFile);
    asm.Branch(Bcs, find);
    asm.Jump(fail);
    asm.Bind(found);
    asm.Memory(Stx, spill.File);

    // Probe the name without a record length: existing REL files can otherwise be reopened by OPEN.
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, files.NameLength);
    this.AppendText("0:" + _REL_SCRATCH_NAME);
    this.OpenNamed(spill.File);
    asm.Branch(Bcs, fail);
    asm.Call(this.Routine(M6502Routine.FileStatus));
    asm.Memory(Lda, spill.File);
    asm.Call(Close);
    asm.Memory(Lda, files.Status);
    asm.Immediate(Cmp, '6');
    asm.Branch(Bne, fail);
    asm.Memory(Lda, files.StatusOnes);
    asm.Immediate(Cmp, '2');
    asm.Branch(Bne, fail);
    this.AppendText(",L,");
    asm.Immediate(Lda, _REL_RECORD_BYTES);
    asm.Memory(Sta, files.Name, M6502Index.X);
    asm.Memory(Inc, files.NameLength);
    this.OpenNamed(spill.File);
    asm.Branch(Bcs, fail);
    asm.Call(this.Routine(M6502Routine.FileStatus));
    asm.Branch(Bcs, close);
    asm.Memory(Ldx, spill.File);
    asm.Immediate(Lda, 1);
    asm.Memory(Sta, files.InUse, M6502Index.X);
    asm.Emit(Clc);
    asm.Emit(Rts);
    asm.Bind(close);
    asm.Memory(Lda, spill.File);
    asm.Call(Close);
    asm.Bind(fail);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, spill.File);
    asm.Emit(Sec);
    asm.Emit(Rts);
  }

  /// <summary>1541 User's Guide, chapter 7: P, secondary+96, record low/high, position (one-based).</summary>
  private void EmitSpillPosition() {
    var fail = asm.NewLabel("rt.spill.position.fail");
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, this.Files.Status);
    asm.Memory(Sta, this.Files.StatusOnes);
    asm.Call(Clrchn);
    asm.Immediate(Ldx, CommandChannel);
    asm.Call(Chkout);
    asm.Branch(Bcs, fail);
    asm.Immediate(Lda, 'P');
    asm.Call(Chrout);
    asm.Memory(Lda, this.Spill.File);
    asm.Emit(Clc);
    asm.Immediate(Adc, 96);
    asm.Call(Chrout);
    asm.Memory(Lda, this.Spill.Page);
    asm.Call(Chrout);
    asm.Immediate(Lda, 0);
    asm.Call(Chrout);
    asm.Immediate(Lda, 1);
    asm.Call(Chrout);
    asm.Call(Clrchn);
    asm.Jump(this.Routine(M6502Routine.FileStatus));
    asm.Bind(fail);
    asm.Call(Clrchn);
    asm.Emit(Sec);
    asm.Emit(Rts);
  }

  private void EmitSpillFlush() {
    var spill = this.Spill;
    var files = this.Files;
    var write = asm.NewLabel("rt.spill.flush.write");
    var loop = asm.NewLabel("rt.spill.flush.loop");
    var payload = asm.NewLabel("rt.spill.flush.payload");
    var send = asm.NewLabel("rt.spill.flush.send");
    var saved = asm.NewLabel("rt.spill.flush.saved");
    var done = asm.NewLabel("rt.spill.flush.done");
    var fail = asm.NewLabel("rt.spill.flush.fail");
    asm.Memory(Lda, spill.Dirty);
    asm.Branch(Beq, done);
    asm.Call(this.Routine(M6502Routine.FileSpillPosition));
    asm.Branch(Bcc, write);
    // DOS 50 is expected only when creating the next record, not when rewriting an existing one.
    asm.Memory(Lda, spill.Page);
    asm.Memory(Cmp, spill.High);
    asm.Branch(Bcc, fail);
    asm.Branch(Beq, fail);
    asm.Memory(Lda, files.Status);
    asm.Immediate(Cmp, '5');
    asm.Branch(Bne, fail);
    asm.Memory(Lda, files.StatusOnes);
    asm.Immediate(Cmp, '0');
    asm.Branch(Bne, fail);
    asm.Bind(write);
    asm.Memory(Ldx, spill.File);
    asm.Call(Chkout);
    asm.Branch(Bcs, fail);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, spill.Index);
    asm.Bind(loop);
    asm.Memory(Ldx, spill.Index);
    asm.Immediate(Cpx, _REL_PAGE_BYTES);
    asm.Branch(Bcc, payload);
    asm.Immediate(Lda, 0);
    asm.Immediate(Cpx, _REL_RECORD_BYTES - 1);
    asm.Branch(Bne, send);
    asm.Immediate(Lda, 1);
    asm.Jump(send);
    asm.Bind(payload);
    asm.Memory(Lda, spill.Buffer, M6502Index.X);
    asm.Bind(send);
    asm.Call(Chrout);
    asm.Call(Readst);
    asm.Immediate(M6502Op.And, 0x83);
    asm.Branch(Bne, fail);
    asm.Memory(Inc, spill.Index);
    asm.Memory(Lda, spill.Index);
    asm.Immediate(Cmp, _REL_RECORD_BYTES);
    asm.Branch(Bne, loop);
    asm.Call(Clrchn);
    asm.Call(this.Routine(M6502Routine.FileStatus));
    asm.Branch(Bcs, fail);
    // Repositioning after a write commits the record before a subsequent read (1541 DOS).
    asm.Call(this.Routine(M6502Routine.FileSpillPosition));
    asm.Branch(Bcs, fail);
    asm.Memory(Lda, spill.Page);
    asm.Memory(Cmp, spill.High);
    asm.Branch(Bcc, saved);
    asm.Memory(Sta, spill.High);
    asm.Bind(saved);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, spill.Dirty);
    asm.Bind(done);
    asm.Emit(Clc);
    asm.Emit(Rts);
    asm.Bind(fail);
    asm.Call(Clrchn);
    asm.Emit(Sec);
    asm.Emit(Rts);
  }

  private void EmitSpillLoad() {
    var spill = this.Spill;
    var loop = asm.NewLabel("rt.spill.load.loop");
    var padding = asm.NewLabel("rt.spill.load.padding");
    var check = asm.NewLabel("rt.spill.load.check");
    var last = asm.NewLabel("rt.spill.load.last");
    var fail = asm.NewLabel("rt.spill.load.fail");
    asm.Call(this.Routine(M6502Routine.FileSpillPosition));
    asm.Branch(Bcs, fail);
    asm.Memory(Ldx, spill.File);
    asm.Call(Chkin);
    asm.Branch(Bcs, fail);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, spill.Index);
    asm.Bind(loop);
    asm.Call(Chrin);
    asm.Memory(Ldx, spill.Index);
    asm.Immediate(Cpx, _REL_PAGE_BYTES);
    asm.Branch(Bcs, padding);
    asm.Memory(Sta, spill.Buffer, M6502Index.X);
    asm.Jump(check);
    asm.Bind(padding);
    asm.Immediate(Cpx, _REL_RECORD_BYTES - 1);
    asm.Branch(Beq, last);
    asm.Bind(check);
    asm.Call(Readst);
    asm.Immediate(M6502Op.And, 0xC2);
    asm.Branch(Bne, fail);
    asm.Memory(Inc, spill.Index);
    asm.Jump(loop);
    asm.Bind(last);
    asm.Immediate(Cmp, 1);
    asm.Branch(Bne, fail);
    asm.Call(Readst);
    asm.Immediate(M6502Op.And, 0x82);
    asm.Branch(Bne, fail);
    asm.Call(Clrchn);
    asm.Emit(Clc);
    asm.Emit(Rts);
    asm.Bind(fail);
    asm.Call(Clrchn);
    asm.Emit(Sec);
    asm.Emit(Rts);
  }

  /// <summary>Release the private channel and remove only a scratch file successfully opened by this runtime.</summary>
  private void EmitSpillCleanup() {
    var spill = this.Spill;
    var done = asm.NewLabel("rt.spill.cleanup.done");
    var reset = asm.NewLabel("rt.spill.cleanup.reset");
    asm.Emit(Clc);
    asm.Memory(Lda, spill.File);
    asm.Branch(Beq, done);
    asm.Call(Clrchn);
    asm.Memory(Lda, spill.File);
    asm.Call(Close);
    asm.Memory(Ldx, spill.File);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, this.Files.InUse, M6502Index.X);
    asm.Immediate(Ldx, CommandChannel);
    asm.Call(Chkout);
    asm.Branch(Bcs, reset);
    foreach (var character in "S0:" + _REL_SCRATCH_NAME + "\r") {
      asm.Immediate(Lda, character);
      asm.Call(Chrout);
    }
    asm.Call(Clrchn);
    asm.Call(this.Routine(M6502Routine.FileStatus));
    asm.Bind(reset);
    asm.Emit(Php);
    asm.Call(Clrchn);
    asm.Emit(Plp);
    asm.Bind(done);
    asm.Emit(Php);
    asm.Immediate(Lda, 0);
    foreach (var cell in (ReadOnlySpan<M6502Label>)[spill.File, spill.Page, spill.High, spill.Dirty,
        spill.Transfer, spill.Failed])
      asm.Memory(Sta, cell);
    asm.Emit(Plp);
    asm.Emit(Rts);
  }

  /// <summary>Zero-fill from the logical size to Limit, preserving any other bytes of an overflow record.</summary>
  private void EmitCacheFill() {
    var spill = this.Spill;
    var cache = this.Cache;
    var loop = asm.NewLabel("rt.spill.fill.loop");
    var done = asm.NewLabel("rt.spill.fill.done");
    var fail = asm.NewLabel("rt.spill.fill.fail");
    asm.Bind(loop);
    asm.Memory(Lda, cache.Size);
    asm.Memory(Cmp, spill.Limit);
    asm.Memory(Lda, cache.Size.Plus(1));
    asm.Memory(Sbc, spill.Limit.Plus(1));
    asm.Branch(Bcs, done);
    this.CacheAccess(cache.Size, true);
    asm.Branch(Bcs, fail);
    asm.Immediate(Ldy, 0);
    asm.Immediate(Lda, 0);
    asm.IndirectY(Sta, Zp.Ptr);
    this.Increment16(cache.Size);
    asm.Jump(loop);
    asm.Bind(done);
    asm.Emit(Clc);
    asm.Emit(Rts);
    asm.Bind(fail);
    asm.Emit(Sec);
    asm.Emit(Rts);
  }
}
