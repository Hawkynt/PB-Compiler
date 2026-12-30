using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// Stage 5 of the x86-16 back end (docs/X86-BACKEND.md): emission. Given a selected
/// <see cref="X86MachineFunction"/> and the linear-scan allocation (stage 4), it rewrites every virtual
/// register operand to its physical register, resolves each stack slot to a <c>[BP+disp]</c> frame
/// cell, and emits the instruction through the existing <see cref="Assembler"/> - so encoding, length
/// and fixups are handled there (no byte patching, the reason the asm-IL layer avoids the byte-level
/// renaming walls). This emits the instruction body; the calling-convention prologue/epilogue and the
/// wiring into the whole-program codegen are the integration step that follows.
/// </summary>
public sealed class MachineEmitter {

  private readonly Assembler _asm;
  private readonly IReadOnlyDictionary<int, Reg> _allocation;
  private readonly int[] _slotDisp;
  private readonly Dictionary<string, Label> _labels = [];
  private readonly Func<string, Label?>? _resolveCallee;
  private readonly Func<string, Mem?>? _resolveData;
  private readonly int[] _paramOffsets;
  private readonly FarCalls? _far;
  private readonly bool _retainSegment;
  private string? _residentSegmentCell;
  private Reg? _residentSegmentRegister;
  private MOperand? _residentSegmentSource;                 // the frame or data cell ES was loaded from
  private readonly int _firstSpillSlot = int.MaxValue;

  /// <summary>The bytes of stack slots the function still references - the frame the prologue allocates.</summary>
  private readonly int _frameBytes;

  private MachineEmitter(Assembler asm, X86MachineFunction function, IReadOnlyDictionary<int, Reg> allocation,
      Func<string, Label?>? resolveCallee = null, Func<string, Mem?>? resolveData = null,
      int[]? paramOffsets = null, int registerSpillBytes = 0, Ir.IrFunction? source = null, FarCalls? far = null) {
    PostRegisterAllocationPeepholes.Run(function, allocation);
    LateLoadStoreOptimization.Run(function, allocation);
    PostRegisterAllocationPeepholes.Run(function, allocation);
    SpillSlotReuse.Run(function);
    if (MachineOptimizationState.IsMarked(function) && source is not { HasErrorHandler: true } and not { HasInlineAsm: true })
      HotPathBlockChaining.Run(function, HotPathBlockChaining.ResolveProfile(source));
    this._asm = asm;
    this._retainSegment = MachineOptimizationState.IsMarked(function);
    if (MachineOptimizationState.TryGetFirstSpillSlot(function, out var firstSpillSlot))
      this._firstSpillSlot = firstSpillSlot;
    this._allocation = allocation;
    this._resolveCallee = resolveCallee;
    this._resolveData = resolveData;
    this._paramOffsets = paramOffsets ?? [];
    this._far = far;
    // lay the stack slots out below BP: slot k lives at [BP - offset], word-aligned.
    //
    // A register convention (FASTCALL/WATCALL) claims the first registerSpillBytes below BP for its
    // incoming arguments: LayoutFrame gave those parameters [BP-2], [BP-4], ... and the prologue fills
    // them by pushing. Starting the slots BELOW that reservation is the whole of what keeps an alloca
    // from being handed the same address as parameter 0 - the two layouts are computed independently,
    // so overlapping them silently returns an argument where a local was stored.
    //
    // Trailing slots nothing references take no space. Spilling mints slots while the allocator
    // searches, and the forwarding just above can remove a slot's last access; leaving the bytes in
    // would keep a frame - and its PUSH BP / SUB SP - alive for nothing, and stop O0070 eliding it.
    var kept = KeptSlotCount(function);
    this._slotDisp = new int[function.StackSlots.Count];
    var running = registerSpillBytes;
    for (var k = 0; k < function.StackSlots.Count; ++k) {
      if (k < kept)
        running += (function.StackSlots[k] + 1) & ~1;   // round each slot up to an even size
      this._slotDisp[k] = -running;
    }
    this._frameBytes = running - registerSpillBytes;
    // one assembler label per block, so branches can target them
    foreach (var block in function.Blocks)
      this._labels[block.Label] = asm.DefineLabel(block.Label);
  }

  /// <summary>
  /// How many leading slots the frame keeps: up to and including the highest one something still
  /// names - an operand, the zero-start set, the closure environment - or all of them when inline
  /// assembly makes that unknowable. Only the TAIL can go. A value wider than a slot is laid out over
  /// several consecutive ones and addressed from the lowest, which is the one with the highest index
  /// (slots grow downward from BP), so a slot in the middle may be reached through its neighbour's
  /// operands even though no operand names it.
  /// </summary>
  private static int KeptSlotCount(X86MachineFunction function) {
    var highest = -1;
    foreach (var instruction in function.AllInstructions) {
      if (instruction.Opcode == MOpcode.InlineAsm)
        return function.StackSlots.Count;
      foreach (var operand in instruction.Operands)
        if (operand is MOperand.StackSlot slot)
          highest = Math.Max(highest, slot.Index);
    }
    if (function.ZeroStartSlots is { Count: > 0 } zero)
      highest = Math.Max(highest, zero.Max());
    if (function.ClosureEnvSlots is { } environment)
      highest = Math.Max(highest, Math.Max(environment.Offset, environment.Segment));
    return highest + 1;
  }

  /// <summary>
  /// The BP-relative start and word count of the frame region the prologue must zero, or null when
  /// nothing needs it. With no proof (<see cref="X86MachineFunction.ZeroStartSlots"/> null) that is the
  /// whole frame; otherwise the smallest contiguous run covering every slot that can show its zero.
  /// </summary>
  private static (int Low, int Words)? ZeroStartRange(X86MachineFunction function, int[] slotDisp, int frame) {
    if (function.ZeroStartSlots is not { } slots) {
      var lowest = slotDisp.Length == 0 ? 0 : slotDisp.Min();
      return frame == 0 ? null : (lowest, frame / 2);
    }
    if (slots.Count == 0)
      return null;
    var low = slots.Min(slot => slotDisp[slot]);
    var high = slots.Max(slot => slotDisp[slot] + ((function.StackSlots[slot] + 1) & ~1));
    return (low, (high - low) / 2);
  }

  /// <summary>Emits the body of <paramref name="function"/> into <paramref name="asm"/> using the given register allocation.</summary>
  public static void Emit(Assembler asm, X86MachineFunction function, IReadOnlyDictionary<int, Reg> allocation) {
    var emitter = new MachineEmitter(asm, function, allocation);
    var tails = emitter.CreateBranchTails(function);
    for (var index = 0; index < function.Blocks.Count; ++index) {
      var block = function.Blocks[index];
      emitter.ForgetSegment();
      asm.MarkLabel(emitter._labels[block.Label]);
      var segmentRunEnd = -1;
      var starts = tails is null ? null : new List<int>();
      for (var i = 0; i < block.Instructions.Count; ++i) {
        starts?.Add(asm.Position);
        emitter.EmitBlockInstruction(block, i, ref segmentRunEnd);
      }
      if (starts is not null)
        emitter.RecordBranchTail(function, index, starts, tails!);
    }
    if (tails is not null)
      asm.MergeBranchTails(tails);
  }

  /// <summary>
  /// Emits a complete function with the standard PowerBASIC stack ABI. Normally that means a
  /// <c>PUSH BP; MOV BP,SP</c> prologue (matching the caller's frame view, so
  /// <paramref name="paramOffsets"/> - the existing codegen's <c>[BP+disp]</c> for each parameter -
  /// are valid), incoming argument loads, the body, and the matching epilogue.
  ///
  /// <para>
  /// O0070 may omit the persistent BP frame when the middle end has requested it and the FINAL machine
  /// function proves the request survived selection and allocation: no alloca/spill slots, no body
  /// operand that still needs BP, and no inline assembly. Stack parameters do not by themselves force
  /// a persistent frame. On 8086, used register-resident parameters are staged through a short
  /// <c>PUSH BP; MOV BP,SP</c> entry window and BP is restored immediately after the loads. If spilling
  /// turns a parameter back into a <see cref="MOperand.ParamCell"/>, the final proof rejects elision and
  /// the ordinary frame remains. The final check is load-bearing: an IR function can be frame-free and
  /// still acquire target-specific frame state after selection or allocation.
  /// </para>
  /// </summary>
  /// <param name="resolveCallee">
  /// Maps a called function's name to the <see cref="Label"/> the whole-program codegen bound for it.
  /// A call cannot go through <see cref="Assembler.Lbl"/>: procedure labels are minted with
  /// <see cref="Assembler.DefineLabel(string?)"/>, which is a different registry, so looking the name
  /// up there would create a fresh, never-bound label. The code generator owns the mapping and
  /// supplies it here; a name it does not know is a bug in the routing, not in this emitter.
  /// </param>
  /// <param name="onReturn">
  /// Emitted in place of the epilogue at every return site. The module body needs this: it does not
  /// RET to a caller, it falls into the runtime's exit - so the frame teardown and <c>RET n</c> would
  /// be both wrong and unreachable.
  /// </param>
  /// <param name="alignLoops">
  /// NOP-pads eligible backward-edge targets to a 16-byte boundary. The target cost model enables this only
  /// for the 486+ SPEED objective; placing the pad before the label means it runs on entry, not on
  /// each back-edge.
  /// </param>
  /// <param name="allowLeafRegisterSaveElision">
  /// The source has no opaque frame state; optimized leaf code may prove frame elision independently
  /// of the middle-end request, after all machine rewrites.
  /// </param>
  /// <param name="allowFrameElision">
  /// The optimized IR proved that the function owns no fixed local stack storage. The emitter still
  /// re-checks the final machine function and target ABI before acting on that proof.
  /// </param>
  public static void EmitFunction(Assembler asm, X86MachineFunction function, IReadOnlyDictionary<int, Reg> allocation,
      int[] paramOffsets, int paramBytes, Func<string, Label?>? resolveCallee = null,
      Func<string, Mem?>? resolveData = null, Action<Assembler>? onReturn = null, bool alignLoops = false,
      bool allowFrameElision = false, IReadOnlyList<Asm.Reg>? registerSpills = null,
      Func<string, IAsmSymbolResolver, bool>? emitInlineAsm = null,
      Action<MBlock, Label, Label>? observeBlock = null, Label? procedureEntry = null,
      Action<Action>? deferShutdown = null, Action<MBlock>? afterBlock = null,
      bool allowLeafRegisterSaveElision = false, FarCalls? far = null)
    => EmitProfiledFunction(asm, function, allocation, paramOffsets, paramBytes, null,
      resolveCallee, resolveData, onReturn, alignLoops, allowFrameElision, registerSpills, emitInlineAsm,
      observeBlock, procedureEntry, deferShutdown, afterBlock, allowLeafRegisterSaveElision, far);

