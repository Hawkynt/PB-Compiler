using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Runtime.Portable;

/// <summary>
/// What the program was started with: <c>COMMAND$</c>, the command line after the program's name,
/// and <c>ENVIRON$(name$)</c>, one variable of the environment. Both stand on two primitives that
/// answer a NUL-terminated string or a null pointer past the last: <c>sys_arg(i)</c>, the i-th word
/// of the command line with 0 the program itself, and <c>sys_env(i)</c>, the i-th NAME=VALUE.
/// </summary>
public static partial class PortableRuntime {

  private sealed partial class Definer {

    private IrFunction? _arg, _env;

    private IrFunction ArgCall => this._arg ??= this.Declare("sys_arg", IrType.Ptr, IrType.I32);
    private IrFunction EnvCall => this._env ??= this.Declare("sys_env", IrType.Ptr, IrType.I32);

    private Action<IrWriter>? ProcessRoutine(string name) => name switch {
      // DOS hands a program its command tail as typed; here it is the words after the name, a space apart
      "rt_shell" => this.Shell,
      "rt_command" => w => {
        var text = w.Variable(IrType.Ptr, new IrNullPtr());
        var i = w.Variable(IrType.I32, w.I32(1));
        var more = w.Variable(IrType.I1, IrBuilder.ConstBool(true));
        w.While(() => more.Get(), () => {
          var word = w.B.Call(IrType.Ptr, this.ArgCall, i.Get());
          w.If(w.Cmp(IrCmpPred.Eq, word, new IrNullPtr()), () => more.Set(IrBuilder.ConstBool(false)), () => {
            w.If(w.Cmp(IrCmpPred.Sgt, i.Get(), w.I32(1)), () => {
              var space = w.Buffer(1);
              w.SetByte(space, w.Ix(0), w.I8(' '));
              this.Append(w, text, this.Make(w, space, w.Ix(1)));
            });
            this.Append(w, text, this.Make(w, word, this.CLength(w, word)));
            i.Set(w.B.Add(i.Get(), w.I32(1)));
          });
        });
        w.B.Ret(text.Get());
      },
      "rt_environ" => w => {
        var wanted = w.Function.Parameters[0];
        var (bytes, length) = this.View(w, wanted, w.Ix(1), this.Length(w, wanted));
        var i = w.Variable(IrType.I32, w.I32(0));
        var more = w.Variable(IrType.I1, IrBuilder.ConstBool(true));
        var answer = w.Variable(IrType.Ptr, new IrNullPtr());
        w.While(() => more.Get(), () => {
          var entry = w.B.Call(IrType.Ptr, this.EnvCall, i.Get());
          w.If(w.Cmp(IrCmpPred.Eq, entry, new IrNullPtr()), () => more.Set(IrBuilder.ConstBool(false)), () => {
            // NAME=VALUE whose name is the one asked for, letters of either case alike, as DOS names are
            var k = w.Variable(w.Index, w.Ix(0));
            var same = w.Variable(IrType.I1, IrBuilder.ConstBool(true));
            w.While(() => w.B.And(same.Get(), w.Cmp(IrCmpPred.Slt, k.Get(), length)), () => {
              same.Set(w.Cmp(IrCmpPred.Eq, this.UpperByte(w, w.ByteAt(entry, k.Get())), this.UpperByte(w, w.ByteAt(bytes, k.Get()))));
              k.Set(w.B.Add(k.Get(), w.Ix(1)));
            });
            w.If(w.B.And(same.Get(), w.Cmp(IrCmpPred.Eq, w.ByteAt(entry, length), w.I8('='))), () => {
              var value = w.B.Gep(entry, w.B.Add(length, w.Ix(1)));
              answer.Set(this.Make(w, value, this.CLength(w, value)));
              more.Set(IrBuilder.ConstBool(false));
            });
            i.Set(w.B.Add(i.Get(), w.I32(1)));
          });
        });
        this.Consume(w, wanted);
        w.B.Ret(answer.Get());
      },
      _ => null,
    };

