namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>Shared bounded compile-time interpreter for pure fixed-width integer and exact floating IR.</summary>
internal static partial class IrCompileTimeEvaluator {

  // Validate the entire reachable graph, not just paths that happen to execute during evaluation.
  // Visiting each definition once also makes recursive graphs finite to inspect.
  internal static bool IsPureGraph(IrModule module, IrFunction root, bool allowFloating = false, bool nativeX87 = false) {
    var pending = new Stack<IrFunction>();
    var visited = new HashSet<IrFunction>(ReferenceEqualityComparer.Instance);
    pending.Push(root);
    while (pending.TryPop(out var function)) {
      if (!visited.Add(function))
        continue;
      if (!ReferenceEquals(function.Module, module) || function.IsDeclaration || function.NoInline
          || function.HasErrorHandler || function.HasInlineAsm || function.IsVarArgs
          || !SupportedValue(function.ReturnType, allowFloating)
          || function.Parameters.Any(parameter => !SupportedValue(parameter.Type, allowFloating))
          || function.Blocks.Any(block => block.IsSourceEmptyLoopHeader))
        return false;
      foreach (var instruction in function.AllInstructions) {
        if (!Supported(instruction, allowFloating, nativeX87))
          return false;
        if (instruction is IrCall { Callee: IrFunction callee } call
            && !(nativeX87 && IsMbfNarrow(call, callee)))
          pending.Push(callee);
      }
    }
    return true;
  }

  private static bool Supported(IrInstruction instruction, bool allowFloating, bool nativeX87) => instruction switch {
    IrAlloca slot when nativeX87 => IsPrivateScratch(slot) && ScratchUsers(slot),
    IrGep gep when nativeX87 => ScratchAddress(gep, out _, out _) && ScratchUsers(gep),
    IrLoad load when nativeX87 => !load.IsDeviceRead && ScratchAccess(load.Pointer, load.Type, out _, out _, out _),
    IrStore store when nativeX87 => ScratchAccess(store.Pointer, store.Value.Type, out _, out _, out _),
    IrCast cast when nativeX87 && cast.Op is IrCastOp.FPToMbf or IrCastOp.MbfToFP
      => cast.Op == IrCastOp.FPToMbf
        ? SupportedFloat(cast.Value.Type) && cast.Type.IsMbf && cast.Type.Bits is 32 or 64
        : cast.Value.Type.IsMbf && cast.Value.Type.Bits is 32 or 64 && SupportedFloat(cast.Type),
    IrBinary binary when allowFloating && SupportedFloat(binary.Type) => binary.IsFloatOp,
    IrCmp compare when allowFloating && SupportedFloat(compare.Lhs.Type) && SupportedFloat(compare.Rhs.Type)
      => compare.Pred is IrCmpPred.Foeq or IrCmpPred.Fone or IrCmpPred.Folt or IrCmpPred.Fole
        or IrCmpPred.Fogt or IrCmpPred.Foge,
    IrCast cast when allowFloating && (cast.Type.IsFloat || cast.Value.Type.IsFloat)
      => SupportedFloatCast(cast),
    IrFNeg neg => allowFloating && SupportedFloat(neg.Type),
    IrPhi phi => SupportedValue(phi.Type, allowFloating),
    IrBinary binary => SupportedInteger(binary.Type) && binary.Op is
      IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
      or IrBinaryOp.SDiv or IrBinaryOp.UDiv or IrBinaryOp.SRem or IrBinaryOp.URem
      or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor
      or IrBinaryOp.Shl or IrBinaryOp.LShr or IrBinaryOp.AShr,
    IrCmp compare => SupportedInteger(compare.Lhs.Type) && SupportedInteger(compare.Rhs.Type)
      && compare.Pred is IrCmpPred.Eq or IrCmpPred.Ne
        or IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge
        or IrCmpPred.Ult or IrCmpPred.Ule or IrCmpPred.Ugt or IrCmpPred.Uge,
    IrCast cast => SupportedInteger(cast.Type) && SupportedInteger(cast.Value.Type)
      && cast.Op is IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt,
    IrSelect select => SupportedValue(select.Type, allowFloating) && SupportedInteger(select.Condition.Type),
    IrCall { Callee: IrFunction callee } call => SupportedCall(call, callee, allowFloating),
    IrBr => true,
    IrCondBr branch => SupportedInteger(branch.Condition.Type),
    IrSwitch @switch => SupportedInteger(@switch.Condition.Type),
    IrRet { HasValue: true } ret => SupportedValue(ret.Value!.Type, allowFloating),
    _ => false,
  };