  internal static void EmitProfiledFunction(Assembler asm, X86MachineFunction function,
      IReadOnlyDictionary<int, Reg> allocation, int[] paramOffsets, int paramBytes, Ir.IrFunction? source,
      Func<string, Label?>? resolveCallee = null, Func<string, Mem?>? resolveData = null,
      Action<Assembler>? onReturn = null, bool alignLoops = false, bool allowFrameElision = false,
      IReadOnlyList<Asm.Reg>? registerSpills = null,
      Func<string, IAsmSymbolResolver, bool>? emitInlineAsm = null,
      Action<MBlock, Label, Label>? observeBlock = null, Label? procedureEntry = null,
      Action<Action>? deferShutdown = null, Action<MBlock>? afterBlock = null,
      bool allowLeafRegisterSaveElision = false, FarCalls? far = null) {
    // A far procedure keeps its frame: the frame-free forms address the arguments past a near
    // return address, and a far one is a word longer.
    if (far is { IsFarProcedure: true }) {
      allowFrameElision = false;
      allowLeafRegisterSaveElision = false;
    }
    var registerArguments = registerSpills ?? [];
    var registerParameters = paramOffsets.TakeWhile(offset => offset < 0).Count();
    // The ABI's push order is also the inverse of its negative home offsets: [BP-2] is the first
    // register pushed, [BP-4] the second, and so on. This works for both words of a WATCALL LONG.
    // A native dword load cannot be satisfied by one word register and still needs the spill path.
    var direct = registerArguments.Count > 0
      && (registerArguments.Count == registerParameters || allowFrameElision)
      && ArgumentsStayInRegisters(function, registerParameters)
      && function.ArgumentLoads.All(load => load.ArgumentIndex >= registerParameters
        || !allocation.TryGetValue(load.VirtualId, out var reg)
        || !reg.IsDword() && RegisterHomeIndex(paramOffsets, load.ArgumentIndex, load.ByteDelta) is var index
          && index >= 0 && index < registerArguments.Count);
    var spills = direct ? [] : registerArguments;
    var emitter = new MachineEmitter(asm, function, allocation, resolveCallee, resolveData, paramOffsets,
      registerSpillBytes: spills.Count * 2, source: source, far: far) { _emitInlineAsm = emitInlineAsm };
    var loopHeaders = alignLoops ? FindLoopHeaders(function) : null;
    // Opaque inline assembly may encode unrecorded position-dependent transfers.
    if (function.AllInstructions.Any(instruction => instruction.Opcode == MOpcode.InlineAsm))
      asm.CacheLineBoundary = 0;
    var targets = asm.CacheLineBoundary == 0 ? null : function.Blocks
      .SelectMany(block => block.SuccessorsWithAsmJumps()).ToHashSet(StringComparer.Ordinal);
    if (asm.CacheLineBoundary == 0)
      procedureEntry = null;
    void TrackPrologue() {
      if (procedureEntry is null || asm.Position == procedureEntry.Position)
        return;
      asm.TrackCacheLineEntry(procedureEntry, asm.DefineLabel());
      procedureEntry = null;
    }
    // O0170 can discharge the frame proof later than O0070: selection may have removed the
    // last reference to an alloca that was still present in the IR.
    var elideFrame = CanElideFrame(function, emitter._frameBytes, spills.Count == 0
      && (allowFrameElision || allowLeafRegisterSaveElision && onReturn is null
        && emitter._frameBytes == 0 && MachineOptimizationState.IsMarked(function)
        && IsLeafWithoutStackRegisterUse(function, allocation)));
    bool FromStack((int VirtualId, int ArgumentIndex, int ByteDelta) load)
      => !direct || load.ArgumentIndex >= registerParameters;
    var loadArgumentsThroughFrame = elideFrame && (function.HasArgumentPlan
      ? function.ArgumentLoads.Any(load => FromStack(load) && allocation.ContainsKey(load.VirtualId))
      : paramOffsets.Length != 0);

    // A pb36 capturing lambda receives its ENVIRONMENT in BX:CX - carried by the closure rather than
    // pushed by the caller, which is why no ABI table describes it. CX does not survive the frame
    // zero-fill below, so it is parked in DX first; BX and DX both do. The direct emitter's prologue
    // performs exactly this pair, in this order, for the same reason.
    if (function.ClosureEnvSlots is not null) {
      asm.Mov(Asm.Reg.DX, Asm.Reg.CX);
      TrackPrologue();
    }

    var frame = emitter._frameBytes;
    var zeroRange = !elideFrame && frame > 0 ? ZeroStartRange(function, emitter._slotDisp, frame) : null;
    // ENTER does not set the SUB flags. Only combine the entry when the existing zero fill
    // independently overwrites them before the body, and no register parameters must be pushed
    // between establishing BP and reserving local storage.
    var compactEntry = asm.PreferLeaveInstruction && spills.Count == 0
      && frame is > 0 and <= ushort.MaxValue && zeroRange is not null;
    if (compactEntry)
      asm.AllocateWordFrame((ushort)frame);
    else if (!elideFrame || loadArgumentsThroughFrame) {
      asm.Push(Asm.Reg.BP);
      TrackPrologue();
      asm.Mov(Asm.Reg.BP, Asm.Reg.SP);
    }

    // A register convention's leading arguments arrived in AX,DX,BX(,CX). Push them in parameter order
    // so each lands in the negative slot LayoutFrame assigned it - parameter 0 at [BP-2] - BEFORE the
    // frame zero-fill below clobbers AX and CX. From here they are ordinary frame parameters, which is
    // why nothing downstream needs to know the convention was a register one.
    foreach (var spill in spills)
      asm.Push(spill);

    if (!elideFrame) {
      if (frame > 0) {
        if (!compactEntry)
          asm.Sub(Asm.Reg.SP, (Imm)frame);
        // PB gives every local a zero start, and the frame is where the locals live. Skipping it where
        // a local CAN be read first is not a size optimization, it is a miscompile: a SUB with
        // DIM a%(0 TO 49) that writes one element and sums all fifty read forty-nine words of whatever
        // the last call left on the stack. That is exactly how it was found, and it read as plausible
        // numbers rather than as a crash.
        //
        // Unoptimized, the whole frame is filled. Optimized selection proves which slots can show their
        // zero (ZeroStartSlots) and only those are filled - usually none, since spill and scratch slots
        // are always written first and most locals are assigned before they are read.
        //
        // It has to happen before the arguments are loaded, because it clobbers AX, CX, DI and ES - at
        // this point no allocated register holds anything yet.
        if (zeroRange is { } range) {
          var (low, words) = range;
          asm.Push(Asm.Reg.DS);
          asm.Pop(Asm.Reg.ES);
          if (low == -(frame + spills.Count * 2))
            asm.Mov(Asm.Reg.DI, Asm.Reg.SP);
          else
            asm.Lea(Asm.Reg.DI, Asm.Mem.Word(Asm.Reg.BP, low));
          asm.Mov(Asm.Reg.CX, (Imm)words);
          asm.Xor(Asm.Reg.AX, Asm.Reg.AX);
          asm.Rep();
          asm.Stosw();
        }
      }
    }

    // ...and now the frame exists and the zero-fill is done, so the environment pair can be put where
    // the body reads it. After the fill, deliberately: it would otherwise be zeroed along with
    // everything else.
    if (function.ClosureEnvSlots is { } env) {
      asm.Mov(Asm.Mem.Word(Asm.Reg.BP, emitter._slotDisp[env.Offset]), Asm.Reg.BX);
      asm.Mov(Asm.Mem.Word(Asm.Reg.BP, emitter._slotDisp[env.Segment]), Asm.Reg.DX);
    }

    // The caller pushed the arguments; load each into the register the allocator gave its vreg.
    // Baseline 32-bit arguments are two word entries. Under O0058 an optimized 386 SPEED function may
    // instead carry one dword entry, in which case the prologue performs one operand-size-prefixed load.
    // A function selected before the explicit table existed (or built by hand in a test) keeps the
    // positional one-word-per-argument form.
    // Register arguments first, while every argument register still holds its argument.
    if (direct)
      EmitParallelMoves(asm, [.. function.ArgumentLoads
        .Where(load => !FromStack(load) && allocation.ContainsKey(load.VirtualId))
        .Select(load => (allocation[load.VirtualId],
          registerArguments[RegisterHomeIndex(paramOffsets, load.ArgumentIndex, load.ByteDelta)]))]);

    if (function.HasArgumentPlan)
      foreach (var (virtualId, argumentIndex, byteDelta) in function.ArgumentLoads) {
        if (!FromStack((virtualId, argumentIndex, byteDelta)))
          continue;
        if (allocation.TryGetValue(virtualId, out var reg)) {
          var offset = paramOffsets[argumentIndex] + byteDelta;
          asm.Mov(reg, reg.IsDword()
            ? Asm.Mem.Dword(Asm.Reg.BP, offset)
            : Asm.Mem.Word(Asm.Reg.BP, offset));
        }
      }
    else
      for (var i = 0; i < paramOffsets.Length; ++i)
        asm.Mov(allocation[i], Asm.Mem.Word(Asm.Reg.BP, paramOffsets[i]));

    if (loadArgumentsThroughFrame)
      asm.Pop(Asm.Reg.BP);                           // parameter staging is done; the body owns no frame state

    TrackPrologue();
    emitter.EmitFunctionBody(function, paramBytes, onReturn, loopHeaders, elideFrame, observeBlock,
      targets, procedureEntry, deferShutdown, afterBlock);
  }

