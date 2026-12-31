using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// Stage 2 of the x86-16 back end (docs/X86-BACKEND.md): selects the typed-SSA IR into the
/// <see cref="X86MachineFunction"/> machine IR over virtual registers. Each SSA value becomes a virtual
/// register (or an immediate for an <see cref="IrConstantInt"/>); each instruction lowers to one or
/// more <see cref="MInstr"/> in two-address x86 form. Anything it cannot model makes
/// <see cref="TrySelect"/> return null, so the coverage census can name the unsupported construct and
/// the migration path can temporarily use the direct code generator.
/// Frame offsets are NOT resolved here - allocas become symbolic <see cref="MOperand.StackSlot"/>s and
/// register binding happens in later stages.
/// </summary>
public sealed partial class InstructionSelector {

  private readonly IrKnownBitsAnalysis _knownBits = new();
  private readonly Dictionary<IrValue, MReg> _vregs = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// The HIGH word of a baseline 32-bit value: <see cref="_vregs"/> holds its low word and this its
  /// high one. Keeping the halves as ordinary virtual registers means the allocator needs no notion
  /// of pairing. Eligible loop-carried values instead occupy one native dword virtual register under
  /// an optimized 386 SPEED target and therefore have no entry here.
  /// </summary>
  private readonly Dictionary<IrValue, MReg> _hiVregs = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// Loop-carried 32-bit phis that may stay whole in a 386 register under the SPEED objective. Other
  /// LONG values keep the baseline word-pair representation, so selecting a newer CPU cannot change
  /// the 8086 ABI or make general allocation depend on paired registers.
  /// </summary>
  private readonly HashSet<IrPhi> _nativeDwordPhis = new(ReferenceEqualityComparer.Instance);
  private readonly HashSet<IrLoad> _nativeDwordLoopInputs = new(ReferenceEqualityComparer.Instance);
  private readonly HashSet<IrLoad> _nativeDwordLoads = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrAlloca, int> _slots = new(ReferenceEqualityComparer.Instance);

  // the allocas whose zero start is observable, under the optimizer; null means every slot keeps one
  private IReadOnlySet<IrAlloca>? _needingZeroStart;
  private IReadOnlyDictionary<IrAlloca, IReadOnlySet<int>>? _needingZeroWords;
  private IrDefaultSegmentAnalysis? _defaultSegments;

  /// <summary>
  /// Where each floating-point SSA value lives: a frame cell, not a register. x87 computes on a stack
  /// the linear-scan allocator does not model, so selection brackets every float operation with
  /// FLD/FSTP - the stack is empty again at each instruction boundary, and the value in between is
  /// simply its cell. That is also what the direct emitter does with ST0.
  /// </summary>
  private readonly Dictionary<IrValue, (int Slot, MRegSize Size)> _fslots = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// IEEE float parameters already live in caller-owned stack cells at their declared widths. x87 can
  /// load those cells directly, so they need neither a virtual register nor a temporary frame slot.
  /// </summary>
  private readonly Dictionary<IrValue, MOperand.ParamCell> _floatParams =
    new(ReferenceEqualityComparer.Instance);

  /// <summary>QUAD parameters stay in their caller-owned eight-byte stack cell until first use.</summary>
  private readonly Dictionary<IrValue, MOperand.ParamCell> _qwordParams =
    new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// Where a QUAD read out of storage lives: an eight-byte frame cell of its own. A 64-bit integer
  /// has no register representation on this target - it would need four of them - and the x87 is
  /// the only unit that handles one whole, so the value is copied into a private cell the moment it
  /// is read and taken from there. The copy is not caution, it is correctness: an SSA load names the
  /// bytes AT THAT POINT, and re-reading the source at the use would see whatever a store in between
  /// had put there.
  /// </summary>
  private readonly Dictionary<IrValue, int> _qslots = new(ReferenceEqualityComparer.Instance);
  private X86MachineFunction _function = null!;

  /// <summary>Whether this function's result is a pb36 closure - see <see cref="IrFunction.ReturnsClosure"/>.</summary>
  private bool _returnsClosure;
  private bool _returnsCondition;
  private IrArgument? _privateResultParameter;
  private int _privateResultSlot;
  private IReadOnlyList<int>? _privateResultWords;
  private readonly HashSet<IrAlloca> _privateAggregateBuffers = new(ReferenceEqualityComparer.Instance);

  /// <summary>The frame closure a delegate-returning CALL parked its four result registers in.</summary>
  private readonly Dictionary<IrValue, int> _closureResults = new(ReferenceEqualityComparer.Instance);

  /// <summary>
  /// The block instructions are appended to. Most selections stay inside one machine block, but
  /// materializing a comparison's value needs a branch - and therefore a split - so the cursor may
  /// move on while one IR block is being selected.
  /// </summary>
  private MBlock _current = null!;

  /// <summary>The IR block being selected, and the machine block control leaves the entry block from.</summary>
  private IrBasicBlock? _selecting;
  private MBlock? _entryExit;
  private int _nextVreg;
  private int _splitCount;
  private string? _decline;

  /// <summary>
  /// The instruction set and the optimization objective this selection is for - see
  /// <see cref="SelectionTarget"/>. Both reach encoding decisions the IR cannot express: whether a
  /// transcendental is one instruction or a call (<see cref="MathSequence"/>), and which shape a
  /// <see cref="IrSwitch"/> dispatch takes.
  /// </summary>
  private readonly SelectionTarget _target;
  private bool _canFuseByteLoads;

  /// <summary>
  /// The target's cost model, carried on <see cref="SelectionTarget"/> and supplied only when the
  /// caller wants the SPEED-objective selections that trade bytes for cycles - today the constant
  /// multiply decomposition (<see cref="TryDecomposeConstantMultiply"/>). Null means "emit the compact
  /// form", which is what every caller with no opinion gets, so nothing changes for them.
  /// </summary>
  private CodeGen.TargetCost? _cost => this._target.Cost;

  private bool PrefersIndependentByteExtension => this._target is {
      Cpu586OrLater: true, Optimize: true, OptimizeSpeed: true, OptimizeSize: false }
    && (this._cost ?? CodeGen.TargetCost.For(this._target.CpuLevel, true, false)).PreferIndependentByteExtension;

  private bool UsesNativeDwordRegisters
    => !this._function.HasOpaqueControlFlow
      && this._target is { Cpu386OrLater: true, Optimize: true, OptimizeSpeed: true };

  private InstructionSelector(SelectionTarget target) => this._target = target;

  /// <summary>Selects a function into machine IR, or null if it contains a construct this stage cannot model.</summary>
  public static X86MachineFunction? TrySelect(IrFunction fn)
    => TrySelect(fn, out _, SelectionTarget.Baseline);

  /// <summary>Selects a function into machine IR for a given target and objective, or null when it declines.</summary>
  public static X86MachineFunction? TrySelect(IrFunction fn, SelectionTarget target) => TrySelect(fn, out _, target);

  /// <summary>
  /// Selects a function into machine IR, reporting <paramref name="declineReason"/> - the construct that
  /// stopped it - when the result is null. The reason is what the coverage census reads to rank which
  /// widening buys the most eligible functions, so it names the IR construct, not the failing routine.
  /// </summary>
  public static X86MachineFunction? TrySelect(IrFunction fn, out string? declineReason)
    => TrySelect(fn, out declineReason, SelectionTarget.Baseline);

  /// <summary>The same, for a given target and objective.</summary>
  public static X86MachineFunction? TrySelect(IrFunction fn, out string? declineReason, SelectionTarget target) {
    declineReason = null;
    if (fn.IsDeclaration || fn.Entry is null) {
      declineReason = "declaration";
      return null;
    }
    if (IrExtendedTypes.Find(fn) is { } extended) {
      declineReason = $"x86-16: no lowering for extended IR {(extended.IsVector ? "vector" : "integer")} type {extended}";
      return null;
    }
    var selector = new InstructionSelector(target);
    var selected = selector.Run(fn);
    if (selected is null)
      declineReason = selector._decline ?? "unknown";
    return selected;
  }

  /// <summary>Records why selection stopped (the first reason wins - it is the one that fired).</summary>
  private bool Decline(string reason) {
    this._decline ??= reason;
    return false;
  }

  /// <summary>Moves a scalar memory/immediate value into a virtual register for consumers that
  /// require a register (switch dispatch, selects, and computed predicates).  Keeping this at the
  /// selector boundary means those IR constructs do not depend on mem2reg having happened to leave
  /// the value in a register, while still rejecting wide values that need a pair-specific lowering.</summary>
  private bool TryMaterializeScalar(MOperand operand, IrType type, out MOperand.Register result) {
    result = null!;
    if (type.IsFloat || IsWide(type) || IsQuad(type))
      return false;
    if (operand is not (MOperand.Memory or MOperand.StackSlot or MOperand.DataCell or MOperand.ParamCell or MOperand.Immediate))
      return false;
    var vreg = this.FreshVreg(type);
    result = new MOperand.Register(vreg);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [result, operand], MovEffect(result, operand)));
    return true;
  }

  /// <summary>As <see cref="Decline"/>, for the paths that return a null <see cref="X86MachineFunction"/>.</summary>
  private X86MachineFunction? DeclineNull(string reason) {
    this._decline ??= reason;
    return null;
  }

  private X86MachineFunction? Run(IrFunction fn) {
    this._function = new X86MachineFunction(fn.Name) {
      HasArgumentPlan = true,
      HasOpaqueControlFlow = fn.HasErrorHandler || fn.HasInlineAsm,
      ZeroStartSlots = this._target.Optimize ? [] : null,
    };
    this._returnsClosure = fn.ReturnsClosure;
    this._returnsCondition = this.ReturnedPredicate(fn) is not null;
    this._canFuseByteLoads = this._target is { Optimize: true, Cpu386OrLater: true }
      && !fn.HasInlineAsm;
    this._privateResultWords = fn.PrivateResultWordOffsets;
    foreach (var call in fn.AllInstructions.OfType<IrCall>())
      if (call.Callee is IrFunction { PrivateResultWordOffsets: not null }
          && call.GetOperand(call.ArgCount) is IrAlloca buffer)
        this._privateAggregateBuffers.Add(buffer);
    this._needingZeroStart = this._target.Optimize ? IrSlotInitialization.NeedingZeroStart(fn) : null;
    this._needingZeroWords = this._target.Optimize ? IrSlotInitialization.NeedingZeroWords(fn) : null;
    this._defaultSegments = this._target.Optimize ? new IrDefaultSegmentAnalysis(fn) : null;

    if (this.UsesNativeDwordRegisters && IrDominators.Build(fn) is { } dominators) {
      var inputs = NativeDwordLoopInputs(fn, dominators);
      this._nativeDwordPhis.UnionWith(NativeDwordPhis(fn, dominators, inputs, this._nativeDwordLoads));
      this._nativeDwordLoopInputs.UnionWith(RequiredNativeDwordInputs(this._nativeDwordPhis, inputs));
    }

    // arguments take the FIRST virtual registers (so argument i is vreg i, which the emitter's ABI
    // prologue relies on to load argument i into allocation[i]); they are function live-ins
    for (var index = 0; index < fn.Parameters.Count; ++index) {
      var arg = fn.Parameters[index];
      if (this._privateResultWords is { } resultWords && index == fn.Parameters.Count - 1) {
        this._privateResultParameter = arg;
        this._privateResultSlot = this._function.StackSlots.Count;
        this._function.StackSlots.Add(resultWords[^1] + 2);
        continue;
      }
      if (fn.HasPrivateFarParameter(index)) {
        var (offset, segment) = this.FreshPair(arg);
        this._function.ArgumentLoads.Add((offset.Reg.VirtualId, index, 0));
        this._function.ArgumentLoads.Add((segment.Reg.VirtualId, index, 2));
        continue;
      }
      if (IsQuad(arg.Type)) {
        this._qwordParams[arg] = new MOperand.ParamCell(index, 0, MRegSize.Qword);
        continue;
      }
      if (arg.Type.IsFloat) {
        // The direct BASIC/PASCAL caller pushed the value's raw IEEE words. Keep the declared width:
        // FLD widens it to x87 only when an instruction consumes the parameter.
        this._floatParams[arg] = new MOperand.ParamCell(index, 0, RegSize(arg.Type));
        continue;
      }
      if (IsWide(arg.Type)) {
        if (this.UsesNativeDwordRegisters) {
          var native = this.FreshVreg(arg.Type);
          this._vregs[arg] = native;
          this._function.ArgumentLoads.Add((native.VirtualId, index, 0));
          continue;
        }
        // Baseline targets keep the ABI's two stack words in two virtual registers. An optimized 386
        // SPEED target above reads the same four bytes whole without changing the public stack ABI.
        var (lo, hi) = this.FreshPair(arg);
        this._function.ArgumentLoads.Add((lo.Reg.VirtualId, index, 0));
        this._function.ArgumentLoads.Add((hi.Reg.VirtualId, index, 2));
        continue;
      }
      var vreg = this.FreshVreg(arg.Type);
      this._vregs[arg] = vreg;
      this._function.ArgumentLoads.Add((vreg.VirtualId, index, 0));
    }

    // each phi then gets a virtual register; the value is materialized by copies on the incoming edges
    // (out-of-SSA), so a use of the phi simply reads this register
    foreach (var block in fn.Blocks)
      foreach (var phi in block.Phis)
        if (phi.Type.IsFloat)
          this.FloatCell(phi);                 // a float lives in a frame cell, never a register: the
                                               // edge copies below are FLD/FSTP through it
        else if (IsQuad(phi.Type))
          this._qslots[phi] = this.NewQwordSlot(); // ...and so does a 64-bit integer (FILD/FISTP)
        else if (IsWide(phi.Type)) {
          if (this._nativeDwordPhis.Contains(phi))
            this._vregs[phi] = this.FreshVreg(phi.Type);
          else
            this.FreshPair(phi);               // a baseline LONG still needs both word halves
        }
        else
          this._vregs[phi] = this.FreshVreg(phi.Type);

    this.CollectIdioms(fn);
    this.CollectByteSwapIdioms(fn);
    if (this._target.Optimize)
      this._countdownLoops = FindCountdownLoops(fn);

    var mblocks = new Dictionary<string, MBlock>();
    var canTailTransfer = this._target.Optimize && CanTailTransferFrom(fn);
    var coldBlocks = this._target.Optimize ? ExceptionHandlerOutlining.Classify(fn) : [];
    var cold = this._target is { Optimize: true, OptimizeSpeed: true, OptimizeSize: false }
      ? UnlikelyCaseArmOutlining.FindColdBlocks(fn, this._target.CaseArmProfile)
      : null;
    var alignment = this._target is { Optimize: true, OptimizeSpeed: true, Cpu486OrLater: true }
      ? GetLoopAlignmentPreferences(fn) : null;
    var selectionOrder = this.SelectionOrder(fn, cold);
    var layout = this._target.Optimize ? ProfileGuidedCodeLayout.PlanForNative(fn, selectionOrder) : null;
    var groups = layout is null ? null : new Dictionary<IrBasicBlock, (int Start, int Count)>();
    foreach (var block in selectionOrder) {
      this._selecting = block;
      var start = this._function.Blocks.Count;
      var mblock = new MBlock(block.Label) {
        SuppressLoopAlignment = Ir.Passes.ProfileGuidedLoopOptimization.SuppressLoopAlignment(block),
        LoopAlignmentPreference = alignment is not null && alignment.TryGetValue(block, out var prefer)
          ? prefer : null,
      };
      this._function.Blocks.Add(mblock);
      this._current = mblock;
      this.EmitCountdownRestore(block);
      var countdown = this._countdownLoops.FirstOrDefault(loop => ReferenceEquals(loop.Header, block));
      var folded = this.FoldedCompare(block);
      var returned = fn.PrivateReturnCondition is not null && block.Terminator is IrRet ret
        ? ReturnedConditionConvention.ComparisonOf(ret) : null;
      var tail = canTailTransfer ? FindTailTransfer(fn, block) : null;
      if (tail?.Callee is IrFunction callee && this.ReturnedPredicate(callee) is not null)
        tail = null;
      if (this._returnsCondition && ReturnedConditionPlan.ReturnCompare(block) is { } plannedReturn) {
        this._consumed.Add(plannedReturn);
        this._consumed.Add((IrCast)block.Instructions[^2]);
      }
      foreach (var instr in block.Instructions) {
        if (tail is not null && ReferenceEquals(instr, tail)) {
          if (!this.SelectTailTransfer(tail))
            return null;
          break;
        }
        if (instr is IrPhi)
          continue;                 // phis emit no instruction - their edge copies are inserted below
        if (ReferenceEquals(instr, block.Terminator)) {
          if (countdown is not null) {
            this.EmitJump(countdown.Body.Label);
            AddSuccessor(this._current, countdown.Body.Label);
            break;
          }
          if (!this.SelectTerminator(block.Terminator, folded, mblock)) {
            this._decline ??= $"terminator: {block.Terminator!.GetType().Name} in block '{block.Label}' could not be lowered";
            return null;
          }
          break;
        }
        if (returned is not null && (ReferenceEquals(instr, returned)
            || block.Terminator is IrRet result && ReferenceEquals(instr, result.Value)))
          continue;
        if (ReferenceEquals(instr, folded))
          continue;                 // the compare is folded into the conditional branch below
        if (this._countdownLoops.Any(loop => ReferenceEquals(loop.Update, instr)))
          continue;                 // the latch emits the private countdown after its phi copies
        if (this._consumed.Contains(instr))
          continue;                 // absorbed by a multi-instruction pattern that emits it later
        if (!this.SelectInstruction(instr, mblock)) {
          this._decline ??= $"instruction: {instr.GetType().Name} in block '{block.Label}' could not be lowered";
          return null;
        }
      }
      // a split leaves the cursor on a later block; the phi copies for this predecessor must be
      // inserted there, since that is the block control actually leaves from
      mblocks[block.Label] = this._current;
      if (ReferenceEquals(block, fn.Entry))
        this._entryExit = this._current;
      groups?.Add(block, (start, this._function.Blocks.Count - start));
      if (coldBlocks.Contains(block))
        for (var index = start; index < this._function.Blocks.Count; ++index)
          this._function.Blocks[index].IsExceptionCold = true;
      if (cold?.Contains(block) == true)
        for (var i = start; i < this._function.Blocks.Count; ++i)
          this._function.Blocks[i].IsColdCaseArm = true;
    }

    if (!this.InsertPhiCopies(fn, mblocks)) {
      this._decline ??= "phi lowering: incoming values could not be materialized";
      return null;
    }

    if (layout is not null)
      this.ApplyProfileLayout(layout, groups!);

    this.RemoveUnusedAllocaAddresses();
    this.EmitCountdownLatches(mblocks);
    this._function.VirtualRegisterCount = this._nextVreg;
    if (this._target is { Optimize: true, OptimizeSpeed: true }
        && (this._cost?.PreferProbabilityLayout ?? true))
      MachineBlockPlacement.Run(fn, this._function, mblocks);
    if (this._target.Optimize)
      this._function.LayoutEdgeProbabilities = ProjectLayoutProbabilities(fn, mblocks);
    this._function.PrefersSpeedLayout = this._target is { Optimize: true, OptimizeSpeed: true, OptimizeSize: false };
    if (this._target is { Optimize: true, OptimizeSpeed: true })
      MachineLoopRotation.Run(this._function);
    // the encoding-level idioms, which only exist once every IR instruction has been given its own
    // virtual register (see Peephole). Gated on the objective: with the optimizer off this stage must
    // write what it would have written.
    if (this._target.Optimize)
      Peephole.Run(this._function, this._target.OptimizeSpeed && !this._target.Cpu386OrLater);
    return this._function;
  }

  // Selection may split a block into a small internal CFG (comparison materialization, dispatch,
  // etc.). Move the entire group, not just its first label; internal fall-throughs stay intact.
  // Inter-group transfers are explicit at this boundary, and allocation/peepholes run afterwards.
  private void ApplyProfileLayout(IReadOnlyList<IrBasicBlock> layout,
      IReadOnlyDictionary<IrBasicBlock, (int Start, int Count)> groups) {
    var selected = this._function.Blocks.ToArray();
    this._function.Blocks.Clear();
    foreach (var block in layout) {
      var (start, count) = groups[block];
      for (var index = start; index < start + count; ++index)
        this._function.Blocks.Add(selected[index]);
    }
  }

  private static IReadOnlyDictionary<(string Source, string Target), double> ProjectLayoutProbabilities(
      IrFunction function, Dictionary<string, MBlock> selectedExits) {
    var result = new Dictionary<(string Source, string Target), double>();
    if (function.HasErrorHandler || function.HasInlineAsm || function.AddressTakenBlocks().Count != 0)
      return result;
    var probabilities = IrBranchProbabilities.Infer(function);
    foreach (var block in function.Blocks) {
      if (block.Terminator is not IrCondBr branch || ReferenceEquals(branch.IfTrue, branch.IfFalse)
          || !selectedExits.TryGetValue(block.Label, out var selected)
          || selected.Successors.Count != 2 || !selected.Successors.Contains(branch.IfTrue.Label)
          || !selected.Successors.Contains(branch.IfFalse.Label))
        continue;
      result[(selected.Label, branch.IfTrue.Label)] = probabilities[(block, branch.IfTrue)];
      result[(selected.Label, branch.IfFalse.Label)] = probabilities[(block, branch.IfFalse)];
    }
    return result;
  }

  /// <summary>
  /// The order the blocks are selected - and normally laid out - in: REVERSE POSTORDER from the
  /// entry, with anything unreachable left in the order the function lists it.
  ///
  /// <para>
  /// Selection mints a value's register when it reaches the instruction that defines it, and reads
  /// that register when it reaches a use. SSA promises the definition DOMINATES the use; it promises
  /// nothing about the order the blocks happen to sit in the function's list, and the two are not the
  /// same thing. GOSUB is where they part company: the dispatch block is built at the first RETURN,
  /// so it is listed after the continuations it switches to - and once CSE commons the address the
  /// dispatch pops from with the one a continuation pushes to, the definition is in a block listed
  /// AFTER its use. The selector reached the use first, found no register, and declined the whole
  /// function with "IrGep has no register" - a true statement about a program that was never
  /// ill-formed.
  /// </para>
  ///
  /// <para>
  /// Reverse postorder places every block after every block that dominates it, which is exactly the
  /// promise SSA makes. It costs nothing elsewhere: block terminators are always explicit jumps here
  /// (nothing falls through to the next listed block), and liveness is a control-flow dataflow rather
  /// than a linear scan of the list, so the order is a layout choice and not a correctness one.
  /// </para>
  /// </summary>
  private IReadOnlyList<IrBasicBlock> SelectionOrder(IrFunction fn, IReadOnlySet<IrBasicBlock>? cold) {
    if (IrDominators.Build(fn) is not { } dominators)
      return fn.Blocks;
    var reachable = new HashSet<IrBasicBlock>(dominators.ReversePostorder, ReferenceEqualityComparer.Instance);
    // O0372 first sinks structural shutdown blocks; O0368 then stably partitions cold CASE arms.
    // O0368 owns the entire dominated arm, so this stable partition cannot put a definition
    // after a non-phi use. The dispatch still selects against the original labelled destinations.
    IEnumerable<IrBasicBlock> order = this._target.Optimize && this._target.TargetFamily == MachineTargetFamily.X86_16
      ? ShutdownCodeIsolation.Order(fn, dominators.ReversePostorder)
      : dominators.ReversePostorder;
    if (cold is { Count: > 0 })
      order = order.OrderBy(cold.Contains);
    return reachable.Count == fn.Blocks.Count
      ? [.. order]
      : [.. order, .. fn.Blocks.Where(b => !reachable.Contains(b))];
  }

  // A missing count is not evidence that a dynamic loop is cold. Only a proved short
  // canonical header test overrides the existing O0231 layout policy.
  private static Dictionary<IrBasicBlock, bool> GetLoopAlignmentPreferences(IrFunction function) {
    const int minimumTrips = 8;
    var loops = new IrAnalysisManager(function).Get(IrAnalyses.Loops);
    return loops.Loops.ToDictionary(loop => loop.Header,
      loop => !IrScalarEvolution.HasTripCountAtMost(loop, minimumTrips - 1));
  }

  /// <summary>
  /// Finds the loop-carried LONG phis whose complete recurrence can stay in native dwords. The set is
  /// reduced to a fixed point: a phi remains only when every incoming value is a constant, a 32-bit
  /// argument, a qualifying loop-invariant scalar load, another remaining phi, or an arithmetic
  /// expression composed solely from those values. Near array loads can be captured whole at their
  /// definition; other loads, unknown or device reads, runtime results, casts and unsupported
  /// operations keep the recurrence on word pairs.
  /// </summary>
  private static HashSet<IrPhi> NativeDwordPhis(IrFunction function, IrDominators dominators,
      HashSet<IrLoad> inputs, HashSet<IrLoad> nativeLoads) {
    var candidates = new HashSet<IrPhi>(ReferenceEqualityComparer.Instance);
    foreach (var block in function.Blocks)
      foreach (var phi in block.Phis)
        if (IsWide(phi.Type)
            && phi.IncomingBlocks.Any(predecessor => dominators.Dominates(block, predecessor)))
          candidates.Add(phi);

    bool IsNativeExpression(IrValue value) => value switch {
      IrConstantInt => true,
      IrArgument argument when IsWide(argument.Type) => true,
      IrLoad load => inputs.Contains(load) || IsNativeArrayLoad(load),
      IrPhi phi => candidates.Contains(phi),
      IrBinary binary when binary.Op is IrBinaryOp.Add or IrBinaryOp.Sub
          or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor
        => IsNativeExpression(binary.Lhs) && IsNativeExpression(binary.Rhs),
      _ => false,
    };

    for (var changed = true; changed;) {
      changed = false;
      foreach (var phi in candidates.ToList())
        if (phi.Operands.Any(value => !IsNativeExpression(value))) {
          candidates.Remove(phi);
          changed = true;
        }
    }
    // Only widen loads that actually feed a surviving native recurrence; unrelated loads keep
    // their established representation and do not pay for conversions at pair-only consumers.
    void CollectLoads(IrValue value) {
      switch (value) {
        case IrLoad load when !inputs.Contains(load):   // loop inputs are tracked separately
          nativeLoads.Add(load);
          break;
        case IrBinary binary:
          CollectLoads(binary.Lhs);
          CollectLoads(binary.Rhs);
          break;
      }
    }
    foreach (var phi in candidates)
      foreach (var incoming in phi.Operands)
        CollectLoads(incoming);
    return candidates;
  }

  /// <summary>
  /// Candidate entry snapshots for a wide recurrence. A load must dominate the header from outside
  /// the natural loop; selecting it whole never moves the observation of memory across a store.
  /// </summary>
  private static HashSet<IrLoad> NativeDwordLoopInputs(IrFunction function, IrDominators dominators) {
    var inputs = new HashSet<IrLoad>(ReferenceEqualityComparer.Instance);
    foreach (var loop in IrLoopAnalysis.Build(function, dominators).Loops)
      foreach (var phi in loop.Header.Phis.Where(phi => IsWide(phi.Type))) {
        var operands = phi.Operands.Concat(phi.Users
          .Where(user => user.Parent is { } block && loop.Contains(block)
            && user is IrCmp or IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub
              or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor })
          .SelectMany(user => user.Operands));
        foreach (var load in operands.OfType<IrLoad>())
          if (load.Parent is { } definition && !loop.Contains(definition)
              && dominators.Dominates(definition, loop.Header) && IsNativeScalarLoad(load))
            inputs.Add(load);
      }
    return inputs;
  }

  // A named scalar has four ordinary RAM bytes. Do not change the access width of a far/indirect
  // pointer, a device observation, a runtime cell or an aggregate view.
  private static bool IsNativeScalarLoad(IrLoad load)
    => IsWide(load.Type) && !load.IsDeviceRead && load.Pointer switch {
      IrAlloca { Count: 1 } slot => slot.Allocated == load.Type,
      IrGlobalVariable { Count: 1 } global => global.ValueType == load.Type
        && (global.Name.StartsWith("g.", StringComparison.Ordinal)
          || global.Name.StartsWith("static.", StringComparison.Ordinal)),
      _ => false,
    };

  /// <summary>Retain only inputs that a surviving native recurrence or its compare actually needs.</summary>
  private static HashSet<IrLoad> RequiredNativeDwordInputs(HashSet<IrPhi> phis, HashSet<IrLoad> candidates) {
    var result = new HashSet<IrLoad>(ReferenceEqualityComparer.Instance);
    foreach (var phi in phis) {
      foreach (var operand in phi.Operands)
        Collect(operand);
      foreach (var compare in phi.Users.OfType<IrCmp>())
        foreach (var operand in compare.Operands)
          Collect(operand);
    }
    return result;

    void Collect(IrValue value) {
      if (value is IrLoad load && candidates.Contains(load))
        result.Add(load);
      else if (value is IrBinary binary) {
        Collect(binary.Lhs);
        Collect(binary.Rhs);
      }
    }
  }

  /// <summary>
  /// Only ordinary compiler-owned near array storage admits a single dword read. AddressInduction
  /// replaces a GEP by a cyclic pointer phi, so follow every incoming address to its storage root.
  /// Unknown inputs invalidate the proof even if another edge reaches a known array.
  /// </summary>
  private static bool IsNativeArrayLoad(IrLoad load) {
    if (!IsWide(load.Type) || load.IsDeviceRead || load.Pointer is not (IrGep or IrPhi))
      return false;
    var visited = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<IrValue>();
    pending.Push(load.Pointer);
    var rooted = false;
    while (pending.TryPop(out var pointer)) {
      if (!visited.Add(pointer))
        continue;
      if (pointer.Type.IsFarPointer)
        return false;
      switch (pointer) {
        case IrGep gep:
          pending.Push(gep.BasePtr);
          break;
        case IrPhi phi when phi.Operands.Count > 0:
          foreach (var incoming in phi.Operands)
            pending.Push(incoming);
          break;
        case IrAlloca { Count: > 1 }:
        case IrGlobalVariable { Count: > 1 } global when IsAddressableGlobal(global):
          rooted = true;
          break;
        default:
          return false;
      }
    }
    return rooted;
  }

  /// <summary>
  /// Out-of-SSA: for every phi, copy each incoming value into the phi's register at the end of the
  /// corresponding predecessor block (before its terminator).
  ///
  /// <para>
  /// The copies on one edge are a PARALLEL copy - they all read the values the predecessor ends with -
  /// so writing them out one after another is only correct in an order where no copy overwrites a
  /// register a later one still has to read. <see cref="SequenceEdgeCopies"/> finds such an order, and
  /// mints a scratch register for the one shape that has none: a cycle, of which the two-value swap is
  /// the smallest.
  /// </para>
  /// </summary>
  private bool InsertPhiCopies(IrFunction fn, Dictionary<string, MBlock> mblocks) {
    var previous = this._current;
    // the phis naming each predecessor, in block-then-phi order: scanning every phi of the function for
    // each predecessor made a long chain of IFs quadratic
    var phisByPredecessor = new Dictionary<IrBasicBlock, List<IrPhi>>(ReferenceEqualityComparer.Instance);
    foreach (var block in fn.Blocks)
      foreach (var phi in block.Phis)
        foreach (var incoming in phi.IncomingBlocks.Distinct())
          if (phisByPredecessor.TryGetValue(incoming, out var named))
            named.Add(phi);
          else
            phisByPredecessor[incoming] = [phi];
    foreach (var predBlock in fn.Blocks) {
      var named = phisByPredecessor.GetValueOrDefault(predBlock) ?? [];
      // A copy placed before a conditional branch runs on EVERY edge leaving it. That is only right
      // when the phi it writes is dead on the others; where it is still read there (a loop header's
      // phi read by an IF arm that ends the body), the edge gets a block of its own for its copies.
      var split = this.EdgesNeedingABlock(predBlock, named);
      foreach (var group in split.Count == 0
          ? [(Target: (IrBasicBlock?)null, Phis: named)]
          : named.GroupBy(phi => split.Contains(phi.Parent!) ? phi.Parent : null)
            .Select(g => (Target: g.Key, Phis: g.ToList())).OrderBy(g => g.Target is null ? 0 : 1).ToList()) {
      // A native-to-pair bridge emits instructions while collecting the edge's sources.
      // Capture them separately so they run in this predecessor before the parallel copies.
      var bridges = new MBlock(predBlock.Label);
      this._current = bridges;
      var copies = new List<(MReg Dest, MOperand Source)>();
      var floatCopies = new List<(MOperand Destination, MOperand Source)>();
      var qwordCopies = new List<(int Destination, int Source)>();
      foreach (var phi in group.Phis)
        if (phi.IncomingFrom(predBlock) is { } value) {
          var countdown = this._countdownLoops.FirstOrDefault(loop => ReferenceEquals(loop.Counter, phi));
          if (countdown is not null) {
            if (ReferenceEquals(predBlock, countdown.Latch))
              continue;
            if (ReferenceEquals(predBlock, countdown.Preheader))
              value = new IrConstantInt(phi.Type, unchecked((short)countdown.Trips));
          }
          if (phi.Type.IsFloat) {
            // a float edge copy goes through the x87, not a register: load the incoming cell, store
            // the phi's. There is no copy CYCLE to worry about the way there is for registers -
            // each pair is a complete load-and-store, so nothing is half-overwritten in between
            if (!this.TryFloatOperand(value, out var incoming))
              return false;
            floatCopies.Add((this.FloatCell(phi), incoming));
            continue;
          }
          if (IsQuad(phi.Type)) {
            if (!this.TryQwordSlot(value, out var incoming))
              return false;
            qwordCopies.Add((this._qslots[phi], incoming));
            continue;
          }
          if (IsWide(phi.Type)) {
            if (this._vregs[phi].Size == MRegSize.Dword) {
              if (!this.TryNativeDwordOperand(value, out var nativeSource))
                return this.Decline("phi: a native dword loop value has a non-dword incoming edge");
              copies.Add((this._vregs[phi], nativeSource));
              continue;
            }
            // both halves of a 32-bit phi are copied on the edge, low then high
            if (!this.TryOperandPair(value, out var lowSource, out var highSource))
              return false;
            copies.Add((this._vregs[phi], lowSource));
            copies.Add((this._hiVregs[phi], highSource));
            continue;
          }
          if (!this.TryOperand(value, out var source))
            return false;
          copies.Add((this._vregs[phi], source));
        }
      if (copies.Count == 0 && floatCopies.Count == 0 && qwordCopies.Count == 0)
        continue;

      var mblock = mblocks[predBlock.Label];
      if (group.Target is { } target && !this.TrySplitEdge(mblock, target.Label, out mblock))
        return this.Decline($"phi: the edge {predBlock.Label} -> {target.Label} cannot carry its copies");
      var insertAt = mblock.Instructions.FindIndex(i => i.IsTerminator);
      if (insertAt < 0)
        insertAt = mblock.Instructions.Count;
      mblock.Instructions.InsertRange(insertAt, bridges.Instructions);
      insertAt += bridges.Instructions.Count;
      foreach (var (dest, source) in this.SequenceEdgeCopies(copies)) {
        var copy = new MInstr(MOpcode.Mov, [new MOperand.Register(dest), source],
          new MInstrEffect(WrittenRegs: [0], ReadRegs: source is MOperand.Register ? [1] : [],
            ReadsFlags: false, WritesFlags: false, ReadsMemory: source.IsMemoryAccess(), WritesMemory: false));
        mblock.Instructions.Insert(insertAt++, copy);
      }
      if (qwordCopies.Count > 0 && !this.InsertQwordEdgeCopies(mblock, ref insertAt, qwordCopies))
        return false;
      foreach (var (destination, source) in floatCopies) {
        mblock.Instructions.Insert(insertAt++, new MInstr(MOpcode.Fld, [source],
          new MInstrEffect([], [], ReadsFlags: false, WritesFlags: false, ReadsMemory: true, WritesMemory: false)));
        mblock.Instructions.Insert(insertAt++, new MInstr(MOpcode.Fstp, [destination],
          new MInstrEffect([], [], ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: true)));
      }
      }
    }

    this._current = previous;
    return true;
  }

  /// <summary>
  /// The successors of <paramref name="predecessor"/> whose phi copies cannot sit before its branch:
  /// the branch has another successor, and on that other edge one of the phis being written is still
  /// read before its block defines it again - the lost-copy shape. Everything else keeps the copies
  /// in the predecessor, which is what it always did.
  /// </summary>
  private HashSet<IrBasicBlock> EdgesNeedingABlock(IrBasicBlock predecessor, List<IrPhi> phis) {
    var result = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var successors = predecessor.Successors.Distinct().ToList();
    if (successors.Count < 2)
      return result;
    foreach (var phi in phis) {
      if (phi.Parent is not { } block || result.Contains(block))
        continue;
      if (successors.Any(other => !ReferenceEquals(other, block) && IsLiveAlong(phi, other, block)))
        result.Add(block);
    }
    return result;
  }

  /// <summary>
  /// Whether <paramref name="value"/> is read on some path from the start of <paramref name="start"/>
  /// that does not pass through <paramref name="definer"/> (the phi's own block, which writes it
  /// anew): by an instruction, or by a phi taking it on an edge out of a block on such a path.
  /// </summary>
  private static bool IsLiveAlong(IrValue value, IrBasicBlock start, IrBasicBlock definer) {
    var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance) { definer };
    var work = new Stack<IrBasicBlock>();
    work.Push(start);
    seen.Add(start);
    while (work.Count > 0) {
      var block = work.Pop();
      foreach (var instruction in block.Instructions)
        if (instruction is not IrPhi && instruction.Operands.Any(operand => ReferenceEquals(operand, value)))
          return true;
      foreach (var successor in block.Successors) {
        foreach (var phi in successor.Phis)
          if (ReferenceEquals(phi.IncomingFrom(block), value))
            return true;
        if (seen.Add(successor))
          work.Push(successor);
      }
    }
    return false;
  }

  /// <summary>
  /// Puts a block of its own on the edge from <paramref name="from"/> to <paramref name="target"/>:
  /// the branches that named the target name the new block, which jumps on to the target.
  /// </summary>
  private bool TrySplitEdge(MBlock from, string target, out MBlock edge) {
    edge = new MBlock($"{from.Label}.edge{this._splitCount++}");
    var retargeted = false;
    for (var i = 0; i < from.Instructions.Count; ++i) {
      var instruction = from.Instructions[i];
      if (instruction.Opcode is not (MOpcode.Jmp or MOpcode.Jcc)
          || instruction.Operands is not [MOperand.LabelRef { Name: var name }] || name != target)
        continue;
      from.Instructions[i] = new MInstr(instruction.Opcode, [new MOperand.LabelRef(edge.Label)],
        instruction.Effect, instruction.Condition, instruction.Clobbers);
      retargeted = true;
    }
    if (!retargeted)
      return false;
    for (var i = 0; i < from.Successors.Count; ++i)
      if (from.Successors[i] == target)
        from.Successors[i] = edge.Label;
    edge.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(target)],
      new MInstrEffect([], [], ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: false)));
    edge.Successors.Add(target);
    this._function.Blocks.Add(edge);
    return true;
  }

  /// <summary>
  /// Puts the parallel copy on one CFG edge into an order that can be written out one instruction at a
  /// time. A copy may be emitted once no copy still waiting reads the register it overwrites; that
  /// rule alone orders every acyclic edge, which is nearly all of them - and used to be a decline,
  /// because the old test asked whether a source was ANY destination rather than whether the copies
  /// could be ordered at all.
  ///
  /// <para>
  /// What no order can answer is a CYCLE - <c>a &lt;- b</c> beside <c>b &lt;- a</c>, the loop-carried
  /// swap <c>DIFF39</c> and <c>DIFF49</c> write when their counters exchange residency. One value has
  /// to be kept somewhere outside the cycle while the rest move over it, so the cycle is broken by
  /// copying one destination's incoming value into a fresh virtual register FIRST and rewriting every
  /// remaining reader of it to read that register instead. The saving copy is appended before anything
  /// that overwrites the register it reads, which is what makes it a save rather than a second reader.
  /// </para>
  ///
  /// <para>
  /// A scratch register rather than <c>XCHG</c>: the values here are virtual, so an exchange would have
  /// to be undone in the allocator's terms rather than the selector's, and a value spilled to the frame
  /// has no exchange instruction at all. The register is minted at selection, so it is an ordinary
  /// value the allocator sees from the start - not a spiller-minted one, and so not a member of
  /// <see cref="X86MachineFunction.MovedValues"/>, whose whole meaning is "already moved once during spilling".
  /// </para>
  ///
  /// <para>
  /// Termination: every pass either removes a copy from the pending set or breaks one cycle by making
  /// one register unread, and a broken cycle cannot re-form because the scratch register is never a
  /// destination. So at most one scratch per cycle is minted, and the loop is bounded by the number of
  /// copies on the edge.
  /// </para>
  /// </summary>
  private List<(MReg Dest, MOperand Source)> SequenceEdgeCopies(List<(MReg Dest, MOperand Source)> copies) {
    var pending = new List<(MReg Dest, MOperand Source)>(copies);
    var ordered = new List<(MReg Dest, MOperand Source)>(copies.Count);
    while (pending.Count > 0) {
      var ready = -1;
      for (var i = 0; i < pending.Count && ready < 0; ++i) {
        var overwritten = pending[i].Dest;
        var stillNeeded = false;
        for (var j = 0; j < pending.Count && !stillNeeded; ++j)
          stillNeeded = j != i && ReadsRegister(pending[j].Source, overwritten);
        if (!stillNeeded)
          ready = i;
      }
      if (ready >= 0) {
        ordered.Add(pending[ready]);
        pending.RemoveAt(ready);
        continue;
      }
      // Every remaining destination is still read by another remaining copy, so the pending set is a
      // union of cycles. Lift one register out of its cycle into a scratch and the cycle opens.
      var held = pending[0].Dest;
      var scratch = MReg.Virtual(this._nextVreg++, held.Size);
      ordered.Add((scratch, new MOperand.Register(held)));
      for (var j = 0; j < pending.Count; ++j)
        pending[j] = (pending[j].Dest, RenameRegister(pending[j].Source, held, scratch));
    }
    return ordered;
  }

  /// <summary>
  /// Whether an operand's value depends on a register - as the value itself, or as part of the
  /// effective address of a memory reference (which is the same set <see cref="LivenessAnalysis"/>
  /// counts as reads). Size is deliberately not part of the comparison: a byte view and a word view of
  /// one virtual register are the same storage, and overwriting either destroys the other.
  /// </summary>
  private static bool ReadsRegister(MOperand operand, MReg register) => operand switch {
    MOperand.Register r => SameRegister(r.Reg, register),
    MOperand.Memory m => (m.Base is { } b && SameRegister(b, register))
      || (m.Index is { } x && SameRegister(x, register))
      || (m.Segment is { } s && SameRegister(s, register)),
    _ => false,
  };

  /// <summary>The same operand reading <paramref name="to"/> wherever it read <paramref name="from"/>, at the width it read it.</summary>
  private static MOperand RenameRegister(MOperand operand, MReg from, MReg to) => operand switch {
    MOperand.Register r when SameRegister(r.Reg, from) => new MOperand.Register(to with { Size = r.Reg.Size }),
    MOperand.Memory m => m with {
      Base = m.Base is { } b && SameRegister(b, from) ? to with { Size = b.Size } : m.Base,
      Index = m.Index is { } x && SameRegister(x, from) ? to with { Size = x.Size } : m.Index,
      Segment = m.Segment is { } s && SameRegister(s, from) ? to with { Size = s.Size } : m.Segment,
    },
    _ => operand,
  };

  /// <summary>Whether two references name the same storage, whatever width each reads it at.</summary>
  private static bool SameRegister(MReg left, MReg right)
    => left.IsVirtual == right.IsVirtual
       && (left.IsVirtual ? left.VirtualId == right.VirtualId : left.Physical == right.Physical);

  /// <summary>The compare that feeds a block's conditional-branch terminator and nothing else (so it folds into the branch), or null.</summary>
  private IrCmp? FoldedCompare(IrBasicBlock block)
    // A compare only folds if the branch can actually USE it: one user, and a predicate that maps to
    // a condition code. Marking one folded makes the block loop skip it, so a compare marked folded
    // and then not consumed by the terminator has no register at all - which is what the branch's
    // value path then reported as "IrCmp has no register".
    => block.Terminator is IrCondBr { Condition: IrCmp { Users.Count: 1 } cmp }
       && (cmp.Lhs.Type.IsFloat
         ? cmp.Lhs.Type.IsIeeeFloat && MapFloatPredicate(cmp.Pred) is not null
         : (MapPredicate(cmp.Pred) is not null && !IsWide(cmp.Lhs.Type) && !IsQuad(cmp.Lhs.Type))
           || (this._target.Optimize && IsWideZeroCompare(cmp)))
      ? cmp : null;

  /// <summary>
  /// A 16-bit compare as a CMP whose flags answer <paramref name="predicate"/> - for a consumer that
  /// branches on them rather than on a materialized truth value. Returns the condition code to jump
  /// on, which follows the operands if they had to swap, or null when an operand is unavailable.
  /// </summary>
  private Condition? EmitCompareForFlags(IrCmp cmp, IrCmpPred predicate, bool allowMirror = true) {
    if (MapPredicate(predicate) is not { } cc
        || !this.TryOperand(cmp.Lhs, out var lhs) || !this.TryOperand(cmp.Rhs, out var rhs))
      return null;
    if (lhs is not MOperand.Register) {
      // CMP wants a register on the left, and a constant there is not a dead end: comparing the
      // other way round asks the same question with the predicate mirrored - `5 > x` is `x < 5` -
      // so the operands swap and the condition follows them. Equality mirrors to itself.
      if (allowMirror && rhs is MOperand.Register) {
        (lhs, rhs) = (rhs, lhs);
        cc = MapPredicate(Mirrored(predicate))!.Value;
      } else {
        // Neither side is in a register - two memory cells, or a constant against one. Mirroring
        // cannot help when there is nothing to mirror ONTO, so the left operand is moved into a
        // register and the comparison proceeds unmirrored. One MOV, and only on the shape that
        // used to decline outright.
        var held = this.FreshVreg(cmp.Lhs.Type);
        var into = new MOperand.Register(held);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [into, lhs], MovEffect(into, lhs)));
        lhs = into;
      }
    }
    this._current.Instructions.Add(new MInstr(MOpcode.Cmp, [lhs, rhs],
      new MInstrEffect(WrittenRegs: [], ReadRegs: RegReadIndices(lhs, rhs), ReadsFlags: false, WritesFlags: true,
        ReadsMemory: lhs.IsMemoryAccess() || rhs.IsMemoryAccess(), WritesMemory: false)));
    return cc;
  }

  private Condition? ReturnedPredicate(IrFunction function)
    => this._target.Optimize && this._target.ReturnedConditions?.TryGetValue(function, out var predicate) == true
      ? MapPredicate(predicate) : null;

  private Condition? ReturnedBranch(IrCmp cmp) {
    var call = cmp.Lhs as IrCall ?? cmp.Rhs as IrCall;
    if (call?.Callee is not IrFunction callee || this.ReturnedPredicate(callee) is not { } condition
        || !ReferenceEquals(ReturnedConditionPlan.BranchConsumer(call), cmp))
      return null;
    return cmp.Pred == IrCmpPred.Eq ? (Condition)((byte)condition ^ 1) : condition;
  }

  private bool SelectTerminator(IrInstruction? terminator, IrCmp? folded, MBlock block) {
    switch (terminator) {
      case IrRet ret:
        return this.SelectRet(ret, block);
      case IrBr br:
        this._current.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(br.Target.Label)], MInstrEffect.None));
        this._current.Successors.Add(br.Target.Label);
        return true;
      case IrCondBr cond when ReturnedConditionConvention.BranchCall(cond) is { } use
          && use.Call.Callee is IrFunction { PrivateReturnCondition: { } predicate }:
        if (MapPredicate(predicate) is not { } returnedCondition)
          return this.Decline("branch: unsupported private returned predicate");
        var trueTarget = use.Invert ? cond.IfFalse : cond.IfTrue;
        var falseTarget = use.Invert ? cond.IfTrue : cond.IfFalse;
        this.EmitBranch(returnedCondition, trueTarget.Label);
        this._current.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(falseTarget.Label)],
          MInstrEffect.None));
        this._current.Successors.Add(trueTarget.Label);
        this._current.Successors.Add(falseTarget.Label);
        return true;
      case IrCondBr cond when folded is { } cmp:
        // a float compare branches on the x87 status it moved into the flags, exactly as an integer
        // one branches on its CMP - PB's -1/0 truth value is never built for an IF
        var selectedCondition = this.ReturnedBranch(cmp)
          ?? (cmp.Lhs.Type.IsFloat ? this.EmitFloatCompareFlags(cmp)
              : IsWideZeroCompare(cmp) ? this.EmitWideZeroCompareFlags(cmp)
              : this.EmitCompareForFlags(cmp, cmp.Pred));
        if (selectedCondition is not { } cc)
          return false;
        this._current.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(cond.IfTrue.Label)],
          new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false), cc));
        this._current.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(cond.IfFalse.Label)], MInstrEffect.None));
        this._current.Successors.Add(cond.IfTrue.Label);
        this._current.Successors.Add(cond.IfFalse.Label);
        return true;
      // Control does not get here, and the block already says so: RESUME jumps through a runtime cell
      // and never comes back, so the intrinsic has left a JmpIndirect behind. The IR still needs a
      // terminator on such a block, which is what this is - it emits nothing, and only when the block
      // really is closed already. An unreachable with no terminator in front of it would fall into
      // whatever follows, so that one still declines.
      case IrUnreachable when this._current.Instructions is [.., { IsTerminator: true }]:
        return true;
      // An unreachable block that is NOT already closed - the default arm of the GOSUB dispatch, which
      // a RETURN with nothing on the shadow stack would take - still needs an instruction that cannot
      // fall into whichever block is laid out next. Leaving the function is that instruction: it is
      // the one thing that is always available, always terminates, and is never taken.
      case IrUnreachable:
        this._current.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
        return true;
      // A branch whose condition is a VALUE rather than a compare it can fold - PB's -1/0 truth value
      // arriving from a materialized comparison, a logical operator, or a 32-bit compare that had to
      // build its answer in a register. Testing it against zero is what the direct emitter does too.
      case IrCondBr valued: {
        if (!this.TryOperand(valued.Condition, out var condition))
          return false;
        if (condition is not MOperand.Register) {
          if (condition is not (MOperand.Memory or MOperand.StackSlot or MOperand.DataCell or MOperand.ParamCell
              or MOperand.Immediate))
            return this.Decline("terminator: IrCondBr on a non-materializable condition");
          var held = new MOperand.Register(this.FreshVreg(valued.Condition.Type));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [held, condition], MovEffect(held, condition)));
          condition = held;
        }
        this.EmitCompare(condition, new MOperand.Immediate(0));
        this.EmitBranch(Condition.NotEqual, valued.IfTrue.Label);
        this._current.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(valued.IfFalse.Label)], MInstrEffect.None));
        this._current.Successors.Add(valued.IfTrue.Label);
        this._current.Successors.Add(valued.IfFalse.Label);
        return true;
      }
      case IrSwitch sw:
        return this.SelectSwitch(sw);
      // GOTO / GOSUB DWORD: the destination is a VALUE, so the branch is `JMP reg` and the block's
      // successors are the instruction's own target list - the labels the function has taken the
      // address of. Nothing here chooses between them; they are what the allocator's liveness reads
      // so that a value live into a computed label is still live when the jump lands there.
      case IrIndirectBr indirect: {
        if (!this.TryOperand(indirect.Address, out var address))
          return false;
        if (address is not MOperand.Register) {
          if (address is not (MOperand.Memory or MOperand.StackSlot or MOperand.DataCell or MOperand.ParamCell))
            return this.Decline("terminator: IrIndirectBr on an address that is not materializable");
          var target = new MOperand.Register(this.FreshVreg(IrType.Ptr));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [target, address], MovEffect(target, address)));
          address = target;
        }
        this._current.Instructions.Add(new MInstr(MOpcode.JmpIndirect, [address],
          new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: false,
            ReadsMemory: false, WritesMemory: false)));
        foreach (var target in indirect.Targets)
          AddSuccessor(this._current, target.Label);
        return true;
      }
      default:
        return this.Decline($"terminator: {terminator?.GetType().Name ?? "none"}"
          + (terminator is IrCondBr ? " (condition is not a folded compare)" : ""));
    }
  }

  /// <summary>
  /// An integer switch as an 8086 compare chain. Byte/word conditions compare each case directly.
  /// A dword condition first branches by high word, then compares the low word inside that group;
  /// this keeps equality bit-exact without pretending the 16-bit target has a 32-bit CMP.
  /// </summary>
  private bool SelectSwitch(IrSwitch sw) {
    if (!sw.Condition.Type.IsInteger || sw.Condition.Type.Bits is not (8 or 16 or 32))
      return this.Decline($"switch: condition {sw.Condition.Type} is not a supported integer width");
    foreach (var (value, _) in sw.Cases)
      if (!sw.IsCaseValueRepresentable(value))
        return this.Decline($"switch: case {value} does not fit {sw.Condition.Type}");

    if (sw.Condition is IrConstantInt constant) {
      var target = sw.TargetFor(constant.Value);
      this.EmitJump(target.Label);
      AddSuccessor(this._current, target.Label);
      return true;
    }

    // a shape that dispatches in constant (or logarithmic) time rather than a compare per case, when
    // the case set and the objective warrant one - see InstructionSelector.Dispatch.cs
    if (this.TrySelectDispatch(sw))
      return true;

    return sw.Condition.Type.Bits == 32
      ? this.SelectWideSwitch(sw)
      : this.SelectNarrowSwitch(sw);
  }

  private bool SelectNarrowSwitch(IrSwitch sw) {
    if (!this.TryOperand(sw.Condition, out var condition))
      return false;
    if (condition is not MOperand.Register conditionRegister) {
      if (!this.TryMaterializeScalar(condition, sw.Condition.Type, out conditionRegister))
        return this.Decline("switch: condition is not materializable");
    }

    var dispatch = this._current;
    this.EmitEqualityChain(dispatch, conditionRegister,
      sw.Cases.Select(item => ((MOperand)SwitchImmediate(sw.Condition.Type, item.Value), item.Target.Label)).ToList(),
      sw.DefaultTarget.Label, "switch");
    this._current = dispatch;                    // phi copies belong before the IR predecessor's dispatch
    return true;
  }

  /// <summary>
  /// Groups dword cases by their high word. The dispatch block chooses a group; that group's block
  /// compares low words and otherwise reaches the default. Phi copies for every IR successor remain
  /// in the dispatch block, before its first branch, which preserves the selector's existing
  /// out-of-SSA model across the introduced machine-only blocks.
  /// </summary>
  private bool SelectWideSwitch(IrSwitch sw) {
    if (!this.TryOperandPair(sw.Condition, out var low, out var high)
        || low is not MOperand.Register lowRegister || high is not MOperand.Register highRegister)
      return this.Decline("switch: dword condition has no register pair");

    var dispatch = this._current;
    var groups = sw.Cases
      .Select(item => {
        var bits = unchecked((uint)item.Value);
        return (High: (ushort)(bits >> 16), Low: (ushort)bits, item.Target);
      })
      .GroupBy(item => item.High)
      .ToList();
    var checks = new List<(ushort High, MBlock Block, IReadOnlyList<(MOperand Value, string Target)> Cases)>();

    foreach (var group in groups) {
      var check = new MBlock($"{dispatch.Label}.switch.low{this._splitCount++}");
      this._function.Blocks.Add(check);
      checks.Add((group.Key, check, group
        .Select(item => ((MOperand)WordImmediate(item.Low), item.Target.Label))
        .ToList()));
    }
    this.EmitEqualityChain(dispatch, highRegister,
      checks.Select(item => ((MOperand)WordImmediate(item.High), item.Block.Label)).ToList(),
      sw.DefaultTarget.Label, "switch.high");

    foreach (var (_, check, cases) in checks)
      this.EmitEqualityChain(check, lowRegister, cases, sw.DefaultTarget.Label, "switch.low");
    this._current = dispatch;                    // phi copies belong before the IR predecessor's dispatch
    return true;
  }

  /// <summary>
  /// Emits one equality decision per machine block. Keeping each <c>Jcc/Jmp</c> pair trailing is a
  /// correctness requirement: the scheduler treats only trailing terminators as pinned, so a flat
  /// chain could move work or phi copies past an earlier taken branch.
  /// </summary>
  private void EmitEqualityChain(MBlock first, MOperand.Register condition,
      IReadOnlyList<(MOperand Value, string Target)> cases, string defaultTarget, string labelStem) {
    var blocks = new List<MBlock> { first };
    for (var i = 1; i < cases.Count; ++i) {
      var next = new MBlock($"{first.Label}.{labelStem}{this._splitCount++}");
      this._function.Blocks.Add(next);
      blocks.Add(next);
    }

    for (var i = 0; i < cases.Count; ++i) {
      this._current = blocks[i];
      var (value, target) = cases[i];
      this.EmitCompare(condition, value);
      this.EmitBranch(Condition.Equal, target);
      AddSuccessor(this._current, target);
      var next = i + 1 < blocks.Count ? blocks[i + 1].Label : defaultTarget;
      this.EmitJump(next);
      AddSuccessor(this._current, next);
    }

    if (cases.Count > 0)
      return;
    this._current = first;
    this.EmitJump(defaultTarget);
    AddSuccessor(first, defaultTarget);
  }

  private void EmitJump(string target)
    => this._current.Instructions.Add(new MInstr(MOpcode.Jmp,
      [new MOperand.LabelRef(target)], MInstrEffect.None));

  private static void AddSuccessor(MBlock block, string target) {
    if (!block.Successors.Contains(target, System.StringComparer.Ordinal))
      block.Successors.Add(target);
  }

  private static MOperand.Immediate WordImmediate(ushort value)
    => new(unchecked((short)value));

  private static MOperand.Immediate SwitchImmediate(IrType type, long value)
    => type.Bits == 8
      ? new(unchecked((sbyte)value))
      : WordImmediate(unchecked((ushort)value));

  /// <summary>The read-operand indices for a two-operand CMP: operand 0 (the left) and operand 1 when it is a register.</summary>
  private static int[] RegReadIndices(MOperand left, MOperand right)
    => right is MOperand.Register ? [0, 1] : left is MOperand.Register ? [0] : [];

  /// <summary>
  /// The predicate that asks the same question with the operands the other way round: the one to use
  /// after swapping them. Note this is the MIRROR, not the negation - <c>Slt</c> becomes <c>Sgt</c>
  /// and not <c>Sge</c>, because swapping the sides does not change what counts as true.
  /// </summary>
  private static IrCmpPred Mirrored(IrCmpPred pred) => pred switch {
    IrCmpPred.Slt => IrCmpPred.Sgt,
    IrCmpPred.Sgt => IrCmpPred.Slt,
    IrCmpPred.Sle => IrCmpPred.Sge,
    IrCmpPred.Sge => IrCmpPred.Sle,
    IrCmpPred.Ult => IrCmpPred.Ugt,
    IrCmpPred.Ugt => IrCmpPred.Ult,
    IrCmpPred.Ule => IrCmpPred.Uge,
    IrCmpPred.Uge => IrCmpPred.Ule,
    _ => pred,                     // Eq and Ne are their own mirror
  };

  private static Condition? MapPredicate(IrCmpPred pred) => pred switch {
    IrCmpPred.Eq => Condition.Equal,
    IrCmpPred.Ne => Condition.NotEqual,
    IrCmpPred.Slt => Condition.Less,
    IrCmpPred.Sle => Condition.LessOrEqual,
    IrCmpPred.Sgt => Condition.Greater,
    IrCmpPred.Sge => Condition.GreaterOrEqual,
    IrCmpPred.Ult => Condition.Below,
    IrCmpPred.Ule => Condition.BelowOrEqual,
    IrCmpPred.Ugt => Condition.Above,
    IrCmpPred.Uge => Condition.AboveOrEqual,
    _ => null,                     // float predicates: not in this increment
  };

  private static Condition? MapFloatPredicate(IrCmpPred pred) => pred switch {
    IrCmpPred.Foeq => Condition.Equal,
    IrCmpPred.Fone => Condition.NotEqual,
    IrCmpPred.Folt => Condition.Below,
    IrCmpPred.Fole => Condition.BelowOrEqual,
    IrCmpPred.Fogt => Condition.Above,
    IrCmpPred.Foge => Condition.AboveOrEqual,
    _ => null,
  };

  private bool SelectInstruction(IrInstruction instr, MBlock block) {
    if (this.RefusesMbf(instr))
      return false;
    switch (instr) {
      // MBF: the load and the FPToMbf cast emit NOTHING - the work happens at the conversion and at
      // the store, which are the only points where both the cell and the value are known.
      case IrLoad { Type.IsMbf: true }:
      case IrCast { Op: IrCastOp.FPToMbf }:
        return true;
      case IrCast { Op: IrCastOp.MbfToFP } mbfLoad:
        return this.SelectMbfLoad(mbfLoad);
      case IrStore { Value: IrCast { Op: IrCastOp.FPToMbf } } mbfStore:
        return this.SelectMbfStore(mbfStore);
      case IrFNeg neg:
        return this.SelectFloatNegation(neg);
      case IrBinary bin when bin.Type.IsFloat:
        return this.SelectFloatBinary(bin);
      case IrLoad load when load.Type.IsFloat:
        return this.SelectFloatLoad(load);
      case IrLoad load when IsQuad(load.Type):
        return this.SelectQwordLoad(load);
      case IrStore store when IsQuad(store.Value.Type):
        return this.SelectQwordStore(store);
      case IrStore store when store.Value.Type.IsFloat:
        return this.SelectFloatStore(store);
      case IrBinary bin:
        return this.SelectBinary(bin, block);
      case IrAlloca alloca:
        return this.SelectAlloca(alloca, block);
      case IrLoad load:
        return this.SelectLoad(load, block);
      case IrStore store:
        return this.SelectStore(store, block);
      case IrGep gep:
        return this.SelectGep(gep, block);
      // a far pointer is not a value on this target - it is two of them, and there is no register pair
      // to put them in that a later use could still read as one address. It is formed at the point of
      // use instead (see PointerMemory), so the instruction itself emits nothing; a use that is not a
      // load or a store finds no register for it and declines, which is the intended answer.
      case IrFarPtr:
        return true;
      case IrInlineAsm asm:
        return this.SelectInlineAsm(asm);
      case IrRet ret:
        return this.SelectRet(ret, block);
      case IrCall call:
        return this.SelectCall(call, block);
      case IrCast cast:
        return this.SelectCast(cast, block);
      case IrCmp cmp:
        return this.SelectCmpValue(cmp);
      case IrSelect sel:
        return this.SelectSelect(sel);
      default:
        return this.Decline($"instruction: {instr.GetType().Name}");   // unsupported construct - decline the whole function
    }
  }

  private bool SelectBinary(IrBinary bin, MBlock block) {
    if (bin.IsFloatOp)
      return this.Decline($"binary: float {bin.Op}");
    if (this._byteSwaps.TryGetValue(bin, out var swapSource))
      return this.SelectByteSwap(bin, swapSource);
    if (this.TrySelectBranchlessAbs(bin) || this.TrySelectBranchlessSgn(bin))
      return true;
    if (bin.Op is IrBinaryOp.SDiv or IrBinaryOp.SRem)
      return this.SelectDivide(bin, block);
    // A 32-bit UNSIGNED divide has its own runtime entries beside the signed pair, on the identical
    // DX:AX / CX:BX convention - a DWORD divides unsigned, which is a different answer rather than
    // the same one reached differently. The 16-bit unsigned form still declines: that one is DIV
    // against a zero-extended dividend rather than a call, and it has no entry to borrow.
    if (bin.Op is IrBinaryOp.UDiv or IrBinaryOp.URem && IsWide(bin.Type))
      return this.SelectWideRuntimeBinary(bin, bin.Op == IrBinaryOp.UDiv ? "rt_uldiv" : "rt_ulmod");
    // ...and a QWORD's, beside the signed rt_qdiv/rt_qmod on the same rt_q0/rt_q1 cells
    if (bin.Op is IrBinaryOp.UDiv or IrBinaryOp.URem && IsQuad(bin.Type))
      return this.SelectQwordRuntimeCall(bin, bin.Op == IrBinaryOp.UDiv ? "rt_qudiv" : "rt_qumod");
    if (!TryMapBinary(bin.Op, out var opcode))
      return this.Decline($"binary: {bin.Op}");   // 16-bit unsigned divide / remainder
    if (IsQuad(bin.Type))
      return this.TrySelectUnsignedLongMulHigh(bin) || this.SelectQwordBinary(bin, opcode);
    if (opcode == MOpcode.Sub && bin.Lhs is IrConstantInt { IsZero: true }
        && bin.Type.IsInteger && bin.Type.Bits is 8 or 16)
      return this.TryOperand(bin.Rhs, out var operand) && this.EmitNativeNegation(bin, operand);
    if (opcode == MOpcode.Imul && this.TryDecomposeConstantMultiply(bin))
      return true;
    if (IsWide(bin.Type))
      return this.SelectWideBinary(bin, opcode, block);
    // a byte multiply as well: the two-operand IMUL has no byte form on any part, and below the 386
    // it has no register form at all, so the accumulator is the only multiply there is
    if (opcode == MOpcode.Imul && bin.Type.Bits is 8 or 16)
      return this.SelectAccumulatorMultiply(bin);
    if (opcode == MOpcode.Imul)
      return this.Decline($"binary: {bin.Op} {bin.Type} has no accumulator multiply");

    // two-address form: dest = lhs; dest <op>= rhs
    var dest = this.FreshVreg(bin.Type);
    this._vregs[bin] = dest;
    var destOp = new MOperand.Register(dest);
    if (!this.TryOperand(bin.Lhs, out var lhs) || !this.TryOperand(bin.Rhs, out var rhs))
      return false;
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, lhs], MovEffect(destOp, lhs)));
    // a shift by a constant takes whichever of the 8086's two forms the count fits; anything else -
    // a count the program computed, or a literal outside the immediate encoding's own window - reads
    // the count from CL and nowhere else
    if (opcode is MOpcode.Shl or MOpcode.Shr or MOpcode.Sar)
      return rhs is MOperand.Immediate { Value: >= 1 and <= 31 } literal
        ? this.SelectConstantShift(opcode, destOp, (int)literal.Value, bin.Type)
        : this.SelectVariableShift(opcode, destOp, rhs, bin.Type);
    this._current.Instructions.Add(new MInstr(opcode, [destOp, rhs],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: rhs is MOperand.Register ? [0, 1] : [0],
        ReadsFlags: false, WritesFlags: true, ReadsMemory: rhs.IsMemoryAccess(), WritesMemory: false)));
    return true;
  }

  /// <summary>
  /// A byte- or word-wide shift whose COUNT the immediate form cannot carry: one the program computed,
  /// or a literal outside the encoding's own 1..31 window. The 8086 has exactly one other form and it
  /// reads the count from <c>CL</c>, so the count is staged there and the shift names that register;
  /// the destination stays wherever the allocator put it.
  ///
  /// <para>
  /// Both cases used to end the COMPILATION rather than the statement. A computed count reached
  /// <see cref="Asm.Assembler"/> in whatever register the allocator had chosen ("variable shift counts
  /// must be in CL") and a literal 32 or 40 reached it as an immediate ("shift count must be 1..31") -
  /// so <c>SHIFT RIGHT a%, n%</c> and <c>SHIFT LEFT a%, 32</c> threw out of the back end. No corpus
  /// program does either at 16 bits; the ones that shift by a runtime count are 32- and 64-bit, where
  /// <see cref="SelectWideShift"/> declines instead, because a register pair has to walk a bit per step
  /// and that needs a loop.
  /// </para>
  ///
  /// <para>
  /// The <c>CL</c> form is also what the DIRECT emitter writes for every narrow shift, count constant
  /// or not (<c>CodeGenerator.EmitShiftRotate</c>), so an out-of-window count answers the same way on
  /// both paths - whatever the part does with a count it was never masked to.
  /// </para>
  ///
  /// <para>
  /// The staging move writes a physical register, which is what <c>PinnedByIndex</c> reads to keep the
  /// destination (and anything else live here) out of <c>CX</c>; the clobber on both instructions says
  /// the same thing to the scheduler, so nothing lands between the staging and its reader.
  /// </para>
  /// </summary>
  private bool SelectVariableShift(MOpcode opcode, MOperand.Register destination, MOperand count, IrType type) {
    var staged = RegSize(type) == MRegSize.Byte ? Pinned(Reg.CL, MRegSize.Byte) : Pinned(Reg.CX);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [staged, count], MovEffect(staged, count),
      condition: null, clobbers: [Reg.CX]));
    this._current.Instructions.Add(new MInstr(opcode, [destination, Pinned(Reg.CL, MRegSize.Byte)],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [0, 1], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false),
      condition: null, clobbers: [Reg.CX]));
    return true;
  }

  /// <summary>
  /// How many single-bit shifts are emitted rather than staging the count into <c>CL</c>. Four is the
  /// direct emitter's own threshold ("1-shifts up to four, CL beyond - never the 186+ immediate form",
  /// <c>CodeGenerator.EmitShiftLeft</c>), and matching it is what keeps a shift the same size on both
  /// paths: a fifth <c>D1</c> costs two bytes and the <c>CL</c> staging costs three.
  /// </summary>
  private const int _MAX_UNROLLED_SHIFT = 4;

  /// <summary>
  /// A byte- or word-wide shift by a CONSTANT count, in a form the DECLARED part actually has.
  ///
  /// <para>
  /// The 8086 has exactly two shift encodings: by one (<c>D0</c>/<c>D1</c>) and by <c>CL</c>
  /// (<c>D2</c>/<c>D3</c>). The shift-by-immediate <c>C0</c>/<c>C1</c> is an <b>80186</b> instruction,
  /// and this selector emitted it for every count above one - so under the default <c>$CPU 8086</c> a
  /// routed program shifting by four produced bytes the declared part cannot execute. That was true of
  /// three separate selections (this one, the subscript scaling in <see cref="TryGepOffset"/>, and the
  /// sign smear in <c>SelectCast</c>) and it is the same class of defect as the <c>0F AF</c> multiply
  /// <see cref="SelectAccumulatorMultiply"/> replaced: no oracle here can see it, because
  /// <c>Cpu8086</c> implements <c>C0</c>/<c>C1</c> and DOSBox emulates a 386.
  /// </para>
  ///
  /// <para>
  /// So a small count becomes repeated single-bit shifts and a larger one goes through <c>CL</c> -
  /// exactly the rule the direct emitter states - while an 80186-or-later target keeps the compact
  /// immediate form. The threshold matters because the <c>CL</c> form is not free: it pins <c>CX</c>
  /// across the staging and the shift, and subscript scaling is one of the hottest shapes the
  /// allocator sees.
  /// </para>
  /// </summary>
  /// <summary>
  /// Turns a word register holding a value into that value's SIGN, smeared over all sixteen bits -
  /// <c>0FFFFh</c> when it is negative and zero when it is not, which is the high half of a
  /// sign-extension to a register pair.
  ///
  /// <para>
  /// Written as <c>ADD r,r; SBB r,r</c> rather than the obvious <c>SAR r,15</c>, and not to save a
  /// byte: <c>SAR r,15</c> is <c>C1</c>, an <b>80186</b> encoding, and this is the one shift count in
  /// the selector too large for <see cref="_MAX_UNROLLED_SHIFT"/> single-bit steps. Staging 15 into
  /// <c>CL</c> would be legal but would put a <c>CX</c> clobber on every widening of an INTEGER to a
  /// LONG - one of the shapes the allocator meets most often. The pair costs the same four bytes as
  /// the <c>CL</c> form, needs no register, and runs on every part: the <c>ADD</c> leaves the sign bit
  /// in <c>CF</c> and the <c>SBB</c> of a register from itself is <c>-CF</c>.
  /// </para>
  ///
  /// <para>
  /// The two are joined by the FLAGS, which the scheduler models: the <c>SBB</c> declares
  /// <c>ReadsFlags</c> and the <c>ADD</c> <c>WritesFlags</c>, exactly as the <c>SHL</c>/<c>RCL</c>
  /// steps of <see cref="SelectWideShift"/> are joined, so nothing that writes flags can be moved
  /// between them.
  /// </para>
  /// </summary>
  private void EmitSignSmear(MOperand.Register register) {
    this._current.Instructions.Add(new MInstr(MOpcode.Add, [register, register],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [0, 1], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
    this._current.Instructions.Add(new MInstr(MOpcode.Sbb, [register, register],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [0, 1], ReadsFlags: true, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
  }

  /// <summary>
  /// A word replaced by its sign smeared through every bit. <c>SAR r,15</c> is an 80186 encoding, so
  /// below it the word is doubled and subtracted from itself with the carry (<c>ADD r,r / SBB r,r</c>).
  /// </summary>
  private void SmearSign(MOperand.Register register) {
    if (this._target.Cpu186OrLater)
      this.Add(MOpcode.Sar, register, new MOperand.Immediate(15));
    else
      this.EmitSignSmear(register);
  }

  private bool SelectConstantShift(MOpcode opcode, MOperand.Register destination, int count, IrType type) {
    // an arithmetic shift by all but the sign bit IS the sign smear - four bytes, no CL, any CPU -
    // and it is exactly what division by a power of two computes first
    if (this._target.Optimize && opcode == MOpcode.Sar && type.Bits == 16 && count == 15
        && destination.Reg.Size == MRegSize.Word) {
      this.EmitSignSmear(destination);
      return true;
    }
    if (count == 1 || this._target.Cpu186OrLater) {
      this.Add(opcode, destination, new MOperand.Immediate(count));
      return true;
    }
    if (count > _MAX_UNROLLED_SHIFT)
      return this.SelectVariableShift(opcode, destination, new MOperand.Immediate(count), type);
    var one = new MOperand.Immediate(1);
    for (var step = 0; step < count; ++step)
      this.Add(opcode, destination, one);
    return true;
  }

  /// An optimized 386 applies a QUAD bitwise operation as two dword halves. QUAD values already live
  /// in exact eight-byte frame cells because four allocatable word registers would consume the whole
  /// 16-bit register file; EAX is therefore only an instruction-local bridge between those cells.
  /// Its AX overlap is declared as a clobber so allocation cannot keep a live word there.
  /// </summary>
  /// <summary>
  /// A QUAD bitwise operation on a target without an optimized 386, done the way the direct emitter
  /// does it: through the runtime's own <c>rt_q0 = rt_q0 OP rt_q1</c> routines.
  ///
  /// <para>
  /// The inline word-wise form would work - a bitwise operator has no carry between its halves, so
  /// four steps compute what a 386 does in two - but <c>BackendQuadPrintTests</c> states the policy
  /// outright: the baseline path stays with the direct emitter's QUAD runtime call. On an 8086 that
  /// is twelve instructions against one, which is a real cost under <c>$OPTIMIZE SIZE</c>, and both
  /// paths emit into ONE image, so a routed QUAD `OR` expanding inline while a directly emitted one
  /// calls <c>rt_qor</c> is two answers to a question that should have one shape.
  /// </para>
  /// <para>
  /// So the routing is what changes, not the code that gets emitted. The operands are copied into the
  /// runtime's two eight-byte cells a word at a time, the routine is called, and the answer is copied
  /// out of <c>rt_q0</c>. The routine preserves registers; the clobber list is the ordinary
  /// caller-saved set regardless, because claiming FEWER clobbers than a call really makes is the one
  /// direction that miscompiles.
  /// </para>
  /// </summary>
  /// <summary>The QUAD operations the x87 performs directly; divide and remainder are not among them.</summary>
  private static readonly Dictionary<IrBinaryOp, MOpcode> _qwordX87Ops = new() {
    [IrBinaryOp.Add] = MOpcode.Faddp,
    [IrBinaryOp.Sub] = MOpcode.Fsubp,
    [IrBinaryOp.Mul] = MOpcode.Fmulp,
  };

  /// <summary>
  /// <c>FILD lhs; FILD rhs; F&lt;op&gt;P; FISTP result</c> - the same stack form
  /// <see cref="SelectFloatBinary"/> uses, over integers. Pushing the left operand first leaves it in
  /// ST(1), which is the order the popping arithmetic computes (<c>FSUBP</c> is ST(1) - ST(0)), so
  /// subtraction comes out the right way round.
  /// </summary>
  private bool SelectQwordX87(IrBinary bin, MOpcode opcode) {
    if (!this.TryQwordSlot(bin.Lhs, out var lhs) || !this.TryQwordSlot(bin.Rhs, out var rhs))
      return false;

    this.EmitX87(MOpcode.Fild, new MOperand.StackSlot(lhs, MRegSize.Qword), reads: true);
    this.EmitX87(MOpcode.Fild, new MOperand.StackSlot(rhs, MRegSize.Qword), reads: true);
    // The operation touches neither memory nor registers; what it touches is the x87 stack, which the
    // scheduler orders by opcode (MOpcodes.UsesX87) because no effect descriptor can name it.
    this._current.Instructions.Add(new MInstr(opcode, [], MInstrEffect.None));

    var result = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[bin] = result;
    this.EmitX87(MOpcode.Fistp, new MOperand.StackSlot(result, MRegSize.Qword), reads: false);
    return true;
  }

  private bool SelectQwordRuntimeCall(IrBinary bin, string label) {
    if (!this.TryQwordSlot(bin.Lhs, out var lhs) || !this.TryQwordSlot(bin.Rhs, out var rhs))
      return false;

    var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
    void Copy(MOperand from, MOperand to) {
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [ax, from],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
          ReadsMemory: true, WritesMemory: false)));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [to, ax],
        new MInstrEffect(WrittenRegs: [], ReadRegs: [1], ReadsFlags: false, WritesFlags: false,
          ReadsMemory: false, WritesMemory: true)));
    }

    for (var offset = 0; offset < 8; offset += 2) {
      Copy(new MOperand.StackSlot(lhs, MRegSize.Word, offset), new MOperand.DataCell("rt_q0", offset, MRegSize.Word));
      Copy(new MOperand.StackSlot(rhs, MRegSize.Word, offset), new MOperand.DataCell("rt_q1", offset, MRegSize.Word));
    }

    this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef(label)],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: _callClobbers));

    var result = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[bin] = result;
    for (var offset = 0; offset < 8; offset += 2)
      Copy(new MOperand.DataCell("rt_q0", offset, MRegSize.Word), new MOperand.StackSlot(result, MRegSize.Word, offset));
    return true;
  }

  private bool SelectQwordBinary(IrBinary bin, MOpcode opcode) {
    if (opcode is MOpcode.Shl or MOpcode.Shr or MOpcode.Sar)
      return this.SelectQwordShift(bin, opcode);
    if (opcode is MOpcode.And or MOpcode.Or or MOpcode.Xor
        && this._target is not { Cpu386OrLater: true, Optimize: true })
      return this.SelectQwordRuntimeCall(bin, opcode switch {
        MOpcode.And => "rt_qand",
        MOpcode.Or => "rt_qor",
        _ => "rt_qxor",
      });
    // A QWORD's add, subtract and multiply leave the x87, which reads every operand signed: the two
    // wrap modulo 2^64 as a carry chain, the product as the runtime's word-by-word multiply. Under
    // pb36 a QUAD's do too - the low 64 bits of a sum or product are the same for both signs - since
    // the x87 stores the integer indefinite (-2^63) for any result outside the QUAD range, where
    // every other target wraps (QUAD minimum - 1 is the maximum).
    var wraps = IsQword(bin.Type) || this._target.WrappingQuadArithmetic;
    if (wraps && opcode is MOpcode.Add or MOpcode.Sub)
      return this.SelectQwordCarryChain(bin, opcode);
    if (wraps && bin.Op == IrBinaryOp.Mul)
      return this.SelectQwordRuntimeCall(bin, "rt_qmul");
    // Add, Sub and Mul go on the x87, which is where the direct emitter does them too: an 80-bit
    // mantissa carries a 64-bit integer exactly, so FILD/F<op>P/FISTP is the arithmetic and not an
    // approximation of it. (This is the same FISTP whose ROUNDING made FIX wrong - it cannot round
    // here, because every value it stores is an integer the register already holds exactly.)
    if (_qwordX87Ops.TryGetValue(bin.Op, out var x87))
      return this.SelectQwordX87(bin, x87);
    // Divide and remainder are not x87 operations at all - BASIC's \ truncates toward zero over 64
    // bits - so they take the runtime's own routines, the same pair the direct emitter calls.
    if (bin.Op is IrBinaryOp.SDiv or IrBinaryOp.SRem)
      return this.SelectQwordRuntimeCall(bin, bin.Op == IrBinaryOp.SDiv ? "rt_qdiv" : "rt_qmod");
    if (opcode is not (MOpcode.And or MOpcode.Or or MOpcode.Xor))
      return this.Decline($"64-bit binary: {bin.Op} (needs the direct runtime path)");
    if (!this.TryQwordSlot(bin.Lhs, out var lhs) || !this.TryQwordSlot(bin.Rhs, out var rhs))
      return false;

    var result = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[bin] = result;
    var eax = new MOperand.Register(MReg.Physical_(Reg.EAX, MRegSize.Dword));
    Reg[] clobbers = [Reg.AX];
    for (var offset = 0; offset <= 4; offset += 4) {
      var left = new MOperand.StackSlot(lhs, MRegSize.Dword, offset);
      var right = new MOperand.StackSlot(rhs, MRegSize.Dword, offset);
      var destination = new MOperand.StackSlot(result, MRegSize.Dword, offset);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [eax, left],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
          ReadsMemory: true, WritesMemory: false), condition: null, clobbers: clobbers));
      this._current.Instructions.Add(new MInstr(opcode, [eax, right],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
          ReadsMemory: true, WritesMemory: false), condition: null, clobbers: clobbers));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, eax],
        new MInstrEffect(WrittenRegs: [], ReadRegs: [1], ReadsFlags: false, WritesFlags: false,
          ReadsMemory: false, WritesMemory: true), condition: null, clobbers: clobbers));
    }
    return true;
  }

  /// <summary>
  /// An optimized 386 shifts a QUAD by moving its two dword halves through EDX:EAX. Counts 1..31 can
  /// cross the half boundary with one SHLD/SHRD and one ordinary shift; zero and counts at least 32
  /// stay on the direct path because the processor masks them and would change BASIC's loop semantics.
  /// </summary>
  private bool SelectQwordShift(IrBinary bin, MOpcode opcode) {
    // An ARITHMETIC right shift is not this: BASIC's SHIFT RIGHT is logical on both paths, and a sign
    // smeared across the words is a different operation that nothing here asked for.
    // Both - pb36's '>>' of a QUAD and a count the program computes - shift a bit per pass instead.
    if (opcode is not (MOpcode.Shl or MOpcode.Shr) || WideShiftCount(bin.Rhs) is not { } count || count < 0)
      return this.SelectQwordShiftLoop(bin, opcode);
    if (this._target is not { Cpu386OrLater: true, Optimize: true } || count is < 1 or > 31)
      return this.SelectQwordShiftByWords(bin, opcode, count);
    if (!this.TryQwordSlot(bin.Lhs, out var source))
      return false;

    var result = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[bin] = result;
    var eax = new MOperand.Register(MReg.Physical_(Reg.EAX, MRegSize.Dword));
    var edx = new MOperand.Register(MReg.Physical_(Reg.EDX, MRegSize.Dword));
    var immediate = new MOperand.Immediate(count);
    Reg[] clobbers = [Reg.AX, Reg.DX];
    this._current.Instructions.Add(new MInstr(MOpcode.Mov,
      [eax, new MOperand.StackSlot(source, MRegSize.Dword)],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: true, WritesMemory: false), condition: null, clobbers: clobbers));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov,
      [edx, new MOperand.StackSlot(source, MRegSize.Dword, 4)],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: true, WritesMemory: false), condition: null, clobbers: clobbers));

    var (doubleOpcode, doubleDestination, doubleSource, singleOpcode, singleDestination) =
      opcode == MOpcode.Shl
        ? (MOpcode.Shld, edx, eax, MOpcode.Shl, eax)
        : (MOpcode.Shrd, eax, edx, MOpcode.Shr, edx);
    this._current.Instructions.Add(new MInstr(doubleOpcode,
      [doubleDestination, doubleSource, immediate],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [0, 1], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false), condition: null, clobbers: clobbers));
    this._current.Instructions.Add(new MInstr(singleOpcode, [singleDestination, immediate],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false), condition: null, clobbers: clobbers));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov,
      [new MOperand.StackSlot(result, MRegSize.Dword), eax],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [1], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: false, WritesMemory: true), condition: null, clobbers: clobbers));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov,
      [new MOperand.StackSlot(result, MRegSize.Dword, 4), edx],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [1], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: false, WritesMemory: true), condition: null, clobbers: clobbers));
    return true;
  }

  /// <summary>
  /// A QUAD shift by a constant count, on any processor and with the optimizer off: each result word
  /// is built out of the one or two source words that reach it.
  ///
  /// <para>
  /// A shift by <c>n</c> moves every bit <c>n / 16</c> whole words along and then <c>n % 16</c> bits
  /// within the word, so result word <c>i</c> is one source word shifted by that remainder with the
  /// neighbour's departing bits shifted in from the other end. Where the remainder is zero the
  /// neighbour contributes nothing and the word is copied - which also avoids asking the hardware for
  /// a shift by sixteen, the one count a word shift cannot express (the 8086 does not mask it and
  /// every later part does, so it is not even one answer).
  /// </para>
  /// <para>
  /// It replaces a decline. The only 64-bit shift the selector took was the optimized-386 SHLD form,
  /// so <c>SHIFT LEFT x&amp;&amp;, 5</c> without <c>$CPU 80386</c> refused the whole function and the
  /// direct emitter compiled it as a per-bit RCL/RCR chain, CX times round a loop. The two agree
  /// where it matters: a count of zero leaves the value (the loop's JCXZ), and a count of 64 or more
  /// clears it (every bit walked off the end), which is what indexing off the end of the word run
  /// gives here.
  /// </para>
  /// <para>
  /// A RUNTIME count, and an arithmetic shift, take <see cref="SelectQwordShiftLoop"/> instead.
  /// </para>
  /// </summary>
  private bool SelectQwordShiftByWords(IrBinary bin, MOpcode opcode, long count) {
    if (!this.TryQwordSlot(bin.Lhs, out var source))
      return false;

    var result = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[bin] = result;
    const int words = 4;
    var left = opcode == MOpcode.Shl;
    var wholeWords = (int)Math.Min(count / 16, words);
    var bits = (int)(count % 16);

    // Every word is computed before any is stored: the source and the result are different cells, so
    // this is not an aliasing requirement - it just keeps the reads together and the writes together.
    var computed = new MOperand.Register[words];
    for (var i = 0; i < words; ++i) {
      // the source words whose bits land in result word i - the second one only when a partial shift
      // makes the neighbour's top (or bottom) bits cross the boundary
      var primary = left ? i - wholeWords : i + wholeWords;
      var carried = left ? primary - 1 : primary + 1;
      var value = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
      computed[i] = value;

      if (primary is < 0 or >= words) {             // nothing reaches this word: it is zeroed
        var zero = new MOperand.Immediate(0);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [value, zero], MovEffect(value, zero)));
        continue;
      }

      var primaryCell = new MOperand.StackSlot(source, MRegSize.Word, primary * 2);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [value, primaryCell], MovEffect(value, primaryCell)));
      if (bits == 0)
        continue;                                   // a whole number of words: the word is copied

      // through SelectConstantShift: a shift by an immediate other than one is an 80186 encoding
      if (!this.SelectConstantShift(opcode, value, bits, IrType.I16))
        return false;
      if (carried is < 0 or >= words)
        continue;                                   // no neighbour to take the crossing bits from

      var neighbour = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
      var carriedCell = new MOperand.StackSlot(source, MRegSize.Word, carried * 2);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [neighbour, carriedCell],
        MovEffect(neighbour, carriedCell)));
      if (!this.SelectConstantShift(left ? MOpcode.Shr : MOpcode.Shl, neighbour, 16 - bits, IrType.I16))
        return false;
      this._current.Instructions.Add(new MInstr(MOpcode.Or, [value, neighbour],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [0, 1], ReadsFlags: false, WritesFlags: true,
          ReadsMemory: false, WritesMemory: false)));
    }

    for (var i = 0; i < words; ++i) {
      var cell = new MOperand.StackSlot(result, MRegSize.Word, i * 2);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [cell, computed[i]],
        new MInstrEffect(WrittenRegs: [], ReadRegs: [1], ReadsFlags: false, WritesFlags: false,
          ReadsMemory: false, WritesMemory: true)));
    }
    return true;
  }

  /// <summary>A qword cell for a loaded/derived QUAD, or a newly staged literal.</summary>
  private bool TryQwordSlot(IrValue value, out int slot) {
    if (this._qslots.TryGetValue(value, out slot))
      return true;
    if (this._qwordParams.TryGetValue(value, out var parameter)) {
      // Copy the caller-owned qword into a private SSA cell on first use. Four word moves avoid
      // inventing a 64-bit GP-register representation and preserve the exact incoming bits.
      slot = this._function.StackSlots.Count;
      this._function.StackSlots.Add(8);
      this._qslots[value] = slot;
      // The cell has to dominate EVERY use, and a first use outside the entry block does not: a
      // QUAD parameter read under an IF and again at the join (or by a phi on the entry edge) found
      // the cell written only on the IF's path. Such a copy goes to the end of the entry block.
      var hoisted = this._entryExit is not null && this._selecting is not null
        && !ReferenceEquals(this._selecting, this._selecting.Parent?.Entry);
      var resume = this._current;
      if (hoisted)
        this._current = new MBlock("qword.param");
      for (var offset = 0; offset < 8; offset += 2) {
        // One SSA definition per copied word. Reusing a virtual register here would create four
        // definitions for one vreg and break the allocator's single-definition invariant.
        var scratch = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
        var source = new MOperand.ParamCell(parameter.ArgumentIndex, parameter.ByteDelta + offset, MRegSize.Word);
        var destination = new MOperand.StackSlot(slot, MRegSize.Word, offset);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [scratch, source], MovEffect(scratch, source)));
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, scratch],
          new MInstrEffect(WrittenRegs: [], ReadRegs: [1], ReadsFlags: false, WritesFlags: false,
            ReadsMemory: false, WritesMemory: true)));
      }
      if (hoisted) {
        var entry = this._entryExit!;
        var at = entry.Instructions.FindIndex(i => i.IsTerminator);
        entry.Instructions.InsertRange(at < 0 ? entry.Instructions.Count : at, this._current.Instructions);
        this._current = resume;
      }
      return true;
    }
    if (value is not IrConstantInt { Type: { IsInteger: true, Bits: 64 }, Value: var constant })
      return this.Decline($"64-bit operand: {value.GetType().Name} has no cell");

    slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    var cell = new MOperand.StackSlot(slot, MRegSize.Word);
    for (var offset = 0; offset < 8; offset += 2)
      this.StoreWord(Shifted(cell, offset), new MOperand.Immediate((short)(constant >> (offset * 8))));
    return true;
  }

  /// <summary>
  /// A 16-bit multiply in the accumulator form every 8086 has: <c>MOV AX,lhs; IMUL r16</c>, taking the
  /// product's low half back out of AX.
  ///
  /// The two-operand <c>IMUL r16, r/m16</c> this used to emit is <c>0F AF</c> - an 80386 encoding. On
  /// the default 8086 target it is not an instruction at all, so a routed program that multiplied was
  /// relying on the emulator being a 486. The accumulator form is what the part actually has and what
  /// the direct emitter writes on every tier, so both paths now spell a multiply the same way - which
  /// also makes the shape the optimizer's byte-pattern expectations name (<c>F7 /5</c>) the shape a
  /// routed function emits.
  ///
  /// <para>
  /// The shape is the one <see cref="SelectDivide"/> already uses for <c>IDIV</c>: the second operand
  /// goes to a register (there is no immediate form), <c>AX</c> and <c>DX</c> are declared clobbers so
  /// the allocator parks nothing live in them, and the result is copied straight back out. Only the
  /// low half is read, which is exactly the modular product the IR's <c>mul i16</c> means.
  /// </para>
  ///
  /// <para>
  /// The factor is left to the allocator rather than pinned to the <c>BX</c> the direct emitter always
  /// uses, and that is a measured decision: <c>BX</c> is one of only three registers that can address
  /// memory, and pinning it across every multiply left the spill loop unable to place an address value
  /// - the allocator retried past any useful bound. Matching the direct emitter's register exactly is
  /// not worth a compiler that does not finish.
  /// </para>
  /// </summary>
  private bool SelectAccumulatorMultiply(IrBinary bin) {
    if (!this.TryOperand(bin.Lhs, out var lhs) || !this.TryOperand(bin.Rhs, out var rhsSource))
      return false;
    this._vregs[bin] = this.EmitAccumulatorProduct(lhs, rhsSource, bin.Type).Reg;
    return true;
  }

  /// <summary>
  /// The modular product of two words or two bytes in the accumulator form, returned in a fresh
  /// register of <paramref name="type"/>'s width. A byte multiply is <c>MOV AL,lhs; IMUL r8</c>: the
  /// product lands in AX and AL is its low byte, which is the whole of an <c>i8</c> product; DX is
  /// untouched there, so only AX is a clobber. A word multiply also writes DX.
  /// </summary>
  private MOperand.Register EmitAccumulatorProduct(MOperand lhs, MOperand rhsSource, IrType type) {
    var isByte = RegSize(type) == MRegSize.Byte;
    Reg[] clobbers = isByte ? [Reg.AX] : [Reg.AX, Reg.DX];
    var factor = new MOperand.Register(this.FreshVreg(type));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [factor, rhsSource], MovEffect(factor, rhsSource)));

    var accumulator = new MOperand.Register(isByte
      ? MReg.Physical_(Reg.AL, MRegSize.Byte)
      : MReg.Physical_(Reg.AX, MRegSize.Word));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [accumulator, lhs], MovEffect(accumulator, lhs),
      condition: null, clobbers: clobbers));
    this._current.Instructions.Add(new MInstr(MOpcode.Imul, [factor],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false),
      condition: null, clobbers: clobbers));

    var dest = new MOperand.Register(this.FreshVreg(type));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, accumulator], MovEffect(dest, accumulator)));
    return dest;
  }

  /// <summary>
  /// O0078: select a costed signed-digit chain for a native modular integer product.
  /// Exact widened word products and x87 QUAD/promoted arithmetic retain their own paths.
  /// The SSA operand already denotes one evaluated value; shifts/adds use its register
  /// without evaluating it again. The chain never requires an instruction newer than 8086.
  /// </summary>
  private bool TryDecomposeConstantMultiply(IrBinary bin) {
    if (this._cost is not { } cost || !bin.Type.IsInteger || bin.Type.Bits is not (8 or 16 or 32))
      return false;
    if (IsWide(bin.Type) && WordProductOperands(bin) is not null)
      return false;
    IrValue variable;
    long raw;
    if (bin.Rhs is IrConstantInt right) {
      variable = bin.Lhs;
      raw = right.Value;
    } else if (bin.Lhs is IrConstantInt left) {
      variable = bin.Rhs;
      raw = left.Value;
    } else {
      return false;
    }

    if (variable is IrConstantInt || ConstantMultiplyPlan.Choose(raw, bin.Type.Bits, cost) is not { } plan)
      return false;
    if (IsWide(bin.Type))
      return this.SelectWideConstantMultiply(bin, variable, plan);

    if (!this.TryOperand(variable, out var source))
      return false;
    var dest = this.FreshVreg(bin.Type);
    this._vregs[bin] = dest;
    var accumulator = new MOperand.Register(dest);
    var digits = plan.Digits;
    this.Add(MOpcode.Mov, accumulator, digits[0] > 0 ? source : new MOperand.Immediate(0));
    if (digits[0] < 0)
      this.Add(MOpcode.Sub, accumulator, source);
    for (var i = 1; i < digits.Length; ++i) {
      this.Add(MOpcode.Shl, accumulator, new MOperand.Immediate(1));
      if (digits[i] != 0)
        this.Add(digits[i] > 0 ? MOpcode.Add : MOpcode.Sub, accumulator, source);
    }
    return true;
  }

  /// <summary>Horner evaluation on the baseline LONG word pair. Carry dependencies are explicit
  /// so allocation and scheduling preserve the low/high operation order.</summary>
  private bool SelectWideConstantMultiply(IrBinary bin, IrValue variable, ConstantMultiplyPlan plan) {
    if (!this.TryOperandPair(variable, out var sourceLo, out var sourceHi))
      return false;
    var (lo, hi) = this.FreshPair(bin);
    var digits = plan.Digits;
    var zero = new MOperand.Immediate(0);
    var one = new MOperand.Immediate(1);
    this.Add(MOpcode.Mov, lo, digits[0] > 0 ? sourceLo : zero);
    this.Add(MOpcode.Mov, hi, digits[0] > 0 ? sourceHi : zero);
    if (digits[0] < 0)
      Combine(-1);

    for (var i = 1; i < digits.Length; ++i) {
      this.Add(MOpcode.Shl, lo, one);
      this._current.Instructions.Add(new MInstr(MOpcode.Rcl, [hi, one],
        PairEffect(one, readsFlags: true, writesFlags: true)));
      if (digits[i] != 0)
        Combine(digits[i]);
    }
    return true;

    void Combine(int digit) {
      this.Add(digit > 0 ? MOpcode.Add : MOpcode.Sub, lo, sourceLo);
      this._current.Instructions.Add(new MInstr(digit > 0 ? MOpcode.Adc : MOpcode.Sbb, [hi, sourceHi],
        PairEffect(sourceHi, readsFlags: true, writesFlags: true)));
    }
  }

  /// <summary>Copies the source before negation so its other SSA users still see the original value.</summary>
  private bool EmitNativeNegation(IrBinary bin, MOperand source) {
    var register = this.FreshVreg(bin.Type);
    this._vregs[bin] = register;
    var destination = new MOperand.Register(register);
    this.Add(MOpcode.Mov, destination, source);
    this.EmitNegation(destination);
    return true;
  }

  private void EmitNegation(MOperand.Register destination)
    => this._current.Instructions.Add(new MInstr(MOpcode.Neg, [destination],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));

  /// <summary>
  /// Appends a two-address instruction of the decomposition chain. A MOV only writes its destination;
  /// every other opcode here reads it as well, which is what the two-address form means.
  /// </summary>
  private void Add(MOpcode opcode, MOperand.Register dest, MOperand source) {
    if (opcode == MOpcode.Mov) {
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, source], MovEffect(dest, source)));
      return;
    }
    this._current.Instructions.Add(new MInstr(opcode, [dest, source],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: source is MOperand.Register ? [0, 1] : [0],
        ReadsFlags: false, WritesFlags: true, ReadsMemory: source.IsMemoryAccess(), WritesMemory: false)));
  }

  /// <summary>
  /// A 32-bit add/subtract/bitwise op over register pairs: the low halves combine first and the high
  /// halves follow, with <c>ADC</c>/<c>SBB</c> threading the carry for add and subtract. Multiply,
  /// divide and the shifts need a runtime helper or a CL count and are declined.
  /// </summary>
  private bool SelectWideBinary(IrBinary bin, MOpcode opcode, MBlock block) {
    if (opcode == MOpcode.Sub && bin.Lhs is IrConstantInt { IsZero: true }) {
      if (this.TryNativeDwordOperand(bin.Rhs, out var native))
        return this.EmitNativeNegation(bin, native);
      if (!this.TryOperandPair(bin.Rhs, out var sourceLo, out var sourceHi))
        return false;

      // NEG sets carry exactly when the low word is nonzero: that is the borrow into the high word.
      var (low, highWord) = this.FreshPair(bin);
      this.Add(MOpcode.Mov, low, sourceLo);
      this.Add(MOpcode.Mov, highWord, new MOperand.Immediate(0));
      this.EmitNegation(low);
      this._current.Instructions.Add(new MInstr(MOpcode.Sbb, [highWord, sourceHi],
        PairEffect(sourceHi, readsFlags: true, writesFlags: true)));
      return true;
    }
    if (this.UsesNativeDwordRegisters
        && opcode is MOpcode.Add or MOpcode.Sub or MOpcode.And or MOpcode.Or or MOpcode.Xor
        && this.TryNativeDwordOperand(bin.Lhs, out var nativeLhs)
        && this.TryNativeDwordOperand(bin.Rhs, out var nativeRhs)) {
      var destination = this.FreshVreg(bin.Type);
      this._vregs[bin] = destination;
      var destinationOperand = new MOperand.Register(destination);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destinationOperand, nativeLhs],
        MovEffect(destinationOperand, nativeLhs)));
      this.Add(opcode, destinationOperand, nativeRhs);
      return true;
    }
    if (opcode is MOpcode.Shl or MOpcode.Shr or MOpcode.Sar)
      return this.SelectWideShift(bin, opcode, block);
    var high = opcode switch {
      MOpcode.Add => MOpcode.Adc,
      MOpcode.Sub => MOpcode.Sbb,
      MOpcode.And or MOpcode.Or or MOpcode.Xor => opcode,   // bitwise: the halves are independent
      _ => MOpcode.Ret,                                     // sentinel: no 32-bit form here
    };
    if (opcode == MOpcode.Imul)
      return this.SelectWideMultiply(bin);
    if (high == MOpcode.Ret)
      return this.Decline($"32-bit binary: {bin.Op} (needs a runtime helper)");
    if (!this.TryOperandPair(bin.Lhs, out var lhsLo, out var lhsHi)
        || !this.TryOperandPair(bin.Rhs, out var rhsLo, out var rhsHi))
      return false;

    var (destLo, destHi) = this.FreshPair(bin);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destLo, lhsLo], MovEffect(destLo, lhsLo)));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destHi, lhsHi], MovEffect(destHi, lhsHi)));
    this._current.Instructions.Add(new MInstr(opcode, [destLo, rhsLo], PairEffect(rhsLo, readsFlags: false, writesFlags: true)));
    // ADC/SBB read the carry the low half just wrote, so the two must stay adjacent - the effect
    // descriptor says so, which is what keeps the scheduler from separating them
    this._current.Instructions.Add(new MInstr(high, [destHi, rhsHi], PairEffect(rhsHi, readsFlags: high != opcode, writesFlags: true)));
    return true;
  }

  /// <summary>
  /// A 32-bit shift by a compile-time count, one bit at a time across the pair: each step shifts one
  /// half and rotates the bit that fell out of it through the carry into the other
  /// (<c>SHL lo,1 / RCL hi,1</c> going left, <c>SAR|SHR hi,1 / RCR lo,1</c> going right). The 386's
  /// <c>SHLD</c>/<c>SHRD</c> would do it in one instruction, but this target is an 8086; a variable
  /// count would need a loop, so it is declined, and a large count is left to the runtime rather than
  /// unrolled into a wall of instructions.
  /// </summary>
  /// <summary>
  /// The shift count as a compile-time number, seeing through the WIDENING the operand carries.
  ///
  /// <c>SHIFT LEFT s, 4</c> shifts a 32-bit value by a 16-bit constant, so the lowering widens the
  /// count to match the value being shifted and the count arrives as <c>zext i16 4 to i32</c> - a
  /// constant wearing a cast. Matching only the bare constant declined the statement over the cast
  /// rather than over anything about the shift, which is what kept LOWLEVEL.BAS off the IR path.
  /// Widening a constant cannot change it (the value is non-negative and the target is wider), so
  /// the cast is peeled rather than folded.
  /// </summary>
  private static long? WideShiftCount(IrValue count) => count switch {
    IrConstantInt c => c.Value,
    IrCast { Op: IrCastOp.ZExt or IrCastOp.SExt, Value: IrConstantInt c } => c.Value,
    // A TRUNC can change the value, so it is only safe where the result still fits.
    IrCast { Op: IrCastOp.Trunc, Value: IrConstantInt c, Type: { } to } when c.Value >= 0 && c.Value < (1L << Math.Min(to.Bits, 62)) => c.Value,
    _ => null,
  };

  private bool SelectWideShift(IrBinary bin, MOpcode opcode, MBlock block) {
    if (this._target is { Cpu386OrLater: true, Optimize: true }
        && WideShiftCount(bin.Rhs) is { } nativeCount && nativeCount is >= 1 and <= 31)
      return this.SelectNativeWideShift(bin, opcode, nativeCount);
    // ...except by exactly sixteen, which is not a shift on a register pair at all: it is the two
    // halves changing places. That is two moves rather than the thirty-two shift/rotate steps the
    // bit-at-a-time loop would need, and it is how a segment and an offset are joined into one
    // DWORD (CODEPTR32) or taken apart again.
    if (WideShiftCount(bin.Rhs) is 16 && opcode is MOpcode.Shl or MOpcode.Shr)
      return this.SelectWideWordSwap(bin, opcode == MOpcode.Shl);
    if (this._target.Optimize && opcode == MOpcode.Shr && WideShiftCount(bin.Rhs) is >= 17 and <= 31 and var upperCount)
      return this.SelectWideUpperShift(bin, (int)upperCount);
    // Anything the unrolled steps below will not take goes to the runtime's loop: a count the
    // selector cannot read at all, and equally a constant one too LARGE to write out. Both were
    // declines, and the second is the one that stayed after the first was fixed - a shift by 10 or
    // by 24 is a perfectly ordinary thing to write and was worth 37 module bodies over the SVGA
    // corpus on its own.
    //
    // The loop is also what the direct emitter does for these, so the two paths agree on a count of
    // 32 or more: every bit shifts out and the answer is zero, rather than the 386's masked count.
    if (opcode is MOpcode.Shl or MOpcode.Shr
        && WideShiftCount(bin.Rhs) is not (>= 0 and <= 8) and not 16)
      return this.SelectWideShiftByVariable(bin, opcode == MOpcode.Shl);
    // ...and an arithmetic one the unrolled steps below will not take - a count the program computed,
    // or a constant past eight - shifts a bit per pass, with the sign rotating in from the top
    if (WideShiftCount(bin.Rhs) is not { } count || count is < 0 or > 8)
      return opcode == MOpcode.Sar
        ? this.SelectWideShiftLoop(bin)
        : this.Decline($"32-bit binary: {bin.Op} (only a small constant count, not {bin.Rhs})");
    if (!this.TryOperandPair(bin.Lhs, out var lhsLo, out var lhsHi))
      return false;

    var (destLo, destHi) = this.FreshPair(bin);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destLo, lhsLo], MovEffect(destLo, lhsLo)));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destHi, lhsHi], MovEffect(destHi, lhsHi)));

    var one = new MOperand.Immediate(1);
    for (var step = 0; step < count; ++step) {
      // left: the low half shifts first and its carry rotates into the high half; right: the mirror
      var (first, firstOp, second, secondOp) = opcode == MOpcode.Shl
        ? (destLo, MOpcode.Shl, destHi, MOpcode.Rcl)
        : (destHi, opcode, destLo, MOpcode.Rcr);
      this._current.Instructions.Add(new MInstr(firstOp, [first, one],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
          ReadsMemory: false, WritesMemory: false)));
      this._current.Instructions.Add(new MInstr(secondOp, [second, one],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: true, WritesFlags: true,
          ReadsMemory: false, WritesMemory: false)));
    }
    return true;
  }

  /// <summary>
  /// A 386 shifts a staged LONG in one operand-size-prefixed instruction. The rest of the back end
  /// deliberately represents an i32 as two word registers; a four-byte frame cell is the lossless
  /// bridge to the native dword instruction without teaching allocation that those two resources are
  /// one register. Staging also works under register pressure because the shift accepts memory.
  /// </summary>
  private bool SelectNativeWideShift(IrBinary bin, MOpcode opcode, long count) {
    if (!this.TryOperandPair(bin.Lhs, out var lhsLo, out var lhsHi))
      return false;

    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(4);
    var lowCell = new MOperand.StackSlot(slot, MRegSize.Word);
    var highCell = new MOperand.StackSlot(slot, MRegSize.Word, 2);
    var dword = new MOperand.StackSlot(slot, MRegSize.Dword);
    this.StoreWord(lowCell, lhsLo);
    this.StoreWord(highCell, lhsHi);
    this._current.Instructions.Add(new MInstr(opcode, [dword, new MOperand.Immediate(count)],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true)));

    var (destLo, destHi) = this.FreshPair(bin);
    this.LoadWord(destLo, lowCell);
    this.LoadWord(destHi, highCell);
    return true;
  }

  /// <summary>
  /// A 32-bit shift by exactly sixteen: the surviving half moves to the other end of the pair and the
  /// vacated one becomes zero. Left is <c>hi = lo, lo = 0</c> and logical right its mirror; the
  /// ARITHMETIC right shift is not here, because its vacated half is the sign rather than zero.
  /// </summary>
  /// <summary>
  /// A 32-bit shift whose COUNT is not a compile-time number, handed to the runtime's loop.
  ///
  /// <para>
  /// A constant count is written out as that many one-bit steps, which is what a pair shift is on an
  /// 8086. A variable one needs a LOOP, and a loop is basic blocks rather than a straight line - so
  /// it is a call, the same shape the direct emitter's own per-bit walk over the word chain takes.
  /// Declining instead cost 37 module bodies over the SVGA corpus.
  /// </para>
  /// <para>
  /// The staging is written out rather than routed through <see cref="SelectRuntimeCall"/> because
  /// that one takes an <c>IrCall</c>, and this is an <c>IrBinary</c> - there is no call node in the
  /// IR to hand it. The register choice comes from the same ABI table, so the two cannot drift.
  /// </para>
  /// </summary>
  private bool SelectWideShiftByVariable(IrBinary bin, bool left) {
    var name = left ? "rt_shl32" : "rt_shr32";
    if (RuntimeAbi.For(name) is not { } routine)
      return this.Decline($"32-bit binary: {bin.Op} needs {name}, which is not in the runtime ABI table");
    if (!this.TryOperandPair(bin.Lhs, out var lhsLo, out var lhsHi))
      return false;
    // the count is widened to the value's type by the lowering, so its low half IS the count
    MOperand countOperand;
    if (IsWide(bin.Rhs.Type)) {
      if (!this.TryOperandPair(bin.Rhs, out var countLow, out _))
        return false;
      countOperand = countLow;
    } else if (!this.TryOperand(bin.Rhs, out countOperand))
      return false;

    var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
    var dx = new MOperand.Register(MReg.Physical_(Reg.DX, MRegSize.Word));
    var cx = new MOperand.Register(MReg.Physical_(Reg.CX, MRegSize.Word));
    // Every staging move claims the whole destination set, for the reason SelectRuntimeCall states:
    // a move that says only "I destroy CX" leaves a value free to be parked in AX, which the next
    // move then overwrites.
    Reg[] staged = [Reg.AX, Reg.DX, Reg.CX];
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [ax, lhsLo], MovEffect(ax, lhsLo),
      condition: null, clobbers: staged));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dx, lhsHi], MovEffect(dx, lhsHi),
      condition: null, clobbers: staged));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [cx, countOperand], MovEffect(cx, countOperand),
      condition: null, clobbers: staged));
    this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef(routine.Label)],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: routine.Clobbers));

    var (destLo, destHi) = this.FreshPair(bin);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destLo, ax], MovEffect(destLo, ax)));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destHi, dx], MovEffect(destHi, dx)));
    return true;
  }

  private bool SelectWideWordSwap(IrBinary bin, bool left) {
    if (!this.TryOperandPair(bin.Lhs, out var lhsLo, out var lhsHi))
      return false;
    var (destLo, destHi) = this.FreshPair(bin);
    var (kept, keptSource, cleared) = left ? (destHi, lhsLo, destLo) : (destLo, lhsHi, destHi);
    var zero = new MOperand.Immediate(0);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [kept, keptSource], MovEffect(kept, keptSource)));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [cleared, zero], MovEffect(cleared, zero)));
    return true;
  }

  /// <summary>For a logical shift past sixteen, only bits from the original high word survive.</summary>
  private bool SelectWideUpperShift(IrBinary bin, int count) {
    if (!this.TryOperandPair(bin.Lhs, out _, out var high))
      return false;
    var (destLo, destHi) = this.FreshPair(bin);
    var zero = new MOperand.Immediate(0);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destLo, high], MovEffect(destLo, high)));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destHi, zero], MovEffect(destHi, zero)));
    return this.SelectConstantShift(MOpcode.Shr, destLo, count - 16, IrType.I16);
  }

  /// <summary>A 32-bit multiply through the runtime's <c>DX:AX, CX:BX -&gt; DX:AX</c> ABI.</summary>
  private bool SelectWideMultiply(IrBinary bin) {
    if (this.TrySelectSignedMulHigh(bin))
      return true;
    return this._target.Optimize && WordProductOperands(bin) is var (left, right, signed)
      ? this.SelectWordProduct(bin, left, right, signed)
      : this.SelectWideRuntimeBinary(bin, "rt_lmul");
  }

  /// <summary>
  /// The 16-bit operands of a 32-bit multiply whose factors are both words widened the same way - a
  /// sign extension each, or a zero extension each, or a constant that is the same number either way.
  /// Such a product is EXACT in one 16-bit IMUL or MUL, which leaves all 32 bits in DX:AX: the three
  /// multiplies of rt_lmul compute nothing more.
  /// </summary>
  private static (IrValue Left, IrValue Right, bool Signed)? WordProductOperands(IrBinary bin) {
    static (IrValue Word, bool? Signed)? Widened(IrValue value) => value switch {
      IrCast { Op: IrCastOp.SExt, Value.Type: { IsInteger: true, Bits: 16 } } cast => (cast.Value, true),
      IrCast { Op: IrCastOp.ZExt, Value.Type: { IsInteger: true, Bits: 16 } } cast => (cast.Value, false),
      IrConstantInt { Value: >= 0 and <= short.MaxValue } constant => (new IrConstantInt(IrType.I16, constant.Value), null),
      IrConstantInt { Value: >= short.MinValue and < 0 } constant => (new IrConstantInt(IrType.I16, constant.Value), true),
      IrConstantInt { Value: > short.MaxValue and <= ushort.MaxValue } constant
        => (new IrConstantInt(IrType.U16, unchecked((short)constant.Value)), false),
      _ => null,
    };
    if (Widened(bin.Lhs) is not var (left, leftSigned) || Widened(bin.Rhs) is not var (right, rightSigned)
        || (leftSigned is { } l && rightSigned is { } r && l != r) || (leftSigned is null && rightSigned is null))
      return null;
    return (left, right, leftSigned ?? rightSigned!.Value);
  }

  /// <summary>DX:AX = the exact product of two words, by the one-operand IMUL or MUL.</summary>
  private bool SelectWordProduct(IrBinary bin, IrValue left, IrValue right, bool signed) {
    if (!this.TryOperand(left, out var lhs) || !this.TryOperand(right, out var rhsSource))
      return false;
    var factor = new MOperand.Register(this.FreshVreg(IrType.I16));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [factor, rhsSource], MovEffect(factor, rhsSource)));
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
    var dx = new MOperand.Register(MReg.Physical_(Reg.DX, MRegSize.Word));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [ax, lhs], MovEffect(ax, lhs),
      condition: null, clobbers: [Reg.AX, Reg.DX]));
    this._current.Instructions.Add(new MInstr(signed ? MOpcode.Imul : MOpcode.Mul, [factor],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false),
      condition: null, clobbers: [Reg.AX, Reg.DX]));
    var (lo, hi) = this.FreshPair(bin);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lo, ax], MovEffect(lo, ax)));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [hi, dx], MovEffect(hi, dx)));
    return true;
  }

  /// <summary>Inline a trap-free constant LONG divide on optimized 386+ targets.</summary>
  private bool SelectWideDivide(IrBinary bin) {
    if (this._target is { Cpu386OrLater: true, Optimize: true }
        && bin.Rhs is IrConstantInt constant
        && unchecked((int)constant.ZeroExtended) is var divisor && divisor is not (-1 or 0 or 1))
      return this.SelectNativeWideDivide(bin, divisor);
    return this.SelectWideRuntimeBinary(bin, bin.Op == IrBinaryOp.SDiv ? "rt_ldiv" : "rt_lmod");
  }

  private bool SelectNativeWideDivide(IrBinary bin, int divisor) {
    if (!this.TryOperandPair(bin.Lhs, out var lhsLo, out var lhsHi))
      return false;

    // Bridge the word-pair ABI through a private dword cell, as for native wide shifts.
    // The pinned registers overlap allocatable words; keep every live virtual out of them
    // while the implicit dividend and result are being constructed.
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(4);
    var lowCell = new MOperand.StackSlot(slot, MRegSize.Word);
    var highCell = new MOperand.StackSlot(slot, MRegSize.Word, 2);
    var dword = new MOperand.StackSlot(slot, MRegSize.Dword);
    this.StoreWord(lowCell, lhsLo);
    this.StoreWord(highCell, lhsHi);

    var eax = new MOperand.Register(MReg.Physical_(Reg.EAX, MRegSize.Dword));
    var edx = new MOperand.Register(MReg.Physical_(Reg.EDX, MRegSize.Dword));
    var ecx = new MOperand.Register(MReg.Physical_(Reg.ECX, MRegSize.Dword));
    var immediate = new MOperand.Immediate(divisor);
    Reg[] pinned = [Reg.AX, Reg.DX, Reg.CX];
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [eax, dword], MovEffect(eax, dword),
      condition: null, clobbers: pinned));
    this._current.Instructions.Add(new MInstr(MOpcode.Cdq, [], MInstrEffect.None,
      condition: null, clobbers: pinned));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [ecx, immediate], MovEffect(ecx, immediate),
      condition: null, clobbers: pinned));
    this._current.Instructions.Add(new MInstr(MOpcode.Idiv, [ecx],
      new MInstrEffect([], [0], ReadsFlags: false, WritesFlags: true, ReadsMemory: false, WritesMemory: false),
      condition: null, clobbers: pinned));

    var result = bin.Op == IrBinaryOp.SDiv ? eax : edx;
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dword, result],
      new MInstrEffect([], [1], false, false, false, WritesMemory: true),
      condition: null, clobbers: pinned));
    var (destLo, destHi) = this.FreshPair(bin);
    this.LoadWord(destLo, lowCell);
    this.LoadWord(destHi, highCell);
    return true;
  }

  /// <summary>
  /// A 32-bit runtime binary operation. x86-16 has no native 32x32 arithmetic form for these
  /// operations, so the runtime uses the convention <c>left DX:AX, right CX:BX -&gt; DX:AX</c>. The
  /// call destroys the caller-saved file, which lets the allocator spill values live across it just
  /// as it does for a user call.
  /// </summary>
  private bool SelectWideRuntimeBinary(IrBinary bin, string label) {
    if (!this.TryOperandPair(bin.Lhs, out var leftLo, out var leftHi))
      return false;
    if (!this.TryOperandPair(bin.Rhs, out var rightLo, out var rightHi))
      return false;

    // the pair registers are pinned, so each move declares them all as clobbers: nothing live may
    // sit in DX:AX or CX:BX while the sequence is being built
    var pinned = new[] { Reg.AX, Reg.DX, Reg.BX, Reg.CX };
    void Load(Reg reg, MOperand source) {
      var dest = new MOperand.Register(MReg.Physical_(reg, MRegSize.Word));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, source], MovEffect(dest, source),
        condition: null, clobbers: pinned));
    }
    Load(Reg.AX, leftLo);
    Load(Reg.DX, leftHi);
    Load(Reg.BX, rightLo);
    Load(Reg.CX, rightHi);

    this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef(label)],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: _callClobbers));

    var (lo, hi) = this.FreshPair(bin);
    var axResult = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
    var dxResult = new MOperand.Register(MReg.Physical_(Reg.DX, MRegSize.Word));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lo, axResult], MovEffect(lo, axResult)));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [hi, dxResult], MovEffect(hi, dxResult)));
    return true;
  }

  /// <summary>
  /// A signed divide or remainder. The 32-bit form uses the runtime ABI or optimized 386 IDIV; the 16-bit
  /// form uses <c>IDIV</c>, fixed to <c>DX:AX</c>: <c>CWD</c> sign-extends the dividend, the quotient
  /// comes back in <c>AX</c>, and the remainder in <c>DX</c>.
  ///
  /// PowerBASIC raises Error 11 on a zero divisor, and that guard is part of the language rather than
  /// an <c>$ERROR</c> option. The lowering emits the guard, so a runtime divisor is safe here and a
  /// known nonzero constant lets the optimizer erase it. When a signed divide by -1 cannot be
  /// folded, keep IDIV so the hardware still reports quotient overflow at MININT.
  /// </summary>
  private bool SelectDivide(IrBinary bin, MBlock block) {
    if (IsWide(bin.Type))
      return this.SelectWideDivide(bin);
    // A QUAD divide is not an x87 operation - BASIC's \ truncates toward zero over 64 bits - so it
    // goes to the runtime's own rt_qdiv/rt_qmod, which is where the direct emitter sends it too.
    // This is the divide path rather than SelectQwordBinary, so the 64-bit case has to be named here
    // as well or it never reaches it.
    if (IsQuad(bin.Type))
      return this.SelectQwordRuntimeCall(bin, bin.Op == IrBinaryOp.SDiv ? "rt_qdiv" : "rt_qmod");
    if (bin.Type.Bits != 16)
      return this.Decline($"binary: {bin.Op} on {bin.Type} (16-bit only)");
    // No constant-divisor restriction any more: the Error 11 guard is emitted by the LOWERING, as a
    // comparison and a raise the optimizer folds away whenever the divisor is a non-zero constant.
    // What arrives here is therefore already guarded, whatever the divisor turned out to be.
    // MININT / -1 faults on IDIV, regardless of whether -1 was a literal or a runtime value.
    // The optimizer only removes the operation when that fault is impossible.
    if (!this.TryOperand(bin.Lhs, out var dividend) || !this.TryOperand(bin.Rhs, out var divisorSource))
      return false;

    // the divisor must be a register - IDIV has no immediate form, whether the value came from a
    // constant or from a variable
    var divisorReg = new MOperand.Register(this.FreshVreg(bin.Type));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [divisorReg, divisorSource],
      MovEffect(divisorReg, divisorSource)));

    // AX is written here, not by an allocated vreg - so it is declared a clobber too, which is what
    // keeps the allocator from parking some other live value (or the dividend itself) in AX
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [ax, dividend], MovEffect(ax, dividend),
      condition: null, clobbers: [Reg.AX, Reg.DX]));
    this._current.Instructions.Add(new MInstr(MOpcode.Cwd, [],
      new MInstrEffect([], [], ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: false),
      condition: null, clobbers: [Reg.AX, Reg.DX]));
    this._current.Instructions.Add(new MInstr(MOpcode.Idiv, [divisorReg],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false),
      condition: null, clobbers: [Reg.AX, Reg.DX]));

    // One IDIV computes both answers. When the collector found a dominated matching operation,
    // capture both physical results now and let the block loop skip the second IR instruction.
    Capture(bin);
    if (this._sharedDivRem.TryGetValue(bin, out var paired))
      Capture(paired);
    return true;

    void Capture(IrBinary value) {
      var destination = new MOperand.Register(this.FreshVreg(value.Type));
      this._vregs[value] = destination.Reg;
      var physical = value.Op == IrBinaryOp.SDiv ? Reg.AX : Reg.DX;
      var result = new MOperand.Register(MReg.Physical_(physical, MRegSize.Word));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, result], MovEffect(destination, result)));
    }
  }

  private bool SelectAlloca(IrAlloca alloca, MBlock block) {
    var byteSize = SizeOf(alloca.Allocated);
    var count = System.Math.Max(1, alloca.Count);
    var slot = this._function.StackSlots.Count;
    for (var i = 0; i < count; ++i)
      this._function.StackSlots.Add(byteSize);
    this._slots[alloca] = slot;
    // an unwind record's words are zeroed one by one (#1009); word w is the slot w above its base,
    // which is the block's last slot
    if (this._needingZeroWords?.TryGetValue(alloca, out var words) == true) {
      foreach (var word in words)
        this._function.ZeroStartSlots!.Add(slot + count - 1 - word);
    } else if (this._needingZeroStart?.Contains(alloca) == true)
      for (var i = 0; i < count; ++i)
        this._function.ZeroStartSlots!.Add(slot + i);
    // A private aggregate result buffer never crosses the call as an address. Its proven constant
    // accesses name the frame directly, so no base register must survive a caller-clobber.
    if (this._privateAggregateBuffers.Contains(alloca))
      return true;
    // A closure environment half is written by the PROLOGUE out of BX or CX, not by anything in the
    // body, so the emitter has to be told which slot it became - see IrAlloca.EnvRole.
    if (alloca.EnvRole != Ir.ClosureEnvRole.None) {
      var current = this._function.ClosureEnvSlots ?? (-1, -1);
      this._function.ClosureEnvSlots = alloca.EnvRole == Ir.ClosureEnvRole.Offset
        ? (slot, current.Item2)
        : (current.Item1, slot);
    }
    // The alloca result is the address the ELEMENTS are indexed from, and the two run in opposite
    // directions: slots are laid out downward from BP (slot 0 at [BP-2], slot 1 at [BP-4], ...) while
    // a GEP walks upward from the base. So a multi-slot alloca has to point at its LAST slot, the
    // lowest address of the block - pointing at slot 0 puts element 0 at the block's TOP and sends
    // every later element climbing out of the frame into the saved BP, the return address and the
    // caller's arguments. A DIM a%(0 TO 49) that summed its fifty elements read the parameter list
    // back and reported plausible numbers for it. A single-slot alloca is unaffected: last IS first.
    var dest = this.FreshVreg(IrType.Ptr);
    this._vregs[alloca] = dest;
    var destOp = new MOperand.Register(dest);
    this._current.Instructions.Add(new MInstr(MOpcode.Lea, [destOp, new MOperand.StackSlot(slot + count - 1, MRegSize.Word)],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: false)));
    return true;
  }

  /// <summary>
  /// Direct single-slot accesses no longer consume the alloca's address register. Only remove its
  /// LEA once the whole function (including phi edge copies) has been selected: an address can
  /// still be passed, cast or used as a memory base, index or segment.
  /// </summary>
  private void RemoveUnusedAllocaAddresses() {
    var unused = this._slots.Keys
      .Where(alloca => alloca.Count == 1)
      .Select(alloca => this._vregs[alloca].VirtualId)
      .ToHashSet();
    if (unused.Count == 0)
      return;

    foreach (var instruction in this._function.AllInstructions) {
      var (reads, _) = LivenessAnalysis.RegistersOf(instruction);
      unused.ExceptWith(reads);
      if (unused.Count == 0)
        return;
    }

    // Only the address definition goes away; the frame slot and its initialization still exist.
    foreach (var block in this._function.Blocks)
      block.Instructions.RemoveAll(instruction => instruction.Opcode == MOpcode.Lea
        && instruction.Operands is [MOperand.Register { Reg: { IsVirtual: true } dest }, MOperand.StackSlot]
        && unused.Contains(dest.VirtualId));
  }

  // Emit at the load, not at the cast: a store or call in between must not change the SSA value.
  private bool SelectExtendingByteLoad(IrLoad load, IrCast cast) {
    if (this.PointerMemory(load.Pointer, MRegSize.Byte) is not { } cell)
      return false;
    var isSigned = cast.Op == IrCastOp.SExt;
    var opcode = isSigned ? MOpcode.Movsx : MOpcode.Movzx;
    if (IsWide(cast.Type)) {
      var (low, high) = this.FreshPair(cast);
      this._current.Instructions.Add(new MInstr(opcode, [low, cell], MovEffect(low, cell)));
      if (isSigned) {
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, low], MovEffect(high, low)));
        this.Add(MOpcode.Sar, high, new MOperand.Immediate(15));
      } else {
        var zero = new MOperand.Immediate(0);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, zero], MovEffect(high, zero)));
      }
    } else {
      var result = this.FreshVreg(cast.Type);
      var dest = new MOperand.Register(result);
      this._current.Instructions.Add(new MInstr(opcode, [dest, cell], MovEffect(dest, cell)));
      this._vregs[cast] = result;
    }
    this._consumed.Add(cast);
    return true;
  }

  private bool SelectLoad(IrLoad load, MBlock block) {
    if (load.Type.IsFloat)
      return this.Decline($"floating point: {load.Type} through the scalar path");
    if (load.IsPackedPrivateRead && this.UsesNativeDwordRegisters && IsWide(load.Type)) {
      if (this.PointerMemory(load.Pointer, MRegSize.Dword) is not { } cell)
        return false;
      var native = this.FreshVreg(load.Type);
      this._vregs[load] = native;
      var destination = new MOperand.Register(native);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, cell], MovEffect(destination, cell)));
      return true;
    }
    if (IsWide(load.Type)) {
      if (this._nativeDwordLoopInputs.Contains(load) || this._nativeDwordLoads.Contains(load)) {
        if (this.PointerMemory(load.Pointer, MRegSize.Dword) is not { } cell)
          return false;
        var native = this.FreshVreg(load.Type);
        this._vregs[load] = native;
        var into = new MOperand.Register(native);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [into, cell], MovEffect(into, cell)));
        return true;
      }
      if (this.PointerMemory(load.Pointer, MRegSize.Word) is not { } lowCell)
        return false;
      var (lo, hi) = this.FreshPair(load);
      var highCell = Shifted(lowCell, 2);   // little-endian: the high word follows
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lo, lowCell], MovEffect(lo, lowCell)));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [hi, highCell], MovEffect(hi, highCell)));
      return true;
    }
    if (load.Type.Bits > 32)
      return this.Decline($"load: {load.Type} is wider than a register pair");
    if (this._canFuseByteLoads && load.Type is { IsInteger: true, Bits: 8 }
        && load.Users is [IrCast { Op: IrCastOp.ZExt or IrCastOp.SExt, Type: { IsInteger: true, Bits: 16 or 32 } } cast]
        && ReferenceEquals(load.Parent, cast.Parent))
      return this.SelectExtendingByteLoad(load, cast);
    var dest = this.FreshVreg(load.Type);
    this._vregs[load] = dest;
    var destOp = new MOperand.Register(dest);
    if (this.PointerMemory(load.Pointer, RegSize(load.Type)) is not { } mem)
      return false;
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, mem],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false, ReadsMemory: true, WritesMemory: false)));
    return true;
  }

  /// <summary>
  /// An inline-assembly block, carried to emission with every name it mentions already paired with the
  /// cell that name denotes IN THIS FRAME.
  ///
  /// The lowering did the binding, which is what makes this possible at all: names were resolved
  /// against the semantic model, not against whichever frame layout happened to be current. Here each
  /// bound pointer becomes the machine location it addresses, so the emitter can answer the assembler
  /// without knowing anything about BASIC.
  ///
  /// It declares every register clobbered and memory both read and written. That is not a guess about
  /// what the text does - it is a refusal to guess: the allocator keeps nothing live across it and the
  /// scheduler moves nothing over it.
  ///
  /// <para>
  /// The clobber list is only half the story, though, and the other half is the descriptor's
  /// <see cref="AsmRegisterEffect"/>. "Nothing of yours survives this block" does not say "something of
  /// mine must", so a countdown set in <c>CX</c> by one <c>!</c> statement and decremented by the next
  /// one across a BASIC statement was destroyed by whatever the allocator put there in between. The
  /// text is therefore READ - by the assembler that emits it, not by a scan - for the registers it
  /// defines and consumes, and <c>LinearScanAllocator.AsmHeldByIndex</c> denies those to everyone else
  /// over exactly the stretch between the two.
  /// </para>
  ///
  /// <para>
  /// A block that writes <c>BP</c> or <c>SP</c> declines instead. Those are not values in the register
  /// file, they ARE the frame this back end laid out - every local, spill slot and parameter is
  /// addressed through <c>BP</c> - so there is no allocation that could honour such a block.
  /// </para>
  ///
  /// <para>
  /// And a block the assembler cannot ASSEMBLE declines here, which is the only place left where
  /// declining is still possible. The lowering already proved the text parses, but it proved it
  /// against its OWN stand-in symbols - a name that is neither a variable nor a label answers there as
  /// memory and at emission as the runtime label it really is, and the two disagree about what is an
  /// instruction. <c>! LEA BX, GetStrLoc</c> parses as <c>LEA BX, [BP+0]</c> and does not parse at all
  /// as <c>LEA BX, &lt;label&gt;</c>; <c>INC</c>, <c>CMP</c> and <c>XCHG</c> against a documented string
  /// export are the same shape. Each of those ENDED the compilation out of
  /// the hosted target machine lowering, where unsupported text is routed to semantic emulation.
  /// The parse therefore runs once more here, through <see cref="AsmNameKinds"/> - which answers the
  /// same KINDS the emitter's own resolver will - and the failure becomes a decline, so the direct
  /// emitter takes the function and issues exactly the diagnostic it always did.
  /// </para>
  /// </summary>
  private bool SelectInlineAsm(IrInlineAsm asm) {
    if (!asm.Routable)
      return this.Decline("inline asm: a name in it is not a variable this pass could bind");

    // No identity folding here. SPEED's erasure of architectural no-ops (MOV AX, AX; PMINUD XMM0,
    // XMM0) belongs to the ISA policy at emission, which runs it only AFTER the target diagnostics
    // and on PARSED operands - see CodeGenerator.TryEmitPolicyInlineAsm. A second copy here decided on
    // the operand TEXT before any of that, so `$ISA SSE4.1 ERROR` on an 8086 lost its "forbids
    // emulation" diagnostic, and `PBLENDW AX, AX, 0` - an XMM instruction given AX - was accepted
    // because "AX" equals "AX". The instruction is selected like any other and emits nothing when the
    // policy proves it a no-op.

    var kinds = new AsmNameKinds(asm);
    // The re-parse is here to catch the EMITTER's resolver disagreeing with the lowering's stand-in
    // symbols, and it can only do that for text the plain assembler emits. A line the ISA policy owns
    // never reaches that assembler - the policy encodes it natively or emulates it - so asking this
    // question of one answers "unknown mnemonic" about an instruction the compiler emits perfectly
    // well.
    AsmRegisterEffect effect;
    if (!PolicyOwnedInlineAsm(asm.Text)
        && !new TextAssembler(new Assembler()).TryParse(asm.Text, kinds, out _)) {
      // The selected target may not implement this x86 mnemonic. Preserve the opaque barrier and
      // let the target lower it to its semantic runtime emulation entry instead of declining into
      // the historical direct emitter.
      var allRegisters = Enum.GetValues<Reg>().ToHashSet();
      effect = new AsmRegisterEffect(allRegisters, allRegisters, allRegisters,
        ReadsFlags: true, WritesFlags: true, IsOpaque: true);
    } else {
      effect = TextAssembler.Analyze(asm.Text, kinds);
    }
    // A RESTORE is not a write in the sense that matters. `! POP BP` puts back what a `! PUSH BP`
    // took, and nothing between them writes BP at all - so BP holds the frame at every instruction
    // boundary, which is the only thing this check protects. The direct emitter addresses its frame
    // through BP too and accepts the pair; refusing it here was stricter than the path being
    // replaced, and it is what an interrupt handler saving the whole file looks like.
    //
    // An unbalanced pop would destroy the frame - and would destroy the direct emitter's too, so the
    // program is broken either way rather than broken by this decision. What still declines is a
    // write that is not a restore: MOV BP, AX and ADD SP, n mean to move the frame, and no allocation
    // can answer that.
    if ((effect.Defines.Contains(Reg.BP) && effect.Restores != Reg.BP)
        || (effect.Defines.Contains(Reg.SP) && effect.Restores != Reg.SP))
      return this.Decline("inline asm: the block writes BP or SP, which the frame is addressed through");

    var operands = new List<MOperand> { new MOperand.InlineAsmText(asm.Text, asm.Names, effect) };
    foreach (var pointer in asm.Operands) {
      if (this.AsmCell(pointer) is not { } cell)
        return false;
      operands.Add(cell);
    }

    this._current.Instructions.Add(new MInstr(MOpcode.InlineAsm, operands,
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: true, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: _callClobbers));
    return true;
  }

  /// <summary>
  /// Whether every line of this block is one the ISA policy emits - see
  /// <c>CodeGenerator.PolicyOwnsInlineAsmLine</c>, which the lowering consults for the same reason
  /// and must agree with, or a block routes here and is refused there.
  /// </summary>
  private static bool PolicyOwnedInlineAsm(string text) {
    var any = false;
    foreach (var line in text.Split('\n')) {
      if (line.Trim().Length == 0)
        continue;
      if (!CodeGen.CodeGenerator.PolicyOwnsInlineAsmLine(line))
        return false;
      any = true;
    }
    return any;
  }

  /// <summary>
  /// The frame cell an inline-asm name denotes, addressed DIRECTLY rather than through a register.
  ///
  /// <see cref="PointerMemory"/> would answer <c>[v0]</c> for a local, because an alloca whose address
  /// is taken materializes that address with an <c>LEA</c> into a virtual register. That is fatal here
  /// for a reason that has nothing to do with addressing: the block clobbers every register, so a base
  /// register live across it can go nowhere - and a value used as a memory base is precisely the one
  /// thing the spiller cannot move. The function then selected and never allocated.
  ///
  /// Naming the slot itself removes the register entirely, and is what the asm meant anyway: <c>MOV n,
  /// AX</c> names a cell, not a computed address.
  /// </summary>
  private MOperand? AsmCell(IrValue pointer) => pointer switch {
    IrAlloca alloca when this._slots.TryGetValue(alloca, out var slot)
      => new MOperand.StackSlot(slot, AsmCellSize(alloca.Allocated)),
    IrGlobalVariable g when IsAddressableGlobal(g)
      => new MOperand.DataCell(g.Name, 0, AsmCellSize(g.ValueType)),
    // a BASIC label the text jumps to. Not a cell at all - the block's own machine label, which is
    // the same thing CODEPTR32 asks for and the same operand it is answered with
    IrBlockAddress block => new MOperand.BlockOffset(block.Block.Label),
    _ => this.DeclineCell(pointer),
  };

  /// <summary>
  /// The four-word closure a pb36 delegate call goes through, as one DWORD cell - the low half of it,
  /// which is the far code pointer <c>CALL DWORD PTR</c> reads.
  ///
  /// <para>
  /// It has to be a real cell rather than a computed address: the 8086's far call through memory
  /// takes an r/m operand and no register form exists, and the lowering always hands over storage
  /// (the delegate's own slot, or the temporary it copied one into before evaluating arguments) for
  /// exactly that reason.
  /// </para>
  /// </summary>
  private MOperand? ClosureCell(IrValue closure) => closure switch {
    // the closure a delegate-returning call parked its four registers in
    _ when this._closureResults.TryGetValue(closure, out var returned)
      => new MOperand.StackSlot(returned, MRegSize.Dword),
    // ...at the LAST of the alloca's slots, which is the block's lowest address and therefore its
    // base - slots are laid out downward from BP while the words are indexed upward, the same
    // inversion SelectAlloca points its own LEA through. Naming the first slot instead reads the
    // closure's top word, so the far call went through the environment segment and landed nowhere.
    IrAlloca alloca when this._slots.TryGetValue(alloca, out var slot)
      => new MOperand.StackSlot(slot + Math.Max(1, alloca.Count) - 1, MRegSize.Dword),
    IrGlobalVariable global when IsAddressableGlobal(global)
      => new MOperand.DataCell(global.Name, 0, MRegSize.Dword),
    _ => this.DeclineClosureCell(closure),
  };

  private MOperand? DeclineClosureCell(IrValue closure) {
    this.Decline($"call: a delegate's closure is {closure.GetType().Name} rather than storage a far "
      + "call can name");
    return null;
  }

  /// <summary>
  /// The WIDTH an inline-asm name denotes, which is the storage's own and not this back end's default.
  ///
  /// <para>
  /// Answering <c>Word</c> for everything is right for the 8086 mnemonics the corpus uses and wrong
  /// the moment an instruction checks its operand widths against each other:
  /// <c>! POPCNT EAX, source&amp;</c> is rejected as "source width must match the 32-bit destination"
  /// when <c>source&amp;</c> is reported as a word. The direct emitter's resolver has always answered
  /// with the variable's real size; this is that, from the IR's type rather than the symbol table.
  /// </para>
  /// <para>
  /// Anything wider than a dword - a record, a fixed string, an EXT - has no register width to report
  /// and keeps the word default, which is what those names always were: an ADDRESS the text indexes
  /// off, never a value an instruction loads whole.
  /// </para>
  /// </summary>
  private static MRegSize AsmCellSize(IrType type) => type switch {
    { IsInteger: true, Bits: 8 } => MRegSize.Byte,
    { IsInteger: true, Bits: 32 } => MRegSize.Dword,
    { IsIeeeFloat: true, Bits: 32 } => MRegSize.Dword,
    _ => MRegSize.Word,
  };

  private MOperand? DeclineCell(IrValue pointer) {
    this.Decline($"inline asm: '{pointer.Name ?? pointer.GetType().Name}' has no frame cell to name");
    return null;
  }

  /// <summary>
  /// Answers the effect analysis' questions about identifiers the same way the hosted target machine lowering's own
  /// resolver will answer the real assembly: a name the lowering paired with a block is a code label,
  /// any other bound name is storage, and an unbound one is a runtime export - code again.
  ///
  /// The VALUE it answers with is irrelevant (nothing is emitted here), but the KIND is not:
  /// <c>JNZ [BP+0]</c> is not an instruction, so a label answered as memory fails the parse and the
  /// statement reports itself as not understood - which would cost the very register promise this
  /// analysis exists to make.
  /// </summary>
  private sealed class AsmNameKinds(IrInlineAsm asm) : IAsmSymbolResolver {

    private readonly Assembler _labels = new();

    public bool TryResolve(string name, out AsmSymbol symbol) {
      var index = IndexOf(asm.Names, name);
      var isCode = index < 0 || asm.Operands[index] is IrBlockAddress;
      symbol = isCode ? AsmSymbol.OfLabel(this._labels.Lbl(name)) : AsmSymbol.OfMemory(Mem.Word(Reg.BP, 0));
      return true;
    }

    private static int IndexOf(IReadOnlyList<string> names, string name) {
      for (var i = 0; i < names.Count; ++i)
        if (names[i].Equals(name, StringComparison.OrdinalIgnoreCase))
          return i;
      return -1;
    }
  }

  private bool SelectStore(IrStore store, MBlock block) {
    if (this._packedStores.TryGetValue(store, out var pieces))
      return this.SelectPackedStore(store, pieces);
    if (store.Value.Type.IsFloat)
      return this.Decline($"floating point: {store.Value.Type} through the scalar path");
    if (IsWide(store.Value.Type)) {
      // The target-specific provenance marker certifies either a video
      // packet or private RAM. An address on its own proves neither:
      // arbitrary AT/POKE writes may be width-sensitive. BALANCED and SIZE
      // avoid 32-bit resident registers, not a 386 immediate dword write.
      if (this._target is { Optimize: true, Cpu386OrLater: true }
          && (store.IsPackedMode13Write || store.IsPackedPrivateWrite)
          && store.Value is IrConstantInt packed) {
        if (this.PointerMemory(store.Pointer, MRegSize.Dword) is not { } target)
          return false;
        this._current.Instructions.Add(new MInstr(MOpcode.Mov,
          [target, new MOperand.Immediate(unchecked((uint)packed.Value))],
          new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false,
            WritesFlags: false, ReadsMemory: false, WritesMemory: true)));
        return true;
      }
      if (this.TryNativeDwordOperand(store.Value, out var native)) {
        if (this.PointerMemory(store.Pointer, MRegSize.Dword) is not { } cell)
          return false;
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [cell, native],
          new MInstrEffect([], native is MOperand.Register ? [1] : [], false, false, false,
            WritesMemory: true)));
        return true;
      }
      if (this.PointerMemory(store.Pointer, MRegSize.Word) is not { } lowCell)
        return false;
      if (!this.TryOperandPair(store.Value, out var lo, out var hi))
        return false;
      var highCell = Shifted(lowCell, 2);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lowCell, lo],
        new MInstrEffect([], lo is MOperand.Register ? [1] : [], false, false, false, WritesMemory: true)));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [highCell, hi],
        new MInstrEffect([], hi is MOperand.Register ? [1] : [], false, false, false, WritesMemory: true)));
      return true;
    }
    // Anything wider than a pair has no scalar form here: sizing the access from the value's bit
    // width would emit a single 386-prefixed access carrying half of it, which is what a QUAD store
    // silently did before the x87 path below took the signed case.
    if (store.Value.Type.Bits > 32)
      return this.Decline($"store: {store.Value.Type} is wider than a register pair");
    if (this.PointerMemory(store.Pointer, RegSize(store.Value.Type)) is not { } mem)
      return false;
    if (!this.TryOperand(store.Value, out var value))
      return false;
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [mem, value],
      new MInstrEffect(WrittenRegs: [], ReadRegs: value is MOperand.Register ? [1] : [],
        ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: true)));
    return true;
  }

  private bool SelectGep(IrGep gep, MBlock block) {
    // A packed select has five fixed address arguments, some of which can be the same GEP.
    // Materializing all five in virtual registers before staging the six physical arguments
    // can leave a memory base live across a fully pinned register file. Stage these addresses
    // directly from the frame or data label instead, even when an argument occurs twice.
    if (gep.Users.Count > 0 && gep.Users.All(user => user is IrCall { Callee: IrFunction callee }
          && IsPackedSelectRoutine(callee.Name)) && this.FixedPackedSelectAddress(gep) is not null)
      return true;
    if (this.PrivateResultOffset(gep) is not null || this.PrivateAggregateBufferCell(gep, MRegSize.Word) is not null)
      return true;
    var dest = this.FreshVreg(IrType.Ptr);
    this._vregs[gep] = dest;
    var destOp = new MOperand.Register(dest);
    if (!this.TryGepDisplacement(gep, out var offset))
      return false;
    if (gep.BasePtr is IrGlobalVariable global)
      return this.SelectGlobalGep(global, offset, destOp);
    if (!this.TryOperand(gep.BasePtr, out var baseOp))
      return false;
    // Descriptor-based and by-reference arrays frequently carry their base pointer in a
    // frame/data cell.  Treating that cell as an address operand used to decline the complete
    // function even though the target can materialize the near pointer in one MOV and then apply
    // the same offset arithmetic as for an SSA register base.
    if (baseOp is not MOperand.Register baseReg) {
      // an immediate is the null base of an array that provably holds no block at this point: the
      // address is formed on a path its element count keeps from running
      if (baseOp is not (MOperand.Memory or MOperand.StackSlot or MOperand.DataCell or MOperand.ParamCell or MOperand.Immediate))
        return this.Decline("gep: non-register base");
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, baseOp],
        MovEffect(destOp, baseOp)));
      if (offset is MOperand.Immediate displacement && displacement.Value == 0)
        return true;
      var source = offset;
      this._current.Instructions.Add(new MInstr(MOpcode.Add, [destOp, source],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: source is MOperand.Register ? [0, 1] : [0],
          ReadsFlags: false, WritesFlags: true, ReadsMemory: source.IsMemoryAccess(), WritesMemory: false)));
      return true;
    }
    // LEA dest, [base + offset]: a constant offset folds into the displacement, a register offset becomes the index
    var mem = offset switch {
      MOperand.Immediate disp => new MOperand.Memory(baseReg.Reg, null, 1, (int)disp.Value, MRegSize.Word),
      MOperand.Register index => new MOperand.Memory(baseReg.Reg, index.Reg, 1, 0, MRegSize.Word),
      _ => null,
    };
    if (mem is null)
      return this.Decline("gep: offset is neither a constant nor a register");
    this._current.Instructions.Add(new MInstr(MOpcode.Lea, [destOp, mem],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: false)));
    return true;
  }
  /// <summary>
  /// The BYTE displacement a GEP adds to its base, as an immediate when it is known here and a
  /// register otherwise.
  ///
  /// <para>
  /// A byte-offset GEP already carries bytes and this only reshapes it. An ELEMENT-indexed one
  /// carries an index that has to be multiplied by the element's stride, and the stride is this
  /// target's answer rather than the IR's: a <c>ptr</c> has no width in the IR at all (it is a target
  /// property), which is exactly why the lowering emits a typed GEP for a string array instead of
  /// pre-multiplying by a size it cannot know. Here it is two bytes, a near offset.
  /// </para>
  ///
  /// <para>
  /// A constant index is folded into the displacement and costs nothing. A runtime index is scaled
  /// into a temporary of its own rather than in place, because the index is an SSA value whose other
  /// uses still want it unscaled - <c>SHL</c> when the stride is a power of two, which every scalar
  /// and pointer element is, and <c>IMUL</c> for a record stride that is not. The 8086's
  /// <c>[base+index]</c> has no scale factor, so the shift is not an optimization but the only form
  /// there is.
  /// </para>
  /// </summary>
  private bool TryGepDisplacement(IrGep gep, out MOperand offset) {
    offset = null!;
    var stride = gep.ElementType is { } element ? SizeOf(element) : 1;

    if (gep.ByteOffset is IrConstantInt constant) {
      var bytes = constant.Value * stride;
      if (bytes is < int.MinValue or > int.MaxValue)
        return this.Decline($"gep: constant byte offset {bytes} does not fit the data displacement");
      offset = new MOperand.Immediate(bytes);
      return true;
    }

    // A real-mode near offset is modulo 2^16. Native LONG selection must not feed a
    // dword register to a word ADD, scale move or 16-bit addressing operand. In particular,
    // AddressOffsetNarrowing deliberately leaves lone wide leaves unchanged.
    MOperand index;
    if (IsWide(gep.ByteOffset.Type)) {
      if (!this.TryOperandPair(gep.ByteOffset, out index, out _))
        return false;
    } else if (!this.TryOperand(gep.ByteOffset, out index))
      return false;
    if (index is not MOperand.Register indexReg)
      return this.Decline("gep: offset is neither a constant nor a register");
    if (stride == 1) {
      offset = indexReg;
      return true;
    }

    if ((stride & (stride - 1)) != 0) {
      // a record stride that is not a power of two: the accumulator multiply, the one every 8086 has
      // (the two-operand IMUL r16, r/m16 this used to emit is 0F AF, an 80386 encoding)
      offset = this.EmitAccumulatorProduct(indexReg, new MOperand.Immediate(stride), IrType.I16);
      return true;
    }
    var scaled = new MOperand.Register(this.FreshVreg(IrType.I16));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [scaled, indexReg], MovEffect(scaled, indexReg)));
    // through SelectConstantShift rather than a bare immediate: SHL r, 2 for a 4-byte element and
    // SHL r, 3 for an 8-byte one are 80186 encodings, and an array of LONG is as ordinary as a
    // program gets - so under $CPU 8086 this was the commonest way to emit an instruction the
    // declared part does not have
    if (!this.SelectConstantShift(MOpcode.Shl, scaled,
          System.Numerics.BitOperations.TrailingZeroCount(stride), IrType.I16))
      return false;
    offset = scaled;
    return true;
  }

  /// <summary>
  /// Forms an address inside a module/static data object. A label is an immediate address on the
  /// 8086, not an SSA register: materialize its OFFSET first, then add a runtime byte offset when the
  /// index was not constant. The whole-program bridge resolves the name to the direct emitter's cell.
  /// </summary>
  private bool SelectGlobalGep(IrGlobalVariable global, MOperand offset, MOperand.Register dest) {
    if (!IsAddressableGlobal(global))
      return this.Decline($"gep: global '{global.Name}' has no addressable data cell");

    if (offset is MOperand.Immediate constant) {
      var address = new MOperand.DataOffset(global.Name, (int)constant.Value);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, address], MovEffect(dest, address)));
      return true;
    }

    if (offset is not MOperand.Register index)
      return this.Decline("gep: global offset is not a register");
    var baseAddress = new MOperand.DataOffset(global.Name, 0);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, baseAddress], MovEffect(dest, baseAddress)));
    this._current.Instructions.Add(new MInstr(MOpcode.Add, [dest, index],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [0, 1], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
    return true;
  }

  /// <summary>
  /// A comparison whose RESULT is used - assigned, combined, passed - rather than folded into a
  /// branch. BASIC's truth value is -1/0 (not 1/0), and the 8086 has no <c>SETcc</c>, so the value is
  /// materialized by branching around it:
  /// <code>
  ///   CMP lhs, rhs
  ///   MOV dest, -1
  ///   Jcc  done          ; predicate holds - keep -1
  ///   MOV dest, 0
  /// done:
  /// </code>
  /// <c>MOV</c> does not disturb flags, so it may sit between the compare and the branch. This splits
  /// the machine block in three, which is why appends go through the block cursor and the phi copies
  /// for this IR block land in whichever machine block control finally leaves from.
  /// </summary>
  /// <summary>
  /// The three conditions a 32-bit comparison decomposes into: after comparing the HIGH words, one
  /// branch settles it true, another settles it false, and if neither fires the words were equal and
  /// the LOW words decide - always UNSIGNED, whatever the predicate's signedness, because the sign
  /// lives entirely in the high half.
  ///
  /// <c>Eq</c> and <c>Ne</c> have no ordering, so each leaves one of the high branches unused: equality
  /// can only be refuted by the high words, inequality can only be confirmed by them.
  /// </summary>
  private static (Condition? HighTrue, Condition? HighFalse, Condition Low)? WideConditions(IrCmpPred pred) => pred switch {
    IrCmpPred.Eq => (null, Condition.NotEqual, Condition.Equal),
    IrCmpPred.Ne => (Condition.NotEqual, null, Condition.NotEqual),
    IrCmpPred.Slt => (Condition.Less, Condition.Greater, Condition.Below),
    IrCmpPred.Sle => (Condition.Less, Condition.Greater, Condition.BelowOrEqual),
    IrCmpPred.Sgt => (Condition.Greater, Condition.Less, Condition.Above),
    IrCmpPred.Sge => (Condition.Greater, Condition.Less, Condition.AboveOrEqual),
    IrCmpPred.Ult => (Condition.Below, Condition.Above, Condition.Below),
    IrCmpPred.Ule => (Condition.Below, Condition.Above, Condition.BelowOrEqual),
    IrCmpPred.Ugt => (Condition.Above, Condition.Below, Condition.Above),
    IrCmpPred.Uge => (Condition.Above, Condition.Below, Condition.AboveOrEqual),
    _ => null,
  };

  /// <summary>
  /// A 32-bit comparison materialized as PowerBASIC's -1/0 truth value. An eligible 386-resident value
  /// uses one native CMP; the baseline pair becomes a compare of the high words, then - only when those
  /// are equal - a compare of the low ones:
  /// <code>
  ///   CMP hiL, hiR
  ///   Jcc  true          ; the high words already settle it
  ///   Jcc  false
  ///   CMP loL, loR       ; equal so far: the low words decide, unsigned
  ///   Jcc  true
  /// false: MOV dest, 0 ; JMP done
  /// true:  MOV dest, -1
  /// done:
  /// </code>
  /// The low compare is unsigned for every predicate including the signed ones, because a signed
  /// 32-bit order is decided by the high half and the low half is only a magnitude.
  /// </summary>
  private bool SelectWideCmpValue(IrCmp cmp) {
    if (this._target.Optimize && IsWideZeroCompare(cmp))
      return this.EmitWideZeroCompareFlags(cmp) is { } zeroCondition
        && this.MaterializeCondition(cmp, zeroCondition);
    if (this.UsesNativeDwordRegisters
        && MapPredicate(this.PredicateOf(cmp)) is { } nativeCondition
        && this.TryNativeDwordOperand(cmp.Lhs, out var nativeLhs)
        && this.TryNativeDwordOperand(cmp.Rhs, out var nativeRhs)
        && nativeLhs is MOperand.Register) {
      this.EmitCompare(nativeLhs, nativeRhs);
      return this.MaterializeCondition(cmp, nativeCondition);
    }
    var (left, right, pred) = (cmp.Lhs, cmp.Rhs, this.PredicateOf(cmp));
    if (left is IrConstantInt && right is not IrConstantInt)
      (left, right, pred) = (right, left, Mirrored(pred));
    if (WideConditions(pred) is not { } conditions)
      return this.Decline($"compare as a value: 32-bit {cmp.Pred}");
    if (!this.TryOperandPair(left, out var lhsLo, out var lhsHi)
        || !this.TryOperandPair(right, out var rhsLo, out var rhsHi))
      return false;
    // CMP takes no immediate or second memory operand on its left: a constant the unoptimized build did
    // not fold, or a variable in memory, goes into a word register of its own first (#967).
    lhsLo = this.InRegister(lhsLo);
    lhsHi = this.InRegister(lhsHi);

    var dest = MReg.Virtual(this._nextVreg++, MRegSize.Word);
    this._vregs[cmp] = dest;
    var destOp = new MOperand.Register(dest);

    var lowBlock = new MBlock($"{this._current.Label}.cmplo{this._splitCount}");
    var trueBlock = new MBlock($"{this._current.Label}.cmptrue{this._splitCount}");
    var falseBlock = new MBlock($"{this._current.Label}.cmpfalse{this._splitCount}");
    var doneBlock = new MBlock($"{this._current.Label}.cmpdone{this._splitCount}");
    ++this._splitCount;

    this.EmitCompare(lhsHi, rhsHi);
    if (conditions.HighTrue is { } highTrue) {
      this.EmitBranch(highTrue, trueBlock.Label);
      this._current.Successors.Add(trueBlock.Label);
    }
    if (conditions.HighFalse is { } highFalse) {
      this.EmitBranch(highFalse, falseBlock.Label);
      this._current.Successors.Add(falseBlock.Label);
    }
    this._current.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(lowBlock.Label)], MInstrEffect.None));
    this._current.Successors.Add(lowBlock.Label);

    this._current = lowBlock;
    this.EmitCompare(lhsLo, rhsLo);
    this.EmitBranch(conditions.Low, trueBlock.Label);
    lowBlock.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(falseBlock.Label)], MInstrEffect.None));
    lowBlock.Successors.Add(trueBlock.Label);
    lowBlock.Successors.Add(falseBlock.Label);

    var minusOne = new MOperand.Immediate(-1);
    trueBlock.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, minusOne], MovEffect(destOp, minusOne)));
    trueBlock.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(doneBlock.Label)], MInstrEffect.None));
    trueBlock.Successors.Add(doneBlock.Label);

    var zero = new MOperand.Immediate(0);
    falseBlock.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, zero], MovEffect(destOp, zero)));
    falseBlock.Successors.Add(doneBlock.Label);

    this._function.Blocks.Add(lowBlock);
    this._function.Blocks.Add(trueBlock);
    this._function.Blocks.Add(falseBlock);
    this._function.Blocks.Add(doneBlock);
    this._current = doneBlock;
    return true;
  }

  /// <summary>A word operand as a register: itself when it is one, otherwise a fresh one it is moved into.</summary>
  private MOperand InRegister(MOperand operand) {
    if (operand is MOperand.Register)
      return operand;
    var register = new MOperand.Register(this.FreshVreg(IrType.I16));
    this.Add(MOpcode.Mov, register, operand);
    return register;
  }

  private static bool IsWideZeroCompare(IrCmp cmp)
    => IsWide(cmp.Lhs.Type) && cmp.Pred is IrCmpPred.Eq or IrCmpPred.Ne
       && ((cmp.Lhs is IrConstantInt { Value: 0 } && cmp.Rhs is not IrConstantInt)
           || (cmp.Rhs is IrConstantInt { Value: 0 } && cmp.Lhs is not IrConstantInt));

  /// <summary>
  /// Equality against zero only needs ZF: both words must be zero. Combine them in a scratch
  /// register so any subsequent use still sees the original pair. Native dwords need no split.
  /// </summary>
  private Condition? EmitWideZeroCompareFlags(IrCmp cmp) {
    var value = cmp.Lhs is IrConstantInt ? cmp.Rhs : cmp.Lhs;
    var condition = cmp.Pred == IrCmpPred.Eq ? Condition.Equal : Condition.NotEqual;
    if (this.TryNativeDwordOperand(value, out var native)) {
      this.EmitCompare(native, new MOperand.Immediate(0));
      return condition;
    }
    if (!this.TryOperandPair(value, out var low, out var high))
      return null;
    var scratch = new MOperand.Register(this.FreshVreg(IrType.I16));
    this.Add(MOpcode.Mov, scratch, low);
    this.Add(MOpcode.Or, scratch, high);
    return condition;
  }

  private void EmitCompare(MOperand left, MOperand right)
    => this._current.Instructions.Add(new MInstr(MOpcode.Cmp, [left, right],
      new MInstrEffect(WrittenRegs: [], ReadRegs: RegReadIndices(left, right), ReadsFlags: false, WritesFlags: true,
        ReadsMemory: left.IsMemoryAccess() || right.IsMemoryAccess(), WritesMemory: false)));

  private void EmitBranch(Condition condition, string target)
    => this._current.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(target)],
      new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false), condition));

  private bool SelectCmpValue(IrCmp cmp) {
    if (cmp.Lhs.Type.IsFloat)
      return this.SelectFloatCmpValue(cmp);
    if (IsQuad(cmp.Lhs.Type))
      return this.SelectQuadCmpValue(cmp);
    if (IsWide(cmp.Lhs.Type))
      return this.SelectWideCmpValue(cmp);
    var pred = this.PredicateOf(cmp);
    if (MapPredicate(pred) is not { } cc)
      return this.Decline($"compare as a value: {pred}");
    if (!this.TryOperand(cmp.Lhs, out var lhs) || !this.TryOperand(cmp.Rhs, out var rhs))
      return false;
    // CMP wants a register on the left. The same two answers the BRANCH path already gives: mirror
    // the predicate onto the other operand when THAT one is a register (`5 > x` is `x < 5`, and the
    // mirror is not the negation), and otherwise move the left side into one. Declining here was the
    // last thing keeping DIFF14 off the back end.
    if (lhs is not MOperand.Register) {
      if (rhs is MOperand.Register) {
        (lhs, rhs) = (rhs, lhs);
        cc = MapPredicate(Mirrored(pred))!.Value;
      } else {
        var held = this.FreshVreg(cmp.Lhs.Type);
        var into = new MOperand.Register(held);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [into, lhs], MovEffect(into, lhs)));
        lhs = into;
      }
    }

    if (this._target.Optimize && AsCarryQuestion(cc, rhs, cmp.Lhs.Type) is { } carry)
      (rhs, cc) = carry;
    this._current.Instructions.Add(new MInstr(MOpcode.Cmp, [lhs, rhs],
      new MInstrEffect(WrittenRegs: [], ReadRegs: RegReadIndices(lhs, rhs), ReadsFlags: false, WritesFlags: true,
        ReadsMemory: lhs.IsMemoryAccess() || rhs.IsMemoryAccess(), WritesMemory: false)));
    return this.MaterializeCondition(cmp, cc);
  }

  /// <summary>
  /// The same comparison against an immediate, restated so that the CARRY answers it - the form
  /// <see cref="MaterializeCondition"/> turns into <c>SBB r,r</c> without a branch. <c>x = 0</c> is
  /// <c>x &lt; 1</c> unsigned; <c>x &gt; k</c> unsigned is <c>x &gt;= k+1</c>; and the complements follow.
  /// Null when there is no such restatement: a non-immediate right side, a signed order (which the
  /// carry does not describe), or <c>k+1</c> that no longer fits the operand.
  /// </summary>
  private static (MOperand Rhs, Condition Condition)? AsCarryQuestion(Condition condition, MOperand rhs, IrType type) {
    if (rhs is not MOperand.Immediate { Value: var k })
      return null;
    var max = type.Bits switch { 8 => byte.MaxValue, 16 => ushort.MaxValue, _ => -1L };
    var mask = max;
    var unsignedK = k & mask;
    return condition switch {
      Condition.Equal when unsignedK == 0 => (new MOperand.Immediate(1), Condition.Below),
      Condition.NotEqual when unsignedK == 0 => (new MOperand.Immediate(1), Condition.AboveOrEqual),
      Condition.Above when max > 0 && unsignedK < max => (new MOperand.Immediate(unsignedK + 1), Condition.AboveOrEqual),
      Condition.BelowOrEqual when max > 0 && unsignedK < max => (new MOperand.Immediate(unsignedK + 1), Condition.Below),
      _ => null,
    };
  }

  /// <summary>
  /// Two QUADs compared, on the x87 - which is where a QUAD already lives on this target. A qword cell
  /// is what <c>FILD</c> takes, so the comparison is the float one with integer loads in front of it.
  ///
  /// <para>
  /// Exact, and not approximately so: the x87's extended format carries a 64-bit significand, which is
  /// every value an <c>i64</c> has. <c>FILD</c> of a qword is therefore lossless for the whole range,
  /// and the ordering it reports is the integers' own. The conditions it reports are the UNSIGNED
  /// ones - <c>FSTSW</c>/<c>SAHF</c> put the x87's C0/C3 into CF and ZF - so a signed predicate maps
  /// to below/above here rather than to less/greater, which is not a loss of sign: the comparison was
  /// already performed, and these flags only say which way it came out.
  /// </para>
  /// <para>
  /// What asks for this is <c>LoopVersioning</c>: it hoists a bounds or overflow check out of a loop by
  /// computing it at 64-bit width in the preheader, so a 16-bit counter arrives here sign-extended and
  /// compared against the width's own limits. The widening selected; the comparison of it did not, and
  /// the whole procedure declined for it.
  /// </para>
  /// </summary>
  private bool SelectQuadCmpValue(IrCmp cmp) {
    if (QuadCondition(this.PredicateOf(cmp)) is not { } cc)
      return this.Decline($"compare as a value: 64-bit {this.PredicateOf(cmp)}");
    if (!this.TryQwordSlot(cmp.Lhs, out var lhsSlot) || !this.TryQwordSlot(cmp.Rhs, out var rhsSlot))
      return false;
    // FILD reads signed; an unsigned predicate compares the two with their sign bits flipped
    if (this.PredicateOf(cmp) is IrCmpPred.Ult or IrCmpPred.Ule or IrCmpPred.Ugt or IrCmpPred.Uge)
      (lhsSlot, rhsSlot) = (this.BiasedQword(lhsSlot), this.BiasedQword(rhsSlot));

    // FILD left; FILD right leaves the right operand on top. FCOMPP compares ST(0) against ST(1), so
    // FXCH restores source order - the same dance the float compare does, and for the same reason.
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX));
    this.EmitX87(MOpcode.Fild, new MOperand.StackSlot(lhsSlot, MRegSize.Qword), reads: true);
    this.EmitX87(MOpcode.Fild, new MOperand.StackSlot(rhsSlot, MRegSize.Qword), reads: true);
    this._current.Instructions.Add(new MInstr(MOpcode.Fxch, [], MInstrEffect.None));
    this._current.Instructions.Add(new MInstr(MOpcode.Fcompp, [], MInstrEffect.None));
    this._current.Instructions.Add(new MInstr(MOpcode.FstswAx, [ax],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: false, WritesMemory: false), clobbers: [Reg.AX]));
    this._current.Instructions.Add(new MInstr(MOpcode.Sahf, [ax],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
    return this.MaterializeCondition(cmp, cc);
  }

  /// <summary>
  /// The condition an x87 comparison reports for an integer predicate. Signed and unsigned spellings
  /// answer alike because the ORDER was decided by the compare itself; what is left is only which of
  /// CF and ZF <c>SAHF</c> set.
  /// </summary>
  private static Condition? QuadCondition(IrCmpPred pred) => pred switch {
    IrCmpPred.Eq => Condition.Equal,
    IrCmpPred.Ne => Condition.NotEqual,
    IrCmpPred.Slt or IrCmpPred.Ult => Condition.Below,
    IrCmpPred.Sle or IrCmpPred.Ule => Condition.BelowOrEqual,
    IrCmpPred.Sgt or IrCmpPred.Ugt => Condition.Above,
    IrCmpPred.Sge or IrCmpPred.Uge => Condition.AboveOrEqual,
    _ => null,
  };

  private bool SelectFloatCmpValue(IrCmp cmp)
    => this.EmitFloatCompareFlags(cmp) is { } cc && this.MaterializeCondition(cmp, cc);

  /// <summary>
  /// A float compare as the CPU flags a Jcc reads, and the condition to read them with - for a value
  /// the caller materializes, or for a branch that consumes them directly. Null when it declines.
  /// </summary>
  private Condition? EmitFloatCompareFlags(IrCmp cmp) {
    var (left, right, predicate) = BranchOrderedForm(cmp);
    if (MapFloatPredicate(predicate) is not { } cc) {
      this.Decline($"compare: float {predicate}");
      return null;
    }
    if (this.TryEmitFloatMemoryCompare(left, right))
      return cc;
    if (!this.TryFloatOperand(left, out var lhs) || !this.TryFloatOperand(right, out var rhs))
      return null;

    // FLD left; FLD right leaves the right operand on top. FCOMPP compares ST(0) against ST(1), so
    // FXCH restores source order. FSTSW AX + SAHF maps x87 C0/C3 to the unsigned CF/ZF conditions.
    this.EmitX87(MOpcode.Fld, lhs, reads: true);
    this.EmitX87(MOpcode.Fld, rhs, reads: true);
    this._current.Instructions.Add(new MInstr(MOpcode.Fxch, [], MInstrEffect.None));
    this._current.Instructions.Add(new MInstr(MOpcode.Fcompp, [], MInstrEffect.None));
    this.EmitStatusToFlags();
    return cc;
  }

  /// <summary>
  /// The operands and predicate a float compare is emitted with (#929). After <c>FSTSW AX / SAHF</c> an
  /// unordered compare sets CF and ZF both, so a <c>&lt;</c> or <c>&lt;=</c> read in source order answers
  /// TRUE with a NaN - which is what genuine PBC 3.50 prints for the VALUE <c>(o &lt; n)</c>. As a statement
  /// condition the same <c>IF o &lt; n</c> takes the ELSE arm in genuine PB, so a source condition is asked
  /// the mirrored question instead: <c>n &gt; o</c> reads Above, which an unordered compare answers false.
  /// For ordered operands the two forms agree.
  /// </summary>
  private static (IrValue Left, IrValue Right, IrCmpPred Predicate) BranchOrderedForm(IrCmp cmp) => cmp switch {
    { IsSourceCondition: true, Pred: IrCmpPred.Folt } => (cmp.Rhs, cmp.Lhs, IrCmpPred.Fogt),
    { IsSourceCondition: true, Pred: IrCmpPred.Fole } => (cmp.Rhs, cmp.Lhs, IrCmpPred.Foge),
    _ => (cmp.Lhs, cmp.Rhs, cmp.Pred),
  };

  /// <summary><c>FSTSW AX / SAHF</c>: the x87 condition codes C0/C3 into CF/ZF, where an unsigned Jcc reads them.</summary>
  private void EmitStatusToFlags() {
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX));
    this._current.Instructions.Add(new MInstr(MOpcode.FstswAx, [ax],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: false, WritesMemory: false), clobbers: [Reg.AX]));
    this._current.Instructions.Add(new MInstr(MOpcode.Sahf, [ax],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
  }

  private bool MaterializeCondition(IrValue value, Condition cc) {
    // the result is i1 in the IR, but it is materialized in a word register - a later sext to i16
    // finds it already sign-extended, which is exactly what -1/0 means
    var dest = MReg.Virtual(this._nextVreg++, MRegSize.Word);
    this._vregs[value] = dest;
    var destOp = new MOperand.Register(dest);

    // A predicate the carry answers needs no branch: SBB r,r is -CF, the truth value itself, and NOT
    // (which leaves the flags alone) turns it into the complement. Two or four bytes where the
    // diamond below costs eight, and nothing for the prefetch queue to throw away.
    if (this._target.Optimize && cc is Condition.Below or Condition.AboveOrEqual) {
      this._current.Instructions.Add(new MInstr(MOpcode.Sbb, [destOp, destOp],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: true, WritesFlags: true,
          ReadsMemory: false, WritesMemory: false)));
      if (cc == Condition.AboveOrEqual)
        this._current.Instructions.Add(new MInstr(MOpcode.Not, [destOp],
          new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: false,
            ReadsMemory: false, WritesMemory: false)));
      return true;
    }

    if (this._target is { Optimize: true, Cpu386OrLater: true }) {
      // SETcc is byte-only. A separate byte virtual lets allocation choose a legal low-byte
      // register without restricting the word result, which may need to live in SI or DI.
      var bit = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Byte));
      this._current.Instructions.Add(new MInstr(MOpcode.Setcc, [bit],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: true, WritesFlags: false,
          ReadsMemory: false, WritesMemory: false), cc));
      this._current.Instructions.Add(new MInstr(MOpcode.Movzx, [destOp, bit],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [1], ReadsFlags: false, WritesFlags: false,
          ReadsMemory: false, WritesMemory: false)));
      this._current.Instructions.Add(new MInstr(MOpcode.Neg, [destOp],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
          ReadsMemory: false, WritesMemory: false)));
      return true;
    }

    var falseBlock = new MBlock($"{this._current.Label}.cmpfalse{this._splitCount}");
    var doneBlock = new MBlock($"{this._current.Label}.cmpdone{this._splitCount}");
    ++this._splitCount;

    var minusOne = new MOperand.Immediate(-1);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, minusOne], MovEffect(destOp, minusOne)));
    this._current.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(doneBlock.Label)],
      new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false), cc));
    this._current.Successors.Add(doneBlock.Label);
    this._current.Successors.Add(falseBlock.Label);

    var zero = new MOperand.Immediate(0);
    falseBlock.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, zero], MovEffect(destOp, zero)));
    falseBlock.Successors.Add(doneBlock.Label);

    this._function.Blocks.Add(falseBlock);
    this._function.Blocks.Add(doneBlock);
    this._current = doneBlock;                 // selection continues after the diamond
    return true;
  }

  /// <summary>
  /// A <c>select</c> - what the IR's if-conversion pass leaves where the source had
  /// <c>IF c THEN x = a ELSE x = b</c>. Profitable integer choices use O0108; otherwise the
  /// baseline form branches over the two values:
  /// <code>
  ///   CMP cond, 0
  ///   MOV dest, ifTrue
  ///   Jne  done
  ///   MOV dest, ifFalse
  /// done:
  /// </code>
  /// Both arms are plain values by construction (the pass only forms a select from an empty diamond),
  /// so nothing is evaluated that the original would not have evaluated.
  /// </summary>
  private bool SelectSelect(IrSelect sel) {
    if (sel.Type.IsFloat)          // MBF never gets this far - RefusesMbf turns it away at the dispatch
      return this.SelectFloatSelect(sel);
    if (IsQuad(sel.Type))
      return this.SelectQwordSelect(sel);
    var wide = IsWide(sel.Type);
    // the min/max canonicalization may have inverted the predicate this select's condition emits, in
    // which case the arms go with it the other way round (see InstructionSelector.Idioms)
    var (whenTrue, whenFalse) = this.HasSwappedArms(sel)
      ? (sel.IfFalse, sel.IfTrue)
      : (sel.IfTrue, sel.IfFalse);
    if (wide && this._flagSelects.TryGetValue(sel, out var wideCompare)) {
      if (!this.TryMinMaxDword(whenTrue, out var left) || !this.TryMinMaxDword(whenFalse, out var right))
        return false;
      return this.SelectBranchlessMinMax(sel, wideCompare, left, right);
    }
    MOperand ifTrue, ifFalse, ifTrueHi = null!, ifFalseHi = null!;
    if (wide) {
      if (!this.TryOperandPair(whenTrue, out ifTrue, out ifTrueHi)
          || !this.TryOperandPair(whenFalse, out ifFalse, out ifFalseHi))
        return false;
    } else if (!this.TryOperand(whenTrue, out ifTrue) || !this.TryOperand(whenFalse, out ifFalse)) {
      return false;
    }
    if (!wide && this._flagSelects.TryGetValue(sel, out var flagged))
      return this.SelectFlagSelect(sel, flagged, ifTrue, ifFalse);
    if (!this.TryOperand(sel.Condition, out var cond))
      return false;
    if (cond is not MOperand.Register) {
      if (!this.TryMaterializeScalar(cond, sel.Condition.Type, out var held))
        return this.Decline("select: condition is not materializable");
      cond = held;
    }

    // A 32-bit result is a register PAIR, so each arm moves twice - the diamond is the same shape,
    // and both halves have to be written on both paths or the untouched one keeps whatever the
    // other arm left in it.
    MOperand.Register destHi = null!;
    MOperand.Register destOp;
    if (wide) {
      var (lo, hi) = this.FreshPair(sel);
      destOp = lo;
      destHi = hi;
    } else {
      var dest = this.FreshVreg(sel.Type);
      this._vregs[sel] = dest;
      destOp = new MOperand.Register(dest);
    }

    var zero = new MOperand.Immediate(0);
    this._current.Instructions.Add(new MInstr(MOpcode.Cmp, [cond, zero],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
    if (this.PreferBranchlessSelect(sel, ifTrue, ifFalse, wide ? ifTrueHi : null, wide ? ifFalseHi : null)) {
      this.EmitBranchlessSelect(Condition.NotEqual, destOp, ifTrue, ifFalse);
      if (wide)
        this.EmitBranchlessSelect(Condition.NotEqual, destHi, ifTrueHi, ifFalseHi);
      return true;
    }

    var falseBlock = new MBlock($"{this._current.Label}.selfalse{this._splitCount}");
    var doneBlock = new MBlock($"{this._current.Label}.seldone{this._splitCount}");
    ++this._splitCount;

    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, ifTrue], MovEffect(destOp, ifTrue)));
    if (wide)
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destHi, ifTrueHi], MovEffect(destHi, ifTrueHi)));
    this._current.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(doneBlock.Label)],
      new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false),
      Condition.NotEqual));
    this._current.Successors.Add(doneBlock.Label);
    this._current.Successors.Add(falseBlock.Label);

    falseBlock.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, ifFalse], MovEffect(destOp, ifFalse)));
    if (wide)
      falseBlock.Instructions.Add(new MInstr(MOpcode.Mov, [destHi, ifFalseHi], MovEffect(destHi, ifFalseHi)));
    falseBlock.Successors.Add(doneBlock.Label);

    this._function.Blocks.Add(falseBlock);
    this._function.Blocks.Add(doneBlock);
    this._current = doneBlock;
    return true;
  }

  /// <summary>
  /// The word choice on the compare's own flags (see <c>FlagSelectCompare</c>), without
  /// materializing the comparison's truth value separately.
  /// </summary>
  private bool SelectFlagSelect(IrSelect sel, IrCmp compare, MOperand ifTrue, MOperand ifFalse) {
    if (this.CanSelectBranchlessMinMax(sel, compare))
      return this.SelectBranchlessMinMax(sel, compare, ifTrue, ifFalse);
    if (this.EmitCompareForFlags(compare, this.PredicateOf(compare)) is not { } cc)
      return false;
    var dest = this.FreshVreg(sel.Type);
    this._vregs[sel] = dest;
    var destOp = new MOperand.Register(dest);
    if (this.PreferBranchlessSelect(sel, ifTrue, ifFalse)) {
      this.EmitBranchlessSelect(cc, destOp, ifTrue, ifFalse);
      return true;
    }

    var falseBlock = new MBlock($"{this._current.Label}.selfalse{this._splitCount}");
    var doneBlock = new MBlock($"{this._current.Label}.seldone{this._splitCount}");
    ++this._splitCount;

    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, ifTrue], MovEffect(destOp, ifTrue)));
    this._current.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(doneBlock.Label)],
      new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false), cc));
    this._current.Successors.Add(doneBlock.Label);
    this._current.Successors.Add(falseBlock.Label);

    falseBlock.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, ifFalse], MovEffect(destOp, ifFalse)));
    falseBlock.Successors.Add(doneBlock.Label);

    this._function.Blocks.Add(falseBlock);
    this._function.Blocks.Add(doneBlock);
    this._current = doneBlock;
    return true;
  }

  /// <summary>
  /// The same diamond for a float result, with the one difference that decides the whole shape: a
  /// float on this target never lives in a register, so each arm is a load-and-store through the x87
  /// into the select's own frame cell rather than a <c>MOV</c> into its virtual register.
  ///
  /// <para>
  /// The cell is taken ONCE, before either arm, so both arms write the same slot - the mistake the
  /// wide integer arm's comment already warns about, where a half written on one path only keeps
  /// whatever the other path left. And <c>FLD</c>/<c>FSTP</c> leave the CPU flags alone (the x87 has
  /// a status word of its own), which is what lets the compare stay in front of the true arm and the
  /// conditional jump behind it, exactly as the integer form does.
  /// </para>
  ///
  /// <para>
  /// The IR reaches here from <c>MAX</c>/<c>MIN</c> and any other empty diamond <c>IfConversion</c>
  /// folds, with the result still at the width PB computed it. Optimized, the integer recovery pass
  /// usually turns the pair back into an integer select first, which is why this only showed as a
  /// decline with <c>--no-optimize</c> - selection is not allowed to depend on that.
  /// </para>
  /// </summary>
  private bool SelectFloatSelect(IrSelect sel) {
    var (whenTrue, whenFalse) = this.HasSwappedArms(sel)
      ? (sel.IfFalse, sel.IfTrue)
      : (sel.IfTrue, sel.IfFalse);
    if (!this.TryFloatOperand(whenTrue, out var ifTrue) || !this.TryFloatOperand(whenFalse, out var ifFalse))
      return false;
    if (this._flagSelects.TryGetValue(sel, out var compare)) {
      if (this.EmitFloatCompareFlags(compare) is not { } cc)
        return false;
      // Preserve the predicate and operand order, including ties and the existing unordered behavior.
      this.EmitX87(MOpcode.Fld, ifTrue, reads: true);
      this.EmitX87(MOpcode.Fld, ifFalse, reads: true);
      this._current.Instructions.Add(new MInstr(MOpcode.Fcmovcc, [],
        new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false), cc));
      this.EmitX87(MOpcode.Fstp, this.FloatCell(sel), reads: false);
      this._current.Instructions.Add(new MInstr(MOpcode.FstpSt0, [], MInstrEffect.None));
      return true;
    }
    if (!this.TryOperand(sel.Condition, out var cond))
      return false;
    if (cond is not MOperand.Register) {
      if (!this.TryMaterializeScalar(cond, sel.Condition.Type, out var held))
        return this.Decline("select: condition is not materializable");
      cond = held;
    }

    var destination = this.FloatCell(sel);
    var falseBlock = new MBlock($"{this._current.Label}.selfalse{this._splitCount}");
    var doneBlock = new MBlock($"{this._current.Label}.seldone{this._splitCount}");
    ++this._splitCount;

    var zero = new MOperand.Immediate(0);
    this._current.Instructions.Add(new MInstr(MOpcode.Cmp, [cond, zero],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: false, WritesMemory: false)));
    this.EmitX87(MOpcode.Fld, ifTrue, reads: true);
    this.EmitX87(MOpcode.Fstp, destination, reads: false);
    this._current.Instructions.Add(new MInstr(MOpcode.Jcc, [new MOperand.LabelRef(doneBlock.Label)],
      new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false),
      Condition.NotEqual));
    this._current.Successors.Add(doneBlock.Label);
    this._current.Successors.Add(falseBlock.Label);

    this._current = falseBlock;
    this.EmitX87(MOpcode.Fld, ifFalse, reads: true);
    this.EmitX87(MOpcode.Fstp, destination, reads: false);
    falseBlock.Successors.Add(doneBlock.Label);

    this._function.Blocks.Add(falseBlock);
    this._function.Blocks.Add(doneBlock);
    this._current = doneBlock;
    return true;
  }

  /// <summary>
  /// Width changes between the two integer sizes this target has registers for. Widening a word to a
  /// pair sets the high half from the source's sign (<c>SAR 15</c> smears the sign bit across it) or
  /// from zero; narrowing a pair to a word is just its low half, which is already a register of its
  /// own - so a truncation costs no instruction at all.
  /// </summary>
  /// <summary>Returns the constant high word of an extension when the source sign is known.</summary>
  private MOperand.Immediate? KnownExtensionWord(IrCast cast) {
    if (cast.Op == IrCastOp.ZExt)
      return new MOperand.Immediate(0);
    if (!this._target.Optimize)
      return null;
    var bits = this._knownBits.For(cast.Value);
    if (bits.Width is <= 0 or > 64)
      return null;
    var sign = 1UL << (bits.Width - 1);
    if (bits.AreZero(sign))
      return new MOperand.Immediate(0);
    return bits.AreOne(sign) ? new MOperand.Immediate(ushort.MaxValue) : null;
  }

  /// <summary>
  /// Use the 386 extending move only for a genuine narrow register or memory operand, and only where
  /// O0091's cost decision prefers it (Pentium-or-later SPEED) over the byte move and clear.
  /// </summary>
  private bool TryEmitByteExtension(IrCast cast, MOperand source, MOperand.Register ax) {
    if (!this.PrefersIndependentByteExtension
        || source is not (MOperand.Register or MOperand.Memory or MOperand.StackSlot
          or MOperand.DataCell or MOperand.ParamCell))
      return false;
    var opcode = this.KnownExtensionWord(cast) is { Value: 0 } ? MOpcode.Movzx : MOpcode.Movsx;
    this._current.Instructions.Add(new MInstr(opcode, [ax, source], MovEffect(ax, source)));
    return true;
  }

  private bool SelectCast(IrCast cast, MBlock block) {
    var from = cast.Value.Type;
    var to = cast.Type;
    if (this._target.Optimize && IsReciprocalLongExtension(cast))
      return true;
    if (this.PrefersIndependentByteExtension && cast.Op is IrCastOp.ZExt or IrCastOp.SExt
        && from.IsInteger && from.Bits == 8 && to.IsInteger && to.Bits is 16 or 32
        && cast.Value is not IrConstantInt) {
      if (!this.TryOperand(cast.Value, out var source))
        return false;
      var dest = this.FreshVreg(to);
      if (this.TryEmitByteExtension(new MOperand.Register(dest), source, cast.Op == IrCastOp.SExt)) {
        this._vregs[cast] = dest;
        return true;
      }
    }
    switch (cast.Op) {
      // A same-width integer bit cast changes only signedness (KnownBitsSimplify keeps a result's
      // type this way); the bits are a plain copy.
      case IrCastOp.BitCast when from.IsInteger && to.IsInteger && from.Bits == to.Bits && from.Bits is 8 or 16: {
        if (!this.TryOperand(cast.Value, out var same))
          return false;
        var copy = this.FreshVreg(to);
        var copyDest = new MOperand.Register(copy);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [copyDest, same], MovEffect(copyDest, same)));
        this._vregs[cast] = copy;
        return true;
      }
      // ...and the DWORD of it, `u32 -> i32`: the same copy of the bits, as a pair of words (#940).
      // The 64-bit one is SelectQwordBitCast below.
      case IrCastOp.BitCast when from.IsInteger && to.IsInteger && from.Bits == to.Bits && IsWide(from): {
        if (!this.TryOperandPair(cast.Value, out var low, out var high))
          return false;
        var (lowCopy, highCopy) = this.FreshPair(cast);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lowCopy, low], MovEffect(lowCopy, low)));
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [highCopy, high], MovEffect(highCopy, high)));
        return true;
      }
      // BASIC's comparison result is already -1/0 in a full word, so widening it to i16 is nothing
      case IrCastOp.SExt when from.IsBool && to.IsInteger && to.Bits == 16 && this._vregs.TryGetValue(cast.Value, out var truth): {
        this._vregs[cast] = truth;
        return true;
      }
      // ...and the LONG of it. A truth value is a full word of -1 or 0, so sign-extending it to 32
      // bits repeats that word: -1 becomes FFFF:FFFF and 0 becomes 0000:0000. Both halves are
      // therefore the same register, which is what `s& = (a% = b%)` asks for - BASIC's comparison IS
      // a value, and a LONG one was the shape that declined.
      case IrCastOp.SExt when from.IsBool && IsWide(to): {
        if (!this.TryOperand(cast.Value, out var truthWide))
          return false;
        var (lowHalf, highHalf) = this.FreshPair(cast);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lowHalf, truthWide], MovEffect(lowHalf, truthWide)));
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [highHalf, truthWide], MovEffect(highHalf, truthWide)));
        return true;
      }
      // ...and the BYTE of it. A truth value is a full word of -1 or 0, so its low byte is 0xFF or
      // 0x00 - which IS the byte truth value, with no work to do beyond naming the low half. The
      // rename is the same one a Trunc to a byte uses; the spiller gives each mention its own size
      // back, so the word and the byte view of one register do not collide.
      case IrCastOp.SExt when from.IsBool && to.IsInteger && to.Bits == 8: {
        if (!this.TryOperand(cast.Value, out var truthByte))
          return false;
        if (truthByte is MOperand.Register truthWord) {
          this._vregs[cast] = truthWord.Reg with { Size = MRegSize.Byte };
          return true;
        }
        var byteReg = this.FreshVreg(cast.Type);
        var byteDest = new MOperand.Register(byteReg);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [byteDest, truthByte], MovEffect(byteDest, truthByte)));
        this._vregs[cast] = byteReg;
        return true;
      }
      // BASIC truth is a FULL WORD of -1 or 0, so widening a bool to a number is not a copy: the
      // value wanted is 1 or 0. Masking the low bit is what turns one into the other, and it is the
      // reason this cannot share the integer widening below - that one would produce -1.
      case IrCastOp.ZExt when from.IsBool && to.IsInteger && to.Bits is 16 or 32: {
        if (!this.TryOperand(cast.Value, out var truth))
          return false;
        var one = new MOperand.Immediate(1);
        if (IsWide(to)) {
          var (low, high) = this.FreshPair(cast);
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [low, truth], MovEffect(low, truth)));
          this._current.Instructions.Add(new MInstr(MOpcode.And, [low, one],
            new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
              ReadsMemory: false, WritesMemory: false)));
          var zero = new MOperand.Immediate(0);
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, zero], MovEffect(high, zero)));
          return true;
        }
        var narrow = this.FreshVreg(cast.Type);
        var dest = new MOperand.Register(narrow);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, truth], MovEffect(dest, truth)));
        this._current.Instructions.Add(new MInstr(MOpcode.And, [dest, one],
          new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
            ReadsMemory: false, WritesMemory: false)));
        this._vregs[cast] = narrow;
        return true;
      }
      // A BYTE widened to a WORD or a DWORD. There were cases here for a bool source, for a word
      // reaching a dword and for either reaching a qword, and none for a byte - so `u8 -> i16`
      // declined 339 times over the SVGA corpus alone, `-> u16` 15 more and `-> i32` 94: 448 of the
      // routing gaps there, the largest single reason the direct emitter could not be retired. The
      // SIGNED twin is the case immediately below, where CBW does the whole of it.
      //
      // Staged through the physical AX rather than through a byte VIEW of the destination vreg.
      // The view is what ScratchU8ToWord does; it depends on every consumer handing a mention back
      // its own size, and staging avoids the question. The earlier CPU tiers retain this sequence;
      // O0091 selects direct extensions above for later SPEED targets, eligible 386+ memory loads
      // are widened directly by SelectExtendingByteLoad (O0237), and an optimized 386 widens a
      // register or spill-cell byte with MOVZX/MOVSX directly into AX (O0089).
      //
      // The 32-bit half arrived second, and its first diagnosis is kept here because it was WRONG. A
      // version of this case that also built the dword pair made five DRAW_* corpus suites fail with
      // `Operand size mismatch: DX vs [BP-90]`, and removing only that half made them clean again,
      // which read as a defect in forming the pair. It was not. Dumping the machine IR showed the
      // extension emitting correctly - XOR AH,AH / MOV AL,[slot] / MOV lo,AX / XOR hi,hi - and then
      // the 32-bit CALL ARGUMENT staging peeling the widening cast away and reading the ORIGINAL byte
      // into DX: its guard was `!IsWide(...)`, "narrower than 32 bits", which a BYTE satisfies too.
      // That peel requires a word source now, so the pair stands and the 94 declines are closed. Two
      // rounds of reasoning about the spiller had not found it; one instruction dump did.
      case IrCastOp.ZExt when from.IsInteger && from.Bits == 8 && to.IsInteger && to.Bits is 16 or 32: {
        if (!this.TryOperand(cast.Value, out var source))
          return false;
        // Staged through the physical AX rather than through a byte VIEW of the destination vreg.
        // The view is what ScratchU8ToWord does and it is not spill-safe: FindVirtualSize takes the
        // WIDEST mention of a virtual register and Rewrite then applies that one size to every
        // mention, so the byte reference silently becomes a word one and the emitter meets
        // `MOV DL, <word slot>`. Five corpus suites failed exactly that way before this was staged.
        var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
        var ah = new MOperand.Register(MReg.Physical_(Reg.AH, MRegSize.Byte));
        var al = new MOperand.Register(MReg.Physical_(Reg.AL, MRegSize.Byte));
        // Load first: the spiller may rematerialize a far-memory segment through AX.
        // Clearing AH before that load would retain the segment's high byte in the widened value.
        if (!this.TryEmitByteExtension(cast, source, ax)) {
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [al, source], MovEffect(al, source)));
          this._current.Instructions.Add(new MInstr(MOpcode.Xor, [ah, ah],
            new MInstrEffect(WrittenRegs: [0], ReadRegs: [0, 1], ReadsFlags: false, WritesFlags: true,
              ReadsMemory: false, WritesMemory: false)));
        }
        if (IsWide(to)) {
          var (low, high) = this.FreshPair(cast);
          var zero = new MOperand.Immediate(0);
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [low, ax], MovEffect(low, ax)));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, zero], MovEffect(high, zero)));
          return true;
        }
        var dest = this.FreshVreg(cast.Type);
        var word = new MOperand.Register(dest);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [word, ax], MovEffect(word, ax)));
        this._vregs[cast] = dest;
        return true;
      }
      // The SIGNED twin of the widening above, and CBW is the whole of it: the 8086 sign-extends AL
      // into AX in one instruction, so the staging is a byte move and that. It goes through the
      // physical AX for the same reason the zero-extension does - a byte VIEW of the destination
      // vreg is not spill-safe - and CBW has nowhere else to work anyway.
      case IrCastOp.SExt when from.IsInteger && from.Bits == 8 && to.IsInteger && to.Bits is 16 or 32: {
        if (!this.TryOperand(cast.Value, out var source))
          return false;

        var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
        var al = new MOperand.Register(MReg.Physical_(Reg.AL, MRegSize.Byte));
        if (!this.TryEmitByteExtension(cast, source, ax)) {
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [al, source], MovEffect(al, source)));
          this._current.Instructions.Add(new MInstr(MOpcode.Cbw, [],
            new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
              ReadsMemory: false, WritesMemory: false), condition: null, clobbers: [Reg.AX]));
        }
        if (IsWide(to)) {
          // ...and CWD carries the sign on into the high word, which is what makes this a 32-bit
          // signed widening rather than a 16-bit one with rubbish above it.
          var (low, high) = this.FreshPair(cast);
          var dx = new MOperand.Register(MReg.Physical_(Reg.DX, MRegSize.Word));
          MOperand upper = dx;
          if (this.KnownExtensionWord(cast) is { } known)
            upper = known;
          else
            this._current.Instructions.Add(new MInstr(MOpcode.Cwd, [],
              new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
                ReadsMemory: false, WritesMemory: false), condition: null, clobbers: [Reg.DX]));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [low, ax], MovEffect(low, ax)));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, upper], MovEffect(high, upper)));
          return true;
        }
        var widened = this.FreshVreg(cast.Type);
        var wide = new MOperand.Register(widened);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [wide, ax], MovEffect(wide, ax)));
        this._vregs[cast] = widened;
        return true;
      }
      case IrCastOp.SExt or IrCastOp.ZExt when IsWide(to) && from.IsInteger && from.Bits == 16: {
        if (!this.TryOperand(cast.Value, out var source))
          return false;
        var (lo, hi) = this.FreshPair(cast);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lo, source], MovEffect(lo, source)));
        if (this.KnownExtensionWord(cast) is { } known) {
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [hi, known], MovEffect(hi, known)));
          return true;
        }
        // sign-extend: copy the value and smear its sign bit over the whole high word
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [hi, source], MovEffect(hi, source)));
        this.EmitSignSmear(hi);
        return true;
      }
      // A SINGLE reinterpreted as the integer of the same width, and back. The lowering emits this
      // pair to clear a float's sign bit for ABS - `bitcast -> and 0x7FFFFFFF -> bitcast` - and the
      // bit-twiddle is what --emit-c and --emit-llvm render, so the shape stays and the selector
      // learns it rather than the middle end being changed to suit one target.
      //
      // The four-byte slot is the whole mechanism: an intermediate float lives in a TBYTE cell at the
      // x87's own width, and its SINGLE bit pattern only exists once something stores it at four
      // bytes. That is the same store PopRounded makes, for the same reason.
      case IrCastOp.BitCast when from.IsFloat && from.Bits == 32 && IsWide(to): {
        if (!this.TryFloatOperand(cast.Value, out var source))
          return false;
        this.EmitX87(MOpcode.Fld, source, reads: true);
        var slot = this._function.StackSlots.Count;
        this._function.StackSlots.Add(4);
        this.EmitX87(MOpcode.Fstp, new MOperand.StackSlot(slot, MRegSize.Dword), reads: false);
        var word = new MOperand.StackSlot(slot, MRegSize.Word);
        var (lo, hi) = this.FreshPair(cast);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lo, word], MovEffect(lo, word)));
        var above = Shifted(word, 2);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [hi, above], MovEffect(hi, above)));
        return true;
      }
      case IrCastOp.BitCast when from.IsInteger && IsWide(from) && to.IsFloat && to.Bits == 32: {
        if (!this.TryOperandPair(cast.Value, out var low, out var high))
          return false;
        var slot = this._function.StackSlots.Count;
        this._function.StackSlots.Add(4);
        var word = new MOperand.StackSlot(slot, MRegSize.Word);
        this.StoreWord(word, low);
        this.StoreWord(Shifted(word, 2), high);
        this.EmitX87(MOpcode.Fld, new MOperand.StackSlot(slot, MRegSize.Dword), reads: true);
        this.EmitX87(MOpcode.Fstp, this.FloatCell(cast), reads: false);
        return true;
      }
      // The DOUBLE twin of the pair above, and simpler: a QUAD already lives in a qword frame cell,
      // so the eight-byte store IS the result and no register pair is minted for it.
      case IrCastOp.BitCast when from.IsFloat && from.Bits == 64 && IsQuad(to): {
        if (!this.TryFloatOperand(cast.Value, out var source))
          return false;
        this.EmitX87(MOpcode.Fld, source, reads: true);
        var slot = this._function.StackSlots.Count;
        this._function.StackSlots.Add(8);
        this.EmitX87(MOpcode.Fstp, new MOperand.StackSlot(slot, MRegSize.Qword), reads: false);
        this._qslots[cast] = slot;
        return true;
      }
      case IrCastOp.BitCast when from.IsInteger && IsQuad(from) && to.IsFloat && to.Bits == 64: {
        if (!this.TryQwordSlot(cast.Value, out var source))
          return false;
        this.EmitX87(MOpcode.Fld, new MOperand.StackSlot(source, MRegSize.Qword), reads: true);
        this.EmitX87(MOpcode.Fstp, this.FloatCell(cast), reads: false);
        return true;
      }
      case IrCastOp.SExt or IrCastOp.ZExt when IsQuad(to) && IsWide(from):
        return this.SelectWideToQword(cast);
      case IrCastOp.SExt or IrCastOp.ZExt when IsQuad(to) && from.IsBool:
        return this.SelectBoolToQword(cast);
      // (a constant keeps the constant-narrowing arm further down, which needs no cell)
      case IrCastOp.Trunc when IsQuad(from) && to.IsInteger && to.Bits is 8 or 16 or 32
          && cast.Value is not IrConstantInt:
        return this.SelectQwordTruncation(cast);
      case IrCastOp.BitCast when IsQuad(from) && IsQuad(to):
        return this.SelectQwordBitCast(cast);
      // An INTEGER straight into a QUAD, which `q = q * 3 + n%` asks for. There are arms for 16->32
      // and for 32->64 and this is neither, so it declined - and only with the OPTIMIZER OFF, because
      // instcombine otherwise splits the widening into the two steps that do exist. The composition
      // is the same one instcombine performs, done here so the shape does not depend on it.
      case IrCastOp.SExt or IrCastOp.ZExt when IsQuad(to) && from.IsInteger && from.Bits == 16:
        return this.SelectWordToQword(cast);
      // A BYTE or INT8 into a QUAD: pb36's exact arithmetic computes `d * 256 + w` over a BYTE at 64
      // bits, and no arm took the byte.
      case IrCastOp.SExt or IrCastOp.ZExt when IsQuad(to) && from.IsInteger && from.Bits == 8:
        return this.SelectByteToQword(cast);
      // A BYTE is the low half of the word already holding the value, so narrowing to one is a
      // change of VIEW rather than of content: the same virtual register, named at byte width. That
      // is the same reinterpretation the runtime-call staging does when it needs AL out of AX, and
      // it is why no masking instruction is emitted - nothing above the low eight bits is readable
      // through a byte-sized name.
      case IrCastOp.Trunc when from.IsInteger && from.Bits == 16 && to.IsInteger && to.Bits <= 8: {
        if (!this.TryOperand(cast.Value, out var source))
          return false;
        if (source is MOperand.Register word) {
          this._vregs[cast] = word.Reg with { Size = MRegSize.Byte };
          return true;
        }
        // a constant has no register to rename, so it is moved into one at byte width - the move is
        // what the narrowing costs when the value did not arrive in a register to begin with
        var narrowed = this.FreshVreg(cast.Type);
        var dest = new MOperand.Register(narrowed);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, source], MovEffect(dest, source)));
        this._vregs[cast] = narrowed;
        return true;
      }
      // Narrowing a CONSTANT is arithmetic the compiler can do itself, whatever the widths. It
      // normally never reaches here - IrConstFold folds it - but a function with an armed error
      // handler is skipped by the whole optimizer, because a raise can enter it where the CFG shows
      // no edge. So the one place a folded constant is guaranteed NOT to have been folded is exactly
      // the place that has to select it.
      case IrCastOp.Trunc when cast.Value is IrConstantInt constant && to.IsInteger && to.Bits is 8 or 16 or 32: {
        var wrapped = to.Bits switch {
          8 => (sbyte)constant.Value,
          16 => (short)constant.Value,
          _ => (int)constant.Value,
        };
        if (!IsWide(to)) {
          var narrow = this.FreshVreg(to);
          var dest = new MOperand.Register(narrow);
          var value = new MOperand.Immediate((short)wrapped);
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, value], MovEffect(dest, value)));
          this._vregs[cast] = narrow;
          return true;
        }
        var (low, high) = this.FreshPair(cast);
        var lowHalf = new MOperand.Immediate((short)wrapped);
        var highHalf = new MOperand.Immediate((short)(wrapped >> 16));
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [low, lowHalf], MovEffect(low, lowHalf)));
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, highHalf], MovEffect(high, highHalf)));
        return true;
      }
      // A near pointer on this target IS its offset, so reading one as a number changes nothing about
      // the bits - only what they are called. That makes this the same change of VIEW the byte
      // truncation above performs: the register already holding the address is renamed, and the cast
      // costs no instruction. A frame cell reaches here having had its LEA emitted by its own alloca.
      //
      // A module-level or STATIC variable is a data LABEL rather than a register, so there is nothing
      // to rename and its offset is materialized the way an indexed access into it already is.
      case IrCastOp.PtrToInt when to.IsInteger && to.Bits == 16: {
        // CODEPTR of a label: a point in this function's own code, which is the one address no
        // instruction produces and only the assembler knows. MOperand.BlockOffset already names it -
        // it is how ON ERROR arms a handler - so this is that operand moved into a register.
        if (cast.Value is IrBlockAddress blockAddress) {
          var labelReg = this.FreshVreg(to);
          var labelDest = new MOperand.Register(labelReg);
          var here = new MOperand.BlockOffset(blockAddress.Block.Label);
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [labelDest, here], MovEffect(labelDest, here)));
          this._vregs[cast] = labelReg;
          return true;
        }
        // The FAR ENTRY of a procedure - its thunk, not its own label. Both are LabelRef and both
        // resolve through the same callee lookup; naming the thunk is what makes the 32-bit value a
        // far call may actually reach, which is the whole of what a delegate stores.
        if (cast.Value is IrFarEntry farEntry) {
          var thunkReg = this.FreshVreg(to);
          var thunkDest = new MOperand.Register(thunkReg);
          var thunk = new MOperand.LabelRef(farEntry.ThunkName);
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [thunkDest, thunk], MovEffect(thunkDest, thunk)));
          this._vregs[cast] = thunkReg;
          return true;
        }
        if (cast.Value is IrFunction function) {
          var offsetReg = this.FreshVreg(to);
          var offsetDest = new MOperand.Register(offsetReg);
          var address = new MOperand.LabelRef(function.Name);
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [offsetDest, address], MovEffect(offsetDest, address)));
          this._vregs[cast] = offsetReg;
          return true;
        }
        if (cast.Value is IrGlobalVariable global) {
          if (!IsAddressableGlobal(global))
            return this.Decline($"ptrtoint: global '{global.Name}' has no addressable data cell");
          var offsetReg = this.FreshVreg(to);
          var offsetDest = new MOperand.Register(offsetReg);
          var address = new MOperand.DataOffset(global.Name, 0);
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [offsetDest, address], MovEffect(offsetDest, address)));
          this._vregs[cast] = offsetReg;
          return true;
        }
        if (!this.TryOperand(cast.Value, out var pointer))
          return false;
        // A constant address - the null data pointer of a dynamic array nothing has dimensioned yet,
        // forwarded into the descriptor a call passes (#957) - is a word like any other immediate.
        if (pointer is MOperand.Immediate)
          pointer = this.InRegister(pointer);
        if (pointer is not MOperand.Register held)
          return this.Decline("ptrtoint: the address is not in a register");
        this._vregs[cast] = held.Reg with { Size = MRegSize.Word };
        return true;
      }
      // ...and the same rename read the other way: a word becomes an address. GOTO DWORD's target is
      // the low half of a PB code pointer, and on a near target that half IS the address.
      case IrCastOp.IntToPtr when from.IsInteger && from.Bits == 16: {
        if (!this.TryOperand(cast.Value, out var word))
          return false;
        if (word is MOperand.Immediate)
          word = this.InRegister(word);   // a pointer field a constant was forwarded out of
        if (word is not MOperand.Register number)
          return this.Decline("inttoptr: the value is not in a register");
        this._vregs[cast] = number.Reg with { Size = MRegSize.Word };
        return true;
      }
      case IrCastOp.Trunc when IsWide(from) && to.IsInteger && to.Bits == 16: {
        if (!this.TryOperandPair(cast.Value, out var lo, out _))
          return false;
        if (lo is not MOperand.Register low)
          return this.Decline("cast: truncation of a constant pair");
        this._vregs[cast] = low.Reg;      // the low half IS the narrowed value - no instruction needed
        return true;
      }
      // ...and a dword down to a BYTE is those same two renames composed: the low word holds the low
      // eight bits, and naming that register at byte width is the view the word-to-byte case above
      // already relies on. Neither step reads anything the other discards, so no instruction is
      // emitted for either.
      case IrCastOp.Trunc when IsWide(from) && to.IsInteger && to.Bits <= 8: {
        if (!this.TryOperandPair(cast.Value, out var lo, out _))
          return false;
        if (lo is not MOperand.Register low)
          return this.Decline("cast: truncation of a constant pair");
        this._vregs[cast] = low.Reg with { Size = MRegSize.Byte };
        return true;
      }
      // ...and the FPToSI half emits NOTHING. Selection walks instructions in order, so it reaches
      // the truncation first and would decline there before the pair was ever recognised; the work
      // happens when its consumer is selected, which is the only point at which both halves are known.
      case IrCastOp.FPToSI when to.IsInteger && to.Bits == 64 && from.IsIeeeFloat
          && cast.Users is [IrCast { Op: IrCastOp.SIToFP, Type.IsIeeeFloat: true }]:
        return true;
      // ...and when the i64 is a value the program KEEPS - a FIX cell is a scaled int64, so the
      // conversion ends in storage rather than in a matching SIToFP - it becomes a qword cell of its
      // own. The truncation still goes through rt_trunc for the reason the pair below does: FISTP
      // rounds by the control word, and FPToSI means toward zero everywhere else in this compiler.
      case IrCastOp.FPToSI when IsQuad(to) && from.IsIeeeFloat:
        return this.SelectTruncationToQword(cast);
      // FIX and INT truncate a float toward zero by going through a 64-BIT integer, and the round
      // trip is the whole operation - the i64 is never a value the program can see, only the shape
      // the truncation takes. Selected as a pair it becomes the rt_trunc the direct emitter calls;
      // selected apart, the intermediate would need a four-register integer this back end does not
      // have, and declines.
      case IrCastOp.SIToFP when to.IsIeeeFloat
          && cast.Value is IrCast { Op: IrCastOp.FPToSI, Type: { IsInteger: true, Bits: 64 } } inner
          && inner.Value.Type.IsIeeeFloat && inner.Users.Count == 1:
        return this.SelectTruncationTowardZero(inner, cast);
      // ...unless every consumer is a floating operation that can read the INTEGER out of memory, in
      // which case the conversion is the operation's own and all this leaves behind is the cell to
      // read it from (see InstructionSelector.Idioms)
      case IrCastOp.SIToFP when to.IsIeeeFloat && this.StagesAsInteger(cast):
        return true;
      case IrCastOp.SIToFP when to.IsIeeeFloat:
        return this.SelectIntToFloat(cast);
      // The same routine: it stages an unsigned source one size larger with the extra half zeroed,
      // which is what makes FILD's signed read give the unsigned value back.
      case IrCastOp.UIToFP when to.IsIeeeFloat:
        return this.SelectIntToFloat(cast);
      case IrCastOp.FPToSI or IrCastOp.FPToSIRound when from.IsIeeeFloat && to.IsInteger && to.Bits is 8 or 16 or 32:
        return this.SelectFloatToInt(cast);
      case IrCastOp.FPToUI or IrCastOp.FPToUIRound when from.IsIeeeFloat && IsQword(to):
        return this.SelectFloatToQword(cast);
      case IrCastOp.FPToSIRound when from.IsIeeeFloat && IsQuad(to):
        return this.SelectRoundingToQword(cast);
      // The x87 stores only SIGNED integers, so an unsigned target is staged one size larger than
      // itself: a WORD's 65535 does not fit a signed word but fits a signed dword, and a DWORD's
      // 4294967295 needs the qword store. The bits that come back are the value either way.
      //
      // The ROUNDING opcode, and only it. FISTP rounds, so this sequence never was the truncating
      // FPToUI it used to be matched on - it is the unsigned twin of SelectFloatToInt, and a plain
      // FPToUI now declines rather than being answered with a conversion that rounds.
      case IrCastOp.FPToUIRound when from.IsIeeeFloat && to.IsInteger && to.Bits is 8 or 16 or 32:
        return this.SelectFloatToUnsigned(cast);
      case IrCastOp.FPExt or IrCastOp.FPTrunc when from.IsIeeeFloat && to.IsIeeeFloat:
        return this.SelectFloatResize(cast);
      default:
        return this.Decline($"cast: {cast.Op} {from} -> {to}");
    }
  }

  /// <summary>
  /// A direct near call using the convention recorded on <see cref="IrCall"/>. BASIC/PASCAL push
  /// argument groups left to right and let the callee clean; CDECL/STDCALL push them right to left,
  /// with CDECL restoring SP in the caller. FASTCALL/WATCALL put leading values in the descriptor's
  /// physical registers and push only the overflow; Watcom also restores that overflow in the caller.
  /// Integer results arrive in AX or DX:AX and IEEE results in ST(0).
  ///
  /// The call is marked as clobbering every allocatable register, which is the truth on this ABI
  /// (a callee owns AX-DX as scratch and may use SI/DI for loop residency without saving them).
  /// Allocation therefore refuses to keep any value in a register across the call, and - having no
  /// spilling yet - declines such a function rather than miscompiling it.
  /// </summary>
  /// <summary>
  /// Microsoft Binary Format reaches selection only in a load/conversion or conversion/store pair.
  /// The x87 cannot compute on those bits - they are a storage encoding with another exponent bias
  /// and layout - so the pair is emitted as an address-bound conversion routine. Any MBF value that
  /// escapes that shape still declines; treating mbf32 as f32 or mbf64 as f64 reads another number.
  /// </summary>

  /// <summary>
  /// Whether <paramref name="instruction"/> is one of the four an MBF number legitimately takes part
  /// in: the load feeding its conversion, the conversion, the conversion back, and the store that
  /// consumes it. Matching on the CONSUMER is how the existing FPToSI/SIToFP pair is recognised -
  /// selection walks in order and would otherwise decline the first half before the second was known.
  /// </summary>
  private static bool IsMbfConversionShape(IrInstruction instruction) => instruction switch {
    IrLoad { Type.IsMbf: true } load => load.Users is [IrCast { Op: IrCastOp.MbfToFP }],
    IrCast { Op: IrCastOp.MbfToFP } cast => cast.Value is IrLoad { Type.IsMbf: true },
    IrCast { Op: IrCastOp.FPToMbf } cast => cast.Users is [IrStore],
    IrStore { Value: IrCast { Op: IrCastOp.FPToMbf } } => true,
    _ => false,
  };

  private bool RefusesMbf(IrInstruction instruction) {
    // The three that only MOVE or CONVERT the bits are allowed through; see SelectMbfLoad. A load
    // whose consumer is the MbfToFP cast, that cast, and the FPToMbf/store pair are the whole surface
    // - anything that would COMPUTE on MBF bits still declines, because the x87 cannot.
    if (IsMbfConversionShape(instruction))
      return false;
    if (instruction.Type.IsMbf)
      // The instruction KIND is named, not just the type. Every MBF decline looks alike otherwise,
      // and the one that mattered here was a cast feeding a PHI - which said that mem2reg had
      // promoted the cell, so the conversions had no address left to work through.
      return this.Decline($"Microsoft Binary Format ({instruction.Type} in {instruction.GetType().Name}) "
        + "outside the load/convert/store shape");
    foreach (var operand in instruction.Operands)
      if (operand.Type.IsMbf)
        return this.Decline($"an operand in Microsoft Binary Format ({operand.Type})");
    return false;
  }

  /// <summary>
  /// Whether a declaration names a RUNTIME routine rather than an external user procedure. The IR
  /// spells the runtime <c>rt_*</c> and the LLVM intrinsics <c>llvm.*</c>; a DECLARE in the source
  /// keeps the programmer's own name, and nothing else is reserved.
  /// </summary>
  private static bool IsRuntimeName(string name)
    => name.StartsWith("rt_", StringComparison.Ordinal) || name.StartsWith("llvm.", StringComparison.Ordinal);

  private bool SelectCall(IrCall call, MBlock block) {
    var callee = call.Callee as IrFunction;
    // A declaration is one of two very different things. A RUNTIME routine has a hand-written body
    // with a register convention, and reaching it needs an entry in the ABI table - anything not
    // listed declines, which is the signal the coverage census reads. An EXTERNAL user procedure has
    // no body HERE but a source-declared ABI, supplied by another object file and resolved by the
    // linker; its IrCall convention chooses the ordinary stack-call path below.
    if (callee is { IsDeclaration: true }) {
      if (NonLocalJumpIntrinsics.Contains(callee.Name))
        return this.SelectNonLocalJumpIntrinsic(call, callee);
      if (MathSequence(callee.Name, this._target.Cpu386OrLater) is { } sequence)
        return this.SelectMathIntrinsic(call, callee, sequence);
      if (callee.Name == "rt_str_concat_n")
        return this.SelectMultiConcat(call);
      if (RuntimeAbi.For(callee.Name) is { } routine) {
        var segment = this._defaultSegments?.Before(call);
        if (IrDefaultSegmentAnalysis.IsPackedVgaPoke(call, segment)
            || IrDefaultSegmentAnalysis.IsPackedVgaPeek(call, segment))
          routine = routine with { Label = routine.Label + "_vga" };
        return this.SelectRuntimeCall(call, callee, routine);
      }
      if (IsRuntimeName(callee.Name))
        return this.Decline(callee.Name == "rt_draw"
          ? "DRAW: text is not a proved supported constant; dynamic DRAW interpretation is not implemented"
          : $"call: {callee.Name} (runtime declaration - not in the runtime ABI table)");
    }

    var calleeName = callee?.Name ?? "indirect procedure";
    if (!call.Type.IsVoid && !call.Type.IsIeeeFloat && !IsWide(call.Type) && !IsQuad(call.Type)
        && RegSize(call.Type) != MRegSize.Word
        && call.Type is not { IsInteger: true, Bits: 8 })
      return this.Decline($"call: {calleeName} returns {call.Type} (unsupported result shape)");

    var abi = X86CallAbi.For(call.Convention);
    // A pb36 DELEGATE call is far by construction and is the only far one: the code half of a closure
    // names an entry thunk, which turns the far call back into a near one before the callee sees it.
    // Every other far convention still declines - there is no far DEFINITION here to return to.
    var closureCall = call.Convention == IrCallConvention.BasicClosure;
    if (abi.Distance != X86CallDistance.Near && !closureCall)
      return this.Decline($"call: {calleeName} uses a far return address");
    var callArguments = call.Args.ToList();
    if (callee?.PrivateResultWordOffsets is not null)
      callArguments.RemoveAt(callArguments.Count - 1);

    var argumentClasses = callArguments.Select((argument, index) => callee?.HasPrivateFarParameter(index) == true
      ? X86ArgumentClass.FarPointer : X86CallAbi.Classify(argument.Type)).ToArray();
    var registerLayout = X86CallAbi.PlanRegisterArguments(call.Convention, argumentClasses);
    if (registerLayout.UnsupportedRegisterArgumentIndex is { } unsupportedIndex)
      return this.Decline($"call: {calleeName} uses {call.Convention} register arguments "
        + $"(unsupported argument shape {callArguments[unsupportedIndex].Type})");
    // Only the arguments that ACTUALLY travel in a register are held to its width. Asking it of all of
    // them declined a FASTCALL whose fourth argument - long past the three registers, on the stack like
    // any other - happened to be a LONG, which the stack path has always handled.
    foreach (var placement in registerLayout.RegisterArguments)
      if (X86CallAbi.WordsOf(argumentClasses[placement.ArgumentIndex]) != placement.WordRegisters.Count)
        return this.Decline($"call: {calleeName} uses {call.Convention} register arguments "
          + $"(word arguments only; got {callArguments[placement.ArgumentIndex].Type})");
    var stackArguments = registerLayout.StackArguments(callArguments.Count);
    var arguments = abi.StackArgumentOrder == X86StackArgumentOrder.RightToLeft
      ? stackArguments.Reverse()
      : stackArguments;
    var stackBytes = 0;
    foreach (var index in arguments) {
      // A register convention's far pointer that did not get a pair is still a segment:offset pair on
      // the stack (Watcom overflow, Borland's stacked far pointer); the stack conventions keep pushing
      // the one offset word they always have.
      if (!this.PushStackCallArgument(callArguments[index], calleeName, out var argumentBytes,
            callee?.HasPrivateFarParameter(index) == true,
            farPair: X86CallAbi.IsRegisterConvention(call.Convention) && argumentClasses[index] == X86ArgumentClass.FarPointer))
        return false;
      stackBytes += argumentBytes;
    }

    MOperand callTarget;
    if (closureCall) {
      // The target is the closure's own CELL, read as a dword: `CALL DWORD PTR [cell]` is the only
      // far call the 8086 has through memory, and there is no register form because the address does
      // not fit in a register. Naming the cell rather than loading it also keeps the address out of
      // the allocator, which matters here for the same reason it does for inline asm - the call
      // clobbers everything, so a register holding the target across it has nowhere to live.
      if (this.ClosureCell(call.Callee) is not { } cell)
        return false;
      callTarget = cell;
    } else if (callee is not null)
      callTarget = new MOperand.LabelRef(callee.Name);
    else {
      // The IR's generic pointer type is a NEAR code offset here, not PB36's source-level fat closure
      // (ProcPtrType lowers through the legacy far-call path). Keep the computed target in a pinned
      // word register immediately across the CALL: `FF /2` accepts any r/m16 on the 8086. BX is the
      // ordinary scratch; when it carries argument three, SI keeps the target out of the ABI prefix.
      // The staging instruction is a barrier so scheduling cannot insert an allocated value between
      // the pointer load and its consumption.
      if (!call.Callee.Type.IsPointer)
        return this.Decline("call: indirect target is not a near pointer");
      if (!this.TryOperand(call.Callee, out var through))
        return false;
      if (through is not (MOperand.Register or MOperand.Memory or MOperand.StackSlot
          or MOperand.DataCell or MOperand.ParamCell or MOperand.LabelRef))
        return this.Decline($"call: indirect target has unsupported operand {through.GetType().Name}");

      var targetRegister = registerLayout.RegisterArguments
        .Any(argument => argument.WordRegisters.Contains(Reg.BX)) ? Reg.SI : Reg.BX;
      var target = new MOperand.Register(MReg.Physical_(targetRegister, MRegSize.Word));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [target, through], MovEffect(target, through),
        condition: null, clobbers: [targetRegister]));
      callTarget = target;
    }

    if (!this.TryStageRegisterCallArguments(callArguments, calleeName, callee, registerLayout,
          out var registerOperands))
      return false;
    var callOperands = new List<MOperand> { callTarget };
    callOperands.AddRange(registerOperands);
    var callReadRegs = new List<int>();
    if (callTarget is MOperand.Register)
      callReadRegs.Add(0);
    callReadRegs.AddRange(Enumerable.Range(1, registerOperands.Count));
    this._current.Instructions.Add(new MInstr(closureCall ? MOpcode.CallFar : MOpcode.Call, callOperands,
      new MInstrEffect(WrittenRegs: [], ReadRegs: callReadRegs, ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: _callClobbers));

    if (abi.StackCleanup == X86StackCleanup.Caller && stackBytes > 0) {
      var sp = new MOperand.Register(MReg.Physical_(Reg.SP, MRegSize.Word));
      this._current.Instructions.Add(new MInstr(MOpcode.Add,
        [sp, new MOperand.Immediate(stackBytes)],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [0], ReadsFlags: false, WritesFlags: true,
          ReadsMemory: false, WritesMemory: false),
        condition: null, clobbers: [Reg.SP]));
    }

    if (callee?.PrivateResultWordOffsets is { } resultWords)
      return this.CapturePrivateAggregateResult(call, resultWords);
    if (callee?.PrivateReturnCondition is not null) {
      if (abi.StackCleanup == X86StackCleanup.Caller && stackBytes > 0)
        return this.Decline("call: caller stack cleanup clobbers the returned flags");
      return true;
    }
    if (call.Type.IsVoid)
      return true;
    if (callee is not null && this.ReturnedPredicate(callee) is { } returned)
      return ReturnedConditionPlan.BranchConsumer(call) is not null
        || this.MaterializeCondition(call, returned);

    // A DELEGATE result arrives in four registers - AX:DX and BX:CX - and has nowhere to live as an
    // SSA value, so it goes straight into a closure of this frame's own and the call's value is that
    // closure's address. Immediately, and before anything else may touch the four: they are the whole
    // caller-saved file, and the very next instruction is free to use any of them.
    if (callee is { ReturnsClosure: true }) {
      var closure = this._function.StackSlots.Count;
      for (var word = 0; word < 4; ++word)
        this._function.StackSlots.Add(2);
      MOperand.Register[] channel = [
        new(MReg.Physical_(Reg.AX, MRegSize.Word)), new(MReg.Physical_(Reg.DX, MRegSize.Word)),
        new(MReg.Physical_(Reg.BX, MRegSize.Word)), new(MReg.Physical_(Reg.CX, MRegSize.Word)),
      ];
      // Slots run DOWN from BP while the words are indexed up, so the block's base is its last slot -
      // the same inversion SelectAlloca points its own LEA through.
      var baseSlot = closure + 3;
      for (var word = 0; word < channel.Length; ++word) {
        var destination = new MOperand.StackSlot(baseSlot, MRegSize.Word, word * 2);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, channel[word]],
          new MInstrEffect(WrittenRegs: [], ReadRegs: [1], ReadsFlags: false, WritesFlags: false,
            ReadsMemory: false, WritesMemory: true)));
      }
      this._closureResults[call] = baseSlot;
      return true;
    }

    if (IsQuad(call.Type)) {
      // QUAD shares the x87 return channel with real values, but the SSA result is an integer: park
      // ST(0) with FISTP so later QUAD operations keep reading the exact signed qword bits.
      var qword = this._function.StackSlots.Count;
      this._function.StackSlots.Add(8);
      this._qslots[call] = qword;
      this.EmitX87(MOpcode.Fistp, new MOperand.StackSlot(qword, MRegSize.Qword), reads: false);
      return true;
    }

    if (call.Type.IsIeeeFloat) {
      // The BASIC function ABI returns every IEEE real on ST(0); park it immediately so the x87
      // stack is empty again at the instruction boundary.
      this.EmitX87(MOpcode.Fstp, this.FloatCell(call), reads: false);
      return true;
    }

    if (IsWide(call.Type)) {
      // a 32-bit result comes back in DX:AX, the convention the direct codegen documents
      var (lo, hi) = this.FreshPair(call);
      var axResult = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
      var dxResult = new MOperand.Register(MReg.Physical_(Reg.DX, MRegSize.Word));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lo, axResult], MovEffect(lo, axResult)));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [hi, dxResult], MovEffect(hi, dxResult)));
      return true;
    }

    // the result is in AX; copy it into the call's own virtual register so the allocator may place
    // the value anywhere (the copy is free when it lands in AX again)
    var dest = this.FreshVreg(call.Type);
    this._vregs[call] = dest;
    var destOp = new MOperand.Register(dest);
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX, RegSize(call.Type)));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, ax], MovEffect(destOp, ax)));
    return true;
  }

  private bool TryStageRegisterCallArguments(IReadOnlyList<IrValue> arguments, string calleeName,
      IrFunction? callee, X86RegisterArgumentLayout layout, out List<MOperand.Register> registerOperands) {
    registerOperands = new(layout.RegisterArguments.Sum(argument => argument.WordRegisters.Count));
    var filledRegisters = new List<Reg>();
    foreach (var placement in layout.RegisterArguments) {
      var argument = arguments[placement.ArgumentIndex];
      MOperand[] sources;
      var privateFar = callee?.HasPrivateFarParameter(placement.ArgumentIndex) == true;
      if (privateFar || argument.Type.IsFarPointer) {
        // A far pointer is a pair whose segment is the HIGH word (Watcom: "The segment value will
        // actually be passed in register DX or CX"). A private far parameter must be an explicit
        // pair; a far-typed value carries its segment in the named cell TryRuntimePointer reads.
        if (privateFar && argument is not IrFarPtr
            || !this.TryRuntimePointer(argument, calleeName, out var offset, out var segment))
          return this.Decline($"call: {calleeName} requires an explicit far argument");
        sources = [offset, segment];
      } else if (argument.Type.IsIeeeFloat) {
        // Use the same rounding boundary as the stack ABI before moving the raw little-endian words.
        if (!this.TryStageFloatCallArgument(argument, out var slot, out var bytes))
          return false;
        if (bytes != placement.WordRegisters.Count * 2)
          return this.Decline($"call: {calleeName} has an invalid real register placement");
        sources = [.. Enumerable.Range(0, bytes / 2)
          .Select(word => (MOperand)new MOperand.StackSlot(slot, MRegSize.Word, word * 2))];
      } else if (placement.WordRegisters.Count == 1) {
        if (!this.TryWordOperand(argument,
              $"{calleeName} register argument {placement.ArgumentIndex + 1}", out var source))
          return false;
        sources = [source];
      } else if (placement.WordRegisters.Count == 2) {
        if (!this.TryOperandPair(argument, out var low, out var high))
          return false;
        sources = [low, high];
      } else
        return this.Decline($"call: {calleeName} has an invalid register placement");

      for (var word = 0; word < placement.WordRegisters.Count; ++word) {
        var register = placement.WordRegisters[word];
        var destination = new MOperand.Register(MReg.Physical_(register, MRegSize.Word));
        registerOperands.Add(destination);
        filledRegisters.Add(register);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, sources[word]],
          MovEffect(destination, sources[word]), condition: null, clobbers: [.. filledRegisters]));
      }
    }
    return true;
  }

  private bool TryStageFloatCallArgument(IrValue argument, out int staged, out int bytes) {
    staged = -1;
    bytes = argument.Type.Bits / 8;
    if (bytes is not (4 or 8 or 10))
      return this.Decline($"call: unsupported floating argument {argument.Type}");
    if (!this.TryFloatOperand(argument, out var source))
      return false;
    // Intermediates live in 80-bit cells. The declared-width store is the ABI rounding boundary.
    staged = this._function.StackSlots.Count;
    this._function.StackSlots.Add(bytes);
    this.EmitX87(MOpcode.Fld, source, reads: true);
    this.EmitX87(MOpcode.Fstp, new MOperand.StackSlot(staged, RegSize(argument.Type)), reads: false);
    return true;
  }

  private bool PushStackCallArgument(IrValue argument, string calleeName, out int bytes, bool privateFar = false,
      bool farPair = false) {
    bytes = 0;
    if (privateFar || farPair) {
      if (privateFar && argument is not IrFarPtr
          || !this.TryRuntimePointer(argument, calleeName, out var offset, out var segment))
        return this.Decline($"call: {calleeName} requires an explicit far argument");
      this.PushWord(segment);
      this.PushWord(offset);
      bytes = 4;
      return true;
    }
    if (argument.Type.IsIeeeFloat) {
      if (!this.TryStageFloatCallArgument(argument, out var staged, out bytes))
        return false;
      for (var offset = bytes - 2; offset >= 0; offset -= 2)
        this.PushWord(new MOperand.StackSlot(staged, MRegSize.Word, offset));
      return true;
    }
    if (IsQuad(argument.Type)) {
      if (!this.TryQwordSlot(argument, out var qword))
        return false;
      for (var offset = 6; offset >= 0; offset -= 2)
        this.PushWord(new MOperand.StackSlot(qword, MRegSize.Word, offset));
      bytes = 8;
      return true;
    }
    if (argument.Type is { IsInteger: true, Bits: 8 }) {
      // PB allocates a full word stack slot even for BYTE/SBYTE. The callee consumes the low byte;
      // materializing a word here also matches the direct emitter's PUSH AX shape and keeps SP even.
      if (!this.TryWordOperand(argument, $"call: {calleeName} BYTE argument", out var byteWord))
        return false;
      this.PushWord(byteWord);
      bytes = 2;
      return true;
    }
    if (IsWide(argument.Type)) {
      // A 32-bit argument occupies two stack words, and the callee reads its LOW half at the
      // parameter's own offset - the stack grows down, so the high half is pushed first.
      if (!this.TryOperandPair(argument, out var argumentLo, out var argumentHi))
        return false;
      this.PushWord(argumentHi);
      this.PushWord(argumentLo);
      bytes = 4;
      return true;
    }
    if (RegSize(argument.Type) != MRegSize.Word)
      return this.Decline($"call: {calleeName} takes {argument.Type} (word arguments only)");
    if (!this.TryOperand(argument, out var pushed))
      return false;
    if (pushed is MOperand.LabelRef) {
      // PUSH imm16 starts at the 80186. A code address is relocatable and therefore cannot use the
      // 8086's absence of that instruction; materialize it with MOV reg,imm16 and push the register.
      var held = this.FreshVreg(argument.Type);
      var register = new MOperand.Register(held);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [register, pushed], MovEffect(register, pushed)));
      pushed = register;
    }
    this.PushWord(pushed);
    bytes = 2;
    return true;
  }

  /// <summary>
  /// A call to a runtime routine, in the DOS runtime's own register convention rather than the
  /// stack one (<see cref="RuntimeAbi"/>): each IR argument is moved into the register that routine
  /// reads it from, then <c>CALL rt_...</c>, and nothing is cleaned because nothing was pushed.
  ///
  /// Every argument MOV declares the register it writes as a clobber, because no allocated value
  /// names it - that is what stops the allocator from parking a live value (or the argument's own
  /// source) in a register the sequence is about to overwrite.
  /// </summary>
  /// <summary>
  /// The non-local-jump intrinsics the lowering emits - PB's two of them, ON ERROR and EXIT FAR. They
  /// are NOT runtime calls and cannot be: arming either one captures the CURRENT frame - the BP and SP
  /// that <c>rt_raise</c> or a bare <c>EXIT FAR</c> will restore before it jumps - and a CALL would
  /// capture its own. So they expand to the same few MOVs the direct emitter writes inline, which is
  /// why they live here rather than in the runtime ABI table.
  /// </summary>
  private static readonly HashSet<string> NonLocalJumpIntrinsics = new(StringComparer.Ordinal) {
    "rt_onerr_arm", "rt_onerr_disarm", "rt_onerr_resume_next",
    "rt_err_clear", "rt_resume_mark", "rt_resume_same", "rt_resume_next",
    "rt_resume_frame", "rt_resume_release",
    "rt_efar_arm", "rt_efar_go",
    "rt_event_unwind_arm", "rt_event_unwind_go",
  };

  /// <summary>A word store into a named runtime cell.</summary>
  private void StoreCell(string cell, MOperand source) =>
    this._current.Instructions.Add(new MInstr(MOpcode.Mov,
      [new MOperand.DataCell(cell, 0, MRegSize.Word), source],
      new MInstrEffect(WrittenRegs: [], ReadRegs: source is MOperand.Register ? [1] : [],
        ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: true)));

  /// <summary>Arms the handler triple: where to jump, and the frame to restore before jumping there.</summary>
  private void ArmHandler(MOperand target) {
    this.StoreCell("rt_onerr", target);
    this.StoreCell("rt_onerr_bp", new MOperand.Register(MReg.Physical_(Reg.BP)));
    this.StoreCell("rt_onerr_sp", new MOperand.Register(MReg.Physical_(Reg.SP)));
    this.StoreCell("rt_err", new MOperand.Immediate(0));
  }

  /// <summary>
  /// A word load of a named runtime cell into a PHYSICAL register - the half of <see cref="StoreCell"/>
  /// that puts a captured frame back. Declared as clobbering what it writes, which is both true and
  /// what pins the sequence: the scheduler treats an instruction with explicit clobbers as a barrier,
  /// so nothing addressed off BP can be moved after the MOV that replaces BP.
  /// </summary>
  private void LoadCell(Reg register, string cell) =>
    this._current.Instructions.Add(new MInstr(MOpcode.Mov,
      [new MOperand.Register(MReg.Physical_(register)), new MOperand.DataCell(cell, 0, MRegSize.Word)],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: true, WritesMemory: false),
      condition: null, clobbers: [register]));

  private bool SelectNonLocalJumpIntrinsic(IrCall call, IrFunction callee) {
    switch (callee.Name) {
      // EXIT FAR AT label: the unwind point, in the same three cells the direct emitter uses - where
      // to land, and the SP/BP of the frame that has to be back in place when it does
      case "rt_efar_arm":
        if (call.Args.FirstOrDefault() is not IrBlockAddress unwind)
          return this.Decline("EXIT FAR: the unwind target is not a block address");
        this.StoreCell("rt_efar_tgt", new MOperand.BlockOffset(unwind.Block.Label));
        this.StoreCell("rt_efar_sp", new MOperand.Register(MReg.Physical_(Reg.SP)));
        this.StoreCell("rt_efar_bp", new MOperand.Register(MReg.Physical_(Reg.BP)));
        return true;

      // a bare EXIT FAR: put the recorded frame back and jump into it. Every frame between here and
      // there is simply abandoned - that is what the statement means, and the restored SP is what
      // discards them all at once
      case "rt_efar_go":
        this.LoadCell(Reg.SP, "rt_efar_sp");
        this.LoadCell(Reg.BP, "rt_efar_bp");
        this.PublishFrameAfterJump(call);
        this._current.Instructions.Add(new MInstr(MOpcode.JmpIndirect,
          [new MOperand.DataCell("rt_efar_tgt", 0, MRegSize.Word)],
          new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
            ReadsMemory: true, WritesMemory: false)));
        return true;

      // Event unwinding must not disturb an independently armed EXIT FAR.
      // Capture the original dispatcher activation, not any recursive poll-only activation.
      case "rt_event_unwind_arm":
        this.StoreCell("rt_event_unwind_sp", new MOperand.Register(MReg.Physical_(Reg.SP)));
        this.StoreCell("rt_event_unwind_bp", new MOperand.Register(MReg.Physical_(Reg.BP)));
        return true;

      case "rt_event_unwind_go":
        if (call.Args.FirstOrDefault() is not IrBlockAddress eventTarget)
          return this.Decline("event RETURN: the unwind target is not a block address");
        this.StoreCell("rt_event_unwind_tgt", new MOperand.BlockOffset(eventTarget.Block.Label));
        this.LoadCell(Reg.SP, "rt_event_unwind_sp");
        this.LoadCell(Reg.BP, "rt_event_unwind_bp");
        this.PublishFrameAfterJump(call);
        this._current.Instructions.Add(new MInstr(MOpcode.JmpIndirect,
          [new MOperand.DataCell("rt_event_unwind_tgt", 0, MRegSize.Word)],
          new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
            ReadsMemory: true, WritesMemory: false)));
        return true;

      case "rt_onerr_arm":
        if (call.Args.FirstOrDefault() is not IrBlockAddress handler)
          return this.Decline("ON ERROR: the handler is not a block address");
        this.ArmHandler(new MOperand.BlockOffset(handler.Block.Label));
        return true;

      // ON ERROR RESUME NEXT arms the runtime's own stub, which hops to the latched successor
      case "rt_onerr_resume_next":
        this.ArmHandler(new MOperand.DataOffset("rt_resumenext_handler", 0));
        return true;

      // ON ERROR GOTO 0 disarms and clears ERR, as genuine PBC 3.50 does
      case "rt_onerr_disarm":
        this.StoreCell("rt_onerr", new MOperand.Immediate(0));
        this.StoreCell("rt_err", new MOperand.Immediate(0));
        return true;

      case "rt_err_clear":
        this.StoreCell("rt_err", new MOperand.Immediate(0));
        return true;

      // every statement publishes where it begins and where the next one does, so a fault can latch
      // whichever the resume will jump through
      case "rt_resume_mark": {
        if (call.Args.ToList() is not [IrBlockAddress start, IrBlockAddress next])
          return this.Decline("RESUME: a statement boundary is not a pair of block addresses");
        this.StoreCell("rt_resume", new MOperand.BlockOffset(start.Block.Label));
        this.StoreCell("rt_resumenext", new MOperand.BlockOffset(next.Block.Label));
        return true;
      }

      // RESUME / RESUME NEXT jump through the cell the fault latched - an indirect jump whose target
      // is not known here, so the runtime performs it and never comes back
      case "rt_resume_same":
      case "rt_resume_next":
        this.StoreCell("rt_err", new MOperand.Immediate(0));
        if (ResumesInFrames(call)) {
          // the statement is current again before its frame is: nothing in between touches the stack
          foreach (var (latched, live) in Runtime.DosRuntime.LatchedStatement) {
            this.LoadCell(Reg.AX, latched);
            this.StoreCell(live, new MOperand.Register(MReg.Physical_(Reg.AX)));
          }
          this.LoadCell(Reg.SP, "rt_eresume_sp");
          this.LoadCell(Reg.BP, "rt_eresume_bp");
        }
        this._current.Instructions.Add(new MInstr(MOpcode.JmpIndirect,
          [new MOperand.DataCell(callee.Name == "rt_resume_same" ? "rt_eresume" : "rt_eresumenext", 0, MRegSize.Word)],
          new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
            ReadsMemory: true, WritesMemory: false)));
        return true;

      // the frame a procedure's statements run in, for the handler of a caller to come back to (#965)
      case "rt_resume_frame":
        this.PublishFrame();
        return true;

      case "rt_resume_release":
        this.LoadCell(Reg.SP, "rt_resume_sp");
        return true;

      default:
        return this.Decline($"call: {callee.Name} (unhandled non-local-jump intrinsic)");
    }
  }

  /// <summary>Whether the module publishes the frames its statements run in, so a jump into one has to as well.</summary>
  private static bool ResumesInFrames(IrCall call)
    => call.Parent?.Parent?.Module?.FindFunction("rt_resume_frame") is not null;

  private void PublishFrame() {
    this.StoreCell("rt_resume_bp", new MOperand.Register(MReg.Physical_(Reg.BP)));
    this.StoreCell("rt_resume_sp", new MOperand.Register(MReg.Physical_(Reg.SP)));
  }

  private void PublishFrameAfterJump(IrCall call) {
    if (ResumesInFrames(call))
      this.PublishFrame();
  }

  /// <summary>
  /// For each argument, every physical register the staging has filled BY THAT POINT - its own
  /// destination and all the earlier ones.
  ///
  /// <para>
  /// A register filled by one move has to survive until the CALL and has no live interval of its own
  /// to say so; the clobber list is the only thing the allocator reads. A PREFIX rather than the
  /// whole set, because the registers later arguments will use are not filled yet and may still hold
  /// a value now - and a value that lives on until they are filled is covered by their own prefix,
  /// since the allocator unions clobbers over an interval. Claiming all of them everywhere is sound
  /// too, and costs two corpus functions to register pressure.
  /// </para>
  private static IReadOnlyList<Reg>[] StagingDestinations(RuntimeAbi.Routine routine) {
    var prefixes = new IReadOnlyList<Reg>[routine.Args.Length];
    var filled = new List<Reg>();
    for (var i = 0; i < routine.Args.Length; ++i) {
      var slot = routine.Args[i];
      switch (slot.Kind) {
        case RuntimeAbi.ArgKind.VolatileFlag or RuntimeAbi.ArgKind.St0:
          break;                                   // no general register is written for these
        case RuntimeAbi.ArgKind.Pair or RuntimeAbi.ArgKind.Pointer or RuntimeAbi.ArgKind.ZeroPair:
          filled.Add(slot.Register);
          filled.Add(slot.High);
          break;
        default:
          filled.Add(slot.Register);
          break;
      }
      prefixes[i] = filled.Distinct().ToList();
    }
    return prefixes;
  }

  // Keep the IR intrinsic byte-counted for portable targets. Only the native call staging changes.
  private RuntimeAbi.Routine SpecializeMemoryRoutine(RuntimeAbi.Routine routine, List<IrValue> args) {
    if (this._target is not { Optimize: true, OptimizeSpeed: true, Cost: { } cost,
          TargetFamily: MachineTargetFamily.X86_16 }
        || routine.Label is not ("rt_memcpy" or "rt_memset") || args.Count != 4
        || args[3] is not IrConstantInt { Type: { IsInteger: true, Bits: 1 }, Value: 0 }
        || args[2] is not IrConstantInt { Value: > 0 and <= ushort.MaxValue } size
        || !IsDirectMemoryObject(args[0]))
      return routine;

    var fill = routine.Label == "rt_memset";
    if (fill ? args[1].Type is not { IsInteger: true, Bits: 8 } : !IsDirectMemoryObject(args[1]))
      return routine;

    var width = cost.MemoryBlockUnitBytes((int)size.Value, fill);
    // The independently configured cost model must agree with the actual instruction-set floor.
    if (width != (this._target.Cpu386OrLater ? 4 : 2))
      return routine;

    args[2] = new IrConstantInt(IrType.I32, size.Value / width);
    return routine with { Label = fill ? "rt_memset_units" : "rt_memcpy_units" };
  }

  private static bool IsDirectMemoryObject(IrValue value)
    => value is IrAlloca or IrGlobalVariable && !value.Type.IsFarPointer;

  private bool CanStreamZeroMemset(IReadOnlyList<IrValue> args)
    => this._target is { Optimize: true, OptimizeSpeed: true, OptimizeSize: false, HasSse: true,
         TargetFamily: MachineTargetFamily.X86_16 }
      && this._cost?.NonTemporalStoreThresholdBytes is { } threshold
      && args is [var pointer, IrConstantInt { Type: { IsInteger: true, Bits: 8 }, Value: 0 },
        IrConstantInt { Value: var bytes }, IrConstantInt { Type: { IsInteger: true, Bits: 1 }, Value: 0 }]
      && bytes >= threshold && bytes <= ushort.MaxValue
      && new IrPointerIdentityAnalysis().ContainsOwnedIntegerRange(pointer, 0, bytes);

  private bool SelectRuntimeCall(IrCall call, IrFunction callee, RuntimeAbi.Routine routine) {
    // an x87 answer arrives on the stack rather than in a named register, so it needs no Result
    if (!call.Type.IsVoid && routine.Result is null
        && routine.Answer is RuntimeAbi.ResultKind.Word or RuntimeAbi.ResultKind.WidenedWord)
      return this.Decline($"call: {callee.Name} returns a value the runtime ABI table does not place");
    if (!call.Type.IsVoid && !this.ResultShapeAgrees(call, callee, routine))
      return false;
    var args = call.Args.ToList();
    if (args.Count != routine.Args.Length)
      return this.Decline($"call: {callee.Name} arity disagrees with the runtime ABI table");

    // O0214: the source layout excludes dynamic string handles, and the exact extent fits CX.
    // Keep the portable call and scalarization unchanged; only the DOS staging counts words.
    if (this._target.Optimize && callee.Name == "rt_mem_compare" && call.IsWholeUdtWordCompareCandidate
        && args[2] is IrConstantInt { Value: > 0 and <= ushort.MaxValue } size && (size.Value & 1) == 0) {
      routine = RuntimeAbi.WordMemoryCompare;
      args[2] = new IrConstantInt(IrType.I32, size.Value / 2);
    }

    if (routine.Label == "rt_memset" && this.CanStreamZeroMemset(args))
      routine = routine with { Label = "rt_memset_stream" };
    else
      routine = this.SpecializeMemoryRoutine(routine, args);

    // PRINT #n: route the console routines at the file first. The select destroys the caller-saved
    // file, so it goes BEFORE the remaining arguments are moved into place
    var first = 0;
    if (routine.FileSelect) {
      if (!this.SelectFileRouting(args[0], routine.Args[0]))
        return false;
      first = 1;
    }

    // EVERY staging move claims the call's WHOLE destination set, not just the register it writes.
    //
    // The narrow claim was a silent miscompile. A staging move says "I destroy DI" so that a value
    // live across it avoids DI - but it says nothing about the registers earlier moves already
    // filled, and those have no live interval of their own. So a virtual register created midway
    // through the sequence (the spiller inserts reloads exactly there) could legally be given AX,
    // overwriting a file number staged two instructions earlier. rt_frec_put then read 0xFFF4 - a
    // frame address - as its file number and raised ERR 57 from a routine that was correct at every
    // instruction.
    var stagedRegisters = StagingDestinations(routine);

    for (var i = first; i < args.Count; ++i) {
      var arg = args[i];
      var slot = routine.Args[i];
      switch (slot.Kind) {
        case RuntimeAbi.ArgKind.St0: {
          // the print routines take a float on ST(0) and pop it themselves
          if (!arg.Type.IsIeeeFloat)
            return this.Decline($"call: {callee.Name} wants a float on the x87 stack, got {arg.Type}");
          if (!this.TryFloatOperand(arg, out var loaded))
            return false;
          this.EmitX87(MOpcode.Fld, loaded, reads: true);
          break;
        }
        case RuntimeAbi.ArgKind.Offset: {
          // the address of the data object, not its contents - a string literal the codegen pools
          var global = arg as IrGlobalVariable;
          var displacement = 0;
          if (arg is IrGep { BasePtr: IrGlobalVariable { Bytes: not null } blob, ElementType: null,
              ByteOffset: IrConstantInt { Value: >= 0 and <= ushort.MaxValue } index }) {
            global = blob;
            displacement = (int)index.Value;
          }
          MOperand address;
          if (global is not null)
            address = new MOperand.DataOffset(global.Name, displacement);
          else if (callee.Name is "rt_print_str" or "rt_fprint_str"
              && arg is IrGep { BasePtr: IrGlobalVariable staging }
              && IsAddressableGlobal(staging) && !arg.Type.IsFarPointer) {
            // O0303's field converter fills a DS buffer backwards. SI must name the
            // computed offset, not its contents, and an SS or far pointer is not interchangeable.
            if (!this.TryRuntimePointer(arg, callee.Name, out address, out _))
              return false;
          } else
            return this.Decline($"call: {callee.Name} wants the address of a global, not {arg.GetType().Name}");
          var dest = new MOperand.Register(MReg.Physical_(slot.Register, MRegSize.Word));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, address], MovEffect(dest, address),
            condition: null, clobbers: stagedRegisters[i]));
          break;
        }
        case RuntimeAbi.ArgKind.NearPointer: {
          if (IsPackedSelectRoutine(callee.Name) && this.FixedPackedSelectAddress(arg) is { } fixedAddress) {
            var dest = new MOperand.Register(MReg.Physical_(slot.Register, MRegSize.Word));
            if (fixedAddress is MOperand.StackSlot)
              this._current.Instructions.Add(new MInstr(MOpcode.Lea, [dest, fixedAddress],
                new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
                  ReadsMemory: false, WritesMemory: false), condition: null, clobbers: stagedRegisters[i]));
            else
              this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, fixedAddress],
                MovEffect(dest, fixedAddress), condition: null, clobbers: stagedRegisters[i]));
            break;
          }
          if (arg.Type.IsFarPointer || PointerSegmentOf(arg) is not (Reg.DS or Reg.SS)
              || !this.TryRuntimePointer(arg, callee.Name, out var nearSource, out _))
            return this.Decline($"call: {callee.Name} wants a near address, got {arg.GetType().Name}");
          var nearDest = new MOperand.Register(MReg.Physical_(slot.Register, MRegSize.Word));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [nearDest, nearSource], MovEffect(nearDest, nearSource),
            condition: null, clobbers: stagedRegisters[i]));
          break;
        }
        case RuntimeAbi.ArgKind.Pointer: {
          if (!this.TryRuntimePointer(arg, callee.Name, out var source, out var segmentSource))
            return false;
          var dest = new MOperand.Register(MReg.Physical_(slot.Register, MRegSize.Word));
          var segmentDest = new MOperand.Register(MReg.Physical_(slot.High, MRegSize.Word));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, source], MovEffect(dest, source),
            condition: null, clobbers: stagedRegisters[i]));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [segmentDest, segmentSource],
            MovEffect(segmentDest, segmentSource), condition: null, clobbers: stagedRegisters[i]));
          break;
        }
        case RuntimeAbi.ArgKind.VolatileFlag:
          if (arg is not IrConstantInt { Type: { IsInteger: true, Bits: 1 }, Value: 0 or 1 })
            return this.Decline($"call: {callee.Name} has a non-constant LLVM volatility flag");
          break;
        case RuntimeAbi.ArgKind.Word: {
          if (!this.TryWordOperand(arg, $"{callee.Name} takes a 32-bit value in a word register", out var source))
            return false;
          var dest = new MOperand.Register(MReg.Physical_(slot.Register, MRegSize.Word));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, source], MovEffect(dest, source),
            condition: null, clobbers: stagedRegisters[i]));
          break;
        }
        case RuntimeAbi.ArgKind.LowWord: {
          // the row claims the high half does not matter; see ArgKind.LowWord for what backs the claim
          if (!IsWide(arg.Type))
            return this.Decline($"call: {callee.Name} wants the low half of a 32-bit value, got {arg.Type}");
          if (!this.TryOperandPair(arg, out var low, out _))
            return false;
          var lowDest = new MOperand.Register(MReg.Physical_(slot.Register, MRegSize.Word));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lowDest, low], MovEffect(lowDest, low),
            condition: null, clobbers: stagedRegisters[i]));
          break;
        }
        case RuntimeAbi.ArgKind.ZeroExtendedQwordSt0: {
          // four words into one qword cell - the value's own two, then two zeroes - and FILD it. The
          // zeroes are what make the 64-bit printer render the DWORD unsigned.
          if (!IsWide(arg.Type))
            return this.Decline($"call: {callee.Name} wants a 32-bit value to widen, got {arg.Type}");
          if (!this.TryOperandPair(arg, out var low, out var high))
            return false;
          var staged = this._function.StackSlots.Count;
          this._function.StackSlots.Add(8);
          var cell = new MOperand.StackSlot(staged, MRegSize.Word);
          this.StoreWord(cell, low);
          this.StoreWord(Shifted(cell, 2), high);
          this.StoreWord(Shifted(cell, 4), new MOperand.Immediate(0));
          this.StoreWord(Shifted(cell, 6), new MOperand.Immediate(0));
          this.EmitX87(MOpcode.Fild, new MOperand.StackSlot(staged, MRegSize.Qword), reads: true);
          break;
        }
        case RuntimeAbi.ArgKind.SignedQwordSt0: {
          // A QUAD read out of storage is already in a qword cell of its own (SelectQwordLoad), so
          // there is nothing to stage: FILD it, which is exactly what the direct emitter does with
          // the variable's own cell before calling the 15-digit DOUBLE formatter.
          // TryQwordSlot also stages a literal's four words verbatim and gives a parameter or a phi
          // its cell, so any 64-bit value reaches FILD - the eight bytes whole, whatever their sign.
          if (!IsQuad(arg.Type))
            return this.Decline($"call: {callee.Name} wants a 64-bit value, got {arg.Type}");
          if (!this.TryQwordSlot(arg, out var loaded))
            return false;
          this.EmitX87(MOpcode.Fild, new MOperand.StackSlot(loaded, MRegSize.Qword), reads: true);
          break;
        }
        case RuntimeAbi.ArgKind.SignedByteWord: {
          if (!this.TrySignedByteWord(arg, $"{callee.Name} takes a signed byte", out var signedByte))
            return false;
          var byteDest = new MOperand.Register(MReg.Physical_(slot.Register, MRegSize.Word));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [byteDest, signedByte], MovEffect(byteDest, signedByte),
            condition: null, clobbers: stagedRegisters[i]));
          break;
        }
        case RuntimeAbi.ArgKind.ZeroPair: {
          // the word into the low register, the high one cleared - "XOR DX,DX" in the direct emitter
          if (IsWide(arg.Type))
            return this.Decline($"call: {callee.Name} zero-extends a word, got {arg.Type}");
          if (!this.TryOperand(arg, out var word))
            return false;
          var low = new MOperand.Register(MReg.Physical_(slot.Register, MRegSize.Word));
          var high = new MOperand.Register(MReg.Physical_(slot.High, MRegSize.Word));
          var zero = new MOperand.Immediate(0);
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [low, word], MovEffect(low, word),
            condition: null, clobbers: stagedRegisters[i]));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, zero], MovEffect(high, zero),
            condition: null, clobbers: stagedRegisters[i]));
          break;
        }
        case RuntimeAbi.ArgKind.Pair: {
          if (!IsWide(arg.Type))
            return this.Decline($"call: {callee.Name} wants a 32-bit argument, got {arg.Type}");
          if (!this.TryOperandPair(arg, out var lo, out var hi))
            return false;
          var destLo = new MOperand.Register(MReg.Physical_(slot.Register, MRegSize.Word));
          var destHi = new MOperand.Register(MReg.Physical_(slot.High, MRegSize.Word));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destLo, lo], MovEffect(destLo, lo),
            condition: null, clobbers: stagedRegisters[i]));
          this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destHi, hi], MovEffect(destHi, hi),
            condition: null, clobbers: stagedRegisters[i]));
          break;
        }
        default:
          return this.Decline($"call: {callee.Name} argument kind {slot.Kind}");
      }
    }

    // the constants a convention fixes rather than taking as an argument: HEX$'s "four bits per
    // digit, minimum one", INSTR's "start at position 1"
    foreach (var (dest, value) in routine.Constants ?? []) {
      var to = new MOperand.Register(MReg.Physical_(dest, MRegSize.Word));
      var immediate = new MOperand.Immediate(value);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [to, immediate], MovEffect(to, immediate),
        condition: null, clobbers: [dest]));
    }

    // whatever else the convention fixes: the string kernel wants the literal's segment in DX
    foreach (var (dest, source) in routine.Presets ?? []) {
      var to = new MOperand.Register(MReg.Physical_(dest, MRegSize.Word));
      var from = new MOperand.Register(MReg.Physical_(source, MRegSize.Word));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [to, from], MovEffect(to, from),
        condition: null, clobbers: [dest]));
    }

    this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef(routine.Label)],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: routine.Clobbers));

    if (routine.FileSelect)
      this.RestoreConsoleOutput();

    if (call.Type.IsVoid)
      return true;

    return this.PlaceRuntimeResult(call, routine);
  }

  /// <summary>
  /// Materializes a pointer for a runtime slot that takes one as a register PAIR: the offset, and
  /// whatever the segment has to be moved FROM.
  ///
  /// <para>
  /// For an ordinary pointer the segment is a fixed register the type implies - <c>DS</c> for a
  /// global, <c>SS</c> for a frame cell - and nothing is loaded. A pointer into the FAR ARRAY HEAP
  /// names its own segment instead, and there is correspondingly nothing to derive: both halves are
  /// staged like any other operand, which is <c>MOV SI, [rt_arrseg]</c> where the near case emits
  /// <c>MOV SI, DS</c>. The direct emitter arrives at the same instruction from the other end - it
  /// loads <c>ES</c> from that cell in front of the <c>LEA</c> and hands the runtime <c>SI = ES</c> -
  /// so this is its behaviour, not a second convention.
  /// </para>
  /// <para>
  /// Declining it cost far more than the one statement. <c>GET fh, , Store(i)</c> into a SHARED
  /// dynamic array is how <c>DRAW_TIF.SUB</c> reads a strip table, and a shared dynamic array whose
  /// users are SPLIT across the two paths has its descriptor handed back to the direct emitter whole -
  /// so the one procedure that could not take the address denied the routed side every array the TIFF
  /// code touches, eight further procedures and the module body with it.
  /// </para>
  /// </summary>
  private bool TryRuntimePointer(IrValue value, string callee, out MOperand offset, out MOperand segment) {
    offset = null!;
    segment = null!;
    if (value is IrFarPtr far)
      return this.TryOperand(far.Offset, out offset) && this.TryOperand(far.Segment, out segment);
    if (value.Type.IsFarPointer) {
      // Any other far-typed value is an OFFSET into the one far address space this program has, and
      // the segment is the cell SegmentCellOf names - the same one FarMemory loads ES from in front
      // of an ordinary element access. A GEP off a far base arrives here rather than as a composed
      // pair, and it is the common shape: an element of a dynamic array, not the array.
      if (SegmentCellOf(value.Type) is not { } cell)
        return this.Decline($"call: {callee} takes a far address in no named segment");
      segment = new MOperand.DataCell(cell, 0, MRegSize.Word);
      // The offset has to be a VALUE the staging can move, on the same terms as the near case below:
      // an address expression staged with a MOV would be read THROUGH rather than taken, which is a
      // wrong answer rather than a missing one.
      if (!this.TryOperand(value, out offset))
        return false;
      return offset is MOperand.Register or MOperand.Immediate
        || this.Decline($"call: {callee} far pointer is not an address register");
    }
    // A delegate a FUNCTION returned lives in this frame's own closure slots (see SelectCall), so it
    // is SS and the address of that block - which is what copying it into a variable reads.
    if (this._closureResults.TryGetValue(value, out var closure)) {
      segment = new MOperand.Register(MReg.Physical_(Reg.SS, MRegSize.Word));
      var address = new MOperand.Register(this.FreshVreg(IrType.Ptr));
      this._current.Instructions.Add(new MInstr(MOpcode.Lea, [address, new MOperand.StackSlot(closure, MRegSize.Word)],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
          ReadsMemory: false, WritesMemory: false)));
      offset = address;
      return true;
    }
    if (PointerSegmentOf(value) is not { } sourceSegment)
      return this.Decline($"call: {callee} cannot derive the segment of pointer {value}");
    segment = new MOperand.Register(MReg.Physical_(sourceSegment, MRegSize.Word));
    if (value is IrGlobalVariable global) {
      offset = new MOperand.DataOffset(global.Name, 0);
      return true;
    }
    if (!this.TryOperand(value, out offset) || offset is not MOperand.Register)
      return this.Decline($"call: {callee} pointer is not an address register");
    return true;
  }

  private static bool IsPackedSelectRoutine(string name)
    => name.StartsWith("rt_packed16_select_", StringComparison.Ordinal);

  // The vectorizer proves these byte offsets and their roots before creating the call.
  // A frame array grows upward from its last slot, just as in SelectAlloca.
  private MOperand? FixedPackedSelectAddress(IrValue value) {
    var displacement = 0;
    if (value is IrGep { ElementType: null, ByteOffset: IrConstantInt { Value: >= 0 and <= ushort.MaxValue } offset } gep) {
      displacement = (int)offset.Value;
      value = gep.BasePtr;
    }
    return value switch {
      IrGlobalVariable global when IsAddressableGlobal(global) => new MOperand.DataOffset(global.Name, displacement),
      IrAlloca alloca when this._slots.TryGetValue(alloca, out var slot)
        => new MOperand.StackSlot(slot + Math.Max(1, alloca.Count) - 1, MRegSize.Word, displacement),
      _ => null,
    };
  }

  private static Reg? PointerSegmentOf(IrValue value) => value switch {
    IrGlobalVariable => Reg.DS,
    IrAlloca => Reg.SS,
    IrGep gep => PointerSegmentOf(gep.BasePtr),
    IrCast cast when cast.Type.IsPointer => PointerSegmentOf(cast.Value),
    // A NEAR pointer PARAMETER: the address of whatever the caller passed BYREF. Which object it
    // points at is not knowable here and does not have to be - PB's near model puts the globals and
    // the stack in one segment, so DS and SS name the same bytes. The direct emitter settles it the
    // same way and more bluntly: it says DS for every place that is not FAR, a frame cell of its own
    // included. Declining instead cost DrawCur_ReadCursorData, which reads a directory entry into a
    // record its caller owns.
    IrArgument when value.Type is { IsPointer: true, IsFarPointer: false } => Reg.DS,
    _ => null,
  };

  /// <summary>Whether the call's IR result type is one this table entry knows how to hand back.</summary>
  private bool ResultShapeAgrees(IrCall call, IrFunction callee, RuntimeAbi.Routine routine) => routine.Answer switch {
    RuntimeAbi.ResultKind.WidenedWord when !IsWide(call.Type)
      => this.Decline($"call: {callee.Name} widens a word result, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.St0 when !call.Type.IsIeeeFloat
      => this.Decline($"call: {callee.Name} answers on the x87 stack, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.Pair when !call.Type.IsInteger || !IsWide(call.Type)
      => this.Decline($"call: {callee.Name} answers in DX:AX, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.ScratchI16 when !call.Type.IsInteger || IsWide(call.Type)
        || RegSize(call.Type) != MRegSize.Word
      => this.Decline($"call: {callee.Name} answers with a scratch word, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.ScratchU8ToWord when !call.Type.IsInteger || IsWide(call.Type)
        || RegSize(call.Type) != MRegSize.Word
      => this.Decline($"call: {callee.Name} zero-extends a scratch byte, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.ScratchI32 when !call.Type.IsInteger || !IsWide(call.Type)
      => this.Decline($"call: {callee.Name} answers with a scratch dword, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.ScratchF32 when !call.Type.IsIeeeFloat || call.Type.Bits != 32
      => this.Decline($"call: {callee.Name} answers with scratch binary32, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.ScratchF64 when !call.Type.IsIeeeFloat || call.Type.Bits is not (64 or 80)
      => this.Decline($"call: {callee.Name} answers with scratch binary64, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.ScratchF80 when !call.Type.IsIeeeFloat || call.Type.Bits != 80
      => this.Decline($"call: {callee.Name} answers with a scratch x87 value, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.LowByte when !call.Type.IsInteger || RegSize(call.Type) != MRegSize.Byte
      => this.Decline($"call: {callee.Name} answers with a byte, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.St0ToQword when !call.Type.IsInteger || call.Type.Bits != 64
      => this.Decline($"call: {callee.Name} answers on the x87 into a qword cell, but the call is typed {call.Type}"),
    RuntimeAbi.ResultKind.Word when IsWide(call.Type) || RegSize(call.Type) != MRegSize.Word
      => this.Decline($"call: {callee.Name} returns {call.Type} (word results only)"),
    _ => true,
  };

  /// <summary>
  /// Moves the routine's answer out of the fixed register it arrives in and into the call's own
  /// virtual register (or frame cell), so the allocator may place the value wherever it likes.
  /// </summary>
  private bool PlaceRuntimeResult(IrCall call, RuntimeAbi.Routine routine) {
    // the x87 answer is already on the stack; popping it into the call's cell is the whole transfer
    if (routine.Answer == RuntimeAbi.ResultKind.St0) {
      this.EmitX87(MOpcode.Fstp, this.FloatCell(call), reads: false);
      return true;
    }

    if (routine.Answer == RuntimeAbi.ResultKind.Pair) {
      if (routine.Result != Reg.AX)
        return this.Decline($"call: {routine.Label} returns a pair outside the supported DX:AX convention");
      var (low, high) = this.FreshPair(call);
      var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
      var dx = new MOperand.Register(MReg.Physical_(Reg.DX, MRegSize.Word));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [low, ax], MovEffect(low, ax)));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, dx], MovEffect(high, dx)));
      return true;
    }

    if (routine.Answer == RuntimeAbi.ResultKind.ScratchI16) {
      var dest = this.FreshVreg(call.Type);
      this._vregs[call] = dest;
      var destOp = new MOperand.Register(dest);
      var source = new MOperand.DataCell("rt_scratch", 0, MRegSize.Word);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, source], MovEffect(destOp, source)));
      return true;
    }

    if (routine.Answer == RuntimeAbi.ResultKind.ScratchU8ToWord) {
      var dest = this.FreshVreg(call.Type);
      this._vregs[call] = dest;
      var word = new MOperand.Register(dest);
      var lowByte = new MOperand.Register(dest with { Size = MRegSize.Byte });
      var zero = new MOperand.Immediate(0);
      var source = new MOperand.DataCell("rt_scratch", 0, MRegSize.Byte);
      if (this.TryEmitByteExtension(word, source, signed: false))
        return true;
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [word, zero], MovEffect(word, zero)));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lowByte, source], MovEffect(lowByte, source)));
      return true;
    }

    if (routine.Answer == RuntimeAbi.ResultKind.ScratchI32) {
      var (low, high) = this.FreshPair(call);
      var lowSource = new MOperand.DataCell("rt_scratch", 0, MRegSize.Word);
      var highSource = new MOperand.DataCell("rt_scratch", 2, MRegSize.Word);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [low, lowSource], MovEffect(low, lowSource)));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [high, highSource], MovEffect(high, highSource)));
      return true;
    }

    // The x87 is holding an INTEGER here, not a float, so the answer is popped with FISTP into a
    // qword frame cell rather than with FSTP into a float one - the same cell SelectQwordLoad mints
    // and TryQwordSlot looks values up in, which is what makes the result an ordinary 64-bit value
    // every later store and conversion already knows how to read.
    if (routine.Answer == RuntimeAbi.ResultKind.St0ToQword) {
      var qslot = this._function.StackSlots.Count;
      this._function.StackSlots.Add(8);
      this._qslots[call] = qslot;
      this.EmitX87(MOpcode.Fistp, new MOperand.StackSlot(qslot, MRegSize.Qword), reads: false);
      return true;
    }

    if (routine.Answer is RuntimeAbi.ResultKind.ScratchF32 or RuntimeAbi.ResultKind.ScratchF64 or RuntimeAbi.ResultKind.ScratchF80) {
      var size = routine.Answer switch {
        RuntimeAbi.ResultKind.ScratchF32 => MRegSize.Dword,
        RuntimeAbi.ResultKind.ScratchF64 => MRegSize.Qword,
        _ => MRegSize.Tbyte,
      };
      this.EmitX87(MOpcode.Fld, new MOperand.DataCell("rt_scratch", 0, size), reads: true);
      this.EmitX87(MOpcode.Fstp, this.FloatCell(call), reads: false);
      return true;
    }

    // A BYTE result keeps the low half of the answer register. The routine computed a whole word -
    // there is no narrower thing for it to have computed - and the discard is the same one the direct
    // emitter makes when it stores AL into a BYTE cell.
    if (routine.Answer == RuntimeAbi.ResultKind.LowByte) {
      if (routine.Result!.Value != Reg.AX)
        return this.Decline($"call: {routine.Label} answers with a byte outside AL");
      var byteDest = this.FreshVreg(call.Type);
      this._vregs[call] = byteDest;
      var byteOp = new MOperand.Register(byteDest);
      var al = new MOperand.Register(MReg.Physical_(Reg.AL, MRegSize.Byte));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [byteOp, al], MovEffect(byteOp, al)));
      return true;
    }

    var resultReg = new MOperand.Register(MReg.Physical_(routine.Result!.Value, MRegSize.Word));
    if (routine.Answer == RuntimeAbi.ResultKind.Word) {
      var dest = this.FreshVreg(call.Type);
      this._vregs[call] = dest;
      var destOp = new MOperand.Register(dest);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destOp, resultReg], MovEffect(destOp, resultReg)));
      return true;
    }

    // WidenedWord: CWD sign-extends AX into DX:AX, which is exactly what the direct emitter writes
    // after rt_len and rt_asc. It reads AX and writes DX, so both are declared clobbered - otherwise
    // the allocator could park some other live value in DX across it and lose it.
    if (routine.Result!.Value != Reg.AX)
      return this.Decline($"call: {routine.Label} widens from {routine.Result.Value}, but CWD only extends AX");
    this._current.Instructions.Add(new MInstr(MOpcode.Cwd, [],
      new MInstrEffect([], [], ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: false),
      condition: null, clobbers: [Reg.AX, Reg.DX]));

    var (lo, hi) = this.FreshPair(call);
    var dxOperand = new MOperand.Register(MReg.Physical_(Reg.DX, MRegSize.Word));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lo, resultReg], MovEffect(lo, resultReg)));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [hi, dxOperand], MovEffect(hi, dxOperand)));
    return true;
  }

  /// <summary>
  /// The transcendental intrinsics are INSTRUCTIONS, not runtime routines: the x87 has FSQRT, FSIN,
  /// FCOS, FPTAN, FPATAN and FYL2X, and the direct emitter writes each inline. The IR spells them as
  /// calls because that is how the C and LLVM back ends want them, so the names are recognised here and
  /// turned back into the sequences they always were.
  ///
  /// Each sequence is transcribed from CodeGenerator.Intrinsics.cs rather than derived. The three
  /// logarithms differ only in the constant loaded before FYL2X, and the three exponentials only in the
  /// constant multiplied in before <c>rt_pow2</c> - which is the one entry here that IS a call, because
  /// 2^x is a routine and not an instruction.
  /// </summary>
  /// <summary>
  /// How a transcendental is computed, which depends on the declared target.
  ///
  /// <para>
  /// FSIN, FCOS and the 387 reading of FPTAN are 80387 instructions. An image whose declared target is
  /// an 8086 must not contain them, and genuine PBC 3.5 does not emit them at all - it compiles SIN,
  /// COS and TAN through one shared FPTAN routine. Below a 386 this calls that routine; on a 386 the
  /// single instruction is kept, where the processor has it and it is both smaller and faster.
  /// </para>
  /// <para>
  /// This used to be hardcoded to the 8087 form on the grounds that the back end declared no CPU
  /// floor, which was true and was still wrong: the direct emitter has always chosen by target, and
  /// the two paths emit into the SAME image. Under <c>$CPU 386</c> a routed function called rt_sin
  /// while a directly-emitted one executed FSIN - one program computing sine two ways, and the two do
  /// not have to agree.
  /// </para>
  /// </summary>
  private static (MOpcode[] Before, string? Call)? MathSequence(string name, bool use386Instructions) {
    var bare = name.StartsWith("llvm.", StringComparison.Ordinal) ? name[5..] : name;
    var cut = bare.IndexOf(".f", StringComparison.Ordinal);
    return (cut > 0 ? bare[..cut] : bare) switch {
      "sqrt" => ([MOpcode.Fsqrt], null),
      "fabs" => ([MOpcode.Fabs], null),
      "sin" => use386Instructions ? ([MOpcode.Fsin], null) : ([], "rt_sin"),
      "cos" => use386Instructions ? ([MOpcode.Fcos], null) : ([], "rt_cos"),
      // FPTAN; FSTP ST(0) is the 387 reading - discard what was pushed, keep the tangent under it.
      // An 8087's FPTAN leaves a ratio, not a tangent, and is only defined on [0, pi/4] besides.
      "tan" => use386Instructions ? ([MOpcode.Fptan, MOpcode.FstpSt0], null) : ([], "rt_tan"),
      "atan" => ([MOpcode.Fld1, MOpcode.Fpatan], null),
      "log" => ([MOpcode.Fldln2, MOpcode.Fxch, MOpcode.Fyl2x], null),
      "log2" => ([MOpcode.Fld1, MOpcode.Fxch, MOpcode.Fyl2x], null),
      "log10" => ([MOpcode.Fldlg2, MOpcode.Fxch, MOpcode.Fyl2x], null),
      "exp" => ([MOpcode.Fldl2e, MOpcode.Fmulp], "rt_pow2"),
      "exp2" => ([], "rt_pow2"),
      "exp10" => ([MOpcode.Fldl2t, MOpcode.Fmulp], "rt_pow2"),
      _ => null,
    };
  }

  private bool SelectMathIntrinsic(IrCall call, IrFunction callee, (MOpcode[] Before, string? Call) sequence) {
    if (call.Args.ToList() is not [{ } operand])
      return this.Decline($"call: {callee.Name} takes one operand");
    if (!call.Type.IsIeeeFloat || !operand.Type.IsIeeeFloat)
      return this.Decline($"call: {callee.Name} is not floating point");
    if (!this.TryFloatOperand(operand, out var cell))
      return false;

    this.EmitX87(MOpcode.Fld, cell, reads: true);
    // No memory, no registers, no flags - which is the truth, and is safe because the scheduler orders
    // x87 instructions against each other by opcode (MOpcodes.UsesX87) rather than by their effects.
    foreach (var opcode in sequence.Before)
      this._current.Instructions.Add(new MInstr(opcode, [], MInstrEffect.None));
    if (sequence.Call is { } label)
      this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef(label)],
        new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
          ReadsMemory: true, WritesMemory: true),
        condition: null, clobbers: _callClobbers));
    // Rounded to the DECLARED width on the way out, then brought back up - the FSTP m64 / FLD m64
    // the direct emitter writes right after the FYL2X. Keeping all eighty bits looks more accurate
    // and is less faithful: LOG(2.718281828459045#) is .9999999999999999 at eighty bits and 1 once
    // rounded to a double, and genuine QuickBASIC prints 1. Four battery programs turned on it.
    this.PopRoundedInto(call);
    return true;
  }

  /// <summary>The runtime's multi-concat staging list holds this many handles (DosRuntime._STRCATN_MAX).</summary>
  private const int _CATLIST_SLOTS = 64;

  /// <summary>
  /// The single-allocation concatenation builder, which is the one runtime entry whose ABI the table
  /// cannot describe: it is VARIADIC, and it takes its operands in a runtime word array rather than
  /// in registers. The count goes in <c>CX</c>, handle <c>i</c> into <c>rt_catlist[i]</c>, and the
  /// result comes back in <c>AX</c> - exactly the sequence the direct emitter writes for pb36 O24.
  ///
  /// <para>
  /// The staging area is a single global, which is safe for the same reason the direct emitter's use
  /// of it is: every operand is a value already computed by the time this runs, the stores and the
  /// call are adjacent, and the routine consumes the whole list before returning - so no second
  /// builder can be part-way through it.
  /// </para>
  /// </summary>
  private bool SelectMultiConcat(IrCall call) {
    var args = call.Args.ToList();
    if (args is not [IrConstantInt count, ..] || count.Value != args.Count - 1)
      return this.Decline("call: rt_str_concat_n's leading count is not the number of operands that follow");
    if (count.Value is < 1 or > _CATLIST_SLOTS)
      return this.Decline($"call: rt_str_concat_n takes 1..{_CATLIST_SLOTS} operands, got {count.Value}");
    if (call.Type.IsVoid || IsWide(call.Type) || RegSize(call.Type) != MRegSize.Word)
      return this.Decline($"call: rt_str_concat_n answers with a string handle, but the call is typed {call.Type}");

    // Every staging store claims the call's destination register, exactly as SelectRuntimeCall's
    // moves do. It is not about CX: an instruction carrying a clobber is a scheduling barrier, and
    // without one these stores are free to move ABOVE the MOV that captures the previous call's
    // result out of AX. The spiller then inserts a reload before each of them - inside the window
    // where AX still holds that result - and the last operand staged is the previous one's handle.
    // `a$ + (b$ + c$)` printed "aabbbb" for exactly that reason.
    IReadOnlyList<Reg> pending = [Reg.CX];
    for (var i = 1; i < args.Count; ++i) {
      if (!this.TryOperand(args[i], out var handle))
        return false;
      // through a register: x86 has no memory-to-memory MOV, and a spilled handle arrives as a cell
      if (handle is not (MOperand.Register or MOperand.Immediate)) {
        var staged = new MOperand.Register(this.FreshVreg(args[i].Type));
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [staged, handle], MovEffect(staged, handle),
          condition: null, clobbers: pending));
        handle = staged;
      }
      var slot = new MOperand.DataCell("rt_catlist", (i - 1) * 2, MRegSize.Word);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [slot, handle],
        new MInstrEffect(WrittenRegs: [], ReadRegs: handle is MOperand.Register ? [1] : [],
          ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: true),
        condition: null, clobbers: pending));
    }

    var cx = new MOperand.Register(MReg.Physical_(Reg.CX, MRegSize.Word));
    var operands = new MOperand.Immediate(count.Value);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [cx, operands], MovEffect(cx, operands),
      condition: null, clobbers: pending));
    this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("rt_strcatn")],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: _callClobbers));

    var result = this.FreshVreg(call.Type);
    this._vregs[call] = result;
    var destination = new MOperand.Register(result);
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, ax], MovEffect(destination, ax)));
    return true;
  }

  /// <summary>Whether a 32-bit value is handed over as one word without a proof from the function around it.</summary>
  internal static bool IsWordSized(IrValue value)
    => value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt, Value.Type: { IsInteger: true, Bits: 16 } }
      || value is IrCall { Callee: IrFunction { IsDeclaration: true } widened }
        && RuntimeAbi.For(widened.Name) is { Answer: RuntimeAbi.ResultKind.WidenedWord }
      || FitsWordByRange(value);

  private static bool FitsWordByRange(IrValue value)
    => WordSizedRange(value, _NARROWING_DEPTH) is { Lo: >= short.MinValue, Hi: <= ushort.MaxValue };

  /// <summary>
  /// A value as a WORD operand, narrowing a 32-bit one where that is sound.
  ///
  /// The IR types several things i32 that the runtime wants in a word register - a byte count, a PB
  /// file number, a character code. Taking the low half is only sound when the high half is known to
  /// carry nothing. Three shapes say so outright: a constant that fits, a value that was WIDENED from
  /// 16 bits in the first place, and a runtime answer the ABI table declares a widened word. The
  /// fourth is COMPUTED - see <see cref="WordSizedRange"/> - and it is the one that keeps selection
  /// from depending on the optimizer. Anything else declines rather than silently dropping the top word.
  /// </summary>
  private bool TryWordOperand(IrValue value, string what, out MOperand operand) {
    operand = null!;
    if (!IsWide(value.Type) && value.Type.IsInteger && value.Type.Bits == 8) {
      // PB's BYTE is UNSIGNED and the IR types it i8, so 200 is carried as the bit pattern -56. A
      // row that wants it in a WORD wants the VALUE, which is why the register path below clears the
      // high half - and why a CONSTANT has to be zero-extended here rather than emitted as it
      // stands. It used to skip this branch entirely and hand the immediate over sign-extended, so
      // PRINT of a BYTE holding 200 rendered -56: the two halves of one rule disagreeing.
      if (value is IrConstantInt literal) {
        operand = new MOperand.Immediate(literal.Value & 0xFF);
        return true;
      }
      if (!this.TryOperand(value, out var narrow))
        return false;
      var id = this._nextVreg++;
      var word = new MOperand.Register(MReg.Virtual(id, MRegSize.Word));
      var lowByte = new MOperand.Register(MReg.Virtual(id, MRegSize.Byte));
      var zero = new MOperand.Immediate(0);
      if (!this.TryEmitByteExtension(word, narrow, signed: false)) {
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [word, zero], MovEffect(word, zero)));
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lowByte, narrow], MovEffect(lowByte, narrow)));
      }
      operand = word;
      return true;
    }
    if (!IsWide(value.Type))
      return this.TryOperand(value, out operand);

    // A runtime routine whose answer is a WIDENED word has a high half that is nothing but the sign
    // extension of the low one, so the low half IS the value. ASC is the case that matters: the IR
    // types it i32 because the same declaration feeds the C back end, and STRING$(n, s$) then hands
    // that i32 to a routine wanting a character in DL.
    if (value is IrCall { Callee: IrFunction { IsDeclaration: true } widened }
        && RuntimeAbi.For(widened.Name) is { Answer: RuntimeAbi.ResultKind.WidenedWord }
        && this.TryOperandPair(value, out var low, out _)) {
      operand = low;
      return true;
    }

    var narrowed = value switch {
      IrConstantInt { Value: >= short.MinValue and <= ushort.MaxValue } c => (IrValue)c,
      // The source of a widening cast IS the narrow value - but only when that source is already a
      // WORD. `!IsWide` reads as "narrower than 32 bits" and so also accepted a BYTE, handing a
      // byte-sized operand to an ABI staging it into a word register: `MOV DX, <byte slot>`, which
      // the assembler refuses. It was unreachable while `ZExt u8` declined at selection, and became
      // reachable the moment a BYTE could widen - five DRAW_* corpus suites at once. A byte source
      // falls through to the pair below instead, whose LOW half is the properly extended word.
      IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt } cast
        when cast.Value.Type is { IsInteger: true, Bits: 16 } => cast.Value,
      _ => null,
    };
    if (narrowed is null) {
      // The last chance before declining: arithmetic the selector can PROVE stays inside a word, whose
      // low half is therefore the whole value. The wide form is still selected - this takes the low
      // register of the pair it produced, which is exactly the 16-bit result, because the low half of
      // an add/sub/and/or/xor depends only on the low halves of its operands.
      if (!FitsWordByRange(value) && !this.IsWordProvenByFacts(value))
        return this.Decline($"call: {what} (the IR types it 32-bit)");
      return this.TryOperandPair(value, out operand, out _);
    }
    if (narrowed is IrConstantInt fits) {
      operand = new MOperand.Immediate(fits.Value);
      return true;
    }
    return this.TryOperand(narrowed, out operand);
  }

  /// <summary>
  /// How far the word-size proof walks an expression before giving up. Every step is a real IR
  /// operation, so a bound this small costs nothing a BASIC subscript or character code ever reaches,
  /// and it keeps a shared sub-expression from being re-proved exponentially.
  /// </summary>
  private const int _NARROWING_DEPTH = 8;

  /// <summary>
  /// The interval a 32-bit value is PROVABLY confined to, or null when the selector cannot say - the
  /// proof obligation behind narrowing an i32 to one word register.
  ///
  /// <para>
  /// <b>The rule.</b> A value narrows only when narrowing cannot change what the consumer reads, and
  /// the consumer here is a 16-bit register: it cannot see more than sixteen bits whatever is done.
  /// So two things have to hold together, and each on its own is worthless.
  /// </para>
  /// <list type="number">
  ///   <item><b>The low half must be self-sufficient.</b> Only operations whose low sixteen bits are a
  ///   function of their operands' low sixteen bits qualify - <c>add</c>, <c>sub</c>, <c>and</c>,
  ///   <c>or</c>, <c>xor</c>. A shift, a divide and a comparison do NOT commute with truncation, and
  ///   neither does a LOAD: the high half of a value read out of a LONG variable is real data. A
  ///   multiply would qualify on this count and is left out on the second one - no interval a product
  ///   of two word-sized operands can be given fits a word often enough to be worth the arm.</item>
  ///   <item><b>The value must fit.</b> Every leaf contributes a known interval - a constant its own
  ///   value, a <c>sext</c>/<c>zext</c> from i8/i16 whatever its operand can be shown to be, and
  ///   failing that the span of the type it was widened from (<see cref="WidenedRange"/>) - and the
  ///   operations propagate those intervals. The result must land inside
  ///   <c>[short.MinValue, ushort.MaxValue]</c>, which is the same window the constant arm above
  ///   already accepts: everything in it is carried whole by one word, signed at one end and unsigned
  ///   at the other, and the caller decides which - as it already does for an immediate.</item>
  /// </list>
  ///
  /// <para>
  /// The second obligation is what makes this conservative rather than clever. <c>64 + i%</c> proves
  /// out at <c>[-32704, 32831]</c> and narrows; <c>i% + j%</c> spans <c>[-65536, 65534]</c> and does
  /// not, and neither does <c>i% - j%</c>, whose borrow reaches <c>-65535</c>. A one-word answer for
  /// those would be a silent miscompile, so they keep their register pair and the caller declines.
  /// </para>
  ///
  /// <para>
  /// Where the interval overhangs the SIGNED word - the case <c>64 + i%</c> is in - the narrowed word
  /// is what the direct emitter produces anyway: PB computes <c>64 + i%</c> in 16 bits and wraps, and
  /// the low half of the 32-bit sum IS that wrapped result, bit for bit. Fidelity is the reason the
  /// window is the union of the two words rather than either one alone.
  /// </para>
  /// </summary>
  private IrValueFacts? _wordFacts;

  /// <summary>
  /// Whether the middle end's own value facts put a 32-bit <paramref name="value"/> inside a word at
  /// the block being selected: bits 16..31 known clear (0..65535), or bits 15..31 known set
  /// (-32768..-1) - the bound <see cref="WordSizedRange"/>'s callers accept, read off the same
  /// reduced range/known-bits product <c>knownbits</c> consults.
  ///
  /// <para>
  /// This is the other half of a contract. <c>knownbits</c> deletes the <c>sext(trunc x)</c> a word
  /// argument is lowered as whenever those facts prove the truncation lossless, leaving the bare
  /// i32. <see cref="WordSizedRange"/> only re-proves add/sub/and/or/xor over widened words, so a
  /// value the facts bound through anything else - <c>65 + i MOD 26</c> under pb36's exact integer
  /// arithmetic, an <c>srem</c> the walk does not read - lost its proof between the two and the
  /// function declined. Asking the same analysis means whatever the middle end proved, the
  /// selector can take.
  /// </para>
  /// </summary>
  private bool IsWordProvenByFacts(IrValue value) {
    if (value.Type is not { IsInteger: true, Bits: 32 } || this._selecting is not { Parent: { } function } block)
      return false;
    this._wordFacts ??= new IrAnalysisManager(function).Get(IrAnalyses.Facts);
    var bits = this._wordFacts.KnownBitsAt(value, block);
    if (bits.Width != 32)
      return false;
    const ulong highWord = 0xFFFF_0000UL;
    const ulong signAndHighWord = 0xFFFF_8000UL;
    return bits.AreZero(highWord) || bits.AreOne(signAndHighWord);
  }

  private static (long Lo, long Hi)? WordSizedRange(IrValue value, int depth) {
    if (depth <= 0)
      return null;
    switch (value) {
      // The bound is not about what fits a word - the caller decides that - it is about what fits the
      // ARITHMETIC below: intervals are added and subtracted, and a 32-bit literal carried as a long
      // wider than 32 bits could sum past a long's end and come back looking small.
      case IrConstantInt { Value: >= int.MinValue and <= int.MaxValue } c:
        return (c.Value, c.Value);
      // i1 is deliberately absent: the IR reads a bool as 0/1 while this target holds BASIC truth as a
      // full -1/0 word, so a zext of one is the one widening whose low half is NOT the IR's value.
      case IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt } cast
          when cast.Value.Type is { IsInteger: true, Bits: 8 or 16 } source:
        return WidenedRange(cast.Op, source, WordSizedRange(cast.Value, depth - 1));
      case IrBinary bin when IsWide(bin.Type): {
        // An operand with NO interval is not fatal for AND, which is why the two sides travel as
        // nullables: a mask bounds the result on its own, however unknown the value it masks.
        var lhs = WordSizedRange(bin.Lhs, depth - 1);
        var rhs = WordSizedRange(bin.Rhs, depth - 1);
        if (bin.Op == IrBinaryOp.And)
          return MaskedRange(lhs, rhs);
        if (lhs is not { } left || rhs is not { } right)
          return null;
        return bin.Op switch {
          IrBinaryOp.Add => (left.Lo + right.Lo, left.Hi + right.Hi),
          IrBinaryOp.Sub => (left.Lo - right.Hi, left.Hi - right.Lo),
          IrBinaryOp.Or or IrBinaryOp.Xor => MergedBitsRange(left, right),
          _ => null,
        };
      }
      default:
        return null;
    }
  }

  /// <summary>
  /// What a widening leaves of its operand's interval.
  ///
  /// <para>
  /// The span of the source type is the floor of what can be said - a <c>sext i16</c> produces
  /// something in <c>[-32768, 32767]</c> whatever it widens. What it used to be is ALL that was said,
  /// and that threw away the one leaf that knows its value exactly: a widened CONSTANT. Nothing folds
  /// <c>sext i16 64</c> into <c>i32 64</c> until <c>instcombine</c> runs, so under a reduced pipeline
  /// <c>64 + i%</c> reaches here as two i16 spans and sums to <c>[-65536, 65534]</c> - which does not
  /// fit a word, so the argument declined and the function did not route. Reading the operand's own
  /// interval gives <c>[64, 64] + [-32768, 32767] = [-32704, 32831]</c>, which does.
  /// </para>
  ///
  /// <para>
  /// The operand's interval may only be used when the conversion REPRODUCES it, which is where the two
  /// signedness mismatches bite. A <c>sext</c> of an unsigned source reads its top bit as a sign, so a
  /// <c>WORD</c> holding 40000 comes out -25536 and the operand's <c>[40000, 40000]</c> would be a lie;
  /// a <c>zext</c> of a signed source is the mirror, turning -1 into 65535. In each case the honest
  /// answer is the span, which is what an unproven operand gets anyway.
  /// </para>
  /// </summary>
  private static (long Lo, long Hi) WidenedRange(IrCastOp op, IrType source, (long Lo, long Hi)? inner) {
    var span = 1L << source.Bits;
    var whole = op == IrCastOp.SExt ? (Lo: -(span / 2), Hi: span / 2 - 1) : (Lo: 0L, Hi: span - 1);
    if (inner is not { } value)
      return whole;
    var faithful = op == IrCastOp.SExt
      ? source.Signed || (value.Lo >= 0 && value.Hi <= whole.Hi)   // the sign bit the extension reads is clear
      : !source.Signed || value.Lo >= 0;                           // nothing negative to turn into a large positive
    if (!faithful)
      return whole;
    var narrowed = (Lo: System.Math.Max(value.Lo, whole.Lo), Hi: System.Math.Min(value.Hi, whole.Hi));
    return narrowed.Lo > narrowed.Hi ? whole : narrowed;
  }

  /// <summary>
  /// The interval of <c>a AND b</c>. ONE non-negative operand is enough, and that is the whole point
  /// of the arm: <c>x AND m</c> for <c>0 &lt;= m</c> clears every bit above m's highest whatever x is,
  /// so the result is in <c>[0, m]</c> even when x is a LONG read out of storage whose high half is
  /// real data. The AND has already discarded exactly what the narrowing would. With neither operand
  /// known non-negative there is no bound to give - <c>-1 AND -1</c> is -1, sign bits and all - so the
  /// proof stops.
  /// </summary>
  private static (long Lo, long Hi)? MaskedRange((long Lo, long Hi)? lhs, (long Lo, long Hi)? rhs) {
    var left = lhs is { Lo: >= 0 } a ? a.Hi : (long?)null;
    var right = rhs is { Lo: >= 0 } b ? b.Hi : (long?)null;
    return (left, right) switch {
      (not null, not null) => (0L, System.Math.Min(left.Value, right.Value)),
      (not null, null) => (0L, left.Value),
      (null, not null) => (0L, right.Value),
      _ => null,
    };
  }

  /// <summary>
  /// The interval of <c>a OR b</c> / <c>a XOR b</c>: with both operands non-negative the result cannot
  /// have a bit above the widest one either of them can have, so it is bounded by that bit width's
  /// mask. A negative operand makes the result negative and the bound meaningless, so the proof stops.
  /// </summary>
  private static (long Lo, long Hi)? MergedBitsRange((long Lo, long Hi) lhs, (long Lo, long Hi) rhs) {
    if (lhs.Lo < 0 || rhs.Lo < 0)
      return null;
    var widest = System.Math.Max(lhs.Hi, rhs.Hi);
    // Above a word the mask is above a word too and the caller declines anyway; stopping here also
    // keeps the doubling below away from the end of a long, where it would wrap and never terminate.
    if (widest > ushort.MaxValue)
      return null;
    var mask = 0L;
    while (mask < widest)
      mask = mask * 2 + 1;
    return (0L, mask);
  }

  /// <summary>Routes the console print routines at a PB file number (<c>rt_fselect</c>).</summary>
  private bool SelectFileRouting(IrValue file, RuntimeAbi.RuntimeArg slot) {
    // The IR types a PB file number 32-bit, and rt_fselect wants a word. Narrowing is sound in exactly
    // the cases the ordinary Word argument path allows - a constant that fits, or a value that was
    // WIDENED from 16 bits, where taking the low half only undoes the extension. It used to accept
    // the constant alone, which declined every `PRINT #n` whose n came from a variable.
    if (!this.TryWordOperand(file, "PRINT # to a runtime file number", out var source))
      return false;

    var ax = new MOperand.Register(MReg.Physical_(slot.Register, MRegSize.Word));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [ax, source], MovEffect(ax, source),
      condition: null, clobbers: [slot.Register]));
    this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef(RuntimeAbi.FileSelectLabel)],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: _callClobbers));
    return true;
  }

  /// <summary>Points the console routines back at stdout and its own print column, as the direct emitter does after a PRINT #.</summary>
  private void RestoreConsoleOutput() {
    var curout = new MOperand.DataCell("rt_curout", 0, MRegSize.Word);
    var stdout = new MOperand.Immediate(1);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [curout, stdout],
      new MInstrEffect([], [], ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: true)));
    var colptr = new MOperand.DataCell("rt_colptr", 0, MRegSize.Word);
    var col = new MOperand.DataOffset("rt_col", 0);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [colptr, col],
      new MInstrEffect([], [], ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: true)));
  }

  #region x87

  /// <summary>The frame cell a floating-point value lives in, minting one on first use.</summary>
  /// <summary>
  /// The frame cell an intermediate float value is parked in - always a TBYTE, whatever the IR types
  /// the value.
  ///
  /// This is not a rounding decision, it is the absence of one. In PowerBASIC an expression's type
  /// selects the FORMATTER (a SINGLE prints 7 significant digits, a DOUBLE 15) but does not round the
  /// value on the way there: genuine PBC computes in the x87 and prints what the register holds.
  /// <c>PRINT H?/3</c> with <c>H? = 200</c> gives <c>66.66667</c> for exactly that reason - rounded to
  /// SINGLE first it would be <c>66.66666</c>, which is what this back end produced until the cell
  /// stopped being four bytes wide.
  ///
  /// Only TEMPORARIES come through here. A store to a declared variable writes through the variable's
  /// own cell at the variable's own width, so <c>D! = x</c> still rounds to SINGLE as it must - the
  /// rounding PB does keeps happening, and the rounding it does not do stops.
  /// </summary>
  private MOperand FloatCell(IrValue value)
    => this._fslots.TryGetValue(value, out var cell)
      ? new MOperand.StackSlot(cell.Slot, cell.Size)
      : this.MintFloatCell(value, MRegSize.Tbyte);

  /// <summary>A new frame cell of <paramref name="size"/> for <paramref name="value"/>.</summary>
  private MOperand.StackSlot MintFloatCell(IrValue value, MRegSize size) {
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(size switch { MRegSize.Dword => 4, MRegSize.Qword => 8, _ => _X87_CELL_BYTES });
    this._fslots[value] = (slot, size);
    return new MOperand.StackSlot(slot, size);
  }

  /// <summary>The x87's own register width, which is what an intermediate float is stored and reloaded at.</summary>
  private const int _X87_CELL_BYTES = 10;

  /// <summary>
  /// A float value as something x87 can load: its own frame cell, or - for a literal - the code
  /// generator's float constant pool, which stores every one as a qword double. Loading a SINGLE
  /// literal from the qword form is the same value: x87 widens to its internal format either way,
  /// and it is the very cell the direct emitter loads too.
  /// </summary>
  private bool TryFloatOperand(IrValue value, out MOperand cell) {
    if (this._floatParams.TryGetValue(value, out var parameter)) {
      cell = parameter;
      return true;
    }
    if (this._fslots.ContainsKey(value)) {
      cell = this.FloatCell(value);
      return true;
    }
    if (value is IrConstantFloat constant) {
      cell = FloatConstantCell(constant);
      return true;
    }
    // An INTEGER constant reaching the float path is a constant the front end typed as a float and
    // the folder happened to leave whole - 32767 + 1 promoted past INTEGER, or a literal too large
    // for LONG. It belongs in the same qword pool as any other float literal; the only question is
    // whether the pool can hold it, so a value that does not round-trip through a double declines
    // rather than being quietly rounded into one.
    if (value is IrConstantInt whole && (long)(double)whole.Value == whole.Value) {
      cell = new MOperand.DataCell(FloatConstantName(whole.Value), 0, MRegSize.Qword);
      return true;
    }
    cell = null!;
    return this.Decline($"floating point: {value.GetType().Name} has no cell");
  }

  /// <summary>The pool name a float literal resolves through - its bits, so equal values share a cell.</summary>
  internal static string FloatConstantName(double value)
    => ".fc." + System.BitConverter.DoubleToInt64Bits(value).ToString("x16");

  /// <summary>Keep a literal that needs MBF64's extra bits in a ten-byte x87 pool cell.</summary>
  private static MOperand.DataCell FloatConstantCell(IrConstantFloat constant) {
    if (constant.Type is { IsIeeeFloat: true, Bits: 80 }
        && !constant.TryGetDoubleExact(out _))
      return new MOperand.DataCell(".fc80." + constant.Float80.ToBitString(), 0, MRegSize.Tbyte);
    return new MOperand.DataCell(FloatConstantName(constant.Value), 0, MRegSize.Qword);
  }

  private static readonly Dictionary<IrBinaryOp, MOpcode> _floatOps = new() {
    [IrBinaryOp.FAdd] = MOpcode.Faddp,
    [IrBinaryOp.FSub] = MOpcode.Fsubp,
    [IrBinaryOp.FMul] = MOpcode.Fmulp,
    [IrBinaryOp.FDiv] = MOpcode.Fdivp,
  };

  private bool SelectFloatNegation(IrFNeg neg) {
    if (!this.TryFloatOperand(neg.Value, out var value))
      return false;
    this.EmitX87(MOpcode.Fld, value, reads: true);
    this._current.Instructions.Add(new MInstr(MOpcode.Fchs, [], MInstrEffect.None));
    this.PopRoundedInto(neg);
    return true;
  }

  /// <summary>
  /// <c>FLD lhs; FLD rhs; F&lt;op&gt;P; FSTP result</c> - the textbook stack form. Pushing the left
  /// operand first leaves it in ST(1), which is the order the popping arithmetic computes
  /// (<c>FSUBP</c> is ST(1) - ST(0)), so subtraction and division come out the right way round.
  /// </summary>
  private bool SelectFloatBinary(IrBinary bin) {
    if (bin.Type.IsMbf)
      return this.Decline("floating point: MBF is not an x87 format");
    if (!_floatOps.TryGetValue(bin.Op, out var opcode))
      return this.Decline($"floating point: {bin.Op}");
    if (this.TrySelectFloatMemoryBinary(bin))
      return true;
    if (!this.TryFloatOperand(bin.Lhs, out var lhs) || !this.TryFloatOperand(bin.Rhs, out var rhs))
      return false;

    this.EmitX87(MOpcode.Fld, lhs, reads: true);
    this.EmitX87(MOpcode.Fld, rhs, reads: true);
    // The op itself touches neither memory nor registers; what it touches is the x87 stack, which the
    // scheduler orders by opcode (MOpcodes.UsesX87) because no effect descriptor can name it.
    this._current.Instructions.Add(new MInstr(opcode, [], MInstrEffect.None));
    // ...and the result goes back at the width the IR gave it, which for PB's own expressions is the
    // x87's own and costs nothing. See PopRounded for why a NARROWER one is not an intermediate.
    this.PopRoundedInto(bin);
    return true;
  }

  /// <summary>
  /// A 64-bit integer, QUAD or QWORD: both live in a qword frame cell, and the paths that care about
  /// the sign (arithmetic, compare, division, float conversion) ask <see cref="IsQword"/> as well.
  /// </summary>
  private static bool IsQuad(IrType type) => type is { IsInteger: true, Bits: 64 };

  /// <summary>
  /// A QUAD read out of storage, copied into its own frame cell by the only unit that moves eight
  /// bytes in one instruction: <c>FILD qword</c> then <c>FISTP qword</c>. Both directions are exact -
  /// the x87's mantissa is sixty-four bits wide, which is precisely what an int64 needs - so this is
  /// a copy and not a conversion, and the cell holds the integer rather than a float of it.
  ///
  /// Without this a QUAD load fell into the scalar path, which sizes a value from its bit width and
  /// would have minted ONE dword-sized register for it - half the value, silently, and the same
  /// truncation that was once found for LONG.
  /// </summary>
  private bool SelectQwordLoad(IrLoad load) {
    if (this.PointerMemory(load.Pointer, MRegSize.Qword) is not { } source)
      return false;
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[load] = slot;
    this.EmitX87(MOpcode.Fild, source, reads: true);
    this.EmitX87(MOpcode.Fistp, new MOperand.StackSlot(slot, MRegSize.Qword), reads: false);
    return true;
  }

  /// <summary>
  /// A QUAD written back to storage - four immediate words for a literal, and an <c>FILD</c> from
  /// the value's cell followed by <c>FISTP</c> into the destination for anything else.
  ///
  /// This is not an optional companion to <see cref="SelectQwordLoad"/>. Without it a QUAD store
  /// fell into the scalar path too, where the pointer was sized from the value's bit width: the
  /// destination became a DWORD cell and the value a single immediate, so the low half was written
  /// through a 386 operand-size prefix on a target that has no such instruction, and the high half
  /// was never written at all.
  /// </summary>
  private bool SelectQwordStore(IrStore store) {
    if (this.PointerMemory(store.Pointer, MRegSize.Word) is not { } words)
      return false;
    if (store.Value is IrConstantInt { Value: var value }) {
      for (var offset = 0; offset < 8; offset += 2)
        this.StoreWord(Shifted(words, offset), new MOperand.Immediate((short)(value >> (offset * 8))));
      return true;
    }
    // TryQwordSlot, not the bare lookup: a BYVAL QUAD parameter gets its cell on first use, and a
    // store can be that use (#930)
    if (!this.TryQwordSlot(store.Value, out var slot))
      return false;
    this.EmitX87(MOpcode.Fild, new MOperand.StackSlot(slot, MRegSize.Qword), reads: true);
    this.EmitX87(MOpcode.Fistp, this.PointerMemory(store.Pointer, MRegSize.Qword)!, reads: false);
    return true;
  }

  private bool SelectFloatLoad(IrLoad load) {
    if (this.PointerMemory(load.Pointer, RegSize(load.Type)) is not { } source)
      return false;
    this.EmitX87(MOpcode.Fld, source, reads: true);
    this.PopRoundedInto(load);         // a load is exact at its own width, so its cell can be that wide
    return true;
  }

  private bool SelectFloatStore(IrStore store) {
    if (this.PointerMemory(store.Pointer, RegSize(store.Value.Type)) is not { } destination)
      return false;
    if (!this.TryFloatOperand(store.Value, out var source))
      return false;
    this.EmitX87(MOpcode.Fld, source, reads: true);
    this.EmitX87(MOpcode.Fstp, destination, reads: false);
    return true;
  }

  /// <summary>
  /// <c>SIToFP(FPToSI(x, i64), f)</c> - truncation toward zero, which is what the IR's
  /// <see cref="IrCastOp.FPToSI"/> means everywhere else: the constant folder answers it with a C
  /// cast, the C back end writes one, and LLVM's <c>fptosi</c> is defined that way.
  ///
  /// <para>
  /// The x87 has <b>no truncating store</b>. <c>FISTP</c> rounds by the control word, which is
  /// nearest-with-ties-to-even unless something changed it, so the qword round trip this used to
  /// emit answered <c>FIX(-1.5)</c> with <c>-2</c> - PB's answer is <c>-1</c>. It was invisible
  /// because every <c>FIX</c> in the corpus has a constant argument the folder reaches first.
  /// </para>
  ///
  /// <para>
  /// So it goes through <c>rt_trunc</c>, which is the routine the direct emitter's <c>FIX</c> calls:
  /// <c>FRNDINT</c> under RC=11 with the caller's control word restored afterwards. Not because a
  /// control-word bracket could not be selected here, but because the two paths emit into the SAME
  /// image and one program must not truncate two ways - the argument
  /// <see cref="MathSequence"/> already makes about SIN. Sharing the routine also settles the
  /// magnitudes a qword cannot hold: <c>FRNDINT</c> answers <c>FIX(1E30)</c> with <c>1E30</c> where
  /// <c>FISTP</c> stores the indefinite value.
  /// </para>
  ///
  /// <para>
  /// <c>INT</c> lowers through this same pair and stays correct across the change: it subtracts one
  /// when <c>x &lt; trunc(x)</c>, which is the floor under any rounding the round trip performs.
  /// <c>CINT</c> does not come here at all - it is <see cref="IrCastOp.FPToSIRound"/>, and
  /// <see cref="SelectFloatToInt"/> wants exactly the nearest-with-ties-to-even <c>FISTP</c> gives.
  /// </para>
  /// </summary>
  /// <summary>
  /// <c>MbfToFP</c>: the cell's near offset into AX, the width-specific MBF load routine, and the
  /// converted value comes back on the x87 where every other float in this back end lives. The LOAD
  /// feeding this emitted nothing - see IsMbfConversionShape - because the address is what the
  /// routine wants, not the bits, and only here are both the cell and its consumer known.
  /// </summary>
  private bool SelectMbfLoad(IrCast cast) {
    if (cast.Value is not IrLoad load || !this.TryNearAddress(load.Pointer, out var address))
      return false;
    this.EmitMbfCall(load.Type.Bits == 64 ? "rt_mbfld8" : "rt_mbfld", address);
    this.EmitX87(MOpcode.Fstp, this.FloatCell(cast), reads: false);
    return true;
  }

  /// <summary>
  /// <c>FPToMbf</c> and the store that consumes it: the value onto the x87, the cell's near offset
  /// into AX, and the width-specific routine writes the MBF bytes where they belong. The cast itself
  /// emitted nothing, for the reason the load did.
  /// </summary>
  private bool SelectMbfStore(IrStore store) {
    if (store.Value is not IrCast { Op: IrCastOp.FPToMbf } cast
        || !this.TryFloatOperand(cast.Value, out var source)
        || !this.TryNearAddress(store.Pointer, out var address))
      return false;
    this.EmitX87(MOpcode.Fld, source, reads: true);
    this.EmitMbfCall(cast.Type.Bits == 64 ? "rt_mbfst8" : "rt_mbfst", address);
    return true;
  }

  /// <summary>Stages the cell address in AX and calls one of the MBF conversions.</summary>
  private void EmitMbfCall(string routine, MOperand address) {
    var destination = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
    // the clobber keeps the scheduler and the allocator from putting another value in AX before the call
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, address],
      MovEffect(destination, address), condition: null, clobbers: [Reg.AX]));
    // The routine consumes AX; physical-register liveness must retain the staged pointer.
    this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef(routine), destination],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [1], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: _callClobbers));
  }

  /// <summary>
  /// The NEAR OFFSET of the storage <paramref name="pointer"/> names, for a routine that converts in
  /// place. A module cell has one the codegen laid out; an alloca or computed element pointer has
  /// already been materialized into a register by selection. A pointer with neither representation
  /// declines rather than being handed an address that is not its own.
  /// </summary>
  private bool TryNearAddress(IrValue pointer, out MOperand address) {
    if (pointer is IrGlobalVariable global && IsAddressableGlobal(global)) {
      address = new MOperand.DataOffset(global.Name, 0);
      return true;
    }
    if (this._vregs.TryGetValue(pointer, out var register)) {
      address = new MOperand.Register(register with { Size = MRegSize.Word });
      return true;
    }
    address = null!;
    return this.Decline($"Microsoft Binary Format: no near address for {pointer.GetType().Name}");
  }

  private bool SelectTruncationTowardZero(IrCast toInteger, IrCast backToFloat) {
    if (!this.TryFloatOperand(toInteger.Value, out var source))
      return false;
    this.EmitX87(MOpcode.Fld, source, reads: true);
    this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("rt_trunc")],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: _callClobbers));
    this.EmitX87(MOpcode.Fstp, this.FloatCell(backToFloat), reads: false);
    return true;
  }

  /// <summary>
  /// A float truncated toward zero into a QUAD the program keeps - the store half of a <c>FIX</c>
  /// cell, whose contents are the value scaled by <c>pbvFixDigits</c> and held as an int64.
  /// <see cref="SelectTruncationTowardZero"/> is the same conversion whose result goes straight back
  /// to a float; this one ends in the qword cell every other 64-bit value in this back end lives in,
  /// so <see cref="SelectQwordStore"/> and the QUAD argument path can read it.
  ///
  /// <para>
  /// <c>rt_trunc</c> for the reason stated there: <c>FISTP</c> rounds by the control word, so a bare
  /// qword store would answer <c>FIX(-1.5)</c> with <c>-2</c>. It costs a call the direct emitter's
  /// FIX store does not make - <c>rt_fixup</c> has already applied <c>FRNDINT</c> by the time the
  /// value arrives, so the truncation finds nothing to remove - and it is emitted anyway, because
  /// this arm is <see cref="IrCastOp.FPToSI"/> in general and not the FIX idiom in particular. A
  /// conversion that happens to be exact must not be the reason a rounding one is selected.
  /// </para>
  /// </summary>
  private bool SelectTruncationToQword(IrCast cast) {
    if (!this.TryFloatOperand(cast.Value, out var source))
      return false;
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[cast] = slot;
    this.EmitX87(MOpcode.Fld, source, reads: true);
    this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("rt_trunc")],
      new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
        ReadsMemory: true, WritesMemory: true),
      condition: null, clobbers: _callClobbers));
    this.EmitX87(MOpcode.Fistp, new MOperand.StackSlot(slot, MRegSize.Qword), reads: false);
    return true;
  }

  /// <summary>
  /// A float rounded into a QUAD - <c>READ q&amp;&amp;</c>, <c>INPUT q&amp;&amp;</c>, any real assigned to
  /// one. <see cref="SelectTruncationToQword"/> without its <c>rt_trunc</c>: <c>FISTP</c> rounds by
  /// the control word, nearest-even, which is exactly the rounding <see cref="IrCastOp.FPToSIRound"/>
  /// names - the same reason the 16- and 32-bit forms are one <c>FISTP</c> too.
  /// </summary>
  private bool SelectRoundingToQword(IrCast cast) {
    if (!this.TryFloatOperand(cast.Value, out var source))
      return false;
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[cast] = slot;
    this.EmitX87(MOpcode.Fld, source, reads: true);
    this.EmitX87(MOpcode.Fistp, new MOperand.StackSlot(slot, MRegSize.Qword), reads: false);
    return true;
  }

  /// <summary>
  /// An integer widened to a float. x87 reads its integers from memory, so the value is parked in a
  /// frame cell first - a word for an INTEGER, both halves of the pair for a LONG - and <c>FILD</c>
  /// reads it back at that width.
  /// </summary>
  private bool SelectIntToFloat(IrCast cast) {
    var from = cast.Value.Type;
    // The OPCODE says how the bits are read, as in LLVM, not the source's type: a pass that drops a
    // same-width bit cast leaves `sitofp` of a u32, and reading that DWORD unsigned turned a LONG
    // result of -2147483645 into 2147483651 (#942). IrConstFold reads it the same way.
    var signed = cast.Op == IrCastOp.SIToFP;
    // A QUAD is already in a qword cell rather than in registers - the only integer width on this
    // target that is - so FILD reads it where it lies and there is nothing to stage. This is the load
    // half of a FIX cell (its contents scaled back down by rt_fixdn afterwards), and the mirror of
    // SelectTruncationToQword. Signed only, which IsQuad is: FILD reads the eight bytes as signed.
    if (IsQuad(from)) {
      if (!this.TryQwordSlot(cast.Value, out var qslot))
        return false;
      this.EmitX87(MOpcode.Fild, new MOperand.StackSlot(qslot, MRegSize.Qword), reads: true);
      if (cast.Op == IrCastOp.UIToFP)
        this.CorrectUnsignedQwordLoad(qslot);
      this.PopRoundedInto(cast);
      return true;
    }
    // FILD has no byte source form: it reads signed m16/m32/m64 integers. A BYTE/SBYTE
    // therefore gets its value-preserving word representation first. Keep the extension in
    // virtual registers rather than pinning AX just to use CBW: BYTE clears the high byte;
    // SBYTE uses (x XOR 80h) - 80h, the two's-complement sign-extension identity over the
    // zero-extended low byte. Both forms are 8086 instructions and leave a signed word FILD
    // can read exactly.
    if (from is { IsInteger: true, Bits: 8 }) {
      if (!this.TryOperand(cast.Value, out var source))
        return false;
      var id = this._nextVreg++;
      var word = new MOperand.Register(MReg.Virtual(id, MRegSize.Word));
      var lowByte = new MOperand.Register(MReg.Virtual(id, MRegSize.Byte));
      var zero = new MOperand.Immediate(0);
      if (!this.TryEmitByteExtension(word, source, signed)) {
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [word, zero], MovEffect(word, zero)));
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lowByte, source], MovEffect(lowByte, source)));
        if (signed) {
          this.Add(MOpcode.Xor, word, new MOperand.Immediate(0x80));
          this.Add(MOpcode.Sub, word, new MOperand.Immediate(0x80));
        }
      }
      var byteSlot = this._function.StackSlots.Count;
      this._function.StackSlots.Add(2);
      var byteCell = new MOperand.StackSlot(byteSlot, MRegSize.Word);
      this.StoreWord(byteCell, word);
      this.EmitX87(MOpcode.Fild, byteCell, reads: true);
      this.PopRoundedInto(cast);
      return true;
    }
    if (!from.IsInteger || from.Bits is not (16 or 32))
      return this.Decline($"floating point: {cast.Op} from {from}");
    // FILD reads a SIGNED integer, so an unsigned source is staged one size LARGER than itself with
    // the extra half zeroed - the mirror of what SelectFloatToUnsigned does going the other way. A
    // DWORD's 4294967295 is negative read as a signed dword and itself read as a signed qword; the
    // zero above it is what makes the sign bit a value bit again.
    var unsignedWiden = !signed;
    var slot = this._function.StackSlots.Count;
    var wide = IsWide(from);
    this._function.StackSlots.Add((wide ? 4 : 2) * (unsignedWiden ? 2 : 1));
    var cell = new MOperand.StackSlot(slot, MRegSize.Word);
    if (wide) {
      if (!this.TryOperandPair(cast.Value, out var lo, out var hi))
        return false;
      this.StoreWord(cell, lo);
      this.StoreWord(Shifted(cell, 2), hi);
      if (unsignedWiden) {
        this.StoreWord(Shifted(cell, 4), new MOperand.Immediate(0));
        this.StoreWord(Shifted(cell, 6), new MOperand.Immediate(0));
      }
    } else {
      if (!this.TryOperand(cast.Value, out var value))
        return false;
      this.StoreWord(cell, value);
      if (unsignedWiden)
        this.StoreWord(Shifted(cell, 2), new MOperand.Immediate(0));
    }

    var read = (wide, unsignedWiden) switch {
      (true, true) => MRegSize.Qword,
      (true, false) => MRegSize.Dword,
      (false, true) => MRegSize.Dword,
      _ => MRegSize.Word,
    };
    this.EmitX87(MOpcode.Fild, new MOperand.StackSlot(slot, read), reads: true);
    // A conversion INTO a narrow float rounds like any other narrow float result: a LONG above 2^24
    // has no exact SINGLE, and sitofp says which one it becomes (see PopRounded).
    this.PopRoundedInto(cast);
    return true;
  }

  /// <summary>
  /// Extends a LONG/DWORD register pair into the qword-cell representation used for a signed QUAD.
  /// The low dword is copied word for word; the upper dword is either zero or the source sign word
  /// repeated twice. No 64-bit register is created or required.
  /// </summary>
  /// <summary>
  /// A 16-bit integer widened straight to a QUAD: the low word is the value, and the three words
  /// above it are the extension - the sign smeared across all of them for <c>SExt</c>, zero for
  /// <c>ZExt</c>. Written as one step rather than by minting an intermediate 32-bit pair, because the
  /// pair would exist only to be stored and would cost two registers to say what one already says.
  /// </summary>
  private bool SelectWordToQword(IrCast cast) {
    if (!this.TryOperand(cast.Value, out var source))
      return false;
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[cast] = slot;
    var cell = new MOperand.StackSlot(slot, MRegSize.Word);
    this.StoreWord(cell, source);

    MOperand extension;
    if (this.KnownExtensionWord(cast) is { } known)
      extension = known;
    else {
      var sign = new MOperand.Register(this.FreshVreg(IrType.I16));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [sign, source], MovEffect(sign, source)));
      this.SmearSign(sign);
      extension = sign;
    }
    this.StoreWord(Shifted(cell, 2), extension);
    this.StoreWord(Shifted(cell, 4), extension);
    this.StoreWord(Shifted(cell, 6), extension);
    return true;
  }

  /// <summary>
  /// A byte widened to a QUAD: the byte is widened to a word in AX (XOR AH,AH or CBW, the same staging
  /// the 16- and 32-bit widenings use), which is the low word; the three above it are zero or the
  /// word's sign.
  /// </summary>
  private bool SelectByteToQword(IrCast cast) {
    if (!this.TryOperand(cast.Value, out var source))
      return false;
    var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
    var ah = new MOperand.Register(MReg.Physical_(Reg.AH, MRegSize.Byte));
    var al = new MOperand.Register(MReg.Physical_(Reg.AL, MRegSize.Byte));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [al, source], MovEffect(al, source)));
    if (cast.Op == IrCastOp.ZExt)
      this._current.Instructions.Add(new MInstr(MOpcode.Xor, [ah, ah],
        new MInstrEffect(WrittenRegs: [0], ReadRegs: [0, 1], ReadsFlags: false, WritesFlags: true,
          ReadsMemory: false, WritesMemory: false)));
    else
      this._current.Instructions.Add(new MInstr(MOpcode.Cbw, [],
        new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
          ReadsMemory: false, WritesMemory: false), condition: null, clobbers: [Reg.AX]));
    var word = new MOperand.Register(this.FreshVreg(IrType.I16));
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [word, ax], MovEffect(word, ax)));
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[cast] = slot;
    var cell = new MOperand.StackSlot(slot, MRegSize.Word);
    this.StoreWord(cell, word);
    MOperand extension = new MOperand.Immediate(0);
    if (cast.Op == IrCastOp.SExt) {
      var sign = new MOperand.Register(this.FreshVreg(IrType.I16));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [sign, word], MovEffect(sign, word)));
      this.SmearSign(sign);
      extension = sign;
    }
    this.StoreWord(Shifted(cell, 2), extension);
    this.StoreWord(Shifted(cell, 4), extension);
    this.StoreWord(Shifted(cell, 6), extension);
    return true;
  }

  private bool SelectWideToQword(IrCast cast) {
    if (!this.TryOperandPair(cast.Value, out var low, out var high))
      return false;
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(8);
    this._qslots[cast] = slot;
    var cell = new MOperand.StackSlot(slot, MRegSize.Word);
    this.StoreWord(cell, low);
    this.StoreWord(Shifted(cell, 2), high);

    MOperand extension;
    if (this.KnownExtensionWord(cast) is { } known)
      extension = known;
    else {
      var sign = new MOperand.Register(this.FreshVreg(IrType.I16));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [sign, high], MovEffect(sign, high)));
      this.SmearSign(sign);
      extension = sign;
    }
    this.StoreWord(Shifted(cell, 4), extension);
    this.StoreWord(Shifted(cell, 6), extension);
    return true;
  }

  /// <summary>
  /// A float rounded into an integer, which is what BASIC does on assignment (<c>n% = 2.7</c> is 3).
  /// <c>FISTP</c> rounds by the x87 control word, and the runtime leaves it at its default of nearest
  /// with ties to even - so the instruction IS the semantics, no bias sequence needed.
  ///
  /// It stores through a <b>dword</b> even for an INTEGER and then keeps the low word, which is what
  /// the direct emitter does and for the same reason: an out-of-range value then wraps like a genuine
  /// 16-bit store rather than becoming FISTP's 8000h indefinite.
  /// </summary>
  private bool SelectFloatToInt(IrCast cast) {
    if (!this.TryFloatOperand(cast.Value, out var source))
      return false;
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(4);
    // an INT8 target reads the low byte of the stored integer, as SelectFloatToUnsigned's BYTE does
    var cell = new MOperand.StackSlot(slot, cast.Type.Bits == 8 ? MRegSize.Byte : MRegSize.Word);

    this.EmitX87(MOpcode.Fld, source, reads: true);
    if (cast.Op == IrCastOp.FPToSI)
      this._current.Instructions.Add(new MInstr(MOpcode.Call, [new MOperand.LabelRef("rt_trunc")],
        new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: true,
          ReadsMemory: true, WritesMemory: true),
        condition: null, clobbers: _callClobbers));
    this.EmitX87(MOpcode.Fistp, new MOperand.StackSlot(slot, MRegSize.Dword), reads: false);

    if (IsWide(cast.Type)) {
      var (lo, hi) = this.FreshPair(cast);
      this.LoadWord(lo, cell);
      this.LoadWord(hi, Shifted(cell, 2));
      return true;
    }
    var dest = this.FreshVreg(cast.Type);
    this._vregs[cast] = dest;
    this.LoadWord(new MOperand.Register(dest), cell);
    return true;
  }

  /// <summary>
  /// A float ROUNDED into an UNSIGNED integer - <c>FISTP</c>, nearest with ties to even, exactly as
  /// <see cref="SelectFloatToInt"/> does for a signed one, because PB rounds either way (its
  /// <c>b?? = 3.5</c> is 4, oracle-verified against genuine PBC 3.5 for BYTE, WORD and DWORD). See
  /// the note at the call site for why the staging cell is a size larger than the destination.
  /// </summary>
  private bool SelectFloatToUnsigned(IrCast cast) {
    if (!this.TryFloatOperand(cast.Value, out var source))
      return false;
    var wide = cast.Type.Bits == 32;
    var slot = this._function.StackSlots.Count;
    this._function.StackSlots.Add(wide ? 8 : 4);
    // The read is the DESTINATION's width, not the staging cell's - a BYTE target lands in AL, and
    // asking for a word there is an operand-size mismatch rather than a wrong answer.
    var cell = new MOperand.StackSlot(slot, wide ? MRegSize.Word : RegSize(cast.Type));

    this.EmitX87(MOpcode.Fld, source, reads: true);
    this.EmitX87(MOpcode.Fistp, new MOperand.StackSlot(slot, wide ? MRegSize.Qword : MRegSize.Dword), reads: false);

    if (wide) {
      var (lo, hi) = this.FreshPair(cast);
      this.LoadWord(lo, cell);
      this.LoadWord(hi, Shifted(cell, 2));
      return true;
    }
    var dest = this.FreshVreg(cast.Type);
    this._vregs[cast] = dest;
    this.LoadWord(new MOperand.Register(dest), cell);
    return true;
  }

  private void LoadWord(MOperand.Register dest, MOperand cell)
    => this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dest, cell],
      new MInstrEffect(WrittenRegs: [0], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
        ReadsMemory: true, WritesMemory: false)));

  /// <summary>A float widened or narrowed to the other float format: the load and the store do it.</summary>
  /// <summary>
  /// <c>fpext</c> and <c>fptrunc</c>. Widening needs no instruction of its own - every float value
  /// here lives in a ten-byte cell at the x87's own width, and the wider format holds the narrower
  /// one exactly - but NARROWING has to round, and that is what a copy between two ten-byte cells
  /// does not do.
  ///
  /// <para>
  /// The round trip through a cell of the TARGET width <b>is</b> the rounding, and it is the
  /// <c>FSTP m32 / FLD m32</c> pair the direct emitter writes when a value is stored into a SINGLE
  /// variable. <see cref="FloatCell"/> explains why an INTERMEDIATE deliberately keeps all eighty
  /// bits, and says a store to a declared variable rounds because it goes through the variable's own
  /// cell - which stops being true the moment <c>mem2reg</c> promotes that variable, since then there
  /// is no cell and the <c>fptrunc</c> the lowering emitted is the only thing left that says SINGLE.
  /// Eliding it left <c>D! = p / q</c> holding the quotient at eighty bits: <c>1.66666666666667</c>
  /// where PB (and the direct emitter) answer <c>1.66666662693024</c>.
  /// </para>
  /// </summary>
  private bool SelectFloatResize(IrCast cast) {
    // A WIDENING of a value that already has a cell is that cell: FLD of a SINGLE or DOUBLE produces
    // exactly the wider value, so copying it into a cell of its own would only move the same number.
    // Sharing also keeps the value a legal memory operand (FADD m32) for the arithmetic it feeds.
    if (cast.Op == IrCastOp.FPExt && this._target.Optimize && this._fslots.TryGetValue(cast.Value, out var narrow)) {
      this._fslots[cast] = narrow;
      return true;
    }
    if (!this.TryFloatOperand(cast.Value, out var source))
      return false;
    this.EmitX87(MOpcode.Fld, source, reads: true);
    this.PopRoundedInto(cast);
    return true;
  }

  /// <summary>
  /// Pops the x87 top into <paramref name="value"/>'s cell at the width the value's type names,
  /// which for anything narrower than the register's own eighty bits means a round trip through a cell
  /// of that width first - the <c>FSTP m32 / FLD m32</c> pair the direct emitter writes when a value
  /// is stored into a SINGLE variable.
  ///
  /// <para>
  /// This is the one place the ten-byte cell doctrine has to be read carefully.
  /// <see cref="FloatCell"/> parks every value at the x87's own width because PB computes an
  /// expression at the register's width and lets the declared type pick only the FORMATTER - which is
  /// why <c>H? / 3</c> prints 66.66667 and not 66.66666. That is a statement about the IR the lowering
  /// writes, and the lowering says it by TYPING those intermediates <c>x86_fp80</c>: every ordinary PB
  /// float expression comes through as f80 arithmetic with an <c>fptrunc</c> at the store. So a value
  /// the IR types f32 or f64 is not an intermediate PB left wide - it is a place the front end (or a
  /// middle-end pass) has already decided a rounding happens, and dropping it is a miscompile in the
  /// other direction.
  /// </para>
  /// <para>
  /// Both spellings of that decision were being ignored. <c>fptrunc</c> was one, and a float
  /// arithmetic instruction typed narrower than f80 is the other: <c>FOR x! = 0 TO 1 STEP .1</c>
  /// increments through <c>fadd float</c> - the counter is a SINGLE and <c>mem2reg</c> has taken its
  /// four-byte cell away - and computing that at eighty bits accumulated a different sum, 4.5000000670
  /// against the 4.5000002607 genuine PBC 3.50 and the direct emitter both answer.
  /// </para>
  /// <para>
  /// A value first produced here is given a cell of its own width, so the one <c>FSTP m32</c> that
  /// rounds it is also where it lives - the value in the cell is exactly the rounded one either way,
  /// and a narrow cell is a legal operand of <c>FADD</c>/<c>FCOMP m32/m64</c> where a ten-byte one is
  /// not. Only a value that already has a cell (a phi's, minted ahead of its edge copies) takes the
  /// round trip into it.
  /// </para>
  /// </summary>
  private void PopRoundedInto(IrValue value) {
    var narrow = RegSize(value.Type);
    if (narrow is MRegSize.Dword or MRegSize.Qword && !this._fslots.ContainsKey(value)) {
      this.EmitX87(MOpcode.Fstp, this.MintFloatCell(value, narrow), reads: false);
      return;
    }
    if (narrow is MRegSize.Dword or MRegSize.Qword) {
      var slot = this._function.StackSlots.Count;
      this._function.StackSlots.Add(narrow == MRegSize.Dword ? 4 : 8);
      this.EmitX87(MOpcode.Fstp, new MOperand.StackSlot(slot, narrow), reads: false);
      this.EmitX87(MOpcode.Fld, new MOperand.StackSlot(slot, narrow), reads: true);
    }
    this.EmitX87(MOpcode.Fstp, this.FloatCell(value), reads: false);
  }

  private void StoreWord(MOperand cell, MOperand value)
    => this._current.Instructions.Add(new MInstr(MOpcode.Mov, [cell, value],
      new MInstrEffect([], value is MOperand.Register ? [1] : [], false, false, false, WritesMemory: true)));

  /// <summary>An x87 instruction with a single memory operand it either reads or writes.</summary>
  private void EmitX87(MOpcode opcode, MOperand cell, bool reads)
    => this._current.Instructions.Add(new MInstr(opcode, [cell],
      new MInstrEffect([], [], ReadsFlags: false, WritesFlags: false, ReadsMemory: reads, WritesMemory: !reads)));

  #endregion

  /// <summary>
  /// A PUSH of one argument word. <c>PUSH imm</c> starts at the 80186, so below it a constant word
  /// (a wide helper's width, a literal argument, the offset of a data cell or a label) is moved into a
  /// register and that is pushed.
  /// </summary>
  private void PushWord(MOperand operand) {
    if (operand is MOperand.Immediate or MOperand.DataOffset or MOperand.BlockOffset or MOperand.LabelRef
        && !this._target.Cpu186OrLater) {
      var held = new MOperand.Register(MReg.Virtual(this._nextVreg++, MRegSize.Word));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [held, operand], MovEffect(held, operand)));
      operand = held;
    }
    this._current.Instructions.Add(PushOf(operand));
  }

  /// <summary>A PUSH of one argument word, with the effect descriptor that keeps it ordered against the call.</summary>
  private static MInstr PushOf(MOperand operand) => new(MOpcode.Push, [operand],
    new MInstrEffect(WrittenRegs: [], ReadRegs: operand is MOperand.Register ? [0] : [],
      ReadsFlags: false, WritesFlags: false,
      ReadsMemory: operand is MOperand.Memory or MOperand.StackSlot or MOperand.DataCell or MOperand.ParamCell,
      WritesMemory: true));

  /// <summary>Every allocatable register a CALL destroys under this ABI - the callee saves none of them.</summary>
  private static readonly Reg[] _callClobbers = [Reg.AX, Reg.BX, Reg.CX, Reg.DX, Reg.SI, Reg.DI];

  private static MOperand.Register[] PrivateResultChannel(int words) {
    Reg[] registers = [Reg.AX, Reg.DX, Reg.BX, Reg.CX];
    return [.. registers.Take(words).Select(register => new MOperand.Register(MReg.Physical_(register, MRegSize.Word)))];
  }

  private bool CapturePrivateAggregateResult(IrCall call, IReadOnlyList<int> offsets) {
    if (call.GetOperand(call.ArgCount) is not IrAlloca buffer || !this._slots.TryGetValue(buffer, out var slot))
      return this.Decline("call: private aggregate result has no local result buffer");
    var channel = PrivateResultChannel(offsets.Count);
    var baseSlot = slot + buffer.Count - 1;
    for (var word = 0; word < offsets.Count; ++word) {
      var destination = new MOperand.StackSlot(baseSlot, MRegSize.Word, offsets[word]);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [destination, channel[word]],
        new MInstrEffect([], [1], ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: true)));
    }
    return true;
  }

  private bool SelectRet(IrRet ret, MBlock block) {
    if (this._returnsCondition) {
      if (ret.Parent is not { } parent || ReturnedConditionPlan.ReturnCompare(parent) is not { } cmp
          || this.EmitCompareForFlags(cmp, cmp.Pred, allowMirror: false) is null)
        return this.Decline("return: planned comparison could not be emitted");
      this._current.Instructions.Add(new MInstr(MOpcode.Ret, [],
        new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false)));
      return true;
    }

    if (this._privateResultWords is { } offsets) {
      var channel = PrivateResultChannel(offsets.Count);
      for (var word = 0; word < offsets.Count; ++word) {
        var source = new MOperand.StackSlot(this._privateResultSlot, MRegSize.Word, offsets[word]);
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [channel[word], source],
          MovEffect(channel[word], source)));
      }
      this._current.Instructions.Add(ReturningIn(channel));
      return true;
    }
    if (ret.Parent?.Parent?.PrivateReturnCondition is { } predicate) {
      if (ReturnedConditionConvention.ComparisonOf(ret) is not { } comparison
          || this.EmitCompareForFlags(comparison, predicate, allowMirror: false) is null)
        return this.Decline("return: private comparison has no flags representation");
      this._current.Instructions.Add(new MInstr(MOpcode.Ret, [],
        new MInstrEffect([], [], ReadsFlags: true, WritesFlags: false, ReadsMemory: false, WritesMemory: false)));
      return true;
    }
    // A DELEGATE result: the value is the ADDRESS of the closure the body assembled, and the ABI wants
    // its four words - the far code pointer in AX:DX, the far environment pointer in BX:CX, which is
    // where the direct emitter's epilogue puts them. Naming the cell rather than walking a pointer
    // keeps the address out of the allocator, for the reason a far call does the same.
    if (ret.HasValue && this._returnsClosure) {
      if (this.ClosureCell(ret.Value!) is not MOperand.StackSlot closure)
        return this.Decline("return: a delegate result is not a frame closure this epilogue can place");
      MOperand.Register[] channel = [
        new(MReg.Physical_(Reg.AX, MRegSize.Word)), new(MReg.Physical_(Reg.DX, MRegSize.Word)),
        new(MReg.Physical_(Reg.BX, MRegSize.Word)), new(MReg.Physical_(Reg.CX, MRegSize.Word)),
      ];
      for (var word = 0; word < channel.Length; ++word) {
        var source = closure with { Size = MRegSize.Word, Disp = closure.Disp + word * 2 };
        this._current.Instructions.Add(new MInstr(MOpcode.Mov, [channel[word], source],
          MovEffect(channel[word], source)));
      }
      this._current.Instructions.Add(ReturningIn(channel));
      return true;
    }
    if (ret.HasValue && ret.Value is { } wide && IsWide(wide.Type)) {
      // the PB convention returns a LONG in DX:AX (docs: "Results: AX / DX:AX / ST0 / string handle in AX")
      if (!this.TryOperandPair(wide, out var lo, out var hi))
        return false;
      var ax = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
      var dx = new MOperand.Register(MReg.Physical_(Reg.DX, MRegSize.Word));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [ax, lo], MovEffect(ax, lo)));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [dx, hi], MovEffect(dx, hi)));
      this._current.Instructions.Add(ReturningIn(ax, dx));
      return true;
    }
    if (ret.HasValue && ret.Value is { } quad && IsQuad(quad.Type)) {
      // PowerBASIC returns a QUAD numerically in ST(0). The internal representation remains a qword
      // integer cell, so FILD is the exact bridge and does not round any signed 64-bit value.
      if (!this.TryQwordSlot(quad, out var qword))
        return false;
      this.EmitX87(MOpcode.Fild, new MOperand.StackSlot(qword, MRegSize.Qword), reads: true);
      this._current.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
      return true;
    }
    if (ret.HasValue && ret.Value is { Type.IsFloat: true } floating) {
      // "Results: AX / DX:AX / ST0 / string handle in AX" - a float goes back on the x87 stack, so
      // the value is loaded and deliberately NOT popped: the caller pops it
      if (!this.TryFloatOperand(floating, out var cell))
        return false;
      this.EmitX87(MOpcode.Fld, cell, reads: true);
      this._current.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
      return true;
    }
    if (ret.HasValue && ret.Value is { } value) {
      // the result is returned in AX (word) - a physical pin the allocator must honour
      var ax = MReg.Physical_(Reg.AX, RegSize(value.Type));
      var axOp = new MOperand.Register(ax);
      if (!this.TryOperand(value, out var src))
        return false;
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [axOp, src], MovEffect(axOp, src)));

      // A BYTE result leaves in the WHOLE of AX, not in AL with AH left as it lies. The direct
      // emitter loads one with MOVZX/MOVSX - or MOV AL + XOR AH,AH / CBW below a 386 - so a caller it
      // compiled reads AX and gets a value. Returning AL alone made a routed callee and a direct
      // caller disagree: FileUtil_CanRead answered -255 where it meant 1, because AH still held FF
      // from whatever ran last. Extending AFTER the move is what keeps a source already sitting in
      // AL from being destroyed by the zeroing.
      if (RegSize(value.Type) == MRegSize.Byte) {
        var whole = new MOperand.Register(MReg.Physical_(Reg.AX, MRegSize.Word));
        if (value.Type.Signed)
          this._current.Instructions.Add(new MInstr(MOpcode.Cbw, [],
            new MInstrEffect(WrittenRegs: [], ReadRegs: [], ReadsFlags: false, WritesFlags: false,
              ReadsMemory: false, WritesMemory: false)));
        else {
          var high = new MOperand.Register(MReg.Physical_(Reg.AH, MRegSize.Byte));
          this._current.Instructions.Add(new MInstr(MOpcode.Xor, [high, high],
            new MInstrEffect(WrittenRegs: [0], ReadRegs: [1], ReadsFlags: false, WritesFlags: true,
              ReadsMemory: false, WritesMemory: false)));
        }
        this._current.Instructions.Add(ReturningIn(whole));
        return true;
      }
      this._current.Instructions.Add(ReturningIn(axOp));
      return true;
    }

    this._current.Instructions.Add(new MInstr(MOpcode.Ret, [], MInstrEffect.None));
    return true;
  }

  /// <summary>
  /// A <c>RET</c> that says which physical registers the result is leaving in. The emitter never looks
  /// at a RET's operands - it special-cases the opcode and writes the epilogue - so these are here for
  /// the ANALYSES, and one of them needs them badly.
  ///
  /// <para>
  /// <c>LinearScanAllocator.InFlightByIndex</c> protects a physical register over the window between
  /// the instruction that fills it and the instruction that names it as a read. Without a reader there
  /// is no window: the <c>MOV AX, v</c> that places a result was the last mention of AX in the block,
  /// so the allocator was free to hand AX to a value defined after it. It did, on the very next
  /// instruction. <c>FUNCTION Live&amp;(BYVAL a&amp;) : Live&amp; = a&amp; + 1 : PRINT "out" : END FUNCTION</c>
  /// spills the result across the PRINT, and the two reloads come back as
  /// <c>MOV AX,[lo] / MOV AX,AX / MOV AX,[hi] / MOV DX,AX</c> - the high half overwriting the low one
  /// on the way out. The function returned 0 for every input, in both optimizer modes.
  /// </para>
  /// <para>
  /// A float result rides the x87 stack and a SUB returns nothing, so both keep the bare form.
  /// </para>
  /// </summary>
  private static MInstr ReturningIn(params MOperand.Register[] registers)
    => new(MOpcode.Ret, registers,
      new MInstrEffect(WrittenRegs: [], ReadRegs: [.. Enumerable.Range(0, registers.Length)],
        ReadsFlags: false, WritesFlags: false, ReadsMemory: false, WritesMemory: false));

  // ---- operand / vreg helpers -------------------------------------------------------------------

  private MReg FreshVreg(IrType type) => MReg.Virtual(this._nextVreg++, RegSize(type));

  /// <summary>True for a 32-bit integer, represented by a baseline pair or an eligible 386 dword.</summary>
  private static bool IsWide(IrType type) => type.IsInteger && type.Bits == 32;

  /// <summary>Mints the low/high register pair for a 32-bit value and records both halves.</summary>
  private (MOperand.Register Lo, MOperand.Register Hi) FreshPair(IrValue value) {
    var lo = MReg.Virtual(this._nextVreg++, MRegSize.Word);
    var hi = MReg.Virtual(this._nextVreg++, MRegSize.Word);
    this._vregs[value] = lo;
    this._hiVregs[value] = hi;
    return (new MOperand.Register(lo), new MOperand.Register(hi));
  }

  /// <summary>Both halves of a 32-bit value as operands, declining when it has no register pair.</summary>
  private bool TryOperandPair(IrValue value, out MOperand lo, out MOperand hi) {
    if (value is IrConstantInt c) {
      lo = new MOperand.Immediate((short)(c.Value & 0xFFFF));
      hi = new MOperand.Immediate((short)((c.Value >> 16) & 0xFFFF));
      return true;
    }
    if (this.UsesNativeDwordRegisters
        && this._vregs.TryGetValue(value, out var native) && native.Size == MRegSize.Dword) {
      var slot = this._function.StackSlots.Count;
      this._function.StackSlots.Add(4);
      var cell = new MOperand.StackSlot(slot, MRegSize.Dword);
      var source = new MOperand.Register(native);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [cell, source],
        new MInstrEffect([], [1], false, false, false, WritesMemory: true)));
      // The bridge CELL is where the two halves come from, but it is not what the pair may BE. Every
      // consumer of a pair assumes an operand it can use on either side of an instruction, and two
      // memory operands is the one combination x86 has no encoding for - a pair stored into another
      // cell (a wide STORE, the DX:AX return staging) became MOV slot, slot. So the halves are read
      // out into registers here, once, and the allocator is free to coalesce them away again.
      var loHalf = MReg.Virtual(this._nextVreg++, MRegSize.Word);
      var hiHalf = MReg.Virtual(this._nextVreg++, MRegSize.Word);
      lo = new MOperand.Register(loHalf);
      hi = new MOperand.Register(hiHalf);
      var loCell = new MOperand.StackSlot(slot, MRegSize.Word);
      var hiCell = new MOperand.StackSlot(slot, MRegSize.Word, 2);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [lo, loCell], MovEffect((MOperand.Register)lo, loCell)));
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [hi, hiCell], MovEffect((MOperand.Register)hi, hiCell)));
      return true;
    }
    lo = hi = null!;
    if (!this._vregs.TryGetValue(value, out var loReg) || !this._hiVregs.TryGetValue(value, out var hiReg))
      return this.Decline($"32-bit operand: {value.GetType().Name} has no register pair");
    lo = new MOperand.Register(loReg);
    hi = new MOperand.Register(hiReg);
    return true;
  }

  /// <summary>A whole 386 dword operand, without manufacturing one from a baseline word pair.</summary>
  private bool TryNativeDwordOperand(IrValue value, out MOperand operand) {
    if (!this.UsesNativeDwordRegisters) {
      operand = null!;
      return false;
    }
    if (value is IrConstantInt constant) {
      operand = new MOperand.Immediate((int)constant.Value);
      return true;
    }
    if (this._vregs.TryGetValue(value, out var register) && register.Size == MRegSize.Dword) {
      operand = new MOperand.Register(register);
      return true;
    }
    operand = null!;
    return false;
  }

  private static MInstrEffect PairEffect(MOperand rhs, bool readsFlags, bool writesFlags) =>
    new(WrittenRegs: [0], ReadRegs: rhs is MOperand.Register ? [0, 1] : [0],
      ReadsFlags: readsFlags, WritesFlags: writesFlags, ReadsMemory: rhs.IsMemoryAccess(), WritesMemory: false);

  /// <summary>
  /// A constant integer as an immediate, in THIS TARGET's spelling of it.
  ///
  /// <para>
  /// <c>i1</c> is the one type whose IR value and machine value differ. The IR writes truth as 1;
  /// every comparison this back end materializes writes BASIC's full word of -1 (see
  /// <see cref="SelectCmpValue"/> and <see cref="RegSize"/>), and the whole file is built on that.
  /// So a bool CONSTANT has to be widened to the same shape, or a bitwise operation mixing a
  /// computed bool with a literal one answers a third thing: <c>xor i1 %c, true</c> - which is how
  /// both <c>IrLowering</c> and <c>InstCombine</c> spell a logical NOT - became <c>XOR reg, 1</c>,
  /// turning -1 into -2. Still non-zero, so the negation of a true condition stayed true.
  /// </para>
  /// <para>
  /// What that cost: <c>FOR i = a TO b STEP s</c> with a RUNTIME step tests
  /// <c>(s &gt;= 0 AND i &lt;= limit) OR (s &lt; 0 AND i &gt;= limit)</c>, and the second conjunct's
  /// negated guard never went false - so an ASCENDING loop with a runtime step never terminated,
  /// with the optimizer on or off. A descending one was correct throughout, which is what kept it
  /// out of sight.
  /// </para>
  /// </summary>
  private static MOperand.Immediate ImmediateOf(IrConstantInt constant)
    => new(constant.Type.IsBool ? (constant.Value != 0 ? -1 : 0) : constant.Value);

  /// <summary>An SSA value as a machine operand: a constant is an immediate, anything else its virtual register.</summary>
  private MOperand Operand(IrValue value)
    => value is IrConstantInt c ? ImmediateOf(c) : new MOperand.Register(this._vregs[value]);

  /// <summary>
  /// An SSA value as a machine operand, declining instead of throwing when it has no virtual
  /// register. Not every operand is one: an <see cref="IrGlobalVariable"/> is a data label (a
  /// module-level or SHARED variable), an <see cref="IrConstantFloat"/> needs an x87 constant, and
  /// <see cref="IrUndef"/> has no value at all. None of those are selectable yet, and a back end
  /// that throws on them would crash the compiler where falling back to the direct codegen is
  /// correct - so every operand goes through here.
  /// </summary>
  private bool TryOperand(IrValue value, out MOperand operand) {
    switch (value) {
      case IrConstantInt c:
        operand = ImmediateOf(c);
        return true;
      // A null pointer IS zero on this target - a string handle of 0 is the empty string, which is
      // what a string variable holds before its first assignment.
      case IrNullPtr:
        operand = new MOperand.Immediate(0);
        return true;
      // A global's VALUE is its ADDRESS - MOV reg, OFFSET name - which is what DataOffset is. The
      // test is IsAddressableGlobal rather than a fresh list of prefixes, and deliberately the same
      // one PointerMemory uses to turn a global into a DataCell: having a cell and having an offset
      // are the same fact, so a second spelling of the question could only drift away from the first
      // and answer it differently for some name neither list was written with in mind.
      case IrFunction function:
        operand = new MOperand.LabelRef(function.Name);
        return true;
      case IrGlobalVariable g when IsAddressableGlobal(g):
        operand = new MOperand.DataOffset(g.Name, 0);
        return true;
      case IrGlobalVariable g:
        operand = null!;
        return this.Decline($"operand: global '{g.Name}' (no module symbol to address)");
      default:
        if (this._vregs.TryGetValue(value, out var reg)) {
          operand = new MOperand.Register(reg);
          return true;
        }
        operand = null!;
        return this.Decline($"operand: {value.GetType().Name} has no register");
    }
  }

  /// <summary>
  /// A pointer value as a memory operand: <c>[ptrReg]</c> for an address held in a register, or the
  /// named data cell for a module-level variable - which the whole-program codegen resolves to the
  /// very <c>Mem</c> the direct emitter uses, so both paths address the same storage.
  ///
  /// Reading that cell is sound because a global a procedure can see is <c>SHARED</c>, and a global
  /// is an <c>IrGlobalVariable</c>, which <c>Mem2Reg</c> never promotes - only allocas are - so no
  /// store to it is ever elided and no read is ever folded away. Register residency cannot strand a value there
  /// either: it requires an SI/DI-clean region, and a call is not clean.
  /// </summary>
  private int? PrivateResultOffset(IrValue pointer) {
    if (this._privateResultParameter is null)
      return null;
    if (ReferenceEquals(pointer, this._privateResultParameter))
      return 0;
    if (pointer is IrGep { ElementType: null, ByteOffset: IrConstantInt delta } gep
        && this.PrivateResultOffset(gep.BasePtr) is { } basis
        && delta.Value is >= int.MinValue and <= int.MaxValue) {
      var offset = (long)basis + delta.Value;
      return offset is >= int.MinValue and <= int.MaxValue ? (int)offset : null;
    }
    return null;
  }

  private MOperand.StackSlot? PrivateAggregateBufferCell(IrValue pointer, MRegSize size) {
    if (pointer is IrAlloca buffer && this._privateAggregateBuffers.Contains(buffer)
        && this._slots.TryGetValue(buffer, out var slot))
      return new MOperand.StackSlot(slot + buffer.Count - 1, size);
    if (pointer is IrGep { ElementType: null, ByteOffset: IrConstantInt delta } gep
        && this.PrivateAggregateBufferCell(gep.BasePtr, size) is { } basis
        && delta.Value is >= int.MinValue and <= int.MaxValue) {
      var offset = (long)basis.Disp + delta.Value;
      if (offset is >= int.MinValue and <= int.MaxValue)
        return basis with { Disp = (int)offset };
    }
    return null;
  }

  /// <summary>
  /// The frame cell a constant GEP into a multi-slot alloca of words names, or null for anything else:
  /// a byte or wider element, a run-time index, or a displacement outside the block.
  /// </summary>
  private MOperand.StackSlot? FrameWord(IrValue pointer, MRegSize size) {
    if (pointer is not IrGep { BasePtr: IrAlloca { Count: > 1, IsUnwindRecord: true } block, ByteOffset: IrConstantInt index } gep
        || SizeOf(block.Allocated) != 2 || !this._slots.TryGetValue(block, out var slot))
      return null;
    var bytes = index.Value * (gep.ElementType is { } element ? SizeOf(element) : 1);
    var width = size switch { MRegSize.Byte => 1, MRegSize.Word => 2, MRegSize.Dword => 4, MRegSize.Qword => 8, _ => 10 };
    return bytes >= 0 && bytes + width <= 2L * block.Count
      ? new MOperand.StackSlot(slot + block.Count - 1, size) { Disp = (int)bytes }
      : null;
  }

  private MOperand? PointerMemory(IrValue pointer, MRegSize size) {
    if (this.PrivateAggregateBufferCell(pointer, size) is { } bufferCell)
      return bufferCell;
    if (this.PrivateResultOffset(pointer) is { } offset)
      return new MOperand.StackSlot(this._privateResultSlot, size, offset);
    if (pointer is IrArgument arg && arg.Parent?.HasPrivateFarParameter(arg.Index) == true
        && this._vregs.TryGetValue(arg, out var farOffset) && this._hiVregs.TryGetValue(arg, out var farSegment))
      return new MOperand.Memory(farOffset, null, 1, 0, size, farSegment);
    // A direct access to a SINGLE-slot alloca names the slot itself rather than its address register.
    // Keeping the address live for ordinary loads and stores costs real allocations: a value used as a
    // memory BASE is the one thing the spiller cannot move, and any instruction clobbering the whole
    // register file in between then has nowhere to put it. Inline asm is exactly such an instruction.
    if (pointer is IrFarPtr far)
      return this.FarMemory(far, size);
    if (pointer is IrAlloca { Count: 1 } scalar && this._slots.TryGetValue(scalar, out var own))
      return new MOperand.StackSlot(own, size);
    // ...and a constant word of an unwind record names that word: its cells (#1009)
    // are read and written at fixed words of it, and going through its address spent a register, or a
    // spill of one, on every access. The block's base is its LAST slot, the lowest address.
    if (this.FrameWord(pointer, size) is { } word)
      return word;
    // A GEP at a CONSTANT displacement is an addressing mode, not an address. SelectGep has already
    // put its LEA result in a vreg, and using that vreg here spends a base register per FIELD: six
    // reads of one descriptor became six distinct bases, where the identical body over a shared
    // array - whose fields are absolute data cells - needed three in total and allocated. Folding the
    // displacement into the access instead leaves every field sharing the ONE base its object needs.
    // A value used as a memory base is also the one thing the spiller cannot relocate, so these are
    // exactly the registers whose exhaustion reports as "nothing left that can move to memory".
    if (pointer is IrGep { ByteOffset: IrConstantInt fixedOffset } folded
        && this._vregs.TryGetValue(folded.BasePtr, out var foldedBase)) {
      var stride = folded.ElementType is { } element ? SizeOf(element) : 1;
      var bytes = fixedOffset.Value * stride;
      if (bytes is >= short.MinValue and <= short.MaxValue)
        return new MOperand.Memory(foldedBase, null, 1, (int)bytes, size,
          SegmentCell: SegmentCellOf(folded.Type));
    }
    if (this._vregs.TryGetValue(pointer, out var reg))
      return new MOperand.Memory(reg, null, 1, 0, size, SegmentCell: SegmentCellOf(pointer.Type));
    if (pointer is IrGlobalVariable g) {
      // A source global or STATIC maps back to the symbol the codegen laid out, and an rt_ global IS
      // the runtime's own named cell. Synthesized globals such as .data_cursor still have no cell.
      if (!IsAddressableGlobal(g)) {
        this.Decline($"pointer: global '{g.Name}' (no module symbol to address)");
        return null;
      }
      return new MOperand.DataCell(g.Name, 0, size);
    }
    this.Decline($"pointer: {pointer.GetType().Name} has no register");
    return null;
  }

  /// <summary>
  /// A <see cref="IrFarPtr"/> as the memory operand of the access that reads or writes through it:
  /// <c>ES:[offset]</c>, with the segment named by the operand so the emitter loads <c>ES</c> right in
  /// front of it.
  ///
  /// <para>
  /// Both halves are materialized into registers here rather than reused from wherever the far pointer
  /// was formed, because <c>MOV ES, imm</c> does not exist - a constant segment, which is what
  /// <c>DIM a(...) AT &amp;HB800</c> gives, still has to travel through a general register. The offset
  /// register is an ordinary memory base and the allocator constrains it accordingly; the segment
  /// register is not, and is only required to be a word.
  /// </para>
  /// </summary>
  private MOperand? FarMemory(IrFarPtr far, MRegSize size) {
    if (!this.TryOperand(far.Segment, out var segment) || !this.TryOperand(far.Offset, out var offset))
      return null;
    var segmentReg = this.FreshVreg(IrType.I16);
    this._current.Instructions.Add(new MInstr(MOpcode.Mov, [new MOperand.Register(segmentReg), segment],
      MovEffect(new MOperand.Register(segmentReg), segment)));
    // a constant offset is a DISPLACEMENT, not a register - ES:[0020h] is an addressing mode, and
    // spending a register on it would cost one at every element of a fixed-subscript sequence
    if (offset is MOperand.Immediate constant)
      return new MOperand.Memory(null, null, 1, unchecked((short)constant.Value), size, segmentReg);
    if (offset is not MOperand.Register offsetReg) {
      var fresh = this.FreshVreg(IrType.I16);
      this._current.Instructions.Add(new MInstr(MOpcode.Mov, [new MOperand.Register(fresh), offset],
        MovEffect(new MOperand.Register(fresh), offset)));
      offsetReg = new MOperand.Register(fresh);
    }
    return new MOperand.Memory(offsetReg.Reg, null, 1, 0, size, segmentReg);
  }
  /// <summary>
  /// The runtime cell holding the segment a pointer of this type is relative to, or null when it is
  /// relative to the segment the instruction would use anyway.
  ///
  /// One address space needs one, and it is the only memory the program reaches that is not its own:
  /// dynamic array storage, which the runtime bump-allocates out of the far array heap at
  /// <c>rt_arrseg</c>. The direct emitter loads <c>ES</c> from the same cell before every element
  /// access; this is that instruction, arrived at from the type rather than from the statement.
  /// </summary>
  private static string? SegmentCellOf(IrType type) => type.IsFarPointer ? "rt_arrseg" : null;
  private static bool IsAddressableGlobal(IrGlobalVariable global)
    => DosIrLink.IsImportedCell(global)
       || global.Name.StartsWith("g.", System.StringComparison.Ordinal)
       || global.Name.StartsWith("static.", System.StringComparison.Ordinal)
       || global.Name.StartsWith("rt_", System.StringComparison.Ordinal)
       // the IR's own DATA pool and read cursor, emitted beside the direct emitter's pair rather
       // than shared with it - see CodeGenerator.DataCellOf
       || global.Name is ".data" or ".data_cursor"
       // and its own descriptor for a SHARED dynamic array, on the same terms: cells the routed path
       // owns outright, kept apart from the direct emitter's packed block, and only ever live when
       // every user of the array routed (CodeGenerator.SharedDynArrayUsersRouteTogether)
       || global.Name.StartsWith(".dyn.", System.StringComparison.Ordinal)
       // Module event registrations have compiler-owned zero-initialized data cells.
       || IsEventStateGlobal(global)
       // O0287's DS staging buffer. A frame object is SS-relative and the raw print ABI names a
       // DS offset, so the pass copies through one compiler-owned block of bytes; it holds no value
       // across the copy, so a single module-wide cell is all it needs.
       || global.Name == ".o0287.printbuf"
       || global.HasLookupTableInitializer
       // a pooled literal, whose bytes this codegen lays out at the label its own literal pool gives
       // it - see CodeGenerator.ResolveDataCell. Only a global that CARRIES bytes qualifies: the name
       // is the resolver's key and a ".str" with nothing behind it has no pool entry to point at.
       || (global.Name.StartsWith(".str", System.StringComparison.Ordinal) && global.Bytes is not null);

  /// <summary>Event state allocated by the DOS data emitter; both ends use the same contract.</summary>
  internal static bool IsEventStateGlobal(IrGlobalVariable global)
    => global.Name.StartsWith(".event.", StringComparison.Ordinal)
       && global.IsZeroInitialized && !global.HasConstantInitializer
       && global.Count > 0 && global.ValueType is var type
       && (type == IrType.I32 || type == IrType.F64);

  /// <summary>The same cell shifted by <paramref name="delta"/> bytes - the high word of a 32-bit access.</summary>
  private static MOperand Shifted(MOperand cell, int delta) => cell switch {
    MOperand.Memory m => m with { Disp = m.Disp + delta },
    MOperand.DataCell d => d with { Disp = d.Disp + delta },
    MOperand.StackSlot s => s with { Disp = s.Disp + delta },
    _ => cell,
  };

  /// <summary>O0091: define the complete widened value without reading its previous contents.
  /// Only the byte source is read; an immediate has no MOVZX/MOVSX encoding.</summary>
  private bool TryEmitByteExtension(MOperand.Register destination, MOperand source, bool signed) {
    if (!this.PrefersIndependentByteExtension || source is not MOperand.Register { Reg.Size: MRegSize.Byte }
        && !source.IsMemoryAccess())
      return false;
    this._current.Instructions.Add(new MInstr(signed ? MOpcode.Movsx : MOpcode.Movzx,
      [destination, source], MovEffect(destination, source)));
    return true;
  }

  private static MInstrEffect MovEffect(MOperand.Register dest, MOperand src)
    => new(WrittenRegs: [0], ReadRegs: src is MOperand.Register ? [1] : [],
        ReadsFlags: false, WritesFlags: false, ReadsMemory: src.IsMemoryAccess(), WritesMemory: false);

  private static bool TryMapBinary(IrBinaryOp op, out MOpcode opcode) {
    opcode = op switch {
      IrBinaryOp.Add => MOpcode.Add,
      IrBinaryOp.Sub => MOpcode.Sub,
      IrBinaryOp.And => MOpcode.And,
      IrBinaryOp.Or => MOpcode.Or,
      IrBinaryOp.Xor => MOpcode.Xor,
      IrBinaryOp.Mul => MOpcode.Imul,
      IrBinaryOp.Shl => MOpcode.Shl,
      IrBinaryOp.LShr => MOpcode.Shr,
      IrBinaryOp.AShr => MOpcode.Sar,
      _ => MOpcode.Ret,   // sentinel for "unsupported"
    };
    return opcode != MOpcode.Ret;
  }

  /// <summary>
  /// The machine register size a value of this type occupies. A pointer carries no bit width in the
  /// IR (it is a target property), and on x86-16 it is a 2-byte near offset - so it is a word, not
  /// the byte a naive width test would give it, which would size its loads and stores wrongly.
  /// </summary>
  /// <summary>
  /// The width a value of this type occupies in memory.
  ///
  /// Floats are sized by their OWN width rather than falling into the integer ladder's Dword. That
  /// ladder is right for integers, where a 32-bit value lives in a register PAIR and each half is
  /// addressed a word at a time, and wrong for every float wider than a SINGLE: a DOUBLE addressed as
  /// a dword is half a value and an EXTENDED is less than half of one. Nothing had caught it because
  /// no routed corpus program had yet spilled a DOUBLE temporary.
  /// </summary>
  private static MRegSize RegSize(IrType type) {
    if (type.IsPointer)
      return MRegSize.Word;
    if (type.Kind == IrTypeKind.Float)
      return type.Bits switch { <= 32 => MRegSize.Dword, <= 64 => MRegSize.Qword, _ => MRegSize.Tbyte };
    if (type.IsBool)
      return MRegSize.Word;                   // BASIC truth is the full word -1/0, even though IR uses i1
    return type.Bits switch {
      <= 8 => MRegSize.Byte,
      <= 16 => MRegSize.Word,
      _ => MRegSize.Dword,
    };
  }

  private static int SizeOf(IrType type)
    => type.IsPointer || type.IsBool ? 2 : System.Math.Max(1, (type.Bits + 7) / 8);
}
