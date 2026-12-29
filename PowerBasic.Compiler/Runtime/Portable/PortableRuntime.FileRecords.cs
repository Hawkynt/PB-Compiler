using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Runtime.Portable;

/// <summary>
/// What a file's mode decides, as <c>DosRuntime.FileRecords.cs</c> has it from PBC 3.50 (#1005): the
/// statements it takes, where SEEK, GET and PUT count from, what LOC, SEEK and EOF answer, and the step from
/// one RANDOM record to the next.
/// </summary>
public static partial class PortableRuntime {

  /// <summary>The mode number OPEN stores.</summary>
  private enum FileMode { Input, Output, Append, Random, Binary }

  private sealed partial class Definer {

    private IrGlobalVariable? _cameShort;

    /// <summary>Per file: 1 after a GET that found less than it wanted.</summary>
    private IrGlobalVariable CameShort => this._cameShort ??= this.Shared(new IrGlobalVariable("rt.fileCameShort", this.Index) { Count = FileSlots });

    /// <summary>Whether files follow PBC 3.50's rules rather than a Microsoft dialect's.</summary>
    private bool PowerBasicFiles => module.EffectiveDialect.Family() == DialectFamily.Borland;

    private IrValue InMode(IrWriter w, IrValue slot, FileMode mode)
      => w.Cmp(IrCmpPred.Eq, w.B.Load(w.Index, this.Cell(w, this.Modes, slot)), w.Ix((int)mode));

    /// <summary>Error 54 unless the open file <paramref name="slot"/> is in one of <paramref name="modes"/>.</summary>
    private void RequireMode(IrWriter w, IrValue slot, params FileMode[] modes) {
      if (!this.PowerBasicFiles)
        return;
      var allowed = modes.Select(mode => this.InMode(w, slot, mode)).Aggregate((a, b) => w.B.Or(a, b));
      w.If(w.B.Xor(allowed, IrBuilder.ConstBool(true)), () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(54)));
    }

    /// <summary>The byte file <paramref name="fd"/> is at; the look-ahead byte has been read from it but not yet by the program.</summary>
    private IrValue ByteAt(IrWriter w, IrValue slot, IrValue fd) {
      var here = this.System(w, this.SeekCall, fd, w.Ix(0), w.Ix(1));
      var pending = w.Cmp(IrCmpPred.Ne, w.B.Load(w.Index, this.Cell(w, this.LookAhead, slot)), w.Ix(0));
      return w.B.Sub(here, w.B.Select(pending, w.Ix(1), w.Ix(0)));
    }

