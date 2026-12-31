using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Runtime.Portable;
using static PowerBasic.Compiler.Backend.Mos6502.M6502Op;
using Zp = PowerBasic.Compiler.Backend.Mos6502.Mos6502ZeroPage;

namespace PowerBasic.Compiler.Backend.Mos6502;

public static partial class Mos6502Compiler {

  private sealed partial class ModuleGenerator {

    /// <summary>One function: its blocks in IR order, each instruction lowered in place.</summary>
    private sealed class FunctionGenerator(ModuleGenerator module, IrFunction function) {

      private readonly Mos6502Assembler _asm = module._asm;
      private readonly Mos6502Runtime _runtime = module._runtime;
      private readonly Frame _frame = module._frames[function];
      private readonly Dictionary<IrBasicBlock, M6502Label> _blocks = [];
      private IrBasicBlock? _next;
      private int _local;
      private enum Residency { Frame, A, X }
      private IrBinary? _resident;
      private Residency _residency;

      /// <summary>Divisions whose answer an earlier divide already stored (<see cref="IrDivRem"/>).</summary>
      private readonly HashSet<IrInstruction> _paired = new(ReferenceEqualityComparer.Instance);

      public void Generate() {
        this._asm.Bind(module._entries[function]);
        this.ZeroSourceVariables();
        this.PreserveHandler(save: true);
        foreach (var block in function.Blocks)
          this._blocks.Add(block, this._asm.NewLabel($"{function.Name}.{block.Label}"));
        var pools = LiteralPoolPlacement.ForFunction(function, module._globals.Keys);
        for (var i = 0; i < function.Blocks.Count; ++i) {
          var block = function.Blocks[i];
          this._next = i + 1 < function.Blocks.Count ? function.Blocks[i + 1] : null;
          this._asm.Bind(this._blocks[block]);
          module.CountProfile(block);
          var instructions = block.Instructions;
          for (var j = 0; j < instructions.Count; ++j) {
            var instruction = instructions[j];
            // a compare that only steers the branch after it is folded into that branch
            if (instruction is IrCmp compare && j + 1 < instructions.Count
                && instructions[j + 1] is IrCondBr branch && branch.Condition == compare
                && compare.Users.Count == 1)
              continue;
            if (j + 1 < instructions.Count && instruction is IrBinary producer
                && instructions[j + 1] is IrBinary consumer && this.TryKeep(producer, consumer)) {
              ++j;
              continue;
            }
            this.Lower(block, instruction);
          }
          if (pools.TryGetValue(block, out var literals))
            foreach (var literal in literals) {
              this._asm.Bind(module._globals[literal]);
              this._asm.Bytes(literal.Bytes!);
              module._placedLiterals.Add(literal);
            }
        }
      }

      private static bool IsByteAlu(IrBinary binary)
        => binary.Op is IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor
          && binary.Type.IsInteger && SizeOf(binary.Type) == 1;

      /// <summary>One straight-line use can consume the producer without going through its frame.</summary>
      private bool TryKeep(IrBinary producer, IrBinary consumer) {
        if (function.HasErrorHandler || !IsByteAlu(producer) || producer.Users.Count != 1
            || producer.Users[0] != consumer || !this.Stored(consumer))
          return false;
        var residency = IsByteAlu(consumer) && consumer.Lhs == producer && consumer.Rhs != producer
          ? Residency.A
          : consumer.Op is IrBinaryOp.Shl or IrBinaryOp.LShr or IrBinaryOp.AShr
            && consumer.Rhs == producer && consumer.Lhs != producer ? Residency.X : Residency.Frame;
        if (residency == Residency.Frame)
          return false;

        this.LowerBinary(producer, residency);
        this._resident = producer;
        this._residency = residency;
        this.LowerBinary(consumer);
        this._resident = null;
        this._residency = Residency.Frame;
        return true;
      }

      private M6502Label Local(string what) => this._asm.NewLabel($"{function.Name}.{what}{this._local++}");

      /// <summary>
      /// Every local the program declared starts at zero on each entry, as PowerBASIC's frame does. A
      /// frame here is a fixed overlay rather than fresh stack, so without this a SUB read the values
      /// its previous call left - or those of another procedure sharing the overlay. A string handle
      /// is not among them: the lowering already stores its empty value.
      /// </summary>
      private void ZeroSourceVariables() {
        foreach (var alloca in function.Blocks.SelectMany(block => block.Instructions).OfType<IrAlloca>()) {
          if (!alloca.IsSourceVariable || !this._frame.Holds(alloca))
            continue;
          var bytes = SizeOf(alloca.Allocated) * alloca.Count;
          var address = this._frame.AddressOf(alloca);
          this._asm.Immediate(Lda, 0);
          if (bytes <= 16) {
            for (var i = 0; i < bytes; ++i)
              this._asm.Memory(Sta, address.Plus(i));
            continue;
          }
          // a larger block through Zp.Ptr: whole pages counted in X, then the rest
          this._asm.ImmediateLow(Lda, address);
          this._asm.Memory(Sta, Zp.Ptr);
          this._asm.ImmediateHigh(Lda, address);
          this._asm.Memory(Sta, Zp.Ptr.Plus(1));
          this._asm.Immediate(Lda, 0);
          this._asm.Emit(Tay);
          if (bytes >= 256) {
            var page = this.Local("zeroPage");
            this._asm.Immediate(Ldx, bytes >> 8);
            this._asm.Bind(page);
            this._asm.IndirectY(Sta, Zp.Ptr);
            this._asm.Emit(Iny);
            this._asm.Branch(Bne, page);
            this._asm.Memory(Inc, Zp.Ptr.Plus(1));
            this._asm.Emit(Dex);
            this._asm.Branch(Bne, page);
          }
          if ((bytes & 0xFF) != 0) {
            var rest = this.Local("zeroRest");
            this._asm.Immediate(Ldx, bytes & 0xFF);
            this._asm.Bind(rest);
            this._asm.IndirectY(Sta, Zp.Ptr);
            this._asm.Emit(Iny);
            this._asm.Emit(Dex);
            this._asm.Branch(Bne, rest);
          }
        }
      }

      // --- operands --------------------------------------------------------------------------

      private Operand Of(IrValue value) {
        if (value == this._resident)
          return new RegisterOperand(this._residency);
        switch (value) {
          case IrConstantInt constant:
            // an i1 is 0 or 1 in a register whatever sign its constant was written with: `true` as -1
            // would make `xor %flag, true` 0xFE, which a byte test still reads as true
            return new ConstantOperand(constant.Type.IsBool ? constant.Value & 1 : constant.Value);
          case IrNullPtr or IrUndef:
            return new ConstantOperand(0);
          // TRY's handler triple is ON ERROR's own state
          case IrGlobalVariable { Name: "rt_onerr" }:
            return new AddressOperand(module._errorHandler);
          case IrGlobalVariable { Name: "rt_onerr_bp" }:
            return new AddressOperand(module._errorSoftStack);
          case IrGlobalVariable { Name: "rt_onerr_sp" }:
            return new AddressOperand(module._errorStack);
          // ...and so is the statement a procedure keeps for its caller (#965)
          case IrGlobalVariable { Name: "rt_resume" }:
            return new AddressOperand(module._statementStart);
          case IrGlobalVariable { Name: "rt_resumenext" }:
            return new AddressOperand(module._statementNext);
          case IrGlobalVariable { Name: "rt_resume_bp" }:
            return new AddressOperand(module._statementSoftStack);
          case IrGlobalVariable { Name: "rt_resume_sp" }:
            return new AddressOperand(module._statementStack);
          case IrGlobalVariable global:
            return new AddressOperand(module._globals[global]);
          case IrAlloca alloca:
            return new AddressOperand(this._frame.AddressOf(alloca));
          case IrGep gep when this.FoldedAddress(gep) is { } folded:
            return new AddressOperand(folded);
          case IrBlockAddress address when this._blocks.TryGetValue(address.Block, out var label):
            return new AddressOperand(label);
          case IrFunction:
            throw Decline($"'{function.Name}' takes a procedure's address, which has no 6502 lowering yet");
          case IrConstantFloat constant:
            return new MemoryOperand(module.Constant(constant));
          default:
            if (this._frame.Holds(value))
              return new MemoryOperand(this._frame.AddressOf(value));
            throw Decline($"'{function.Name}' uses a {value.GetType().Name}, which has no 6502 lowering");
        }
      }

