using static PowerBasic.Compiler.Backend.Mos6502.M6502Op;
using Zp = PowerBasic.Compiler.Backend.Mos6502.Mos6502ZeroPage;

namespace PowerBasic.Compiler.Backend.Mos6502;

/// <summary>
/// RANDOM and BINARY files - the mode that reads, writes and seeks - on a drive whose files only go
/// forwards: the first 4 KB stay in RAM and overflow pages live in a private REL file.
/// OPEN imports the raw sequential bytes; CLOSE or the return to BASIC exports them with @0:
/// if changed. One seekable file can be open at a time; signed 16-bit positions remain the limit.
/// </summary>
public sealed partial class Mos6502Runtime {

  /// <summary>The resident prefix of a RANDOM or BINARY file.</summary>
  public const int FileCacheBytes = 4096;

  /// <summary>
  /// The cache's <see cref="FileCacheBytes"/> of uninitialised storage, which the program reserves
  /// when it seeks at all; without it, RANDOM and BINARY files fail to open.
  /// </summary>
  public M6502Label? FileCache { get; set; }

  /// <summary>The cache's state: the logical file it holds (0 for none), its size, the position, whether it changed, and its name.</summary>
  private sealed record CacheCells(M6502Label File, M6502Label Size, M6502Label Position, M6502Label Dirty,
    M6502Label NameLength, M6502Label Name);

  private CacheCells? _cacheCells;

  private CacheCells Cache => this._cacheCells ??= new(asm.NewLabel("rt.cache.file"), asm.NewLabel("rt.cache.size"),
    asm.NewLabel("rt.cache.position"), asm.NewLabel("rt.cache.dirty"), asm.NewLabel("rt.cache.nameLength"),
    asm.NewLabel("rt.cache.name"));

  private M6502Label CacheBuffer => this.FileCache ?? throw new InvalidOperationException("the file cache was not reserved");

  private void EmitCacheData() {
    var cells = this.Cache;
    foreach (var (cell, bytes) in (ReadOnlySpan<(M6502Label, int)>)[(cells.File, 1), (cells.Size, 2), (cells.Position, 2),
        (cells.Dirty, 1), (cells.NameLength, 1), (cells.Name, NameBytes)]) {
      asm.Bind(cell);
      asm.Bytes(new byte[bytes]);
    }
    this.EmitSpillData();
  }

  /// <summary>
  /// <c>sys_truncate(fd, length)</c>: SETEOF on the cached RANDOM or BINARY file - its size becomes the
  /// length, written back whole when it closes. Any other descriptor is refused with -1: a sequential
  /// file on the 1541 only goes forwards.
  /// </summary>
  private void EmitFileTruncate() {
    var refused = asm.NewLabel("rt.cache.truncate.refused");
    if (this.FileCache is not null) {
      asm.Memory(Lda, this.Cache.File);
      asm.Branch(Beq, refused);
      asm.Memory(Cmp, Zp.Arg);
      asm.Branch(Bne, refused);
      asm.Memory(Lda, Zp.Arg.Plus(3));
      asm.Branch(Bmi, refused);
      this.Copy16(Zp.Arg.Plus(2), this.Spill.Limit);
      asm.Call(this.Routine(M6502Routine.FileCacheFill));
      asm.Branch(Bcs, refused);
      this.Copy16(this.Spill.Limit, this.Cache.Size);
      asm.Immediate(Lda, 1);
      asm.Memory(Sta, this.Cache.Dirty);
      asm.Immediate(Lda, 0);
      this.ReturnByte();
      asm.Emit(Rts);
    }
    asm.Bind(refused);
    this.ReturnFailure();
    asm.Emit(Rts);
  }

  /// <summary>Jumps to <paramref name="target"/> when the descriptor in <paramref name="fd"/> is the cached file.</summary>
  private void WhenCached(M6502Address fd, M6502Label target) {
    if (this.FileCache is null)
      return;
    var other = asm.NewLabel("rt.cache.notCached");
    asm.Memory(Lda, fd);
    asm.Memory(Cmp, this.Cache.File);
    asm.Branch(Bne, other);
    asm.Jump(target);
    asm.Bind(other);
  }