  /// <summary>
  /// O0103: ordinary returns all have the same final stack teardown, but their preceding result
  /// moves and ownership cleanup belong to their own paths. Bind the shared label at the return
  /// instruction itself, not at the start of its block. Tail transfers and custom exits are distinct.
  /// Blocks deferred to the shutdown partition are emitted after this function has finished, so a
  /// function that defers any block neither shares returns nor merges branch tails.
  /// </summary>
  private void EmitFunctionBody(X86MachineFunction function, int paramBytes, Action<Assembler>? onReturn,
      HashSet<string>? loopHeaders, bool elideFrame, Action<MBlock, Label, Label>? observeBlock,
      HashSet<string>? targets, Label? procedureEntry, Action<Action>? deferShutdown, Action<MBlock>? afterBlock) {
    var asm = this._asm;
    HashSet<MBlock> cold = deferShutdown is null ? [] : ShutdownCodeIsolation.PlanMachine(function, onReturn is not null);
    var epilogueBytes = (elideFrame ? 0 : asm.PreferLeaveInstruction ? 1 : 3) + (paramBytes > 0 ? 3 : 1);
    var share = onReturn is null && cold.Count == 0 && MachineOptimizationState.IsMarked(function)
      && !(epilogueBytes <= 4 && MachineOptimizationState.PreferLocalSmallEpilogues(function));
    // A forward near JMP is three bytes even if relaxation is disabled. A backwards short JMP
    // can save one byte over a bare RET n, but only when its already bound target is in range.
    var remainingReturns = share && epilogueBytes > 3
      ? function.AllInstructions.Count(IsOrdinaryReturn)
      : 0;
    var shared = remainingReturns > 1 ? asm.DefineLabel() : null;
    var canShareShort = share && epilogueBytes == 3;
    Label? shortReturn = null;

    var tails = cold.Count == 0 ? this.CreateBranchTails(function) : null;
    for (var index = 0; index < function.Blocks.Count; ++index) {
      var block = function.Blocks[index];
      var blockIndex = index;
      var next = index + 1 < function.Blocks.Count ? function.Blocks[index + 1] : null;
      var restoreFallthrough = next is not null && cold.Contains(block) != cold.Contains(next)
        && MachineBranchCleanup.FallsThrough(block);
      void EmitBlock() {
        this.ForgetSegment();
        if (!block.SuppressLoopAlignment && block.LoopAlignmentPreference != false
            && loopHeaders?.Contains(block.Label) == true)
          asm.AlignLoopCode(16);
        var entry = this._labels[block.Label];
        asm.MarkLabel(entry);
        var trackEntry = targets?.Contains(block.Label) == true || procedureEntry is not null;
        var segmentRunEnd = -1;
        var starts = tails is null ? null : new List<int>();
        for (var i = 0; i < block.Instructions.Count; ++i) {
          var instr = block.Instructions[i];
          starts?.Add(asm.Position);
          this.EmitBodyInstruction(block, i, instr, paramBytes, onReturn, elideFrame, ref segmentRunEnd,
            ref remainingReturns, shared, canShareShort, ref shortReturn);
          if (trackEntry && asm.Position > entry.Position) {
            asm.TrackCacheLineEntry(entry, asm.DefineLabel());
            trackEntry = false;
            procedureEntry = null;
          }
        }
        if (restoreFallthrough)
          asm.Jmp(this._labels[next!.Label]);
        if (starts is not null)
          this.RecordBranchTail(function, blockIndex, starts, tails!);
        if (observeBlock is not null) {
          var end = asm.DefineLabel();
          asm.MarkLabel(end);
          observeBlock(block, entry, end);
        }
        // O0394 pools follow only blocks that cannot fall through, outside the observed block range.
        afterBlock?.Invoke(block);
      }

      if (cold.Contains(block))
        deferShutdown!(EmitBlock);
      else
        EmitBlock();
    }
    if (tails is not null)
      asm.MergeBranchTails(tails);
  }

  private void EmitBodyInstruction(MBlock block, int i, MInstr instr, int paramBytes, Action<Assembler>? onReturn,
      bool elideFrame, ref int segmentRunEnd, ref int remainingReturns, Label? shared, bool canShareShort,
      ref Label? shortReturn) {
    var asm = this._asm;
    if (instr.Opcode != MOpcode.Ret) {
      this.EmitBlockInstruction(block, i, ref segmentRunEnd);
      return;
    }
    if (instr.Operands is [MOperand.LabelRef target, MOperand.Immediate bytes]) {
      this.EmitTailTransfer(target.Name, paramBytes, checked((int)bytes.Value));
      return;
    }
    if (onReturn is not null) {
      onReturn(asm);                                 // the module body leaves through the runtime's exit
      return;
    }
    if (shared is not null && --remainingReturns > 0) {
      asm.Jmp(shared);
      return;
    }
    if (shortReturn is not null && asm.Position + 2 - shortReturn.Position <= 128) {
      asm.Jmp(shortReturn);
      return;
    }

    if (shared is not null)
      asm.MarkLabel(shared);
    if (canShareShort) {
      shortReturn = asm.DefineLabel();
      asm.MarkLabel(shortReturn);
    }
    if (elideFrame)
      this.EmitReturn(paramBytes);                   // no BP state exists; return straight to the caller
    else
      this.EmitEpilogue(paramBytes);                 // result already in AX; tear the frame down and RET n
  }

  private List<Assembler.BranchTail>? CreateBranchTails(X86MachineFunction function)
    => !this._asm.EnableBranchTailMerge || function.AllInstructions.Any(instr =>
      instr.Opcode == MOpcode.InlineAsm || instr.Operands.Any(operand => operand is MOperand.BlockOffset))
      ? null : [];

  private void RecordBranchTail(X86MachineFunction function, int index, List<int> starts,
      List<Assembler.BranchTail> tails) {
    var block = function.Blocks[index];
    if (starts.Count == 0)
      return;
    var last = block.Instructions[^1];
    var end = this._asm.Position;
    var bodyEnd = end;
    Label target;
    var hasJump = last.Opcode == MOpcode.Jmp;
    if (hasJump && last.Operands is [MOperand.LabelRef destination]) {
      target = this._labels[destination.Name];
      bodyEnd = starts[^1];
      starts.RemoveAt(starts.Count - 1);
    } else {
      if (last.IsTerminator || index + 1 >= function.Blocks.Count)
        return;
      var next = function.Blocks[index + 1].Label;
      if (!block.Successors.Contains(next))
        return;
      target = this._labels[next];
    }

    // Only the straight-line sequence after the last earlier control transfer may be shared.
    for (var i = starts.Count - 1; i >= 0; --i)
      if (block.Instructions[i].IsTerminator) {
        starts.RemoveRange(0, i + 1);
        break;
      }
    if (starts.Count > 0)
      tails.Add(new([.. starts], bodyEnd, end, target, hasJump));
  }

  /// <summary>Maps a word in a negative ABI home to the register at that push position.</summary>
  private static int RegisterHomeIndex(int[] paramOffsets, int argumentIndex, int byteDelta)
    => -(paramOffsets[argumentIndex] + byteDelta) / 2 - 1;
  private static bool IsOrdinaryReturn(MInstr instruction)
    => instruction.Opcode == MOpcode.Ret
       && instruction.Operands is not [MOperand.LabelRef, MOperand.Immediate];

  /// <summary>
  /// Whether a register convention's arguments can go straight from their argument registers to the
  /// ones the allocator chose. Not when an instruction reads one as its frame cell, not when the frame
  /// gets a zero fill (it runs first and clobbers AX and CX), and not with inline assembly or without
  /// an explicit argument plan, which both address parameters through the frame.
  /// </summary>
  private static bool ArgumentsStayInRegisters(X86MachineFunction function, int registerArguments)
    => function.HasArgumentPlan
       && (function.StackSlots.Count == 0 || function.ZeroStartSlots is { Count: 0 })
       && !function.AllInstructions.Any(instruction => instruction.Opcode == MOpcode.InlineAsm
            || instruction.Operands.Any(operand => operand is MOperand.ParamCell { ArgumentIndex: var index }
                 && index < registerArguments));

  /// <summary>Emits the register moves <see cref="SequenceParallelMoves"/> orders.</summary>
  private static void EmitParallelMoves(Assembler asm, List<(Asm.Reg Destination, Asm.Reg Source)> moves) {
    foreach (var (exchange, destination, source) in SequenceParallelMoves(moves))
      if (exchange)
        asm.Xchg(destination, source);
      else
        asm.Mov(destination, source);
  }