    /// <summary>Execute through the native shell and wait for it; the child never returns to BASIC.</summary>
    private void Shell(IrWriter w) {
      var text = w.Function.Parameters[0];
      var fork = this.Declare("sys_fork", IrType.I32);
      var exec = this.Declare("sys_execve", IrType.I32, IrType.Ptr, IrType.Ptr);
      var wait = this.Declare("sys_wait", IrType.I32, IrType.I32);
      var (bytes, length) = this.View(w, text, w.Ix(1), this.Length(w, text));
      var command = w.B.Call(IrType.Ptr, this.Allocate, w.B.Add(length, w.Ix(1)), w.Ix(14));
      w.B.Call(IrType.Void, this.CopyBytes, command, bytes, length);
      w.SetByte(command, length, w.I8(0));
      this.Consume(w, text);
      var shell = this.CString(w, "/bin/sh");
      var option = this.CString(w, "-c");
      var argv = w.Buffer(IrType.Ptr, 4);
      w.B.Store(shell, argv);
      w.B.Store(option, w.B.Gep(argv, w.Ix(1), IrType.Ptr));
      w.B.Store(command, w.B.Gep(argv, w.Ix(2), IrType.Ptr));
      w.B.Store(new IrNullPtr(), w.B.Gep(argv, w.Ix(3), IrType.Ptr));
      var pid = w.B.Call(IrType.I32, fork);
      w.If(w.Cmp(IrCmpPred.Eq, pid, w.I32(0)), () => {
        w.B.Call(IrType.I32, exec, shell, argv);
        // execve returned: the shell could not be started. Do not execute the parent's BASIC code.
        w.B.Call(IrType.Void, this.Exit, w.I32(127));
        w.Return();
      });
      w.B.Call(IrType.Void, this.Release, command);
      w.If(w.Cmp(IrCmpPred.Slt, pid, w.I32(0)), () => {
        var error = w.B.Select(w.Cmp(IrCmpPred.Eq, pid, w.I32(-38)), w.I32(5), w.I32(7));
        w.B.Call(IrType.Void, this.ErrorFunction, error);
        w.Return();
      });
      var result = w.Variable(IrType.I32, w.I32(-4));
      w.While(() => w.Cmp(IrCmpPred.Eq, result.Get(), w.I32(-4)),
        () => result.Set(w.B.Call(IrType.I32, wait, pid)));
      w.If(w.Cmp(IrCmpPred.Slt, result.Get(), w.I32(0)),
        () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(57)));
      w.B.Ret();
    }

    private IrValue CString(IrWriter w, string value) {
      var buffer = w.Buffer(value.Length + 1);
      for (var i = 0; i < value.Length; ++i)
        w.SetByte(buffer, w.Ix(i), w.I8(value[i]));
      w.SetByte(buffer, w.Ix(value.Length), w.I8(0));
      return buffer;
    }

    private void Append(IrWriter w, IrWriter.Local text, IrValue piece) {
      var previous = text.Get();
      text.Set(this.Concatenate(w, previous, piece));
      this.Consume(w, previous, piece);
    }

    private IrValue CLength(IrWriter w, IrValue text) {
      var n = w.Variable(w.Index, w.Ix(0));
      w.While(() => w.Cmp(IrCmpPred.Ne, w.ByteAt(text, n.Get()), w.I8(0)), () => n.Set(w.B.Add(n.Get(), w.Ix(1))));
      return n.Get();
    }

    private IrValue UpperByte(IrWriter w, IrValue c)
      => w.B.Select(w.B.And(w.Cmp(IrCmpPred.Uge, c, w.I8('a')), w.Cmp(IrCmpPred.Ule, c, w.I8('z'))), w.B.Sub(c, w.I8(32)), c);
  }
}