      /// <summary>A GEP whose base and offset are known at assembly time is an address, not a computation.</summary>
      private M6502Address? FoldedAddress(IrGep gep) {
        if (this.Of(gep.BasePtr) is not AddressOperand { Address: var address } || gep.ByteOffset is not IrConstantInt offset)
          return null;
        return address.Plus(checked((int)(offset.Value * Scale(gep))));
      }

      private static int Scale(IrGep gep) => gep.ElementType is { } element ? SizeOf(element) : 1;

      /// <summary><c>op</c> with byte <paramref name="k"/> of an operand <paramref name="size"/> bytes wide.</summary>
      private void WithByte(M6502Op op, Operand operand, int k, int size) {
        switch (operand) {
          case RegisterOperand register when op == Lda && k == 0:
            if (register.Location == Residency.X)
              this._asm.Emit(Txa);
            break;
          case RegisterOperand:
            throw new InvalidOperationException("the resident byte must be consumed through A");
          case ConstantOperand constant:
            this._asm.Immediate(op, k < 8 ? (int)((constant.Value >> (8 * k)) & 0xFF) : 0);
            break;
          case MemoryOperand memory when k < size:
            this._asm.Memory(op, memory.Address.Plus(k));
            break;
          case MemoryOperand:
            this._asm.Immediate(op, 0);
            break;
          case AddressOperand address when k == 0:
            this._asm.ImmediateLow(op, address.Address);
            break;
          case AddressOperand address when k == 1:
            this._asm.ImmediateHigh(op, address.Address);
            break;
          case AddressOperand:
            this._asm.Immediate(op, 0);
            break;
        }
      }

      private M6502Address Destination(IrValue value) => this._frame.AddressOf(value);

      private bool Stored(IrInstruction instruction) => this._frame.Holds(instruction);

      /// <summary>Copies <paramref name="bytes"/> bytes of a value, zero- or sign-extending it past its own width.</summary>
      private void Copy(Operand source, int sourceSize, M6502Address destination, int bytes, bool signed = false) {
        var direct = Math.Min(sourceSize, bytes);
        // a cast sharing its source's cell (O0408) finds its bytes already in place
        var inPlace = source is MemoryOperand { Address: var from } && from == destination;
        for (var k = inPlace ? direct : 0; k < direct; ++k) {
          this.WithByte(Lda, source, k, sourceSize);
          this._asm.Memory(Sta, destination.Plus(k));
        }
        if (bytes > direct)
          this.Fill(destination.Plus(direct), bytes - direct, signed ? (source, sourceSize) : null);
      }

      /// <summary>Fills with zeros, or with the sign of <paramref name="signOf"/>.</summary>
      private void Fill(M6502Address destination, int bytes, (Operand Operand, int Size)? signOf) {
        if (signOf is { } sign) {
          this.WithByte(Lda, sign.Operand, sign.Size - 1, sign.Size);
          this._asm.EmitAccumulator(Asl);
          this._asm.Immediate(Lda, 0);
          this._asm.Immediate(Adc, 0xFF);
          this._asm.Immediate(Eor, 0xFF);
        } else {
          this._asm.Immediate(Lda, 0);
        }
        for (var k = 0; k < bytes; ++k)
          this._asm.Memory(Sta, destination.Plus(k));
      }

      // --- instructions ------------------------------------------------------------------------

      private void Lower(IrBasicBlock block, IrInstruction instruction) {
        switch (instruction) {
          case IrPhi or IrAlloca:
            return;
          case IrFNeg neg when this.Stored(neg): this.LowerNegation(neg); return;
          case IrBinary binary when this._paired.Contains(binary): return;
          case IrBinary binary when this.Stored(binary): this.LowerBinary(binary); return;
          case IrCmp compare when this.Stored(compare): this.LowerCompare(compare); return;
          case IrCast cast when this.Stored(cast): this.LowerCast(cast); return;
          case IrSelect select when this.Stored(select): this.LowerSelect(select); return;
          case IrGep gep when this.Stored(gep): this.LowerGep(gep); return;
          case IrBinary or IrFNeg or IrCmp or IrCast or IrSelect or IrGep:
            return;
          case IrLoad load: this.LowerLoad(load); return;
          case IrStore store: this.LowerStore(store); return;
          case IrCall call: this.LowerCall(call); return;
          case IrRet ret: this.LowerReturn(ret); return;
          case IrBr branch:
            this.Edge(block, branch.Target);
            this.JumpUnlessNext(branch.Target);
            return;
          case IrCondBr branch: this.LowerConditionalBranch(block, branch); return;
          case IrSwitch @switch: this.LowerSwitch(block, @switch); return;
          case IrUnreachable unreachable when IrRaise.FollowsRaise(unreachable):
            return;
          case IrUnreachable:
            this.RaiseError(51);
            return;
          default:
            throw Decline($"'{function.Name}' uses {instruction.GetType().Name}, which has no 6502 lowering yet");
        }
      }

      private void LowerNegation(IrFNeg neg) {
        var size = SizeOf(neg.Type);
        var source = this.Of(neg.Value);
        var destination = this.Destination(neg);
        for (var index = 0; index < size; ++index) {
          this.WithByte(Lda, source, index, size);
          if (index == size - 1)
            this._asm.Immediate(Eor, 0x80);
          this._asm.Memory(Sta, destination.Plus(index));
        }
      }

      private sealed record RegisterOperand(Residency Location) : Operand;

      private void StoreBinaryByte(M6502Address destination, Residency residency) {
        if (residency == Residency.Frame)
          this._asm.Memory(Sta, destination);
        else if (residency == Residency.X)
          this._asm.Emit(Tax);
      }

      private void LowerBinary(IrBinary binary) => this.LowerBinary(binary, Residency.Frame);