    /// <summary>
    /// Moves file <paramref name="slot"/> to <paramref name="position"/>, a LONG: a RANDOM file to that
    /// record from 1, any other to that byte from <paramref name="bytesFrom"/>. PowerBASIC refuses one in
    /// front of the file with error 63; a Microsoft dialect goes to the front.
    /// </summary>
    private void Position(IrWriter w, IrValue slot, IrValue fd, IrValue position, int bytesFrom) {
      var random = this.InMode(w, slot, FileMode.Random);
      var wide = position.Type;
      var first = w.B.Select(random, new IrConstantInt(wide, 1), new IrConstantInt(wide, bytesFrom));
      var inFront = w.Cmp(IrCmpPred.Slt, position, first);
      if (this.PowerBasicFiles)
        w.If(inFront, () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(63)));
      var index = w.ToIndex(w.B.Select(inFront, new IrConstantInt(wide, 0), w.B.Sub(position, first)));
      var size = w.B.Select(random, w.B.Load(w.Index, this.Cell(w, this.RecordLengths, slot)), w.Ix(1));
      this.System(w, this.SeekCall, fd, w.B.Mul(index, size), w.Ix(0));
      w.B.Store(w.Ix(0), this.Cell(w, this.LookAhead, slot));
      w.B.Store(w.Ix(0), this.Cell(w, this.CameShort, slot));
    }

    /// <summary>
    /// SEEK(n), where the next GET or PUT goes, and LOC(n), the <paramref name="last"/> record: of a RANDOM
    /// file, which always stands at the front of one, or the 128-byte block of a sequential file.
    /// </summary>
    private void FileLocation(IrWriter w, bool last) {
      var slot = w.ToIndex(w.Function.Parameters[0]);
      var here = this.ByteAt(w, slot, w.B.Call(w.Index, this.FileDescriptor, slot));
      if (this.PowerBasicFiles) {
        void Records(FileMode mode, IrValue size, int from) => w.If(this.InMode(w, slot, mode),
          () => w.Return(w.FromIndex(w.B.Add(w.B.Binary(IrBinaryOp.SDiv, here, size), w.Ix(from)), w.Function.ReturnType)));
        Records(FileMode.Random, w.B.Load(w.Index, this.Cell(w, this.RecordLengths, slot)), last ? 0 : 1);
        if (last)
          foreach (var mode in (ReadOnlySpan<FileMode>)[FileMode.Input, FileMode.Output, FileMode.Append])
            Records(mode, w.Ix(128), 0);
      }
      w.B.Ret(w.FromIndex(here, w.Function.ReturnType));
    }

    /// <summary>EOF(n): a RANDOM or BINARY file is at its end once a GET came up short; a text file before its last byte or a byte 26.</summary>
    private void EndOfFile(IrWriter w) {
      var slot = w.ToIndex(w.Function.Parameters[0]);
      var fd = w.B.Call(w.Index, this.FileDescriptor, slot);
      IrValue True() => IrBuilder.ConstInt(w.Function.ReturnType, -1);
      IrValue False() => IrBuilder.ConstInt(w.Function.ReturnType, 0);
      this.RequireMode(w, slot, FileMode.Input, FileMode.Random, FileMode.Binary);
      if (this.PowerBasicFiles)
        w.If(w.B.Or(this.InMode(w, slot, FileMode.Random), this.InMode(w, slot, FileMode.Binary)),
          () => w.Return(w.B.Select(w.Cmp(IrCmpPred.Ne, w.B.Load(w.Index, this.Cell(w, this.CameShort, slot)), w.Ix(0)), True(), False())));
      var next = w.B.Call(w.Index, this.ReadByte, slot, fd);
      w.If(w.Cmp(IrCmpPred.Slt, next, w.Ix(0)), () => w.Return(True()));
      this.Unread(w, slot, next);
      // byte 26 ends a file open FOR INPUT, and only such a one is text
      w.If(w.B.And(w.Cmp(IrCmpPred.Eq, next, w.Ix(EndOfText)), this.InMode(w, slot, FileMode.Input)), () => w.Return(True()));
      w.B.Ret(False());
    }

    /// <summary>GET$ #n, count: up to that many bytes, fewer at the end of the file.</summary>
    private void GetBytes(IrWriter w) {
      var slot = w.ToIndex(w.Function.Parameters[0]);
      var wanted = w.ToIndex(w.Function.Parameters[1]);
      if (this.PowerBasicFiles)
        w.If(w.Cmp(IrCmpPred.Slt, wanted, w.Ix(0)), () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(15)));
      var count = this.NonNegative(w, wanted);
      var fd = w.B.Call(w.Index, this.FileDescriptor, slot);
      this.RequireMode(w, slot, FileMode.Binary);
      var handle = w.B.Call(IrType.Ptr, this.NewString, count);
      var got = this.ReadBytes(w, slot, fd, Bytes(w, handle), count);
      this.NoteShort(w, slot, got, count);
      w.B.Store(got, handle);
      w.B.Ret(handle);
    }

    /// <summary>PUT$ #n, text$: its bytes, no more.</summary>
    private void PutBytes(IrWriter w) {
      var (slot, handle) = (w.ToIndex(w.Function.Parameters[0]), w.Function.Parameters[1]);
      var fd = w.B.Call(w.Index, this.FileDescriptor, slot);
      this.RequireMode(w, slot, FileMode.Binary);
      var (bytes, length) = this.View(w, handle, w.Ix(1), this.Length(w, handle));
      w.If(w.Cmp(IrCmpPred.Sgt, length, w.Ix(0)), () => this.System(w, this.WriteCall, fd, bytes, length));
      this.NoteShort(w, slot, length, length);
      this.Consume(w, handle);
      w.B.Ret();
    }

    /// <summary>
    /// INPUT$(n, #f): all n characters or none - error 62 where the file, or byte 26 in a text file, ends
    /// before them, 5 for a negative n, 15 when no string can be that long - and the file where it was.
    /// </summary>
    private void InputCharacters(IrWriter w) {
      var slot = w.ToIndex(w.Function.Parameters[0]);
      var wanted = w.ToIndex(w.Function.Parameters[1]);
      var fd = w.B.Call(w.Index, this.FileDescriptor, slot);
      if (this.PowerBasicFiles) {
        w.If(w.Cmp(IrCmpPred.Slt, wanted, w.Ix(0)), () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(5)));
        this.RequireMode(w, slot, FileMode.Input, FileMode.Random);
        w.If(w.Cmp(IrCmpPred.Sgt, wanted, w.Ix(module.StringLengthLimit)), () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(15)));
      }
      var count = this.NonNegative(w, wanted);
      var start = this.PowerBasicFiles ? this.ByteAt(w, slot, fd) : null;
      var handle = w.B.Call(IrType.Ptr, this.NewString, count);
      var got = this.ReadBytes(w, slot, fd, Bytes(w, handle), count, text: this.PowerBasicFiles);
      if (start is not null)
        w.If(w.Cmp(IrCmpPred.Slt, got, count), () => {
          this.System(w, this.SeekCall, fd, start, w.Ix(0));
          w.B.Store(w.Ix(0), this.Cell(w, this.LookAhead, slot));
          this.Consume(w, handle);
          w.B.Call(IrType.Void, this.ErrorFunction, w.I32(62));
        });
      w.B.Store(got, handle);
      w.B.Ret(handle);
    }

    /// <summary>Reads at most <paramref name="count"/> bytes, up to a byte 26 in a <paramref name="text"/> file, and answers how many came.</summary>
    private IrValue ReadBytes(IrWriter w, IrValue slot, IrValue fd, IrValue bytes, IrValue count, bool text = false) {
      var got = w.Variable(w.Index, w.Ix(0));
      var reading = w.Variable(IrType.I1, IrBuilder.ConstBool(true));
      w.While(() => w.B.And(reading.Get(), w.Cmp(IrCmpPred.Slt, got.Get(), count)), () => {
        var next = w.B.Call(w.Index, this.ReadByte, slot, fd);
        var ends = w.Cmp(IrCmpPred.Slt, next, w.Ix(0));
        if (text)
          ends = w.B.Or(ends, w.B.And(w.Cmp(IrCmpPred.Eq, next, w.Ix(EndOfText)), this.InMode(w, slot, FileMode.Input)));
        w.If(ends, () => reading.Set(IrBuilder.ConstBool(false)), () => {
          w.SetByte(bytes, got.Get(), w.B.Trunc(next, IrType.I8));
          got.Set(w.B.Add(got.Get(), w.Ix(1)));
        });
      });
      return got.Get();
    }

    private void NoteShort(IrWriter w, IrValue slot, IrValue got, IrValue wanted)
      => w.B.Store(w.B.Select(w.Cmp(IrCmpPred.Slt, got, wanted), w.Ix(1), w.Ix(0)), this.Cell(w, this.CameShort, slot));

    /// <summary>
    /// PUT/GET #n, position, variable: one fixed-size value there, or where the file is when the statement
    /// names no position, which the lowest LONG stands for.
    /// </summary>
    private void RecordTransfer(IrWriter w, bool write) {
      var (slot, position, value, size) = (w.ToIndex(w.Function.Parameters[0]), w.Function.Parameters[1],
        w.Function.Parameters[2], this.NonNegative(w, w.ToIndex(w.Function.Parameters[3])));
      var fd = w.B.Call(w.Index, this.FileDescriptor, slot);
      this.RequireMode(w, slot, FileMode.Random, FileMode.Binary);
      w.If(w.Cmp(IrCmpPred.Ne, position, new IrConstantInt(position.Type, int.MinValue)),
        () => this.Position(w, slot, fd, position, this.PowerBasicFiles ? 0 : 1));
      this.CheckRecord(w, slot, size);
      if (write)
        this.WriteRecord(w, slot, fd, value, size);
      else
        this.ReadRecord(w, slot, fd, value, size);
      w.B.Ret();
    }

    /// <summary>Error 54 for a file GET and PUT do not go with, 59 for a record longer than the RANDOM file's.</summary>
    private void CheckRecord(IrWriter w, IrValue slot, IrValue length) {
      if (!this.PowerBasicFiles)
        return;
      this.RequireMode(w, slot, FileMode.Random, FileMode.Binary);
      w.If(w.B.And(this.InMode(w, slot, FileMode.Random), w.Cmp(IrCmpPred.Sgt, length, w.B.Load(w.Index, this.Cell(w, this.RecordLengths, slot)))),
        () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(59)));
    }

    private void WriteRecord(IrWriter w, IrValue slot, IrValue fd, IrValue bytes, IrValue length) {
      w.If(w.Cmp(IrCmpPred.Sgt, length, w.Ix(0)), () => this.System(w, this.WriteCall, fd, bytes, length));
      this.NoteShort(w, slot, length, length);
      this.NextRecord(w, slot, fd, length);
    }

    /// <summary>Reads <paramref name="length"/> bytes into <paramref name="bytes"/>, zeros past the end of the file.</summary>
    private void ReadRecord(IrWriter w, IrValue slot, IrValue fd, IrValue bytes, IrValue length) {
      var got = this.ReadBytes(w, slot, fd, bytes, length);
      this.NoteShort(w, slot, got, length);
      var i = w.Variable(w.Index, got);
      w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), length), () => {
        w.SetByte(bytes, i.Get(), w.I8(0));
        i.Set(w.B.Add(i.Get(), w.Ix(1)));
      });
      this.NextRecord(w, slot, fd, got);
    }

    /// <summary><paramref name="moved"/> bytes of the record have gone by: over the rest of it, in a RANDOM file.</summary>
    private void NextRecord(IrWriter w, IrValue slot, IrValue fd, IrValue moved) {
      if (!this.PowerBasicFiles)
        return;
      w.If(this.InMode(w, slot, FileMode.Random), () => {
        var rest = w.B.Sub(w.B.Load(w.Index, this.Cell(w, this.RecordLengths, slot)), moved);
        w.If(w.Cmp(IrCmpPred.Ne, rest, w.Ix(0)), () => this.System(w, this.SeekCall, fd, rest, w.Ix(1)));
      });
    }

    /// <summary>CLOSE: the FIELD windows on file <paramref name="slot"/> go, and the table ends at the last one left.</summary>
    private void ForgetFields(IrWriter w, IrValue slot) {
      var left = w.Variable(w.Index, w.Ix(0));
      var i = w.Variable(w.Index, w.Ix(0));
      w.While(() => w.Cmp(IrCmpPred.Slt, i.Get(), w.B.Load(w.Index, this.FieldCount)), () => {
        var file = this.Cell(w, this.FieldFiles, i.Get());
        w.If(w.Cmp(IrCmpPred.Eq, w.B.Load(w.Index, file), slot), () => w.B.Store(w.Ix(0), file));
        i.Set(w.B.Add(i.Get(), w.Ix(1)));
        w.If(w.Cmp(IrCmpPred.Ne, w.B.Load(w.Index, file), w.Ix(0)), () => left.Set(i.Get()));
      });
      w.B.Store(left.Get(), this.FieldCount);
    }
  }
}
