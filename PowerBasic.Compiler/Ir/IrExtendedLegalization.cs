using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// Lowers memory-backed extended SSA values into the existing scalar machine vocabulary. An SSA
/// load snapshots its bytes at the load, not at a later use; each result has its own frame cell.
/// The source ABI is unchanged. Shapes with extended parameters, results or calls must stay
/// in a backend supporting those values until their calling/edge conventions are defined.
/// </summary>
public static class IrExtendedLegalization {
  /// <summary>
  /// Legalizes supported extended operations in place, or declines without mutation. A nonzero
  /// packed width is the DOS target's declared SIMD capability, not a feature of the IR itself.
  /// </summary>
  public static bool TryRun(IrModule module, out string? error, int packedVectorBytes = 0) {
    ArgumentNullException.ThrowIfNull(module);
    ArgumentOutOfRangeException.ThrowIfNegative(packedVectorBytes);
    error = null;
    if (IrExtendedTypes.Find(module) is null)
      return true;

    var errors = IrVerifier.Verify(module);
    if (errors.Count != 0) {
      error = "extended IR verification: " + string.Join("; ", errors);
      return false;
    }
    error = Validate(module);
    if (error is not null)
      return false;

    foreach (var function in module.Functions.ToArray())
      if (IrExtendedTypes.Find(function) is not null)
        new Lowerer(module, function, packedVectorBytes, IrExtendedTypes.IsExtended).Run();
    return true;
  }

  private static string? Validate(IrModule module) {
    if (module.Globals.Any(g => IrExtendedTypes.IsExtended(g.ValueType)))
      return "extended IR global storage has no portable lowering";
    foreach (var function in module.Functions)
      if (ValidateFunction(function, IrExtendedTypes.IsExtended) is { } error)
        return error;
    return null;
  }

  /// <summary>
  /// Supplies four-word machine storage for 64-bit local arithmetic on x86-16.
  /// Preserve the vintage ABI and existing float conversions: functions that need these
  /// continue to use their existing selector paths, rather than rewriting their signatures.
  /// </summary>
  public static int RunQwordFallbacks(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    static bool IsQword(IrType type) => type.IsInteger && type.Bits == 64;
    var changed = 0;
    // pb36 only: an older dialect's program keeps the shape the fallbacks below give it, byte for byte
    if (Syntax.DialectFacts.IsAvailable(Syntax.LanguageFeature.ShiftRotateOps, module.EffectiveDialect))
      foreach (var function in module.Functions.ToArray())
        if (!function.IsDeclaration)
          RewriteQwordShifts(module, function);
    foreach (var function in module.Functions.ToArray()) {
      if (function.IsDeclaration || !function.AllInstructions.Any(i =>
          i is IrBinary or IrPhi or IrSelect && IsQword(i.Type)
          || i is IrCmp cmp && IsQword(cmp.Lhs.Type)
          || i.Type.IsUnsigned && IsQword(i.Type)
          || i.Operands.Any(o => o.Type.IsUnsigned && IsQword(o.Type))))
        continue;
      if (IrExtendedTypes.Find(function) is not null
          || ValidateFunction(function, IsQword) is not null
          || IrVerifier.Verify(function).Count != 0)
        continue;
      new Lowerer(module, function, 0, IsQword).Run();
      ++changed;
    }
    return changed;
  }