      private void LowerBinary(IrBinary binary, Residency residency) {
        if (binary.IsFloatOp) {
          this.Unpack(binary.Lhs, intoB: false);
          this.Unpack(binary.Rhs, intoB: true);
          this._asm.Call(this._runtime.Routine(binary.Op switch {
            IrBinaryOp.FAdd => M6502Routine.FloatAdd,
            IrBinaryOp.FSub => M6502Routine.FloatSubtract,
            IrBinaryOp.FMul => M6502Routine.FloatMultiply,
            _ => M6502Routine.FloatDivide,
          }));
          this.Pack(binary.Type, this.Destination(binary));
          return;
        }
        var size = SizeOf(binary.Type);
        var lhs = this.Of(binary.Lhs);
        var rhs = this.Of(binary.Rhs);
        var destination = this.Destination(binary);
        switch (binary.Op) {
          case IrBinaryOp.Add or IrBinaryOp.Sub:
            this._asm.Emit(binary.Op == IrBinaryOp.Add ? Clc : Sec);
            for (var k = 0; k < size; ++k) {
              this.WithByte(Lda, lhs, k, size);
              this.WithByte(binary.Op == IrBinaryOp.Add ? Adc : Sbc, rhs, k, size);
              this.StoreBinaryByte(destination.Plus(k), residency);
            }
            return;
          case IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor:
            var op = binary.Op switch { IrBinaryOp.And => M6502Op.And, IrBinaryOp.Or => Ora, _ => Eor };
            for (var k = 0; k < size; ++k) {
              this.WithByte(Lda, lhs, k, size);
              this.WithByte(op, rhs, k, size);
              this.StoreBinaryByte(destination.Plus(k), residency);
            }
            return;
          case IrBinaryOp.Mul:
            this.Arithmetic(lhs, rhs, size, signed: false,
              size switch { <= 2 => M6502Routine.Multiply16, 4 => M6502Routine.Multiply32, _ => M6502Routine.Multiply64 },
              Zp.Ret, destination);
            return;
          case IrBinaryOp.SDiv or IrBinaryOp.SRem or IrBinaryOp.UDiv or IrBinaryOp.URem:
            var signed = binary.Op is IrBinaryOp.SDiv or IrBinaryOp.SRem;
            var routine = (signed, size) switch {
              (true, <= 2) => M6502Routine.SignedDivide16,
              (true, 4) => M6502Routine.SignedDivide32,
              (true, _) => M6502Routine.SignedDivide64,
              (false, <= 2) => M6502Routine.UnsignedDivide16,
              (false, 4) => M6502Routine.UnsignedDivide32,
              _ => M6502Routine.UnsignedDivide64,
            };
            var quotient = binary.Op is IrBinaryOp.SDiv or IrBinaryOp.UDiv;
            this.Arithmetic(lhs, rhs, size, signed, routine, quotient ? Zp.Arg : Zp.Temp, destination);
            // one divide answers both n \ d and n MOD d: a partner later in the block is stored now
            if (IrDivRem.PartnerOf(binary) is { } other && this.Stored(other)) {
              this.Copy(new MemoryOperand(quotient ? Zp.Temp : Zp.Arg), size, this.Destination(other), size);
              this._paired.Add(other);
            }
            return;
          case IrBinaryOp.Shl or IrBinaryOp.LShr or IrBinaryOp.AShr:
            this.Shift(binary.Op, lhs, rhs, SizeOf(binary.Rhs.Type), size, destination);
            return;
          default:
            throw Decline($"{binary.Op} has no 6502 lowering yet");
        }
      }

      /// <summary>A runtime multiply or divide: operands widened into Arg and ArgB, the result copied back.</summary>
      private void Arithmetic(Operand lhs, Operand rhs, int size, bool signed, M6502Routine routine,
          M6502Address result, M6502Address destination) {
        var width = size <= 2 ? 2 : size <= 4 ? 4 : 8;
        this.Copy(lhs, size, Zp.Arg, width, signed);
        this.Copy(rhs, size, Zp.ArgB, width, signed);
        this._asm.Call(this._runtime.Routine(routine));
        this.Copy(new MemoryOperand(result), size, destination, size);
      }

      private void Shift(IrBinaryOp op, Operand value, Operand count, int countSize, int size, M6502Address destination) {
        if (count is ConstantOperand { Value: var constant }) {
          if (constant >= size * 8) {
            this.Fill(destination, size, op == IrBinaryOp.AShr ? (value, size) : null);
            return;
          }
          var bytes = (int)constant / 8;
          if (op == IrBinaryOp.Shl) {
            for (var k = size - 1; k >= bytes; --k) {
              this.WithByte(Lda, value, k - bytes, size);
              this._asm.Memory(Sta, destination.Plus(k));
            }
            if (bytes > 0)
              this.Fill(destination, bytes, null);
          } else {
            for (var k = 0; k < size - bytes; ++k) {
              this.WithByte(Lda, value, k + bytes, size);
              this._asm.Memory(Sta, destination.Plus(k));
            }
            if (bytes > 0)
              this.Fill(destination.Plus(size - bytes), bytes, op == IrBinaryOp.AShr ? (value, size) : null);
          }
          for (var bit = 0; bit < constant % 8; ++bit)
            this.ShiftOnce(op, destination, size);
          return;
        }
        if (count is not (MemoryOperand or ConstantOperand or RegisterOperand))
          throw Decline("a shift by an address has no meaning");
        this.Copy(value, size, destination, size);
        var loop = this.Local("shift");
        var done = this.Local("shifted");
        this.WithByte(Lda, count, 0, countSize);
        if (count is not RegisterOperand { Location: Residency.X })
          this._asm.Emit(Tax);
        this._asm.Branch(Beq, done);
        this._asm.Bind(loop);
        this.ShiftOnce(op, destination, size);
        this._asm.Emit(Dex);
        this._asm.Branch(Bne, loop);
        this._asm.Bind(done);
      }

      private void ShiftOnce(IrBinaryOp op, M6502Address cell, int size) {
        switch (op) {
          case IrBinaryOp.Shl:
            this._asm.Memory(Asl, cell);
            for (var k = 1; k < size; ++k)
              this._asm.Memory(Rol, cell.Plus(k));
            return;
          case IrBinaryOp.LShr:
            this._asm.Memory(Lsr, cell.Plus(size - 1));
            break;
          default:
            this._asm.Memory(Lda, cell.Plus(size - 1));
            this._asm.EmitAccumulator(Asl);
            this._asm.Memory(Ror, cell.Plus(size - 1));
            break;
        }
        for (var k = size - 2; k >= 0; --k)
          this._asm.Memory(Ror, cell.Plus(k));
      }

      private void LowerCompare(IrCmp compare) {
        var holds = this.Local("true");
        this.BranchIf(compare, holds);
        this._asm.Immediate(Lda, 0);
        // BIT absolute's opcode swallows the LDA #1 after it as its operand - a read of the stack page
        // that changes nothing - so the false path steps over it in one byte rather than a jump's three
        this._asm.Bytes([0x2C]);
        this._asm.Bind(holds);
        this._asm.Immediate(Lda, 1);
        this._asm.Memory(Sta, this.Destination(compare));
      }