  /// <summary><paramref name="pointer"/> = the cache's address plus the 16-bit <paramref name="offset"/>.</summary>
  private void CacheAddress(M6502Address pointer, M6502Address offset) {
    asm.Emit(Clc);
    asm.ImmediateLow(Lda, this.CacheBuffer);
    asm.Memory(Adc, offset);
    asm.Memory(Sta, pointer);
    asm.ImmediateHigh(Lda, this.CacheBuffer);
    asm.Memory(Adc, offset.Plus(1));
    asm.Memory(Sta, pointer.Plus(1));
  }

  /// <summary>Increments the 16-bit cell at <paramref name="cell"/>.</summary>
  private void Increment16(M6502Address cell) {
    var done = asm.NewLabel("rt.cache.incremented");
    asm.Memory(Inc, cell);
    asm.Branch(Bne, done);
    asm.Memory(Inc, cell.Plus(1));
    asm.Bind(done);
  }

  private void Decrement16(M6502Address cell) {
    var low = asm.NewLabel("rt.cache.decrement.low");
    asm.Memory(Lda, cell);
    asm.Branch(Bne, low);
    asm.Memory(Dec, cell.Plus(1));
    asm.Bind(low);
    asm.Memory(Dec, cell);
  }

  private void Copy16(M6502Address from, M6502Address to) {
    for (var i = 0; i < 2; ++i) {
      asm.Memory(Lda, from.Plus(i));
      asm.Memory(Sta, to.Plus(i));
    }
  }