  /// <summary>
  /// The 64-bit shifts the word machine has no instruction sequence for, and its 32-bit arithmetic
  /// shift by a run-time count or a constant above 8, rewritten into ones it has.
  /// An arithmetic right shift by a constant is the logical one - which it does word by word - between
  /// two XORs with the sign mask (<c>s = 0 - (x &gt;&gt;&gt; 63)</c>, all ones for a negative x):
  /// <c>((x XOR s) &gt;&gt;&gt; n) XOR s</c>. A shift by a RUN-TIME count goes through memory to the
  /// word-run shift the wide integers use (<see cref="WideIntegerHelpers.Shift"/>), one routine for
  /// every such shift in the program; a count of 64 or more (or a negative one, read unsigned) leaves
  /// only the fill, which is what the 8086's own count loop gives. The answer is the same on every
  /// input; only the shape changes.
  /// </summary>
  private static void RewriteQwordShifts(IrModule module, IrFunction function) {
    var entry = function.Blocks[0];
    var cells = 0;
    IrAlloca Cell(IrType type) => entry.InsertAt(cells++, new IrAlloca(type) { Name = "qshift" });
    foreach (var block in function.Blocks.ToArray())
      foreach (var shift in block.Instructions.OfType<IrBinary>().Where(b => b.Type.IsInteger
          && (b.Type.Bits == 64 && (b.Op == IrBinaryOp.AShr || b.Op is IrBinaryOp.Shl or IrBinaryOp.LShr && b.Rhs is not IrConstantInt)
            || b.Type.Bits == 32 && b.Op == IrBinaryOp.AShr && b.Rhs is not IrConstantInt { Value: >= 0 and <= 8 })).ToArray()) {
        var ty = shift.Type;
        IrValue Before(IrInstruction instruction) => block.InsertBefore(instruction, shift);
        IrValue Constant(long value) => new IrConstantInt(ty, value);
        IrValue result;
        if (ty.Bits == 32) {
          // a 32-bit arithmetic shift by a run-time count or by more than the eight places the
          // word machine unrolls: the logical one, which it shifts by any count, between the
          // sign-mask XORs
          var sign32 = Before(new IrBinary(IrBinaryOp.Sub, Constant(0), Before(new IrBinary(IrBinaryOp.LShr, shift.Lhs, Constant(31)))));
          result = Before(new IrBinary(IrBinaryOp.Xor,
            Before(new IrBinary(IrBinaryOp.LShr, Before(new IrBinary(IrBinaryOp.Xor, shift.Lhs, sign32)), shift.Rhs)), sign32));
        } else if (shift.Rhs is IrConstantInt count) {
          // an arithmetic shift by a constant: the logical shift between the sign-mask XORs
          var sign = Before(new IrBinary(IrBinaryOp.Sub, Constant(0), Before(new IrBinary(IrBinaryOp.LShr, shift.Lhs, Constant(63)))));
          var places = count.Value is >= 0 and < 64 ? count : Constant(63);
          result = Before(new IrBinary(IrBinaryOp.Xor,
            Before(new IrBinary(IrBinaryOp.LShr, Before(new IrBinary(IrBinaryOp.Xor, shift.Lhs, sign)), places)), sign));
        } else {
          var (value, amount, answer) = (Cell(ty), Cell(ty), Cell(ty));
          Before(new IrStore(shift.Lhs, value));
          Before(new IrStore(shift.Rhs, amount));
          var low = Before(new IrLoad(IrType.I16, amount));   // the count's low word, little-endian
          var beyond = Before(new IrCmp(IrCmpPred.Uge, shift.Rhs, Constant(64)));
          var places = Before(new IrSelect(beyond, IrBuilder.ConstInt(IrType.I16, 64), low));
          Before(new IrCall(IrType.Void, WideIntegerHelpers.Shift(module), [answer, value, places,
            IrBuilder.ConstInt(IrType.I16, 4),
            IrBuilder.ConstInt(IrType.I16, shift.Op switch { IrBinaryOp.Shl => 0, IrBinaryOp.AShr => 1, _ => 2 })]));
          result = Before(new IrLoad(ty, answer));
        }
        shift.ReplaceAllUsesWith(result);
        shift.EraseFromParent();
      }
  }

  private static string? ValidateFunction(IrFunction function, Func<IrType, bool> matches) {
    if (matches(function.ReturnType) || function.Parameters.Any(p => matches(p.Type)))
      return $"extended IR signature of '{function.Name}' has no portable calling convention";
    foreach (var instruction in function.AllInstructions)
      if (!Supported(instruction, matches))
        return $"extended IR in '{function.Name}': no portable lowering for {instruction.GetType().Name}";
    return null;
  }

  private static bool Supported(IrInstruction instruction, Func<IrType, bool> matches) {
    if (instruction is IrAlloca alloca && matches(alloca.Allocated))
      return Valid(alloca.Allocated) && alloca.Count > 0 && alloca.Count <= int.MaxValue / (alloca.Allocated.Bits / 16);
    if (instruction is IrGep { ElementType: { } element } && matches(element))
      return false;
    if (!matches(instruction.Type)
        && !instruction.Operands.Any(o => matches(o.Type)))
      return true;
    if (matches(instruction.Type) && !Valid(instruction.Type))
      return false;
    if (instruction.Operands.Any(o => matches(o.Type) && !IsSupportedValue(o)))
      return false;
    return instruction switch {
      IrLoad load => !load.IsDeviceRead && load.Pointer.Type.AddressSpace == 0,
      IrStore store => !store.IsPackedMode13Write && !store.IsPackedPrivateWrite && store.Pointer.Type.AddressSpace == 0,
      IrBinary binary => Enum.IsDefined(binary.Op),
      IrPhi phi => phi.IncomingBlocks.Count != 0 && phi.IncomingBlocks.All(p => p.Terminator is not null),
      IrSelect => true,
      IrCmp cmp => cmp.Lhs.Type.IsInteger && cmp.Pred < IrCmpPred.Foeq,
      _ => false,
    };
  }