      /// <summary>Jumps to <paramref name="target"/> when the comparison holds; falls through when it does not.</summary>
      private void BranchIf(IrCmp compare, M6502Label target, bool unless = false) {
        var predicate = unless ? Negated(compare.Pred) : compare.Pred;
        if (compare.Lhs.Type.IsFloat) {
          // FloatCompare answers $FF, 0 or 1 in A for less, equal and greater
          this.Unpack(compare.Lhs, intoB: false);
          this.Unpack(compare.Rhs, intoB: true);
          this._asm.Call(this._runtime.Routine(M6502Routine.FloatCompare));
          var (answer, holdsWhenEqual) = predicate switch {
            IrCmpPred.Foeq => (0, true),
            IrCmpPred.Fone => (0, false),
            IrCmpPred.Folt => (0xFF, true),
            IrCmpPred.Foge => (0xFF, false),
            IrCmpPred.Fogt => (1, true),
            IrCmpPred.Fole => (1, false),
            _ => throw Decline($"{compare.Pred} compares integers, not floats"),
          };
          this._asm.Immediate(Cmp, answer);
          this._asm.Branch(holdsWhenEqual ? Beq : Bne, target);
          return;
        }
        var size = SizeOf(compare.Lhs.Type);
        var (lhs, rhs) = (this.Of(compare.Lhs), this.Of(compare.Rhs));
        switch (predicate) {
          case IrCmpPred.Eq: {
            var differs = this.Local("differs");
            for (var k = 0; k < size; ++k) {
              this.WithByte(Lda, lhs, k, size);
              this.WithByte(Cmp, rhs, k, size);
              if (k < size - 1)
                this._asm.Branch(Bne, differs);
              else
                this._asm.Branch(Beq, target);
            }
            this._asm.Bind(differs);
            return;
          }
          case IrCmpPred.Ne:
            for (var k = 0; k < size; ++k) {
              this.WithByte(Lda, lhs, k, size);
              this.WithByte(Cmp, rhs, k, size);
              this._asm.Branch(Bne, target);
            }
            return;
          case IrCmpPred.Ult: this.Subtract(lhs, rhs, size); this._asm.Branch(Bcc, target); return;
          case IrCmpPred.Uge: this.Subtract(lhs, rhs, size); this._asm.Branch(Bcs, target); return;
          case IrCmpPred.Ugt: this.Subtract(rhs, lhs, size); this._asm.Branch(Bcc, target); return;
          case IrCmpPred.Ule: this.Subtract(rhs, lhs, size); this._asm.Branch(Bcs, target); return;
          case IrCmpPred.Slt: this.SignedLess(lhs, rhs, size); this._asm.Branch(Bmi, target); return;
          case IrCmpPred.Sge: this.SignedLess(lhs, rhs, size); this._asm.Branch(Bpl, target); return;
          case IrCmpPred.Sgt: this.SignedLess(rhs, lhs, size); this._asm.Branch(Bmi, target); return;
          case IrCmpPred.Sle: this.SignedLess(rhs, lhs, size); this._asm.Branch(Bpl, target); return;
          default:
            throw Decline("floating point has no 6502 lowering yet");
        }
      }

      /// <summary>
      /// The predicate that holds exactly when <paramref name="predicate"/> does not. The soft float
      /// has no NaN, so an ordered comparison's complement is the ordered opposite.
      /// </summary>
      private static IrCmpPred Negated(IrCmpPred predicate) => predicate switch {
        IrCmpPred.Eq => IrCmpPred.Ne, IrCmpPred.Ne => IrCmpPred.Eq,
        IrCmpPred.Ult => IrCmpPred.Uge, IrCmpPred.Uge => IrCmpPred.Ult,
        IrCmpPred.Ugt => IrCmpPred.Ule, IrCmpPred.Ule => IrCmpPred.Ugt,
        IrCmpPred.Slt => IrCmpPred.Sge, IrCmpPred.Sge => IrCmpPred.Slt,
        IrCmpPred.Sgt => IrCmpPred.Sle, IrCmpPred.Sle => IrCmpPred.Sgt,
        IrCmpPred.Foeq => IrCmpPred.Fone, IrCmpPred.Fone => IrCmpPred.Foeq,
        IrCmpPred.Folt => IrCmpPred.Foge, IrCmpPred.Foge => IrCmpPred.Folt,
        IrCmpPred.Fogt => IrCmpPred.Fole, IrCmpPred.Fole => IrCmpPred.Fogt,
        _ => throw new ArgumentOutOfRangeException(nameof(predicate)),
      };

      /// <summary>
      /// <c>a - b</c> for its flags: carry clear exactly when <c>a &lt; b</c> unsigned. The low byte
      /// is a <c>CMP</c>, which needs no <c>SEC</c> - but a <c>CMP</c> leaves V alone, so a signed
      /// comparison asks for <c>SBC</c> throughout.
      /// </summary>
      private void Subtract(Operand a, Operand b, int size, bool forOverflow = false) {
        if (forOverflow)
          this._asm.Emit(Sec);
        for (var k = 0; k < size; ++k) {
          this.WithByte(Lda, a, k, size);
          this.WithByte(k == 0 && !forOverflow ? Cmp : Sbc, b, k, size);
        }
      }

      /// <summary><c>a - b</c>, then N set exactly when <c>a &lt; b</c> signed: N xor V of the top byte.</summary>
      private void SignedLess(Operand a, Operand b, int size) {
        this.Subtract(a, b, size, forOverflow: true);
        var noOverflow = this.Local("noOverflow");
        this._asm.Branch(Bvc, noOverflow);
        this._asm.Immediate(Eor, 0x80);
        this._asm.Bind(noOverflow);
      }

      private void LowerCast(IrCast cast) {
        var source = this.Of(cast.Value);
        var sourceSize = SizeOf(cast.Value.Type);
        var size = SizeOf(cast.Type);
        var destination = this.Destination(cast);
        switch (cast.Op) {
          case IrCastOp.FPExt or IrCastOp.FPTrunc:
            this.Unpack(cast.Value, intoB: false);
            this.Pack(cast.Type, destination);
            return;
          case IrCastOp.SIToFP or IrCastOp.UIToFP:
            this.Copy(source, sourceSize, Zp.Arg, 8, signed: cast.Op == IrCastOp.SIToFP);
            this._asm.Call(this._runtime.Routine(cast.Op == IrCastOp.SIToFP ? M6502Routine.FloatFromSigned : M6502Routine.FloatFromUnsigned));
            this.Pack(cast.Type, destination);
            return;
          // PB's rounding conversions are the x87's FISTP into a signed LONG - a QUAD for a DWORD or a
          // QUAD target - keeping the low bytes, so BYTE 200 + 100 wraps to 44 as it does on DOS
          case IrCastOp.FPToSIRound or IrCastOp.FPToUIRound when size < 8: {
            var staged = size == 4 && cast.Op == IrCastOp.FPToUIRound ? 8 : 4;
            this.Unpack(cast.Value, intoB: false);
            this._asm.Immediate(Ldx, staged);
            this._asm.Call(this._runtime.Routine(M6502Routine.FloatToSignedRound));
            this.Copy(new MemoryOperand(Zp.Ret), size, destination, size);
            return;
          }
          case IrCastOp.FPToSI or IrCastOp.FPToUI or IrCastOp.FPToSIRound or IrCastOp.FPToUIRound:
            this.Unpack(cast.Value, intoB: false);
            this._asm.Immediate(Ldx, size);
            this._asm.Call(this._runtime.Routine(cast.Op switch {
              IrCastOp.FPToSI => M6502Routine.FloatToSignedTruncate,
              IrCastOp.FPToSIRound => M6502Routine.FloatToSignedRound,
              IrCastOp.FPToUI => M6502Routine.FloatToUnsignedTruncate,
              _ => M6502Routine.FloatToUnsignedRound,
            }));
            this.Copy(new MemoryOperand(Zp.Ret), size, destination, size);
            return;
          case IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.PtrToInt or IrCastOp.IntToPtr or IrCastOp.BitCast:
            this.Copy(source, sourceSize, destination, size);
            return;
          case IrCastOp.SExt when cast.Value.Type.IsBool:
            // true is all ones
            this._asm.Immediate(Lda, 0);
            this._asm.Emit(Sec);
            this.WithByte(Sbc, source, 0, sourceSize);
            for (var k = 0; k < size; ++k)
              this._asm.Memory(Sta, destination.Plus(k));
            return;
          case IrCastOp.SExt:
            this.Copy(source, sourceSize, destination, size, signed: true);
            return;
          default:
            throw Decline($"the {cast.Op} conversion has no 6502 lowering yet");
        }
      }