  /// <summary>
  /// Orders register moves that must all read their sources before any writes one - a destination may
  /// be another move's source, and two may swap. A move whose destination no pending move still reads
  /// goes first; what remains is a cycle, broken by an exchange.
  /// </summary>
  internal static List<(bool Exchange, Asm.Reg Destination, Asm.Reg Source)> SequenceParallelMoves(
      IEnumerable<(Asm.Reg Destination, Asm.Reg Source)> moves) {
    var steps = new List<(bool Exchange, Asm.Reg Destination, Asm.Reg Source)>();
    var pending = moves.Where(move => move.Destination != move.Source).ToList();
    while (pending.Count > 0) {
      var ready = pending.FindIndex(move => !pending.Any(other => other.Source == move.Destination));
      if (ready >= 0) {
        steps.Add((false, pending[ready].Destination, pending[ready].Source));
        pending.RemoveAt(ready);
        continue;
      }
      var (destination, source) = pending[0];
      steps.Add((true, destination, source));
      pending.RemoveAt(0);
      // the value that sat in the destination now sits in the source
      pending = [.. pending.Select(move => move.Source == destination ? (Destination: move.Destination, Source: source) : move)
        .Where(move => move.Destination != move.Source)];
    }
    return steps;
  }

  /// <summary>
  /// Whether the machine function still satisfies the middle-end frame-free proof after instruction
  /// selection and register allocation. Incoming stack parameters are not persistent frame state:
  /// register-resident values can be copied through BP at entry and BP restored before the body starts.
  /// A parameter that remains a <see cref="MOperand.ParamCell"/> in the body still needs BP throughout,
  /// as does any alloca/spill slot or inline assembly.
  /// </summary>
  private static bool CanElideFrame(X86MachineFunction function, int frameBytes, bool requested) {
    if (!requested || frameBytes != 0)
      return false;
    if (function.AllInstructions.Any(i => i.Opcode == MOpcode.Ret
        && i.Operands is [MOperand.LabelRef, MOperand.Immediate]))
      return false; // a tail transfer needs the original saved BP and return address
    foreach (var instruction in function.AllInstructions) {
      if (instruction.Opcode == MOpcode.InlineAsm)
        return false;
      if (instruction.Operands.Any(operand => operand is MOperand.StackSlot or MOperand.ParamCell))
        return false;
    }
    return true;
  }

  /// <summary>
  /// O0170's additional leaf proof runs on the final allocated body. SI and DI are caller-saved
  /// in this ABI, so BP is the only preserved general register whose save can disappear.
  /// A physical stack-register dependency, even a read or a wider alias, is not frame-free.
  /// </summary>
  private static bool IsLeafWithoutStackRegisterUse(X86MachineFunction function,
      IReadOnlyDictionary<int, Reg> allocation) {
    if (function.ClosureEnvSlots is not null || allocation.Values.Any(IsStackRegister))
      return false;
    bool NamesStackRegister(MReg? operand) => operand is { } register
      && (register.IsVirtual
        ? !allocation.TryGetValue(register.VirtualId, out var physical) || IsStackRegister(physical)
        : IsStackRegister(register.Physical));

    var hasReturn = false;
    foreach (var instruction in function.AllInstructions) {
      // Even apparently local x87 instructions may expand to software-emulation calls.
      if (instruction.Opcode is MOpcode.Call or MOpcode.CallFar or MOpcode.InlineAsm
          or MOpcode.JmpIndirect or MOpcode.JmpIndexed or MOpcode.Push or MOpcode.Pop
          || MOpcodes.UsesX87(instruction.Opcode)
          || instruction.Clobbers.Any(IsStackRegister))
        return false;
      if (instruction.Opcode == MOpcode.Ret) {
        // Ordinary returns carry result-register liveness operands (AX, DX:AX, etc.).
        // Tail transfers instead carry a target label and staged byte count.
        if (instruction.Operands.Any(operand => operand is not MOperand.Register))
          return false;
        hasReturn = true;
      }
      foreach (var operand in instruction.Operands)
        if (operand switch {
              MOperand.Register r => NamesStackRegister(r.Reg),
              MOperand.Memory m => NamesStackRegister(m.Base) || NamesStackRegister(m.Index)
                || NamesStackRegister(m.Segment),
              MOperand.StackSlot or MOperand.ParamCell or MOperand.BlockOffset => true,
              _ => false,
            })
          return false;
    }
    return hasReturn;
  }

  private static bool IsStackRegister(Reg register)
    => register is Asm.Reg.BP or Asm.Reg.EBP or Asm.Reg.SP or Asm.Reg.ESP;

  /// <summary>
  /// Finds backward layout edges that actually close a cycle. Rotation and branch placement can
  /// put a loop exit before its predecessor; jumping back to that exit does not repeat anything.
  /// Opaque inline assembly retains the conservative layout rule because its full CFG is unknown.
  /// </summary>
  internal static HashSet<string> FindLoopHeaders(X86MachineFunction function) {
    var positions = function.Blocks
      .Select((block, index) => (block.Label, Index: index))
      .ToDictionary(item => item.Label, item => item.Index, StringComparer.Ordinal);
    var opaque = function.AllInstructions.Any(instruction => instruction.Opcode == MOpcode.InlineAsm);
    var headers = new HashSet<string>(StringComparer.Ordinal);
    for (var index = 0; index < function.Blocks.Count; ++index)
      foreach (var successor in function.Blocks[index].SuccessorsWithAsmJumps())
        if (positions.TryGetValue(successor, out var target) && target <= index
            && !headers.Contains(successor) && (opaque || ClosesCycle(target, index)))
          headers.Add(successor);
    return headers;

    bool ClosesCycle(int target, int source) {
      var pending = new Stack<int>();
      var seen = new HashSet<int>();
      pending.Push(target);
      while (pending.TryPop(out var at)) {
        if (at == source)
          return true;
        if (!seen.Add(at))
          continue;
        foreach (var successor in function.Blocks[at].Successors)
          if (positions.TryGetValue(successor, out var next))
            pending.Push(next);
      }
      return false;
    }
  }

  /// <summary>
  /// Move the staged arguments up to the original caller's stack boundary, then enter the target
  /// with the original return address. Both procedures use a near callee-clean stack convention.
  /// </summary>
  private void EmitTailTransfer(string target, int incomingBytes, int outgoingBytes) {
    var asm = this._asm;
    if (this._far is not null)
      throw new BackendInvariantException("MachineEmitter.EmitTailTransfer",
        $"a tail transfer to '{target}' would move a far return address - InstructionSelector."
          + "CanTailTransferFrom admits none in a module whose procedures are far");
    var returnOffset = 2 + incomingBytes - outgoingBytes;
    // Save these first: a larger outgoing signature can overwrite both of their old slots.
    asm.Mov(Asm.Reg.DX, Asm.Mem.Word(Asm.Reg.BP, 0));
    asm.Mov(Asm.Reg.CX, Asm.Mem.Word(Asm.Reg.BP, 2));
    // The staged words sit below the fixed frame. Destination is always above source;
    // copying backwards is safe even when the ranges overlap.
    for (var offset = outgoingBytes - 2; offset >= 0; offset -= 2) {
      asm.Mov(Asm.Reg.AX, Asm.Mem.Word(Asm.Reg.BP, -this._frameBytes - outgoingBytes + offset));
      asm.Mov(Asm.Mem.Word(Asm.Reg.BP, returnOffset + 2 + offset), Asm.Reg.AX);
    }
    asm.Mov(Asm.Mem.Word(Asm.Reg.BP, returnOffset), Asm.Reg.CX);
    asm.Lea(Asm.Reg.SP, Asm.Mem.Word(Asm.Reg.BP, returnOffset));
    asm.Mov(Asm.Reg.BP, Asm.Reg.DX);
    asm.Jmp(this.ResolveCallee(target));
  }

  private void EmitEpilogue(int paramBytes) {
    this._asm.RestoreWordFrame();
    this.EmitReturn(paramBytes);
  }

  private void EmitReturn(int paramBytes) {
    var far = this._far is { IsFarProcedure: true };
    if (paramBytes > 0 && far)
      this._asm.Retf((ushort)paramBytes);
    else if (paramBytes > 0)
      this._asm.Ret((ushort)paramBytes);
    else if (far)
      this._asm.Retf();
    else
      this._asm.Ret();
  }

  /// <summary>
  /// Points <c>ES</c> at the segment an operand of this instruction is relative to, when one of them
  /// names a memory outside the program's own (<see cref="MOperand.Memory.SegmentCell"/>).
  ///
  /// O0071: after allocation, keep a proven segment resident through a straight-line run.
  /// Every block starts with unknown ES, including error-handler and RESUME entry points. The
  /// final assembler treats segment overrides and segment loads as scheduling barriers.
  /// </summary>
  private void LoadSegmentOverride(MInstr instr) {
    string? cell = null;
    foreach (var operand in instr.Operands)
      if (operand is MOperand.Memory { SegmentCell: { } name }) {
        if (cell is not null && cell != name)
          throw new BackendInvariantException("MachineEmitter.LoadSegmentOverride",
            $"one instruction is relative to both {cell} and {name}, and ES can only hold one - "
              + "InstructionSelector.SegmentCellOf names a single cell (rt_arrseg), so two operands "
              + "of one instruction can never disagree about it");
        cell = name;
      }
    if (cell is { } segment) {
      if (this._residentSegmentCell != segment)
        this._asm.Mov(Asm.Reg.ES, Asm.Mem.Word(this.ResolveData(segment).Label!));
      this._residentSegmentCell = this._retainSegment && IsHeapSegment(segment) ? segment : null;
      this._residentSegmentRegister = null;
      this._residentSegmentSource = null;
      return;
    }
    // and the other origin of a segment: one the PROGRAM computed, which is already in a register
    // because MOV ES, imm does not exist. DIM a(...) AT &HB800 is the form that gets here.
    foreach (var operand in instr.Operands)
      if (operand is MOperand.Memory { Segment: { } held }) {
        var register = this.Resolve(held);
        if (register == Asm.Reg.ES)
          return;                                  // SegmentReloadFolding's load stands right in front
        if (this._residentSegmentRegister != register)
          this._asm.Mov(Asm.Reg.ES, register);
        this._residentSegmentRegister = this._retainSegment ? register : null;
        this._residentSegmentCell = null;
        this._residentSegmentSource = null;
        return;
      }
  }