  private static bool IsSupportedValue(IrValue value)
    => Valid(value.Type) && (value is IrLoad or IrBinary or IrPhi or IrSelect or IrConstantWideInt
      || value is IrConstantInt && value.Type.Bits == 64);

  private static bool Valid(IrType type)
    => type.IsVector && type.LaneType is not null && type.Bits is 64 or 128 or 256 or 512
      || type.IsInteger && type.Bits is 64 or 128 or 256 or 512;

  private sealed class Lowerer(IrModule module, IrFunction function, int packedVectorBytes, Func<IrType, bool> matches) {
    private readonly Dictionary<IrValue, IrValue> _cells = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<IrInstruction> _elided = new(ReferenceEqualityComparer.Instance);
    private int _nextSlot;

    public void Run() {
      var instructions = function.AllInstructions.ToArray();
      var entry = function.Entry!;
      this._nextSlot = entry.Phis.Count();
      this.FindLocalBinaryBuffers();
      // Allocate every definition before rewriting: block storage order need not be dominance order.
      foreach (var instruction in instructions)
        if (matches(instruction.Type) && !this._cells.ContainsKey(instruction))
          this._cells[instruction] = this.NewCell(instruction.Type.Bits / 16);

      var phis = instructions.OfType<IrPhi>().Where(p => matches(p.Type)).ToArray();
      this.LowerPhis(phis);
      var removed = new List<IrInstruction>();
      foreach (var instruction in instructions) {
        if (this._elided.Contains(instruction) || instruction is IrPhi phi && this._cells.ContainsKey(phi)
            || this.Rewrite(instruction))
          removed.Add(instruction);
      }
      foreach (var instruction in removed)
        instruction.EraseFromParent();
    }

    // Source wide arithmetic already computes its operands into distinct word buffers.
    // Forward only the adjacent, single-use load/load/op/store shape over ordinary local
    // word allocas: no intervening write or call can invalidate either load's snapshot,
    // and the destination is identical to or disjoint from each input, never partially aliased.
    // Avoid allocating/copying three more INT512-sized cells for every source operator.
    private void FindLocalBinaryBuffers() {
      foreach (var block in function.Blocks) {
        var instructions = block.Instructions;
        for (var i = 0; i + 3 < instructions.Count; ++i) {
          if (instructions[i] is not IrLoad left || instructions[i + 1] is not IrLoad right
              || instructions[i + 2] is not IrBinary binary || instructions[i + 3] is not IrStore store
              || !binary.Type.IsInteger || !matches(binary.Type)
              || binary.Op is not (IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
                or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor)
              || !ReferenceEquals(binary.Lhs, left) || !ReferenceEquals(binary.Rhs, right)
              || !ReferenceEquals(store.Value, binary)
              || left.Users.Count != 1 || right.Users.Count != 1 || binary.Users.Count != 1
              || left.Pointer is not IrAlloca { Allocated: var a } || a != IrType.I16
              || right.Pointer is not IrAlloca { Allocated: var b } || b != IrType.I16
              || store.Pointer is not IrAlloca { Allocated: var d } || d != IrType.I16)
            continue;
          this._cells[left] = left.Pointer;
          this._cells[right] = right.Pointer;
          this._cells[binary] = store.Pointer;
          this._elided.Add(left);
          this._elided.Add(right);
          this._elided.Add(store);
          i += 3;
        }
      }
    }

    private void LowerPhis(IReadOnlyList<IrPhi> phis) {
      // Publish every phi before staging any next iteration. Each incoming edge writes only
      // private staging storage, so even an untaken successor cannot clobber a live phi result.
      var stages = new Dictionary<IrPhi, IrValue>(ReferenceEqualityComparer.Instance);
      foreach (var phi in phis) {
        var stage = this.NewCell(phi.Type.Bits / 16);
        stages[phi] = stage;
        var anchor = phi.Parent!.Instructions.First(i => i is not IrPhi);
        this.Copy(anchor, phi.Type, this._cells[phi], stage);
      }
      foreach (var phi in phis)
        for (var i = 0; i < phi.IncomingBlocks.Count; ++i) {
          var anchor = phi.IncomingBlocks[i].Terminator!;
          this.Copy(anchor, phi.Type, stages[phi], this.Cell(anchor, phi.GetOperand(i)));
        }
    }