      private static M6502FloatFormat FormatOf(IrType type) => type.Bits switch {
        32 => M6502FloatFormat.Single,
        64 => M6502FloatFormat.Double,
        _ => M6502FloatFormat.Extended,
      };

      /// <summary>Points <c>Ptr</c> at a float and unpacks it into accumulator A or B.</summary>
      private void Unpack(IrValue value, bool intoB) {
        if (this.Of(value) is not MemoryOperand { Address: var address })
          throw Decline($"a float in '{function.Name}' ({value.GetType().Name}) is not in memory");
        this.Copy(new AddressOperand(address), 2, Zp.Ptr, 2);
        this._asm.Call(this._runtime.Routine(Mos6502Runtime.Unpack(FormatOf(value.Type), intoB)));
      }

      /// <summary>Rounds accumulator A into <paramref name="destination"/> in <paramref name="type"/>'s format.</summary>
      private void Pack(IrType type, M6502Address destination) {
        this.Copy(new AddressOperand(destination), 2, Zp.Ptr, 2);
        this._asm.Call(this._runtime.Routine(Mos6502Runtime.Pack(FormatOf(type))));
      }

      private void LowerSelect(IrSelect select) {
        var size = SizeOf(select.Type);
        var destination = this.Destination(select);
        var otherwise = this.Local("otherwise");
        var done = this.Local("selected");
        this.WithByte(Lda, this.Of(select.Condition), 0, 1);
        this._asm.Branch(Beq, otherwise);
        this.Copy(this.Of(select.IfTrue), size, destination, size);
        this._asm.Jump(done);
        this._asm.Bind(otherwise);
        this.Copy(this.Of(select.IfFalse), size, destination, size);
        this._asm.Bind(done);
      }

      private void LowerGep(IrGep gep) {
        var destination = this.Destination(gep);
        var offsetSize = SizeOf(gep.ByteOffset.Type);
        this.Copy(this.Of(gep.ByteOffset), offsetSize, destination, 2, signed: true);
        var scale = Scale(gep);
        if (scale != 1 && (scale & (scale - 1)) == 0) {
          for (var bit = scale; bit > 1; bit >>= 1)
            this.ShiftOnce(IrBinaryOp.Shl, destination, 2);
        } else if (scale != 1) {
          this.Copy(new MemoryOperand(destination), 2, Zp.Arg, 2);
          this.Copy(new ConstantOperand(scale), 2, Zp.ArgB, 2);
          this._asm.Call(this._runtime.Routine(M6502Routine.Multiply16));
          this.Copy(new MemoryOperand(Zp.Ret), 2, destination, 2);
        }
        var basePointer = this.Of(gep.BasePtr);
        this._asm.Emit(Clc);
        for (var k = 0; k < 2; ++k) {
          this._asm.Memory(Lda, destination.Plus(k));
          this.WithByte(Adc, basePointer, k, 2);
          this._asm.Memory(Sta, destination.Plus(k));
        }
      }

      /// <summary>Where a load or store goes: a fixed address, or through <see cref="Zp.Ptr"/>.</summary>
      private M6502Address? Target(IrValue pointer) {
        if (pointer is IrFarPtr)
          throw Decline("a segment:offset address (DIM AT, DEF SEG) has no 6502 meaning");
        switch (this.Of(pointer)) {
          case AddressOperand address:
            return address.Address;
          case ConstantOperand constant:
            return M6502Address.Absolute((int)(constant.Value & 0xFFFF));
          case var computed:
            this.Copy(computed, 2, Zp.Ptr, 2);
            return null;
        }
      }

      private void LowerLoad(IrLoad load) {
        if (!this.Stored(load))
          return;
        var size = SizeOf(load.Type);
        var target = this.Target(load.Pointer);
        var destination = this.Destination(load);
        for (var k = 0; k < size; ++k) {
          if (target is { } fixedAddress) {
            this._asm.Memory(Lda, fixedAddress.Plus(k));
          } else {
            this._asm.Immediate(Ldy, k);
            this._asm.IndirectY(Lda, Zp.Ptr);
          }
          this._asm.Memory(Sta, destination.Plus(k));
        }
      }

      private void LowerStore(IrStore store) {
        var size = SizeOf(store.Value.Type);
        var value = this.Of(store.Value);
        var target = this.Target(store.Pointer);
        for (var k = 0; k < size; ++k) {
          this.WithByte(Lda, value, k, size);
          if (target is { } fixedAddress) {
            this._asm.Memory(Sta, fixedAddress.Plus(k));
          } else {
            this._asm.Immediate(Ldy, k);
            this._asm.IndirectY(Sta, Zp.Ptr);
          }
        }
      }

      private void LowerCall(IrCall call) {
        module.CountProfile(call);
        if (call.Callee is not IrFunction callee)
          throw Decline($"'{function.Name}' calls through a pointer, which has no 6502 lowering yet");
        if (call.Convention == IrCallConvention.BasicClosure)
          throw Decline("delegates have no 6502 lowering yet");
        if (callee.IsDeclaration) {
          this.CallRuntime(call, callee);
          return;
        }
        if (callee.Name == PortableRuntime.NativeCopy) {
          // (dst, src, n) onto CopyMemory's (Ptr2, Ptr, Temp)
          var args = call.Args.ToList();
          this.Copy(this.Of(args[0]), 2, Zp.Ptr2, 2);
          this.Copy(this.Of(args[1]), 2, Zp.Ptr, 2);
          this.Copy(this.Of(args[2]), 4, Zp.Temp, 2);
          this._asm.Call(this._runtime.Routine(M6502Routine.CopyMemory));
          return;
        }

        var reenters = module.Reenters(function, callee);
        if (reenters)
          this.MoveFrame(M6502Routine.SaveFrame);
        var arguments = call.Args.ToList();
        var calleeFrame = module._frames[callee];
        if (reenters) {
          // the arguments may read the very parameter cells they are about to overwrite: stage them
          var offset = 0;
          foreach (var argument in arguments) {
            var size = SizeOf(argument.Type);
            this.Copy(this.Of(argument), size, new M6502Address(module._staging, offset), size);
            offset += size;
          }
          offset = 0;
          for (var i = 0; i < arguments.Count; ++i) {
            var size = SizeOf(arguments[i].Type);
            this.Copy(new MemoryOperand(new M6502Address(module._staging, offset)), size,
              calleeFrame.AddressOf(callee.Parameters[i]), size);
            offset += size;
          }
        } else {
          for (var i = 0; i < arguments.Count; ++i) {
            var size = SizeOf(arguments[i].Type);
            this.Copy(this.Of(arguments[i]), size, calleeFrame.AddressOf(callee.Parameters[i]), size);
          }
        }
        this._asm.Call(module._entries[callee]);
        if (reenters)
          this.MoveFrame(M6502Routine.RestoreFrame);
        if (this.Stored(call))
          this.Copy(new MemoryOperand(Zp.Ret), SizeOf(call.Type), this.Destination(call), SizeOf(call.Type));
      }

