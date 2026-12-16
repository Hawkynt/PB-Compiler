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
      "rt_chain_open_write" => this.ChainOpenWrite,
      "rt_chain_open_read" => this.ChainOpenRead,
      "rt_chain_write" => w => this.ChainScalar(w, writing: true),
      "rt_chain_read" => w => this.ChainScalar(w, writing: false),
      "rt_chain_write_str" => this.ChainWriteString,
      "rt_chain_read_str" => this.ChainReadString,
      "rt_chain_close" => this.ChainClose,
      "rt_chain_exec" => this.ChainExec,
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
      // There is no process shell on the C64; do not carry the hosted process machinery.
      if (this.Index.Bits == 16) {
        this.Consume(w, text);
        w.B.Call(IrType.Void, this.ErrorFunction, w.I32(5));
        w.B.Ret();
        return;
      }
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

    private IrGlobalVariable ChainDescriptor => this.Shared(new IrGlobalVariable("rt.chainDescriptor", IrType.I32) { IsZeroInitialized = true });
    private IrGlobalVariable ChainPending => this.Shared(new IrGlobalVariable("rt.chainPending", IrType.I1) { IsZeroInitialized = true });
    private IrValue ChainPath(IrWriter w) => this.CString(w, "PBCHAIN.$$$");

    private void ChainOpenWrite(IrWriter w) {
      var path = this.ChainPath(w);
      var fd = w.B.Call(IrType.I32, this.OpenCall, path, w.I32(1));
      w.If(w.Cmp(IrCmpPred.Slt, fd, w.I32(0)), () => {
        this.RaiseFileError(w, w.ToIndex(fd), path, missing: 53);
        w.Return();
      });
      w.B.Store(fd, this.ChainDescriptor);
      w.B.Store(IrBuilder.ConstBool(true), this.ChainPending);
      w.B.Ret();
    }

    private void ChainOpenRead(IrWriter w) {
      var path = this.ChainPath(w);
      var fd = w.B.Call(IrType.I32, this.OpenCall, path, w.I32(0));
      w.If(w.Cmp(IrCmpPred.Eq, fd, w.I32(this.Index.Bits == 16 ? -1 : -2)),
        () => w.Return(IrBuilder.ConstInt(IrType.I16, 0)));
      w.If(w.Cmp(IrCmpPred.Slt, fd, w.I32(0)), () => {
        this.RaiseFileError(w, w.ToIndex(fd), path, missing: 53);
        w.Return(IrBuilder.ConstInt(IrType.I16, 0));
      });
      w.B.Store(fd, this.ChainDescriptor);
      w.B.Ret(IrBuilder.ConstInt(IrType.I16, 1));
    }

    private void ChainScalar(IrWriter w, bool writing) {
      this.TransferChain(w, w.Function.Parameters[0], w.Function.Parameters[1], writing);
      w.B.Ret();
    }

    /// <summary>Transfer every byte, including when a system call completes only part of the request.</summary>
    private void TransferChain(IrWriter w, IrValue bytes, IrValue length, bool writing) {
      var transfer = this.Internal(writing ? "rt.chainWrite" : "rt.chainRead", IrType.Void, [IrType.Ptr, IrType.I32], body => {
        var offset = body.Variable(IrType.I32, body.I32(0));
        var fd = body.B.Load(IrType.I32, this.ChainDescriptor);
        var count = body.Function.Parameters[1];
        body.While(() => body.Cmp(IrCmpPred.Slt, offset.Get(), count), () => {
          var got = body.B.Call(IrType.I32, writing ? this.Write : this.ReadCall, fd,
            body.B.Gep(body.Function.Parameters[0], offset.Get()), body.B.Sub(count, offset.Get()));
          // EINTR is retried; premature EOF or another failure invalidates the handoff.
          body.If(body.Cmp(IrCmpPred.Ne, got, body.I32(-4)), () => {
            body.If(body.Cmp(IrCmpPred.Sle, got, body.I32(0)), () => {
              body.B.Call(IrType.I32, this.CloseCall, fd);
              body.B.Call(IrType.I32, this.UnlinkCall, this.ChainPath(body));
              body.B.Store(IrBuilder.ConstBool(false), this.ChainPending);
              body.B.Call(IrType.Void, this.ErrorFunction, body.I32(57));
              body.Return();
            });
            offset.Set(body.B.Add(offset.Get(), got));
          });
        });
        body.B.Ret();
      });
      w.B.Call(IrType.Void, transfer, bytes, length.Type.Bits == 32 ? length : w.B.ZExt(length, IrType.I32));
    }

    private void ChainWriteString(IrWriter w) {
      var handle = w.Function.Parameters[0];
      var length = this.Length(w, handle);
      if (this.Index.Bits > 16)
        w.If(w.Cmp(IrCmpPred.Sgt, length, w.Ix(65535)), () => {
          w.B.Call(IrType.I32, this.CloseCall, w.B.Load(IrType.I32, this.ChainDescriptor));
          w.B.Call(IrType.I32, this.UnlinkCall, this.ChainPath(w));
          w.B.Store(IrBuilder.ConstBool(false), this.ChainPending);
          w.B.Call(IrType.Void, this.ErrorFunction, w.I32(14));
          w.Return();
        });
      var prefix = w.Buffer(2);
      w.B.Store(w.FromIndex(length, IrType.I16), prefix);
      this.TransferChain(w, prefix, w.I32(2), writing: true);
      w.If(w.Cmp(IrCmpPred.Ne, length, w.Ix(0)),
        () => this.TransferChain(w, Bytes(w, handle), length, writing: true));
      w.B.Ret();
    }

    private void ChainReadString(IrWriter w) {
      var prefix = w.Buffer(2);
      this.TransferChain(w, prefix, w.I32(2), writing: false);
      var length = w.B.ZExt(w.B.Load(IrType.I16, prefix), IrType.I32);
      if (this.Index.Bits == 16)
        w.If(w.Cmp(IrCmpPred.Ugt, length, w.I32((1 << 14) - BlockHeader - 4)), () => {
          w.B.Call(IrType.I32, this.CloseCall, w.B.Load(IrType.I32, this.ChainDescriptor));
          w.B.Call(IrType.I32, this.UnlinkCall, this.ChainPath(w));
          w.B.Call(IrType.Void, this.ErrorFunction, w.I32(14));
          w.Return(new IrNullPtr());
        });
      var handle = w.B.Call(IrType.Ptr, this.NewString, w.ToIndex(length));
      this.TransferChain(w, Bytes(w, handle), length, writing: false);
      w.B.Ret(handle);
    }

    private void ChainClose(IrWriter w) {
      var result = w.B.Call(IrType.I32, this.CloseCall, w.B.Load(IrType.I32, this.ChainDescriptor));
      var remove = w.B.Or(w.Cmp(IrCmpPred.Ne, w.Function.Parameters[0], IrBuilder.ConstInt(IrType.I16, 0)),
        w.Cmp(IrCmpPred.Slt, result, w.I32(0)));
      w.If(remove, () => {
        w.B.Call(IrType.I32, this.UnlinkCall, this.ChainPath(w));
        w.B.Store(IrBuilder.ConstBool(false), this.ChainPending);
      });
      w.If(w.Cmp(IrCmpPred.Slt, result, w.I32(0)),
        () => w.B.Call(IrType.Void, this.ErrorFunction, w.I32(57)));
      w.B.Ret();
    }

    private void ChainExec(IrWriter w) {
      var target = w.Function.Parameters[0];
      var path = w.B.Call(IrType.Ptr, this.PathOf, target, w.Buffer(PathBytes));
      this.Consume(w, target);
      IrValue result;
      if (this.Index.Bits == 16)
        result = w.B.Call(IrType.I32, this.Declare("sys_chain_prg", IrType.I32, IrType.Ptr), path);
      else {
        var argv = w.Buffer(IrType.Ptr, 2);
        w.B.Store(path, argv);
        w.B.Store(new IrNullPtr(), w.B.Gep(argv, w.Ix(1), IrType.Ptr));
        var exec = this.Declare("sys_execve", IrType.I32, IrType.Ptr, IrType.Ptr);
        result = w.B.Call(IrType.I32, exec, path, argv);
      }
      // A successful transfer does not return. Do not leave a failed CHAIN's values for a later RUN.
      w.If(w.B.Load(IrType.I1, this.ChainPending), () => {
        w.B.Call(IrType.I32, this.UnlinkCall, this.ChainPath(w));
        w.B.Store(IrBuilder.ConstBool(false), this.ChainPending);
      });
      if (this.Index.Bits == 16) {
        var code = w.B.Select(w.Cmp(IrCmpPred.Eq, result, w.I32(-8)), w.I32(5),
          w.B.Select(w.Cmp(IrCmpPred.Eq, result, w.I32(-27)), w.I32(7),
            w.B.Select(w.Cmp(IrCmpPred.Eq, result, w.I32(-2)), w.I32(53), w.I32(57))));
        w.B.Call(IrType.Void, this.ErrorFunction, code);
      } else
        this.RaiseFileError(w, result, path, missing: 53);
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