    private IrAlloca NewCell(int words)
      => function.Entry!.InsertAt(this._nextSlot++, new IrAlloca(IrType.I16) { Count = words });

    private static T Emit<T>(IrInstruction before, T instruction) where T : IrInstruction
      => before.Parent!.InsertBefore(instruction, before);

    private static IrConstantInt Word(int value) => new(IrType.I16, value);

    private static IrValue Address(IrInstruction before, IrValue pointer, int offset)
      => offset == 0 ? pointer : Emit(before, new IrGep(pointer, new IrConstantInt(IrType.I32, offset)));

    private static IrValue Read(IrInstruction before, IrType type, IrValue pointer, int offset)
      => Emit(before, new IrLoad(type, Address(before, pointer, offset)));

    private static void Write(IrInstruction before, IrValue value, IrValue pointer, int offset)
      => Emit(before, new IrStore(value, Address(before, pointer, offset)));

    private static IrCall Call(IrInstruction before, IrFunction callee, params IrValue[] arguments)
      => Emit(before, new IrCall(callee.ReturnType, callee, arguments));

    private IrValue Cell(IrInstruction before, IrValue value) {
      if (value is not (IrConstantWideInt or IrConstantInt))
        return this._cells[value];
      var cell = this.NewCell(value.Type.Bits / 16);
      for (var i = 0; i < value.Type.Bits / 16; ++i) {
        var word = value is IrConstantWideInt constant
          ? (int)((constant.BitPattern >> (16 * i)) & 0xFFFF)
          : (int)((((IrConstantInt)value).ZeroExtended >> (16 * i)) & 0xFFFF);
        Write(before, Word(unchecked((short)word)), cell, i * 2);
      }
      return cell;
    }

    private void Copy(IrInstruction before, IrType type, IrValue destination, IrValue source) {
      var words = type.Bits / 16;
      // The word-copy loop keeps an INT512 program small enough for a 64 KB machine.
      if (type.IsInteger) {
        Call(before, WideIntegerHelpers.CopyWords(module), destination, source, Word(words), Word(words), Word(0));
        return;
      }
      for (var i = 0; i < words; ++i)
        Write(before, Read(before, IrType.I16, source, i * 2), destination, i * 2);
    }

    private bool Rewrite(IrInstruction instruction) {
      switch (instruction) {
        case IrAlloca alloca when matches(alloca.Allocated):
          var replacement = Emit(alloca, new IrAlloca(IrType.I16) {
            Count = alloca.Count * (alloca.Allocated.Bits / 16),
            IsSourceVariable = alloca.IsSourceVariable,
            EnvRole = alloca.EnvRole,
            Name = alloca.Name,
          });
          alloca.ReplaceAllUsesWith(replacement);
          return true;
        case IrLoad load when matches(load.Type):
          this.Copy(load, load.Type, this._cells[load], load.Pointer);
          return true;
        case IrStore store when matches(store.Value.Type):
          this.Copy(store, store.Value.Type, store.Pointer, this.Cell(store, store.Value));
          return true;
        case IrBinary binary when matches(binary.Type):
          var left = this.Cell(binary, binary.Lhs);
          var right = this.Cell(binary, binary.Rhs);
          if (binary.Type.IsVector)
            this.Vector(binary, this._cells[binary], left, right);
          else
            this.Integer(binary, binary.Type.Bits, this._cells[binary], left, right);
          return true;
        case IrSelect select when matches(select.Type):
          this.Select(select);
          return true;
        case IrCmp cmp when matches(cmp.Lhs.Type):
          this.Compare(cmp);
          return true;
        default:
          return false;
      }
    }

