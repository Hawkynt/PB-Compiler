using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Runtime;

namespace PowerBasic.Compiler.Backend.X86Native;

public static partial class X86NativeCompiler {

  /// <summary>How a call of one of the bit-intrinsic helpers is compiled.</summary>
  internal enum BitInstructionUse : byte {
    /// <summary>A call of the portable IR helper.</summary>
    Portable,
    /// <summary>The instruction itself, in line.</summary>
    Native,
    /// <summary>The target lacks the instruction and <c>$ISA ... ERROR</c> forbids the fallback: the build declines.</summary>
    Forbidden,
  }

  /// <summary>
  /// Which of POPCNT, LZCNT, TZCNT, BSWAP, PDEP and PEXT the bit intrinsics may use, resolved the way the
  /// inline assembler resolves them (<see cref="RuntimeIsaPolicy"/>): native when <c>$CPU</c> grants the
  /// feature (or <c>$ISA ... NATIVE</c> insists), the portable helper otherwise or under
  /// <c>$ISA ... EMULATE</c>. LZCNT and TZCNT count as BMI1: on a CPU without them their encodings decode
  /// as BSR and BSF, which answer differently, so nothing less than a BMI1 target gets them.
  /// </summary>
  internal sealed record NativeBitPlan(BitInstructionUse Popcnt, BitInstructionUse Lzcnt, BitInstructionUse Tzcnt,
      BitInstructionUse Bswap, BitInstructionUse Pdep, BitInstructionUse Pext) {

    public static NativeBitPlan Portable { get; } = new(BitInstructionUse.Portable, BitInstructionUse.Portable,
      BitInstructionUse.Portable, BitInstructionUse.Portable, BitInstructionUse.Portable, BitInstructionUse.Portable);

    public static NativeBitPlan For(RuntimeTarget target, RuntimeIsaPolicy policy) {
      BitInstructionUse Use(string mnemonic, RuntimeCpuFeatures feature) {
        var supported = target.Has(feature);
        return policy.Resolve(mnemonic, feature) switch {
          IsaFallbackMode.Native => BitInstructionUse.Native,
          IsaFallbackMode.Emulate => BitInstructionUse.Portable,
          IsaFallbackMode.Error => supported ? BitInstructionUse.Native : BitInstructionUse.Forbidden,
          _ => supported ? BitInstructionUse.Native : BitInstructionUse.Portable,
        };
      }
      return new(Use("POPCNT", RuntimeCpuFeatures.Popcnt), Use("LZCNT", RuntimeCpuFeatures.Bmi1),
        Use("TZCNT", RuntimeCpuFeatures.Bmi1), Use("BSWAP", RuntimeCpuFeatures.I486),
        Use("PDEP", RuntimeCpuFeatures.Bmi2), Use("PEXT", RuntimeCpuFeatures.Bmi2));
    }
  }

  private sealed partial class ModuleGenerator {

    /// <summary>The bit-intrinsic instructions this build may use.</summary>
    internal NativeBitPlan BitPlan { get; set; } = NativeBitPlan.Portable;

    private sealed partial class FunctionGenerator {

