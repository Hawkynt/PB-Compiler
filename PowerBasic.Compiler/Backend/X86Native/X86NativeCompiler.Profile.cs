using System.Text;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Backend.X86Native;

public static partial class X86NativeCompiler {

  private sealed partial class ModuleGenerator {
    private IrProfileSites? _profileSites;
    private string? _profilePath;
    private X86Label _profileData, _profileFlush;
    private readonly Dictionary<object, int> _profileIndices = [];
    private readonly List<object> _profileKeys = [];

    public void ConfigureProfile(IrProfileSites sites, string path) {
      this._profileSites = sites;
      this._profilePath = path;
      this._profileData = this._asm.NewLabel("pb.profile.data");
      this._profileFlush = this._asm.NewLabel("pb.profile.flush");
    }

    private void CountProfile(IrBasicBlock block) => this.CountProfile(this._profileSites?.Block(block));
    private void CountProfile(IrCall call) => this.CountProfile(this._profileSites?.Call(call));
    private void CountProfile(IrBasicBlock from, IrBasicBlock to) => this.CountProfile(this._profileSites?.Edge(from, to));
    private bool HasProfileEdge(IrBasicBlock from, IrBasicBlock to) => this._profileSites?.Edge(from, to) is not null;

    // Only flags are clobbered, after the branch has chosen its edge and before any instruction of the site.
    private void CountProfile(object? key) {
      if (key is null)
        return;
      if (!this._profileIndices.TryGetValue(key, out var index)) {
        index = this._profileKeys.Count;
        this._profileIndices.Add(key, index);
        this._profileKeys.Add(key);
      }
      var place = X86Mem.At(this._profileData, checked(IrNativeProfile.HeaderSize + 8 * index));
      var done = this._asm.NewLabel("pb.profile.saturated");
      if (this.Word == X86Width.Qword) {
        this._asm.AluImmediate(X86Alu.Cmp, X86Width.Qword, place, -1);
        this._asm.Jump(X86Cond.Equal, done);
        this._asm.AluImmediate(X86Alu.Add, X86Width.Qword, place, 1);
      } else {
        var increment = this._asm.NewLabel("pb.profile.increment");
        this._asm.AluImmediate(X86Alu.Cmp, X86Width.Dword, place.Plus(4), -1);
        this._asm.Jump(X86Cond.NotEqual, increment);
        this._asm.AluImmediate(X86Alu.Cmp, X86Width.Dword, place, -1);
        this._asm.Jump(X86Cond.Equal, done);
        this._asm.Bind(increment);
        this._asm.AluImmediate(X86Alu.Add, X86Width.Dword, place, 1);
        this._asm.AluImmediate(X86Alu.Adc, X86Width.Dword, place.Plus(4), 0);
      }
      this._asm.Bind(done);
    }

    private void FlushProfile() {
      if (this._profileSites is not null)
        this._asm.Call(this._profileFlush);
    }

    // Called only on process exit. Linux preserves the syscall argument registers on both ABIs.
    private void EmitProfileWriter() {
      if (this._profilePath is not { } path)
        return;
      var snapshot = IrNativeProfile.CreateSnapshot(this._profileKeys);
      this._asm.DataBytes(this._profileData, snapshot, 8);
      var name = this._asm.NewLabel("pb.profile.path");
      this._asm.DataBytes(name, Encoding.UTF8.GetBytes(path + "\0"));
      var is64 = this.Word == X86Width.Qword;
      var first = is64 ? X86Reg.Di : X86Reg.Bx;
      var second = is64 ? X86Reg.Si : X86Reg.Cx;
      var third = X86Reg.Dx;
      var done = this._asm.NewLabel("pb.profile.done");
      var write = this._asm.NewLabel("pb.profile.write");
      var close = this._asm.NewLabel("pb.profile.close");

      this._asm.Bind(this._profileFlush);
      this._asm.Lea(this.Word, first, X86Mem.At(name));
      this._asm.MovImmediate(X86Width.Dword, second, 0x241); // O_WRONLY | O_CREAT | O_TRUNC
      this._asm.MovImmediate(X86Width.Dword, third, 0x180); // 0600
      this._asm.MovImmediate(X86Width.Dword, X86Reg.Ax, is64 ? 2 : 5);
      this._asm.SystemCall();
      this._asm.Test(X86Width.Dword, X86Reg.Ax, X86Reg.Ax);
      this._asm.Jump(X86Cond.Less, done);
      this._asm.Mov(X86Width.Dword, first, X86Reg.Ax);
      this._asm.Lea(this.Word, second, X86Mem.At(this._profileData));
      this._asm.MovImmediate(X86Width.Dword, third, snapshot.Length);
      this._asm.Bind(write);
      this._asm.MovImmediate(X86Width.Dword, X86Reg.Ax, is64 ? 1 : 4);
      this._asm.SystemCall();
      this._asm.AluImmediate(X86Alu.Cmp, X86Width.Dword, X86Reg.Ax, -4); // EINTR
      this._asm.Jump(X86Cond.Equal, write);
      this._asm.Test(X86Width.Dword, X86Reg.Ax, X86Reg.Ax);
      this._asm.Jump(X86Cond.LessOrEqual, close);
      this._asm.Alu(X86Alu.Add, this.Word, second, X86Reg.Ax);
      this._asm.Alu(X86Alu.Sub, X86Width.Dword, third, X86Reg.Ax);
      this._asm.Jump(X86Cond.NotEqual, write);
      this._asm.Bind(close);
      this._asm.MovImmediate(X86Width.Dword, X86Reg.Ax, is64 ? 3 : 6);
      this._asm.SystemCall();
      this._asm.Bind(done);
      this._asm.Ret();
    }
  }
}