  /// <summary><c>MOV ES, cell</c> - left out while ES still holds that very cell.</summary>
  private void EmitSegmentReload(MOperand source) {
    if (source.Equals(this._residentSegmentSource))
      return;
    this._asm.Mov(Asm.Reg.ES, this.Mem(source));
    this.ForgetSegment();
    this._residentSegmentSource = this._retainSegment ? source : null;
  }

  private static bool IsHeapSegment(string cell) => cell is "rt_arrseg" or "rt_strseg";

  private void ForgetSegment() {
    this._residentSegmentCell = null;
    this._residentSegmentRegister = null;
    this._residentSegmentSource = null;
  }

  // Only ordinary integer instructions are transparent. Calls (including DEF SEG, PEEK/POKE,
  // allocation and software-x87 helpers), inline assembly, and control transfers are not.
  private bool CanTrackSegmentAcross(MInstr instr) => instr.Clobbers.Count == 0
    && instr.Opcode is (MOpcode.Mov or MOpcode.Xchg or MOpcode.Lea
      or MOpcode.Add or MOpcode.Sub or MOpcode.And or MOpcode.Or or MOpcode.Xor
      or MOpcode.Cmp or MOpcode.Test or MOpcode.Adc or MOpcode.Sbb
      or MOpcode.Neg or MOpcode.Not or MOpcode.Inc or MOpcode.Dec
      or MOpcode.Shl or MOpcode.Shr or MOpcode.Sar or MOpcode.Shld or MOpcode.Shrd
      or MOpcode.Rcl or MOpcode.Rcr)
    && !instr.Operands.OfType<MOperand.Register>().Any(operand => this.Resolve(operand.Reg).IsSegment())
    && !instr.Operands.OfType<MOperand.DataCell>().Any(cell => cell.Name == "rt_defseg");

  private void ForgetChangedSegment(MInstr instr) {
    if (this._residentSegmentRegister is { } held)
      foreach (var index in instr.Effect.WrittenRegs)
        if (instr.Operands[index] is MOperand.Register destination
            && this.Resolve(destination.Reg).WordSlot() == held.WordSlot()) {
          this._residentSegmentRegister = null;
          break;
        }

    if (this._residentSegmentSource is { } cell && SegmentReloadFolding.MayChange(instr, cell, this._firstSpillSlot))
      this._residentSegmentSource = null;

    if (this._residentSegmentCell is not null && instr.Effect.WritesMemory) {
      // The runtime owns two separate 64 KiB heaps. Their contents and compiler frame cells
      // cannot alias the segment words in DGROUP. All other stores need a fresh proof.
      var memory = instr.Operands.Where(operand => operand.IsMemoryAccess()).ToArray();
      if (memory.Length == 0 || memory.Any(operand => operand is not (MOperand.StackSlot or MOperand.ParamCell
            or MOperand.Memory { Segment: null, SegmentCell: "rt_arrseg" or "rt_strseg" })))
        this._residentSegmentCell = null;
    }
  }

  private enum CallSegment { StringHeap, PackedVideo }

  private static CallSegment? SegmentOfCall(MInstr instr)
    => instr.Opcode == MOpcode.Call && instr.Operands is [MOperand.LabelRef target]
      ? target.Name switch {
        "rt_stralloc" or "rt_strfree" or "rt_strmem" or "rt_strdup" or "rt_strcat"
          or "rt_strcatlit" or "rt_strcatvar" or "rt_strcatn" => CallSegment.StringHeap,
        "rt_pset_mode13_offset" or "rt_poke_vga" or "rt_peek_vga" or "rt_peeki_vga"
          or "rt_peekl_vga" => CallSegment.PackedVideo,
        _ => null,
      }
      : null;

  // Between two calls only staging moves and addresses of compiler-owned cells are safe:
  // no arbitrary memory alias, segment change, SP observation, or implicit stack effect.
  private bool IsSegmentRunStaging(MInstr instr) {
    if (instr.Opcode is not (MOpcode.Mov or MOpcode.Lea or MOpcode.Add or MOpcode.Sub
          or MOpcode.And or MOpcode.Or or MOpcode.Xor or MOpcode.Shl or MOpcode.Shr or MOpcode.Sar
          or MOpcode.Cbw or MOpcode.Cwd)
        || instr.Clobbers.Any(reg => reg.IsSegment() || reg is Asm.Reg.SP or Asm.Reg.ESP))
      return false;
    foreach (var operand in instr.Operands)
      switch (operand) {
        case MOperand.Register register when this.Resolve(register.Reg) is var physical
            && (physical.IsSegment() && physical != Asm.Reg.DS && physical != Asm.Reg.SS
                || physical is Asm.Reg.SP or Asm.Reg.ESP):
          return false;
        case MOperand.Memory:
          return false;
        case MOperand.DataCell cell when instr.Effect.WritesMemory
            && !cell.Name.StartsWith("g.", StringComparison.Ordinal)
            && !cell.Name.StartsWith("static.", StringComparison.Ordinal):
          return false;
      }
    // A segment-register destination (including DS/SS) is never staging.
    return instr.Effect.WrittenRegs.All(index => instr.Operands[index] is not MOperand.Register register
      || !this.Resolve(register.Reg).IsSegment());
  }

  private void EmitBlockInstruction(MBlock block, int index, ref int segmentRunEnd) {
    var instr = block.Instructions[index];
    var segment = SegmentOfCall(instr);
    if (this._retainSegment && this._asm.EnableSegmentCallResidency && segment is not null
        && index > segmentRunEnd) {
      var last = index;
      for (var next = index + 1; next < block.Instructions.Count; ++next) {
        var candidate = block.Instructions[next];
        if (SegmentOfCall(candidate) == segment)
          last = next;
        else if (!this.IsSegmentRunStaging(candidate))
          break;
      }
      if (last > index) {
        segmentRunEnd = last;
        this.ForgetSegment();
        this._asm.Push(Asm.Reg.ES);
        if (segment == CallSegment.StringHeap)
          this._asm.Mov(Asm.Reg.ES, Asm.Mem.Word(this.ResolveData("rt_strseg").Label!));
        else {
          // The packed VGA aperture is a literal segment; preserve the staged AX argument.
          this._asm.Push(Asm.Reg.AX);
          this._asm.Mov(Asm.Reg.AX, 0xA000);
          this._asm.Mov(Asm.Reg.ES, Asm.Reg.AX);
          this._asm.Pop(Asm.Reg.AX);
        }
      }
    }

    this.EmitInstruction(instr, segment is not null && index <= segmentRunEnd);
    if (index == segmentRunEnd) {
      this._asm.Pop(Asm.Reg.ES);
      this.ForgetSegment();
    }
  }