      private void MoveFrame(M6502Routine routine) {
        this.Copy(new AddressOperand(this._frame.Start), 2, Zp.Arg, 2);
        this.Copy(new ConstantOperand(this._frame.Size), 2, Zp.Arg.Plus(2), 2);
        this._asm.Call(this._runtime.Routine(routine));
      }

      /// <summary>
      /// A call to a declaration: the portable runtime defines everything a program calls, so what is
      /// left are its two system primitives - <c>sys_write</c> through the KERNAL, <c>sys_exit</c>
      /// back to BASIC.
      /// </summary>
      private void CallRuntime(IrCall call, IrFunction callee) {
        if (!module._machine.UsesKernal && callee.Name is
            ("sys_read" or "sys_open" or "sys_close" or "sys_unlink" or "sys_rename" or "sys_dirents" or
             "sys_truncate" or "sys_seek" or "sys_clock" or "sys_cls" or "sys_locate" or "sys_sleep" or "sys_key"))
          throw Decline($"{module._machine.Name}: no lowering for {callee.Name}");
        switch (callee.Name) {
          case "sys_write": {
            // the screen, descriptor 1, is the common case and needs no file routines at all
            var fd = call.Args.ElementAt(0);
            this.Copy(this.Of(call.Args.ElementAt(1)), 2, Zp.Arg, 2);
            this.Copy(this.Of(call.Args.ElementAt(2)), 4, Zp.Arg.Plus(2), 4);
            if (fd is IrConstantInt { Value: 1 } || !module._machine.UsesKernal && fd is IrConstantInt { Value: 2 }) {
              this._asm.Call(this._runtime.Routine(M6502Routine.SystemWrite));
            } else {
              if (!module._machine.UsesKernal)
                throw Decline($"{module._machine.Name}: no lowering for sys_write to a non-console descriptor");
              this.Copy(this.Of(fd), 1, Zp.Arg.Plus(6), 1);
              this._asm.Call(this._runtime.Routine(M6502Routine.FileWrite));
            }
            if (this.Stored(call))
              this.Copy(new MemoryOperand(Zp.Ret), 4, this.Destination(call), SizeOf(call.Type));
            return;
          }
          case "sys_exit":
            this._asm.Jump(this._runtime.Routine(M6502Routine.Exit));
            return;
          case "sys_trap":
            this.Trap(call.Args.ElementAt(0));
            return;
          case "rt_onerr_arm" or "rt_onerr_resume_next" or "rt_onerr_disarm" or "rt_resume_mark"
              when !module._trapsErrors:
            return;
          case "rt_onerr_arm":
            this.Arm(this.Of(call.Args.ElementAt(0)));
            return;
          case "rt_onerr_resume_next":
            this.Arm(new AddressOperand(module._resumeNextStub));
            return;
          case "rt_onerr_disarm":
            this.Copy(new ConstantOperand(0), 2, module._errorHandler, 2);
            this.ClearError();
            return;
          case "rt_resume_mark":
            this.Copy(this.Of(call.Args.ElementAt(0)), 2, module._statementStart, 2);
            this.Copy(this.Of(call.Args.ElementAt(1)), 2, module._statementNext, 2);
            return;
          case "rt_resume_frame":
            this.PublishFrame();
            return;
          case "rt_resume_release":
            this.TakeStacks(module._statementStack, module._statementSoftStack);
            return;
          case "rt_resume_same" or "rt_resume_next":
            this.ClearError();
            if (module._resumesInProcedures)
              module.RestoreFaultedStatement();
            JumpThrough(this._asm, callee.Name == "rt_resume_same" ? module._faultStart : module._faultNext);
            return;
          case "rt_err_clear":
            this.ClearError();
            return;
          // EXIT FAR AT label: where to land, and the stacks to have back when it does
          case "rt_efar_arm":
            this.Copy(this.Of(call.Args.ElementAt(0)), 2, module._exitFarTarget, 2);
            this._asm.Emit(Tsx);
            this._asm.Memory(Stx, module._exitFarStack);
            this.Copy(new MemoryOperand(Zp.SoftStack), 2, module._exitFarSoftStack, 2);
            return;
          // a bare EXIT FAR: every frame between here and there is abandoned at once
          case "rt_efar_go":
            this._asm.Memory(Ldx, module._exitFarStack);
            this._asm.Emit(Txs);
            this.Copy(new MemoryOperand(module._exitFarSoftStack), 2, Zp.SoftStack, 2);
            if (module._resumesInProcedures)
              this.PublishFrame();
            JumpThrough(this._asm, module._exitFarTarget);
            return;
          case "sys_read": {
            var args = call.Args.ToList();
            this.Copy(this.Of(args[0]), SizeOf(args[0].Type), Zp.Arg, 4, signed: true);
            this.Copy(this.Of(args[1]), 2, Zp.Arg.Plus(4), 2);
            this.Copy(this.Of(args[2]), SizeOf(args[2].Type), Zp.Arg.Plus(6), 4, signed: true);
            this._asm.Call(this._runtime.Routine(module.UsesFiles ? M6502Routine.FileRead : M6502Routine.SystemRead));
            if (this.Stored(call))
              this.Copy(new MemoryOperand(Zp.Ret), 4, this.Destination(call), SizeOf(call.Type));
            return;
          }
          case "sys_open" or "sys_close" or "sys_unlink": {
            // a path's address, or a descriptor - a logical file number, which fits a byte
            var args = call.Args.ToList();
            var width = args[0].Type.IsPointer ? 2 : 1;
            this.Copy(this.Of(args[0]), width, Zp.Arg, width);
            if (callee.Name == "sys_open")
              this.Copy(this.Of(args[1]), 1, Zp.Arg.Plus(2), 1);
            this._asm.Call(this._runtime.Routine(callee.Name switch {
              "sys_open" => M6502Routine.FileOpen,
              "sys_close" => M6502Routine.FileClose,
              _ => M6502Routine.FileUnlink,
            }));
            if (this.Stored(call))
              this.Copy(new MemoryOperand(Zp.Ret), 4, this.Destination(call), SizeOf(call.Type));
            return;
          }
          case "sys_rename":
            this.Copy(this.Of(call.Args.ElementAt(0)), 2, Zp.Arg, 2);
            this.Copy(this.Of(call.Args.ElementAt(1)), 2, Zp.Arg.Plus(2), 2);
            this._asm.Call(this._runtime.Routine(M6502Routine.FileRename));
            if (this.Stored(call))
              this.Copy(new MemoryOperand(Zp.Ret), 4, this.Destination(call), SizeOf(call.Type));
            return;
          // the 1541 has one flat directory and no notion of a current one: making, removing or
          // entering a directory is refused, and the current directory is the drive
          // a line of the drive's directory listing as one getdents64 record (Mos6502Runtime.Files.cs)
          case "sys_dirents": {
            var args = call.Args.ToList();
            this.Copy(this.Of(args[0]), 1, Zp.Arg, 1);
            this.Copy(this.Of(args[1]), 2, Zp.Arg.Plus(4), 2);
            this._asm.Call(this._runtime.Routine(M6502Routine.FileDirectoryRead));
            if (this.Stored(call))
              this.Copy(new MemoryOperand(Zp.Ret), 4, this.Destination(call), SizeOf(call.Type));
            return;
          }
          case "sys_truncate":
            this.Copy(this.Of(call.Args.ElementAt(0)), 1, Zp.Arg, 1);
            this.Copy(this.Of(call.Args.ElementAt(1)), 2, Zp.Arg.Plus(2), 2);
            this._asm.Call(this._runtime.Routine(M6502Routine.FileTruncate));
            if (this.Stored(call))
              this.Copy(new MemoryOperand(Zp.Ret), 4, this.Destination(call), SizeOf(call.Type));
            return;
          // the keyboard and the screen are the only console there is, and standard input and output are them
          // $ERROR STACK: a frame's locals go to the soft stack, which raises error 7 itself when it
          // runs out; what is left to watch is the processor's own page of return addresses
          case "sys_stack_low": {
            var low = this.Local("stackLow");
            this._asm.Emit(Tsx);
            this._asm.Immediate(Cpx, 0x40);
            this._asm.Immediate(Lda, 1);
            this._asm.Branch(Bcc, low);
            this._asm.Immediate(Lda, 0);
            this._asm.Bind(low);
            if (this.Stored(call)) {
              this._asm.Memory(Sta, Zp.Temp);
              this.Copy(new MemoryOperand(Zp.Temp), 1, this.Destination(call), SizeOf(call.Type));
            }
            return;
          }
          // a program LOADed and RUN has no command line and no environment
          case "sys_chain_prg":
            // The trampoline loads a C64 PRG and restores the C64 processor port.
            if (module._machine != Mos6502Machine.C64)
              throw Decline($"{module._machine.Name}: no lowering for {callee.Name}");
            this.Copy(this.Of(call.Args.ElementAt(0)), 2, Zp.Arg, 2);
            this._asm.Call(this._runtime.Routine(M6502Routine.ChainPrg));
            if (this.Stored(call))
              this.Copy(new MemoryOperand(Zp.Ret), 4, this.Destination(call), SizeOf(call.Type));
            return;
          case "sys_fork" or "sys_execve" or "sys_wait":
            // No process environment or returning shell on the C64: ENOSYS.
            if (this.Stored(call))
              this.Copy(new ConstantOperand(-38), 4, this.Destination(call), SizeOf(call.Type));
            return;
          case "sys_arg" or "sys_env":
            if (this.Stored(call))
              this.Copy(new ConstantOperand(0), 2, this.Destination(call), SizeOf(call.Type));
            return;
          case "sys_console":
            if (this.Stored(call))
              this.Copy(new ConstantOperand(1), 4, this.Destination(call), SizeOf(call.Type));
            return;
          case "sys_mkdir" or "sys_rmdir" or "sys_chdir" or "sys_getcwd":
            if (this.Stored(call))
              this.Copy(new ConstantOperand(-1), 4, this.Destination(call), SizeOf(call.Type));
            return;
          case "sys_clock":
            this.Copy(this.Of(call.Args.ElementAt(0)), 2, Zp.Ptr2, 2);
            this._asm.Call(this._runtime.Routine(M6502Routine.SystemClock));
            return;
          // the screen editor's own: CHR$(147) clears and homes, PLOT puts the cursor at X = row, Y = column
          case "sys_cls":
            this._asm.Immediate(Lda, 147);
            this._asm.Call(Mos6502Runtime.Chrout);
            return;
          case "sys_locate":
            this.Copy(this.Of(call.Args.ElementAt(0)), 1, Zp.Temp, 1);
            this.Copy(this.Of(call.Args.ElementAt(1)), 1, Zp.Temp.Plus(1), 1);
            this._asm.Memory(Ldx, Zp.Temp);
            this._asm.Emit(Dex);
            this._asm.Memory(Ldy, Zp.Temp.Plus(1));
            this._asm.Emit(Dey);
            this._asm.Emit(Clc);
            this._asm.Call(M6502Address.Absolute(0xFFF0));
            return;
          case "sys_sleep":
            this.Copy(this.Of(call.Args.ElementAt(0)), 4, Zp.Arg, 4);
            this._asm.Call(this._runtime.Routine(M6502Routine.SystemSleep));
            return;
          case "sys_key":
            this.Copy(this.Of(call.Args.ElementAt(0)), 1, Zp.Arg, 1);
            this._asm.Call(this._runtime.Routine(M6502Routine.SystemKey));
            if (this.Stored(call))
              this.Copy(new MemoryOperand(Zp.Ret), 4, this.Destination(call), SizeOf(call.Type));
            return;
          case "sys_seek": {
            // a descriptor, the signed 16-bit seek offset, and whence
            var args = call.Args.ToList();
            this.Copy(this.Of(args[0]), 1, Zp.Arg, 1);
            this.Copy(this.Of(args[1]), 2, Zp.Arg.Plus(2), 2);
            this.Copy(this.Of(args[2]), 1, Zp.Arg.Plus(4), 1);
            this._asm.Call(this._runtime.Routine(M6502Routine.FileSeek));
            if (this.Stored(call))
              this.Copy(new MemoryOperand(Zp.Ret), 4, this.Destination(call), SizeOf(call.Type));
            return;
          }
          default:
            throw Decline(RuntimeAbi.MissingCallee("6502 runtime", callee.Name));
        }
      }