  internal static bool SupportedCall(IrCall call, IrFunction callee, bool allowFloating = false) {
    if (!SupportedValue(call.Type, allowFloating) || !call.Type.SameStorage(callee.ReturnType)
        || call.Convention != callee.Convention || call.ArgCount != callee.Parameters.Count)
      return false;
    var index = 0;
    foreach (var argument in call.Args)
      if (!SupportedValue(argument.Type, allowFloating) || !argument.Type.SameStorage(callee.Parameters[index++].Type))
        return false;
    return true;
  }

  private static bool SupportedValue(IrType type, bool allowFloating)
    => SupportedInteger(type) || allowFloating && SupportedFloat(type);

  internal static bool SupportedInteger(IrType type) => type.IsInteger && type.Bits is >= 1 and <= 64;

  internal static bool TryEvaluate(IrFunction function, long[] arguments, ref int steps, int depth, int maxDepth, out long result) {
    var wide = arguments.Select(value => (Int128)value).ToArray();
    var success = TryEvaluateWide(function, wide, ref steps, depth, maxDepth, out var answer, false);
    result = unchecked((long)answer);
    return success;
  }

  internal static bool TryEvaluateWide(IrFunction function, Int128[] arguments, ref int steps, int depth, int maxDepth,
      out Int128 result, bool roundedIeee, bool nativeX87 = false) {
    result = 0;
    if (function.Entry is not { } block || depth >= maxDepth || arguments.Length != function.Parameters.Count)
      return false;

    var values = new Dictionary<IrValue, Int128>(ReferenceEqualityComparer.Instance);
    var scratch = new Dictionary<IrAlloca, ScratchValue>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < arguments.Length; ++i)
      values[function.Parameters[i]] = Wrap(function.Parameters[i].Type, arguments[i]);
    IrBasicBlock? predecessor = null;