  private void EmitInstruction(MInstr instr, bool residentSegmentCall = false) {
    var asm = this._asm;
    var ops = instr.Operands;
    if (instr is { Opcode: MOpcode.Mov, Operands: [MOperand.Register { Reg: { IsVirtual: false, Physical: Asm.Reg.ES } }, var held] }
        && held.IsMemoryAccess() && held is not MOperand.Memory) {
      this.EmitSegmentReload(held);
      return;
    }
    var transparent = this._retainSegment && this.CanTrackSegmentAcross(instr);
    if (!transparent)
      this.ForgetSegment();
    this.LoadSegmentOverride(instr);
    switch (instr.Opcode) {
      case MOpcode.Mov: this.Emit2(ops[0], ops[1], asm.Mov, asm.Mov, asm.Mov, asm.Mov, asm.Mov); break;
      case MOpcode.Cmovcc:
        switch (this.ToSource(ops[1])) {
          case Reg register: asm.Cmovcc(instr.Condition!.Value, this.Reg(ops[0]), register); break;
          case Mem memory: asm.Cmovcc(instr.Condition!.Value, this.Reg(ops[0]), memory); break;
          default: throw new BackendInvariantException("MachineEmitter.EmitInstruction", "CMOV requires r/m source");
        }
        break;
      case MOpcode.SetccMask:
        asm.Setcc(instr.Condition!.Value, Asm.Reg.AL);
        asm.Neg(Asm.Reg.AL);
        asm.Cbw();
        break;
      case MOpcode.Movzx: this.EmitExtension(ops[0], ops[1], asm.Movzx, asm.Movzx); break;
      case MOpcode.Movsx: this.EmitExtension(ops[0], ops[1], asm.Movsx, asm.Movsx); break;
      case MOpcode.Setcc: asm.Setcc(instr.Condition!.Value, this.Reg(ops[0])); break;
      case MOpcode.Xchg:
        if (ops[0] is MOperand.Register exchangeRegister) {
          switch (this.ToSource(ops[1])) {
            case Reg register: asm.Xchg(this.Resolve(exchangeRegister.Reg), register); break;
            case Mem memory: asm.Xchg(this.Resolve(exchangeRegister.Reg), memory); break;
            default: throw new System.NotSupportedException("XCHG requires a register and a register or memory");
          }
        } else if (ops[1] is MOperand.Register sourceRegister)
          asm.Xchg(this.Mem(ops[0]), this.Resolve(sourceRegister.Reg));
        else
          throw new System.NotSupportedException("XCHG cannot exchange two memory operands");
        break;
      case MOpcode.Add: this.Emit2(ops[0], ops[1], asm.Add, asm.Add, asm.Add, asm.Add, asm.Add); break;
      case MOpcode.Sub: this.Emit2(ops[0], ops[1], asm.Sub, asm.Sub, asm.Sub, asm.Sub, asm.Sub); break;
      case MOpcode.And: this.Emit2(ops[0], ops[1], asm.And, asm.And, asm.And, asm.And, asm.And); break;
      case MOpcode.Or: this.Emit2(ops[0], ops[1], asm.Or, asm.Or, asm.Or, asm.Or, asm.Or); break;
      case MOpcode.Xor: this.Emit2(ops[0], ops[1], asm.Xor, asm.Xor, asm.Xor, asm.Xor, asm.Xor); break;
      // the high half of a 32-bit add/subtract - it reads the carry the low half left
      case MOpcode.Adc: this.Emit2(ops[0], ops[1], asm.Adc, asm.Adc, asm.Adc, asm.Adc, asm.Adc); break;
      case MOpcode.Sbb: this.Emit2(ops[0], ops[1], asm.Sbb, asm.Sbb, asm.Sbb, asm.Sbb, asm.Sbb); break;
      case MOpcode.Cmp: this.Emit2(ops[0], ops[1], asm.Cmp, asm.Cmp, asm.Cmp, asm.Cmp, asm.Cmp); break;
      // one operand is the accumulator form every 8086 has (DX:AX = AX * r/m16); two is the 80386's
      // compact IMUL r16, r/m16, which the selector only chooses where the target has it
      case MOpcode.Imul when ops.Count == 1:
        if (this.ToSource(ops[0]) is Mem factor)
          asm.Imul(factor);
        else
          asm.Imul(this.Reg(ops[0]));
        break;
      // the unsigned twin: DX:AX = AX * r/m16
      case MOpcode.Mul when ops.Count == 1:
        if (this.ToSource(ops[0]) is Mem multiplier)
          asm.Mul(multiplier);
        else
          asm.Mul(this.Reg(ops[0]));
        break;
      // TEST is CMP's bitwise twin - it sets the flags from an AND and keeps neither result, which is
      // how a membership mask's bit 0 is asked about without destroying the mask
      case MOpcode.Test: this.Emit2(ops[0], ops[1], asm.Test, asm.Test, asm.Test, asm.Test, asm.Test); break;
      case MOpcode.Imul:
        if (this.ToSource(ops[1]) is Mem im)
          asm.Imul(this.Reg(ops[0]), im);
        else
          asm.Imul(this.Reg(ops[0]), this.Reg(ops[1]));
        break;
      case MOpcode.Lea: {
        var address = this.Mem(ops[1]);
        if (address.Uses32BitAddressing)
          asm.Lea386(this.Reg(ops[0]), address);
        else
          asm.Lea(this.Reg(ops[0]), address);
        break;
      }
      // the read-modify-write pair the peephole folds a load/add/store trio into - one instruction
      // against the cell, and no register spent on a value nobody reads
      case MOpcode.Inc:
        if (ops[0] is MOperand.Register incReg)
          asm.Inc(this.Resolve(incReg.Reg));
        else
          asm.Inc(this.Mem(ops[0]));
        break;
      case MOpcode.Dec:
        if (ops[0] is MOperand.Register decReg)
          asm.Dec(this.Resolve(decReg.Reg));
        else
          asm.Dec(this.Mem(ops[0]));
        break;
      // NEG is arithmetic AND a carry test in one: it sets CF for every operand but zero, which is the
      // second half of the branchless SGN sequence
      case MOpcode.Neg:
        if (ops[0] is MOperand.Register negReg)
          asm.Neg(this.Resolve(negReg.Reg));
        else
          asm.Neg(this.Mem(ops[0]));
        break;
      case MOpcode.Not:
        if (ops[0] is MOperand.Register notReg)
          asm.Not(this.Resolve(notReg.Reg));
        else
          asm.Not(this.Mem(ops[0]));
        break;
      case MOpcode.Bswap: asm.Bswap(this.Reg(ops[0])); break;
      case MOpcode.Cwd: asm.Cwd(); break;
      case MOpcode.Cdq: asm.Cdq(); break;
      case MOpcode.Cbw: asm.Cbw(); break;
      case MOpcode.Idiv:
        if (this.ToSource(ops[0]) is Mem divisor)
          asm.Idiv(divisor);
        else
          asm.Idiv(this.Reg(ops[0]));
        break;
      // the shifts take a memory destination too, which is what lets a spilled value be shifted in
      // place instead of blocking the whole function's allocation
      case MOpcode.Shl: this.Shift(ops, asm.Shl, asm.Shl, asm.Shl, asm.Shl); break;
      case MOpcode.Shr: this.Shift(ops, asm.Shr, asm.Shr, asm.Shr, asm.Shr); break;
      case MOpcode.Sar: this.Shift(ops, asm.Sar, asm.Sar, asm.Sar, asm.Sar); break;
      case MOpcode.Shld: asm.Shld(this.Reg(ops[0]), this.Reg(ops[1]), this.Immediate(ops[2])); break;
      case MOpcode.Shrd: asm.Shrd(this.Reg(ops[0]), this.Reg(ops[1]), this.Immediate(ops[2])); break;
      // the carry the neighbouring SHL/SHR left is rotated into the other half of a 32-bit shift
      case MOpcode.Rcl: asm.Rcl(this.Reg(ops[0]), (int)((MOperand.Immediate)ops[1]).Value); break;
      case MOpcode.Rcr: asm.Rcr(this.Reg(ops[0]), (int)((MOperand.Immediate)ops[1]).Value); break;
      case MOpcode.Jmp: asm.Jmp(this._labels[((MOperand.LabelRef)ops[0]).Name]); break;
      // through a cell (RESUME goes where the fault latched) or through a register (GOTO/GOSUB DWORD
      // computed the address itself) - the same near indirect jump either way
      case MOpcode.JmpIndirect:
        if (ops[0] is MOperand.Register jumpThrough)
          asm.Jmp(this.Resolve(jumpThrough.Reg));
        else
          asm.Jmp(this.Mem(ops[0]));
        break;
      case MOpcode.Jcc: asm.J(instr.Condition!.Value, this._labels[((MOperand.LabelRef)ops[0]).Name]); break;
      case MOpcode.JmpIndexed: this.EmitIndexedJump(instr); break;
      case MOpcode.Call:
        switch (ops[0]) {
          case MOperand.LabelRef direct:
            this.EmitDirectCall(residentSegmentCall ? direct.Name + "_resident" : direct.Name);
            break;
          case MOperand.Register indirect:
            this.RefuseNearIndirectCallInAFarProcedure();
            asm.Call(this.Resolve(indirect.Reg));
            break;
          case MOperand.Memory or MOperand.StackSlot or MOperand.DataCell or MOperand.ParamCell:
            this.RefuseNearIndirectCallInAFarProcedure();
            asm.Call(this.Mem(ops[0]));
            break;
          default:
            throw new BackendInvariantException("MachineEmitter.EmitInstruction",
              $"CALL target {ops[0]} is neither a direct code label nor a word register/memory operand");
        }
        break;
      // a far call through a CODEPTR32 cell: the thunk it names pops the extra word back off
      case MOpcode.CallFar:
        this.RefuseNearIndirectCallInAFarProcedure();
        asm.CallFar(this.Mem(ops[0]));
        break;
      case MOpcode.Push:
        switch (this.ToSource(ops[0])) {
          case Reg r: asm.Push(r); break;
          case Mem m: asm.Push(m); break;
          case Imm i: asm.Push(i); break;
        }
        break;
      case MOpcode.Ret: asm.Ret(); break;
      // x87: one memory operand, or none for the arithmetic that consumes the loaded pair
      case MOpcode.Fld: asm.Fld(this.Mem(ops[0])); break;
      case MOpcode.FldSt: asm.Fld(new St(checked((int)((MOperand.Immediate)ops[0]).Value))); break;
      case MOpcode.Fstp: asm.Fstp(this.Mem(ops[0])); break;
      case MOpcode.Fild: asm.Fild(this.Mem(ops[0])); break;
      case MOpcode.Fistp: asm.Fistp(this.Mem(ops[0])); break;
      // the memory forms: one operand, read straight out of its cell into the operation
      case MOpcode.Fadd: asm.Fadd(this.Mem(ops[0])); break;
      case MOpcode.Fsub: asm.Fsub(this.Mem(ops[0])); break;
      case MOpcode.Fmul: asm.Fmul(this.Mem(ops[0])); break;
      case MOpcode.Fdiv: asm.Fdiv(this.Mem(ops[0])); break;
      case MOpcode.Fcomp: asm.Fcomp(this.Mem(ops[0])); break;
      case MOpcode.Fiadd: asm.Fiadd(this.Mem(ops[0])); break;
      case MOpcode.Fisub: asm.Fisub(this.Mem(ops[0])); break;
      case MOpcode.Fimul: asm.Fimul(this.Mem(ops[0])); break;
      case MOpcode.Fidiv: asm.Fidiv(this.Mem(ops[0])); break;
      case MOpcode.Faddp: asm.Faddp(); break;
      case MOpcode.Fsubp: asm.Fsubp(); break;
      case MOpcode.Fmulp: asm.Fmulp(); break;
      case MOpcode.Fdivp: asm.Fdivp(); break;
      case MOpcode.Fcompp: asm.Fcompp(); break;
      case MOpcode.FstswAx: asm.FstswAx(); break;
      case MOpcode.Sahf: asm.Sahf(); break;
      case MOpcode.Fsqrt: asm.Fsqrt(); break;
      case MOpcode.Fabs: asm.Fabs(); break;
      case MOpcode.Fchs: asm.Fchs(); break;
      case MOpcode.Fsin: asm.Fsin(); break;
      case MOpcode.Fcos: asm.Fcos(); break;
      case MOpcode.Fptan: asm.Fptan(); break;
      case MOpcode.Fpatan: asm.Fpatan(); break;
      case MOpcode.Fyl2x: asm.Fyl2x(); break;
      case MOpcode.Fxch: asm.Fxch(); break;
      case MOpcode.FstpSt0: asm.Fstp(St.St0); break;
      case MOpcode.Fcmovcc: asm.Fcmovcc(instr.Condition!.Value, St.St1); break;
      case MOpcode.Fld1: asm.Fld1(); break;
      case MOpcode.Fldln2: asm.Fldln2(); break;
      case MOpcode.Fldlg2: asm.Fldlg2(); break;
      case MOpcode.Fldl2e: asm.Fldl2e(); break;
      case MOpcode.Fldl2t: asm.Fldl2t(); break;
      case MOpcode.InlineAsm: this.EmitInlineAsm(asm, instr); break;
      // Not a decline: the selector is the only producer of machine instructions, and every MOpcode it
      // constructs has an arm above. Mul, Div and Pop are declared and never built.
      default: throw new BackendInvariantException("MachineEmitter.EmitInstruction",
        $"machine opcode {instr.Opcode} has no emission arm, and only this back end's own selector, "
          + "peephole and spiller construct one");
    }
    if (transparent)
      this.ForgetChangedSegment(instr);
    else
      this.ForgetSegment();
  }

