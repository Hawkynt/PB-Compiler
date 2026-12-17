using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend.X86Native;

public static partial class X86NativeCompiler {
  private sealed partial class ModuleGenerator {
    private sealed partial class FunctionGenerator {

      private void LowerGather(IReadOnlyList<IrValue> arguments) {
        if (arguments.Count != 4)
          throw Decline("invalid gather kernel arguments");
        var scalarSetup = this.Local("gather.scalar.setup");
        var setup = this.Local("gather.setup");
        var vector = this.Local("gather.vector");
        var tail = this.Local("gather.tail");
        var scalar = this.Local("gather.scalar");
        var done = this.Local("gather.done");
        var asm = this._asm;
        // CPUID clobbers EBX; preserve the full register even on the scalar path.
        asm.Push(X86Reg.Bx);
        this.RequireAvx2(scalarSetup);
        asm.MovImmediate(X86Width.Dword, X86Reg.Ax, 1);
        asm.Jump(setup);
        asm.Bind(scalarSetup);
        asm.Alu(X86Alu.Xor, X86Width.Dword, X86Reg.Ax, X86Reg.Ax);
        asm.Bind(setup);
        this.Load(X86Reg.Di, this.Of(arguments[0]), this.Word);
        this.Load(X86Reg.Bx, this.Of(arguments[1]), this.Word);
        this.Load(X86Reg.Si, this.Of(arguments[2]), this.Word);
        this.LoadExtended(X86Reg.Cx, this.Of(arguments[3]), 2, false, X86Width.Dword);
        asm.Test(X86Width.Dword, X86Reg.Ax, X86Reg.Ax);
        asm.Jump(X86Cond.Equal, tail);
        asm.AluImmediate(X86Alu.Cmp, X86Width.Dword, X86Reg.Cx, 8);
        asm.Jump(X86Cond.Below, tail);
        asm.Bind(vector);
        asm.GatherByteIndexDwords();
        asm.AluImmediate(X86Alu.Add, this.Word, X86Reg.Si, 8);
        asm.AluImmediate(X86Alu.Add, this.Word, X86Reg.Di, 32);
        asm.AluImmediate(X86Alu.Sub, X86Width.Dword, X86Reg.Cx, 8);
        asm.AluImmediate(X86Alu.Cmp, X86Width.Dword, X86Reg.Cx, 8);
        asm.Jump(X86Cond.AboveOrEqual, vector);
        asm.VzeroUpper();
        asm.Bind(tail);
        asm.Test(X86Width.Dword, X86Reg.Cx, X86Reg.Cx);
        asm.Jump(X86Cond.Equal, done);
        asm.Bind(scalar);
        asm.Extend(false, X86Width.Dword, X86Reg.Ax, X86Width.Byte, X86Mem.At(X86Reg.Si));
        asm.Shift(X86Shift.Shl, this.Word, X86Reg.Ax, 2);
        asm.Alu(X86Alu.Add, this.Word, X86Reg.Ax, X86Reg.Bx);
        asm.Mov(X86Width.Dword, X86Reg.Ax, X86Mem.At(X86Reg.Ax));
        asm.Mov(X86Width.Dword, X86Mem.At(X86Reg.Di), X86Reg.Ax);
        asm.AluImmediate(X86Alu.Add, this.Word, X86Reg.Si, 1);
        asm.AluImmediate(X86Alu.Add, this.Word, X86Reg.Di, 4);
        asm.AluImmediate(X86Alu.Sub, X86Width.Dword, X86Reg.Cx, 1);
        asm.Jump(X86Cond.NotEqual, scalar);
        asm.Bind(done);
        asm.Pop(X86Reg.Bx);
      }

      /// <summary>Branches to the scalar implementation unless both CPU and OS can execute AVX2.</summary>
      private void RequireAvx2(X86Label fallback) {
        var asm = this._asm;
        const X86Width width = X86Width.Dword;
        // CPUID is guaranteed on x64. Check the maximum basic leaf before querying leaf 7.
        asm.MovImmediate(width, X86Reg.Ax, 0);
        asm.Cpuid();
        asm.AluImmediate(X86Alu.Cmp, width, X86Reg.Ax, 7);
        asm.Jump(X86Cond.Below, fallback);
        asm.MovImmediate(width, X86Reg.Ax, 1);
        asm.Cpuid();
        const int avxAndOsxsave = (1 << 28) | (1 << 27);
        asm.AluImmediate(X86Alu.And, width, X86Reg.Cx, avxAndOsxsave);
        asm.AluImmediate(X86Alu.Cmp, width, X86Reg.Cx, avxAndOsxsave);
        asm.Jump(X86Cond.NotEqual, fallback);
        // XGETBV is legal only after OSXSAVE has been checked.
        asm.MovImmediate(width, X86Reg.Cx, 0);
        asm.Xgetbv();
        asm.AluImmediate(X86Alu.And, width, X86Reg.Ax, 6);
        asm.AluImmediate(X86Alu.Cmp, width, X86Reg.Ax, 6);
        asm.Jump(X86Cond.NotEqual, fallback);
        asm.MovImmediate(width, X86Reg.Ax, 7);
        asm.MovImmediate(width, X86Reg.Cx, 0);
        asm.Cpuid();
        asm.AluImmediate(X86Alu.And, width, X86Reg.Bx, 1 << 5);
        asm.Jump(X86Cond.Equal, fallback);
      }
    }
  }
}