      private void ClearError() {
        if (module.ErrorCode is { } err)
          this.Copy(new ConstantOperand(0), 2, err, 2);
      }

      /// <summary>Arms <paramref name="handler"/> on the stacks as they are now, and clears ERR, as DOS does.</summary>
      private void Arm(Operand handler) {
        this.Copy(handler, 2, module._errorHandler, 2);
        this._asm.Emit(Tsx);
        this._asm.Memory(Stx, module._errorStack);
        this.Copy(new MemoryOperand(Zp.SoftStack), 2, module._errorSoftStack, 2);
        this.ClearError();
      }

      /// <summary>
      /// <c>sys_trap(code)</c>, the portable runtime's first question in <c>rt_error</c>, and the DOS
      /// runtime's <c>rt_raise</c>: ERR gets the code; with no handler armed it falls through and the
      /// error is reported; with one it never returns - the statement that faulted is latched for
      /// RESUME, the armed stacks come back, and the handler runs (a fault inside it enters it again).
      /// </summary>
      private void Trap(IrValue code) {
        if (!module._trapsErrors)
          return;
        var none = this.Local("noHandler");
        if (module.ErrorCode is { } err)
          this.Copy(this.Of(code), 2, err, 2);
        this._asm.Memory(Lda, module._errorHandler);
        this._asm.Memory(Ora, module._errorHandler.Plus(1));
        this._asm.Branch(Beq, none);
        this.LatchFault();
        if (module._resumesInProcedures) {
          // armed with no stack pointer: the handler runs below the frame that failed
          var armed = this.Local("armedStack");
          var entered = this.Local("handlerStack");
          this._asm.Memory(Lda, module._errorStack);
          this._asm.Branch(Bne, armed);
          this.TakeStacks(module._faultStack, module._faultSoftStack);
          this._asm.Jump(entered);
          this._asm.Bind(armed);
          this.TakeStacks(module._errorStack, module._errorSoftStack);
          this._asm.Bind(entered);
          this.PublishFrame();
        } else
          this.TakeStacks(module._errorStack, module._errorSoftStack);
        JumpThrough(this._asm, module._errorHandler);
        this._asm.Bind(none);
      }