  /// <summary>
  /// A shift against a register or a frame cell, by a constant count or by a VARIABLE one. The 8086
  /// takes a variable count only in <c>CL</c>, so the count operand of that form is always that
  /// register - what makes it worth having at all is that the shift amount can then be a value the
  /// program computed, which is how a compile-time membership mask is brought down by the subject.
  /// </summary>
  private void Shift(IReadOnlyList<MOperand> ops, Action<Reg, int> onRegister, Action<Mem, int> onMemory,
      Action<Reg, Reg> onRegisterByCount, Action<Mem, Reg> onMemoryByCount) {
    if (ops[1] is MOperand.Register counter) {
      var count = this.Resolve(counter.Reg);
      if (ops[0] is MOperand.Register destination)
        onRegisterByCount(this.Resolve(destination.Reg), count);
      else
        onMemoryByCount(this.Mem(ops[0]), count);
      return;
    }
    var literal = (int)((MOperand.Immediate)ops[1]).Value;
    if (ops[0] is MOperand.Register register)
      onRegister(this.Resolve(register.Reg), literal);
    else
      onMemory(this.Mem(ops[0]), literal);
  }

  /// <summary>
  /// The indexed indirect jump and the <see cref="MOperand.BlockAddressTable"/> it reads, written as
  /// one unit: the scaling, the jump, and then the table's own bytes, which sit behind the jump because
  /// that is the only address a near <c>JMP word [BX + disp]</c> can reach.
  ///
  /// <para>
  /// <c>BX</c> is not a choice. 16-bit addressing offers <c>BX</c>, <c>BP</c>, <c>SI</c> and <c>DI</c>
  /// as a base, <c>BP</c> is the frame, and the index has to be scaled in place - so the index moves
  /// there whatever register the allocator gave it. The moves are skipped when it is already right,
  /// which is the coalescing the selector asks for by pinning the subject.
  /// </para>
  /// </summary>
  private void EmitIndexedJump(MInstr instr) {
    var asm = this._asm;
    var table = (MOperand.BlockAddressTable)instr.Operands[1];
    var index = this.Reg(instr.Operands[0]);

    if (table.Keys is { } keys) {
      var addresses = asm.DefineLabel();
      // the key-verified form: the index is a HASH of the subject, collision-free on the case values
      // and on nothing else, so the subject is kept aside and checked against the value keyed at the
      // slot before the jump is taken. A slot no case hashes to keys 0 and points at the default, so a
      // non-member that hashes there is right either way.
      var keyTable = asm.DefineLabel();
      var fallback = this._labels[((MOperand.LabelRef)instr.Operands[2]).Name];
      if (index != Asm.Reg.AX)
        asm.Mov(Asm.Reg.AX, index);
      asm.Mov(Asm.Reg.CX, Asm.Reg.AX);               // CX keeps the subject for the verify
      asm.And(Asm.Reg.AX, (Imm)table.KeyMask);
      asm.Shl(Asm.Reg.AX, 1);                        // word-sized entries
      asm.Mov(Asm.Reg.BX, Asm.Reg.AX);
      asm.Cmp(Asm.Reg.CX, asm.InCode(Asm.Mem.Word(Asm.Reg.BX, keyTable)));
      asm.Jne(fallback);
      asm.Jmp(asm.InCode(Asm.Mem.Word(Asm.Reg.BX, addresses)));
      asm.MarkLabel(keyTable);
      asm.Dw([.. keys]);
      this.EmitAddressTable(addresses, table);
      return;
    }

    if (index != Asm.Reg.BX)
      asm.Mov(Asm.Reg.BX, index);
    asm.EmitDenseJumpTable([.. table.Blocks.Select(block => this._labels[block])], table.ByteIndex);
  }

  /// <summary>
  /// A direct call. A far procedure in the caller's own segment is entered by PUSH CS and a near
  /// call, one in another segment through its far vector; a near callee is called near from the main
  /// segment and through a bridge from a far one (<see cref="FarCalls"/>).
  /// </summary>
  private void EmitDirectCall(string name) {
    var asm = this._asm;
    if (this._far is not { } far)
      asm.Call(this.ResolveCallee(name));
    else if (far.SegmentOf(name) is { } segment && segment == far.Segment) {
      asm.Push(Asm.Reg.CS);
      asm.Call(this.ResolveCallee(name));
    } else if (far.SegmentOf(name) is not null)
      asm.CallFar(far.VectorOf(name));
    else if (far.Segment != 0)
      asm.CallFar(far.BridgeOf(this.ResolveCallee(name)));
    else
      asm.Call(this.ResolveCallee(name));
  }

  // CodeGenerator refuses a $SEGMENT program that calls through a pointer before it routes one
  private void RefuseNearIndirectCallInAFarProcedure() {
    if (this._far is not null)
      throw new BackendInvariantException("MachineEmitter.EmitInstruction",
        "a call through a pointer in a program whose procedures are far - CodeGenerator refuses "
          + "indirect calls in a $SEGMENT program before it routes one");
  }

  private void EmitAddressTable(Label at, MOperand.BlockAddressTable table) {
    this._asm.MarkLabel(at);
    foreach (var block in table.Blocks)
      this._asm.Dw(this._labels[block]);
  }

  /// <summary>Dispatches a two-operand instruction to the right Assembler overload by the operand shapes.</summary>
  private void Emit2(MOperand dest, MOperand src,
      System.Action<Reg, Reg> rr, System.Action<Reg, Mem> rm, System.Action<Mem, Reg> mr,
      System.Action<Reg, Imm> ri, System.Action<Mem, Imm> mi) {
    if (dest is MOperand.Register dr) {
      var d = this.Resolve(dr.Reg);
      switch (this.ToSource(src)) {
        case Reg s: rr(d, s); break;
        case Mem m: rm(d, m); break;
        case Imm i: ri(d, i); break;
      }
    } else {
      var m = this.Mem(dest);
      switch (this.ToSource(src)) {
        case Reg s: mr(m, s); break;
        case Imm i: mi(m, i); break;
        default: throw new BackendInvariantException("MachineEmitter.Emit2",
          $"{dest} <- {src} is memory to memory - InstructionSelector.TryOperand yields only "
            + "Immediate/DataOffset/LabelRef/Register, and Spiller.CanSpill refuses an instruction that "
            + "already carries a cell");
      }
    }
  }

  private void EmitExtension(MOperand dest, MOperand src, Action<Reg, Reg> rr, Action<Reg, Mem> rm) {
    var register = this.Reg(dest);
    switch (this.ToSource(src)) {
      case Reg source: rr(register, source); break;
      case Mem memory: rm(register, memory); break;
      default: throw new BackendInvariantException("MachineEmitter.EmitExtension",
        "MOVZX/MOVSX requires a register destination and a narrower register or memory source");
    }
  }

  // an operand as the Reg / Mem / Imm the Assembler consumes (registers resolved virtual -> physical)
  private object ToSource(MOperand operand) => operand switch {
    MOperand.Register r => (object)this.Resolve(r.Reg),
    MOperand.Immediate i => (Imm)(int)i.Value,
    MOperand.Memory or MOperand.StackSlot or MOperand.DataCell or MOperand.ParamCell => this.Mem(operand),
    MOperand.DataOffset o => Imm.OffsetOf(this.DataLabel(o.Name), o.Disp),
    MOperand.BlockOffset b => Imm.OffsetOf(this._labels[b.Block]),
    MOperand.LabelRef label when this._far?.SegmentOf(label.Name) is not null
      => throw new BackendInvariantException("MachineEmitter.ToSource",
        $"the address of '{label.Name}' is a far one, which a word cannot hold - CodeGenerator refuses "
          + "CODEPTR of a $SEGMENT procedure"),
    MOperand.LabelRef label => Imm.OffsetOf(this.ResolveCallee(label.Name)),
    // InlineAsmText and BlockAddressTable are the unhandled kinds, and each occupies a fixed position
    // of an opcode EmitInstruction dispatches before it reaches here.
    _ => throw new BackendInvariantException("MachineEmitter.ToSource",
      $"operand {operand} is in a source position, where the selector emits only "
        + "Register/Immediate/Memory/StackSlot/DataCell/ParamCell/DataOffset/BlockOffset/LabelRef"),
  };