      /// <summary>
      /// A call of <c>pb_bits_count</c>, <c>pb_bits_dep</c>, <c>pb_bits_ext</c> or <c>pb_bits_bswap</c> at a
      /// width the target has an instruction for, compiled to that instruction: the operand words are
      /// loaded through their pointers, and the result stored back the same way. False when the call is
      /// any other, or the plan says portable.
      /// </summary>
      private bool TryNativeBitCall(IrCall call, IrFunction callee, IReadOnlyList<IrValue> arguments) {
        X86Width? WidthOf(IrValue bits, int scale) => bits is IrConstantInt { Value: var v } ? (v * scale) switch {
          16 => X86Width.Word,
          32 => X86Width.Dword,
          64 when this.Is64 => X86Width.Qword,
          _ => null,
        } : null;
        bool Allowed(BitInstructionUse use, string mnemonic) => use switch {
          BitInstructionUse.Native => true,
          BitInstructionUse.Forbidden => throw Decline($"{mnemonic} is not available on this target and the ISA policy forbids emulation"),
          _ => false,
        };
        var plan = module.BitPlan;
        switch (callee.Name) {
          case BitIntrinsicHelpers.CountName when arguments[2] is IrConstantInt { Value: var kindValue } && WidthOf(arguments[1], 1) is { } width: {
            var kind = (BitIntrinsicHelpers.CountKind)kindValue;
            var (use, mnemonic) = kind switch {
              BitIntrinsicHelpers.CountKind.PopCount or BitIntrinsicHelpers.CountKind.ZeroCount => (plan.Popcnt, "POPCNT"),
              BitIntrinsicHelpers.CountKind.LeadingZeros or BitIntrinsicHelpers.CountKind.LeadingOnes => (plan.Lzcnt, "LZCNT"),
              _ => (plan.Tzcnt, "TZCNT"),
            };
            if (!Allowed(use, mnemonic))
              return false;
            this.Load(X86Reg.Ax, this.Of(arguments[0]), this.Word);
            this._asm.Mov(width, X86Reg.Cx, X86Mem.At(X86Reg.Ax));
            if (kind is BitIntrinsicHelpers.CountKind.ZeroCount or BitIntrinsicHelpers.CountKind.LeadingOnes
                or BitIntrinsicHelpers.CountKind.TrailingOnes)
              this._asm.Unary(X86Unary.Not, width, X86Reg.Cx);
            switch (mnemonic) {
              case "POPCNT": this._asm.Popcnt(width, X86Reg.Cx, X86Reg.Cx); break;
              case "LZCNT": this._asm.Lzcnt(width, X86Reg.Cx, X86Reg.Cx); break;
              default: this._asm.Tzcnt(width, X86Reg.Cx, X86Reg.Cx); break;
            }
            if (this.Stored(call))
              this.Store(this.Place(call), X86Reg.Cx, X86Width.Word);
            return true;
          }
          case BitIntrinsicHelpers.DepositName or BitIntrinsicHelpers.ExtractName
              when WidthOf(arguments[3], 1) is { } width && width != X86Width.Word: {
            var deposit = callee.Name == BitIntrinsicHelpers.DepositName;
            if (!Allowed(deposit ? plan.Pdep : plan.Pext, deposit ? "PDEP" : "PEXT"))
              return false;
            this.Load(X86Reg.Ax, this.Of(arguments[1]), this.Word);
            this._asm.Mov(width, X86Reg.Cx, X86Mem.At(X86Reg.Ax));
            this.Load(X86Reg.Ax, this.Of(arguments[2]), this.Word);
            this._asm.Mov(width, X86Reg.Dx, X86Mem.At(X86Reg.Ax));
            this._asm.ParallelBits(deposit, width, X86Reg.Cx, X86Reg.Cx, X86Reg.Dx);
            this.Load(X86Reg.Ax, this.Of(arguments[0]), this.Word);
            this._asm.Mov(width, X86Mem.At(X86Reg.Ax), X86Reg.Cx);
            return true;
          }
          case BitIntrinsicHelpers.ByteSwapName when WidthOf(arguments[2], 8) is { } width && width != X86Width.Word: {
            if (!Allowed(plan.Bswap, "BSWAP"))
              return false;
            this.Load(X86Reg.Ax, this.Of(arguments[1]), this.Word);
            this._asm.Mov(width, X86Reg.Cx, X86Mem.At(X86Reg.Ax));
            this._asm.Bswap(width, X86Reg.Cx);
            this.Load(X86Reg.Ax, this.Of(arguments[0]), this.Word);
            this._asm.Mov(width, X86Mem.At(X86Reg.Ax), X86Reg.Cx);
            return true;
          }
        }
        return false;
      }
    }
  }
}