    while (steps > 0) {
      var incoming = new List<(IrPhi Phi, Int128 Value)>();
      foreach (var phi in block.Instructions.OfType<IrPhi>()) {
        if (predecessor is null || phi.IncomingFrom(predecessor) is not { } value
            || !ValueOf(value, values, out var phiValue))
          return false;
        incoming.Add((phi, Wrap(phi.Type, phiValue)));
      }
      foreach (var (phi, value) in incoming)
        values[phi] = value;                         // simultaneous phi assignment, including loop backedges

      IrBasicBlock? next = null;
      foreach (var instruction in block.Instructions) {
        if (instruction is IrPhi)
          continue;
        if (--steps < 0)
          return false;

        switch (instruction) {
          case IrAlloca slot when nativeX87 && IsPrivateScratch(slot):
            scratch[slot] = default;
            break;
          case IrGep gep when nativeX87 && ScratchAddress(gep, out _, out _):
            break;
          case IrStore store when nativeX87 && ValueOf(store.Value, values, out var stored)
                                  && WriteScratch(store, stored, scratch):
            break;
          case IrLoad load when nativeX87 && ReadScratch(load, scratch, out var loaded):
            values[load] = loaded;
            break;
          case IrBinary binary when TryBinary(binary, values, out var binaryValue, roundedIeee, nativeX87):
            values[binary] = binaryValue;
            break;
          case IrFNeg neg when ValueOf(neg.Value, values, out var operand)
                              && TryNegateFloat(neg.Type, operand, out var negated):
            values[neg] = negated;
            break;
          case IrCmp compare when TryCompare(compare, values, out var comparison):
            values[compare] = comparison;
            break;
          case IrCast cast when TryCast(cast, values, out var castValue, roundedIeee, nativeX87):
            values[cast] = castValue;
            break;
          case IrSelect select when ValueOf(select.Condition, values, out var condition)
                                    && ValueOf(condition != 0 ? select.IfTrue : select.IfFalse, values, out var selected):
            values[select] = Wrap(select.Type, selected);
            break;
          case IrCall { Callee: IrFunction callee } call
              when TryEvaluateCall(call, callee, values, ref steps, depth, maxDepth, out var callValue, roundedIeee, nativeX87):
            values[call] = Wrap(call.Type, callValue);
            break;
          case IrBr branch:
            next = branch.Target;
            break;
          case IrCondBr branch when ValueOf(branch.Condition, values, out var condition):
            next = condition != 0 ? branch.IfTrue : branch.IfFalse;
            break;
          case IrSwitch @switch when ValueOf(@switch.Condition, values, out var condition):
            next = @switch.TargetFor(unchecked((long)condition));
            break;
          case IrRet { HasValue: true } ret when ValueOf(ret.Value!, values, out var returned):
            result = Wrap(function.ReturnType, returned);
            return true;
          default:
            return false;
        }

        if (next is not null)
          break;
      }

      if (next is null)
        return false;
      predecessor = block;
      block = next;
    }
    return false;
  }

  private static bool TryEvaluateCall(IrCall call, IrFunction callee, Dictionary<IrValue, Int128> values,
      ref int steps, int depth, int maxDepth, out Int128 result, bool roundedIeee, bool nativeX87) {
    result = 0;
    var arguments = new Int128[call.ArgCount];
    var index = 0;
    foreach (var argument in call.Args)
      if (!ValueOf(argument, values, out arguments[index++]))
        return false;
    if (nativeX87 && IsMbfNarrow(call, callee))
      return TryMbfNarrow(arguments[0], out result);
    return TryEvaluateWide(callee, arguments, ref steps, depth + 1, maxDepth, out result, roundedIeee, nativeX87);
  }

  private static bool TryBinary(IrBinary binary, Dictionary<IrValue, Int128> values, out Int128 answer, bool roundedIeee, bool nativeX87) {
    answer = 0;
    if (!ValueOf(binary.Lhs, values, out var wideLeft) || !ValueOf(binary.Rhs, values, out var wideRight))
      return false;
    if (SupportedFloat(binary.Type))
      return TryFloatBinary(binary, wideLeft, wideRight, out answer, roundedIeee, nativeX87);
    if (!SupportedInteger(binary.Type))
      return false;
    var left = unchecked((long)wideLeft);
    var right = unchecked((long)wideRight);
    long result;

    var bits = binary.Type.Bits;
    var shift = Unsigned(binary.Rhs.Type.Bits, right);
    switch (binary.Op) {
      case IrBinaryOp.Add: result = unchecked(left + right); break;
      case IrBinaryOp.Sub: result = unchecked(left - right); break;
      case IrBinaryOp.Mul: result = unchecked(left * right); break;
      case IrBinaryOp.And: result = left & right; break;
      case IrBinaryOp.Or: result = left | right; break;
      case IrBinaryOp.Xor: result = left ^ right; break;
      case IrBinaryOp.SDiv: {
        var divisor = Signed(bits, right);
        var dividend = Signed(bits, left);
        if (divisor == 0 || dividend == SignedMinimum(bits) && divisor == -1)
          return false;
        result = dividend / divisor;
        break;
      }
      case IrBinaryOp.SRem: {
        var divisor = Signed(bits, right);
        var dividend = Signed(bits, left);
        if (divisor == 0 || dividend == SignedMinimum(bits) && divisor == -1)
          return false;
        result = dividend % divisor;
        break;
      }
      case IrBinaryOp.UDiv: {
        var divisor = Unsigned(bits, right);
        if (divisor == 0)
          return false;
        result = unchecked((long)(Unsigned(bits, left) / divisor));
        break;
      }
      case IrBinaryOp.URem: {
        var divisor = Unsigned(bits, right);
        if (divisor == 0)
          return false;
        result = unchecked((long)(Unsigned(bits, left) % divisor));
        break;
      }
      case IrBinaryOp.Shl when shift < (ulong)bits:
        result = unchecked(left << (int)shift);
        break;
      case IrBinaryOp.LShr when shift < (ulong)bits:
        result = unchecked((long)(Unsigned(bits, left) >> (int)shift));
        break;
      case IrBinaryOp.AShr when shift < (ulong)bits:
        result = Signed(bits, left) >> (int)shift;
        break;
      default:
        return false;
    }

    answer = Wrap(binary.Type, result);
    return true;
  }

  private static bool TryCompare(IrCmp compare, Dictionary<IrValue, Int128> values, out Int128 result) {
    result = 0;
    if (!ValueOf(compare.Lhs, values, out var wideLeft) || !ValueOf(compare.Rhs, values, out var wideRight))
      return false;
    if (SupportedFloat(compare.Lhs.Type) && SupportedFloat(compare.Rhs.Type))
      return TryFloatCompare(compare, wideLeft, wideRight, out result);
    if (!SupportedInteger(compare.Lhs.Type) || !SupportedInteger(compare.Rhs.Type))
      return false;
    var left = unchecked((long)wideLeft);
    var right = unchecked((long)wideRight);
    var bits = compare.Lhs.Type.Bits;
    var unsignedLeft = Unsigned(bits, left);
    var unsignedRight = Unsigned(bits, right);
    var signedLeft = Signed(bits, left);
    var signedRight = Signed(bits, right);
    result = compare.Pred switch {
      IrCmpPred.Eq => unsignedLeft == unsignedRight ? 1 : 0,
      IrCmpPred.Ne => unsignedLeft != unsignedRight ? 1 : 0,
      IrCmpPred.Slt => signedLeft < signedRight ? 1 : 0,
      IrCmpPred.Sle => signedLeft <= signedRight ? 1 : 0,
      IrCmpPred.Sgt => signedLeft > signedRight ? 1 : 0,
      IrCmpPred.Sge => signedLeft >= signedRight ? 1 : 0,
      IrCmpPred.Ult => unsignedLeft < unsignedRight ? 1 : 0,
      IrCmpPred.Ule => unsignedLeft <= unsignedRight ? 1 : 0,
      IrCmpPred.Ugt => unsignedLeft > unsignedRight ? 1 : 0,
      IrCmpPred.Uge => unsignedLeft >= unsignedRight ? 1 : 0,
      _ => -1,
    };
    return result >= 0;
  }

  private static bool TryCast(IrCast cast, Dictionary<IrValue, Int128> values, out Int128 result, bool roundedIeee, bool nativeX87) {
    result = 0;
    if (!ValueOf(cast.Value, values, out var value))
      return false;
    if (cast.Type.IsFloat || cast.Value.Type.IsFloat)
      return TryFloatCast(cast.Op, cast.Value.Type, cast.Type, value, out result, roundedIeee, nativeX87);
    if (!SupportedInteger(cast.Type) || !SupportedInteger(cast.Value.Type))
      return false;
    result = cast.Op switch {
      IrCastOp.Trunc or IrCastOp.ZExt => Wrap(cast.Type, value),
      IrCastOp.SExt => Wrap(cast.Type, Signed(cast.Value.Type.Bits, unchecked((long)value))),
      _ => long.MinValue,
    };
    return cast.Op is IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt;
  }

  private static bool ValueOf(IrValue value, Dictionary<IrValue, Int128> values, out Int128 result) {
    if (value is IrConstantInt constant) {
      result = Wrap(constant.Type, constant.Value);
      return true;
    }
    if (value is IrConstantFloat floating) {
      result = 0;
      return TryEncodeConstant(floating, out result);
    }
    return values.TryGetValue(value, out result);
  }

  private static Int128 Wrap(IrType type, Int128 value)
    => type.IsFloat ? value : type.Bits >= 64 ? unchecked((long)value)
      : unchecked((long)(unchecked((ulong)value) & ((1UL << type.Bits) - 1)));

  internal static ulong Unsigned(int bits, long value)
    => bits >= 64 ? unchecked((ulong)value) : unchecked((ulong)value) & ((1UL << bits) - 1);

  private static long Signed(int bits, long value) {
    if (bits >= 64)
      return value;
    var pattern = Unsigned(bits, value);
    var sign = 1UL << (bits - 1);
    return unchecked((long)((pattern ^ sign) - sign));
  }

  private static long SignedMinimum(int bits) => bits >= 64 ? long.MinValue : -(1L << (bits - 1));
}