  private Reg Reg(MOperand operand) => this.Resolve(((MOperand.Register)operand).Reg);

  private int Immediate(MOperand operand) => (int)((MOperand.Immediate)operand).Value;

  /// <summary>A module variable's cell, as the whole-program codegen lays it out (plus any word offset).</summary>
  private Mem DataCell(MOperand.DataCell cell) {
    var resolved = this.ResolveData(cell.Name);
    return Sized(Asm.Mem.At(resolved.Label!, resolved.Displacement + cell.Disp), cell.Size);
  }

  /// <summary>The label a named data object was laid out at - the address form, for <c>MOV SI, OFFSET .str0</c>.</summary>
  private Label DataLabel(string name) {
    var resolved = this.ResolveData(name);
    return resolved.Displacement == 0
      ? resolved.Label!
      : throw new BackendInvariantException("MachineEmitter.DataLabel",
        $"data object '{name}' resolved to a cell {resolved.Displacement} bytes past its label, and "
          + "an OFFSET has nowhere to carry that - every arm of CodeGenerator.ResolveDataCell answers "
          + "with displacement zero");
  }

  /// <summary>
  /// Resolves a direct callee or function address through the same whole-program label map. With no
  /// resolver this is the standalone/test path, where a named assembler label is sufficient.
  /// </summary>
  private Label ResolveCallee(string name)
    => this._resolveCallee is { } resolve
      ? resolve(name) ?? throw new BackendInvariantException("MachineEmitter.ResolveCallee",
          $"no label for callee '{name}' - CodeGenerator routing admits a function address or direct "
            + "call only when that procedure has a code label")
      : this._asm.Lbl(name);

  private Mem ResolveData(string name)
    => this._resolveData?.Invoke(name)
       ?? throw new BackendInvariantException("MachineEmitter.ResolveData",
         $"no data cell for global '{name}' - CodeGenerator.DataGlobalsResolve asks the same resolver "
           + "about every global a function names before that function is allowed to route");

  /// <summary>
  /// Assembles an inline-assembly block, answering the assembler's identifier questions from THIS
  /// frame: operand <c>i + 1</c> is the cell the name at index <c>i</c> denotes.
  ///
  /// The pairing was made by the lowering against the semantic model, so nothing here has to know what
  /// a BASIC variable is - only where this back end put it, which is the one thing the direct
  /// emitter's resolver could never answer for a frame it did not lay out.
  ///
  /// <para>
  /// A name may denote a BASIC LABEL rather than a variable, and then the operand is the block's
  /// offset rather than a cell: <c>!JNZ AddLoop</c> needs a jump target, and a memory reference is
  /// not one. The distinction is made here rather than in the resolver because it is a property of
  /// the OPERAND the selector chose, not of the identifier's spelling.
  /// </para>
  /// </summary>
  /// <summary>The target's inline-asm ISA policy, when the caller has one - see <see cref="EmitInlineAsm"/>.</summary>
  private Func<string, IAsmSymbolResolver, bool>? _emitInlineAsm;

  private void EmitInlineAsm(Assembler asm, MInstr instr) {
    if (instr.Operands.Count == 0 || instr.Operands[0] is not MOperand.InlineAsmText descriptor)
      throw new BackendInvariantException("MachineEmitter.EmitInlineAsm",
        "an MOpcode.InlineAsm instruction has no MOperand.InlineAsmText descriptor - "
          + "InstructionSelector.SelectInlineAsm puts it at operand 0 and nothing removes it");

    var bound = new Dictionary<string, AsmSymbol>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < descriptor.Names.Count && i + 1 < instr.Operands.Count; ++i)
      bound[descriptor.Names[i]] = instr.Operands[i + 1] is MOperand.BlockOffset target
        ? AsmSymbol.OfLabel(this._labels[target.Block])
        : AsmSymbol.OfMemory(this.Mem(instr.Operands[i + 1]));

    var resolver = new FrameResolver(bound, asm);

    // The ISA policy first, when the caller supplied it. An instruction the DECLARED CPU cannot
    // execute is not passed through: it is emulated, lowered onto instructions the target really has.
    // Assembling the text directly instead produced a program carrying, say, a real PADDW under
    // $CPU 8086 - correct-looking bytes that fault on the machine the source named. The policy lives
    // with the rest of the target knowledge rather than here, so it arrives as a callback, the same
    // way callee labels and data cells do.
    if (this._emitInlineAsm is { } policy && policy(descriptor.Text, resolver))
      return;

    // Not a decline any more, and no longer reachable from unsupported text: SelectInlineAsm assembles
    // the same statement through the same symbol KINDS and declines when it will not parse, so a
    // failure here means the two resolvers disagreed about a name - which is a defect in this back end
    // rather than a construct it does not cover.
    if (!new TextAssembler(asm).TryParse(descriptor.Text, resolver, out var error))
      throw new BackendInvariantException("MachineEmitter.EmitInlineAsm",
        $"inline asm '{descriptor.Text.Trim()}' assembled at selection and not at emission: {error}");
  }

  /// <summary>
  /// Answers inline-asm identifiers from what the selector paired with them - a frame cell for a
  /// variable, a block label for a jump target - and, for the string-manager routines PB publishes an
  /// inline-asm ABI for, from the runtime's own labels. Those carry no operand because they are code:
  /// nothing about them depends on which back end laid out the frame, which is why the selector
  /// passes them through unpaired.
  /// </summary>
  private sealed class FrameResolver(Dictionary<string, AsmSymbol> bound, Assembler asm) : IAsmSymbolResolver {
    public bool TryResolve(string name, out AsmSymbol symbol) {
      if (bound.TryGetValue(name, out var known)) {
        symbol = known;
        return true;
      }
      if (Runtime.InlineAsmExports.Canonical(name) is { } canonical) {
        symbol = AsmSymbol.OfLabel(asm.Lbl(canonical));
        return true;
      }
      symbol = default;
      return false;
    }
  }

  private Reg Resolve(MReg reg) {
    var physical = reg.IsVirtual ? this._allocation[reg.VirtualId] : reg.Physical;
    if (reg.Size != MRegSize.Byte || physical.IsByte())
      return physical;
    return physical switch {
      Asm.Reg.AX => Asm.Reg.AL,
      Asm.Reg.CX => Asm.Reg.CL,
      Asm.Reg.DX => Asm.Reg.DL,
      Asm.Reg.BX => Asm.Reg.BL,
      // LinearScanAllocator.ByteRegisters marks every vreg named at byte width anywhere and LegalFor
      // then offers it only AX/CX/DX/BX; the byte-sized physicals the selector pins are CL and AL
      _ => throw new BackendInvariantException("MachineEmitter.Resolve",
        $"a byte value was allocated {physical}, which has no addressable low byte on an 8086 - "
          + "the allocator offers a byte-sized value only AX, CX, DX and BX"),
    };
  }

  private Mem Mem(MOperand operand) => operand switch {
    MOperand.StackSlot slot => Sized(Asm.Mem.At(Asm.Reg.BP, this._slotDisp[slot.Index] + slot.Disp), slot.Size),
    MOperand.ParamCell p => Sized(Asm.Mem.At(Asm.Reg.BP,
      this._paramOffsets[p.ArgumentIndex] + p.ByteDelta), p.Size),
    MOperand.DataCell cell => this.DataCell(cell),
    MOperand.Memory m when m.Index is { } x
        && (m.Scale != 1 || m.Base?.Size == MRegSize.Dword || x.Size == MRegSize.Dword)
      => Segmented(Sized(Asm.Mem.AtScaled(m.Base is { } b ? this.Resolve(b) : null,
        this.Resolve(x), m.Scale, m.Disp), m.Size), m),
    MOperand.Memory m when m.Index is { } x => Segmented(Sized(Asm.Mem.At(this.Resolve(m.Base!.Value), this.Resolve(x), m.Disp), m.Size), m),
    MOperand.Memory m when m.Base is { } b => Segmented(Sized(Asm.Mem.At(this.Resolve(b), m.Disp), m.Size), m),
    MOperand.Memory m => Segmented(Sized(Asm.Mem.At(m.Disp), m.Size), m),
    _ => throw new BackendInvariantException("MachineEmitter.Mem",
      $"operand {operand} is in a memory position - every caller reaches here only after the operand "
        + "failed an `is MOperand.Register` test or came from a selector site that supplies a cell"),
  };

  /// <summary>
  /// The <c>ES:</c> prefix for an operand outside the program's own memory; identity for every other.
  /// Either origin of the segment gets the same prefix - <see cref="LoadSegmentOverride"/> has already
  /// put the value there, and by this point it no longer matters which one it came from.
  /// </summary>
  private static Mem Segmented(Mem memory, MOperand.Memory operand)
    => operand is { SegmentCell: null, Segment: null } ? memory : memory.Es();

  /// <summary>
  /// Stamps the operand width onto a memory reference. Integer values may be bytes or words; x87
  /// loads and stores may additionally be dwords, qwords or tbytes. The width is part of the machine
  /// operand because using the storage cell's full width can silently change a low-byte access.
  /// </summary>
  private static Mem Sized(Mem memory, MRegSize size) => size switch {
    MRegSize.Byte => memory.WithSize(OperandSize.Byte),
    MRegSize.Dword => memory.WithSize(OperandSize.Dword),
    MRegSize.Qword => memory.WithSize(OperandSize.Qword),
    MRegSize.Tbyte => memory.WithSize(OperandSize.Tbyte),
    _ => memory.WithSize(OperandSize.Word),
  };
}
