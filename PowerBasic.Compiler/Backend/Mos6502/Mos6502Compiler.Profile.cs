using System.Text;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Profiling;
using static PowerBasic.Compiler.Backend.Mos6502.M6502Op;
using Zp = PowerBasic.Compiler.Backend.Mos6502.Mos6502ZeroPage;

namespace PowerBasic.Compiler.Backend.Mos6502;

public static partial class Mos6502Compiler {

  private sealed partial class ModuleGenerator {
    private IrProfileSites? _profileSites;
    private string? _profileName;
    private M6502Label _profileData;
    private M6502Label? _profileReset, _profileFlush;
    private readonly Dictionary<object, int> _profileIndices = [];
    private readonly List<object> _profileKeys = [];

    public void ConfigureProfile(IrProfileSites sites, string name) {
      this._profileSites = sites;
      this._profileName = name;
      this._profileData = this._asm.NewLabel("pb.profile.data");
      this._profileReset = this._asm.NewLabel("pb.profile.reset");
      this._profileFlush = this._asm.NewLabel("pb.profile.flush");
    }

    private void CountProfile(IrBasicBlock block) => this.CountProfile(this._profileSites?.Block(block));
    private void CountProfile(IrCall call) => this.CountProfile(this._profileSites?.Call(call));
    private void CountProfile(IrBasicBlock from, IrBasicBlock to) => this.CountProfile(this._profileSites?.Edge(from, to));
    private bool HasProfileEdge(IrBasicBlock from, IrBasicBlock to) => this._profileSites?.Edge(from, to) is not null;

    // Increment the little-endian vector without changing registers or flags. If every byte
    // wraps to zero, decrement each independently to restore the saturated value.
    private void CountProfile(object? key) {
      if (key is null)
        return;
      if (!this._profileIndices.TryGetValue(key, out var index)) {
        index = this._profileKeys.Count;
        this._profileIndices.Add(key, index);
        this._profileKeys.Add(key);
      }
      var start = this._profileData.Plus(checked(IrNativeProfile.HeaderSize + 8 * index));
      var done = this._asm.NewLabel("pb.profile.counted");
      this._asm.Emit(Php);
      for (var i = 0; i < 8; ++i) {
        this._asm.Memory(Inc, start.Plus(i));
        this._asm.Branch(Bne, done);
      }
      for (var i = 0; i < 8; ++i)
        this._asm.Memory(Dec, start.Plus(i));
      this._asm.Bind(done);
      this._asm.Emit(Plp);
    }

    private void EmitProfileWriter() {
      if (this._profileName is not { } name)
        return;
      var snapshot = IrNativeProfile.CreateSnapshot(this._profileKeys);
      if (snapshot.Length > ushort.MaxValue)
        throw Decline("profile snapshot exceeds the C64 address space");
      var path = this._asm.NewLabel("pb.profile.path");
      this._asm.Bind(path);
      this._asm.Bytes(Encoding.ASCII.GetBytes(name + "\0"));
      this._asm.Bind(this._profileData);
      this._asm.Bytes(snapshot);
      this.EmitProfileReset();
      this.EmitProfileFlush(path, snapshot.Length);
    }

    private void EmitProfileReset() {
      var bytes = this._profileKeys.Count * 8;
      this._asm.Bind(this._profileReset!.Value);
      var start = this._profileData.Plus(IrNativeProfile.HeaderSize);
      this._asm.Immediate(Lda, 0);
      // Reset a page at a time; the final page may be shorter.
      for (var offset = 0; offset < bytes; offset += 256) {
        var loop = this._asm.NewLabel("pb.profile.clear");
        var length = Math.Min(256, bytes - offset);
        this._asm.Immediate(Ldx, 0);
        this._asm.Bind(loop);
        this._asm.Memory(Sta, start.Plus(offset), M6502Index.X);
        this._asm.Emit(Inx);
        if (length != 256)
          this._asm.Immediate(Cpx, length);
        this._asm.Branch(Bne, loop);
      }
      this._asm.Emit(Rts);
    }

    private void EmitProfileFlush(M6502Label path, int bytes) {
      var done = this._asm.NewLabel("pb.profile.closed");
      this._asm.Bind(this._profileFlush!.Value);
      this._asm.ImmediateLow(Lda, path);
      this._asm.Memory(Sta, Zp.Arg);
      this._asm.ImmediateHigh(Lda, path);
      this._asm.Memory(Sta, Zp.Arg.Plus(1));
      this._asm.Immediate(Lda, 1); // replace sequential file
      this._asm.Memory(Sta, Zp.Arg.Plus(2));
      this._asm.Call(this._runtime.Routine(M6502Routine.FileOpen));
      this._asm.Memory(Lda, Zp.Ret);
      this._asm.Immediate(Cmp, 0xFF);
      this._asm.Branch(Beq, done);
      this._asm.Memory(Sta, Zp.Arg.Plus(6));
      this._asm.ImmediateLow(Lda, this._profileData);
      this._asm.Memory(Sta, Zp.Arg);
      this._asm.ImmediateHigh(Lda, this._profileData);
      this._asm.Memory(Sta, Zp.Arg.Plus(1));
      this._asm.Immediate(Lda, bytes & 0xFF);
      this._asm.Memory(Sta, Zp.Arg.Plus(2));
      this._asm.Immediate(Lda, bytes >> 8);
      this._asm.Memory(Sta, Zp.Arg.Plus(3));
      this._asm.Call(this._runtime.Routine(M6502Routine.FileWrite));
      this._asm.Bind(done);
      this._asm.Call(this._runtime.Routine(M6502Routine.FileCloseAll));
      this._asm.Emit(Rts);
    }
  }
}