  /// <summary>Sets Ret to the 16-bit cell at <paramref name="cell"/>, zero-extended.</summary>
  private void Return16(M6502Address cell) {
    this.Copy16(cell, Zp.Ret);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, Zp.Ret.Plus(2));
    asm.Memory(Sta, Zp.Ret.Plus(3));
  }

  /// <summary>
  /// <c>sys_open(path, 3)</c>, from <see cref="M6502Routine.FileOpen"/> with the free logical file in
  /// its <c>File</c> cell: reads the whole file into the cache.
  /// </summary>
  private void EmitFileOpenCached() {
    var files = this.Files;
    var cache = this.Cache;
    var spill = this.Spill;
    var copyName = asm.NewLabel("rt.cache.open.copyName");
    var named = asm.NewLabel("rt.cache.open.named");
    var load = asm.NewLabel("rt.cache.open.load");
    var loaded = asm.NewLabel("rt.cache.open.loaded");
    var missing = asm.NewLabel("rt.cache.open.missing");
    var gotByte = asm.NewLabel("rt.cache.open.gotByte");
    var ready = asm.NewLabel("rt.cache.open.ready");
    var close = asm.NewLabel("rt.cache.open.close");
    var release = asm.NewLabel("rt.cache.open.release");
    var fail = asm.NewLabel("rt.cache.open.fail");
    asm.Memory(Lda, cache.File);
    asm.Branch(Bne, fail);
    asm.Memory(Lda, files.File);
    asm.Memory(Sta, cache.File);
    asm.Immediate(Lda, 0);
    foreach (var cell in (ReadOnlySpan<M6502Address>)[files.NameLength, cache.Size, ((M6502Address)cache.Size).Plus(1),
        cache.Position, ((M6502Address)cache.Position).Plus(1), cache.Dirty])
      asm.Memory(Sta, cell);
    asm.Call(this.Routine(M6502Routine.FileAppendPath));
    asm.Memory(Ldx, files.NameLength);
    asm.Memory(Stx, cache.NameLength);
    asm.Bind(copyName);
    asm.Emit(Dex);
    asm.Branch(Bmi, named);
    asm.Memory(Lda, files.Name, M6502Index.X);
    asm.Memory(Sta, cache.Name, M6502Index.X);
    asm.Jump(copyName);
    asm.Bind(named);
    this.AppendText(",S,R");
    this.OpenNamed(cache.File);
    asm.Branch(Bcs, release);
    asm.Call(this.Routine(M6502Routine.FileStatus));
    asm.Branch(Bcs, missing);

    asm.Immediate(Lda, 1);
    asm.Memory(Sta, spill.Transfer);
    asm.Memory(Ldx, cache.File);
    asm.Call(Chkin);
    asm.Branch(Bcs, close);
    asm.Bind(load);
    asm.Call(Chrin);
    asm.Memory(Sta, spill.Byte);
    asm.Call(Readst);
    asm.Memory(Sta, spill.InputStatus);
    asm.Immediate(M6502Op.And, 0x82);
    asm.Branch(Beq, gotByte);
    asm.Memory(Lda, spill.InputStatus);
    asm.Immediate(Cmp, 0x42); // empty file: no byte accompanies EOI
    asm.Branch(Beq, loaded);
    asm.Jump(close);
    asm.Bind(gotByte);
    asm.Memory(Lda, cache.Size);
    asm.Immediate(Cmp, 0xFF);
    var fits = asm.NewLabel("rt.cache.open.fits");
    asm.Branch(Bne, fits);
    asm.Memory(Lda, cache.Size.Plus(1));
    asm.Immediate(Cmp, 0x7F);
    asm.Branch(Beq, close);
    asm.Bind(fits);
    this.CacheAccess(cache.Size, true);
    asm.Branch(Bcs, close);
    asm.Memory(Lda, spill.Byte);
    asm.Immediate(Ldy, 0);
    asm.IndirectY(Sta, Zp.Ptr);
    this.Increment16(cache.Size);
    asm.Memory(Lda, spill.InputStatus);
    asm.Immediate(M6502Op.And, 0x40);
    asm.Branch(Beq, load);
    asm.Bind(loaded);
    asm.Call(Clrchn);
    asm.Memory(Lda, cache.File);
    asm.Call(Close);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, spill.Transfer);
    asm.Jump(ready);

    asm.Bind(missing);
    asm.Memory(Lda, cache.File);
    asm.Call(Close);
    // Only 62 FILE NOT FOUND is an empty new file, not a bad disk or a type mismatch.
    asm.Memory(Lda, files.Status);
    asm.Immediate(Cmp, '6');
    asm.Branch(Bne, release);
    asm.Memory(Lda, files.StatusOnes);
    asm.Immediate(Cmp, '2');
    asm.Branch(Bne, release);
    asm.Immediate(Lda, 1);
    asm.Memory(Sta, cache.Dirty);

    asm.Bind(ready);
    asm.Memory(Ldx, cache.File);
    asm.Immediate(Lda, 1);
    asm.Memory(Sta, files.InUse, M6502Index.X);
    asm.Emit(Txa);
    this.ReturnByte();
    asm.Emit(Rts);

    asm.Bind(close);
    asm.Call(Clrchn);
    asm.Memory(Lda, cache.File);
    asm.Call(Close);
    asm.Bind(release);
    asm.Call(this.Routine(M6502Routine.FileSpillCleanup));
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, cache.File);
    asm.Memory(Sta, cache.Dirty);
    asm.Bind(fail);
    this.ReturnFailure();
    asm.Emit(Rts);
  }

  /// <summary><c>SETLFS file, 8, file</c>, <c>SETNAM</c> with the name built so far, and <c>OPEN</c>: carry set when it fails.</summary>
  private void OpenNamed(M6502Address file) {
    var files = this.Files;
    asm.Memory(Lda, file);
    asm.Immediate(Ldx, Device);
    asm.Memory(Ldy, file);
    asm.Call(Setlfs);
    asm.Memory(Lda, files.NameLength);
    asm.ImmediateLow(Ldx, files.Name);
    asm.ImmediateHigh(Ldy, files.Name);
    asm.Call(Setnam);
    asm.Call(Open);
  }

  /// <summary><c>sys_read</c> on the cached file: up to the length, from the position, never past the end.</summary>
  private void EmitFileReadCached() {
    var cache = this.Cache;
    var some = asm.NewLabel("rt.cache.read.some");
    var counted = asm.NewLabel("rt.cache.read.counted");
    var loop = asm.NewLabel("rt.cache.read.loop");
    var done = asm.NewLabel("rt.cache.read.done");
    var fail = asm.NewLabel("rt.cache.read.fail");
    // Temp = max(0, size - position), limited to the requested length.
    asm.Emit(Sec);
    asm.Memory(Lda, cache.Size);
    asm.Memory(Sbc, cache.Position);
    asm.Memory(Sta, Zp.Temp);
    asm.Memory(Lda, cache.Size.Plus(1));
    asm.Memory(Sbc, cache.Position.Plus(1));
    asm.Memory(Sta, Zp.Temp.Plus(1));
    asm.Branch(Bcs, some);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, Zp.Temp);
    asm.Memory(Sta, Zp.Temp.Plus(1));
    asm.Bind(some);
    asm.Memory(Lda, Zp.Arg.Plus(8));
    asm.Memory(Ora, Zp.Arg.Plus(9));
    asm.Branch(Bne, counted);
    asm.Memory(Lda, Zp.Arg.Plus(6));
    asm.Memory(Cmp, Zp.Temp);
    asm.Memory(Lda, Zp.Arg.Plus(7));
    asm.Memory(Sbc, Zp.Temp.Plus(1));
    asm.Branch(Bcs, counted);
    this.Copy16(Zp.Arg.Plus(6), Zp.Temp);
    asm.Bind(counted);
    this.Return16(Zp.Temp);
    this.Copy16(Zp.Arg.Plus(4), Zp.Ptr2);
    asm.Bind(loop);
    asm.Memory(Lda, Zp.Temp);
    asm.Memory(Ora, Zp.Temp.Plus(1));
    asm.Branch(Beq, done);
    this.CacheAccess(cache.Position, false);
    asm.Branch(Bcs, fail);
    asm.Immediate(Ldy, 0);
    asm.IndirectY(Lda, Zp.Ptr);
    asm.IndirectY(Sta, Zp.Ptr2);
    this.Increment16(cache.Position);
    this.Increment16(Zp.Ptr2);
    this.Decrement16(Zp.Temp);
    asm.Jump(loop);
    asm.Bind(done);
    asm.Emit(Rts);
    asm.Bind(fail);
    this.RaiseError(61);
  }

  /// <summary>
  /// <c>sys_write</c> on the cached file: the bytes at the position, a gap before it - left by a
  /// seek past the end - filled with zeros, and the file as long as the furthest byte written.
  /// </summary>
  private void EmitFileWriteCached() {
    var cache = this.Cache;
    var loop = asm.NewLabel("rt.cache.write.loop");
    var written = asm.NewLabel("rt.cache.write.written");
    var full = asm.NewLabel("rt.cache.write.full");
    var done = asm.NewLabel("rt.cache.write.done");
    // Validate the entire transfer before changing anything: the signed 16-bit seek ABI is unchanged.
    asm.Memory(Lda, Zp.Arg.Plus(4));
    asm.Memory(Ora, Zp.Arg.Plus(5));
    asm.Branch(Bne, full);
    asm.Memory(Lda, Zp.Arg.Plus(2));
    asm.Memory(Ora, Zp.Arg.Plus(3));
    asm.Branch(Beq, done);
    asm.Emit(Clc);
    asm.Memory(Lda, cache.Position);
    asm.Memory(Adc, Zp.Arg.Plus(2));
    asm.Memory(Sta, Zp.Temp2);
    asm.Memory(Lda, cache.Position.Plus(1));
    asm.Memory(Adc, Zp.Arg.Plus(3));
    asm.Memory(Sta, Zp.Temp2.Plus(1));
    asm.Branch(Bcs, full);
    asm.Branch(Bmi, full);
    this.Copy16(cache.Position, this.Spill.Limit);
    asm.Call(this.Routine(M6502Routine.FileCacheFill));
    asm.Branch(Bcs, full);
    this.Copy16(Zp.Arg, Zp.Ptr2);
    this.Copy16(Zp.Arg.Plus(2), Zp.Temp);
    asm.Bind(loop);
    asm.Memory(Lda, Zp.Temp);
    asm.Memory(Ora, Zp.Temp.Plus(1));
    asm.Branch(Beq, written);
    this.CacheAccess(cache.Position, true);
    asm.Branch(Bcs, full);
    asm.Immediate(Ldy, 0);
    asm.IndirectY(Lda, Zp.Ptr2);
    asm.IndirectY(Sta, Zp.Ptr);
    this.Increment16(cache.Position);
    this.Increment16(Zp.Ptr2);
    this.Decrement16(Zp.Temp);
    asm.Jump(loop);
    asm.Bind(written);
    asm.Immediate(Lda, 1);
    asm.Memory(Sta, cache.Dirty);
    asm.Memory(Lda, cache.Size);
    asm.Memory(Cmp, Zp.Temp2);
    asm.Memory(Lda, cache.Size.Plus(1));
    asm.Memory(Sbc, Zp.Temp2.Plus(1));
    asm.Branch(Bcs, done);
    this.Copy16(Zp.Temp2, cache.Size);
    asm.Bind(done);
    for (var i = 0; i < 4; ++i) {
      asm.Memory(Lda, Zp.Arg.Plus(2 + i));
      asm.Memory(Sta, Zp.Ret.Plus(i));
    }
    asm.Emit(Rts);
    asm.Bind(full);
    this.RaiseError(61);
  }

  /// <summary>
  /// <c>sys_seek(fd, offset, whence)</c>: fd at Arg, the offset's low word at Arg+2, whence (0 the
  /// start, 1 the position, 2 the end) at Arg+4; answers the new position, or -1 for a file that
  /// cannot seek. A position before the start is the start.
  /// </summary>
  private void EmitFileSeek() {
    var cache = this.Cache;
    var fromPosition = asm.NewLabel("rt.cache.seek.fromPosition");
    var fromEnd = asm.NewLabel("rt.cache.seek.fromEnd");
    var add = asm.NewLabel("rt.cache.seek.add");
    var placed = asm.NewLabel("rt.cache.seek.placed");
    var full = asm.NewLabel("rt.cache.seek.full");
    var fail = asm.NewLabel("rt.cache.seek.fail");
    asm.Memory(Lda, cache.File);
    asm.Branch(Beq, fail);
    asm.Memory(Cmp, Zp.Arg);
    asm.Branch(Bne, fail);
    asm.Memory(Lda, this.Spill.Failed);
    asm.Branch(Bne, fail);
    asm.Memory(Lda, Zp.Arg.Plus(4));
    asm.Immediate(Cmp, 1);
    asm.Branch(Beq, fromPosition);
    asm.Immediate(Cmp, 2);
    asm.Branch(Beq, fromEnd);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, Zp.Temp);
    asm.Memory(Sta, Zp.Temp.Plus(1));
    asm.Jump(add);
    asm.Bind(fromPosition);
    this.Copy16(cache.Position, Zp.Temp);
    asm.Jump(add);
    asm.Bind(fromEnd);
    this.Copy16(cache.Size, Zp.Temp);
    asm.Bind(add);
    asm.Emit(Clc);
    asm.Memory(Lda, Zp.Temp);
    asm.Memory(Adc, Zp.Arg.Plus(2));
    asm.Memory(Sta, Zp.Temp);
    asm.Memory(Lda, Zp.Temp.Plus(1));
    asm.Memory(Adc, Zp.Arg.Plus(3));
    asm.Memory(Sta, Zp.Temp.Plus(1));
    asm.Branch(Bpl, placed);
    asm.Memory(Lda, Zp.Arg.Plus(3));
    asm.Branch(Bpl, full); // positive overflow is not a seek before the start
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, Zp.Temp);
    asm.Memory(Sta, Zp.Temp.Plus(1));
    asm.Bind(placed);
    this.Copy16(Zp.Temp, cache.Position);
    this.Return16(cache.Position);
    asm.Emit(Rts);
    asm.Bind(full);
    this.RaiseError(61);
    asm.Bind(fail);
    this.ReturnFailure();
    asm.Emit(Rts);
  }

  /// <summary>Writes the cached file back whole when it changed, and lets it go.</summary>
  private void EmitFileFlushCache() {
    var files = this.Files;
    var cache = this.Cache;
    var spill = this.Spill;
    var copyName = asm.NewLabel("rt.cache.flush.copyName");
    var named = asm.NewLabel("rt.cache.flush.named");
    var loop = asm.NewLabel("rt.cache.flush.loop");
    var written = asm.NewLabel("rt.cache.flush.written");
    var shut = asm.NewLabel("rt.cache.flush.shut");
    var fail = asm.NewLabel("rt.cache.flush.fail");
    var done = asm.NewLabel("rt.cache.flush.done");
    var cleanup = asm.NewLabel("rt.cache.flush.cleanup");
    asm.Memory(Lda, spill.Failed);
    asm.Branch(Bne, done); // an earlier transfer failed: never export the damaged cache
    asm.Memory(Lda, cache.Dirty);
    asm.Branch(Beq, done);
    // Commit the last dirty page before opening the user's file for replacement.
    asm.Call(this.Routine(M6502Routine.FileSpillFlush));
    asm.Branch(Bcs, fail);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, files.NameLength);
    this.AppendText("@0:");
    asm.Immediate(Ldy, 0);
    asm.Memory(Ldx, files.NameLength);
    asm.Bind(copyName);
    asm.Memory(Cpy, cache.NameLength);
    asm.Branch(Beq, named);
    asm.Memory(Lda, cache.Name, M6502Index.Y);
    asm.Memory(Sta, files.Name, M6502Index.X);
    asm.Emit(Inx);
    asm.Emit(Iny);
    asm.Jump(copyName);
    asm.Bind(named);
    asm.Memory(Stx, files.NameLength);
    this.AppendText(",S,W");
    this.OpenNamed(cache.File);
    asm.Branch(Bcs, fail);
    asm.Call(this.Routine(M6502Routine.FileStatus));
    asm.Branch(Bcs, shut);
    asm.Memory(Ldx, cache.File);
    asm.Call(Chkout);
    asm.Branch(Bcs, shut);
    asm.Immediate(Lda, 2);
    asm.Memory(Sta, spill.Transfer);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, spill.Limit);
    asm.Memory(Sta, spill.Limit.Plus(1));
    asm.Bind(loop);
    asm.Memory(Lda, spill.Limit);
    asm.Memory(Cmp, cache.Size);
    asm.Memory(Lda, spill.Limit.Plus(1));
    asm.Memory(Sbc, cache.Size.Plus(1));
    asm.Branch(Bcs, written);
    this.CacheAccess(spill.Limit, false);
    asm.Branch(Bcs, shut);
    asm.Immediate(Ldy, 0);
    asm.IndirectY(Lda, Zp.Ptr);
    asm.Call(Chrout);
    asm.Call(Readst);
    asm.Immediate(M6502Op.And, 0x83);
    asm.Branch(Bne, shut);
    this.Increment16(spill.Limit);
    asm.Jump(loop);
    asm.Bind(written);
    asm.Call(Clrchn);
    asm.Memory(Lda, cache.File);
    asm.Call(Close);
    asm.Call(this.Routine(M6502Routine.FileStatus));
    asm.Branch(Bcs, fail);
    asm.Jump(done);
    asm.Bind(shut);
    asm.Call(Clrchn);
    asm.Memory(Lda, cache.File);
    asm.Call(Close);
    asm.Bind(fail);
    asm.Emit(Sec);
    asm.Jump(cleanup);
    asm.Bind(done);
    asm.Emit(Clc);
    asm.Bind(cleanup);
    // Reset ownership before raising an error, since the error exit also closes all files.
    asm.Emit(Php);
    asm.Call(this.Routine(M6502Routine.FileSpillCleanup));
    var scratchOk = asm.NewLabel("rt.cache.flush.scratchOk");
    asm.Branch(Bcc, scratchOk);
    asm.Emit(Plp);
    asm.Emit(Sec);
    asm.Emit(Php);
    asm.Bind(scratchOk);
    asm.Memory(Ldx, cache.File);
    asm.Immediate(Lda, 0);
    asm.Memory(Sta, files.InUse, M6502Index.X);
    asm.Memory(Sta, cache.File);
    asm.Memory(Sta, cache.Dirty);
    asm.Emit(Plp);
    var success = asm.NewLabel("rt.cache.flush.success");
    asm.Branch(Bcc, success);
    this.RaiseError(61);
    asm.Bind(success);
    asm.Emit(Rts);
  }
}