    private void Integer(IrBinary binary, int bits, IrValue destination, IrValue left, IrValue right) {
      var words = Word(bits / 16);
      switch (binary.Op) {
        case IrBinaryOp.Add or IrBinaryOp.Sub:
          Call(binary, WideIntegerHelpers.AddSub(module), destination, left, right, words,
            Word(binary.Op == IrBinaryOp.Sub ? 1 : 0));
          break;
        case IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor:
          Call(binary, WideIntegerHelpers.BitOp(module), destination, left, right, words,
            Word(binary.Op switch { IrBinaryOp.And => 0, IrBinaryOp.Or => 1, _ => 2 }));
          break;
        case IrBinaryOp.Mul:
          Call(binary, WideIntegerHelpers.Mul(module), destination, left, right, words);
          break;
        case IrBinaryOp.SDiv or IrBinaryOp.UDiv or IrBinaryOp.SRem or IrBinaryOp.URem:
          var other = this.NewCell(bits / 16);
          var (quotient, remainder) = binary.Op is IrBinaryOp.SDiv or IrBinaryOp.UDiv
            ? (destination, (IrValue)other) : ((IrValue)other, destination);
          Call(binary, WideIntegerHelpers.DivMod(module), quotient, remainder, left, right, words,
            Word(binary.Op is IrBinaryOp.SDiv or IrBinaryOp.SRem ? 1 : 0));
          break;
        case IrBinaryOp.Shl or IrBinaryOp.AShr or IrBinaryOp.LShr:
          // An IR shift is only defined when the unsigned count is smaller than the value width.
          // Its low word then contains the complete count, even for an i512 operand.
          Call(binary, WideIntegerHelpers.Shift(module), destination, left, Read(binary, IrType.I16, right, 0), words,
            Word(binary.Op switch { IrBinaryOp.Shl => 0, IrBinaryOp.AShr => 1, _ => 2 }));
          break;
        default:
          throw new InvalidOperationException($"invalid extended integer opcode {binary.Op}");
      }
    }

    private void Select(IrSelect select) {
      var left = this.Cell(select, select.IfTrue);
      var right = this.Cell(select, select.IfFalse);
      for (var offset = 0; offset < select.Type.Bits / 8; offset += 2) {
        var a = Read(select, IrType.I16, left, offset);
        var b = Read(select, IrType.I16, right, offset);
        var word = Emit(select, new IrSelect(select.Condition, a, b));
        Write(select, word, this._cells[select], offset);
      }
    }

    private void Compare(IrCmp cmp) {
      var signed = cmp.Pred is IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge;
      var order = Call(cmp, WideIntegerHelpers.Cmp(module), this.Cell(cmp, cmp.Lhs), this.Cell(cmp, cmp.Rhs),
        Word(cmp.Lhs.Type.Bits / 16), Word(signed ? 1 : 0));
      var predicate = cmp.Pred switch {
        IrCmpPred.Ult => IrCmpPred.Slt, IrCmpPred.Ule => IrCmpPred.Sle,
        IrCmpPred.Ugt => IrCmpPred.Sgt, IrCmpPred.Uge => IrCmpPred.Sge,
        _ => cmp.Pred,
      };
      cmp.ReplaceAllUsesWith(Emit(cmp, new IrCmp(predicate, order, Word(0))));
    }

    private void Vector(IrBinary binary, IrValue destination, IrValue left, IrValue right) {
      var type = binary.Type;
      var lane = type.LaneType!;
      if (lane.IsInteger && lane.Bits == 16 && packedVectorBytes >= 8 && type.Bits / 8 >= packedVectorBytes
          && PackedLoopVectorization.KernelFor(binary.Op) is { } kernel) {
        var callee = module.FindFunction(kernel) ?? module.AddFunction(new IrFunction(kernel, IrType.Void,
          [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
           new IrArgument(IrType.Ptr, 2), new IrArgument(IrType.I16, 3)]));
        Call(binary, callee, destination, left, right, Word(type.LaneCount));
        return;
      }
      for (var i = 0; i < type.LaneCount; ++i) {
        var offset = i * (lane.Bits / 8);
        if (lane.IsInteger && lane.Bits == 64) {
          this.Integer(binary, 64, Address(binary, destination, offset),
            Address(binary, left, offset), Address(binary, right, offset));
          continue;
        }
        var a = Read(binary, lane, left, offset);
        var b = Read(binary, lane, right, offset);
        var result = ScalarLane(binary, a, b);
        Write(binary, result, destination, offset);
      }
    }

    private static IrValue ScalarLane(IrBinary binary, IrValue a, IrValue b) {
      // The baseline selector already has signed and unsigned 32-bit division, not every small DIV.
      if (a.Type.IsInteger && a.Type.Bits < 32
          && binary.Op is IrBinaryOp.SDiv or IrBinaryOp.UDiv or IrBinaryOp.SRem or IrBinaryOp.URem) {
        var signed = binary.Op is IrBinaryOp.SDiv or IrBinaryOp.SRem;
        var extend = signed ? IrCastOp.SExt : IrCastOp.ZExt;
        var lhs = Emit(binary, new IrCast(extend, a, IrType.I32));
        var rhs = Emit(binary, new IrCast(extend, b, IrType.I32));
        return Emit(binary, new IrCast(IrCastOp.Trunc, Emit(binary, new IrBinary(binary.Op, lhs, rhs)), a.Type));
      }
      return Emit(binary, new IrBinary(binary.Op, a, b) { FastMathFlags = binary.FastMathFlags });
    }
  }
}