      /// <summary>
      /// A procedure that arms a handler promises its caller the caller's handler back: the triple is
      /// saved on entry and restored on every return, as the DOS back end does.
      /// </summary>
      private void PreserveHandler(bool save) {
        if (!this._frame.Holds(this._frame.SavedHandler))
          return;
        var slot = this._frame.AddressOf(this._frame.SavedHandler);
        var offset = 0;
        foreach (var cell in (M6502Label[])[module._errorHandler, module._errorSoftStack, module._errorStack]) {
          if (save)
            this.Copy(new MemoryOperand(cell), 2, slot.Plus(offset), 2);
          else
            this.Copy(new MemoryOperand(slot.Plus(offset)), 2, cell, 2);
          offset += 2;
        }
      }

      /// <summary>The statement that faulted becomes the one RESUME returns to.</summary>
      private void LatchFault() {
        foreach (var (live, latched) in module.StatementCells)
          this.Copy(new MemoryOperand(live), 2, latched, 2);
        if (module.ErrorLine is var (line, errorLine))
          this.Copy(new MemoryOperand(line), 2, errorLine, 2);
      }

      private void TakeStacks(M6502Label stack, M6502Label softStack) {
        this._asm.Memory(Ldx, stack);
        this._asm.Emit(Txs);
        this.Copy(new MemoryOperand(softStack), 2, Zp.SoftStack, 2);
      }

      /// <summary>The stacks the statements that follow run on, for a RESUME to put back (#965).</summary>
      private void PublishFrame() {
        this._asm.Emit(Tsx);
        this._asm.Memory(Stx, module._statementStack);
        this.Copy(new MemoryOperand(Zp.SoftStack), 2, module._statementSoftStack, 2);
      }

      private void RaiseError(int code) {
        this.Copy(new ConstantOperand(code), 4, Zp.Arg, 4);
        this._asm.Jump(this._runtime.Routine(M6502Routine.Error));
      }

      private void LowerReturn(IrRet ret) {
        if (ret.Value is { } value) {
          var size = SizeOf(value.Type);
          this.Copy(this.Of(value), size, Zp.Ret, size);
        }
        this.PreserveHandler(save: false);
        this._asm.Emit(Rts);
      }

      // --- control flow ------------------------------------------------------------------------

      /// <summary>
      /// The phi copies of the edge <paramref name="from"/> → <paramref name="to"/>. They are a
      /// parallel assignment, so when one phi reads another of the same block every source is
      /// staged before any phi is written.
      /// </summary>
      private void Edge(IrBasicBlock from, IrBasicBlock to) {
        module.CountProfile(from, to);
        var phis = to.Phis.ToList();
        if (phis.Count == 0)
          return;
        // the phis take their values all at once: a move goes as soon as no other still waiting reads
        // the phi it writes, and a cycle is broken by parking one phi's old value in the staging area
        var pending = phis.Select(phi => (Phi: phi, Source: (IrValue?)(phi.IncomingFrom(from)
          ?? throw Decline($"a phi in '{function.Name}' has no value for one of its edges")), Parked: (M6502Address?)null))
          .Where(move => move.Source != move.Phi).ToList();
        var parkedBytes = 0;
        while (pending.Count > 0) {
          var ready = pending.FindIndex(move => !pending.Any(other => other.Source == move.Phi));
          if (ready < 0) {
            // every waiting move's phi is still read by another: park the first one's current value
            var blocked = pending[0].Phi;
            var size = SizeOf(blocked.Type);
            var parked = this.Scratch(parkedBytes, size);
            parkedBytes += size;
            this.Copy(this.Of(blocked), size, parked, size);
            pending = pending.Select(move => move.Source == blocked ? (move.Phi, null, parked) : move).ToList();
            continue;
          }
          var (phi, source, parkedAt) = pending[ready];
          pending.RemoveAt(ready);
          var bytes = SizeOf(phi.Type);
          this.Copy(parkedAt is { } at ? new MemoryOperand(at) : this.Of(source!), bytes, this.Destination(phi), bytes);
        }
      }

      /// <summary>Staging for a parallel copy, in the shared staging area, which grows to fit.</summary>
      private M6502Address Scratch(int offset, int size) {
        module._stagingBytes = Math.Max(module._stagingBytes, offset + size);
        return new(module._staging, offset);
      }

      private void JumpUnlessNext(IrBasicBlock target) {
        if (target != this._next)
          this._asm.Jump(this._blocks[target]);
      }

      /// <summary>The label to branch to for the edge to <paramref name="to"/>: the block, or a stub doing its phi copies.</summary>
      private M6502Label EdgeLabel(IrBasicBlock from, IrBasicBlock to, List<(M6502Label Stub, IrBasicBlock Target)> stubs) {
        if (!to.Phis.Any() && !module.HasProfileEdge(from, to))
          return this._blocks[to];
        var stub = this.Local("edge");
        stubs.Add((stub, to));
        return stub;
      }

      private void EmitStubs(IrBasicBlock from, List<(M6502Label Stub, IrBasicBlock Target)> stubs) {
        foreach (var (stub, target) in stubs) {
          this._asm.Bind(stub);
          this.Edge(from, target);
          this._asm.Jump(this._blocks[target]);
        }
      }

      private void LowerConditionalBranch(IrBasicBlock block, IrCondBr branch) {
        var stubs = new List<(M6502Label, IrBasicBlock)>();
        // when the true successor comes next, branch on the condition's complement to the false one
        // and fall through: one branch rather than a branch over a jump
        var unless = this._next == branch.IfTrue && branch.IfFalse != branch.IfTrue;
        var (taken, fallen) = unless ? (branch.IfFalse, branch.IfTrue) : (branch.IfTrue, branch.IfFalse);
        var target = this.EdgeLabel(block, taken, stubs);
        if (branch.Condition is IrCmp compare && compare.Parent == block && compare.Users.Count == 1
            && block.Instructions[^2] == compare) {
          this.BranchIf(compare, target, unless);
        } else {
          this.WithByte(Lda, this.Of(branch.Condition), 0, 1);
          this._asm.Branch(unless ? Beq : Bne, target);
        }
        this.Edge(block, fallen);
        if (stubs.Count == 0)
          this.JumpUnlessNext(fallen);
        else
          this._asm.Jump(this._blocks[fallen]);
        this.EmitStubs(block, stubs);
      }

      private void LowerSwitch(IrBasicBlock block, IrSwitch @switch) {
        var stubs = new List<(M6502Label, IrBasicBlock)>();
        var size = SizeOf(@switch.Condition.Type);
        var condition = this.Of(@switch.Condition);
        foreach (var (first, last, target) in @switch.CaseRuns()) {
          var label = this.EdgeLabel(block, target, stubs);
          var differs = this.Local("case");
          if (first == last)
            for (var k = 0; k < size; ++k) {
              this.WithByte(Lda, condition, k, size);
              this._asm.Immediate(Cmp, (int)((first >> (8 * k)) & 0xFF));
              if (k < size - 1)
                this._asm.Branch(Bne, differs);
              else
                this._asm.Branch(Beq, label);
            }
          else {
            // unsigned: not below the first, and below the one after the last, which -1 has none of
            this.Subtract(condition, new ConstantOperand(first), size);
            if (last == -1)
              this._asm.Branch(Bcs, label);
            else {
              this._asm.Branch(Bcc, differs);
              this.Subtract(condition, new ConstantOperand(last + 1), size);
              this._asm.Branch(Bcc, label);
            }
          }
          this._asm.Bind(differs);
        }
        this.Edge(block, @switch.DefaultTarget);
        this._asm.Jump(this._blocks[@switch.DefaultTarget]);
        this.EmitStubs(block, stubs);
      }
    }
  }
}
